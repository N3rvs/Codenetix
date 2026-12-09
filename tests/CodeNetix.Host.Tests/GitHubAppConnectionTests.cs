using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using CodeNetix.Contracts;
using CodeNetix.GitHub;
using CodeNetix.Host.Configuration;
using CodeNetix.Host.Features.ConfigureSecrets;
using CodeNetix.Host.Features.ConnectGitHub;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CodeNetix.Host.Tests;

/// <summary>
/// Matriz de la historia 9.1 en Host: "Conectar con GitHub" con el manifest flow, <c>state</c> de un solo uso, callbacks sin
/// <c>admin-token</c> (solo esas dos rutas), instalación comprobada con JWT, precedencia de la credencial (entorno > app >
/// Panel > variables estándar del equipo), desconexión, "Mis repos" y redacción de las credenciales de la app. GitHub es
/// <see cref="FakeGitHub"/> (Kestrel en 127.0.0.1).
/// </summary>
public sealed class GitHubAppConnectionTests : IAsyncDisposable
{
    private const string Origin = "http://localhost";
    private const string ProviderKey = "sk-ant-testkey0123456789abcdefghijklmn";
    private const string PanelGitHubToken = "ghp_PanelTokenAlpha7Q2w9E4r6T8y0U1i3O5p";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "codenetix-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _dataDirectory;
    private readonly string _webRoot;

    public GitHubAppConnectionTests()
    {
        _dataDirectory = Path.Combine(_root, "data");
        _webRoot = Path.Combine(_root, "wwwroot");
        Directory.CreateDirectory(_webRoot);
        File.WriteAllText(Path.Combine(_webRoot, "index.html"), "<!doctype html><html><body>Panel</body></html>");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string SecretsFile => Path.Combine(_dataDirectory, PanelSecretStore.FileName);

    // --- Manifest ----------------------------------------------------------------------------

    [Fact]
    public async Task Manifest_for_a_personal_account_posts_to_settings_apps_new_with_a_valid_manifest()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateAuthorizedClient();

        var manifest = await CreateManifestAsync(client);

        var state = manifest.GetProperty("state").GetString()!;
        Assert.Matches("^[A-Za-z0-9_-]{43}$", state);
        Assert.Equal("https://github.com/settings/apps/new?state=" + state, manifest.GetProperty("postUrl").GetString());

        using var document = JsonDocument.Parse(manifest.GetProperty("manifest").GetString()!);
        var root = document.RootElement;
        var name = root.GetProperty("name").GetString()!;
        Assert.Matches("^CodeNetix-[a-z0-9]{6}$", name);
        Assert.True(name.Length <= 34);
        Assert.Equal("https://github.com/N3rvs/Codenetix", root.GetProperty("url").GetString());
        Assert.Equal(Origin + "/api/github/app/callback", root.GetProperty("redirect_url").GetString());
        Assert.Equal(Origin + "/api/github/app/installed", root.GetProperty("setup_url").GetString());
        Assert.Equal([Origin + "/api/auth/github/callback"], root.GetProperty("callback_urls").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.False(root.GetProperty("request_oauth_on_install").GetBoolean());
        Assert.Equal("read", root.GetProperty("default_permissions").GetProperty("members").GetString());
        Assert.True(root.GetProperty("setup_on_update").GetBoolean());
        Assert.False(root.GetProperty("public").GetBoolean());
        Assert.Empty(root.GetProperty("default_events").EnumerateArray());
        var permissions = root.GetProperty("default_permissions");
        Assert.Equal("write", permissions.GetProperty("contents").GetString());
        Assert.Equal("write", permissions.GetProperty("issues").GetString());
        Assert.Equal("write", permissions.GetProperty("pull_requests").GetString());
        Assert.Equal("read", permissions.GetProperty("metadata").GetString());
        Assert.False(root.TryGetProperty("hook_attributes", out _));
    }

    [Fact]
    public async Task Manifest_for_an_organization_and_invalid_organization_or_origin_are_rejected()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateAuthorizedClient();

        var manifest = await CreateManifestAsync(client, "acme");
        Assert.StartsWith("https://github.com/organizations/acme/settings/apps/new?state=", manifest.GetProperty("postUrl").GetString(), StringComparison.Ordinal);

        foreach (var (organization, origin) in new (string?, string?)[]
        {
            ("acme corp", Origin),
            (new string('a', 40), Origin),
            (null, null),
            (null, "http://localhost/panel"),
            (null, "http://localhost?x=1"),
            (null, "http://user:pass@localhost"),
            (null, "http://evil.example"),
            (null, "https://localhost"),
            (null, "javascript:alert(1)"),
        })
        {
            using var response = await client.PostAsJsonAsync(ConnectGitHubEndpoint.ManifestRoute, new { organization, origin }, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{organization} / {origin}: {(int)response.StatusCode}");
        }
    }

    // --- Callback ------------------------------------------------------------------------------

    [Fact]
    public async Task Callback_with_a_valid_state_stores_the_app_encrypted_and_redirects_to_the_installation_and_the_state_is_single_use()
    {
        await using var factory = CreateFactory(new Dictionary<string, string?> { ["CODENETIX:Providers:Anthropic:ApiKey"] = ProviderKey });
        using var client = factory.CreateAuthorizedClient();
        using var browser = CreateBrowser(factory);
        var state = (await CreateManifestAsync(client)).GetProperty("state").GetString()!;

        using var callback = await browser.GetAsync($"/api/github/app/callback?code={FakeGitHub.ValidManifestCode}&state={state}", Ct);

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("https://github.com/apps/" + FakeGitHub.AppSlug + "/installations/new", callback.Headers.Location!.ToString());
        Assert.Equal(1, factory.GitHub!.ManifestConversions);

        // Cifrado en el almacén de la 8.1: ni la PEM, ni sus líneas, ni los secretos en claro o base64.
        var stored = await File.ReadAllTextAsync(SecretsFile, Ct);
        foreach (var secret in Secrets())
        {
            Assert.DoesNotContain(secret, stored, StringComparison.Ordinal);
            Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(secret)), stored, StringComparison.Ordinal);
        }

