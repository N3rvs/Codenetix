using System.Security.Cryptography;
using System.Text;
using CodeNetix.Host.Features.Auth;
using CodeNetix.Host.Features.GetHealth;
using Microsoft.Net.Http.Headers;

namespace CodeNetix.Host.Access;

/// <summary>
/// Único middleware de autenticación (AD-17, historia 10.6): <c>/api/**</c>, <c>/hubs/**</c> y <c>/openapi/**</c>
/// exigen <c>Authorization: Bearer &lt;admin-token&gt;</c> (o <c>?access_token=</c> solo en <c>/hubs/**</c>) o una
/// cookie de sesión de GitHub firmada con Data Protection (con verificación de lista de acceso y anti-CSRF en
/// métodos que modifican estado). Excepciones anónimas: <c>GET /api/health</c>, las vueltas de GitHub App y los
/// endpoints de inicio/estado de sesión (<c>/api/auth/session</c>, <c>/api/auth/github/*</c>).
/// </summary>
internal sealed class AdminTokenMiddleware(
    RequestDelegate next,
    AdminTokenStore tokenStore,
    GitHubSessionService sessionService,
    PanelAccessPolicyStore policyStore)
{
    public const string ApiPrefix = "/api";
    public const string HubsPrefix = "/hubs";
    public const string OpenApiPrefix = "/openapi";
    public const string BearerScheme = "Bearer";
    public const string AccessTokenQueryKey = "access_token";

    public Task InvokeAsync(HttpContext context)
    {
        if (!RequiresToken(context.Request))
        {
            // Para rutas anónimas (p. ej. /api/auth/logout), si llega cookie de sesión en un método mutante, validar CSRF.
            if (IsStateChangingMethod(context.Request.Method)
                && sessionService.TryReadSession(context.Request, out _)
                && !GitHubSessionService.ValidateCsrf(context.Request))
            {
                return ForbiddenAsync(context, "Token anti-CSRF ausente o no válido.");
            }
            return next(context);
        }

        if (IsAuthorized(context.Request, tokenStore.EffectiveToken))
        {
            context.Items[GitHubSessionService.AuthMethodItemKey] = "token";
            return next(context);
        }

        if (sessionService.TryReadSession(context.Request, out var session) && session is not null)
        {
            if (session.IsSetupSession)
            {
                if (IsStateChangingMethod(context.Request.Method)
                    && !IsHubNegotiate(context.Request)
                    && !GitHubSessionService.ValidateCsrf(context.Request))
                {
                    return ForbiddenAsync(context, "Token anti-CSRF ausente o no válido.");
                }

                sessionService.RenewSessionIfNeeded(context, session);
                context.Items[GitHubSessionService.AuthMethodItemKey] = "setup";
                context.Items[GitHubSessionService.GitHubSessionItemKey] = session;
                return next(context);
            }

            var policy = policyStore.GetPolicy();
            if (!policyStore.IsUserAllowed(session.Login, session.IsOrgMember))
            {
                GitHubSessionService.ClearSession(context);
                return ForbiddenAsync(context, PanelAccessPolicyStore.AccessDeniedMessage(policy.OwnerLogin));
            }

            if (IsStateChangingMethod(context.Request.Method)
                && !IsHubNegotiate(context.Request)
                && !GitHubSessionService.ValidateCsrf(context.Request))
            {
                return ForbiddenAsync(context, "Token anti-CSRF ausente o no válido.");
            }

            sessionService.RenewSessionIfNeeded(context, session);
            context.Items[GitHubSessionService.AuthMethodItemKey] = "github";
            context.Items[GitHubSessionService.GitHubSessionItemKey] = session;
            return next(context);
        }

        return ChallengeAsync(context);
    }

    internal static bool RequiresToken(HttpRequest request)
    {
        var path = request.Path;
        if (!path.StartsWithSegments(ApiPrefix, StringComparison.OrdinalIgnoreCase)
            && !path.StartsWithSegments(HubsPrefix, StringComparison.OrdinalIgnoreCase)
            && !path.StartsWithSegments(OpenApiPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var isAnonymousHealth = (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
            && IsPath(path.Value, GetHealthEndpoint.Route);

        // Historia 9.1: las dos vueltas desde GitHub llegan del navegador sin admin-token; las protege el state de un
        // solo uso (callback) y la comprobación con JWT (installed). Solo GET y solo esas dos rutas exactas.
        var isGitHubReturn = HttpMethods.IsGet(request.Method)
            && (IsPath(path.Value, Configuration.GitHubConnectionService.CallbackRoute)
                || IsPath(path.Value, Configuration.GitHubConnectionService.InstalledRoute));

        // Historia 10.6: estado de sesión, inicio de login con GitHub, callback OAuth y cierre de sesión.
        var isAuthAnonymous = (HttpMethods.IsGet(request.Method)
                && (IsPath(path.Value, AuthEndpoint.SessionRoute)
                    || IsPath(path.Value, AuthEndpoint.GitHubLoginRoute)
                    || IsPath(path.Value, AuthEndpoint.GitHubCallbackRoute)))
            || (HttpMethods.IsPost(request.Method) && IsPath(path.Value, AuthEndpoint.LogoutRoute));

        return !isAnonymousHealth && !isGitHubReturn && !isAuthAnonymous;
    }

    /// <summary>
    /// <c>POST /hubs/&lt;hub&gt;/negotiate</c> (ruta exacta, un solo segmento de hub): no cambia estado, así que no exige
    /// anti-CSRF (el cliente de SignalR no puede añadir la cabecera de forma fiable). Sigue exigiendo sesión válida.
    /// </summary>
    private static bool IsHubNegotiate(HttpRequest request)
    {
        if (!HttpMethods.IsPost(request.Method))
        {
            return false;
        }

        var path = request.Path.Value;
        if (path is null)
        {
            return false;
        }

        var segments = path.Trim('/').Split('/');
        return segments.Length == 3
            && string.Equals(segments[0], HubsPrefix.TrimStart('/'), StringComparison.OrdinalIgnoreCase)
            && segments[1].Length > 0
            && string.Equals(segments[2], "negotiate", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStateChangingMethod(string method) =>
        HttpMethods.IsPost(method)
        || HttpMethods.IsPut(method)
        || HttpMethods.IsDelete(method)
        || HttpMethods.IsPatch(method);

    /// <summary><paramref name="route"/> con, como mucho, una barra final (sin distinguir mayúsculas).</summary>
    private static bool IsPath(string? path, string route)
    {
        if (path is null)
        {
            return false;
        }

        var trimmed = path.EndsWith('/') ? path[..^1] : path;
        return string.Equals(trimmed, route, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsAuthorized(HttpRequest request, string? expectedToken)
    {
        if (string.IsNullOrEmpty(expectedToken))
        {
            return false; // Sin token cargado se deniega todo.
        }

        if (TryExtractBearerToken(request, out var bearerToken))
        {
            return TokenEquals(bearerToken, expectedToken);
        }

        // AD-17: solo /hubs/** admite ?access_token=<token> (nunca /api/** ni /openapi/**).
        if (request.Path.StartsWithSegments(HubsPrefix, StringComparison.OrdinalIgnoreCase)
            && TryExtractQueryAccessToken(request, out var queryToken))
        {
            return TokenEquals(queryToken, expectedToken);
        }

        return false;
    }

    private static bool TryExtractBearerToken(HttpRequest request, out string token)
    {
        token = string.Empty;
        var headers = request.Headers.Authorization;
        if (headers.Count != 1 || headers[0] is not { } header)
        {
            return false;
        }

        var separator = header.IndexOf(' ', StringComparison.Ordinal);
        if (separator <= 0
            || !header.AsSpan(0, separator).Equals(BearerScheme, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var presented = header.AsSpan(separator + 1).Trim();
        if (presented.IsEmpty)
        {
            return false;
        }

        token = presented.ToString();
        return true;
    }

    private static bool TryExtractQueryAccessToken(HttpRequest request, out string token)
    {
        token = string.Empty;
        if (!request.Query.TryGetValue(AccessTokenQueryKey, out var values)
            || values.Count != 1
            || values[0] is not { } raw)
        {
            return false;
        }

        var presented = raw.AsSpan().Trim();
        if (presented.IsEmpty)
        {
            return false;
        }

        token = presented.ToString();
        return true;
    }

    private static bool TokenEquals(string presented, string expectedToken)
    {
        // Comparación en tiempo constante sobre resúmenes de igual longitud: tampoco se filtra la longitud.
        Span<byte> presentedHash = stackalloc byte[SHA256.HashSizeInBytes];
        Span<byte> expectedHash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(presented), presentedHash);
        SHA256.HashData(Encoding.UTF8.GetBytes(expectedToken), expectedHash);
        return CryptographicOperations.FixedTimeEquals(presentedHash, expectedHash);
    }

    private static Task ChallengeAsync(HttpContext context)
    {
        context.Response.Headers[HeaderNames.WWWAuthenticate] = BearerScheme;
        return Results.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "Se requiere iniciar sesión",
                detail: "Inicia sesión con GitHub o envía la cabecera 'Authorization: Bearer <admin-token>'.")
            .ExecuteAsync(context);
    }

    private static Task ForbiddenAsync(HttpContext context, string detail) =>
        Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Acceso denegado",
                detail: detail)
            .ExecuteAsync(context);
}
