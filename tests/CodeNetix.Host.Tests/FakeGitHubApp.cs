using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace CodeNetix.Host.Tests;

/// <summary>
/// Parte de <see cref="FakeGitHub"/> que simula una GitHub App (historia 9.1): conversión del manifest, instalaciones
/// (JWT RS256 verificado con la clave pública de la app), tokens de instalación (<c>ghs_…</c>, 1 h), repos accesibles y
/// <c>GET /repos/{owner}/{repo}</c> según el token. Formas de respuesta según la documentación de la API REST de GitHub.
/// </summary>
internal sealed partial class FakeGitHub
{
    public const long AppId = 424242;
    public const string AppSlug = "codenetix-test1a";
    public const string ValidManifestCode = "abc123manifestcode";
    public const string AppClientSecret = "cs_0123456789abcdef0123456789abcdef01234567";
    public const string AppWebhookSecret = "whsec_0123456789abcdefghij";

    private static readonly Lazy<RSA> SharedKey = new(() => RSA.Create(2048));

    private readonly ConcurrentDictionary<string, long> _installationTokens = new(StringComparer.Ordinal);
    private int _accessTokenPosts;
    private int _installationListCalls;

    /// <summary>Clave privada de la app (PKCS#1 PEM) que devuelve la conversión.</summary>
    public static string AppPem { get; } = SharedKey.Value.ExportRSAPrivateKeyPem();

    /// <summary>Respuesta de la conversión: 201 (por defecto, con <see cref="ValidManifestCode"/>), 404 o 422.</summary>
    public int ManifestConversionStatus { get; set; } = StatusCodes.Status201Created;

    /// <summary><c>html_url</c> de la app convertida (por defecto <c>https://github.com/apps/{slug}</c>).</summary>
    public string AppHtmlUrl { get; set; } = "https://github.com/apps/" + AppSlug;

    /// <summary>Instalaciones de la app: id → (cuenta, tipo, repos visibles).</summary>
    public ConcurrentDictionary<long, FakeInstallation> Installations { get; } = new();

    /// <summary>Repos de <c>GET /user/repos</c> (modo Token).</summary>
    public List<string> UserRepositories { get; } = [];

    /// <summary>Retraso antes de emitir un token de instalación (para probar la concurrencia).</summary>
    public TimeSpan AccessTokenDelay { get; set; } = TimeSpan.Zero;

    /// <summary>Duración de los tokens de instalación emitidos (GitHub: 1 h).</summary>
    public TimeSpan AccessTokenLifetime { get; set; } = TimeSpan.FromHours(1);

    public int AccessTokenPosts => Volatile.Read(ref _accessTokenPosts);

    public int InstallationListCalls => Volatile.Read(ref _installationListCalls);

    public int ManifestConversions => _requests.Count(r => r.Kind.StartsWith("manifest-conversion:", StringComparison.Ordinal));

    /// <summary>Tokens de instalación emitidos.</summary>
    public IReadOnlyCollection<string> IssuedInstallationTokens => [.. _installationTokens.Keys];

    /// <summary>Instalación para la que se emitió <paramref name="token"/>, o <c>null</c>.</summary>
    public long? InstallationOfToken(string token) => _installationTokens.TryGetValue(token, out var id) ? id : null;

    /// <summary>Tokens revocados antes de tiempo: <c>GET /repos/{owner}/{repo}</c> con ellos responde 401.</summary>
    public ConcurrentDictionary<string, bool> RevokedTokens { get; } = new(StringComparer.Ordinal);

    /// <summary><c>Orgs</c>: membresía activa; <c>PendingOrgs</c>: invitación aún sin aceptar (state "pending").</summary>
    public sealed record FakeOAuthUser(long Id, string Login, string AvatarUrl, IReadOnlyList<string>? Orgs = null, IReadOnlyList<string>? PendingOrgs = null);

    /// <summary>Dueña de la app que devuelve la conversión del manifest (login y tipo de cuenta).</summary>
    public string AppOwnerLogin { get; set; } = "octocat";

