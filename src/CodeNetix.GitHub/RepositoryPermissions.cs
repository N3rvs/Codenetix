using System.Net;
using System.Text.Json;
using CodeNetix.Contracts;
using Microsoft.Extensions.Options;

namespace CodeNetix.GitHub;

/// <summary>
/// <c>GET /repos/{owner}/{repo}/collaborators/{login}/permission</c>: <c>admin</c>, <c>maintain</c> o
/// <c>write</c> → <c>Granted</c>; <c>read</c>, <c>triage</c>, <c>none</c> u otro valor → <c>Denied</c>;
/// 404 (repositorio invisible o no colaborador) → <c>Denied</c>; 401/403, red o 5xx → <c>Unavailable</c>.
/// En modo <c>App</c> (historia 9.1) la propia app (<c>&lt;slug&gt;[bot]</c>, el actor de los Eventos manuales) no es un
/// colaborador: tiene escritura si su instalación ve el repositorio (<c>GET /repos/{owner}/{repo}</c> → 200; el manifest
/// pide <c>contents</c>, <c>issues</c> y <c>pull_requests</c> en escritura). Si no lo ve, <c>Unavailable</c> con un motivo
/// claro ("La app de GitHub no tiene acceso a …"), no un rechazo silencioso.
/// </summary>
internal sealed class RepositoryPermissions : IRepositoryPermissions
{
    private static readonly HashSet<string> WritePermissions = new(StringComparer.OrdinalIgnoreCase) { "admin", "maintain", "write" };

    private readonly GitHubApiClient client;
    private readonly IOptions<GitHubOptions>? _options;

    public RepositoryPermissions(GitHubApiClient client)
    {
        this.client = client;
    }

    public RepositoryPermissions(GitHubApiClient client, IOptions<GitHubOptions> options)
        : this(client)
    {
        _options = options;
    }

    public async Task<WriteAccess> GetWriteAccessAsync(string owner, string repo, string login, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repo);
        ArgumentException.ThrowIfNullOrWhiteSpace(login);

        if (_options?.Value.App is { } app && string.Equals(login.Trim(), app.BotLogin, StringComparison.OrdinalIgnoreCase))
        {
            return await GetAppAccessAsync(owner, repo, cancellationToken).ConfigureAwait(false);
        }

        var path = $"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/collaborators/{Uri.EscapeDataString(login)}/permission";

        GitHubResponse response;
        try
        {
            response = await client.GetAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (GitHubUnavailableException ex)
        {
            return WriteAccess.Unavailable(ex.Message);
        }

        if (response.Status == HttpStatusCode.NotFound)
        {
            return WriteAccess.Denied;
        }

        if (response.Status != HttpStatusCode.OK)
        {
            return WriteAccess.Unavailable(GitHubApiClient.FailureReason(response)) with { RateLimited = response.RateLimited };
        }

        if (response.Body is not { ValueKind: JsonValueKind.Object } json
            || !json.TryGetProperty("permission", out var permission)
            || permission.ValueKind != JsonValueKind.String)
        {
            return WriteAccess.Unavailable(GitHubApiClient.NotRespondingReason);
        }

        return WritePermissions.Contains(permission.GetString()!) ? WriteAccess.Granted : WriteAccess.Denied;
    }

    private async Task<WriteAccess> GetAppAccessAsync(string owner, string repo, CancellationToken cancellationToken)
    {
        GitHubResponse response;
        try
        {
            response = await client.GetAsync($"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}", cancellationToken).ConfigureAwait(false);
        }
        catch (GitHubUnavailableException ex)
        {
            return WriteAccess.Unavailable(ex.Message);
        }

        return response.Status switch
        {
            HttpStatusCode.OK => WriteAccess.Granted,
            HttpStatusCode.NotFound => WriteAccess.Unavailable(GitHubCredentials.NotInstalledReason(owner, repo)),
            _ => WriteAccess.Unavailable(GitHubApiClient.FailureReason(response)) with { RateLimited = response.RateLimited },
        };
    }
}
