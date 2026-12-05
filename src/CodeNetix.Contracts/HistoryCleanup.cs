namespace CodeNetix.Contracts;

/// <summary>Desenlace de borrar un elemento concreto del historial (historia 10.2).</summary>
public enum HistoryDeleteOutcome
{
    Deleted,
    NotFound,

    /// <summary>Existe, pero ahora mismo no se puede borrar (una Ejecución en marcha, un Evento que no está ignorado).</summary>
    Conflict,
}

/// <summary>Resultado de borrar un elemento; <see cref="Detail"/> explica el motivo si no se borró.</summary>
public sealed record HistoryDeleteResult(HistoryDeleteOutcome Outcome, string? Detail = null);

/// <summary>
/// Resultado de una limpieza masiva: cuántos elementos se han borrado, o cuántos se borrarían si <see cref="DryRun"/>.
/// </summary>
public sealed record HistoryCleanupResult(int Count, bool DryRun);

/// <summary>
/// Borrado del historial de Ejecuciones (historia 10.2; lo implementa Pipeline). Solo se borran las terminadas
/// (<c>PullRequestCreated</c>, <c>Failed</c>, <c>Cancelled</c>). Nunca toca GitHub: ni cierra PRs ni borra ramas.
/// </summary>
public interface IRunHistory
{
    /// <summary>Borra una Ejecución terminada (GUID o <c>shortId</c>) con todo lo suyo: Eventos, salida del terminal, veredictos, costes…</summary>
    Task<HistoryDeleteResult> DeleteAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// Borra las Ejecuciones terminadas cuya última actividad es anterior a <paramref name="olderThan"/> (todas las terminadas si
    /// es <c>null</c>). Con <paramref name="dryRun"/> solo cuenta.
    /// </summary>
    Task<HistoryCleanupResult> CleanupAsync(TimeSpan? olderThan, bool dryRun, CancellationToken cancellationToken);
}

/// <summary>
/// Datos de otros módulos que cuelgan de una Ejecución (avisos en la issue, PR publicado, Evento de origen…). Lo implementa
/// cada módulo que guarde algo por <c>runId</c>; Pipeline lo invoca antes de borrar la Ejecución para no dejar huérfanos.
/// </summary>
public interface IRunDataPurger
{
    Task PurgeRunsAsync(IReadOnlyCollection<Guid> runIds, CancellationToken cancellationToken);
}

/// <summary>Borrado de Eventos ignorados (historia 10.2; lo implementa Ingestion).</summary>
public interface IIgnoredEventHistory
{
    Task<HistoryDeleteResult> DeleteAsync(Guid eventId, CancellationToken cancellationToken);

    /// <summary>Borra los Eventos ignorados recibidos antes de <paramref name="olderThan"/> (todos si es <c>null</c>).</summary>
    Task<HistoryCleanupResult> CleanupAsync(TimeSpan? olderThan, bool dryRun, CancellationToken cancellationToken);
}

/// <summary>Borrado de fallos de CI registrados (historia 10.2; lo implementa Ingestion).</summary>
public interface ICiFailureHistory
{
    Task<HistoryDeleteResult> DeleteAsync(Guid failureId, CancellationToken cancellationToken);

    /// <summary>Borra los fallos detectados antes de <paramref name="olderThan"/> (todos si es <c>null</c>).</summary>
    Task<HistoryCleanupResult> CleanupAsync(TimeSpan? olderThan, bool dryRun, CancellationToken cancellationToken);
}
