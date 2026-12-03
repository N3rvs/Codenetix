using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeNetix.Contracts;
using Microsoft.Extensions.Options;

namespace CodeNetix.GitHub;

/// <summary>Con qué credencial trabaja el módulo GitHub (historia 9.1).</summary>
public enum GitHubCredentialMode
{
    /// <summary>Sin token ni app: no se puede llamar a GitHub.</summary>
    None,

    /// <summary>Token personal (<c>CODENETIX__GitHub__Token</c> o el guardado en el Panel), o el <c>GITHUB_TOKEN</c> de Actions.</summary>
    Token,

    /// <summary>GitHub App de la instancia: tokens de instalación de una hora que se renuevan solos.</summary>
    App,
}

/// <summary>Instalación de la GitHub App (<c>GET /app/installations</c>).</summary>
/// <param name="AllRepositories"><c>repository_selection = all</c>; si no, una selección de repos.</param>
/// <param name="HtmlUrl">Página de ajustes de la instalación en GitHub (<c>html_url</c>), si viene.</param>
/// <param name="ActionsRead">La instalación tiene permiso de lectura de <c>actions</c> (historia 9.4).</param>
/// <param name="ChecksRead">La instalación tiene permiso de lectura de <c>checks</c> (historia 9.4).</param>
public sealed record GitHubInstallation(
    long Id,
    long AppId,
    string AccountLogin,
    string AccountType,
    bool AllRepositories,
    string? HtmlUrl,
    bool Suspended,
    bool ActionsRead = true,
    bool ChecksRead = true);

/// <summary>
/// Proveedor de credenciales del módulo GitHub (historia 9.1). Sustituye a la lectura directa de
/// <see cref="GitHubOptions.Token"/>:
/// <list type="bullet">
/// <item>Modo <c>Token</c>: el token vigente de las opciones (se lee en cada uso: se puede rotar desde el Panel).</item>
/// <item>Modo <c>App</c>: JWT RS256 firmado con la clave privada de la app (<c>iat = ahora − 60 s</c>,
/// <c>exp = ahora + 9 min</c>, <c>iss = AppId</c>) → correspondencia dueño → instalación (<c>GET /app/installations</c>,
/// paginado, 5 minutos en caché y refresco ante un dueño desconocido) → token de instalación
/// (<c>POST /app/installations/{id}/access_tokens</c>) en caché hasta <c>expires_at − 5 min</c>, con un cerrojo por
/// instalación (peticiones concurrentes piden un solo token). Cada token emitido entra en el redactor al momento.</item>
/// </list>
/// Las peticiones con JWT nunca siguen redirecciones. Ningún mensaje de error incluye credenciales.
/// </summary>
internal sealed class GitHubCredentials : IDisposable
{
    public const string AppRequiresRepositoryReason =
        "con la app de GitHub esta operación necesita un repositorio concreto (owner/repo)";

    public const string AppCredentialsRejectedReason =
        "GitHub rechaza las credenciales de la app de GitHub (¿se ha borrado la app o se ha regenerado su clave?): vuelve a conectarla desde Configuración";

    public const string InstallationGoneReason =
        "la instalación de la app de GitHub ya no existe: vuelve a elegir repos desde Configuración";

    public static readonly TimeSpan InstallationsCacheDuration = TimeSpan.FromMinutes(5);

    /// <summary>Mínimo entre refrescos forzados por un dueño desconocido (no se martillea <c>GET /app/installations</c>).</summary>
    public static readonly TimeSpan MinForcedRefreshInterval = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan TokenRenewalMargin = TimeSpan.FromMinutes(5);

    public static readonly TimeSpan JwtBackdate = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan JwtLifetime = TimeSpan.FromMinutes(9);

    /// <summary>Máximo de páginas de 100 de <c>GET /app/installations</c>.</summary>
    public const int MaxInstallationPages = 10;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IOptions<GitHubOptions> _options;
    private readonly ISecretRedactor? _redactor;
    private readonly TimeProvider _time;
    private readonly HttpClient _http;
    private readonly Lock _lock = new();
    private AppCache? _cache;

    public GitHubCredentials(IOptions<GitHubOptions> options)
        : this(options, redactor: null, TimeProvider.System, handler: null, GitHubApiClient.DefaultTimeout)
    {
    }

    public GitHubCredentials(IOptions<GitHubOptions> options, ISecretRedactor redactor, TimeProvider time)
        : this(options, redactor, time, handler: null, GitHubApiClient.DefaultTimeout)
    {
    }

