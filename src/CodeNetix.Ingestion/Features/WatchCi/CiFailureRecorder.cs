using System.Globalization;
using System.Text.Json;
using CodeNetix.Contracts;
using CodeNetix.Ingestion.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CodeNetix.Ingestion.Features.WatchCi;

internal enum CiRecordStatus
{
    NotWatched,
    NotApplicable,
    AlreadyRecorded,
    Recorded,
    Forbidden,
    Unavailable,
}

internal sealed record CiRecordResult(
    CiRecordStatus Status,
    CiFailureOutcome? Outcome = null,
    Guid? EventId = null,
    GitHubQueryFailure? Failure = null);

/// <summary>
/// Evaluación determinista y persistencia de un fallo de GitHub Actions común al sondeo y al webhook <c>workflow_run</c>
/// (historia 9.4, AD-4):
/// <list type="number">
/// <item>Solo repositorios marcados en <c>ing_ci_watched_repos</c>, en su rama principal, con evento permitido y conclusión
/// <c>failure</c> o <c>timed_out</c>.</item>
/// <item>Antibucle: ignora ramas <c>codenetix/*</c> y marca <see cref="CiFailureOutcome.SelfCaused"/> si el commit o el autor
/// son de CodeNetix.</item>
/// <item>Antiduplicados por <c>(repo, workflow_id, head_sha)</c>.</item>
/// <item>«Ya arreglado»: si la ejecución completada más reciente del workflow en la rama ya no está en fallo.</item>
/// <item>Workflow ocupado: si hay un Evento pendiente, una Ejecución en curso o una PR de CodeNetix aún abierta para el workflow.</item>
/// <item>Límite diario por repositorio (por defecto 3 Eventos de CI al día UTC).</item>
/// </list>
/// Nunca crea Ejecuciones: cuando acepta un Evento persiste <c>ing_events</c> + <c>ing_ci_failures</c> y avisa al Dispatcher.
/// </summary>
internal sealed partial class CiFailureRecorder(
    IDbContextFactory<IngestionDbContext> contextFactory,
    IWorkflowRunSource workflowRuns,
    IEventDispatchSignal dispatchSignal,
    IOptions<CiWatchOptions> options,
    ISecretRedactor redactor,
    TimeProvider timeProvider,
    ILogger<CiFailureRecorder> logger,
    IRunReader? runReader = null,
    IPullRequestPublisher? pullRequests = null)
{
    private const int SqliteConstraint = 19;
    private const int SqliteConstraintUnique = 2067;

    private readonly SemaphoreSlim _gate = new(1, 1);

    public static bool IsActionableConclusion(string? conclusion) =>
        conclusion is "failure" or "timed_out";

    public static bool IsCodeNetixBranch(string? branch) =>
        branch is not null && branch.Trim().StartsWith(PullRequestBranch.Prefix, StringComparison.OrdinalIgnoreCase);

    public static bool IsCodeNetixCommit(WorkflowRunInfo run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.HeadCommitIsCodeNetix)
        {
            return true;
        }

        if (IsCodeNetixEmail(run.HeadCommitAuthorEmail) || IsCodeNetixEmail(run.HeadCommitCommitterEmail))
        {
            return true;
        }

        if (run.Actor is { } actor)
        {
            var normalized = actor.Trim();
            if (normalized.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase)
                && normalized.StartsWith("codenetix", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<CiRecordResult> RecordAsync(
        string owner,
        string repo,
        string defaultBranch,
        WorkflowRunInfo run,
        string? deliveryId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repo);
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultBranch);
        ArgumentNullException.ThrowIfNull(run);

        var normalizedOwner = owner.Trim().ToLowerInvariant();
        var normalizedRepo = repo.Trim().ToLowerInvariant();
        var repository = $"{normalizedOwner}/{normalizedRepo}";

        if (!string.Equals(run.Status, "completed", StringComparison.OrdinalIgnoreCase)
            || !IsActionableConclusion(run.Conclusion)
            || IsCodeNetixBranch(run.HeadBranch)
            || !string.Equals(run.HeadBranch, defaultBranch, StringComparison.Ordinal))
        {
            return new CiRecordResult(CiRecordStatus.NotApplicable);
        }

        var settings = options.Value;
        var allowedEvents = settings.Events is { Count: > 0 } ? settings.Events : CiWatchOptions.DefaultEvents;
        if (!allowedEvents.Any(e => string.Equals(e, run.Event, StringComparison.OrdinalIgnoreCase)))
        {
            return new CiRecordResult(CiRecordStatus.NotApplicable);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

            var isWatched = await context.CiWatchedRepositories
                .AsNoTracking()
                .AnyAsync(w => w.FullName == repository, cancellationToken)
                .ConfigureAwait(false);
            if (!isWatched)
            {
                return new CiRecordResult(CiRecordStatus.NotWatched);
            }

            var alreadyRecorded = await context.CiFailures
                .AsNoTracking()
                .AnyAsync(f => f.Repository == repository && f.WorkflowRunId == run.Id, cancellationToken)
                .ConfigureAwait(false);
            if (alreadyRecorded)
            {
                return new CiRecordResult(CiRecordStatus.AlreadyRecorded);
            }

            var now = timeProvider.GetUtcNow();

            // 1. Antibucle: commit firmado o marcado por CodeNetix.
            if (IsCodeNetixCommit(run))
            {
                return await SaveFailureOnlyAsync(
                    context,
                    repository,
                    run,
                    now,
                    CiFailureOutcome.SelfCaused,
                    "Ignorado por antibucle: el commit fue creado por CodeNetix.",
                    cancellationToken).ConfigureAwait(false);
            }

            var objectKey = CiObjectKey.Format(normalizedOwner, normalizedRepo, run.WorkflowId);
            var dedupKey = CiEventKey.Format(normalizedOwner, normalizedRepo, run.WorkflowId, run.HeadSha);

            // 2. Duplicado exacto por (repo, workflow_id, head_sha).
            var sameShaExists = await context.Events
                .AsNoTracking()
                .AnyAsync(e => e.DedupKey == dedupKey, cancellationToken)
                .ConfigureAwait(false)
                || await context.CiFailures
                    .AsNoTracking()
                    .AnyAsync(
                        f => f.Repository == repository
                            && f.WorkflowId == run.WorkflowId
                            && f.HeadSha == run.HeadSha
                            && f.Outcome == CiFailureOutcome.RunLaunched,
                        cancellationToken)
                    .ConfigureAwait(false);
            if (sameShaExists)
            {
                return await SaveFailureOnlyAsync(
                    context,
                    repository,
                    run,
                    now,
                    CiFailureOutcome.Duplicate,
                    "Ya se registró un Evento para este workflow y commit.",
                    cancellationToken).ConfigureAwait(false);
            }

            // 3. «Ya arreglado»: comprobar la ejecución completada más reciente de ese workflow en la rama.
            var latest = await workflowRuns.GetLatestCompletedRunAsync(
                normalizedOwner,
                normalizedRepo,
                run.WorkflowId,
                defaultBranch,
                cancellationToken).ConfigureAwait(false);
            if (latest.Status == WorkflowRunQueryStatus.Forbidden)
            {
                return new CiRecordResult(CiRecordStatus.Forbidden, Failure: latest.Failure);
            }

            if (latest.Status == WorkflowRunQueryStatus.Unavailable)
            {
                return new CiRecordResult(CiRecordStatus.Unavailable, Failure: latest.Failure);
            }

            if (latest.Runs.Count > 0)
            {
                var newest = latest.Runs[0];
                var isNewer = newest.CreatedAt > run.CreatedAt
                    || (newest.CreatedAt == run.CreatedAt && newest.Id > run.Id);
                if (isNewer && !IsActionableConclusion(newest.Conclusion))
                {
                    return await SaveFailureOnlyAsync(
                        context,
                        repository,
                        run,
                        now,
                        CiFailureOutcome.AlreadyFixed,
                        string.Create(CultureInfo.InvariantCulture, $"La ejecución más reciente (#{newest.RunNumber}) en {defaultBranch} ya está en verde."),
                        cancellationToken).ConfigureAwait(false);
                }
            }

            // 4. ¿Ya hay un Evento pendiente, una Ejecución en curso o una PR abierta de CodeNetix para este workflow?
            var busyCheck = await CheckWorkflowBusyOrOpenPrAsync(
                context,
                normalizedOwner,
                normalizedRepo,
                objectKey,
                cancellationToken).ConfigureAwait(false);
            if (busyCheck.Unavailable)
            {
                return new CiRecordResult(
                    CiRecordStatus.Unavailable,
                    Failure: new GitHubQueryFailure("GitHub no responde al comprobar el estado de la PR abierta", false, null));
            }

            if (busyCheck.BusyDetail is { } busyDetail)
            {
                return await SaveFailureOnlyAsync(
                    context,
                    repository,
                    run,
                    now,
                    CiFailureOutcome.Duplicate,
                    busyDetail,
                    cancellationToken).ConfigureAwait(false);
            }

            // 5. Límite diario por repositorio (día UTC).
            var maxDaily = Math.Max(1, settings.DailyLimitPerRepo);
            var dayStart = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
            var dayEnd = dayStart.AddDays(1);
            var repoObjectPrefix = $"ci:{repository}@";
            var launchedToday = await context.Events
                .AsNoTracking()
                .CountAsync(
                    e => e.Source == EventSource.GitHubActions
                        && e.Status == EventStatus.Accepted
                        && e.ObjectKey.StartsWith(repoObjectPrefix)
                        && e.ReceivedAt >= dayStart
                        && e.ReceivedAt < dayEnd,
                    cancellationToken)
                .ConfigureAwait(false);
            if (launchedToday >= maxDaily)
            {
                return await SaveFailureOnlyAsync(
                    context,
                    repository,
                    run,
                    now,
                    CiFailureOutcome.DailyLimit,
                    string.Create(CultureInfo.InvariantCulture, $"Límite diario alcanzado ({maxDaily} por repositorio y día)."),
                    cancellationToken).ConfigureAwait(false);
            }

            // 6. Crear Evento Accepted + registro en ing_ci_failures en la misma transacción.
            var payload = new CiEventPayload(
                repository,
                run.WorkflowId,
                redactor.Redact(run.WorkflowName),
                run.Id,
                run.RunNumber,
                redactor.Redact(run.HeadBranch),
                run.HeadSha,
                run.Event,
                run.Conclusion!,
                run.HtmlUrl,
                run.CreatedAt,
                deliveryId);
            var envelope = new EventEnvelope(
                Id: Guid.CreateVersion7(now),
                Source: EventSource.GitHubActions,
                ObjectKey: objectKey,
                DedupKey: dedupKey,
                Actor: run.Actor,
                Payload: JsonSerializer.Serialize(payload, CiEventPayload.Json),
                Status: EventStatus.Accepted,
                IgnoredReason: null,
                ReceivedAt: now);

            var failureRecord = BuildRecord(
                repository,
                run,
                now,
                CiFailureOutcome.RunLaunched,
                detail: null,
                eventId: envelope.Id);

            context.Events.Add(EventRecord.FromEnvelope(envelope));
            context.CiFailures.Add(failureRecord);

            try
            {
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
                context.ChangeTracker.Clear();
                return new CiRecordResult(CiRecordStatus.AlreadyRecorded);
            }

            dispatchSignal.Notify();
            LogLaunched(repository, run.WorkflowName, run.RunNumber, run.HeadSha[..Math.Min(8, run.HeadSha.Length)], envelope.Id);
            return new CiRecordResult(CiRecordStatus.Recorded, CiFailureOutcome.RunLaunched, envelope.Id);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<(bool Unavailable, string? BusyDetail)> CheckWorkflowBusyOrOpenPrAsync(
        IngestionDbContext context,
        string owner,
        string repo,
        string objectKey,
        CancellationToken cancellationToken)
    {
        var recentEvents = await context.Events
            .AsNoTracking()
            .Where(e => e.ObjectKey == objectKey && e.Status == EventStatus.Accepted)
            .OrderByDescending(e => e.ReceivedAt)
            .Take(10)
            .Select(e => new { e.DispatchedAt, e.RunId })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var ev in recentEvents)
        {
            if (ev.DispatchedAt is null)
            {
                return (false, "Ya hay un Evento pendiente de despachar para este workflow.");
            }

            if (ev.RunId is not { } runId || runReader is null)
            {
                continue;
            }

            var existingRun = await runReader.FindAsync(runId.ToString("D"), cancellationToken).ConfigureAwait(false);
            if (existingRun is null)
            {
                continue;
            }

            if (!existingRun.State.IsTerminal())
            {
                return (false, $"Ya hay una Ejecución en curso (#{existingRun.ShortId}) para este workflow.");
            }

            if (existingRun.State == RunState.PullRequestCreated && pullRequests is not null)
            {
                var pr = await pullRequests.FindByRunAsync(existingRun.RunId, cancellationToken).ConfigureAwait(false);
                if (pr is not null)
                {
                    var isOpen = await workflowRuns.IsPullRequestOpenAsync(owner, repo, pr.Number, cancellationToken).ConfigureAwait(false);
                    if (isOpen is null)
                    {
                        return (true, null);
                    }

                    if (isOpen.Value)
                    {
                        return (false, string.Create(CultureInfo.InvariantCulture, $"Ya hay una PR de CodeNetix abierta (#{pr.Number}) para este workflow."));
                    }
                }
            }
        }

        return (false, null);
    }

    private async Task<CiRecordResult> SaveFailureOnlyAsync(
        IngestionDbContext context,
        string repository,
        WorkflowRunInfo run,
        DateTimeOffset now,
        CiFailureOutcome outcome,
        string detail,
        CancellationToken cancellationToken)
    {
        var record = BuildRecord(repository, run, now, outcome, redactor.Redact(detail), eventId: null);
        context.CiFailures.Add(record);
        try
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            context.ChangeTracker.Clear();
            return new CiRecordResult(CiRecordStatus.AlreadyRecorded);
        }

        LogDiscarded(repository, run.WorkflowName, run.RunNumber, outcome, detail);
        return new CiRecordResult(CiRecordStatus.Recorded, outcome);
    }

    private CiFailureRecord BuildRecord(
        string repository,
        WorkflowRunInfo run,
        DateTimeOffset now,
        CiFailureOutcome outcome,
        string? detail,
        Guid? eventId) => new()
    {
        Id = Guid.CreateVersion7(now),
        Repository = repository,
        WorkflowId = run.WorkflowId,
        Workflow = redactor.Redact(run.WorkflowName),
        WorkflowRunId = run.Id,
        RunNumber = run.RunNumber,
        Branch = redactor.Redact(run.HeadBranch),
        HeadSha = run.HeadSha,
        Event = run.Event,
        Conclusion = run.Conclusion ?? "failure",
        RunUrl = run.HtmlUrl,
        FailedAt = run.CreatedAt,
        DetectedAt = now,
        Outcome = outcome,
        Detail = detail,
        EventId = eventId,
    };

    private static bool IsCodeNetixEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return false;
        }

        var trimmed = email.Trim();
        if (string.Equals(trimmed, CodeNetixCommitIdentity.Email, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return trimmed.EndsWith("[bot]@users.noreply.github.com", StringComparison.OrdinalIgnoreCase)
            && trimmed.Contains("codenetix", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is SqliteException { SqliteErrorCode: SqliteConstraint, SqliteExtendedErrorCode: SqliteConstraintUnique };

    [LoggerMessage(Level = LogLevel.Information, Message = "Vigilar CI: Evento {EventId} creado para {Repository} ({Workflow} #{RunNumber}, commit {ShortSha}).")]
    private partial void LogLaunched(string repository, string workflow, long runNumber, string shortSha, Guid eventId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Vigilar CI: fallo en {Repository} ({Workflow} #{RunNumber}) registrado como {Outcome}: {Detail}")]
    private partial void LogDiscarded(string repository, string workflow, long runNumber, CiFailureOutcome outcome, string detail);
}
