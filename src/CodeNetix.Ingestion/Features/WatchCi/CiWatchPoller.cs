using System.Collections.Concurrent;
using CodeNetix.Contracts;
using CodeNetix.Ingestion.Data;
using CodeNetix.Ingestion.Features.PollGitHub;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CodeNetix.Ingestion.Features.WatchCi;

internal interface ICiWatchPollCycle
{
    Task<PollCycleResult> RunCycleAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Sondeo periódico con <c>ETag</c> de las ejecuciones de GitHub Actions en la rama principal de los repositorios marcados
/// como «Vigilar CI» (historia 9.4). Reutiliza el patrón de la historia 7.1: un ciclo a la vez, ahorro de rate limit con
/// <c>If-None-Match</c>, aislamiento de errores por repositorio y backoff ante rate limit.
/// </summary>
internal sealed partial class CiWatchPoller(
    IDbContextFactory<IngestionDbContext> contextFactory,
    IWorkflowRunSource source,
    CiFailureRecorder recorder,
    IOptions<CiWatchOptions> options,
    ISecretRedactor redactor,
    TimeProvider timeProvider,
    ILogger<CiWatchPoller> logger) : ICiWatchPollCycle, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly ConcurrentDictionary<string, RepoPollCache> _caches = new(StringComparer.Ordinal);
    private int _completedCycles;
    private int _disposed;

    public int CompletedCycles => Volatile.Read(ref _completedCycles);

    /// <summary>Despierta el servicio de sondeo inmediatamente (p. ej. al activar «Vigilar CI» en un repositorio).</summary>
    public void RequestImmediateCheck()
    {
        try
        {
            if (_wake.CurrentCount == 0)
            {
                _wake.Release();
            }
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void ForgetRepository(string fullName)
    {
        if (!string.IsNullOrWhiteSpace(fullName))
        {
            _caches.TryRemove(fullName.Trim().ToLowerInvariant(), out _);
        }
    }

    public async Task WaitForNextTickOrWakeAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var delayTask = Task.Delay(delay, timeProvider, delayCts.Token);
        var wakeTask = _wake.WaitAsync(cancellationToken);

        var finished = await Task.WhenAny(delayTask, wakeTask).ConfigureAwait(false);
        if (finished == wakeTask)
        {
            await delayCts.CancelAsync().ConfigureAwait(false);
            await wakeTask.ConfigureAwait(false);
            return;
        }

        await delayTask.ConfigureAwait(false);
    }

    public async Task<PollCycleResult> RunCycleAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            List<CiWatchedRepositoryRecord> watched;
            await using (var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
            {
                watched = await context.CiWatchedRepositories
                    .AsNoTracking()
                    .OrderBy(w => w.FullName)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            var watchedNames = watched.Select(w => w.FullName).ToHashSet(StringComparer.Ordinal);
            foreach (var stale in _caches.Keys.Where(k => !watchedNames.Contains(k)).ToList())
            {
                _caches.TryRemove(stale, out _);
            }

            if (watched.Count == 0)
            {
                return new PollCycleResult(0, 0, 0, false, null);
            }

            var settings = options.Value;
            var events = settings.Events is { Count: > 0 } ? settings.Events : CiWatchOptions.DefaultEvents;
            var accepted = 0;
            var discarded = 0;
            var failed = 0;

            foreach (var repo in watched)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var outcome = await PollRepositoryAsync(repo, events, cancellationToken).ConfigureAwait(false);
                accepted += outcome.Accepted;
                discarded += outcome.Discarded;
                if (outcome.Failure is { RateLimited: true } rateLimit)
                {
                    LogRateLimited(repo.FullName, rateLimit.RetryAfter ?? settings.Interval);
                    return new PollCycleResult(accepted, discarded, failed + 1, true, rateLimit.RetryAfter);
                }

                if (outcome.Failure is not null)
                {
                    failed++;
                }
            }

            return new PollCycleResult(accepted, discarded, failed, false, null);
        }
        finally
        {
            Interlocked.Increment(ref _completedCycles);
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_gate.Wait(0))
        {
            _gate.Dispose();
        }

        _wake.Dispose();
    }

