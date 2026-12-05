using CodeNetix.Contracts;
using CodeNetix.Pipeline.Data;
using Microsoft.EntityFrameworkCore;

namespace CodeNetix.Pipeline.Features.CleanHistory;

/// <summary>
/// Implementación de <see cref="IRunHistory"/> (historia 10.2). Primero pide a los demás módulos que borren lo suyo
/// (<see cref="IRunDataPurger"/>) y después borra la Ejecución; los Eventos (también la salida del terminal), la Especificación,
/// el informe de tests, las Etapas, los veredictos y los costes se van en cascada. Si algo falla a medias, queda una Ejecución
/// sin datos colgando, nunca datos sin Ejecución. Solo borra filas locales: nunca toca GitHub.
/// </summary>
internal sealed class RunHistory(
    IDbContextFactory<PipelineDbContext> contextFactory,
    IEnumerable<IRunDataPurger> purgers,
    TimeProvider timeProvider) : IRunHistory
{
    public async Task<HistoryDeleteResult> DeleteAsync(string id, CancellationToken cancellationToken)
    {
        var trimmed = id?.Trim() ?? string.Empty;
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        IQueryable<Domain.PipelineRun> query;
        if (Guid.TryParse(trimmed, out var runId))
        {
            query = context.Runs.Where(r => r.Id == runId);
        }
        else if (trimmed.Length == 8 && trimmed.All(Uri.IsHexDigit))
        {
            var shortId = trimmed.ToLowerInvariant();
            query = context.Runs.Where(r => r.ShortId == shortId);
        }
        else
        {
            return NotFound();
        }

        var run = await query.AsNoTracking()
            .Select(r => new { r.Id, r.ShortId, r.State })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (run is null)
        {
            return NotFound();
        }

        if (!run.State.IsTerminal())
        {
            return new HistoryDeleteResult(
                HistoryDeleteOutcome.Conflict,
                $"La Ejecución #{run.ShortId} sigue en marcha ({run.State}). Cancélala y, cuando termine, podrás borrarla.");
        }

        await PurgeAsync(context, [run.Id], cancellationToken).ConfigureAwait(false);
        return new HistoryDeleteResult(HistoryDeleteOutcome.Deleted);
    }

    public async Task<HistoryCleanupResult> CleanupAsync(TimeSpan? olderThan, bool dryRun, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var query = context.Runs.Where(r => TerminalStates.Contains(r.State));
        if (olderThan is { } age)
        {
            var cutoff = timeProvider.GetUtcNow() - age;
            query = query.Where(r => r.UpdatedAt < cutoff);
        }

        var ids = await query.Select(r => r.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (!dryRun && ids.Count > 0)
        {
            await PurgeAsync(context, ids, cancellationToken).ConfigureAwait(false);
        }

        return new HistoryCleanupResult(ids.Count, dryRun);
    }

    private static readonly RunState[] TerminalStates = [RunState.PullRequestCreated, RunState.Failed, RunState.Cancelled];

    private static HistoryDeleteResult NotFound() =>
        new(HistoryDeleteOutcome.NotFound, "No existe ninguna Ejecución con ese id (GUID o shortId de 8 caracteres).");

    private async Task PurgeAsync(PipelineDbContext context, IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken)
    {
        foreach (var chunk in runIds.Chunk(500))
        {
            foreach (var purger in purgers)
            {
                await purger.PurgeRunsAsync(chunk, cancellationToken).ConfigureAwait(false);
            }

            // Una Ejecución terminada no vuelve a cambiar de estado; el filtro evita borrar una que se haya reabierto.
            await context.Runs
                .Where(r => chunk.Contains(r.Id) && TerminalStates.Contains(r.State))
                .ExecuteDeleteAsync(cancellationToken)
                .ConfigureAwait(false);
        }
    }
}
