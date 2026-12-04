using CodeNetix.Contracts;
using CodeNetix.Ingestion.Data;
using Microsoft.EntityFrameworkCore;

namespace CodeNetix.Ingestion.Features.CleanHistory;

/// <summary>
/// Borrado del historial de Ingestion (historia 10.2): Eventos ignorados y fallos de CI registrados, y limpieza de lo que
/// cuelga de las Ejecuciones que borra Pipeline. Nunca toca GitHub.
/// </summary>
internal sealed class IngestionHistory(
    IDbContextFactory<IngestionDbContext> contextFactory,
    TimeProvider timeProvider) : IIgnoredEventHistory, ICiFailureHistory, IRunDataPurger
{
    async Task<HistoryDeleteResult> IIgnoredEventHistory.DeleteAsync(Guid eventId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var status = await context.Events
            .Where(e => e.Id == eventId)
            .Select(e => (EventStatus?)e.Status)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        if (status is null)
        {
            return new HistoryDeleteResult(HistoryDeleteOutcome.NotFound, "No existe ningún Evento con ese id.");
        }

        if (status != EventStatus.Ignored)
        {
            return new HistoryDeleteResult(HistoryDeleteOutcome.Conflict, "Solo se pueden borrar Eventos ignorados.");
        }

        await DeleteIgnoredAsync(context, [eventId], cancellationToken).ConfigureAwait(false);
        return new HistoryDeleteResult(HistoryDeleteOutcome.Deleted);
    }

    async Task<HistoryCleanupResult> IIgnoredEventHistory.CleanupAsync(TimeSpan? olderThan, bool dryRun, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var query = context.Events.Where(e => e.Status == EventStatus.Ignored);
        if (olderThan is { } age)
        {
            var cutoff = timeProvider.GetUtcNow() - age;
            query = query.Where(e => e.ReceivedAt < cutoff);
        }

        var ids = await query.Select(e => e.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (!dryRun && ids.Count > 0)
        {
            await DeleteIgnoredAsync(context, ids, cancellationToken).ConfigureAwait(false);
        }

        return new HistoryCleanupResult(ids.Count, dryRun);
    }

    async Task<HistoryDeleteResult> ICiFailureHistory.DeleteAsync(Guid failureId, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var deleted = await context.CiFailures
            .Where(f => f.Id == failureId)
            .ExecuteDeleteAsync(cancellationToken)
            .ConfigureAwait(false);

        return deleted == 0
            ? new HistoryDeleteResult(HistoryDeleteOutcome.NotFound, "No existe ningún fallo de CI con ese id.")
            : new HistoryDeleteResult(HistoryDeleteOutcome.Deleted);
    }

    async Task<HistoryCleanupResult> ICiFailureHistory.CleanupAsync(TimeSpan? olderThan, bool dryRun, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        IQueryable<CiFailureRecord> query = context.CiFailures;
        if (olderThan is { } age)
        {
            var cutoff = timeProvider.GetUtcNow() - age;
            query = query.Where(f => f.DetectedAt < cutoff);
        }

        if (dryRun)
        {
            return new HistoryCleanupResult(await query.CountAsync(cancellationToken).ConfigureAwait(false), DryRun: true);
        }

        return new HistoryCleanupResult(await query.ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false), DryRun: false);
    }

    /// <summary>
    /// Una Ejecución borrada no deja referencias colgando: el Evento que la originó se conserva (así la misma issue o el mismo
    /// fallo no vuelven a lanzar otra Ejecución sola) pero ya no apunta a ella.
    /// </summary>
    public async Task PurgeRunsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runIds);
        if (runIds.Count == 0)
        {
            return;
        }

        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        foreach (var chunk in runIds.Chunk(500))
        {
            await context.Events
                .Where(e => e.RunId != null && chunk.Contains(e.RunId.Value))
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.RunId, (Guid?)null), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static async Task DeleteIgnoredAsync(IngestionDbContext context, IReadOnlyCollection<Guid> eventIds, CancellationToken cancellationToken)
    {
        foreach (var chunk in eventIds.Chunk(500))
        {
            // Los fallos de CI que apuntaban a estos Eventos se conservan, sin enlace.
            await context.CiFailures
                .Where(f => f.EventId != null && chunk.Contains(f.EventId.Value))
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.EventId, (Guid?)null), cancellationToken)
                .ConfigureAwait(false);
            await context.Events
                .Where(e => e.Status == EventStatus.Ignored && chunk.Contains(e.Id))
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);
        }
    }
}
