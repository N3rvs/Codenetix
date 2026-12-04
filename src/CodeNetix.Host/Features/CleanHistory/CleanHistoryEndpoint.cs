using CodeNetix.Contracts;

namespace CodeNetix.Host.Features.CleanHistory;

/// <summary>
/// Borrado del historial (historia 10.2), protegido por <c>admin-token</c> como todo <c>/api</c>. Borra solo datos locales de
/// CodeNetix: <b>nunca toca GitHub</b> (no cierra PRs, no borra ramas ni comentarios).
/// <list type="bullet">
/// <item><c>DELETE /api/runs/{id}</c>: una Ejecución terminada (404 si no existe; 409 si sigue en marcha).</item>
/// <item><c>DELETE /api/runs?olderThanDays=N&amp;dryRun=bool</c>: limpieza masiva de Ejecuciones terminadas (todas si no hay <c>olderThanDays</c>).</item>
/// <item><c>DELETE /api/events/ignored/{id}</c> y <c>DELETE /api/events/ignored?…</c>: Eventos ignorados.</item>
/// <item><c>DELETE /api/ci/failures/{id}</c> y <c>DELETE /api/ci/failures?…</c>: fallos de CI registrados.</item>
/// </list>
/// Con <c>dryRun=true</c> la limpieza masiva no borra nada y devuelve cuántos se borrarían (para pedir confirmación).
/// </summary>
internal static class CleanHistoryEndpoint
{
    public const string RunRoute = "/api/runs/{id}";
    public const string RunsRoute = "/api/runs";
    public const string IgnoredEventRoute = "/api/events/ignored/{id}";
    public const string IgnoredEventsRoute = "/api/events/ignored";
    public const string CiFailureRoute = "/api/ci/failures/{id}";
    public const string CiFailuresRoute = "/api/ci/failures";

    public static IEndpointRouteBuilder MapCleanHistory(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapDelete(RunRoute, DeleteRunAsync)
            .WithName("DeleteRun")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        endpoints.MapDelete(RunsRoute, CleanRunsAsync)
            .WithName("CleanRuns")
            .Produces<CleanupResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest);

        endpoints.MapDelete(IgnoredEventRoute, DeleteIgnoredEventAsync)
            .WithName("DeleteIgnoredEvent")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        endpoints.MapDelete(IgnoredEventsRoute, CleanIgnoredEventsAsync)
            .WithName("CleanIgnoredEvents")
            .Produces<CleanupResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest);

        endpoints.MapDelete(CiFailureRoute, DeleteCiFailureAsync)
            .WithName("DeleteCiFailure")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound);
        endpoints.MapDelete(CiFailuresRoute, CleanCiFailuresAsync)
            .WithName("CleanCiFailures")
            .Produces<CleanupResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest);
        return endpoints;
    }

    private static async Task<IResult> DeleteRunAsync(HttpContext context, string id, IRunHistory history, CancellationToken cancellationToken) =>
        ToResult(context, "No se puede borrar la Ejecución", await history.DeleteAsync(id, cancellationToken));

    private static async Task<IResult> CleanRunsAsync(
        HttpContext context, int? olderThanDays, bool? dryRun, IRunHistory history, CancellationToken cancellationToken) =>
        TryGetAge(context, olderThanDays, out var age, out var invalid)
            ? ToResponse(await history.CleanupAsync(age, dryRun ?? false, cancellationToken))
            : invalid!;

    private static async Task<IResult> DeleteIgnoredEventAsync(HttpContext context, string id, IIgnoredEventHistory history, CancellationToken cancellationToken) =>
        Guid.TryParse(id, out var eventId)
            ? ToResult(context, "No se puede borrar el Evento", await history.DeleteAsync(eventId, cancellationToken))
            : ToResult(context, "No se puede borrar el Evento", new HistoryDeleteResult(HistoryDeleteOutcome.NotFound, "No existe ningún Evento con ese id."));

    private static async Task<IResult> CleanIgnoredEventsAsync(
        HttpContext context, int? olderThanDays, bool? dryRun, IIgnoredEventHistory history, CancellationToken cancellationToken) =>
        TryGetAge(context, olderThanDays, out var age, out var invalid)
            ? ToResponse(await history.CleanupAsync(age, dryRun ?? false, cancellationToken))
            : invalid!;

    private static async Task<IResult> DeleteCiFailureAsync(HttpContext context, string id, ICiFailureHistory history, CancellationToken cancellationToken) =>
        Guid.TryParse(id, out var failureId)
            ? ToResult(context, "No se puede borrar el fallo de CI", await history.DeleteAsync(failureId, cancellationToken))
            : ToResult(context, "No se puede borrar el fallo de CI", new HistoryDeleteResult(HistoryDeleteOutcome.NotFound, "No existe ningún fallo de CI con ese id."));

    private static async Task<IResult> CleanCiFailuresAsync(
        HttpContext context, int? olderThanDays, bool? dryRun, ICiFailureHistory history, CancellationToken cancellationToken) =>
        TryGetAge(context, olderThanDays, out var age, out var invalid)
            ? ToResponse(await history.CleanupAsync(age, dryRun ?? false, cancellationToken))
            : invalid!;

    private static bool TryGetAge(HttpContext context, int? olderThanDays, out TimeSpan? age, out IResult? invalid)
    {
        age = null;
        invalid = null;
        if (olderThanDays is null)
        {
            return true;
        }

        if (olderThanDays is <= 0 or > 36500)
        {
            invalid = Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Petición no válida",
                detail: "'olderThanDays' debe ser un número de días mayor que 0.",
                instance: context.Request.Path);
            return false;
        }

        age = TimeSpan.FromDays(olderThanDays.Value);
        return true;
    }

    private static IResult ToResponse(HistoryCleanupResult result) => Results.Ok(new CleanupResponse(result.Count, result.DryRun));

    private static IResult ToResult(HttpContext context, string conflictTitle, HistoryDeleteResult result) => result.Outcome switch
    {
        HistoryDeleteOutcome.Deleted => Results.NoContent(),
        HistoryDeleteOutcome.NotFound => Results.Problem(
            statusCode: StatusCodes.Status404NotFound,
            title: "Recurso no encontrado",
            detail: result.Detail,
            instance: context.Request.Path),
        HistoryDeleteOutcome.Conflict => Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: conflictTitle,
            detail: result.Detail,
            instance: context.Request.Path),
        _ => throw new InvalidOperationException($"Resultado de borrado desconocido: {result.Outcome}."),
    };
}

/// <param name="Count">Elementos borrados; con <paramref name="DryRun"/>, los que se borrarían.</param>
/// <param name="DryRun"><c>true</c> si solo se ha contado.</param>
internal sealed record CleanupResponse(int Count, bool DryRun);
