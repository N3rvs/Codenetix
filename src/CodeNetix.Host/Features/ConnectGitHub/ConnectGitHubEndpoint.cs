using CodeNetix.Contracts;
using CodeNetix.GitHub;
using CodeNetix.Host.Configuration;

namespace CodeNetix.Host.Features.ConnectGitHub;

/// <summary>
/// "Conectar con GitHub" y "Mis repos" (historia 9.1), solo en <c>serve</c> y en <c>:5000</c>:
/// <list type="bullet">
/// <item><c>GET /api/github/connection</c> (<c>admin-token</c>): modo, origen del token, app e instalaciones.</item>
/// <item><c>POST /api/github/app/manifest</c> (<c>admin-token</c>): manifest, URL del formulario y <c>state</c>; <c>409</c>
/// si ya hay app.</item>
/// <item><c>GET /api/github/app/callback</c> y <c>GET /api/github/app/installed</c>: <b>sin</b> <c>admin-token</c> (llegan
/// del navegador desde GitHub); protegidas por el <c>state</c> de un solo uso y por la comprobación con JWT. Siempre <c>302</c>.</item>
/// <item><c>DELETE /api/github/app</c> (<c>admin-token</c>): olvida las credenciales locales.</item>
/// <item><c>GET /api/github/repositories</c> y <c>GET /api/github/repositories/{owner}/{repo}/issues</c> (<c>admin-token</c>).</item>
/// </list>
/// </summary>
internal static class ConnectGitHubEndpoint
{
    public const string ConnectionRoute = "/api/github/connection";
    public const string ManifestRoute = "/api/github/app/manifest";
    public const string RecreateRoute = "/api/github/app/recreate";
    public const string AppRoute = "/api/github/app";
    public const string RepositoriesRoute = "/api/github/repositories";
    public const string IssuesRoute = "/api/github/repositories/{owner}/{repo}/issues";

    public static IEndpointRouteBuilder MapConnectGitHub(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(ConnectionRoute, HandleConnectionAsync)
            .WithName("GetGitHubConnection")
            .Produces<GitHubConnectionResponse>();

        endpoints.MapPost(ManifestRoute, HandleManifest)
            .WithName("CreateGitHubAppManifest")
            .Produces<GitHubAppManifestResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict);