    public string AppOwnerType { get; set; } = "User";

    public ConcurrentDictionary<string, FakeOAuthUser> OAuthCodes { get; } = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, FakeOAuthUser> _oauthTokens = new(StringComparer.Ordinal);

    internal sealed record FakeInstallation(string Account, string Type, IReadOnlyList<string> Repositories, bool All = false);

    private void MapAppEndpoints()
    {
        foreach (var prefix in new[] { string.Empty, EnterprisePrefix })
        {
            _app.MapPost(prefix + "/app-manifests/{code}/conversions", (HttpContext context, string code) =>
            {
                Record(context, "manifest-conversion:" + code);
                if (ManifestConversionStatus != StatusCodes.Status201Created || code != ValidManifestCode)
                {
                    return Results.Json(new { message = "Not Found" }, statusCode: ManifestConversionStatus == StatusCodes.Status201Created ? StatusCodes.Status404NotFound : ManifestConversionStatus);
                }

                return Results.Json(
                    new
                    {
                        id = AppId,
                        slug = AppSlug,
                        node_id = "MDM6QXBwNTk=",
                        owner = new { login = AppOwnerLogin, id = 1, type = AppOwnerType },
                        name = "CodeNetix-test1a",
                        description = "CodeNetix",
                        external_url = "https://github.com/N3rvs/Codenetix",
                        html_url = AppHtmlUrl,
                        created_at = "2026-12-02T10:00:00Z",
                        updated_at = "2026-12-02T10:00:00Z",
                        permissions = new { contents = "write", issues = "write", pull_requests = "write", metadata = "read" },
                        events = Array.Empty<string>(),
                        client_id = "Iv1.8a61f9b3a7aba766",
                        client_secret = AppClientSecret,
                        webhook_secret = AppWebhookSecret,
                        pem = AppPem,
                    },
                    statusCode: StatusCodes.Status201Created);
            });

            _app.MapGet(prefix + "/app/installations", (HttpContext context) =>
            {
                Record(context, "app-installations");
                Interlocked.Increment(ref _installationListCalls);
                if (!IsValidJwt(context))
                {
                    return Results.Json(new { message = "A JSON web token could not be decoded" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                var page = Math.Max(1, int.TryParse(context.Request.Query["page"], out var p) ? p : 1);
                var size = Math.Clamp(int.TryParse(context.Request.Query["per_page"], out var perPage) ? perPage : 30, 1, 100);
                return Results.Json(Installations.OrderBy(i => i.Key).Skip((page - 1) * size).Take(size).Select(i => InstallationJson(i.Key, i.Value)).ToArray());
            });

            _app.MapGet(prefix + "/app/installations/{id:long}", (HttpContext context, long id) =>
            {
                Record(context, "app-installation:" + id.ToString(CultureInfo.InvariantCulture));
                if (!IsValidJwt(context))
                {
                    return Results.Json(new { message = "A JSON web token could not be decoded" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                return Installations.TryGetValue(id, out var installation)
                    ? Results.Json(InstallationJson(id, installation))
                    : Results.Json(new { message = "Not Found" }, statusCode: StatusCodes.Status404NotFound);
            });

            _app.MapPost(prefix + "/app/installations/{id:long}/access_tokens", async (HttpContext context, long id) =>
            {
                Record(context, "access-token:" + id.ToString(CultureInfo.InvariantCulture));
                Interlocked.Increment(ref _accessTokenPosts);
                if (!IsValidJwt(context))
                {
                    return Results.Json(new { message = "A JSON web token could not be decoded" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                if (AccessTokenDelay > TimeSpan.Zero)
                {
                    await Task.Delay(AccessTokenDelay, context.RequestAborted);
                }

                if (!Installations.TryGetValue(id, out var installation))
                {
                    return Results.Json(new { message = "Not Found" }, statusCode: StatusCodes.Status404NotFound);
                }

                var token = "ghs_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(18));
                _installationTokens[token] = id;
                return Results.Json(
                    new
                    {
                        token,
                        expires_at = DateTimeOffset.UtcNow.Add(AccessTokenLifetime).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                        permissions = new { contents = "write", issues = "write", pull_requests = "write", metadata = "read" },
                        repository_selection = installation.All ? "all" : "selected",
                    },
                    statusCode: StatusCodes.Status201Created);
            });

            _app.MapGet(prefix + "/installation/repositories", (HttpContext context) =>
            {
                Record(context, "installation-repositories");
                if (InstallationOf(context) is not { } installation)
                {
                    return Results.Json(new { message = "Bad credentials" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                var page = Math.Max(1, int.TryParse(context.Request.Query["page"], out var p) ? p : 1);
                var size = Math.Clamp(int.TryParse(context.Request.Query["per_page"], out var perPage) ? perPage : 30, 1, 100);
                var repositories = installation.Repositories.Select(name => RepositoryJson(installation.Account, name)).ToArray();
                return Results.Json(new
                {
                    total_count = repositories.Length,
                    repository_selection = installation.All ? "all" : "selected",
                    repositories = repositories.Skip((page - 1) * size).Take(size).ToArray(),
                });
            });

            _app.MapGet(prefix + "/user/repos", (HttpContext context) =>
            {
                Record(context, "user-repos:" + context.Request.QueryString.Value);
                var page = Math.Max(1, int.TryParse(context.Request.Query["page"], out var p) ? p : 1);
                var size = Math.Clamp(int.TryParse(context.Request.Query["per_page"], out var perPage) ? perPage : 30, 1, 100);
                return Results.Json(UserRepositories.Skip((page - 1) * size).Take(size).Select(fullName =>
                {
                    var parts = fullName.Split('/');
                    return RepositoryJson(parts[0], parts[1]);
                }).ToArray());
            });

            _app.MapGet(prefix + "/repos/{owner}/{repo}", (HttpContext context, string owner, string repo) =>
            {
                Record(context, $"repo:{owner}/{repo}");
                var authorization = context.Request.Headers.Authorization.ToString();
                if (authorization.StartsWith("Bearer ghs_", StringComparison.Ordinal) && RevokedTokens.ContainsKey(authorization["Bearer ".Length..]))
                {
                    return Results.Json(new { message = "Bad credentials" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                if (authorization.StartsWith("Bearer ghs_", StringComparison.Ordinal))
                {
                    // Token de instalación: solo ve los repos de su instalación.
                    if (InstallationOf(context) is not { } installation
                        || !string.Equals(installation.Account, owner, StringComparison.OrdinalIgnoreCase)
                        || !(installation.All || installation.Repositories.Contains(repo, StringComparer.OrdinalIgnoreCase)))
                    {
                        return Results.Json(new { message = "Not Found" }, statusCode: StatusCodes.Status404NotFound);
                    }
                }

                return Results.Json(RepositoryJson(owner, repo));
            });

            _app.MapPost(prefix + "/login/oauth/access_token", async (HttpContext context) =>
            {
                Record(context, "oauth-access-token");
                using var doc = await JsonDocument.ParseAsync(context.Request.Body);
                var root = doc.RootElement;
                var clientSecret = root.TryGetProperty("client_secret", out var cs) ? cs.GetString() : null;
                var code = root.TryGetProperty("code", out var c) ? c.GetString() : null;
                if (clientSecret != AppClientSecret || string.IsNullOrWhiteSpace(code) || !OAuthCodes.TryRemove(code, out var user))
                {
                    return Results.Json(new { error = "bad_verification_code" });
                }

                var token = "ghu_" + Guid.NewGuid().ToString("N");
                _oauthTokens[token] = user;
                return Results.Json(new { access_token = token, token_type = "bearer", scope = "read:org" });
            });

            _app.MapGet(prefix + "/user/memberships/orgs/{org}", (HttpContext context, string org) =>
            {
                Record(context, "oauth-user-membership:" + org);
                var authorization = context.Request.Headers.Authorization.ToString();
                if (!authorization.StartsWith("Bearer ", StringComparison.Ordinal)
                    || !_oauthTokens.TryGetValue(authorization["Bearer ".Length..], out var user))
                {
                    return Results.Json(new { message = "Bad credentials" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                if ((user.Orgs ?? []).Contains(org, StringComparer.OrdinalIgnoreCase))
                {
                    return Results.Json(new { state = "active", role = "member", organization = new { login = org } });
                }

                if ((user.PendingOrgs ?? []).Contains(org, StringComparer.OrdinalIgnoreCase))
                {
                    return Results.Json(new { state = "pending", role = "member", organization = new { login = org } });
                }

                return Results.Json(new { message = "Not Found" }, statusCode: StatusCodes.Status404NotFound);
            });
        }
    }

    private FakeInstallation? InstallationOf(HttpContext context)
    {
        var authorization = context.Request.Headers.Authorization.ToString();
        const string Bearer = "Bearer ";
        return authorization.StartsWith(Bearer, StringComparison.Ordinal)
            && _installationTokens.TryGetValue(authorization[Bearer.Length..], out var id)
            && Installations.TryGetValue(id, out var installation)
                ? installation
                : null;
    }

    private static object InstallationJson(long id, FakeInstallation installation) => new
    {
        id,
        account = new { login = installation.Account, id = 1, type = installation.Type },
        repository_selection = installation.All ? "all" : "selected",
        access_tokens_url = $"https://api.github.com/app/installations/{id}/access_tokens",
        repositories_url = "https://api.github.com/installation/repositories",
        html_url = installation.Type == "Organization"
            ? $"https://github.com/organizations/{installation.Account}/settings/installations/{id}"
            : $"https://github.com/settings/installations/{id}",
        app_id = AppId,
        app_slug = AppSlug,
        target_id = 1,
        target_type = installation.Type,
        permissions = new { contents = "write", issues = "write", pull_requests = "write", metadata = "read" },
        events = Array.Empty<string>(),
        created_at = "2026-12-02T10:00:00Z",
        updated_at = "2026-12-02T10:00:00Z",
        suspended_at = (string?)null,
    };

    private static object RepositoryJson(string owner, string name) => new
    {
        id = 1,
        name,
        full_name = $"{owner}/{name}",
        owner = new { login = owner, id = 1, type = "User" },
        @private = name.Contains("private", StringComparison.OrdinalIgnoreCase),
        html_url = $"https://github.com/{owner}/{name}",
        default_branch = "main",
    };

    /// <summary>JWT RS256 firmado con la clave de la app, <c>iss</c> = id de la app y vigente (con margen de 10 min).</summary>
    private static bool IsValidJwt(HttpContext context)
    {
        var authorization = context.Request.Headers.Authorization.ToString();
        if (!authorization.StartsWith("Bearer ", StringComparison.Ordinal))
        {
            return false;
        }

        var parts = authorization["Bearer ".Length..].Split('.');
        if (parts.Length != 3)
        {
            return false;
        }

        try
        {
            using var header = JsonDocument.Parse(FromBase64Url(parts[0]));
            if (header.RootElement.GetProperty("alg").GetString() != "RS256")
            {
                return false;
            }

            if (!SharedKey.Value.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), FromBase64Url(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            {
                return false;
            }

            using var payload = JsonDocument.Parse(FromBase64Url(parts[1]));
            var iat = payload.RootElement.GetProperty("iat").GetInt64();
            var exp = payload.RootElement.GetProperty("exp").GetInt64();
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return payload.RootElement.GetProperty("iss").GetString() == AppId.ToString(CultureInfo.InvariantCulture)
                && iat <= now
                && exp > now
                && exp - iat <= 600;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return false;
        }
    }

    private static byte[] FromBase64Url(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", _ => string.Empty };
        return Convert.FromBase64String(padded);
    }
}
