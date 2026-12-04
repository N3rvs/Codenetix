using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CodeNetix.Contracts;
using CodeNetix.GitHub.Data;
using CodeNetix.Host.Features.CleanHistory;
using CodeNetix.Ingestion.Data;
using CodeNetix.Pipeline.Data;
using CodeNetix.Pipeline.Domain;
using CodeNetix.Pipeline.Events;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CodeNetix.Host.Tests;

/// <summary>
/// Historia 10.2: borrar y limpiar el historial (Ejecuciones, Eventos ignorados y fallos de CI) sin dejar datos huérfanos
/// en ningún módulo y sin tocar GitHub.
/// </summary>
public sealed class CleanHistoryTests : IDisposable
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "codenetix-clean-" + Guid.NewGuid().ToString("N"));
    private readonly string _dataDirectory;
    private readonly string _webRoot;
    private int _counter;

    public CleanHistoryTests()
    {
        _dataDirectory = Path.Combine(_root, "data");
        _webRoot = Path.Combine(_root, "wwwroot");
        Directory.CreateDirectory(_webRoot);
        File.WriteAllText(Path.Combine(_webRoot, "index.html"), "<!doctype html><html><body>ok</body></html>");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private CodeNetixFactory NewFactory() => new(_dataDirectory, _webRoot, CodeNetixFactory.CompleteSettings);

    [Fact]
    public async Task Deleting_a_finished_run_removes_it_and_everything_that_hangs_from_it_in_every_module()
    {
        await using var factory = NewFactory();
        using var client = factory.CreateAuthorizedClient();
        var run = await SeedRunAsync(factory.Services, RunState.PullRequestCreated);
        var other = await SeedRunAsync(factory.Services, RunState.Failed);

        using var response = await client.DeleteAsync($"/api/runs/{run.ShortId}", Ct);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        using var gone = await client.GetAsync($"/api/runs/{run.RunId}", Ct);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        await AssertNoDataForAsync(factory.Services, run.RunId);

        // La otra Ejecución sigue intacta, con sus datos.
        using var kept = await client.GetAsync($"/api/runs/{other.RunId}", Ct);
        Assert.Equal(HttpStatusCode.OK, kept.StatusCode);
        Assert.Equal(1, await CountPullRequestsAsync(factory.Services, other.RunId));

        // El Evento de origen se conserva (no relanza la misma tarea) pero ya no apunta a la Ejecución borrada.
        await using var ing = await factory.Services.GetRequiredService<IDbContextFactory<IngestionDbContext>>().CreateDbContextAsync(Ct);
        var origin = await ing.Events.AsNoTracking().SingleAsync(e => e.Id == run.EventId, Ct);
        Assert.Null(origin.RunId);
        var originOfOther = await ing.Events.AsNoTracking().SingleAsync(e => e.Id == other.EventId, Ct);
        Assert.Equal(other.RunId, originOfOther.RunId);
    }

    [Theory]
    [InlineData(RunState.Received)]
    [InlineData(RunState.Analyzing)]
    [InlineData(RunState.Coding)]
    [InlineData(RunState.Reviewing)]
    [InlineData(RunState.Deciding)]
    public async Task Deleting_a_run_in_progress_returns_409_and_keeps_it(RunState state)
    {
        await using var factory = NewFactory();
        using var client = factory.CreateAuthorizedClient();
        var run = await SeedRunAsync(factory.Services, state);

        using var response = await client.DeleteAsync($"/api/runs/{run.RunId}", Ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("sigue en marcha", body, StringComparison.Ordinal);
        using var still = await client.GetAsync($"/api/runs/{run.RunId}", Ct);
        Assert.Equal(HttpStatusCode.OK, still.StatusCode);
    }

    [Theory]
    [InlineData("/api/runs/deadbeef")]
    [InlineData("/api/runs/no-existe")]
    [InlineData("/api/events/ignored/0198f2d0-0000-7000-8000-000000000001")]
    [InlineData("/api/events/ignored/no-es-guid")]
    [InlineData("/api/ci/failures/0198f2d0-0000-7000-8000-000000000001")]
    [InlineData("/api/ci/failures/no-es-guid")]
    public async Task Deleting_something_that_does_not_exist_returns_404(string route)
    {
        await using var factory = NewFactory();
        using var client = factory.CreateAuthorizedClient();

        using var response = await client.DeleteAsync(route, Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("/api/runs/deadbeef")]
    [InlineData("/api/runs")]
    [InlineData("/api/events/ignored/0198f2d0-0000-7000-8000-000000000001")]
    [InlineData("/api/events/ignored")]
    [InlineData("/api/ci/failures/0198f2d0-0000-7000-8000-000000000001")]
    [InlineData("/api/ci/failures")]
    public async Task Every_delete_route_requires_the_admin_token(string route)
    {
        await using var factory = NewFactory();
        using var anonymous = factory.CreateClient();
        var run = await SeedRunAsync(factory.Services, RunState.Failed);

        using var response = await anonymous.DeleteAsync(route, Ct);
        using var onRealRun = await anonymous.DeleteAsync($"/api/runs/{run.RunId}", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, onRealRun.StatusCode);
        Assert.Equal(1, await CountPullRequestsAsync(factory.Services, run.RunId));
    }

    [Fact]
    public async Task Cleanup_by_age_deletes_only_old_finished_runs_and_leaves_no_orphans()
    {
        await using var factory = NewFactory();
        using var client = factory.CreateAuthorizedClient();
        var old1 = await SeedRunAsync(factory.Services, RunState.Failed, ageDays: 40);
        var old2 = await SeedRunAsync(factory.Services, RunState.PullRequestCreated, ageDays: 10);
        var recent = await SeedRunAsync(factory.Services, RunState.Cancelled, ageDays: 1);
        var oldButRunning = await SeedRunAsync(factory.Services, RunState.Coding, ageDays: 90);

        // dryRun: cuenta y no borra.
        using var preview = await client.DeleteAsync("/api/runs?olderThanDays=7&dryRun=true", Ct);
        var previewBody = await preview.Content.ReadFromJsonAsync<CleanupResponse>(WebJson, Ct);
        Assert.Equal(new CleanupResponse(2, DryRun: true), previewBody);
        Assert.Equal(1, await CountPullRequestsAsync(factory.Services, old1.RunId));

        using var response = await client.DeleteAsync("/api/runs?olderThanDays=7", Ct);
        var body = await response.Content.ReadFromJsonAsync<CleanupResponse>(WebJson, Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new CleanupResponse(2, DryRun: false), body);
        await AssertNoDataForAsync(factory.Services, old1.RunId);
        await AssertNoDataForAsync(factory.Services, old2.RunId);
        Assert.Equal(1, await CountPullRequestsAsync(factory.Services, recent.RunId));
        Assert.Equal(1, await CountPullRequestsAsync(factory.Services, oldButRunning.RunId));

        // Sin olderThanDays: todo lo terminado, nunca lo que está en marcha.
        using var all = await client.DeleteAsync("/api/runs", Ct);
        Assert.Equal(new CleanupResponse(1, DryRun: false), await all.Content.ReadFromJsonAsync<CleanupResponse>(WebJson, Ct));
        await AssertNoDataForAsync(factory.Services, recent.RunId);
        using var running = await client.GetAsync($"/api/runs/{oldButRunning.RunId}", Ct);
        Assert.Equal(HttpStatusCode.OK, running.StatusCode);

        await AssertNoOrphansAsync(factory.Services, keepRunIds: [oldButRunning.RunId]);
    }

    [Theory]
    [InlineData("olderThanDays=0")]
    [InlineData("olderThanDays=-3")]
    public async Task Cleanup_with_invalid_age_returns_400(string query)
    {
        await using var factory = NewFactory();
        using var client = factory.CreateAuthorizedClient();

        foreach (var route in new[] { "/api/runs", "/api/events/ignored", "/api/ci/failures" })
        {
            using var response = await client.DeleteAsync($"{route}?{query}", Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    [Fact]
    public async Task Ignored_events_can_be_deleted_one_by_one_and_in_bulk_but_accepted_events_cannot()
    {
        await using var factory = NewFactory();
        using var client = factory.CreateAuthorizedClient();
        var oldIgnored = await SeedEventAsync(factory.Services, EventStatus.Ignored, ageDays: 40);
        var recentIgnored = await SeedEventAsync(factory.Services, EventStatus.Ignored, ageDays: 1);
        var oneByOne = await SeedEventAsync(factory.Services, EventStatus.Ignored, ageDays: 2);
        var accepted = await SeedEventAsync(factory.Services, EventStatus.Accepted, ageDays: 100);
        var failure = await SeedCiFailureAsync(factory.Services, ageDays: 5, eventId: oldIgnored);

        using var notAllowed = await client.DeleteAsync($"/api/events/ignored/{accepted}", Ct);
        Assert.Equal(HttpStatusCode.Conflict, notAllowed.StatusCode);

        using var one = await client.DeleteAsync($"/api/events/ignored/{oneByOne}", Ct);
        Assert.Equal(HttpStatusCode.NoContent, one.StatusCode);

        using var preview = await client.DeleteAsync("/api/events/ignored?olderThanDays=30&dryRun=true", Ct);
        Assert.Equal(new CleanupResponse(1, DryRun: true), await preview.Content.ReadFromJsonAsync<CleanupResponse>(WebJson, Ct));

        using var bulk = await client.DeleteAsync("/api/events/ignored?olderThanDays=30", Ct);
        Assert.Equal(new CleanupResponse(1, DryRun: false), await bulk.Content.ReadFromJsonAsync<CleanupResponse>(WebJson, Ct));

        await using var ing = await factory.Services.GetRequiredService<IDbContextFactory<IngestionDbContext>>().CreateDbContextAsync(Ct);
        var left = await ing.Events.AsNoTracking().Select(e => e.Id).ToListAsync(Ct);
        Assert.Contains(recentIgnored, left);
        Assert.Contains(accepted, left);
        Assert.DoesNotContain(oldIgnored, left);
        Assert.DoesNotContain(oneByOne, left);

        // El fallo de CI que apuntaba al Evento borrado se conserva, sin enlace colgando.
        var failureRow = await ing.CiFailures.AsNoTracking().SingleAsync(f => f.Id == failure, Ct);
        Assert.Null(failureRow.EventId);

        using var all = await client.DeleteAsync("/api/events/ignored", Ct);
        Assert.Equal(new CleanupResponse(1, DryRun: false), await all.Content.ReadFromJsonAsync<CleanupResponse>(WebJson, Ct));
        Assert.Equal(1, await ing.Events.CountAsync(e => e.Id == accepted, Ct));
    }

    [Fact]
    public async Task Ci_failures_can_be_deleted_one_by_one_and_in_bulk()
    {
        await using var factory = NewFactory();
        using var client = factory.CreateAuthorizedClient();
        var old = await SeedCiFailureAsync(factory.Services, ageDays: 40);
        var recent = await SeedCiFailureAsync(factory.Services, ageDays: 1);
        var single = await SeedCiFailureAsync(factory.Services, ageDays: 3);

        using var one = await client.DeleteAsync($"/api/ci/failures/{single}", Ct);
        Assert.Equal(HttpStatusCode.NoContent, one.StatusCode);
        using var again = await client.DeleteAsync($"/api/ci/failures/{single}", Ct);
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);

        using var preview = await client.DeleteAsync("/api/ci/failures?olderThanDays=7&dryRun=true", Ct);
        Assert.Equal(new CleanupResponse(1, DryRun: true), await preview.Content.ReadFromJsonAsync<CleanupResponse>(WebJson, Ct));
        using var bulk = await client.DeleteAsync("/api/ci/failures?olderThanDays=7", Ct);
        Assert.Equal(new CleanupResponse(1, DryRun: false), await bulk.Content.ReadFromJsonAsync<CleanupResponse>(WebJson, Ct));

        await using var ing = await factory.Services.GetRequiredService<IDbContextFactory<IngestionDbContext>>().CreateDbContextAsync(Ct);
        var left = await ing.CiFailures.AsNoTracking().Select(f => f.Id).ToListAsync(Ct);
        Assert.Equal([recent], left);
        Assert.DoesNotContain(old, left);

        using var all = await client.DeleteAsync("/api/ci/failures", Ct);
        Assert.Equal(new CleanupResponse(1, DryRun: false), await all.Content.ReadFromJsonAsync<CleanupResponse>(WebJson, Ct));
        Assert.Equal(0, await ing.CiFailures.CountAsync(Ct));
    }

    // --- Semillas y comprobaciones --------------------------------------------------------------------------------

    private sealed record Seeded(Guid RunId, string ShortId, Guid EventId);

    private async Task<Seeded> SeedRunAsync(IServiceProvider services, RunState state, int ageDays = 0)
    {
        var n = Interlocked.Increment(ref _counter);
        var now = DateTimeOffset.UtcNow;
        var when = now.AddDays(-ageDays);

        // Evento de origen en Ingestion.
        var eventId = Guid.CreateVersion7();
        var pipelineFactory = services.GetRequiredService<IDbContextFactory<PipelineDbContext>>();
        var log = services.GetRequiredService<RunEventLog>();

        await using var context = await pipelineFactory.CreateDbContextAsync(Ct);
        var (run, created, initial) = PipelineRun.Create(eventId, $"github:o/r#{9000 + n}", when);
        context.Runs.Add(run);
        await log.AddAsync(context, run.Id, created, Ct);
        await log.AddAsync(context, run.Id, initial, Ct);
        await log.AddAsync(context, run.Id, new OutputAppended("npm test\nok\n"), Ct);

        switch (state)
        {
            case RunState.Received:
                break;
            case RunState.Analyzing:
                await log.AddTransitionAsync(context, run, run.StartAnalysis(), Ct);
                break;
            case RunState.Coding:
                await log.AddTransitionAsync(context, run, run.StartAnalysis(), Ct);
                await log.AddTransitionAsync(context, run, run.StartCoding(), Ct);
                break;
            case RunState.Reviewing:
                await log.AddTransitionAsync(context, run, run.StartAnalysis(), Ct);
                await log.AddTransitionAsync(context, run, run.StartCoding(), Ct);
                await log.AddTransitionAsync(context, run, run.StartReview(), Ct);
                break;
            case RunState.Deciding:
                await log.AddTransitionAsync(context, run, run.StartAnalysis(), Ct);
                await log.AddTransitionAsync(context, run, run.StartCoding(), Ct);
                await log.AddTransitionAsync(context, run, run.StartReview(), Ct);
                await log.AddTransitionAsync(context, run, run.StartDeciding(), Ct);
                break;
            case RunState.Cancelled:
                await log.AddTransitionAsync(context, run, run.Cancel(), Ct);
                break;
            case RunState.Failed:
                await log.AddTransitionAsync(context, run, run.Fail(FailureReason.StageError, "Fallo de prueba"), Ct);
                break;
            case RunState.PullRequestCreated:
                await log.AddTransitionAsync(context, run, run.StartAnalysis(), Ct);
                await log.AddTransitionAsync(context, run, run.StartCoding(), Ct);
                await log.AddTransitionAsync(context, run, run.StartReview(), Ct);
                await log.AddTransitionAsync(context, run, run.StartDeciding(), Ct);
                await log.AddTransitionAsync(context, run, run.CompletePullRequest(), Ct);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(state));
        }

        var stageId = Guid.NewGuid();
        context.Stages.Add(new RunStageRecord { Id = stageId, RunId = run.Id, Kind = StageKind.Analysis, Round = 1, StartedAt = when });
        context.BudgetCharges.Add(new RunBudgetRecord
        {
            Id = Guid.NewGuid(), RunId = run.Id, StageId = stageId, Role = "analyst", Provider = "x", Model = "m",
            InputTokens = 1, OutputTokens = 1, CostUsd = 0.01m, IsPriced = true, CreatedAt = when,
        });
        context.Specs.Add(new RunSpecRecord { RunId = run.Id, SpecJson = """{"problem":"p","probableCause":"c","proposedChange":"x","acceptanceCriteria":[],"affectedFiles":[]}""", Model = "m", Attempts = 1, CreatedAt = when });
        await log.SaveAndPublishAsync(context, Ct);

        // La antigüedad de una Ejecución es la de su última actividad.
        await context.Runs.Where(r => r.Id == run.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.UpdatedAt, when), Ct);

        // Datos de otros módulos colgando de la Ejecución.
        var ing = await services.GetRequiredService<IDbContextFactory<IngestionDbContext>>().CreateDbContextAsync(Ct);
        await using (ing)
        {
            ing.Events.Add(new EventRecord
            {
                Id = eventId, Source = EventSource.Manual, ObjectKey = run.ObjectKey, DedupKey = "seed:" + eventId,
                PayloadJson = "{}", Status = EventStatus.Accepted, ReceivedAt = when, DispatchedAt = when, RunId = run.Id,
            });
            await ing.SaveChangesAsync(Ct);
        }

        var gh = await services.GetRequiredService<IDbContextFactory<GitHubDbContext>>().CreateDbContextAsync(Ct);
        await using (gh)
        {
            gh.PullRequests.Add(new PullRequestRecord
            {
                Id = Guid.NewGuid(), RunId = run.Id, Number = n, Url = $"https://github.com/o/r/pull/{n}",
                BranchName = PullRequestBranch.For(run.Id), CommitSha = "abc", Title = "t", CreatedAt = when,
            });
            gh.Notifications.Add(new NotificationRecord
            {
                Id = Guid.NewGuid(), RunId = run.Id, Kind = NotificationKind.RunCancelled, Status = NotificationStatus.Posted,
                CreatedAt = when, UpdatedAt = when,
            });
            await gh.SaveChangesAsync(Ct);
        }

        return new Seeded(run.Id, run.ShortId, eventId);
    }

    private static async Task<Guid> SeedEventAsync(IServiceProvider services, EventStatus status, int ageDays)
    {
        var id = Guid.CreateVersion7();
        var when = DateTimeOffset.UtcNow.AddDays(-ageDays);
        await using var ing = await services.GetRequiredService<IDbContextFactory<IngestionDbContext>>().CreateDbContextAsync(Ct);
        ing.Events.Add(new EventRecord
        {
            Id = id, Source = EventSource.GitHub, ObjectKey = "github:o/r#" + id.ToString("N")[^6..], DedupKey = "seed:" + id,
            PayloadJson = "{}", Status = status, IgnoredReason = status == EventStatus.Ignored ? "motivo" : null, ReceivedAt = when,
        });
        await ing.SaveChangesAsync(Ct);
        return id;
    }

    private static async Task<Guid> SeedCiFailureAsync(IServiceProvider services, int ageDays, Guid? eventId = null)
    {
        var id = Guid.CreateVersion7();
        var when = DateTimeOffset.UtcNow.AddDays(-ageDays);
        await using var ing = await services.GetRequiredService<IDbContextFactory<IngestionDbContext>>().CreateDbContextAsync(Ct);
        ing.CiFailures.Add(new CiFailureRecord
        {
            Id = id, Repository = "o/r", WorkflowId = 1, Workflow = "ci", WorkflowRunId = Random.Shared.NextInt64(1, long.MaxValue),
            RunNumber = 1, Branch = "main", HeadSha = "abc", Event = "push", Conclusion = "failure", RunUrl = "https://github.com/o/r/actions/runs/1",
            FailedAt = when, DetectedAt = when, Outcome = CiFailureOutcome.Duplicate, EventId = eventId,
        });
        await ing.SaveChangesAsync(Ct);
        return id;
    }

    private static async Task<int> CountPullRequestsAsync(IServiceProvider services, Guid runId)
    {
        await using var gh = await services.GetRequiredService<IDbContextFactory<GitHubDbContext>>().CreateDbContextAsync(Ct);
        return await gh.PullRequests.CountAsync(p => p.RunId == runId, Ct);
    }

    private static async Task AssertNoDataForAsync(IServiceProvider services, Guid runId)
    {
        await using var pipeline = await services.GetRequiredService<IDbContextFactory<PipelineDbContext>>().CreateDbContextAsync(Ct);
        Assert.Equal(0, await pipeline.Runs.CountAsync(r => r.Id == runId, Ct));
        Assert.Equal(0, await pipeline.Events.CountAsync(e => e.RunId == runId, Ct));
        Assert.Equal(0, await pipeline.Specs.CountAsync(e => e.RunId == runId, Ct));
        Assert.Equal(0, await pipeline.Stages.CountAsync(e => e.RunId == runId, Ct));
        Assert.Equal(0, await pipeline.BudgetCharges.CountAsync(e => e.RunId == runId, Ct));
        Assert.Equal(0, await pipeline.Verdicts.CountAsync(e => e.RunId == runId, Ct));
        Assert.Equal(0, await pipeline.TestReports.CountAsync(e => e.RunId == runId, Ct));

        await using var gh = await services.GetRequiredService<IDbContextFactory<GitHubDbContext>>().CreateDbContextAsync(Ct);
        Assert.Equal(0, await gh.PullRequests.CountAsync(e => e.RunId == runId, Ct));
        Assert.Equal(0, await gh.Notifications.CountAsync(e => e.RunId == runId, Ct));

        await using var ing = await services.GetRequiredService<IDbContextFactory<IngestionDbContext>>().CreateDbContextAsync(Ct);
        Assert.Equal(0, await ing.Events.CountAsync(e => e.RunId == runId, Ct));
    }

    /// <summary>Ninguna tabla de ningún módulo referencia una Ejecución que ya no existe.</summary>
    private static async Task AssertNoOrphansAsync(IServiceProvider services, IReadOnlyCollection<Guid> keepRunIds)
    {
        await using var pipeline = await services.GetRequiredService<IDbContextFactory<PipelineDbContext>>().CreateDbContextAsync(Ct);
        var alive = await pipeline.Runs.AsNoTracking().Select(r => r.Id).ToListAsync(Ct);
        Assert.Equal(keepRunIds.OrderBy(i => i), alive.OrderBy(i => i));

        Assert.Empty(await pipeline.Events.Where(e => !alive.Contains(e.RunId)).ToListAsync(Ct));
        Assert.Empty(await pipeline.Stages.Where(e => !alive.Contains(e.RunId)).ToListAsync(Ct));
        Assert.Empty(await pipeline.BudgetCharges.Where(e => !alive.Contains(e.RunId)).ToListAsync(Ct));
        Assert.Empty(await pipeline.Specs.Where(e => !alive.Contains(e.RunId)).ToListAsync(Ct));

        await using var gh = await services.GetRequiredService<IDbContextFactory<GitHubDbContext>>().CreateDbContextAsync(Ct);
        Assert.Empty(await gh.PullRequests.Where(e => !alive.Contains(e.RunId)).ToListAsync(Ct));
        Assert.Empty(await gh.Notifications.Where(e => !alive.Contains(e.RunId)).ToListAsync(Ct));

        await using var ing = await services.GetRequiredService<IDbContextFactory<IngestionDbContext>>().CreateDbContextAsync(Ct);
        Assert.Empty(await ing.Events.Where(e => e.RunId != null && !alive.Contains(e.RunId.Value)).ToListAsync(Ct));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Limpieza de mejor esfuerzo.
        }
    }
}
