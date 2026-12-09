using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CodeNetix.Contracts;
using Microsoft.Extensions.Options;

namespace CodeNetix.GitHub;

/// <summary>Datos públicos del usuario de GitHub obtenidos tras OAuth (historia 10.6). Nunca incluye el token.</summary>
public sealed record GitHubAuthenticatedUser(long Id, string Login, string AvatarUrl);

public enum GitHubUserAuthStatus
{
    Succeeded,
    Rejected,
    Unavailable,
}

public sealed record GitHubUserAuthResult(
    GitHubUserAuthStatus Status,
    GitHubAuthenticatedUser? User,
    bool IsOrganizationMember);

/// <summary>
/// Intercambia el <c>code</c> OAuth de la GitHub App (user-to-server) y consulta <c>/user</c> (y opcionalmente
/// <c>/user/memberships/orgs/{org}</c>). El token de usuario se descarta en memoria antes de volver.
/// </summary>
public interface IGitHubUserAuth
{
    Task<GitHubUserAuthResult> ExchangeCodeAndFetchUserAsync(
        string webBaseUrl,
        string clientId,
        string clientSecret,
        string code,
        string redirectUri,
        string? codeVerifier,
        string? checkOrganization,
        CancellationToken cancellationToken);
}

internal sealed class GitHubUserAuth(IOptions<GitHubOptions> options, ISecretRedactor redactor)
    : IGitHubUserAuth, IDisposable
{
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    public async Task<GitHubUserAuthResult> ExchangeCodeAndFetchUserAsync(
        string webBaseUrl,
        string clientId,
        string clientSecret,
        string code,
        string redirectUri,
        string? codeVerifier,
        string? checkOrganization,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(webBaseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientSecret);
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(redirectUri);

        redactor.AddSecrets([clientSecret]);

        var tokenEndpoint = $"{webBaseUrl.TrimEnd('/')}/login/oauth/access_token";
        var payload = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
        };
        if (!string.IsNullOrWhiteSpace(codeVerifier))
        {
            payload["code_verifier"] = codeVerifier;
        }

        string? accessToken;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd("CodeNetix/1.0");

            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? new GitHubUserAuthResult(GitHubUserAuthStatus.Rejected, null, false)
                    : new GitHubUserAuthResult(GitHubUserAuthStatus.Unavailable, null, false);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (doc.RootElement.TryGetProperty("error", out var errorProp)
                && errorProp.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(errorProp.GetString()))
            {
                return new GitHubUserAuthResult(GitHubUserAuthStatus.Rejected, null, false);
            }

            accessToken = doc.RootElement.TryGetProperty("access_token", out var tokenProp)
                && tokenProp.ValueKind == JsonValueKind.String
                ? tokenProp.GetString()
                : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return new GitHubUserAuthResult(GitHubUserAuthStatus.Unavailable, null, false);
        }

        if (string.IsNullOrWhiteSpace(accessToken))
        {
            return new GitHubUserAuthResult(GitHubUserAuthStatus.Rejected, null, false);
        }

        redactor.AddSecrets([accessToken]);

        var apiBase = (string.IsNullOrWhiteSpace(options.Value.ApiUrl) ? GitHubOptions.DefaultApiUrl : options.Value.ApiUrl).TrimEnd('/');
        var user = await FetchUserAsync(apiBase, accessToken, cancellationToken).ConfigureAwait(false);
        if (user is null)
        {
            return new GitHubUserAuthResult(GitHubUserAuthStatus.Unavailable, null, false);
        }

        var isOrgMember = false;
        if (!string.IsNullOrWhiteSpace(checkOrganization))
        {
            isOrgMember = await CheckOrganizationMembershipAsync(apiBase, accessToken, checkOrganization.Trim(), cancellationToken)
                .ConfigureAwait(false);
        }

        return new GitHubUserAuthResult(GitHubUserAuthStatus.Succeeded, user, isOrgMember);
    }

    private async Task<GitHubAuthenticatedUser?> FetchUserAsync(string apiBase, string accessToken, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{apiBase}/user");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.UserAgent.ParseAdd("CodeNetix/1.0");

            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            var root = doc.RootElement;
            if (!root.TryGetProperty("id", out var idProp) || !idProp.TryGetInt64(out var id))
            {
                return null;
            }
            var login = root.TryGetProperty("login", out var loginProp) && loginProp.ValueKind == JsonValueKind.String
                ? loginProp.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(login))
            {
                return null;
            }
            var avatarUrl = root.TryGetProperty("avatar_url", out var avatarProp) && avatarProp.ValueKind == JsonValueKind.String
                ? avatarProp.GetString() ?? string.Empty
                : string.Empty;
            return new GitHubAuthenticatedUser(id, login, avatarUrl);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<bool> CheckOrganizationMembershipAsync(
        string apiBase,
        string accessToken,
        string organization,
        CancellationToken cancellationToken)
    {
        try
        {
            // Con token de usuario de una GitHub App (necesita el permiso de organización Members: read).
            // 404/403 → no es miembro (o la app no tiene permiso); solo cuenta state == "active".
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{apiBase}/user/memberships/orgs/{Uri.EscapeDataString(organization)}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.UserAgent.ParseAdd("CodeNetix/1.0");

            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("state", out var stateProp)
                && stateProp.ValueKind == JsonValueKind.String
                && string.Equals(stateProp.GetString(), "active", StringComparison.Ordinal);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public void Dispose() => _http.Dispose();
}