        endpoints.MapPost(RecreateRoute, HandleRecreateManifest)
            .WithName("RecreateGitHubAppManifest")
            .Produces<GitHubAppManifestResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest);

        endpoints.MapGet(GitHubConnectionService.CallbackRoute, HandleCallbackAsync)
            .WithName("GitHubAppCallback")
            .Produces(StatusCodes.Status302Found);

        endpoints.MapGet(GitHubConnectionService.InstalledRoute, HandleInstalledAsync)
            .WithName("GitHubAppInstalled")
            .Produces(StatusCodes.Status302Found);

        endpoints.MapDelete(AppRoute, HandleDisconnectAsync)
            .WithName("DisconnectGitHubApp")
            .Produces<GitHubAppDisconnectResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        endpoints.MapGet(RepositoriesRoute, HandleRepositoriesAsync)
            .WithName("ListGitHubRepositories")
            .Produces<IReadOnlyList<GitHubRepositoryResponse>>()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway);

        endpoints.MapGet(IssuesRoute, HandleIssuesAsync)
            .WithName("ListGitHubIssues")
            .Produces<IReadOnlyList<GitHubIssueResponse>>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway);

        return endpoints;
    }

    private static async Task<IResult> HandleConnectionAsync(GitHubConnectionService service, CancellationToken cancellationToken)
    {
        var state = await service.GetStateAsync(cancellationToken);
        var app = state.App is { } stored
            ? new GitHubAppResponse(stored.Slug, stored.OwnerLogin, stored.OwnerType, stored.HtmlUrl, state.InstallUrl!, state.SettingsUrl!, stored.Installed)
            : null;
        var installations = state.Installations
            .Select(i => new GitHubInstallationResponse(
                i.Installation.Id,
                i.Installation.AccountLogin,
                i.Installation.AccountType,
                i.Installation.AllRepositories,
                i.Installation.Suspended,
                i.ManageUrl,
                i.Installation.ActionsRead,
                i.Installation.ChecksRead))
            .ToList();
        return Results.Ok(new GitHubConnectionResponse(
            state.Mode.ToString(),
            state.TokenSource,
            state.TokenVariable,
            state.PanelTokenIgnored,
            app,
            installations,
            state.InstallationsError));
    }

    private static IResult HandleManifest(HttpContext context, CreateGitHubAppManifestRequest? request, GitHubConnectionService service)
    {
        var result = service.CreateManifest(request?.Organization, request?.Origin, context.Request, replaceExisting: false, ownerLogin: request?.OwnerLogin);
        return result.Outcome switch
        {
            ManifestOutcome.Created => Results.Ok(new GitHubAppManifestResponse(result.PostUrl!, result.Manifest!, result.State!)),
            ManifestOutcome.AlreadyConnected => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Ya hay una app de GitHub conectada", detail: result.Detail, instance: context.Request.Path),
            _ => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Petición no válida", detail: result.Detail, instance: context.Request.Path),
        };
    }

    private static IResult HandleRecreateManifest(HttpContext context, CreateGitHubAppManifestRequest? request, GitHubConnectionService service)
    {
        var result = service.CreateManifest(request?.Organization, request?.Origin, context.Request, replaceExisting: true, ownerLogin: request?.OwnerLogin);
        return result.Outcome switch
        {
            ManifestOutcome.Created => Results.Ok(new GitHubAppManifestResponse(result.PostUrl!, result.Manifest!, result.State!)),
            _ => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Petición no válida", detail: result.Detail, instance: context.Request.Path),
        };
    }

    private static async Task<IResult> HandleCallbackAsync(string? code, string? state, GitHubConnectionService service) =>
        Results.Redirect(await service.HandleCallbackAsync(code, state));

    private static async Task<IResult> HandleInstalledAsync(
        [Microsoft.AspNetCore.Mvc.FromQuery(Name = "installation_id")] string? installationId,
        [Microsoft.AspNetCore.Mvc.FromQuery(Name = "setup_action")] string? setupAction,
        GitHubConnectionService service) =>
        Results.Redirect(await service.HandleInstalledAsync(installationId, setupAction));

    private static async Task<IResult> HandleDisconnectAsync(HttpContext context, GitHubConnectionService service, CancellationToken cancellationToken)
    {
        var (removed, settingsUrl, storageFailed) = await service.DisconnectAsync(cancellationToken);
        if (removed)
        {
            return Results.Ok(new GitHubAppDisconnectResponse(settingsUrl!));
        }

        return storageFailed
            ? Results.Problem(statusCode: StatusCodes.Status500InternalServerError, title: "No se ha podido desconectar", detail: "No se ha podido escribir el archivo de claves del directorio de datos.", instance: context.Request.Path)
            : Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No hay ninguna app de GitHub conectada", instance: context.Request.Path);
    }

    private static async Task<IResult> HandleRepositoriesAsync(HttpContext context, IGitHubRepositoryBrowser browser, CancellationToken cancellationToken)
    {
        if (browser.Mode == GitHubCredentialMode.None)
        {
            return NotConnected(context);
        }

        try
        {
            var repositories = await browser.ListRepositoriesAsync(cancellationToken);
            return Results.Ok(repositories.Select(r => new GitHubRepositoryResponse(r.FullName, r.Owner, r.Name, r.Private, r.DefaultBranch, r.HtmlUrl)).ToList());
        }
        catch (GitHubUnavailableException ex)
        {
            return Unavailable(context, ex);
        }
    }

    private static async Task<IResult> HandleIssuesAsync(HttpContext context, string owner, string repo, IGitHubRepositoryBrowser browser, CancellationToken cancellationToken)
    {
        if (!GitHubObjectKey.IsName(owner) || !GitHubObjectKey.IsName(repo))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Repositorio no válido", detail: "owner y repo deben ser nombres de GitHub válidos.", instance: context.Request.Path);
        }

        if (browser.Mode == GitHubCredentialMode.None)
        {
            return NotConnected(context);
        }

        try
        {
            var issues = await browser.ListOpenIssuesAsync(owner, repo, cancellationToken);
            if (issues is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Repositorio no encontrado", detail: $"GitHub no deja ver {owner}/{repo} con la credencial actual.", instance: context.Request.Path);
            }

            return Results.Ok(issues.Select(i => new GitHubIssueResponse(i.Number, i.Title, i.HtmlUrl, i.Labels, i.UpdatedAt)).ToList());
        }
        catch (GitHubUnavailableException ex) when (GitHubAppReasons.IsNotInstalled(ex.Message))
        {
            // La app no está instalada para ese dueño: no es que GitHub no responda (409 con el mensaje tal cual).
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "La app de GitHub no tiene acceso", detail: ex.Message, instance: context.Request.Path);
        }
        catch (GitHubUnavailableException ex)
        {
            return Unavailable(context, ex);
        }
    }

    private static IResult NotConnected(HttpContext context) => Results.Problem(
        statusCode: StatusCodes.Status409Conflict,
        title: "GitHub no está conectado",
        detail: "Conecta GitHub (o pega un token) en Configuración para ver tus repos.",
        instance: context.Request.Path);

    private static IResult Unavailable(HttpContext context, GitHubUnavailableException ex) => Results.Problem(
        statusCode: StatusCodes.Status502BadGateway,
        title: "GitHub no responde",
        detail: ex.Message,
        instance: context.Request.Path);
}