        // Redactor: las credenciales de la app ya se enmascaran.
        var redactor = factory.Services.GetRequiredService<ISecretRedactor>();
        Assert.DoesNotContain(FakeGitHub.AppClientSecret, redactor.Redact("x " + FakeGitHub.AppClientSecret), StringComparison.Ordinal);
        Assert.DoesNotContain(PemLine(), redactor.Redact(PemLine()), StringComparison.Ordinal);

        // Conectada, aún sin instalar: Diagnostic con un motivo claro; el modo ya es App.
        var connection = await GetConnectionAsync(client);
        Assert.Equal("App", connection.GetProperty("mode").GetString());
        Assert.Equal(FakeGitHub.AppSlug, connection.GetProperty("app").GetProperty("slug").GetString());
        Assert.False(connection.GetProperty("app").GetProperty("installed").GetBoolean());
        Assert.Equal("Diagnostic", await HealthStatusAsync(client));
        Assert.Contains(InstanceOptionsValidator.MissingGitHubAppInstallation, await HealthReasonsAsync(client));

        // State reutilizado: no se vuelve a llamar a GitHub.
        using var replay = await browser.GetAsync($"/api/github/app/callback?code={FakeGitHub.ValidManifestCode}&state={state}", Ct);
        Assert.Equal("/?github=error&reason=state", replay.Headers.Location!.ToString());
        Assert.Equal(1, factory.GitHub.ManifestConversions);

