using CodeNetix.Contracts;
using CodeNetix.GitHub.Data;
using Microsoft.EntityFrameworkCore;

namespace CodeNetix.GitHub.Features.CleanHistory;

/// <summary>
/// Borra de <c>gh_notifications</c> y <c>gh_pull_requests</c> lo que cuelga de Ejecuciones borradas (historia 10.2).
/// Solo borra filas de la base de datos local: no cierra PRs, no borra ramas ni comentarios en GitHub.
/// </summary>
internal sealed class GitHubRunDataPurger(IDbContextFactory<GitHubDbContext> contextFactory) : IRunDataPurger
{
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
            await context.Notifications.Where(n => chunk.Contains(n.RunId)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
            await context.PullRequests.Where(p => chunk.Contains(p.RunId)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