/// <param name="Organization">Opcional: crear la app en esta organización (si no, en la cuenta personal).</param>
/// <param name="Origin">Origen del Panel (<c>window.location.origin</c>).</param>
internal sealed record CreateGitHubAppManifestRequest(string? Organization, string? Origin, string? OwnerLogin = null);

/// <param name="PostUrl">Destino del formulario <c>POST</c> (con <c>state</c>).</param>
/// <param name="Manifest">Manifest en JSON (valor del campo <c>manifest</c> del formulario).</param>
internal sealed record GitHubAppManifestResponse(string PostUrl, string Manifest, string State);

/// <param name="Mode"><c>None</c>, <c>Token</c> o <c>App</c>.</param>
/// <param name="TokenSource">Origen del token de GitHub (como en la Configuración de claves).</param>
/// <param name="TokenVariable">Variable de la que sale el token (entorno o variable estándar del equipo), si aplica.</param>
/// <param name="PanelTokenIgnored">Hay token del Panel (o del equipo) pero manda la app.</param>
/// <param name="InstallationsError">Por qué no se han podido consultar las instalaciones, si es el caso.</param>
internal sealed record GitHubConnectionResponse(
    string Mode,
    SecretSource TokenSource,
    string? TokenVariable,
    bool PanelTokenIgnored,
    GitHubAppResponse? App,
    IReadOnlyList<GitHubInstallationResponse> Installations,
    string? InstallationsError);

/// <param name="InstallUrl">Elegir repos / instalar en otra cuenta.</param>
/// <param name="SettingsUrl">Ajustes de la app en GitHub (para borrarla).</param>
internal sealed record GitHubAppResponse(string Slug, string Account, string AccountType, string HtmlUrl, string InstallUrl, string SettingsUrl, bool Installed);

/// <param name="AllRepositories">Todos los repos de la cuenta; si no, una selección.</param>
/// <param name="ManageUrl">Página de GitHub para cambiar la selección de repos.</param>
internal sealed record GitHubInstallationResponse(
    long Id,
    string Account,
    string AccountType,
    bool AllRepositories,
    bool Suspended,
    string ManageUrl,
    bool ActionsRead = true,
    bool ChecksRead = true);

internal sealed record GitHubAppDisconnectResponse(string SettingsUrl);

internal sealed record GitHubRepositoryResponse(string FullName, string Owner, string Name, bool Private, string DefaultBranch, string HtmlUrl);

internal sealed record GitHubIssueResponse(long Number, string Title, string HtmlUrl, IReadOnlyList<string> Labels, DateTimeOffset UpdatedAt);
