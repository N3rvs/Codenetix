using CodeNetix.Contracts;
using CodeNetix.Host.Configuration;

namespace CodeNetix.Host.Features.GetHealth;

/// <summary>
/// <c>GET /api/health</c>. Anónimo por decisión: lo usa el <c>HEALTHCHECK</c> de la imagen.
/// <see cref="Route"/> es la única excepción de <see cref="Access.AdminTokenMiddleware"/> (historia 1.3).
/// <c>Starting</c> → 503; <c>Ready</c> y <c>Diagnostic</c> → 200 (en diagnóstico la instancia está viva).
/// </summary>
internal static class GetHealthEndpoint
{
    public const string Route = "/api/health";

    public static IEndpointRouteBuilder MapGetHealth(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapMethods(Route, [HttpMethods.Get, HttpMethods.Head], (InstanceHealth health) =>
            {
                var (status, reasons, details) = health.ReadWithDetails();
                var body = new HealthResponse(status.ToString(), reasons, details);
                return status == InstanceHealthStatus.Starting
                    ? Results.Json(body, statusCode: StatusCodes.Status503ServiceUnavailable)
                    : Results.Ok(body);
            })
            .WithName("GetHealth")
            .Produces<HealthResponse>();

        return endpoints;
    }
}

internal sealed record HealthResponse(
    string Status,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<InstanceHealthReason> Details);
