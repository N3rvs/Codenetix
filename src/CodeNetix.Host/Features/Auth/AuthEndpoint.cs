using CodeNetix.Contracts;
using CodeNetix.GitHub;
using CodeNetix.Host.Access;
using CodeNetix.Host.Configuration;
using Microsoft.AspNetCore.WebUtilities;

namespace CodeNetix.Host.Features.Auth;

/// <summary>
/// Inicio de sesión con GitHub (OAuth user-to-server con PKCE y <c>state</c>), sesión en cookie HttpOnly firmada
/// con Data Protection y gestión de usuarios permitidos (historia 10.6).
/// </summary>
internal static class AuthEndpoint
{
    public const string SessionRoute = "/api/auth/session";
    public const string GitHubLoginRoute = "/api/auth/github/login";
    public const string GitHubCallbackRoute = "/api/auth/github/callback";
    public const string ConfirmRedirectUriRoute = "/api/auth/github/confirm-redirect-uri";
    public const string LogoutRoute = "/api/auth/logout";
    public const string AccessPolicyRoute = "/api/auth/access";

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(SessionRoute, HandleGetSession)
            .WithName("GetAuthSession")
            .Produces<AuthSessionResponse>();

        endpoints.MapGet(GitHubLoginRoute, HandleGitHubLogin)
            .WithName("StartGitHubLogin")
            .Produces(StatusCodes.Status302Found)
            .ProducesProblem(StatusCodes.Status409Conflict);

        endpoints.MapGet(GitHubCallbackRoute, HandleGitHubCallbackAsync)
            .WithName("GitHubAuthCallback")
            .Produces(StatusCodes.Status302Found)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        endpoints.MapPost(ConfirmRedirectUriRoute, HandleConfirmRedirectUriAsync)
            .WithName("ConfirmGitHubRedirectUri")
            .Produces(StatusCodes.Status204NoContent);

        endpoints.MapPost(LogoutRoute, HandleLogout)
            .WithName("Logout")
            .Produces(StatusCodes.Status204NoContent);

        endpoints.MapGet(AccessPolicyRoute, HandleGetAccessPolicy)
            .WithName("GetAccessPolicy")
            .Produces<AccessPolicyResponse>();

        endpoints.MapPut(AccessPolicyRoute, HandleUpdateAccessPolicy)
            .WithName("UpdateAccessPolicy")
            .Produces<AccessPolicyResponse>()
            .ProducesProblem(StatusCodes.Status403Forbidden);

