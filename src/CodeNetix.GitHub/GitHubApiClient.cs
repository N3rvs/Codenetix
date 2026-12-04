using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CodeNetix.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CodeNetix.GitHub;

/// <summary>Respuesta de <see cref="GitHubApiClient.GetAsync"/>: <see cref="Body"/> solo en 2xx.</summary>
/// <param name="RateLimited">429, o 403 con <c>x-ratelimit-remaining: 0</c>.</param>
/// <param name="Link">Cabecera <c>Link</c> de paginación (solo en 2xx), o <c>null</c>.</param>
/// <param name="ErrorBody">Cuerpo JSON de error en respuestas no 2xx (cuando el servidor devuelve JSON), o <c>null</c>.</param>
/// <param name="ETag">Cabecera <c>ETag</c> (en 2xx y en <c>304</c>), o <c>null</c>.</param>
/// <param name="RetryAfter">Con <paramref name="RateLimited"/>: espera que indica GitHub (<c>retry-after</c> o <c>x-ratelimit-reset</c>), o <c>null</c>.</param>
internal sealed record GitHubResponse(
    HttpStatusCode Status,
    JsonElement? Body,
    bool RateLimited,
    string? Link = null,
    JsonElement? ErrorBody = null,
    string? ETag = null,
    TimeSpan? RetryAfter = null);

/// <summary>Registro descargado (historia 9.4): <see cref="Text"/> es la cola del registro, solo en 2xx.</summary>
internal sealed record GitHubLogResponse(HttpStatusCode Status, string? Text, bool Truncated, bool RateLimited, TimeSpan? RetryAfter, string? Highlights = null);

/// <summary>
/// Cliente HTTP mínimo de la API REST de GitHub. Envía <c>Authorization: Bearer</c>,
/// <c>Accept: application/vnd.github+json</c> y <c>X-GitHub-Api-Version: 2022-11-28</c>, con un timeout
/// de 10 s. Las redirecciones no se siguen automáticamente (.NET quitaría <c>Authorization</c>): se sigue
/// una sola 301/302/307/308 si va al mismo esquema y host que <c>ApiUrl</c>; si no, GitHub "no responde".
/// Los errores de red y los timeouts se convierten en <see cref="GitHubUnavailableException"/> sin citar
/// el token (la excepción original no se adjunta para no arrastrar detalles de la petición).
/// </summary>
internal sealed class GitHubApiClient : IDisposable
{
    public const string ApiVersion = "2022-11-28";
    public const string InvalidTokenReason = "el token de GitHub no es válido o no tiene permisos";
    public const string NotRespondingReason = "GitHub no responde";
    public const string RateLimitedReason = "GitHub ha limitado las peticiones (rate limit); vuelve a intentarlo más tarde";

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient _http;

    // Se lee en cada petición (no se copia el valor): en serve el token se puede cambiar desde el Panel (historia 8.1).
    private readonly IOptions<GitHubOptions> _options;
    private readonly GitSafetyGuard _safetyGuard;
    private readonly GitHubCredentials _credentials;
    private readonly GitHubCredentials? _ownedCredentials;

    public GitHubApiClient(IOptions<GitHubOptions> options)
        : this(options, new GitSafetyGuard(NullLogger<GitSafetyGuard>.Instance), DefaultTimeout)
    {
    }

    public GitHubApiClient(IOptions<GitHubOptions> options, GitSafetyGuard safetyGuard)
        : this(options, safetyGuard, DefaultTimeout)
    {
    }

    /// <summary>Composición: el proveedor de credenciales compartido (modo <c>Token</c> o <c>App</c>, historia 9.1).</summary>
    [ActivatorUtilitiesConstructor]
    public GitHubApiClient(IOptions<GitHubOptions> options, GitSafetyGuard safetyGuard, GitHubCredentials credentials)
        : this(options, safetyGuard, DefaultTimeout, credentials)
    {
    }

    internal GitHubApiClient(IOptions<GitHubOptions> options, TimeSpan timeout)
        : this(options, new GitSafetyGuard(NullLogger<GitSafetyGuard>.Instance), timeout)
    {
    }