        // Ya conectada: otro manifest → 409.
        using var again = await client.PostAsJsonAsync(ConnectGitHubEndpoint.ManifestRoute, new { origin = Origin }, Ct);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task Callback_without_unknown_or_expired_state_does_not_exchange_the_code()
    {
        var time = new GitHubCredentialsTests.ManualTimeProvider(DateTimeOffset.UtcNow);
        await using var baseFactory = CreateFactory();
        await using var factory = baseFactory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(time)));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", CodeNetixFactory.TestAccessToken);
        using var browser = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        foreach (var query in new[] { $"code={FakeGitHub.ValidManifestCode}", $"code={FakeGitHub.ValidManifestCode}&state=inventado" })
        {
            using var response = await browser.GetAsync("/api/github/app/callback?" + query, Ct);
            Assert.Equal("/?github=error&reason=state", response.Headers.Location!.ToString());
        }

        var state = (await CreateManifestAsync(client)).GetProperty("state").GetString()!;
        time.Advance(TimeSpan.FromMinutes(61));
        using var expired = await browser.GetAsync($"/api/github/app/callback?code={FakeGitHub.ValidManifestCode}&state={state}", Ct);
        Assert.Equal("/?github=error&reason=state", expired.Headers.Location!.ToString());
        Assert.Equal(0, baseFactory.GitHub!.ManifestConversions);
        Assert.False(File.Exists(SecretsFile));
    }

    [Fact]
    public async Task At_most_five_pending_states_are_kept_and_the_oldest_is_discarded()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateAuthorizedClient();
        using var browser = CreateBrowser(factory);

        var states = new List<string>();
        for (var i = 0; i < 6; i++)
        {
            states.Add((await CreateManifestAsync(client)).GetProperty("state").GetString()!);
        }

        using var oldest = await browser.GetAsync($"/api/github/app/callback?code={FakeGitHub.ValidManifestCode}&state={states[0]}", Ct);
        Assert.Equal("/?github=error&reason=state", oldest.Headers.Location!.ToString());

        using var newest = await browser.GetAsync($"/api/github/app/callback?code={FakeGitHub.ValidManifestCode}&state={states[5]}", Ct);
        Assert.StartsWith("https://github.com/apps/", newest.Headers.Location!.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(StatusCodes422, "exchange")]
    [InlineData(404, "exchange")]
    [InlineData(500, "unavailable")]
    public async Task Callback_when_GitHub_rejects_the_code_stores_nothing(int status, string reason)
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateAuthorizedClient();
        using var browser = CreateBrowser(factory);
        factory.GitHub!.ManifestConversionStatus = status;
        var state = (await CreateManifestAsync(client)).GetProperty("state").GetString()!;

        using var callback = await browser.GetAsync($"/api/github/app/callback?code={FakeGitHub.ValidManifestCode}&state={state}", Ct);

        Assert.Equal("/?github=error&reason=" + reason, callback.Headers.Location!.ToString());
        Assert.False(File.Exists(SecretsFile));
        Assert.Equal("None", (await GetConnectionAsync(client)).GetProperty("mode").GetString());
    }

    private const int StatusCodes422 = 422;

    // --- Instalación ------------------------------------------------------------------------------

    [Fact]
    public async Task Installed_with_an_installation_of_this_app_turns_Diagnostic_into_Ready_and_a_foreign_one_changes_nothing()
    {
        await using var factory = CreateFactory(new Dictionary<string, string?> { ["CODENETIX:Providers:Anthropic:ApiKey"] = ProviderKey });
        using var client = factory.CreateAuthorizedClient();
        using var browser = CreateBrowser(factory);
        await ConnectAsync(factory, client, install: false);
        Assert.Equal("Diagnostic", await HealthStatusAsync(client));

        // Este test encadena comprobaciones: sin el freno de 5 s (se prueba aparte).
        factory.Services.GetRequiredService<GitHubConnectionService>().VerificationInterval = TimeSpan.Zero;

        // Instalación que la app no ve (id inventado o de otra app): sin cambios.
        foreach (var id in new[] { "424", "abc", "-1", string.Empty })
        {
            using var foreign = await browser.GetAsync($"/api/github/app/installed?installation_id={id}&setup_action=install", Ct);
            Assert.Equal("/?github=error&reason=installation", foreign.Headers.Location!.ToString());
        }

        Assert.Equal("Diagnostic", await HealthStatusAsync(client));

        factory.GitHub!.Installations[99] = new FakeGitHub.FakeInstallation("o", "User", ["r"]);
        using var installed = await browser.GetAsync("/api/github/app/installed?installation_id=99&setup_action=install", Ct);
        Assert.Equal("/?github=connected", installed.Headers.Location!.ToString());
        Assert.Equal("Ready", await HealthStatusAsync(client));

        var connection = await GetConnectionAsync(client);
        Assert.True(connection.GetProperty("app").GetProperty("installed").GetBoolean());
        var installation = Assert.Single(connection.GetProperty("installations").EnumerateArray());
        Assert.Equal(99, installation.GetProperty("id").GetInt64());
        Assert.Equal("o", installation.GetProperty("account").GetString());
        Assert.False(installation.GetProperty("allRepositories").GetBoolean());
        Assert.Equal("https://github.com/settings/installations/99", installation.GetProperty("manageUrl").GetString());
    }

    [Fact]
    public async Task Run_in_App_mode_uses_installation_tokens_and_the_bot_identity_and_a_repo_without_installation_fails_clearly()
    {
        await using var factory = CreateFactory(new Dictionary<string, string?> { ["CODENETIX:Providers:Anthropic:ApiKey"] = ProviderKey });
        using var client = factory.CreateAuthorizedClient();
        await ConnectAsync(factory, client);

        await RunToTerminalAsync(client, "o", "r", 1);

        var github = factory.GitHub!;
        Assert.Equal(0, github.UserCalls);
        Assert.Contains(github.Requests, r => r.Kind == "repo:o/r" && r.Authorization.StartsWith("Bearer ghs_", StringComparison.Ordinal));
        Assert.All(
            github.Requests.Where(r => r.Kind.StartsWith("issue:", StringComparison.Ordinal) || r.Kind.StartsWith("pr-post:", StringComparison.Ordinal) || r.Kind.StartsWith("comment-post:", StringComparison.Ordinal)),
            r => Assert.StartsWith("Bearer ghs_", r.Authorization, StringComparison.Ordinal));
        Assert.Equal(1, github.AccessTokenPosts);

        // Sin instalación para el dueño: error claro al lanzar, sin Evento aceptado.
        using var submit = await client.PostAsJsonAsync("/api/events/manual", new { url = "https://github.com/otro/repo/issues/1", requestId = Guid.NewGuid().ToString() }, Ct);
        var body = await submit.Content.ReadAsStringAsync(Ct);
        Assert.NotEqual(HttpStatusCode.Created, submit.StatusCode);
        Assert.Contains("La app de GitHub no tiene acceso a otro/repo", body, StringComparison.Ordinal);

        // Los tokens de instalación emitidos están en el redactor.
        var redactor = factory.Services.GetRequiredService<ISecretRedactor>();
        foreach (var token in github.IssuedInstallationTokens)
        {
            Assert.DoesNotContain(token, redactor.Redact("token " + token), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Repeating_installed_for_a_verified_installation_does_not_call_GitHub_write_or_reset_caches()
    {
        await using var factory = CreateFactory(new Dictionary<string, string?> { ["CODENETIX:Providers:Anthropic:ApiKey"] = ProviderKey });
        using var client = factory.CreateAuthorizedClient();
        using var browser = CreateBrowser(factory);
        await ConnectAsync(factory, client);
        factory.Services.GetRequiredService<GitHubConnectionService>().VerificationInterval = TimeSpan.Zero;
        var github = factory.GitHub!;

        await GetArrayAsync(client, ConnectGitHubEndpoint.RepositoriesRoute);
        Assert.Equal(1, github.AccessTokenPosts);
        var verifications = github.Requests.Count(r => r.Kind.StartsWith("app-installation:", StringComparison.Ordinal));
        var stored = await File.ReadAllBytesAsync(SecretsFile, Ct);

        for (var i = 0; i < 3; i++)
        {
            using var again = await browser.GetAsync("/api/github/app/installed?installation_id=99&setup_action=update", Ct);
            Assert.Equal("/?github=connected", again.Headers.Location!.ToString());
        }

        // Ni GitHub, ni escritura (el cifrado usa un nonce nuevo en cada escritura), ni cachés vaciadas.
        Assert.Equal(verifications, github.Requests.Count(r => r.Kind.StartsWith("app-installation:", StringComparison.Ordinal)));
        Assert.Equal(stored, await File.ReadAllBytesAsync(SecretsFile, Ct));
        await GetArrayAsync(client, ConnectGitHubEndpoint.RepositoriesRoute);
        Assert.Equal(1, github.AccessTokenPosts);
    }

    [Fact]
    public async Task Anonymous_installation_checks_are_limited_to_one_every_five_seconds_and_a_request_is_explained()
    {
        await using var factory = CreateFactory(new Dictionary<string, string?> { ["CODENETIX:Providers:Anthropic:ApiKey"] = ProviderKey });
        using var client = factory.CreateAuthorizedClient();
        using var browser = CreateBrowser(factory);
        await ConnectAsync(factory, client, install: false);
        var github = factory.GitHub!;
        int Verifications() => github.Requests.Count(r => r.Kind.StartsWith("app-installation:", StringComparison.Ordinal));

        using (var first = await browser.GetAsync("/api/github/app/installed?installation_id=424", Ct))
        {
            Assert.Equal("/?github=error&reason=installation", first.Headers.Location!.ToString());
        }

        Assert.Equal(1, Verifications());
        for (var i = 0; i < 5; i++)
        {
            using var throttled = await browser.GetAsync("/api/github/app/installed?installation_id=" + (500 + i), Ct);
            Assert.Equal("/?github=error&reason=busy", throttled.Headers.Location!.ToString());
        }

        Assert.Equal(1, Verifications());

        // Un miembro sin permisos solicita la instalación: vuelve sin installation_id.
        using var requested = await browser.GetAsync("/api/github/app/installed?setup_action=request", Ct);
        Assert.Equal("/?github=error&reason=requested", requested.Headers.Location!.ToString());
        Assert.Equal(1, Verifications());
        Assert.Equal("Diagnostic", await HealthStatusAsync(client));
    }

    [Theory]
    [InlineData("codenetix-ab12cd", "/?github=error&reason=storage&app=codenetix-ab12cd")]
    [InlineData("Evil/../x", "/?github=error&reason=storage")]
    [InlineData("a&b=c", "/?github=error&reason=storage")]
    [InlineData(null, "/?github=error&reason=storage")]
    public void Orphan_app_slug_is_only_added_to_the_error_redirect_when_it_is_safe(string? slug, string expected) =>
        Assert.Equal(expected, GitHubConnectionService.ErrorRedirect(GitHubConnectionService.ErrorReasons.Storage, slug));

    [Fact]
    public async Task Issues_of_an_owner_without_installation_is_a_conflict_with_the_clear_message()
    {
        await using var factory = CreateFactory(new Dictionary<string, string?> { ["CODENETIX:Providers:Anthropic:ApiKey"] = ProviderKey });
        using var client = factory.CreateAuthorizedClient();
        await ConnectAsync(factory, client);

        using var response = await client.GetAsync("/api/github/repositories/otro/repo/issues", Ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal("La app de GitHub no tiene acceso a otro/repo: añádelo desde «Elegir repos»", problem.RootElement.GetProperty("detail").GetString());
    }

    // --- Precedencia ------------------------------------------------------------------------------

    [Fact]
    public async Task Environment_token_wins_over_a_connected_app_and_the_Panel_says_so()
    {
        await using var factory = CreateFactory(CodeNetixFactory.CompleteSettings);
        using var client = factory.CreateAuthorizedClient();
        await ConnectAsync(factory, client);

        var connection = await GetConnectionAsync(client);
        Assert.Equal("Token", connection.GetProperty("mode").GetString());
        Assert.Equal("Environment", connection.GetProperty("tokenSource").GetString());
        Assert.Equal("CODENETIX__GitHub__Token", connection.GetProperty("tokenVariable").GetString());
        Assert.Equal(JsonValueKind.Object, connection.GetProperty("app").ValueKind);
        var options = factory.Services.GetRequiredService<IOptions<GitHubOptions>>().Value;
        Assert.Null(options.App);
        Assert.Equal(CodeNetixFactory.CompleteSettings["CODENETIX:GitHub:Token"], options.Token);
    }

    [Fact]
    public async Task Connected_app_wins_over_the_Panel_token_and_over_the_standard_GITHUB_TOKEN()
    {
        await using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["CODENETIX:Providers:Anthropic:ApiKey"] = ProviderKey,
            ["GITHUB_TOKEN"] = "ghp_forgottenOnThisMachine0123456789ab",
        });
        using var client = factory.CreateAuthorizedClient();

        // Sin app: el GITHUB_TOKEN del equipo es el respaldo (modo Token, origen variable estándar).
        Assert.Equal("Ready", await HealthStatusAsync(client));
        var before = await GetConnectionAsync(client);
        Assert.Equal("Token", before.GetProperty("mode").GetString());
        Assert.Equal("StandardVariable", before.GetProperty("tokenSource").GetString());
        Assert.Equal("GITHUB_TOKEN", before.GetProperty("tokenVariable").GetString());

        // Token del Panel guardado: gana al del equipo.
        using (var put = await client.PutAsJsonAsync(ConfigureSecretsEndpoint.Route, new { gitHubToken = PanelGitHubToken }, Ct))
        {
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        }

        Assert.Equal(PanelGitHubToken, factory.Services.GetRequiredService<IOptions<GitHubOptions>>().Value.Token);

        // Con la app conectada: manda la app; el token del Panel se ignora y el Panel lo dice.
        await ConnectAsync(factory, client);
        var after = await GetConnectionAsync(client);
        Assert.Equal("App", after.GetProperty("mode").GetString());
        Assert.True(after.GetProperty("panelTokenIgnored").GetBoolean());
        var options = factory.Services.GetRequiredService<IOptions<GitHubOptions>>().Value;
        Assert.Null(options.Token);
        Assert.Equal(FakeGitHub.AppId, options.App!.AppId);
    }

    [Fact]
    public async Task Disconnect_forgets_the_app_and_falls_back_to_the_Panel_token()
    {
        await using var factory = CreateFactory(new Dictionary<string, string?> { ["CODENETIX:Providers:Anthropic:ApiKey"] = ProviderKey });
        using var client = factory.CreateAuthorizedClient();
        using (var put = await client.PutAsJsonAsync(ConfigureSecretsEndpoint.Route, new { gitHubToken = PanelGitHubToken }, Ct))
        {
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        }

        await ConnectAsync(factory, client);
        Assert.Equal("App", (await GetConnectionAsync(client)).GetProperty("mode").GetString());

        using var delete = await client.DeleteAsync(ConnectGitHubEndpoint.AppRoute, Ct);
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        using (var document = JsonDocument.Parse(await delete.Content.ReadAsStringAsync(Ct)))
        {
            Assert.Equal("https://github.com/settings/apps/" + FakeGitHub.AppSlug, document.RootElement.GetProperty("settingsUrl").GetString());
        }

        var connection = await GetConnectionAsync(client);
        Assert.Equal("Token", connection.GetProperty("mode").GetString());
        Assert.Equal(JsonValueKind.Null, connection.GetProperty("app").ValueKind);
        Assert.Null(factory.Services.GetRequiredService<PanelSecretStore>().Current.GitHubApp);
        Assert.Equal(PanelGitHubToken, factory.Services.GetRequiredService<IOptions<GitHubOptions>>().Value.Token);

        using var again = await client.DeleteAsync(ConnectGitHubEndpoint.AppRoute, Ct);
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
    }

    [Fact]
    public async Task Connected_app_survives_a_restart()
    {
        await using (var first = CreateFactory(new Dictionary<string, string?> { ["CODENETIX:Providers:Anthropic:ApiKey"] = ProviderKey }))
        {
            using var client = first.CreateAuthorizedClient();
            await ConnectAsync(first, client);
        }

        SqliteConnection.ClearAllPools();
        await using var second = CreateFactory(new Dictionary<string, string?> { ["CODENETIX:Providers:Anthropic:ApiKey"] = ProviderKey });
        using var secondClient = second.CreateAuthorizedClient();
        Assert.Equal("Ready", await HealthStatusAsync(secondClient));
        Assert.Equal(FakeGitHub.AppId, second.Services.GetRequiredService<IOptions<GitHubOptions>>().Value.App!.AppId);

        // El redactor conoce desde el arranque las credenciales guardadas.
        var redactor = second.Services.GetRequiredService<ISecretRedactor>();
        Assert.DoesNotContain(FakeGitHub.AppClientSecret, redactor.Redact(FakeGitHub.AppClientSecret), StringComparison.Ordinal);
    }

    // --- Variables estándar del equipo ----------------------------------------------------------

    [Fact]
    public async Task Standard_ANTHROPIC_API_KEY_is_the_last_fallback_shown_as_detected_and_editable()
    {
        const string Standard = "sk-ant-fromTheMachine-0123456789abcdefWXYZ";
        await using var factory = CreateFactory(new Dictionary<string, string?>
        {
            ["CODENETIX:GitHub:Token"] = PanelGitHubToken,
            ["ANTHROPIC_API_KEY"] = Standard,
            ["OPENAI_API_KEY"] = "has spaces in it 0123456789",
        });
        using var client = factory.CreateAuthorizedClient();

        Assert.Equal("Ready", await HealthStatusAsync(client));
        var secrets = await GetSecretsAsync(client);
        var anthropic = secrets["AnthropicApiKey"];
        Assert.Equal("StandardVariable", anthropic.GetProperty("source").GetString());
        Assert.Equal("ANTHROPIC_API_KEY", anthropic.GetProperty("detectedVariable").GetString());
        Assert.Equal("…WXYZ", anthropic.GetProperty("hint").GetString());
        Assert.True(anthropic.GetProperty("editable").GetBoolean());
        Assert.True(anthropic.GetProperty("configured").GetBoolean());

        // Formato inválido: como si no existiera.
        Assert.Equal("None", secrets["OpenAIApiKey"].GetProperty("source").GetString());

        // En el redactor desde el arranque.
        Assert.DoesNotContain(Standard, factory.Services.GetRequiredService<ISecretRedactor>().Redact(Standard), StringComparison.Ordinal);
        Assert.Equal(Standard, factory.Services.GetRequiredService<IOptions<CodeNetix.Agents.AgentsOptions>>().Value.Analyst!.ApiKey);
    }

    [Fact]
    public async Task CODENETIX_variable_wins_over_the_standard_one_and_the_Panel_wins_over_the_standard_one()
    {
        await using (var env = CreateFactory(new Dictionary<string, string?>
        {
            ["CODENETIX:GitHub:Token"] = PanelGitHubToken,
            ["CODENETIX:Providers:Anthropic:ApiKey"] = ProviderKey,
            ["ANTHROPIC_API_KEY"] = "sk-ant-fromTheMachine-0123456789abcdefWXYZ",
        }))
        {
            using var client = env.CreateAuthorizedClient();
            Assert.Equal("Environment", (await GetSecretsAsync(client))["AnthropicApiKey"].GetProperty("source").GetString());
            Assert.Equal(ProviderKey, env.Services.GetRequiredService<IOptions<CodeNetix.Agents.AgentsOptions>>().Value.Analyst!.ApiKey);
        }

        SqliteConnection.ClearAllPools();
        await using var panel = CreateFactory(new Dictionary<string, string?>
        {
            ["CODENETIX:GitHub:Token"] = PanelGitHubToken,
            ["ANTHROPIC_API_KEY"] = "sk-ant-fromTheMachine-0123456789abcdefWXYZ",
            ["CODENETIX:Providers:Anthropic:BaseUrl"] = (await StartProviderAsync()).BaseUrl,
        });
        using var panelClient = panel.CreateAuthorizedClient();
        using var put = await panelClient.PutAsJsonAsync(ConfigureSecretsEndpoint.Route, new { anthropicApiKey = ProviderKey }, Ct);
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.Equal("Panel", (await GetSecretsAsync(panelClient))["AnthropicApiKey"].GetProperty("source").GetString());
        Assert.Equal(ProviderKey, panel.Services.GetRequiredService<IOptions<CodeNetix.Agents.AgentsOptions>>().Value.Analyst!.ApiKey);
    }

    // --- admin-token ------------------------------------------------------------------------------

    [Fact]
    public async Task Only_the_two_GitHub_return_routes_skip_the_admin_token()
    {
        await using var factory = CreateFactory();
        using var anonymous = CreateBrowser(factory);

        foreach (var path in new[] { "/api/github/app/callback?code=x&state=y", "/api/github/app/installed?installation_id=1", "/API/GitHub/App/Callback/" })
        {
            using var response = await anonymous.GetAsync(path, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.Redirect, $"{path}: {(int)response.StatusCode}");
        }

        foreach (var (method, path) in new[]
        {
            (HttpMethod.Get, ConnectGitHubEndpoint.ConnectionRoute),
            (HttpMethod.Post, ConnectGitHubEndpoint.ManifestRoute),
            (HttpMethod.Delete, ConnectGitHubEndpoint.AppRoute),
            (HttpMethod.Get, ConnectGitHubEndpoint.RepositoriesRoute),
            (HttpMethod.Get, "/api/github/repositories/o/r/issues"),
            (HttpMethod.Post, "/api/github/app/callback"),
            (HttpMethod.Get, "/api/github/app/callbackx"),
            (HttpMethod.Get, "/api/github/app/callback/extra"),
            (HttpMethod.Get, "/api/github/app"),
        })
        {
            using var request = new HttpRequestMessage(method, path);
            using var response = await anonymous.SendAsync(request, Ct);
            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{method} {path}: {(int)response.StatusCode}");
        }
    }

    // --- Mis repos --------------------------------------------------------------------------------

    [Fact]
    public async Task Repositories_in_App_mode_come_from_each_installation_sorted_by_name()
    {
        await using var factory = CreateFactory(new Dictionary<string, string?> { ["CODENETIX:Providers:Anthropic:ApiKey"] = ProviderKey });
        using var client = factory.CreateAuthorizedClient();
        await ConnectAsync(factory, client);
        factory.GitHub!.Installations[100] = new FakeGitHub.FakeInstallation("acme", "Organization", ["zeta", "alpha-private"]);

        var repositories = await GetArrayAsync(client, ConnectGitHubEndpoint.RepositoriesRoute);

        Assert.Equal(["acme/alpha-private", "acme/zeta", "o/r"], repositories.Select(r => r.GetProperty("fullName").GetString()));
        var alpha = repositories[0];
        Assert.Equal("acme", alpha.GetProperty("owner").GetString());
        Assert.Equal("alpha-private", alpha.GetProperty("name").GetString());
        Assert.True(alpha.GetProperty("private").GetBoolean());
        Assert.Equal("main", alpha.GetProperty("defaultBranch").GetString());
        Assert.Equal("https://github.com/acme/alpha-private", alpha.GetProperty("htmlUrl").GetString());
        Assert.All(factory.GitHub.Requests.Where(r => r.Kind == "installation-repositories"), r => Assert.StartsWith("Bearer ghs_", r.Authorization, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Repositories_in_Token_mode_use_user_repos_and_issues_exclude_pull_requests()
    {
        await using var factory = CreateFactory(CodeNetixFactory.CompleteSettings);
        using var client = factory.CreateAuthorizedClient();
        var github = factory.GitHub!;
        github.UserRepositories.AddRange(["o/r", "a/b"]);
        github.SetListedIssue("o", "r", 1, "2026-12-01T10:00:00Z", "bug");
        github.SetListedIssue("o", "r", 2, "2026-12-02T10:00:00Z", "codenetix");
        github.SetListedIssue("o", "r", 3, "2026-12-03T10:00:00Z", "x", pullRequest: true);

        var repositories = await GetArrayAsync(client, ConnectGitHubEndpoint.RepositoriesRoute);
        Assert.Equal(["a/b", "o/r"], repositories.Select(r => r.GetProperty("fullName").GetString()));
        Assert.Contains(github.Requests, r => r.Kind.StartsWith("user-repos:", StringComparison.Ordinal) && r.Kind.Contains("affiliation=owner,collaborator,organization_member", StringComparison.Ordinal));

        var issues = await GetArrayAsync(client, "/api/github/repositories/o/r/issues");
        Assert.Equal([2L, 1L], issues.Select(i => i.GetProperty("number").GetInt64()));
        Assert.Equal("Issue 2", issues[0].GetProperty("title").GetString());
        Assert.Equal("https://github.com/o/r/issues/2", issues[0].GetProperty("htmlUrl").GetString());
        Assert.Equal(["codenetix"], issues[0].GetProperty("labels").EnumerateArray().Select(l => l.GetString()));

        using var invalid = await client.GetAsync("/api/github/repositories/o..x/r$/issues", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task Repositories_without_any_credential_is_a_conflict()
    {
        await using var factory = CreateFactory();
        using var client = factory.CreateAuthorizedClient();

        using var response = await client.GetAsync(ConnectGitHubEndpoint.RepositoriesRoute, Ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task No_response_ever_contains_the_app_secrets()
    {
        await using var factory = CreateFactory(new Dictionary<string, string?> { ["CODENETIX:Providers:Anthropic:ApiKey"] = ProviderKey });
        using var client = factory.CreateAuthorizedClient();
        await ConnectAsync(factory, client);

        foreach (var path in new[] { ConnectGitHubEndpoint.ConnectionRoute, ConfigureSecretsEndpoint.Route, ConnectGitHubEndpoint.RepositoriesRoute, "/api/health" })
        {
            var body = await client.GetStringAsync(path, Ct);
            foreach (var secret in Secrets().Concat(factory.GitHub!.IssuedInstallationTokens))
            {
                Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
            }
        }
    }

    // --- Utilidades -------------------------------------------------------------------------------

    private CodeNetixFactory CreateFactory(IReadOnlyDictionary<string, string?>? settings = null) =>
        new(_dataDirectory, _webRoot, settings);

    private static HttpClient CreateBrowser(CodeNetixFactory factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private static IEnumerable<string> Secrets() =>
        [FakeGitHub.AppClientSecret, FakeGitHub.AppWebhookSecret, FakeGitHub.AppPem.Trim(), PemLine()];

    private static string PemLine() => FakeGitHub.AppPem.Split('\n')[2].Trim();

    private static async Task<JsonElement> CreateManifestAsync(HttpClient client, string? organization = null)
    {
        using var response = await client.PostAsJsonAsync(ConnectGitHubEndpoint.ManifestRoute, new { organization, origin = Origin }, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    /// <summary>Manifest → callback → (opcional) instalación 99 en <c>o</c> con el repo <c>r</c>.</summary>
    private static async Task ConnectAsync(CodeNetixFactory factory, HttpClient client, bool install = true)
    {
        using var browser = CreateBrowser(factory);
        var state = (await CreateManifestAsync(client)).GetProperty("state").GetString()!;
        using var callback = await browser.GetAsync($"/api/github/app/callback?code={FakeGitHub.ValidManifestCode}&state={state}", Ct);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.StartsWith("https://github.com/apps/", callback.Headers.Location!.ToString(), StringComparison.Ordinal);
        if (install)
        {
            factory.GitHub!.Installations[99] = new FakeGitHub.FakeInstallation("o", "User", ["r"]);
            using var installed = await browser.GetAsync("/api/github/app/installed?installation_id=99&setup_action=install", Ct);
            Assert.Equal("/?github=connected", installed.Headers.Location!.ToString());
        }
    }

    private static async Task<JsonElement> GetConnectionAsync(HttpClient client)
    {
        using var response = await client.GetAsync(ConnectGitHubEndpoint.ConnectionRoute, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private static async Task<Dictionary<string, JsonElement>> GetSecretsAsync(HttpClient client)
    {
        using var document = JsonDocument.Parse(await client.GetStringAsync(ConfigureSecretsEndpoint.Route, Ct));
        return document.RootElement.GetProperty("secrets").EnumerateArray().ToDictionary(s => s.GetProperty("id").GetString()!, s => s.Clone());
    }

    private static async Task<List<JsonElement>> GetArrayAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path, Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        return [.. document.RootElement.EnumerateArray().Select(e => e.Clone())];
    }

    private static async Task<string?> HealthStatusAsync(HttpClient client)
    {
        using var document = JsonDocument.Parse(await client.GetStringAsync("/api/health", Ct));
        return document.RootElement.GetProperty("status").GetString();
    }

    private static async Task<List<string?>> HealthReasonsAsync(HttpClient client)
    {
        using var document = JsonDocument.Parse(await client.GetStringAsync("/api/health", Ct));
        return [.. document.RootElement.GetProperty("reasons").EnumerateArray().Select(r => r.GetString())];
    }

    private FakeOpenAIServer? _provider;

    private async Task<FakeOpenAIServer> StartProviderAsync() => _provider ??= await FakeOpenAIServer.StartAsync(Ct);

    private static async Task RunToTerminalAsync(HttpClient client, string owner, string repo, int number)
    {
        using var submit = await client.PostAsJsonAsync(
            "/api/events/manual",
            new { url = $"https://github.com/{owner}/{repo}/issues/{number}", requestId = Guid.NewGuid().ToString() },
            Ct);
        var submitBody = await submit.Content.ReadAsStringAsync(Ct);
        Assert.True(submit.StatusCode == HttpStatusCode.Created, submitBody);
        var eventId = JsonDocument.Parse(submitBody).RootElement.GetProperty("eventId").GetString();

        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            using var info = JsonDocument.Parse(await client.GetStringAsync($"/api/events/{eventId}", Ct));
            Assert.NotEqual("Ignored", info.RootElement.GetProperty("status").GetString());
            if (info.RootElement.GetProperty("runId").GetString() is { } runId)
            {
                using var run = JsonDocument.Parse(await client.GetStringAsync($"/api/runs/{runId}", Ct));
                var events = run.RootElement.GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString()).ToList();
                if (run.RootElement.GetProperty("state").GetString() is "Failed" or "Cancelled" or "PullRequestCreated"
                    && events.Contains("SandboxReleased"))
                {
                    return;
                }
            }

            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30), $"La Ejecución del Evento {eventId} no ha terminado.");
            await Task.Delay(50, Ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_provider is not null)
        {
            await _provider.DisposeAsync();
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
}