        return endpoints;
    }

    private static IResult HandleGetSession(
        HttpContext context,
        AdminTokenStore tokenStore,
        GitHubSessionService sessionService,
        PanelSecretStore secretStore,
        PanelAccessPolicyStore policyStore,
        SetupCodeService setupCodeService,
        GitHubConnectionService gitHubConnection)
    {
        var app = secretStore.Current.GitHubApp;
        var githubConnected = app is not null;
        var policy = policyStore.GetPolicy();
        var setupAvailable = setupCodeService.IsSetupEligible();
        var redirectMismatch = app is not null && !GitHubConnectionService.IsRedirectUriValid(app, context.Request);
        var expectedRedirectUri = redirectMismatch ? BuildCallbackUrl(context.Request) : null;
        var appSettingsUrl = redirectMismatch && app is not null ? gitHubConnection.SettingsUrlOf(app) : null;

        if (AdminTokenMiddleware.IsAuthorized(context.Request, tokenStore.EffectiveToken))
        {
            return Results.Ok(new AuthSessionResponse(
                Authenticated: true,
                Method: "token",
                GitHubConnected: githubConnected,
                OwnerLogin: policy.OwnerLogin,
                User: null,
                CsrfToken: null,
                IsSetupSession: false,
                SetupAvailable: setupAvailable,
                RedirectUriMismatch: redirectMismatch,
                ExpectedRedirectUri: expectedRedirectUri,
                AppSettingsUrl: appSettingsUrl));
        }

        if (sessionService.TryReadSession(context.Request, out var session) && session is not null)
        {
            if (session.IsSetupSession)
            {
                var setupCsrf = sessionService.EnsureCsrfToken(context, session.ExpiresAt);
                return Results.Ok(new AuthSessionResponse(
                    Authenticated: true,
                    Method: "setup",
                    GitHubConnected: githubConnected,
                    OwnerLogin: policy.OwnerLogin,
                    User: null,
                    CsrfToken: setupCsrf,
                    IsSetupSession: true,
                    SetupAvailable: setupAvailable,
                    RedirectUriMismatch: redirectMismatch,
                    ExpectedRedirectUri: expectedRedirectUri,
                    AppSettingsUrl: appSettingsUrl));
            }

            if (policyStore.IsUserAllowed(session.Login, session.IsOrgMember))
            {
                var csrf = sessionService.EnsureCsrfToken(context, session.ExpiresAt);
                var user = new AuthUserResponse(
                    session.Login,
                    session.Id,
                    session.AvatarUrl,
                    policyStore.IsOwner(session.Login));

                return Results.Ok(new AuthSessionResponse(
                    Authenticated: true,
                    Method: "github",
                    GitHubConnected: githubConnected,
                    OwnerLogin: policy.OwnerLogin,
                    User: user,
                    CsrfToken: csrf,
                    IsSetupSession: false,
                    SetupAvailable: setupAvailable,
                    RedirectUriMismatch: redirectMismatch,
                    ExpectedRedirectUri: expectedRedirectUri,
                    AppSettingsUrl: appSettingsUrl));
            }
        }

        return Results.Ok(new AuthSessionResponse(
            Authenticated: false,
            Method: "none",
            GitHubConnected: githubConnected,
            OwnerLogin: policy.OwnerLogin,
            User: null,
            CsrfToken: null,
            IsSetupSession: false,
            SetupAvailable: setupAvailable,
            RedirectUriMismatch: redirectMismatch,
            ExpectedRedirectUri: expectedRedirectUri,
            AppSettingsUrl: appSettingsUrl));
    }

    private static IResult HandleGitHubLogin(
        HttpContext context,
        PanelSecretStore secretStore,
        GitHubConnectionService gitHubConnection,
        GitHubSessionService sessionService)
    {
        var app = secretStore.Current.GitHubApp;
        if (app is null)
        {
            return PrefersHtml(context.Request)
                ? Results.Redirect("/?auth=error&reason=not_configured")
                : Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "GitHub no está conectado",
                    detail: "Conecta primero la GitHub App con el token de administrador.");
        }

        if (!GitHubConnectionService.IsRedirectUriValid(app, context.Request))
        {
            return PrefersHtml(context.Request)
                ? Results.Redirect("/?auth=redirect_uri_mismatch")
                : Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Falta un paso en GitHub",
                    detail: "La Redirect URI de la GitHub App no coincide con este origen.");
        }

        var challenge = sessionService.CreateOAuthChallenge();
        var redirectUri = BuildCallbackUrl(context.Request);
        // Las GitHub Apps ignoran `scope`: la pertenencia a la organización depende del permiso Members de la app.
        var query = new Dictionary<string, string?>
        {
            ["client_id"] = app.ClientId,
            ["redirect_uri"] = redirectUri,
            ["state"] = challenge.State,
            ["code_challenge"] = challenge.CodeChallenge,
            ["code_challenge_method"] = "S256",
        };

        var authorizeUrl = QueryHelpers.AddQueryString(
            $"{gitHubConnection.WebBaseUrl().TrimEnd('/')}/login/oauth/authorize",
            query);
        return Results.Redirect(authorizeUrl);
    }

    private static async Task<IResult> HandleGitHubCallbackAsync(
        HttpContext context,
        string? code,
        string? state,
        string? error,
        PanelSecretStore secretStore,
        PanelAccessPolicyStore policyStore,
        GitHubConnectionService gitHubConnection,
        GitHubSessionService sessionService,
        IGitHubUserAuth userAuth,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(error))
        {
            // access_denied: la persona canceló. Cualquier otro error (p. ej. redirect_uri_mismatch) es de configuración
            // de la GitHub App: falta registrar la Callback URL.
            var reason = string.Equals(error, "access_denied", StringComparison.OrdinalIgnoreCase) ? "denied" : "callback";
            return PrefersHtml(context.Request)
                ? Results.Redirect($"/?auth=error&reason={reason}")
                : Results.Problem(
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Inicio de sesión cancelado",
                    detail: "GitHub no completó la autorización.");
        }

        if (!sessionService.TryConsumeOAuthChallenge(state, out var codeVerifier)
            || string.IsNullOrWhiteSpace(code))
        {
            return PrefersHtml(context.Request)
                ? Results.Redirect("/?auth=error&reason=state")
                : Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Estado OAuth no válido o caducado",
                    detail: "Vuelve a pulsar «Entrar con GitHub» para intentarlo de nuevo.");
        }

        var app = secretStore.Current.GitHubApp;
        if (app is null)
        {
            return PrefersHtml(context.Request)
                ? Results.Redirect("/?auth=error&reason=not_configured")
                : Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "GitHub no está conectado",
                    detail: "La GitHub App ya no está conectada en esta instancia.");
        }

        var policy = policyStore.GetPolicy();
        var redirectUri = BuildCallbackUrl(context.Request);
        var result = await userAuth.ExchangeCodeAndFetchUserAsync(
            gitHubConnection.WebBaseUrl(),
            app.ClientId,
            app.ClientSecret,
            code.Trim(),
            redirectUri,
            codeVerifier,
            policy.AllowedOrganization,
            cancellationToken);

        if (result.Status == GitHubUserAuthStatus.Rejected)
        {
            return PrefersHtml(context.Request)
                ? Results.Redirect("/?auth=error&reason=exchange")
                : Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Código de GitHub no válido",
                    detail: "GitHub rechazó el código de autorización.");
        }

        if (result.Status != GitHubUserAuthStatus.Succeeded || result.User is null)
        {
            return PrefersHtml(context.Request)
                ? Results.Redirect("/?auth=error&reason=unavailable")
                : Results.Problem(
                    statusCode: StatusCodes.Status502BadGateway,
                    title: "GitHub no responde",
                    detail: "No se pudo consultar tu usuario de GitHub. Inténtalo de nuevo.");
        }

        if (!policyStore.IsUserAllowed(result.User.Login, result.IsOrganizationMember))
        {
            var message = PanelAccessPolicyStore.AccessDeniedMessage(policy.OwnerLogin);
            if (PrefersHtml(context.Request))
            {
                var ownerQuery = policy.OwnerLogin is null
                    ? string.Empty
                    : $"&owner={Uri.EscapeDataString(policy.OwnerLogin)}";
                return Results.Redirect($"/?auth=denied{ownerQuery}");
            }

            return Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Acceso denegado",
                detail: message);
        }

        sessionService.IssueSession(context, result.User, result.IsOrganizationMember);
        return Results.Redirect("/");
    }

    private static async Task<IResult> HandleConfirmRedirectUriAsync(
        HttpContext context,
        GitHubConnectionService gitHubConnection,
        CancellationToken cancellationToken)
    {
        await gitHubConnection.ConfirmRedirectUriAsync(context.Request, cancellationToken).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static IResult HandleLogout(HttpContext context)
    {
        GitHubSessionService.ClearSession(context);
        return Results.NoContent();
    }

    private static IResult HandleGetAccessPolicy(
        HttpContext context,
        PanelAccessPolicyStore policyStore)
    {
        var policy = policyStore.GetPolicy();
        var canEdit = CanEditPolicy(context, policyStore);
        return Results.Ok(new AccessPolicyResponse(
            policy.OwnerLogin,
            policy.AllowedUsers,
            policy.AllowedOrganization,
            canEdit,
            IsTokenAuth(context)));
    }

    private static IResult HandleUpdateAccessPolicy(
        HttpContext context,
        UpdateAccessPolicyRequest? request,
        PanelAccessPolicyStore policyStore)
    {
        if (!CanEditPolicy(context, policyStore))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "Solo la propietaria puede cambiar el acceso",
                detail: "Solo la propietaria de la instancia puede añadir o quitar personas.");
        }

        // Fijar la propietaria solo con el token de administrador: una sesión de GitHub nunca puede cambiarla.
        var requestedOwner = request?.OwnerLogin?.Trim().TrimStart('@');
        var tokenAuth = IsTokenAuth(context);
        if (!string.IsNullOrWhiteSpace(requestedOwner))
        {
            if (!tokenAuth)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "Solo el token de administrador puede cambiar la propietaria",
                    detail: "Entra con el token de administrador para fijar quién es la propietaria de la instancia.");
            }

            if (!policyStore.TrySetOwner(requestedOwner))
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Usuario de GitHub no válido",
                    detail: "La propietaria debe ser un usuario de GitHub (letras, números y guiones, hasta 39 caracteres).");
            }
        }

        var users = request?.AllowedUsers ?? [];
        var updated = policyStore.UpdateAccess(users, request?.AllowedOrganization);
        return Results.Ok(new AccessPolicyResponse(
            updated.OwnerLogin,
            updated.AllowedUsers,
            updated.AllowedOrganization,
            CanEdit: true,
            CanEditOwner: tokenAuth));
    }

    private static bool IsTokenAuth(HttpContext context) =>
        context.Items.TryGetValue(GitHubSessionService.AuthMethodItemKey, out var method)
        && (string.Equals(method as string, "token", StringComparison.Ordinal)
            || string.Equals(method as string, "setup", StringComparison.Ordinal));

    private static bool CanEditPolicy(HttpContext context, PanelAccessPolicyStore policyStore)
    {
        if (IsTokenAuth(context))
        {
            return true;
        }

        if (context.Items.TryGetValue(GitHubSessionService.GitHubSessionItemKey, out var sessionObj)
            && sessionObj is GitHubSessionData session)
        {
            return policyStore.IsOwner(session.Login);
        }

        return false;
    }

    private static string BuildCallbackUrl(HttpRequest request) =>
        $"{request.Scheme}://{request.Host}{GitHubCallbackRoute}";

    private static bool PrefersHtml(HttpRequest request) =>
        request.Headers.Accept.Any(a => a is not null && a.Contains("text/html", StringComparison.OrdinalIgnoreCase));
}