    internal GitHubApiClient(IOptions<GitHubOptions> options, GitSafetyGuard safetyGuard, TimeSpan timeout, GitHubCredentials? credentials = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(safetyGuard);
        _options = options;
        _safetyGuard = safetyGuard;
        if (credentials is null)
        {
            _ownedCredentials = new GitHubCredentials(options);
            _credentials = _ownedCredentials;
        }
        else
        {
            _credentials = credentials;
        }

        _http = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = false,
        })
        {
            Timeout = timeout,
        };

        // Descargas de registros desde URL firmadas (historia 9.4): otro cliente, sin credenciales ni redirecciones.
        _downloadHttp = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = false,
            UseCookies = false,
            Credentials = null,
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    private readonly HttpClient _downloadHttp;

    /// <summary>Proveedor de credenciales en uso.</summary>
    internal GitHubCredentials Credentials => _credentials;

    /// <summary>
    /// <c>GET {ApiUrl}/{relativePath}</c>. Lanza <see cref="GitHubUnavailableException"/> ante red caída,
    /// timeout, cuerpo no JSON, redirección a otro host o falta de token.
    /// </summary>
    public Task<GitHubResponse> GetAsync(string relativePath, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Get, relativePath, null, null, cancellationToken);

    /// <summary>
    /// <c>GET</c> con el token de la instalación <paramref name="installationId"/> de la app activa (p. ej.
    /// <c>installation/repositories</c>, que no lleva dueño en la ruta). Solo en modo <c>App</c>.
    /// </summary>
    public Task<GitHubResponse> GetAsInstallationAsync(long installationId, string relativePath, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Get, relativePath, null, null, cancellationToken, installationId);

    /// <summary>
    /// <c>GET</c> condicional: con <paramref name="ifNoneMatch"/> envía <c>If-None-Match</c> y un <c>304</c> vuelve con
    /// <see cref="GitHubResponse.Status"/> <c>NotModified</c>, sin cuerpo (GitHub no lo cuenta en el rate limit).
    /// </summary>
    public Task<GitHubResponse> GetAsync(string relativePath, string? ifNoneMatch, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Get, relativePath, null, string.IsNullOrWhiteSpace(ifNoneMatch) ? null : ifNoneMatch.Trim(), cancellationToken);

    /// <summary>
    /// <c>POST {ApiUrl}/{relativePath}</c> con <paramref name="payload"/> como JSON. Mismas reglas que
    /// <see cref="GetAsync"/> (la redirección se sigue con el mismo método y cuerpo). Sin reintentos: un
    /// <c>POST</c> no es idempotente.
    /// </summary>
    public Task<GitHubResponse> PostAsync(string relativePath, object payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return SendAsync(HttpMethod.Post, relativePath, JsonSerializer.SerializeToUtf8Bytes(payload), null, cancellationToken);
    }

    private async Task<GitHubResponse> SendAsync(HttpMethod method, string relativePath, byte[]? jsonBody, string? ifNoneMatch, CancellationToken cancellationToken, long? installationId = null)
    {
        if (IsMergeEndpointPath(relativePath))
        {
            _safetyGuard.EnsureMergeForbidden("github api merge", relativePath);
        }

        var settings = _options.Value;

        // Historia 9.1: el token sale del proveedor de credenciales (modo Token: el de siempre; modo App: el de la
        // instalación del dueño del repositorio de la ruta). Ver OwnerOf.
        string? token;
        if (installationId is { } id)
        {
            token = settings.App is { } app
                ? await _credentials.GetInstallationTokenAsync(app, id, cancellationToken).ConfigureAwait(false)
                : null;
        }
        else
        {
            var (owner, repo) = OwnerOf(relativePath);
            token = await _credentials.GetTokenAsync(owner, repo, cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrEmpty(token))
        {
            throw new GitHubUnavailableException(InvalidTokenReason);
        }

        var apiUrl = string.IsNullOrWhiteSpace(settings.ApiUrl) ? GitHubOptions.DefaultApiUrl : settings.ApiUrl.Trim();
        if (!Uri.TryCreate(apiUrl.EndsWith('/') ? apiUrl : apiUrl + "/", UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp))
        {
            throw new GitHubUnavailableException("CODENETIX__GitHub__ApiUrl no es una URL http(s) válida");
        }

        try
        {
            var uri = new Uri(baseUri, relativePath);
            var response = await SendOnceAsync(method, uri, jsonBody, ifNoneMatch, token, cancellationToken).ConfigureAwait(false);
            try
            {
                if (IsRedirect(response.StatusCode))
                {
                    // Repositorio renombrado o transferido: se sigue una vez, solo dentro del mismo esquema y host.
                    var location = response.Headers.Location;
                    var target = location is null ? null : location.IsAbsoluteUri ? location : new Uri(uri, location);
                    if (target is null
                        || !string.Equals(target.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(target.Authority, baseUri.Authority, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new GitHubUnavailableException(NotRespondingReason);
                    }

                    response.Dispose();
                    response = await SendOnceAsync(method, target, jsonBody, ifNoneMatch, token, cancellationToken).ConfigureAwait(false);
                }

                if (response.StatusCode == HttpStatusCode.Unauthorized && settings.App is not null)
                {
                    // Token de instalación revocado antes de tiempo: la siguiente llamada pide otro.
                    _credentials.Invalidate(token);
                }

                return await ReadAsync(response, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                response.Dispose();
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException
            || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new GitHubUnavailableException(NotRespondingReason);
        }
    }

    /// <summary>Plazo total para descargar un registro (cabeceras y cuerpo).</summary>
    public static readonly TimeSpan LogDownloadTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Tope de bytes que se leen de un registro, aunque sea más grande: se conserva lo último leído.</summary>
    public const long MaxLogBytesRead = 64L * 1024 * 1024;

    /// <summary>
    /// Historia 9.4: <c>GET {ApiUrl}/{relativePath}</c> de un registro de GitHub Actions (<c>…/actions/jobs/{id}/logs</c>). GitHub
    /// responde con una redirección a una URL firmada de descarga (otro host): se sigue una sola vez y <b>sin</b> la
    /// cabecera <c>Authorization</c> (el token no sale nunca hacia ese host), solo si es <c>https</c> (o el mismo esquema que
    /// <c>ApiUrl</c>, para un GitHub local) y sin credenciales en la URL. Del cuerpo se conservan solo los últimos
    /// <paramref name="maxBytes"/> bytes (se lee como mucho <see cref="MaxLogBytesRead"/>). Nunca se ejecuta ni interpreta.
    /// </summary>
    public async Task<GitHubLogResponse> GetLogTailAsync(string relativePath, int maxBytes, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);
        var settings = _options.Value;
        var (owner, repo) = OwnerOf(relativePath);
        var token = await _credentials.GetTokenAsync(owner, repo, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(token))
        {
            throw new GitHubUnavailableException(InvalidTokenReason);
        }

        var apiUrl = string.IsNullOrWhiteSpace(settings.ApiUrl) ? GitHubOptions.DefaultApiUrl : settings.ApiUrl.Trim();
        if (!Uri.TryCreate(apiUrl.EndsWith('/') ? apiUrl : apiUrl + "/", UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttps && baseUri.Scheme != Uri.UriSchemeHttp))
        {
            throw new GitHubUnavailableException("CODENETIX__GitHub__ApiUrl no es una URL http(s) válida");
        }

        using var total = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        total.CancelAfter(LogDownloadTimeout);
        try
        {
            var uri = new Uri(baseUri, relativePath);
            var response = await SendOnceAsync(HttpMethod.Get, uri, null, null, token, total.Token).ConfigureAwait(false);
            try
            {
                if (IsRedirect(response.StatusCode))
                {
                    var location = response.Headers.Location;
                    var target = location is null ? null : location.IsAbsoluteUri ? location : new Uri(uri, location);
                    if (target is null
                        || !string.IsNullOrEmpty(target.UserInfo)
                        || !(target.Scheme == Uri.UriSchemeHttps || string.Equals(target.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new GitHubUnavailableException(NotRespondingReason);
                    }

                    response.Dispose();

                    // La URL firmada ya autoriza la descarga: sin Authorization (ni ninguna otra credencial).
                    using var download = new HttpRequestMessage(HttpMethod.Get, target);
                    download.Headers.UserAgent.Add(new ProductInfoHeaderValue("CodeNetix", "1.0"));
                    response = await _downloadHttp.SendAsync(download, HttpCompletionOption.ResponseHeadersRead, total.Token).ConfigureAwait(false);
                }

                if (response.StatusCode == HttpStatusCode.Unauthorized && settings.App is not null)
                {
                    _credentials.Invalidate(token);
                }

                if (!response.IsSuccessStatusCode)
                {
                    var rateLimited = IsRateLimited(response);
                    return new GitHubLogResponse(response.StatusCode, null, false, rateLimited, rateLimited ? RetryAfterOf(response) : null);
                }

                await using var stream = await response.Content.ReadAsStreamAsync(total.Token).ConfigureAwait(false);
                var highlights = new CiLogHighlightCollector(MaxHighlightBytesRead);
                var (text, truncated) = await ReadTailAsync(stream, maxBytes, total.Token, highlights).ConfigureAwait(false);
                return new GitHubLogResponse(response.StatusCode, text, truncated, false, null, highlights.Text);
            }
            finally
            {
                response.Dispose();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new GitHubUnavailableException(NotRespondingReason);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or DecoderFallbackException)
        {
            throw new GitHubUnavailableException(NotRespondingReason);
        }
    }

    /// <summary>Tope (sin limpiar) de las líneas de fallo que se recogen de todo el registro; luego se recortan a 12 KiB ya limpias.</summary>
    internal const int MaxHighlightBytesRead = 20 * 1024;

    /// <summary>
    /// Lee <paramref name="stream"/> conservando sus últimos <paramref name="maxBytes"/> bytes (UTF-8, sin un carácter partido al
    /// principio) y, si se indica, recoge las líneas de fallo de todo lo leído con <paramref name="highlights"/>.
    /// </summary>
    internal static async Task<(string Text, bool Truncated)> ReadTailAsync(
        Stream stream,
        int maxBytes,
        CancellationToken cancellationToken,
        CiLogHighlightCollector? highlights = null)
    {
        var ring = new byte[maxBytes];
        var buffer = new byte[81920];
        long total = 0;
        var start = 0;
        var count = 0;
        int read;
        while (total < MaxLogBytesRead && (read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            total += read;
            highlights?.Add(buffer.AsSpan(0, read));
            var offset = 0;
            if (read >= maxBytes)
            {
                offset = read - maxBytes;
                Buffer.BlockCopy(buffer, offset, ring, 0, maxBytes);
                start = 0;
                count = maxBytes;
                continue;
            }

            for (var i = 0; i < read; i++)
            {
                var position = (start + count) % maxBytes;
                ring[position] = buffer[i];
                if (count < maxBytes)
                {
                    count++;
                }
                else
                {
                    start = (start + 1) % maxBytes;
                }
            }
        }

        highlights?.Complete();
        var tail = new byte[count];
        for (var i = 0; i < count; i++)
        {
            tail[i] = ring[(start + i) % maxBytes];
        }

        var truncated = total > count;
        var skip = 0;
        if (truncated)
        {
            // No empezar a mitad de un carácter UTF-8 (bytes de continuación 10xxxxxx).
            while (skip < tail.Length && skip < 4 && (tail[skip] & 0xC0) == 0x80)
            {
                skip++;
            }
        }

        return (new UTF8Encoding(false, false).GetString(tail, skip, tail.Length - skip), truncated);
    }

    /// <summary>
    /// Motivo para una respuesta no satisfactoria: rate limit → reintentar más tarde; 401/403 → token;
    /// el resto (5xx, redirecciones no resueltas, otros inesperados) → GitHub no responde.
    /// </summary>
    public static string FailureReason(GitHubResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.RateLimited)
        {
            return RateLimitedReason;
        }

        return response.Status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => InvalidTokenReason,
            _ => NotRespondingReason,
        };
    }

    public void Dispose()
    {
        _http.Dispose();
        _downloadHttp.Dispose();
        _ownedCredentials?.Dispose();
    }

    /// <summary>
    /// Dueño y repositorio de una ruta relativa de la API: <c>repos/{owner}/{repo}/…</c> → (<c>owner</c>, <c>repo</c>).
    /// Todas las llamadas del módulo a repositorios usan esa forma (issues, comentarios, etiquetas, PRs, permisos); el resto
    /// (<c>user</c>, <c>user/repos</c>) no tiene dueño y en modo <c>App</c> no se puede hacer con un token de instalación.
    /// </summary>
    internal static (string? Owner, string? Repo) OwnerOf(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return (null, null);
        }

        var path = relativePath.Trim().TrimStart('/');
        var cut = path.IndexOfAny(['?', '#']);
        if (cut >= 0)
        {
            path = path[..cut];
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 3 || !string.Equals(segments[0], "repos", StringComparison.OrdinalIgnoreCase))
        {
            return (null, null);
        }

        return (Uri.UnescapeDataString(segments[1]), Uri.UnescapeDataString(segments[2]));
    }

    private async Task<HttpResponseMessage> SendOnceAsync(HttpMethod method, Uri uri, byte[]? jsonBody, string? ifNoneMatch, string token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, uri);
        if (jsonBody is not null)
        {
            request.Content = new ByteArrayContent(jsonBody);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        }

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", ApiVersion);
        if (ifNoneMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
        }

        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("CodeNetix", "1.0")); // GitHub rechaza peticiones sin User-Agent.
        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<GitHubResponse> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var etag = response.Headers.ETag?.ToString();
        if (response.StatusCode == HttpStatusCode.NotModified)
        {
            return new GitHubResponse(response.StatusCode, null, false, ETag: etag);
        }

        if (!response.IsSuccessStatusCode)
        {
            JsonElement? errorBody = null;
            try
            {
                await using var errStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var errDoc = await JsonDocument.ParseAsync(errStream, cancellationToken: cancellationToken).ConfigureAwait(false);
                errorBody = errDoc.RootElement.Clone();
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                // Respuesta de error no JSON o vacía: se ignora.
            }

            var secondaryByMessage = !IsRateLimited(response) && IsSecondaryRateLimitMessage(response.StatusCode, errorBody);
            var rateLimited = secondaryByMessage || IsRateLimited(response);
            TimeSpan? retryAfter = rateLimited ? RetryAfterOf(response) : null;
            if (secondaryByMessage && (retryAfter is null || retryAfter < SecondaryRateLimitMinimumWait))
            {
                // Límite secundario sin cabeceras de espera: GitHub pide esperar al menos un minuto.
                retryAfter = SecondaryRateLimitMinimumWait;
            }

            return new GitHubResponse(
                response.StatusCode,
                null,
                rateLimited,
                Link: null,
                ErrorBody: errorBody,
                RetryAfter: retryAfter);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        var link = response.Headers.TryGetValues("Link", out var links) ? string.Join(", ", links) : null;
        return new GitHubResponse(response.StatusCode, document.RootElement.Clone(), false, link, ETag: etag);
    }

    private static bool IsMergeEndpointPath(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        var path = relativePath.Trim();
        var cut = path.IndexOfAny(['?', '#']);
        if (cut >= 0)
        {
            path = path[..cut];
        }

        path = path.TrimEnd('/');
        return path.EndsWith("/merge", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/merges", StringComparison.OrdinalIgnoreCase)
            || path.Equals("merge", StringComparison.OrdinalIgnoreCase)
            || path.Equals("merges", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRedirect(HttpStatusCode status) => status is HttpStatusCode.MovedPermanently
        or HttpStatusCode.Found
        or HttpStatusCode.TemporaryRedirect
        or HttpStatusCode.PermanentRedirect;

    /// <summary>429; 403 con <c>x-ratelimit-remaining: 0</c> (límite primario) o con <c>retry-after</c> (límite secundario).</summary>
    private static bool IsRateLimited(HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.TooManyRequests
        || (response.StatusCode == HttpStatusCode.Forbidden
            && ((response.Headers.TryGetValues("x-ratelimit-remaining", out var values) && values.Any(v => v.Trim() == "0"))
                || response.Headers.RetryAfter is not null));

    /// <summary>Espera mínima ante un límite secundario reconocido solo por el mensaje del cuerpo.</summary>
    public static readonly TimeSpan SecondaryRateLimitMinimumWait = TimeSpan.FromSeconds(60);

    /// <summary>403 cuyo <c>message</c> menciona <c>secondary rate limit</c> (GitHub no siempre manda <c>retry-after</c>).</summary>
    private static bool IsSecondaryRateLimitMessage(HttpStatusCode status, JsonElement? errorBody) =>
        status == HttpStatusCode.Forbidden
        && errorBody is { ValueKind: JsonValueKind.Object } body
        && body.TryGetProperty("message", out var message)
        && message.ValueKind == JsonValueKind.String
        && message.GetString()!.Contains("secondary rate limit", StringComparison.OrdinalIgnoreCase);

    /// <summary><c>retry-after</c> (segundos o fecha) o, si falta, <c>x-ratelimit-reset</c> (segundos Unix); nunca negativo.</summary>
    private static TimeSpan? RetryAfterOf(HttpResponseMessage response)
    {
        var now = DateTimeOffset.UtcNow;
        if (response.Headers.RetryAfter is { } retryAfter)
        {
            if (retryAfter.Delta is { } delta)
            {
                return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
            }

            if (retryAfter.Date is { } date)
            {
                return date > now ? date - now : TimeSpan.Zero;
            }
        }

        if (response.Headers.TryGetValues("x-ratelimit-reset", out var resets)
            && long.TryParse(resets.FirstOrDefault()?.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var epoch)
            && epoch is > 0 and < 253402300799)
        {
            var reset = DateTimeOffset.FromUnixTimeSeconds(epoch);
            return reset > now ? reset - now : TimeSpan.Zero;
        }

        return null;
    }
}
