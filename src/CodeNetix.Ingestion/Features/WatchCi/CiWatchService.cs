using CodeNetix.Contracts;
using CodeNetix.Ingestion.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace CodeNetix.Ingestion.Features.WatchCi;

/// <summary>
/// Gestión de los repositorios vigilados («Vigilar CI») y consulta de los fallos de CI detectados para el Panel
/// (historia 9.4).
/// </summary>
internal sealed class CiWatchService(
    IDbContextFactory<IngestionDbContext> contextFactory,
    TimeProvider timeProvider,
    CiWatchPoller? poller = null) : ICiWatchService
{
    private const int SqliteConstraint = 19;

    public async Task<IReadOnlyList<CiWatchedRepository>> ListWatchedAsync(CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var rows = await context.CiWatchedRepositories
            .AsNoTracking()
            .OrderBy(w => w.FullName)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return [.. rows.Select(r => r.ToInfo())];
    }

    public async Task SetWatchedAsync(string owner, string repo, bool watched, CancellationToken cancellationToken)
    {
        if (!GitHubObjectKey.IsName(owner) || !GitHubObjectKey.IsName(repo))
        {
            throw new ArgumentException("El repositorio debe tener un owner y un nombre de GitHub válidos.", nameof(repo));
        }

        var normalizedOwner = owner.Trim().ToLowerInvariant();
        var normalizedRepo = repo.Trim().ToLowerInvariant();
        var fullName = $"{normalizedOwner}/{normalizedRepo}";

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var existing = await context.CiWatchedRepositories
            .FirstOrDefaultAsync(w => w.FullName == fullName, cancellationToken)
            .ConfigureAwait(false);

        if (!watched)
        {
            if (existing is not null)
            {
                context.CiWatchedRepositories.Remove(existing);
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            poller?.ForgetRepository(fullName);
            return;
        }

        if (existing is null)
        {
            var now = timeProvider.GetUtcNow();
            context.CiWatchedRepositories.Add(new CiWatchedRepositoryRecord
            {
                Id = Guid.CreateVersion7(now),
                FullName = fullName,
                Owner = normalizedOwner,
                Repo = normalizedRepo,
                WatchedSince = now,
                Status = CiRepositoryStatus.Pending,
            });
            try
            {
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqliteException { SqliteErrorCode: SqliteConstraint })
            {
                // Petición concurrente idempotente.
                context.ChangeTracker.Clear();
            }
        }

        poller?.RequestImmediateCheck();
    }

    public async Task<IReadOnlyList<CiFailureInfo>> ListFailuresAsync(int max, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(max);
        var bounded = Math.Min(max, 200);

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var failures = await context.CiFailures
            .AsNoTracking()
            .OrderByDescending(f => f.DetectedAt)
            .ThenByDescending(f => f.Id)
            .Take(bounded)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (failures.Count == 0)
        {
            return [];
        }

        var eventIds = failures
            .Where(f => f.EventId.HasValue)
            .Select(f => f.EventId!.Value)
            .Distinct()
            .ToList();

        Dictionary<Guid, Guid?> runIdsByEvent = [];
        if (eventIds.Count > 0)
        {
            var events = await context.Events
                .AsNoTracking()
                .Where(e => eventIds.Contains(e.Id))
                .Select(e => new { e.Id, e.RunId })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            runIdsByEvent = events.ToDictionary(e => e.Id, e => e.RunId);
        }

        return [.. failures.Select(f => f.ToInfo(f.EventId is { } evId && runIdsByEvent.TryGetValue(evId, out var runId) ? runId : null))];
    }
}