    private async Task<(int Accepted, int Discarded, GitHubQueryFailure? Failure)> PollRepositoryAsync(
        CiWatchedRepositoryRecord repo,
        IReadOnlyList<string> events,
        CancellationToken cancellationToken)
    {
        var cache = _caches.GetOrAdd(repo.FullName, _ => new RepoPollCache());
        var now = timeProvider.GetUtcNow();

        try
        {
            var branch = cache.Branch ?? repo.Branch ?? await source.GetDefaultBranchAsync(repo.Owner, repo.Repo, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(branch))
            {
                // Comprobar con 'main' para distinguir falta de permisos (403/404) de indisponibilidad de red.
                var probe = await source.ListRunsAsync(repo.Owner, repo.Repo, "main", "completed", events[0], null, cancellationToken).ConfigureAwait(false);
                if (probe.Status == WorkflowRunQueryStatus.Forbidden)
                {
                    cache.ETagsByEvent.Clear();
                    var msg = redactor.Redact(probe.Failure?.Reason ?? "Falta permiso de lectura de Actions.");
                    await UpdateRepositoryStatusAsync(repo.FullName, CiRepositoryStatus.MissingPermission, null, msg, now, cancellationToken).ConfigureAwait(false);
                    return (0, 0, probe.Failure);
                }

                cache.ETagsByEvent.Clear();
                var unavailReason = redactor.Redact(probe.Failure?.Reason ?? "No se pudo consultar la rama por defecto del repositorio.");
                await UpdateRepositoryStatusAsync(repo.FullName, CiRepositoryStatus.Unavailable, repo.Branch, unavailReason, now, cancellationToken).ConfigureAwait(false);
                return (0, 0, probe.Failure ?? new GitHubQueryFailure(unavailReason, false, null));
            }

            cache.Branch = branch;
            var candidates = new Dictionary<long, WorkflowRunInfo>();
            var newETags = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            GitHubQueryFailure? failure = null;
            var forbidden = false;

            foreach (var eventName in events)
            {
                cache.ETagsByEvent.TryGetValue(eventName, out var previousEtag);
                var list = await source.ListRunsAsync(repo.Owner, repo.Repo, branch, "completed", eventName, previousEtag, cancellationToken).ConfigureAwait(false);

                switch (list.Status)
                {
                    case WorkflowRunQueryStatus.NotModified:
                        newETags[eventName] = list.ETag ?? previousEtag;
                        break;

                    case WorkflowRunQueryStatus.Forbidden:
                        forbidden = true;
                        failure = list.Failure;
                        break;

                    case WorkflowRunQueryStatus.Unavailable:
                        failure = list.Failure;
                        break;

                    case WorkflowRunQueryStatus.Ok:
                        newETags[eventName] = list.ETag;
                        foreach (var run in list.Runs)
                        {
                            if (string.Equals(run.Status, "completed", StringComparison.OrdinalIgnoreCase)
                                && CiFailureRecorder.IsActionableConclusion(run.Conclusion)
                                && !CiFailureRecorder.IsCodeNetixBranch(run.HeadBranch)
                                && string.Equals(run.HeadBranch, branch, StringComparison.Ordinal))
                            {
                                candidates[run.Id] = run;
                            }
                        }
                        break;
                }

                if (forbidden || failure is { RateLimited: true })
                {
                    break;
                }
            }

            if (forbidden)
            {
                cache.ETagsByEvent.Clear();
                var reason = redactor.Redact(failure?.Reason ?? "Falta permiso de lectura de Actions.");
                await UpdateRepositoryStatusAsync(repo.FullName, CiRepositoryStatus.MissingPermission, branch, reason, now, cancellationToken).ConfigureAwait(false);
                LogMissingPermission(repo.FullName, reason);
                return (0, 0, failure);
            }

            if (failure is { RateLimited: true })
            {
                cache.ETagsByEvent.Clear();
                var reason = redactor.Redact(failure.Reason);
                await UpdateRepositoryStatusAsync(repo.FullName, CiRepositoryStatus.Unavailable, branch, reason, now, cancellationToken).ConfigureAwait(false);
                return (0, 0, failure);
            }

            var accepted = 0;
            var discarded = 0;
            var orderedCandidates = candidates.Values
                .OrderByDescending(r => r.CreatedAt)
                .ThenByDescending(r => r.Id)
                .ToList();

            foreach (var candidate in orderedCandidates)
            {
                var recordResult = await recorder.RecordAsync(repo.Owner, repo.Repo, branch, candidate, deliveryId: null, cancellationToken).ConfigureAwait(false);
                switch (recordResult.Status)
                {
                    case CiRecordStatus.Recorded when recordResult.Outcome == CiFailureOutcome.RunLaunched:
                        accepted++;
                        break;

                    case CiRecordStatus.Recorded:
                        discarded++;
                        break;

                    case CiRecordStatus.Forbidden:
                        cache.ETagsByEvent.Clear();
                        var permReason = redactor.Redact(recordResult.Failure?.Reason ?? "Falta permiso de lectura de Actions.");
                        await UpdateRepositoryStatusAsync(repo.FullName, CiRepositoryStatus.MissingPermission, branch, permReason, now, cancellationToken).ConfigureAwait(false);
                        return (accepted, discarded, recordResult.Failure);

                    case CiRecordStatus.Unavailable:
                        failure ??= recordResult.Failure ?? new GitHubQueryFailure("GitHub no responde", false, null);
                        if (failure.RateLimited)
                        {
                            cache.ETagsByEvent.Clear();
                            await UpdateRepositoryStatusAsync(repo.FullName, CiRepositoryStatus.Unavailable, branch, redactor.Redact(failure.Reason), now, cancellationToken).ConfigureAwait(false);
                            return (accepted, discarded, failure);
                        }
                        break;
                }
            }

            if (failure is not null)
            {
                cache.ETagsByEvent.Clear();
                var reason = redactor.Redact(failure.Reason);
                await UpdateRepositoryStatusAsync(repo.FullName, CiRepositoryStatus.Unavailable, branch, reason, now, cancellationToken).ConfigureAwait(false);
                return (accepted, discarded, failure);
            }

            foreach (var (eventName, etag) in newETags)
            {
                if (etag is not null)
                {
                    cache.ETagsByEvent[eventName] = etag;
                }
                else
                {
                    cache.ETagsByEvent.Remove(eventName);
                }
            }

            await UpdateRepositoryStatusAsync(repo.FullName, CiRepositoryStatus.Ok, branch, null, now, cancellationToken).ConfigureAwait(false);
            return (accepted, discarded, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            cache.ETagsByEvent.Clear();
            LogUnexpectedError(ex, repo.FullName);
            await UpdateRepositoryStatusAsync(repo.FullName, CiRepositoryStatus.Unavailable, repo.Branch, "Fallo inesperado al comprobar el CI.", now, cancellationToken).ConfigureAwait(false);
            return (0, 0, new GitHubQueryFailure("Fallo inesperado al comprobar el CI", false, null));
        }
    }

    private async Task UpdateRepositoryStatusAsync(
        string fullName,
        CiRepositoryStatus status,
        string? branch,
        string? message,
        DateTimeOffset checkedAt,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var row = await context.CiWatchedRepositories
            .FirstOrDefaultAsync(w => w.FullName == fullName, cancellationToken)
            .ConfigureAwait(false);
        if (row is null)
        {
            return;
        }

        row.Status = status;
        row.Branch = branch ?? row.Branch;
        row.Message = message;
        row.LastCheckedAt = checkedAt;
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Vigilar CI: falta permiso de Actions en {Repository}: {Reason}")]
    private partial void LogMissingPermission(string repository, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Vigilar CI: rate limit en {Repository}; el siguiente ciclo espera {Wait}.")]
    private partial void LogRateLimited(string repository, TimeSpan wait);

    [LoggerMessage(Level = LogLevel.Error, Message = "Vigilar CI: fallo inesperado al sondear {Repository}.")]
    private partial void LogUnexpectedError(Exception exception, string repository);

    private sealed class RepoPollCache
    {
        public string? Branch { get; set; }

        public Dictionary<string, string> ETagsByEvent { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