    /// <summary>Pruebas: <paramref name="handler"/> simula GitHub (el cliente no lo libera).</summary>
    internal GitHubCredentials(IOptions<GitHubOptions> options, ISecretRedactor? redactor, TimeProvider time, HttpMessageHandler? handler, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _options = options;
        _redactor = redactor;
        _time = time;
        _http = handler is null
            ? new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), AllowAutoRedirect = false }) { Timeout = timeout }
            : new HttpClient(handler, disposeHandler: false) { Timeout = timeout };
    }

    /// <summary>Modo vigente (se evalúa en cada llamada: Host puede conectar o desconectar la app en caliente).</summary>
    public GitHubCredentialMode Mode
    {
        get
        {
            var options = _options.Value;
            if (options.App is not null)
            {
                return GitHubCredentialMode.App;
            }

            return string.IsNullOrWhiteSpace(options.Token) ? GitHubCredentialMode.None : GitHubCredentialMode.Token;
        }
    }

    /// <summary>App activa (modo <c>App</c>) o <c>null</c>.</summary>
    public GitHubAppCredentials? ActiveApp => _options.Value.App;

    /// <summary>
    /// Token para operar sobre <paramref name="owner"/>/<paramref name="repo"/>. En modo <c>Token</c>, el de las opciones
    /// (o <c>null</c> si no hay, como hasta ahora: el clon de un repositorio público o local no lo necesita). En modo
    /// <c>App</c>, el de la instalación del dueño; sin instalación, <see cref="GitHubUnavailableException"/> con
    /// <see cref="NotInstalledReason"/> (nunca se toma una instalación al azar).
    /// </summary>
    public async Task<string?> GetTokenAsync(string? owner, string? repo, CancellationToken cancellationToken)
    {
        var options = _options.Value;
        if (options.App is not { } app)
        {
            var token = options.Token?.Trim();
            return string.IsNullOrEmpty(token) ? null : token;
        }

        if (string.IsNullOrWhiteSpace(owner))
        {
            throw new GitHubUnavailableException(AppRequiresRepositoryReason);
        }

        var installationId = await FindInstallationIdAsync(app, owner.Trim(), cancellationToken).ConfigureAwait(false)
            ?? throw new GitHubUnavailableException(NotInstalledReason(owner.Trim(), repo?.Trim()));
        return await GetInstallationTokenAsync(app, installationId, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Mensaje cuando la app no está instalada para ese dueño (o ese repositorio no está en la selección).</summary>
    public static string NotInstalledReason(string owner, string? repo) => GitHubAppReasons.NotInstalled(owner, repo);

    /// <summary>¿Está la instalación en la caché (vigente o no) de <paramref name="app"/>? Nunca llama a GitHub.</summary>
    public bool IsKnownInstallation(GitHubAppCredentials app, long installationId)
    {
        ArgumentNullException.ThrowIfNull(app);
        return Volatile.Read(ref _cache) is { } cache
            && cache.AppId == app.AppId
            && cache.Snapshot is { } snapshot
            && snapshot.ByOwner.Values.Contains(installationId);
    }

    /// <summary>Instalaciones de <paramref name="app"/> (JWT, paginado). Refresca la correspondencia dueño → instalación si es la app activa.</summary>
    public async Task<IReadOnlyList<GitHubInstallation>> ListInstallationsAsync(GitHubAppCredentials app, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(app);
        var installations = await FetchInstallationsAsync(app, cancellationToken).ConfigureAwait(false);
        var cache = CacheFor(app);
        cache.Store(installations, _time.GetUtcNow());
        return installations;
    }

    /// <summary><c>GET /app/installations/{id}</c> con JWT: la instalación si es de <paramref name="app"/>; <c>null</c> si GitHub no la ve.</summary>
    public async Task<GitHubInstallation?> GetInstallationAsync(GitHubAppCredentials app, long installationId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (installationId <= 0)
        {
            return null;
        }

        using var response = await SendAppAsync(
            HttpMethod.Get,
            string.Create(CultureInfo.InvariantCulture, $"app/installations/{installationId}"),
            CreateJwt(app),
            cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureAppSuccess(response, HttpStatusCode.OK);
        using var document = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
        var installation = ParseInstallation(document.RootElement);
        return installation is not null && installation.AppId == app.AppId ? installation : null;
    }

    /// <summary>Token de la instalación <paramref name="installationId"/> de <paramref name="app"/> (caché y cerrojo por instalación).</summary>
    public async Task<string> GetInstallationTokenAsync(GitHubAppCredentials app, long installationId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(app);
        var cache = CacheFor(app);
        var slot = cache.Tokens.GetOrAdd(installationId, _ => new TokenSlot());
        if (slot.Current is { } cached && cached.IsFresh(_time.GetUtcNow()))
        {
            return cached.Value;
        }

        await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (slot.Current is { } raced && raced.IsFresh(_time.GetUtcNow()))
            {
                return raced.Value;
            }

            using var response = await SendAppAsync(
                HttpMethod.Post,
                string.Create(CultureInfo.InvariantCulture, $"app/installations/{installationId}/access_tokens"),
                CreateJwt(app),
                cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                cache.Forget(installationId);
                throw new GitHubUnavailableException(InstallationGoneReason);
            }

            EnsureAppSuccess(response, HttpStatusCode.Created);
            using var document = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("token", out var tokenElement)
                || tokenElement.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(tokenElement.GetString())
                || !root.TryGetProperty("expires_at", out var expiresElement)
                || expiresElement.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(expiresElement.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expiresAt))
            {
                throw new GitHubUnavailableException(GitHubApiClient.NotRespondingReason);
            }

            var token = tokenElement.GetString()!.Trim();

            // Al redactor antes de cualquier otra E/S con él.
            _redactor?.AddSecrets([token]);
            slot.Current = new CachedToken(token, expiresAt);
            return token;
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    /// <summary>GitHub ha rechazado <paramref name="token"/> (401): se descarta para pedir otro en la siguiente llamada.</summary>
    public void Invalidate(string token)
    {
        if (Volatile.Read(ref _cache) is not { } cache)
        {
            return;
        }

        foreach (var slot in cache.Tokens.Values)
        {
            if (slot.Current is { } current && string.Equals(current.Value, token, StringComparison.Ordinal))
            {
                slot.Current = null;
            }
        }
    }

    /// <summary>Olvida instalaciones y tokens en caché (al conectar, desconectar o instalar la app).</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _cache = null;
        }
    }

    /// <summary>
    /// JWT RS256 de la app (<c>iat = ahora − 60 s</c>, <c>exp = ahora + 9 min</c>, <c>iss = AppId</c>) firmado con su clave
    /// privada PEM (PKCS#1 o PKCS#8), solo con <see cref="System.Security.Cryptography"/>.
    /// </summary>
    internal static string CreateJwt(GitHubAppCredentials app, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(app);
        var header = Base64Url("""{"alg":"RS256","typ":"JWT"}"""u8);
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new JwtPayload(
            (now - JwtBackdate).ToUnixTimeSeconds(),
            (now + JwtLifetime).ToUnixTimeSeconds(),
            app.AppId.ToString(CultureInfo.InvariantCulture))));
        var signingInput = header + "." + payload;

        using var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(app.PrivateKeyPem);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            // Sin el detalle: podría citar parte de la clave.
            throw new GitHubUnavailableException("la clave privada guardada de la app de GitHub no es válida: vuelve a conectarla desde Configuración");
        }

        var signature = rsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return signingInput + "." + Base64Url(signature);
    }

    /// <summary>Instalación activa para <paramref name="owner"/> en modo <c>App</c>, o <c>null</c> fuera de modo <c>App</c> / sin instalación.</summary>
    public async Task<GitHubInstallation?> FindInstallationForOwnerAsync(string owner, CancellationToken cancellationToken)
    {
        if (_options.Value.App is not { } app || string.IsNullOrWhiteSpace(owner))
        {
            return null;
        }

        var trimmed = owner.Trim();
        var cache = CacheFor(app);
        var now = _time.GetUtcNow();
        if (cache.Snapshot is { } snapshot && now - snapshot.LoadedAt < InstallationsCacheDuration
            && snapshot.InstallationsByOwner.TryGetValue(trimmed, out var cached))
        {
            return cached;
        }

        _ = await FindInstallationIdAsync(app, trimmed, cancellationToken).ConfigureAwait(false);
        return cache.Snapshot is { } updated && updated.InstallationsByOwner.TryGetValue(trimmed, out var resolved)
            ? resolved
            : null;
    }

    public void Dispose() => _http.Dispose();

    private string CreateJwt(GitHubAppCredentials app) => CreateJwt(app, _time.GetUtcNow());

    private async Task<long?> FindInstallationIdAsync(GitHubAppCredentials app, string owner, CancellationToken cancellationToken)
    {
        var cache = CacheFor(app);
        var now = _time.GetUtcNow();
        var snapshot = cache.Snapshot;
        if (snapshot is not null && now - snapshot.LoadedAt < InstallationsCacheDuration && snapshot.ByOwner.TryGetValue(owner, out var known))
        {
            return known;
        }

        await cache.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Otra petición pudo refrescar mientras se esperaba: se aprovecha sin volver a pedir.
            var current = cache.Snapshot;
            if (current is not null && !ReferenceEquals(current, snapshot) && current.ByOwner.TryGetValue(owner, out var refreshed))
            {
                return refreshed;
            }

            if (current is not null && !ReferenceEquals(current, snapshot) && _time.GetUtcNow() - current.LoadedAt < InstallationsCacheDuration)
            {
                return null;
            }

            // Dueño desconocido con una lista vigente y reciente: como mucho un refresco forzado cada 30 s.
            if (current is not null && !current.ByOwner.ContainsKey(owner) && _time.GetUtcNow() - current.LoadedAt < MinForcedRefreshInterval)
            {
                return null;
            }

            IReadOnlyList<GitHubInstallation> installations;
            try
            {
                installations = await FetchInstallationsAsync(app, cancellationToken).ConfigureAwait(false);
            }
            catch (GitHubUnavailableException) when (current is not null && current.ByOwner.TryGetValue(owner, out _))
            {
                // GitHub no responde al refrescar: la correspondencia caducada sigue siendo la mejor pista.
                return current.ByOwner[owner];
            }

            var stored = cache.Store(installations, _time.GetUtcNow());
            return stored.ByOwner.TryGetValue(owner, out var found) ? found : null;
        }
        finally
        {
            cache.Gate.Release();
        }
    }

    private async Task<IReadOnlyList<GitHubInstallation>> FetchInstallationsAsync(GitHubAppCredentials app, CancellationToken cancellationToken)
    {
        var result = new List<GitHubInstallation>();
        var seen = new HashSet<long>();
        for (var page = 1; page <= MaxInstallationPages; page++)
        {
            using var response = await SendAppAsync(
                HttpMethod.Get,
                string.Create(CultureInfo.InvariantCulture, $"app/installations?per_page=100&page={page}"),
                CreateJwt(app),
                cancellationToken).ConfigureAwait(false);
            EnsureAppSuccess(response, HttpStatusCode.OK);
            using var document = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new GitHubUnavailableException(GitHubApiClient.NotRespondingReason);
            }

            var count = 0;
            foreach (var item in document.RootElement.EnumerateArray())
            {
                count++;
                if (ParseInstallation(item) is { } installation && installation.AppId == app.AppId && seen.Add(installation.Id))
                {
                    result.Add(installation);
                }
            }

            if (count < 100)
            {
                break;
            }
        }

        return result;
    }

    internal static GitHubInstallation? ParseInstallation(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object
            || !item.TryGetProperty("id", out var idElement)
            || !idElement.TryGetInt64(out var id)
            || id <= 0
            || !item.TryGetProperty("account", out var account)
            || account.ValueKind != JsonValueKind.Object
            || !account.TryGetProperty("login", out var loginElement)
            || loginElement.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(loginElement.GetString()))
        {
            return null;
        }

        var appId = item.TryGetProperty("app_id", out var appIdElement) && appIdElement.TryGetInt64(out var parsedAppId) ? parsedAppId : 0;
        var type = account.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String ? typeElement.GetString()! : "User";
        var all = item.TryGetProperty("repository_selection", out var selection)
            && selection.ValueKind == JsonValueKind.String
            && string.Equals(selection.GetString(), "all", StringComparison.Ordinal);
        var htmlUrl = item.TryGetProperty("html_url", out var html) && html.ValueKind == JsonValueKind.String ? html.GetString() : null;
        var suspended = item.TryGetProperty("suspended_at", out var suspendedAt) && suspendedAt.ValueKind == JsonValueKind.String;
        var actionsRead = false;
        var checksRead = false;
        if (item.TryGetProperty("permissions", out var permissions) && permissions.ValueKind == JsonValueKind.Object)
        {
            actionsRead = permissions.TryGetProperty("actions", out var actions)
                && actions.ValueKind == JsonValueKind.String
                && actions.GetString() is "read" or "write";
            checksRead = permissions.TryGetProperty("checks", out var checks)
                && checks.ValueKind == JsonValueKind.String
                && checks.GetString() is "read" or "write";
        }

        return new GitHubInstallation(id, appId, loginElement.GetString()!, type, all, htmlUrl, suspended, actionsRead, checksRead);
    }

    /// <summary>Petición a la API de GitHub (sin seguir redirecciones). Con <paramref name="jwt"/>, <c>Authorization: Bearer</c>.</summary>
    internal async Task<HttpResponseMessage> SendAppAsync(HttpMethod method, string relativePath, string? jwt, CancellationToken cancellationToken)
    {
        var baseUri = ApiBaseUri();
        using var request = new HttpRequestMessage(method, new Uri(baseUri, relativePath));
        if (jwt is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        }

        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", GitHubApiClient.ApiVersion);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("CodeNetix", "1.0"));
        if (method == HttpMethod.Post)
        {
            request.Content = new ByteArrayContent([]);
        }

        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException
            || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new GitHubUnavailableException(GitHubApiClient.NotRespondingReason);
        }
    }

    internal Uri ApiBaseUri()
    {
        var configured = _options.Value.ApiUrl;
        var apiUrl = string.IsNullOrWhiteSpace(configured) ? GitHubOptions.DefaultApiUrl : configured.Trim();
        if (!Uri.TryCreate(apiUrl.EndsWith('/') ? apiUrl : apiUrl + "/", UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp))
        {
            throw new GitHubUnavailableException("CODENETIX__GitHub__ApiUrl no es una URL http(s) válida");
        }

        return baseUri;
    }

    internal static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JsonException or IOException or HttpRequestException)
        {
            throw new GitHubUnavailableException(GitHubApiClient.NotRespondingReason);
        }
    }

    /// <summary>401/403 → credenciales de la app; 429 o límite → rate limit; el resto (redirecciones incluidas) → no responde.</summary>
    private static void EnsureAppSuccess(HttpResponseMessage response, HttpStatusCode expected)
    {
        if (response.StatusCode == expected)
        {
            return;
        }

        var rateLimited = response.StatusCode == HttpStatusCode.TooManyRequests
            || (response.StatusCode == HttpStatusCode.Forbidden
                && ((response.Headers.TryGetValues("x-ratelimit-remaining", out var values) && values.Any(v => v.Trim() == "0"))
                    || response.Headers.RetryAfter is not null));
        if (rateLimited)
        {
            throw new GitHubUnavailableException(GitHubApiClient.RateLimitedReason);
        }

        throw new GitHubUnavailableException(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            ? AppCredentialsRejectedReason
            : GitHubApiClient.NotRespondingReason);
    }

    private AppCache CacheFor(GitHubAppCredentials app)
    {
        lock (_lock)
        {
            if (_cache is not { } cache || cache.AppId != app.AppId)
            {
                cache = new AppCache(app.AppId);
                _cache = cache;
            }

            return cache;
        }
    }

    private static string Base64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed record JwtPayload(
        [property: System.Text.Json.Serialization.JsonPropertyName("iat")] long Iat,
        [property: System.Text.Json.Serialization.JsonPropertyName("exp")] long Exp,
        [property: System.Text.Json.Serialization.JsonPropertyName("iss")] string Iss);

    /// <summary>Caché de una app: dueño → instalación y token por instalación.</summary>
    private sealed class AppCache(long appId)
    {
        public long AppId { get; } = appId;

        public SemaphoreSlim Gate { get; } = new(1, 1);

        public ConcurrentDictionary<long, TokenSlot> Tokens { get; } = new();

        public InstallationSnapshot? Snapshot => Volatile.Read(ref _snapshot);

        private InstallationSnapshot? _snapshot;

        public InstallationSnapshot Store(IReadOnlyList<GitHubInstallation> installations, DateTimeOffset now)
        {
            var byOwner = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var installationsByOwner = new Dictionary<string, GitHubInstallation>(StringComparer.OrdinalIgnoreCase);
            foreach (var installation in installations.Where(i => !i.Suspended))
            {
                byOwner.TryAdd(installation.AccountLogin, installation.Id);
                installationsByOwner.TryAdd(installation.AccountLogin, installation);
            }

            var snapshot = new InstallationSnapshot(byOwner, installationsByOwner, now);
            Volatile.Write(ref _snapshot, snapshot);
            return snapshot;
        }

        public void Forget(long installationId)
        {
            Tokens.TryRemove(installationId, out _);
            Volatile.Write(ref _snapshot, null);
        }
    }

    private sealed record InstallationSnapshot(
        IReadOnlyDictionary<string, long> ByOwner,
        IReadOnlyDictionary<string, GitHubInstallation> InstallationsByOwner,
        DateTimeOffset LoadedAt);

    private sealed class TokenSlot
    {
        private CachedToken? _current;

        public SemaphoreSlim Gate { get; } = new(1, 1);

        public CachedToken? Current
        {
            get => Volatile.Read(ref _current);
            set => Volatile.Write(ref _current, value);
        }
    }

    private sealed record CachedToken(string Value, DateTimeOffset ExpiresAt)
    {
        public bool IsFresh(DateTimeOffset now) => ExpiresAt - TokenRenewalMargin > now;

        /// <summary>Sin el token: el <c>ToString</c> de un record lo imprimiría.</summary>
        public override string ToString() => $"token de instalación (caduca {ExpiresAt:O})";
    }
}
