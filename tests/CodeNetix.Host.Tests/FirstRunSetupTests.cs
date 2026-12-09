using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CodeNetix.Contracts;
using CodeNetix.Host.Access;
using CodeNetix.Host.Configuration;
using CodeNetix.Host.Features.Auth;
using CodeNetix.Host.Features.ConnectGitHub;
using CodeNetix.Host.Features.Setup;
using CodeNetix.Sandbox;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace CodeNetix.Host.Tests;

/// <summary>
/// Pruebas de la historia 10.7: código de configuración de un solo uso (<c>/setup?code=...</c>),
/// salud estructurada sin jerga, recuperación de Docker sin reiniciar, comprobación previa de clave de IA,
/// detección de Redirect URI desactualizada y recreación de GitHub App.
/// </summary>
public sealed class FirstRunSetupTests : IAsyncDisposable
{
    private const string Origin = "http://localhost";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "codenetix-setup-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _dataDirectory;
    private readonly string _webRoot;
    private FakeGitHub? _fakeGitHub;

    public FirstRunSetupTests()
    {
        _dataDirectory = Path.Combine(_root, "data");
        _webRoot = Path.Combine(_root, "wwwroot");
        Directory.CreateDirectory(_webRoot);
        File.WriteAllText(Path.Combine(_webRoot, "index.html"), "<!doctype html><html><body>Panel</body></html>");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Valid_setup_code_grants_httponly_cookie_once_and_fake_or_reused_code_is_rejected()
    {
        await using var factory = CreateFactory();
        var setupCodes = factory.Services.GetRequiredService<SetupCodeService>();
        var code = setupCodes.GetOrCreateCode();
        Assert.False(string.IsNullOrWhiteSpace(code));

        // Código falso → no da cookie ni acceso.
        using var fakeBrowser = CreateBrowser(factory);
        using var badResp = await fakeBrowser.GetAsync($"{SetupEndpoint.SetupRoute}?code=inventado", Ct);
        Assert.Equal(HttpStatusCode.Redirect, badResp.StatusCode);
        Assert.Equal("/", badResp.Headers.Location!.ToString());
        Assert.False(badResp.Headers.Contains("Set-Cookie"));

        // Código válido → cookie HttpOnly y acceso a /api/setup/status.
        using var browser = CreateBrowser(factory);
        using var okResp = await browser.GetAsync($"{SetupEndpoint.SetupRoute}?code={Uri.EscapeDataString(code)}", Ct);
        Assert.Equal(HttpStatusCode.Redirect, okResp.StatusCode);
        Assert.Equal("/?setup=1", okResp.Headers.Location!.ToString());

        var sessionCookie = Assert.Single(
            okResp.Headers.GetValues("Set-Cookie"),
            c => c.StartsWith(GitHubSessionService.SessionCookieName + "=", StringComparison.Ordinal));
        Assert.Contains("httponly", sessionCookie, StringComparison.OrdinalIgnoreCase);

        using var statusResp = await browser.GetAsync(SetupEndpoint.StatusRoute, Ct);
        Assert.Equal(HttpStatusCode.OK, statusResp.StatusCode);

        // Reutilizar el mismo código → ya no da acceso.
        using var secondBrowser = CreateBrowser(factory);
        using var replayResp = await secondBrowser.GetAsync($"{SetupEndpoint.SetupRoute}?code={Uri.EscapeDataString(code)}", Ct);
        Assert.Equal(HttpStatusCode.Redirect, replayResp.StatusCode);
        Assert.Equal("/", replayResp.Headers.Location!.ToString());
        Assert.False(replayResp.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Setup_code_is_rejected_once_instance_is_configured()
    {
        await using var factory = CreateFactory();
        var setupCodes = factory.Services.GetRequiredService<SetupCodeService>();
        var code = setupCodes.GetOrCreateCode();
        Assert.NotNull(code);

        await ConnectAppAsync(factory);

        using var browser = CreateBrowser(factory);
        using var resp = await browser.GetAsync($"{SetupEndpoint.SetupRoute}?code={Uri.EscapeDataString(code)}", Ct);
        Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
        Assert.Equal("/", resp.Headers.Location!.ToString());
        Assert.False(resp.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Health_returns_structured_jargon_free_details_and_recovers_when_docker_returns()
    {
        var toggleableDocker = new ToggleableSandboxHealthCheck
        {
            Reasons = ["Docker no responde en npipe://./pipe/docker_engine (sin respuesta): el Sandbox necesita el motor Docker."],
        };

        await using var baseFactory = new CodeNetixFactory(
            _dataDirectory,
            _webRoot,
            new Dictionary<string, string?>(CodeNetixFactory.CompleteSettings));
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<ISandboxHealthCheck>(toggleableDocker)));

        using var client = factory.CreateClient();
        using var diagResp = await client.GetAsync("/api/health", Ct);
        Assert.Equal(HttpStatusCode.OK, diagResp.StatusCode);

        var diagDoc = JsonDocument.Parse(await diagResp.Content.ReadAsStringAsync(Ct)).RootElement;
        Assert.Equal("Diagnostic", diagDoc.GetProperty("status").GetString());
        var details = diagDoc.GetProperty("details").EnumerateArray().ToList();
        var dockerDetail = Assert.Single(details);
        Assert.Equal("docker_closed", dockerDetail.GetProperty("code").GetString());
        Assert.DoesNotContain("npipe", dockerDetail.GetProperty("title").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("npipe", dockerDetail.GetProperty("action").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("npipe", dockerDetail.GetProperty("technicalDetail").GetString(), StringComparison.OrdinalIgnoreCase);

        // Docker vuelve → reevaluación en vivo pasa a Ready sin reiniciar el proceso.
        toggleableDocker.Reasons = [];
        var secretsService = factory.Services.GetRequiredService<PanelSecretsService>();
        await secretsService.ReevaluateHealthWithTimeoutAsync();

        using var readyResp = await client.GetAsync("/api/health", Ct);
        var readyDoc = JsonDocument.Parse(await readyResp.Content.ReadAsStringAsync(Ct)).RootElement;
        Assert.Equal("Ready", readyDoc.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Provider_key_check_validates_against_provider_endpoint()
    {
        await using var factory = CreateFactory();
        using var admin = factory.CreateAuthorizedClient();

        // Clave obviamente incompleta → rechazada con el mensaje amigable.
        using var badResp = await admin.PostAsJsonAsync(
            SetupEndpoint.CheckProviderRoute,
            new SetupProviderCheckRequest("Anthropic", "abc"),
            Ct);
        Assert.Equal(HttpStatusCode.OK, badResp.StatusCode);
        var badResult = await badResp.Content.ReadFromJsonAsync<SetupProviderCheckResponse>(Ct);
        Assert.NotNull(badResult);
        Assert.False(badResult.Valid);
        Assert.Contains("no funciona", badResult.Message, StringComparison.OrdinalIgnoreCase);

        // Con un servidor falso de OpenAI que responde a /models? Probemos SecretValidator directamente con FakeOpenAIServer.
        await using var fakeProvider = await FakeOpenAIServer.StartAsync(Ct);
        using var validator = new SecretValidator();
        var validCheck = await validator.CheckProviderKeyAsync("OpenAI", new Uri(fakeProvider.BaseUrl), "sk-test-valid-key", Ct);
        Assert.True(validCheck.Valid);
    }

    [Fact]
    public async Task Outdated_redirect_uri_is_detected_before_sending_to_github_and_recreate_replaces_app()
    {
        await using var factory = CreateFactory();
        await ConnectAppAsync(factory);

        // Simular una App anterior a la 10.6 (sin CreatedOrigin ni RedirectUriConfirmed).
        var secretsService = factory.Services.GetRequiredService<PanelSecretsService>();
        await secretsService.UpdateGitHubAppAsync(
            current => current.GitHubApp is { } app
                ? current.WithGitHubApp(app with { CreatedOrigin = null, RedirectUriConfirmed = false })
                : null,
            Ct);

        using var browser = CreateBrowser(factory);
        var session = await browser.GetFromJsonAsync<AuthSessionResponse>(AuthEndpoint.SessionRoute, Ct);
        Assert.NotNull(session);
        Assert.True(session.RedirectUriMismatch);
        Assert.Equal("http://localhost/api/auth/github/callback", session.ExpectedRedirectUri);

        // No manda a GitHub a fallar: devuelve 409 (o redirección en navegador).
        using var loginResp = await browser.GetAsync(AuthEndpoint.GitHubLoginRoute, Ct);
        Assert.Equal(HttpStatusCode.Conflict, loginResp.StatusCode);

        // Confirmar "Ya lo he hecho" → ya permite iniciar login con GitHub.
        using var admin = factory.CreateAuthorizedClient();
        using var confirmResp = await admin.PostAsync(AuthEndpoint.ConfirmRedirectUriRoute, content: null, Ct);
        Assert.Equal(HttpStatusCode.NoContent, confirmResp.StatusCode);

        using var loginOk = await browser.GetAsync(AuthEndpoint.GitHubLoginRoute, Ct);
        Assert.Equal(HttpStatusCode.Redirect, loginOk.StatusCode);

        // "Rehacer la App de GitHub" devuelve un nuevo manifest sin error 409.
        using var recreateResp = await admin.PostAsJsonAsync(
            ConnectGitHubEndpoint.RecreateRoute,
            new { origin = Origin },
            Ct);
        Assert.Equal(HttpStatusCode.OK, recreateResp.StatusCode);
    }

    private CodeNetixFactory CreateFactory()
    {
        var fake = _fakeGitHub ??= FakeGitHub.StartAsync().GetAwaiter().GetResult();
        var settings = new Dictionary<string, string?>(CodeNetixFactory.CompleteSettings)
        {
            [CodeNetixFactory.CloneBaseUrlKey] = fake.BaseUrl,
        };
        return new CodeNetixFactory(_dataDirectory, _webRoot, settings, gitHub: fake);
    }

    private static HttpClient CreateBrowser(CodeNetixFactory factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true,
        });

    private static async Task ConnectAppAsync(CodeNetixFactory factory)
    {
        using var admin = factory.CreateAuthorizedClient();
        using var manifestResp = await admin.PostAsJsonAsync(ConnectGitHubEndpoint.ManifestRoute, new { origin = Origin }, Ct);
        manifestResp.EnsureSuccessStatusCode();
        var manifest = JsonDocument.Parse(await manifestResp.Content.ReadAsStringAsync(Ct)).RootElement;
        var state = manifest.GetProperty("state").GetString()!;

        using var browser = CreateBrowser(factory);
        using var callback = await browser.GetAsync($"/api/github/app/callback?code={FakeGitHub.ValidManifestCode}&state={state}", Ct);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
    }

    public async ValueTask DisposeAsync()
    {
        if (_fakeGitHub is not null)
        {
            await _fakeGitHub.DisposeAsync();
        }

        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            // Limpieza de mejor esfuerzo.
        }
    }

    private sealed class ToggleableSandboxHealthCheck : ISandboxHealthCheck
    {
        public IReadOnlyList<string> Reasons { get; set; } = [];

        public Task<IReadOnlyList<string>> CheckAsync(CancellationToken cancellationToken) =>
            Task.FromResult(Reasons);
    }
}
