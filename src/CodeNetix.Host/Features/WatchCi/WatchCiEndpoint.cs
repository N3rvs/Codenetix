using CodeNetix.Contracts;
using CodeNetix.GitHub;
using CodeNetix.Host.Configuration;
using CodeNetix.Host.Features.GetRun;

namespace CodeNetix.Host.Features.WatchCi;

/// <summary>
/// Endpoints del Panel para vigilar el CI y los despliegues (historia 9.4), protegidos por <c>admin-token</c> en <c>:5000</c>:
/// <list type="bullet">
/// <item><c>GET /api/ci?limit=N</c>: repositorios vigilados, fallos detectados y aviso de permisos si la app o el token no
/// pueden leer Actions/Checks.</item>
/// <item><c>PUT /api/ci/repositories/{owner}/{repo}</c>: activa o desactiva «Vigilar CI» sobre ese repositorio.</item>
/// <item><c>GET /api/runs/{id}/checks</c>: estado combinado de las comprobaciones (<c>check-runs</c> y <c>status</c>) del
/// commit de la PR abierta por una Ejecución de CodeNetix.</item>
/// </list>
/// </summary>
internal static class WatchCiEndpoint
{
    public const string OverviewRoute = "/api/ci";
    public const string WatchedRepositoryRoute = "/api/ci/repositories/{owner}/{repo}";
    public const string RunChecksRoute = "/api/runs/{id}/checks";

    public const int DefaultFailuresLimit = 50;
    public const int MaxFailuresLimit = 200;

    public const string AppPermissionAdvice =
        "Añade Actions: read y Checks: read, y acepta el cambio en la instalación.";

    public const string TokenPermissionAdvice =
        "Concede al token personal los permisos Actions: Read-only y Checks: Read-only (o los ámbitos repo y workflow en un token clásico).";

    public static IEndpointRouteBuilder MapWatchCi(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(OverviewRoute, HandleOverviewAsync)
            .WithName("GetCiWatchOverview")
            .Produces<CiWatchOverviewResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest);

