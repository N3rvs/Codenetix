using CodeNetix.Contracts;
using CodeNetix.Ingestion.Data;
using CodeNetix.Ingestion.Features.WatchCi;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CodeNetix.Host.Tests;

/// <summary>
/// Banco de pruebas de la historia 9.4 sin Host: una base SQLite real (con el modelo de Ingestion), un reloj manual y
/// fuentes falsas de GitHub Actions, de Ejecuciones y de Pull Requests. Permite probar el evaluador de fallos de CI y el
/// sondeo de forma determinista, sin el Dispatcher.
/// </summary>
internal sealed class CiWatchHarness : IAsyncDisposable
{
    public static readonly DateTimeOffset Start = new(2026, 12, 3, 10, 0, 0, TimeSpan.Zero);

    private readonly string _directory;

    public CiWatchHarness(Action<CiWatchOptions>? configure = null, ISecretRedactor? redactor = null)
    {
        Redactor = redactor ?? new PassThroughRedactor();
        _directory = Path.Combine(Path.GetTempPath(), "codenetix-ci-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);

        var builder = new DbContextOptionsBuilder<IngestionDbContext>();
        IngestionDbContext.Configure(builder, $"Data Source={Path.Combine(_directory, "ci.db")};Pooling=False");
        Factory = new ContextFactory(builder.Options);
        using (var context = Factory.CreateDbContext())
        {
            context.Database.EnsureCreated();
        }

        Options = new CiWatchOptions();
        configure?.Invoke(Options);
        Time = new GitHubCredentialsTests.ManualTimeProvider(Start);
        Source = new FakeWorkflowRunSource();
        Signal = new CountingSignal();
        Runs = new FakeRunReader();
        PullRequests = new FakePullRequests();
        Recorder = new CiFailureRecorder(
            Factory,
            Source,
            Signal,
            Microsoft.Extensions.Options.Options.Create(Options),
            Redactor,
            Time,
            NullLogger<CiFailureRecorder>.Instance,
            Runs,
            PullRequests);
        Poller = new CiWatchPoller(
            Factory,
            Source,
            Recorder,
            Microsoft.Extensions.Options.Options.Create(Options),
            Redactor,
            Time,
            NullLogger<CiWatchPoller>.Instance);
    }

    public IDbContextFactory<IngestionDbContext> Factory { get; }

    public CiWatchOptions Options { get; }

    public GitHubCredentialsTests.ManualTimeProvider Time { get; }

    public FakeWorkflowRunSource Source { get; }

    public CountingSignal Signal { get; }

    public FakeRunReader Runs { get; }

    public FakePullRequests PullRequests { get; }

    public CiFailureRecorder Recorder { get; }

    public CiWatchPoller Poller { get; }

    public ISecretRedactor Redactor { get; }

    public async Task WatchAsync(string fullName, CancellationToken cancellationToken)
    {
        var parts = fullName.Split('/');
        await using var context = await Factory.CreateDbContextAsync(cancellationToken);
        context.CiWatchedRepositories.Add(new CiWatchedRepositoryRecord
        {
            Id = Guid.CreateVersion7(),
            FullName = fullName,
            Owner = parts[0],
            Repo = parts[1],
            WatchedSince = Start,
            Status = CiRepositoryStatus.Pending,
        });
        await context.SaveChangesAsync(cancellationToken);
    }

    public async Task<List<EventRecord>> EventsAsync(CancellationToken cancellationToken)
    {
        await using var context = await Factory.CreateDbContextAsync(cancellationToken);
        return await context.Events.AsNoTracking().ToListAsync(cancellationToken);
    }

    public async Task<List<CiFailureRecord>> FailuresAsync(CancellationToken cancellationToken)
    {
        await using var context = await Factory.CreateDbContextAsync(cancellationToken);
        return await context.CiFailures.AsNoTracking().ToListAsync(cancellationToken);
    }

    public async Task<CiWatchedRepositoryRecord> WatchedAsync(string fullName, CancellationToken cancellationToken)
    {
        await using var context = await Factory.CreateDbContextAsync(cancellationToken);
        return await context.CiWatchedRepositories.AsNoTracking().SingleAsync(w => w.FullName == fullName, cancellationToken);
    }

    /// <summary>Simula al Dispatcher: el Evento ya tiene su Ejecución.</summary>
    public async Task MarkDispatchedAsync(Guid eventId, Guid runId, CancellationToken cancellationToken)
    {
        await using var context = await Factory.CreateDbContextAsync(cancellationToken);
        var row = await context.Events.SingleAsync(e => e.Id == eventId, cancellationToken);
        row.DispatchedAt = Time.GetUtcNow();
        row.RunId = runId;
        await context.SaveChangesAsync(cancellationToken);
    }

    public Task<CiRecordResult> RecordAsync(WorkflowRunInfo run, CancellationToken cancellationToken, string repository = "o/r", string branch = "main", string? deliveryId = null)
    {
        var parts = repository.Split('/');
        return Recorder.RecordAsync(parts[0], parts[1], branch, run, deliveryId, cancellationToken);
    }

    /// <summary>Ejecución fallida de <c>main</c> (por defecto <c>failure</c> en el workflow 1).</summary>
    public WorkflowRunInfo Failed(
        long id,
        long workflowId = 1,
        string? sha = null,
        string branch = "main",
        string conclusion = "failure",
        string eventName = "push",
        string status = "completed",
        TimeSpan? age = null,
        string? actor = "alice",
        string? authorEmail = "alice@example.com",
        string? committerEmail = "alice@example.com",
        bool codeNetixMessage = false) => new(
        id,
        workflowId,
        $"workflow-{workflowId}",
        id,
        branch,
        sha ?? $"{id:x8}abcdef0123",
        eventName,
        status,
        conclusion,
        $"https://github.com/o/r/actions/runs/{id}",
        Start - (age ?? TimeSpan.Zero),
        actor,
        authorEmail,
        committerEmail,
        codeNetixMessage);

    public async ValueTask DisposeAsync()
    {
        Poller.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            // Limpieza de mejor esfuerzo.
        }

        await ValueTask.CompletedTask;
    }

