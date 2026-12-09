using CodeNetix.Contracts;
using CodeNetix.Host.Access;
using CodeNetix.Host.Configuration;
using CodeNetix.Host.Secrets;
using Microsoft.Extensions.Options;

namespace CodeNetix.Host.Features.Setup;

/// <summary>
/// Asistente de primera vez (historia 10.7): canje de código de configuración (<c>GET /setup?code=...</c>),
/// estado en vivo de los 3 pasos (<c>GET /api/setup/status</c>) y comprobación previa de clave de IA
/// (<c>POST /api/setup/check-provider</c>).
/// </summary>
internal static class SetupEndpoint
{
    public const string SetupRoute = "/setup";
    public const string StatusRoute = "/api/setup/status";
    public const string CheckProviderRoute = "/api/setup/check-provider";

    public static IEndpointRouteBuilder MapSetupEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(SetupRoute, HandleSetupCode)
            .WithName("RedeemSetupCode")
            .ExcludeFromDescription();

        endpoints.MapGet(StatusRoute, HandleSetupStatusAsync)
            .WithName("GetSetupStatus")
            .Produces<SetupStatusResponse>();

        endpoints.MapPost(CheckProviderRoute, HandleCheckProviderAsync)
            .WithName("CheckSetupProvider")
            .Produces<SetupProviderCheckResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest);

        return endpoints;
    }

    private static IResult HandleSetupCode(
        HttpContext context,
        string? code,
        SetupCodeService setupCodeService,
        GitHubSessionService sessionService)
    {
        if (!setupCodeService.TryRedeem(code))
        {
            return Results.Redirect("/");
        }

        sessionService.IssueSetupSession(context);
        return Results.Redirect("/?setup=1");
    }

    private static async Task<IResult> HandleSetupStatusAsync(
        InstanceHealth health,
        PanelSecretsService secretsService,
        PanelSecretStore secretStore,
        PanelAccessPolicyStore policyStore,
        SetupCodeService setupCodeService,
        IOptionsMonitor<InstanceOptions> instanceOptions)
    {
        // Reevaluación en vivo (p. ej. si el usuario acaba de abrir Docker Desktop).
        if (health.Status == InstanceHealthStatus.Diagnostic)
        {
            await secretsService.ReevaluateHealthWithTimeoutAsync().ConfigureAwait(false);
        }

        var (status, _, details) = health.ReadWithDetails();
        var dockerIssue = details.FirstOrDefault(d =>
            d.Code.StartsWith("docker_", StringComparison.Ordinal)
            || d.Code == "sandbox_image_missing");

        var docker = dockerIssue is null
            ? new SetupDockerStatus(
                Ok: true,
                State: "ready",
                Title: "Docker funciona",
                Action: "Listo para ejecutar trabajos aislados.",
                TechnicalDetail: null)
            : new SetupDockerStatus(
                Ok: false,
                State: dockerIssue.Code switch
                {
                    "docker_starting" => "starting",
                    "docker_not_installed" => "not_installed",
                    "docker_container_no_socket" => "container_no_socket",
                    _ => "closed",
                },
                Title: dockerIssue.Title,
                Action: dockerIssue.Action,
                TechnicalDetail: dockerIssue.TechnicalDetail);

        var states = secretsService.GetStates();
        var anthropic = states.FirstOrDefault(s => s.Id == PanelSecretId.AnthropicApiKey);
        var openai = states.FirstOrDefault(s => s.Id == PanelSecretId.OpenAIApiKey);
        var aiMissing = details.Any(d => d.Code == "missing_provider_key");
        string? configuredProvider = anthropic is { Source: not SecretSource.None }
            ? "Anthropic"
            : openai is { Source: not SecretSource.None }
                ? "OpenAI"
                : null;
        var aiOk = !aiMissing && configuredProvider is not null;

        var ai = aiOk
            ? new SetupAiStatus(
                Ok: true,
                Provider: configuredProvider,
                Title: "Clave válida",
                Action: $"Conectado con {configuredProvider}.")
            : new SetupAiStatus(
                Ok: false,
                Provider: configuredProvider,
                Title: "Falta tu clave de IA",
                Action: "Elige un proveedor y pega tu clave.");

        var app = secretStore.Current.GitHubApp;
        var owner = policyStore.GetPolicy().OwnerLogin;
        var githubOk = app is not null && !string.IsNullOrWhiteSpace(owner);
        var github = githubOk
            ? new SetupGitHubStatus(
                Ok: true,
                AppConnected: true,
                Installed: app!.Installed,
                OwnerLogin: owner,
                Title: "GitHub conectado",
                Action: $"Propietaria: @{owner}")
            : app is not null
                ? new SetupGitHubStatus(
                    Ok: false,
                    AppConnected: true,
                    Installed: app.Installed,
                    OwnerLogin: owner,
                    Title: "Falta indicar tu usuario",
                    Action: "Indica tu usuario de GitHub para quedar como propietaria.")
                : new SetupGitHubStatus(
                    Ok: false,
                    AppConnected: false,
                    Installed: false,
                    OwnerLogin: owner,
                    Title: "Conectar GitHub",
                    Action: "Crea tu App de GitHub en un clic.");

        return Results.Ok(new SetupStatusResponse(
            Ready: status == InstanceHealthStatus.Ready,
            SetupEligible: setupCodeService.IsSetupEligible(),
            Docker: docker,
            Ai: ai,
            GitHub: github));
    }

    private static async Task<IResult> HandleCheckProviderAsync(
        SetupProviderCheckRequest? request,
        SecretValidator validator,
        SecretRedactor redactor,
        CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Provider))
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Falta el proveedor",
                detail: "Elige Anthropic, OpenAI u Ollama.");
        }

        var provider = request.Provider.Trim();
        if (string.Equals(provider, "Ollama", StringComparison.OrdinalIgnoreCase))
        {
            var rawBase = string.IsNullOrWhiteSpace(request.BaseUrl)
                ? (InstanceHealthClassifier.IsRunningInContainer()
                    ? "http://host.docker.internal:11434/v1/"
                    : "http://127.0.0.1:11434/v1/")
                : request.BaseUrl.Trim();
            if (!Uri.TryCreate(rawBase.EndsWith('/') ? rawBase : rawBase + "/", UriKind.Absolute, out var ollamaUri))
            {
                return Results.Ok(new SetupProviderCheckResponse(false, "La dirección de Ollama no es válida."));
            }

            var check = await validator.CheckProviderKeyAsync("Ollama", ollamaUri, "ollama", cancellationToken).ConfigureAwait(false);
            return Results.Ok(new SetupProviderCheckResponse(
                check.Valid,
                check.Valid ? "✓ Clave válida (Ollama responde)" : "✗ Ollama no responde en tu equipo. Ábrelo y vuelve a probar."));
        }

        var key = request.ApiKey?.Trim() ?? string.Empty;
        if (key.Length < PanelSecretsService.MinLength || key.Any(c => c is < '!' or > '~'))
        {
            return Results.Ok(new SetupProviderCheckResponse(false, "✗ La clave no funciona: revisa que esté completa"));
        }

        redactor.AddSecrets([key]);

        var baseUrl = AgentEndpointResolver.ResolveBaseUrl(provider, null, out var reason);
        if (baseUrl is null)
        {
            return Results.Ok(new SetupProviderCheckResponse(false, reason ?? "Proveedor no reconocido."));
        }

        var result = await validator.CheckProviderKeyAsync(provider, baseUrl, key, cancellationToken).ConfigureAwait(false);
        return Results.Ok(new SetupProviderCheckResponse(
            result.Valid,
            result.Valid ? "✓ Clave válida" : "✗ La clave no funciona: revisa que esté completa"));
    }
}