        endpoints.MapPut(WatchedRepositoryRoute, HandleSetWatchedAsync)
            .WithName("SetCiWatchedRepository")
            .Produces<SetCiWatchedRepositoryResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest);

        endpoints.MapGet(RunChecksRoute, HandleRunChecksAsync)
            .WithName("GetRunChecks")
            .Produces<RunChecksResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        return endpoints;
    }

    private static async Task<IResult> HandleOverviewAsync(
        HttpContext context,
        int? limit,
        ICiWatchService ciWatch,
        IGitHubRepositoryBrowser browser,
        GitHubConnectionService? connectionService = null,
        CancellationToken cancellationToken = default)
    {
        if (limit is <= 0)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Petición no válida",
                detail: "'limit' debe ser un entero mayor que 0.",
                instance: context.Request.Path);
        }

        var boundedLimit = Math.Min(limit ?? DefaultFailuresLimit, MaxFailuresLimit);
        var watched = await ciWatch.ListWatchedAsync(cancellationToken);
        var failures = await ciWatch.ListFailuresAsync(boundedLimit, cancellationToken);

        var warning = await ResolvePermissionWarningAsync(
            watched.Any(w => w.Status == CiRepositoryStatus.MissingPermission),
            browser,
            connectionService,
            cancellationToken);

        return Results.Ok(new CiWatchOverviewResponse(watched, failures, warning));
    }

    private static async Task<IResult> HandleSetWatchedAsync(
        HttpContext context,
        string owner,
        string repo,
        SetCiWatchedRepositoryRequest? request,
        ICiWatchService ciWatch,
        CancellationToken cancellationToken)
    {
        if (!GitHubObjectKey.IsName(owner) || !GitHubObjectKey.IsName(repo))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Repositorio no válido",
                detail: "owner y repo deben ser nombres de GitHub válidos.",
                instance: context.Request.Path);
        }

        if (request is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Petición no válida",
                detail: "Debes indicar si quieres activar o desactivar la vigilancia del CI.",
                instance: context.Request.Path);
        }

        var fullName = $"{owner.Trim().ToLowerInvariant()}/{repo.Trim().ToLowerInvariant()}";
        await ciWatch.SetWatchedAsync(owner, repo, request.Watched, cancellationToken);
        return Results.Ok(new SetCiWatchedRepositoryResponse(fullName, request.Watched));
    }

    private static async Task<IResult> HandleRunChecksAsync(
        HttpContext context,
        string id,
        IRunReader runs,
        IPullRequestPublisher pullRequests,
        ICommitChecksReader checksReader,
        IGitHubRepositoryBrowser browser,
        GitHubConnectionService? connectionService = null,
        CancellationToken cancellationToken = default)
    {
        var run = await runs.FindAsync(id, cancellationToken);
        if (run is null)
        {
            return GetRunEndpoint.RunNotFound(context);
        }

        var pr = await pullRequests.FindByRunAsync(run.RunId, cancellationToken);
        if (pr is null)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Pull Request no encontrada",
                detail: "Esta Ejecución no tiene un Pull Request publicado.",
                instance: context.Request.Path);
        }

        if (!WorkObjectKey.TryGetRepository(run.ObjectKey, out var owner, out var repo))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound,
                title: "Repositorio no disponible",
                detail: "No se pudo resolver el repositorio de esta Ejecución.",
                instance: context.Request.Path);
        }

        var checks = await checksReader.GetAsync(owner, repo, pr.CommitSha, cancellationToken);
        CiPermissionWarningResponse? warning = null;
        if (checks.MissingPermission)
        {
            warning = await ResolvePermissionWarningAsync(
                forceWarning: true,
                browser,
                connectionService,
                cancellationToken);
        }

        var checksUrl = pr.Url.TrimEnd('/') + "/checks";
        return Results.Ok(new RunChecksResponse(
            checks.State,
            checks.Total,
            checks.Succeeded,
            checks.Failed,
            checks.Pending,
            pr.CommitSha,
            checksUrl,
            checks.Checks,
            checks.MissingPermission,
            checks.Reason,
            warning?.Message,
            warning?.SettingsUrl));
    }

    private static async Task<CiPermissionWarningResponse?> ResolvePermissionWarningAsync(
        bool forceWarning,
        IGitHubRepositoryBrowser browser,
        GitHubConnectionService? connectionService,
        CancellationToken cancellationToken)
    {
        var mode = browser.Mode;
        if (mode == GitHubCredentialMode.App && connectionService is not null)
        {
            var state = await connectionService.GetStateAsync(cancellationToken);
            var activeInstallations = state.Installations.Where(i => !i.Installation.Suspended).ToList();
            var installationMissing = activeInstallations.Count > 0
                && activeInstallations.Any(i => !i.Installation.ActionsRead || !i.Installation.ChecksRead);
            if (forceWarning || installationMissing)
            {
                var manageUrl = activeInstallations.FirstOrDefault().ManageUrl;
                return new CiPermissionWarningResponse(
                    "App",
                    AppPermissionAdvice,
                    state.SettingsUrl,
                    manageUrl);
            }

            return null;
        }

        if (forceWarning)
        {
            return new CiPermissionWarningResponse(
                mode == GitHubCredentialMode.App ? "App" : "Token",
                mode == GitHubCredentialMode.App ? AppPermissionAdvice : TokenPermissionAdvice,
                null,
                null);
        }

        return null;
    }
}

internal sealed record SetCiWatchedRepositoryRequest(bool Watched);

internal sealed record SetCiWatchedRepositoryResponse(string FullName, bool Watched);

internal sealed record CiPermissionWarningResponse(
    string Mode,
    string Message,
    string? SettingsUrl,
    string? ManageUrl);

internal sealed record CiWatchOverviewResponse(
    IReadOnlyList<CiWatchedRepository> WatchedRepositories,
    IReadOnlyList<CiFailureInfo> Failures,
    CiPermissionWarningResponse? PermissionWarning);

internal sealed record RunChecksResponse(
    CommitChecksState State,
    int Total,
    int Succeeded,
    int Failed,
    int Pending,
    string CommitSha,
    string ChecksUrl,
    IReadOnlyList<CommitCheck> Checks,
    bool MissingPermission,
    string? Reason,
    string? PermissionAdvice,
    string? AppSettingsUrl);
