using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeNetix.Contracts;
using CodeNetix.GitHub;
using Microsoft.Extensions.Options;

namespace CodeNetix.Host.Tests;

/// <summary>
/// Historia 9.1, módulo GitHub: JWT RS256, correspondencia dueño → instalación, caché y renovación de tokens de
/// instalación, un único token ante peticiones concurrentes, redacción de los tokens emitidos y precedencia de modo.
/// GitHub se simula con un <see cref="HttpMessageHandler"/> falso.
/// </summary>
public sealed class GitHubCredentialsTests
{
    private const long AppId = 777;

    private static readonly RSA Key = RSA.Create(2048);
    private static readonly string Pem = Key.ExportRSAPrivateKeyPem();
    private static readonly GitHubAppCredentials App = new(AppId, "codenetix-abc123", Pem);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Jwt_is_RS256_signed_with_the_app_key_and_has_iat_minus_60s_exp_plus_9min_and_iss_app_id()
    {
        var now = new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

        var jwt = GitHubCredentials.CreateJwt(App, now);

        var parts = jwt.Split('.');
        Assert.Equal(3, parts.Length);
        Assert.DoesNotContain('=', jwt);
        using var header = JsonDocument.Parse(FromBase64Url(parts[0]));
        Assert.Equal("RS256", header.RootElement.GetProperty("alg").GetString());
        using var payload = JsonDocument.Parse(FromBase64Url(parts[1]));
        Assert.Equal(now.AddSeconds(-60).ToUnixTimeSeconds(), payload.RootElement.GetProperty("iat").GetInt64());
        Assert.Equal(now.AddMinutes(9).ToUnixTimeSeconds(), payload.RootElement.GetProperty("exp").GetInt64());
        Assert.Equal("777", payload.RootElement.GetProperty("iss").GetString());
        Assert.True(Key.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), FromBase64Url(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    [Fact]
    public void Jwt_with_an_invalid_key_fails_without_quoting_the_key()
    {
        var broken = new GitHubAppCredentials(AppId, "x", "-----BEGIN RSA PRIVATE KEY-----\nAAAAsecretlooking\n-----END RSA PRIVATE KEY-----");

        var ex = Assert.Throws<GitHubUnavailableException>(() => GitHubCredentials.CreateJwt(broken, DateTimeOffset.UtcNow));

        Assert.DoesNotContain("secretlooking", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Token_mode_returns_the_configured_token_and_never_calls_GitHub()
    {
        var github = new FakeAppHandler();
        using var credentials = Create(github, new GitHubOptions { Token = "  ghp_token0123456789abcdef  " }, out _, out _);

        Assert.Equal(GitHubCredentialMode.Token, credentials.Mode);
        Assert.Equal("ghp_token0123456789abcdef", await credentials.GetTokenAsync("o", "r", Ct));
        Assert.Empty(github.Requests);

        using var none = Create(github, new GitHubOptions(), out _, out _);
        Assert.Equal(GitHubCredentialMode.None, none.Mode);
        Assert.Null(await none.GetTokenAsync("o", "r", Ct));
    }

    [Fact]
    public async Task App_mode_maps_owner_to_installation_and_caches_the_token_until_five_minutes_before_expiry()
    {
        var github = new FakeAppHandler();
        github.Installations[11] = "acme";
        github.Installations[22] = "octo";
        using var credentials = Create(github, AppOptions(), out var time, out var redactor);

        Assert.Equal(GitHubCredentialMode.App, credentials.Mode);
        var acme = await credentials.GetTokenAsync("ACME", "web", Ct);
        var octo = await credentials.GetTokenAsync("octo", "api", Ct);

        Assert.Equal(github.TokenFor(11, 1), acme);
        Assert.Equal(github.TokenFor(22, 1), octo);
        Assert.Equal(1, github.InstallationListCalls);
        Assert.Equal(2, github.AccessTokenPosts);

        // Cada token emitido entra en el redactor al momento.
        Assert.Contains(acme, redactor.Added);
        Assert.Contains(octo, redactor.Added);

        // Dentro de la vigencia: la caché.
        time.Advance(TimeSpan.FromMinutes(50));
        Assert.Equal(acme, await credentials.GetTokenAsync("acme", "web", Ct));
        Assert.Equal(2, github.AccessTokenPosts);

        // Caduca dentro de 4 min (< 5): se pide uno nuevo antes de usarlo.
        time.Advance(TimeSpan.FromMinutes(6));
        var renewed = await credentials.GetTokenAsync("acme", "web", Ct);
        Assert.Equal(github.TokenFor(11, 2), renewed);
        Assert.Equal(3, github.AccessTokenPosts);

        // Las peticiones a /app/* llevan un JWT de la app, nunca un token de instalación.
        Assert.All(github.Requests.Where(r => r.Path.StartsWith("/app/", StringComparison.Ordinal)), r => Assert.Equal(3, r.Authorization.Split('.').Length));
    }

    [Fact]
    public async Task Unknown_owner_refreshes_the_installation_list_and_without_installation_fails_clearly()
    {
        var github = new FakeAppHandler();
        github.Installations[11] = "acme";
        using var credentials = Create(github, AppOptions(), out var time, out _);

        await credentials.GetTokenAsync("acme", "web", Ct);
        Assert.Equal(1, github.InstallationListCalls);

        // Instalada después en otra cuenta: un dueño desconocido refresca la lista sin esperar a los 5 min, pero como mucho
        // un refresco forzado cada 30 s.
        github.Installations[33] = "newco";
        await Assert.ThrowsAsync<GitHubUnavailableException>(() => credentials.GetTokenAsync("newco", "x", Ct));
        Assert.Equal(1, github.InstallationListCalls);
        time.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(github.TokenFor(33, 1), await credentials.GetTokenAsync("newco", "x", Ct));
        Assert.Equal(2, github.InstallationListCalls);

        // Sin instalación para ese dueño: error claro, nunca una instalación al azar; y sin volver a pedir la lista enseguida.
        var ex = await Assert.ThrowsAsync<GitHubUnavailableException>(() => credentials.GetTokenAsync("otro", "repo", Ct));
        Assert.Equal("La app de GitHub no tiene acceso a otro/repo: añádelo desde «Elegir repos»", ex.Message);
        for (var i = 0; i < 5; i++)
        {
            await Assert.ThrowsAsync<GitHubUnavailableException>(() => credentials.GetTokenAsync("desconocido" + i, "repo", Ct));
        }

        Assert.Equal(2, github.InstallationListCalls);
        Assert.DoesNotContain(github.Requests, r => r.Path.Contains("access_tokens", StringComparison.Ordinal) && !r.Path.Contains("/11/", StringComparison.Ordinal) && !r.Path.Contains("/33/", StringComparison.Ordinal));

        // La lista se cachea 5 minutos para los dueños conocidos.
        var calls = github.InstallationListCalls;
        time.Advance(TimeSpan.FromMinutes(4));
        await credentials.GetTokenAsync("acme", "web", Ct);
        Assert.Equal(calls, github.InstallationListCalls);
        time.Advance(TimeSpan.FromMinutes(2));
        await credentials.GetTokenAsync("acme", "web", Ct);
        Assert.Equal(calls + 1, github.InstallationListCalls);
    }

    [Fact]
    public async Task Ten_concurrent_requests_without_a_cached_token_ask_GitHub_for_a_single_token()
    {
        var github = new FakeAppHandler { AccessTokenDelay = TimeSpan.FromMilliseconds(200) };
        github.Installations[11] = "acme";
        using var credentials = Create(github, AppOptions(), out _, out _);

        var tokens = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => credentials.GetTokenAsync("acme", "web", Ct), Ct)));

        Assert.Single(tokens.Distinct());
        Assert.Equal(1, github.AccessTokenPosts);
        Assert.Equal(1, github.InstallationListCalls);
    }

    [Fact]
    public async Task App_mode_without_a_repository_owner_is_refused_and_rejected_app_credentials_are_explained()
    {
        var github = new FakeAppHandler { InstallationsStatus = HttpStatusCode.Unauthorized };
        using var credentials = Create(github, AppOptions(), out _, out _);

        var noOwner = await Assert.ThrowsAsync<GitHubUnavailableException>(() => credentials.GetTokenAsync(null, null, Ct));
        Assert.Equal(GitHubCredentials.AppRequiresRepositoryReason, noOwner.Message);

        var rejected = await Assert.ThrowsAsync<GitHubUnavailableException>(() => credentials.GetTokenAsync("acme", "web", Ct));
        Assert.Equal(GitHubCredentials.AppCredentialsRejectedReason, rejected.Message);
    }

    [Theory]
    [InlineData("repos/acme/web/issues/3", "acme", "web")]
    [InlineData("repos/ac%2Dme/web/pulls?state=open", "ac-me", "web")]
    [InlineData("/repos/acme/web", "acme", "web")]
    [InlineData("user", null, null)]
    [InlineData("user/repos?affiliation=owner", null, null)]
    [InlineData("installation/repositories", null, null)]
    public void Every_repository_call_maps_to_its_owner(string path, string? owner, string? repo) =>
        Assert.Equal((owner, repo), GitHubApiClient.OwnerOf(path));

    [Fact]
    public async Task Identity_in_App_mode_is_the_bot_and_does_not_call_user()
    {
        var github = new FakeAppHandler();
        var options = AppOptions();
        using var client = new GitHubApiClient(Options.Create(options));
        var identity = new GitHubIdentity(client, Options.Create(options));

        Assert.Equal("codenetix-abc123[bot]", await identity.GetLoginAsync(Ct));
        Assert.Empty(github.Requests);
    }

    [Fact]
    public void Registration_and_credentials_never_print_secrets()
    {
        var registration = new GitHubAppRegistration(1, "slug", "https://github.com/apps/slug", "Iv1.x", "client-secret-value-0123", "webhook-secret-value", Pem, "octo", "User");

        Assert.DoesNotContain("client-secret", registration.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE KEY", registration.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE KEY", App.ToString(), StringComparison.Ordinal);
        var secrets = registration.SecretValues().ToList();
        Assert.Contains("client-secret-value-0123", secrets);
        Assert.Contains("webhook-secret-value", secrets);
        Assert.Contains(Pem.Trim(), secrets);

        // Cada línea del cuerpo de la PEM también (un volcado parcial no debe verse).
        var bodyLine = Pem.Split('\n')[1].Trim();
        Assert.Contains(bodyLine, secrets);
    }

    // --- Utilidades -------------------------------------------------------------------------

    private static GitHubOptions AppOptions()
    {
        var options = new GitHubOptions { ApiUrl = "https://api.github.test", Token = "ghp_ignoredWhileAppIsConnected01" };
        options.UseApp(App);
        return options;
    }

    private static GitHubCredentials Create(FakeAppHandler handler, GitHubOptions options, out ManualTimeProvider time, out RecordingRedactor redactor)
    {
        if (string.IsNullOrEmpty(options.ApiUrl) || options.ApiUrl == GitHubOptions.DefaultApiUrl)
        {
            options.ApiUrl = "https://api.github.test";
        }

        time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero));
        handler.Time = time;
        redactor = new RecordingRedactor();
        return new GitHubCredentials(Options.Create(options), redactor, time, handler, TimeSpan.FromSeconds(10));
    }

    private static byte[] FromBase64Url(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", _ => string.Empty };
        return Convert.FromBase64String(padded);
    }

    internal sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class RecordingRedactor : ISecretRedactor
    {
        public ConcurrentBag<string> Added { get; } = [];

        public string Redact(string value) => value;

        public void AddSecrets(IEnumerable<string> secrets)
        {
            foreach (var secret in secrets)
            {
                Added.Add(secret);
            }
        }
    }

    /// <summary>API de GitHub falsa en memoria: <c>/app/installations</c> y <c>access_tokens</c>; los tokens caducan en 1 h.</summary>
    private sealed class FakeAppHandler : HttpMessageHandler
    {
        private int _accessTokenPosts;
        private int _installationListCalls;
        private readonly ConcurrentDictionary<long, int> _issued = new();

        public ConcurrentDictionary<long, string> Installations { get; } = new();

        public ConcurrentQueue<(string Path, string Authorization)> Requests { get; } = new();

        public TimeSpan AccessTokenDelay { get; init; }

        public HttpStatusCode InstallationsStatus { get; init; } = HttpStatusCode.OK;

        public ManualTimeProvider? Time { get; set; }

        public int AccessTokenPosts => Volatile.Read(ref _accessTokenPosts);

        public int InstallationListCalls => Volatile.Read(ref _installationListCalls);

        public string TokenFor(long installation, int sequence) => $"ghs_install{installation}seq{sequence}abcdefghijklmnop";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Enqueue((path, request.Headers.Authorization?.Parameter ?? string.Empty));
            if (path == "/app/installations")
            {
                Interlocked.Increment(ref _installationListCalls);
                if (InstallationsStatus != HttpStatusCode.OK)
                {
                    return Json(InstallationsStatus, new { message = "Bad credentials" });
                }

                return Json(HttpStatusCode.OK, Installations.Select(i => new
                {
                    id = i.Key,
                    app_id = AppId,
                    account = new { login = i.Value, type = "User" },
                    repository_selection = "selected",
                    html_url = $"https://github.com/settings/installations/{i.Key}",
                    suspended_at = (string?)null,
                }).ToArray());
            }

            if (path.StartsWith("/app/installations/", StringComparison.Ordinal) && path.EndsWith("/access_tokens", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _accessTokenPosts);
                if (AccessTokenDelay > TimeSpan.Zero)
                {
                    await Task.Delay(AccessTokenDelay, cancellationToken);
                }

                var id = long.Parse(path.Split('/')[3], CultureInfo.InvariantCulture);
                var sequence = _issued.AddOrUpdate(id, 1, (_, n) => n + 1);
                var now = Time?.GetUtcNow() ?? DateTimeOffset.UtcNow;
                return Json(HttpStatusCode.Created, new
                {
                    token = TokenFor(id, sequence),
                    expires_at = now.AddHours(1).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                    permissions = new { contents = "write" },
                    repository_selection = "selected",
                });
            }

            return Json(HttpStatusCode.NotFound, new { message = "Not Found" });
        }

        private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        };
    }
}
