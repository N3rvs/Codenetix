using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CodeNetix.GitHub;
using Microsoft.AspNetCore.DataProtection;

namespace CodeNetix.Host.Access;

internal sealed record GitHubSessionData(
    string Login,
    long Id,
    string AvatarUrl,
    bool IsOrgMember,
    DateTimeOffset ExpiresAt,
    bool IsSetupSession = false);

internal sealed record OAuthChallenge(string State, string CodeChallenge);

/// <summary>
/// Gestión de sesiones con GitHub (historia 10.6): cookies cifradas con ASP.NET Data Protection, caducidad de 12 h
/// renovable, estado OAuth de un solo uso con PKCE (S256) y token anti-CSRF para peticiones que modifican estado.
/// </summary>
internal sealed class GitHubSessionService(IDataProtectionProvider dataProtection, TimeProvider time)
{
    public const string SessionCookieName = "codenetix_session";
    public const string CsrfCookieName = "codenetix_csrf";
    public const string CsrfHeaderName = "X-CSRF-Token";
    public const string AuthMethodItemKey = "CodeNetix.AuthMethod";
    public const string GitHubSessionItemKey = "CodeNetix.GitHubSession";

    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(12);
    public static readonly TimeSpan RenewalThreshold = TimeSpan.FromHours(6);
    public static readonly TimeSpan OAuthStateLifetime = TimeSpan.FromMinutes(10);
    public const int MaxPendingStates = 20;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IDataProtector _protector = dataProtection.CreateProtector("CodeNetix.GitHubSession.v1");
    private readonly Lock _stateLock = new();
    private readonly List<(string State, string CodeVerifier, DateTimeOffset CreatedAt)> _pendingStates = [];

    public OAuthChallenge CreateOAuthChallenge()
    {
        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var now = time.GetUtcNow();

        lock (_stateLock)
        {
            _pendingStates.RemoveAll(s => now - s.CreatedAt >= OAuthStateLifetime);
            while (_pendingStates.Count >= MaxPendingStates)
            {
                _pendingStates.RemoveAt(0);
            }
            _pendingStates.Add((state, verifier, now));
        }

        return new OAuthChallenge(state, challenge);
    }

    public bool TryConsumeOAuthChallenge(string? state, out string codeVerifier)
    {
        codeVerifier = string.Empty;
        if (string.IsNullOrWhiteSpace(state))
        {
            return false;
        }

        var now = time.GetUtcNow();
        lock (_stateLock)
        {
            var index = _pendingStates.FindIndex(s => string.Equals(s.State, state, StringComparison.Ordinal));
            if (index < 0)
            {
                return false;
            }

            var entry = _pendingStates[index];
            _pendingStates.RemoveAt(index);
            if (now - entry.CreatedAt >= OAuthStateLifetime)
            {
                return false;
            }

            codeVerifier = entry.CodeVerifier;
            return true;
        }
    }

    public string IssueSession(HttpContext context, GitHubAuthenticatedUser user, bool isOrgMember)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(user);

        var expiresAt = time.GetUtcNow().Add(SessionLifetime);
        var data = new GitHubSessionData(user.Login, user.Id, user.AvatarUrl, isOrgMember, expiresAt, IsSetupSession: false);
        WriteSessionCookie(context, data);

        var csrf = Base64Url(RandomNumberGenerator.GetBytes(24));
        WriteCsrfCookie(context, csrf, expiresAt);
        return csrf;
    }

    public string IssueSetupSession(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var expiresAt = time.GetUtcNow().Add(SessionLifetime);
        var data = new GitHubSessionData("__setup__", 0, string.Empty, false, expiresAt, IsSetupSession: true);
        WriteSessionCookie(context, data);

        var csrf = Base64Url(RandomNumberGenerator.GetBytes(24));
        WriteCsrfCookie(context, csrf, expiresAt);
        return csrf;
    }

    public string EnsureCsrfToken(HttpContext context, DateTimeOffset expiresAt)
    {
        if (context.Request.Cookies.TryGetValue(CsrfCookieName, out var existing) && !string.IsNullOrWhiteSpace(existing))
        {
            return existing;
        }

        var csrf = Base64Url(RandomNumberGenerator.GetBytes(24));
        WriteCsrfCookie(context, csrf, expiresAt);
        return csrf;
    }

    public bool TryReadSession(HttpRequest request, out GitHubSessionData? session)
    {
        session = null;
        if (!request.Cookies.TryGetValue(SessionCookieName, out var protectedValue)
            || string.IsNullOrWhiteSpace(protectedValue))
        {
            return false;
        }

        try
        {
            var json = _protector.Unprotect(protectedValue);
            var parsed = JsonSerializer.Deserialize<GitHubSessionData>(json, Json);
            if (parsed is null || string.IsNullOrWhiteSpace(parsed.Login) || parsed.ExpiresAt <= time.GetUtcNow())
            {
                return false;
            }

            session = parsed;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public void RenewSessionIfNeeded(HttpContext context, GitHubSessionData session)
    {
        var now = time.GetUtcNow();
        if (session.ExpiresAt - now >= RenewalThreshold)
        {
            return;
        }

        var newExpiry = now.Add(SessionLifetime);
        var renewed = session with { ExpiresAt = newExpiry };
        WriteSessionCookie(context, renewed);
        if (context.Request.Cookies.TryGetValue(CsrfCookieName, out var csrf) && !string.IsNullOrWhiteSpace(csrf))
        {
            WriteCsrfCookie(context, csrf, newExpiry);
        }
    }

    public static bool ValidateCsrf(HttpRequest request)
    {
        if (!request.Cookies.TryGetValue(CsrfCookieName, out var cookieToken) || string.IsNullOrWhiteSpace(cookieToken))
        {
            return false;
        }

        if (!request.Headers.TryGetValue(CsrfHeaderName, out var headerValues) || headerValues.Count != 1)
        {
            return false;
        }

        var headerToken = headerValues[0];
        if (string.IsNullOrWhiteSpace(headerToken))
        {
            return false;
        }

        var cookieBytes = Encoding.UTF8.GetBytes(cookieToken.Trim());
        var headerBytes = Encoding.UTF8.GetBytes(headerToken.Trim());
        return cookieBytes.Length == headerBytes.Length
            && CryptographicOperations.FixedTimeEquals(cookieBytes, headerBytes);
    }

    public static void ClearSession(HttpContext context)
    {
        var options = new CookieOptions
        {
            Path = "/",
            SameSite = SameSiteMode.Lax,
            Secure = context.Request.IsHttps,
        };
        context.Response.Cookies.Delete(SessionCookieName, options);
        context.Response.Cookies.Delete(CsrfCookieName, options);
    }

    private void WriteSessionCookie(HttpContext context, GitHubSessionData data)
    {
        var protectedValue = _protector.Protect(JsonSerializer.Serialize(data, Json));
        context.Response.Cookies.Append(
            SessionCookieName,
            protectedValue,
            new CookieOptions
            {
                HttpOnly = true,
                Secure = context.Request.IsHttps,
                SameSite = SameSiteMode.Lax,
                Path = "/",
                Expires = data.ExpiresAt,
                IsEssential = true,
            });
    }

    private static void WriteCsrfCookie(HttpContext context, string csrf, DateTimeOffset expiresAt)
    {
        context.Response.Cookies.Append(
            CsrfCookieName,
            csrf,
            new CookieOptions
            {
                HttpOnly = false,
                Secure = context.Request.IsHttps,
                SameSite = SameSiteMode.Lax,
                Path = "/",
                Expires = expiresAt,
                IsEssential = true,
            });
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