    private sealed class ContextFactory(DbContextOptions<IngestionDbContext> options) : IDbContextFactory<IngestionDbContext>
    {
        public IngestionDbContext CreateDbContext() => new(options);
    }

    internal sealed class PassThroughRedactor : ISecretRedactor
    {
        public string Redact(string value) => value;
    }

    internal sealed class CountingSignal : IEventDispatchSignal
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Notify() => Interlocked.Increment(ref _count);
    }

    /// <summary>GitHub Actions falso con respuestas configurables por evento y por workflow.</summary>
    internal sealed class FakeWorkflowRunSource : IWorkflowRunSource
    {
        public string? DefaultBranch { get; set; } = "main";

        /// <summary>Respuesta de <c>ListRunsAsync</c> por nombre de evento de Actions (<c>push</c>…); sin entrada, lista vacía.</summary>
        public Dictionary<string, WorkflowRunList> RunsByEvent { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Respuesta de <c>GetLatestCompletedRunAsync</c> por workflow; sin entrada, ninguna ejecución.</summary>
        public Dictionary<long, WorkflowRunList> LatestByWorkflow { get; } = [];

        /// <summary>Estado de cada PR (<c>null</c> = no se sabe).</summary>
        public Dictionary<long, bool?> PullRequestOpen { get; } = [];

        public List<(string Event, string? ETag)> ListCalls { get; } = [];

        public int LatestCalls { get; private set; }

        public Task<string?> GetDefaultBranchAsync(string owner, string repo, CancellationToken cancellationToken) =>
            Task.FromResult(DefaultBranch);

        public Task<WorkflowRunList> ListRunsAsync(string owner, string repo, string branch, string status, string eventName, string? etag, CancellationToken cancellationToken)
        {
            ListCalls.Add((eventName, etag));
            if (!RunsByEvent.TryGetValue(eventName, out var list))
            {
                return Task.FromResult(new WorkflowRunList(WorkflowRunQueryStatus.Ok, [], null, null));
            }

            return Task.FromResult(list.Status == WorkflowRunQueryStatus.Ok && list.ETag is not null && list.ETag == etag
                ? WorkflowRunList.NotModified(list.ETag)
                : list);
        }

        public Task<WorkflowRunList> GetLatestCompletedRunAsync(string owner, string repo, long workflowId, string branch, CancellationToken cancellationToken)
        {
            LatestCalls++;
            return Task.FromResult(LatestByWorkflow.TryGetValue(workflowId, out var list)
                ? list
                : new WorkflowRunList(WorkflowRunQueryStatus.Ok, [], null, null));
        }

        public Dictionary<long, WorkflowJobList> JobsByRun { get; } = [];

        public Dictionary<long, WorkflowJobLog> LogsByJob { get; } = [];

        public Task<WorkflowJobList> ListFailedJobsAsync(string owner, string repo, long runId, CancellationToken cancellationToken) =>
            Task.FromResult(JobsByRun.TryGetValue(runId, out var jobs) ? jobs : new WorkflowJobList(WorkflowRunQueryStatus.Ok, [], null));

        public Task<WorkflowJobLog> GetJobLogTailAsync(string owner, string repo, long jobId, int maxBytes, CancellationToken cancellationToken) =>
            Task.FromResult(LogsByJob.TryGetValue(jobId, out var log) ? log : new WorkflowJobLog(WorkflowRunQueryStatus.Unavailable, null, false, new GitHubQueryFailure("sin registro", false, null)));

        public Task<bool?> IsPullRequestOpenAsync(string owner, string repo, long number, CancellationToken cancellationToken) =>
            Task.FromResult(PullRequestOpen.TryGetValue(number, out var open) ? open : false);
    }

    internal sealed class FakeRunReader : IRunReader
    {
        public Dictionary<Guid, RunState> States { get; } = [];

        public Task<RunSummary?> FindAsync(string id, CancellationToken cancellationToken)
        {
            if (!Guid.TryParse(id, out var runId) || !States.TryGetValue(runId, out var state))
            {
                return Task.FromResult<RunSummary?>(null);
            }

            return Task.FromResult<RunSummary?>(new RunSummary(
                runId,
                runId.ToString("N")[..8],
                state,
                null,
                null,
                Guid.NewGuid(),
                "ci:o/r@1",
                Start,
                Start));
        }

        public Task<IReadOnlyList<RunSummary>> ListRecentAsync(int limit, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<RunEvent>> GetEventsAsync(Guid runId, long afterSeq, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Spec?> GetSpecAsync(Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<TestReport?> GetTestReportAsync(Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<RunVerdict>> GetVerdictsAsync(Guid runId, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    internal sealed class FakePullRequests : IPullRequestPublisher
    {
        public Dictionary<Guid, PullRequestInfo> ByRun { get; } = [];

        public Task<PullRequestInfo> PublishAsync(PullRequestRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PullRequestInfo?> FindByRunAsync(Guid runId, CancellationToken cancellationToken) =>
            Task.FromResult(ByRun.TryGetValue(runId, out var pr) ? pr : null);
    }
}
