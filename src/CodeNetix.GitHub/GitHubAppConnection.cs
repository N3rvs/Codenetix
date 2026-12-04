using System.Globalization;
using System.Net;
using System.Text.Json;
using CodeNetix.Contracts;
using Microsoft.Extensions.Options;

namespace CodeNetix.GitHub;

/// <summary>
/// Credenciales de una app recién registrada con el <i>manifest flow</i> (<c>POST /app-manifests/{code}/conversions</c>).
/// Contiene secretos (<see cref="ClientSecret"/>, <see cref="WebhookSecret"/>, <see cref="Pem"/>): el <c>ToString</c> no los imprime.
/// </summary>
public sealed record GitHubAppRegistration(
    long Id,
    string Slug,
    string HtmlUrl,
    string ClientId,
    string ClientSecret,
    string? WebhookSecret,
    string Pem,
    string OwnerLogin,
    string OwnerType)
{
    /// <summary>Todos los valores secretos (para el redactor).</summary>
    public IEnumerable<string> SecretValues()
    {
        yield return ClientSecret;
        if (!string.IsNullOrWhiteSpace(WebhookSecret))
        {
            yield return WebhookSecret;
        }

        foreach (var value in PemSecretParts(Pem))
        {
            yield return value;
        }
    }

    /// <summary>La PEM entera y cada línea de su cuerpo (base64): un volcado parcial tampoco debe verse.</summary>
    public static IEnumerable<string> PemSecretParts(string pem)
    {
        ArgumentNullException.ThrowIfNull(pem);
        yield return pem.Trim();
        foreach (var line in pem.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith("-----", StringComparison.Ordinal) && line.Length >= 16)
            {
                yield return line;
            }
        }
    }

    public override string ToString() => $"GitHubAppRegistration({Id}, {Slug}, {OwnerLogin})";
}

/// <summary>Resultado de <see cref="IGitHubAppSetup.ConvertManifestAsync"/>.</summary>
public enum GitHubManifestConversionStatus
{
    Converted,

    /// <summary>GitHub rechaza el <c>code</c> (404/422: caducado, usado o inventado).</summary>
    Rejected,

    /// <summary>GitHub no responde o la respuesta no se entiende.</summary>
    Unavailable,
}

public sealed record GitHubManifestConversion(GitHubManifestConversionStatus Status, GitHubAppRegistration? Registration);

/// <summary>Repositorio accesible (<c>GET /installation/repositories</c> o <c>GET /user/repos</c>).</summary>
public sealed record GitHubRepositorySummary(string FullName, string Owner, string Name, bool Private, string DefaultBranch, string HtmlUrl);

/// <summary>Issue abierta (sin PRs).</summary>
public sealed record GitHubIssueSummary(long Number, string Title, string HtmlUrl, IReadOnlyList<string> Labels, DateTimeOffset UpdatedAt);

/// <summary>
/// Registro e instalaciones de la GitHub App de la instancia (historia 9.1). Lo usa Host para conectar la app desde el
/// Panel; las llamadas a GitHub siguen en este módulo (AD-8). Los errores llegan como <see cref="GitHubUnavailableException"/>
/// con un motivo sin secretos.
/// </summary>
public interface IGitHubAppSetup
{
    /// <summary><c>POST {ApiUrl}/app-manifests/{code}/conversions</c> (sin autenticación).</summary>
    Task<GitHubManifestConversion> ConvertManifestAsync(string code, CancellationToken cancellationToken);

    /// <summary>Instalaciones de <paramref name="app"/> (<c>GET /app/installations</c> con JWT, paginado).</summary>
    Task<IReadOnlyList<GitHubInstallation>> ListInstallationsAsync(GitHubAppCredentials app, CancellationToken cancellationToken);

    /// <summary><c>GET /app/installations/{id}</c> con JWT: la instalación si es de <paramref name="app"/>, o <c>null</c>.</summary>
    Task<GitHubInstallation?> GetInstallationAsync(GitHubAppCredentials app, long installationId, CancellationToken cancellationToken);

    /// <summary>Olvida instalaciones y tokens en caché (tras conectar, instalar o desconectar).</summary>
    void ResetCaches();

    /// <summary>¿Está <paramref name="installationId"/> en la caché de instalaciones de <paramref name="app"/>? Sin llamar a GitHub.</summary>
    bool IsKnownInstallation(GitHubAppCredentials app, long installationId);
}

/// <summary>Motivos de error de la app de GitHub que otros módulos (Host) necesitan reconocer.</summary>
public static class GitHubAppReasons
{
    private const string NotInstalledPrefix = "La app de GitHub no tiene acceso a ";

    /// <summary>La app no está instalada para ese dueño (o ese repositorio no está en la selección).</summary>
    public static string NotInstalled(string owner, string? repo) =>
        $"{NotInstalledPrefix}{owner}/{(string.IsNullOrWhiteSpace(repo) ? "*" : repo)}: añádelo desde «Elegir repos»";

    public static bool IsNotInstalled(string? reason) =>
        reason is not null && reason.StartsWith(NotInstalledPrefix, StringComparison.Ordinal);
}

/// <summary>Repositorios e issues para el selector "Mis repos" del Panel (historia 9.1).</summary>
public interface IGitHubRepositoryBrowser
{
    /// <summary>Modo de credencial vigente.</summary>
    GitHubCredentialMode Mode { get; }

    /// <summary>Repos accesibles, ordenados por nombre, como mucho <see cref="GitHubAppConnection.MaxRepositories"/>.</summary>
    Task<IReadOnlyList<GitHubRepositorySummary>> ListRepositoriesAsync(CancellationToken cancellationToken);

    /// <summary>Hasta 50 issues abiertas (sin PRs) por última actualización; <c>null</c> si GitHub no ve el repositorio (404).</summary>
    Task<IReadOnlyList<GitHubIssueSummary>?> ListOpenIssuesAsync(string owner, string repo, CancellationToken cancellationToken);
}

/// <summary>Implementación de <see cref="IGitHubAppSetup"/> y <see cref="IGitHubRepositoryBrowser"/>.</summary>
internal sealed class GitHubAppConnection(GitHubCredentials credentials, GitHubApiClient client, IOptions<GitHubOptions> options)
    : IGitHubAppSetup, IGitHubRepositoryBrowser
{
    public const int MaxRepositories = 1000;

    public const int MaxIssues = 50;

    private const int PageSize = 100;

    private const int MaxIssuePages = 5;

    public GitHubCredentialMode Mode => credentials.Mode;

    public async Task<GitHubManifestConversion> ConvertManifestAsync(string code, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        HttpResponseMessage response;
        try
        {
            response = await credentials.SendAppAsync(
                HttpMethod.Post,
                $"app-manifests/{Uri.EscapeDataString(code.Trim())}/conversions",
                jwt: null,
                cancellationToken).ConfigureAwait(false);
        }
        catch (GitHubUnavailableException)
        {
            return new GitHubManifestConversion(GitHubManifestConversionStatus.Unavailable, null);
        }

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
            {
                return new GitHubManifestConversion(GitHubManifestConversionStatus.Rejected, null);
            }

            if (response.StatusCode != HttpStatusCode.Created)
            {
                return new GitHubManifestConversion(GitHubManifestConversionStatus.Unavailable, null);
            }

            JsonDocument document;
            try
            {
                document = await GitHubCredentials.ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
            }
            catch (GitHubUnavailableException)
            {
                return new GitHubManifestConversion(GitHubManifestConversionStatus.Unavailable, null);
            }

            using (document)
            {
                var registration = ParseRegistration(document.RootElement);
                return registration is null
                    ? new GitHubManifestConversion(GitHubManifestConversionStatus.Unavailable, null)
                    : new GitHubManifestConversion(GitHubManifestConversionStatus.Converted, registration);
            }
        }
    }

    public Task<IReadOnlyList<GitHubInstallation>> ListInstallationsAsync(GitHubAppCredentials app, CancellationToken cancellationToken) =>
        credentials.ListInstallationsAsync(app, cancellationToken);

    public Task<GitHubInstallation?> GetInstallationAsync(GitHubAppCredentials app, long installationId, CancellationToken cancellationToken) =>
        credentials.GetInstallationAsync(app, installationId, cancellationToken);

    public void ResetCaches() => credentials.Reset();

    public bool IsKnownInstallation(GitHubAppCredentials app, long installationId) => credentials.IsKnownInstallation(app, installationId);

    public async Task<IReadOnlyList<GitHubRepositorySummary>> ListRepositoriesAsync(CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, GitHubRepositorySummary>(StringComparer.OrdinalIgnoreCase);
        if (options.Value.App is { } app)
        {
            var installations = await credentials.ListInstallationsAsync(app, cancellationToken).ConfigureAwait(false);
            foreach (var installation in installations.Where(i => !i.Suspended))
            {
                await CollectAsync(
                    found,
                    page => client.GetAsInstallationAsync(installation.Id, string.Create(CultureInfo.InvariantCulture, $"installation/repositories?per_page={PageSize}&page={page}"), cancellationToken),
                    body => body.ValueKind == JsonValueKind.Object && body.TryGetProperty("repositories", out var repositories) ? repositories : default).ConfigureAwait(false);
            }
        }
        else
        {
            await CollectAsync(
                found,
                page => client.GetAsync(string.Create(CultureInfo.InvariantCulture, $"user/repos?affiliation=owner,collaborator,organization_member&sort=full_name&per_page={PageSize}&page={page}"), cancellationToken),
                body => body).ConfigureAwait(false);
        }

        return [.. found.Values.OrderBy(r => r.FullName, StringComparer.OrdinalIgnoreCase).Take(MaxRepositories)];
    }

    public async Task<IReadOnlyList<GitHubIssueSummary>?> ListOpenIssuesAsync(string owner, string repo, CancellationToken cancellationToken)
    {
        if (!GitHubObjectKey.IsName(owner) || !GitHubObjectKey.IsName(repo))
        {
            throw new ArgumentException("El repositorio no es válido.", nameof(repo));
        }

        var issues = new List<GitHubIssueSummary>();
        for (var page = 1; page <= MaxIssuePages && issues.Count < MaxIssues; page++)
        {
            var response = await client.GetAsync(
                string.Create(CultureInfo.InvariantCulture, $"repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/issues?state=open&sort=updated&direction=desc&per_page={PageSize}&page={page}"),
                cancellationToken).ConfigureAwait(false);
            if (response.Status == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (response.Status != HttpStatusCode.OK || response.Body is not { ValueKind: JsonValueKind.Array } body)
            {
                throw new GitHubUnavailableException(response.Status == HttpStatusCode.OK ? GitHubApiClient.NotRespondingReason : GitHubApiClient.FailureReason(response));
            }

            var count = 0;
            foreach (var item in body.EnumerateArray())
            {
                count++;
                if (issues.Count < MaxIssues && ParseIssue(item) is { } issue)
                {
                    issues.Add(issue);
                }
            }

            if (count < PageSize)
            {
                break;
            }
        }

        return issues;
    }

    private static async Task CollectAsync(
        Dictionary<string, GitHubRepositorySummary> found,
        Func<int, Task<GitHubResponse>> fetch,
        Func<JsonElement, JsonElement> select)
    {
        for (var page = 1; found.Count < MaxRepositories && page <= (MaxRepositories / PageSize) + 1; page++)
        {
            var response = await fetch(page).ConfigureAwait(false);
            if (response.Status != HttpStatusCode.OK || response.Body is not { } body)
            {
                throw new GitHubUnavailableException(GitHubApiClient.FailureReason(response));
            }

            var items = select(body);
            if (items.ValueKind != JsonValueKind.Array)
            {
                throw new GitHubUnavailableException(GitHubApiClient.NotRespondingReason);
            }

            var count = 0;
            foreach (var item in items.EnumerateArray())
            {
                count++;
                if (ParseRepository(item) is { } repository)
                {
                    found.TryAdd(repository.FullName, repository);
                }
            }

            if (count < PageSize)
            {
                break;
            }
        }
    }

    internal static GitHubRepositorySummary? ParseRepository(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object
            || String(item, "full_name") is not { } fullName
            || String(item, "name") is not { } name
            || !item.TryGetProperty("owner", out var owner)
            || owner.ValueKind != JsonValueKind.Object
            || String(owner, "login") is not { } ownerLogin
            || !GitHubObjectKey.IsName(ownerLogin)
            || !GitHubObjectKey.IsName(name))
        {
            return null;
        }

        var isPrivate = item.TryGetProperty("private", out var privateElement) && privateElement.ValueKind == JsonValueKind.True;
        return new GitHubRepositorySummary(
            fullName,
            ownerLogin,
            name,
            isPrivate,
            String(item, "default_branch") ?? "main",
            String(item, "html_url") ?? string.Empty);
    }

    internal static GitHubIssueSummary? ParseIssue(JsonElement item)
    {
        // La API de issues también devuelve PRs (con "pull_request"): no se pueden "arreglar" como issue.
        if (item.ValueKind != JsonValueKind.Object
            || item.TryGetProperty("pull_request", out _)
            || !item.TryGetProperty("number", out var numberElement)
            || !numberElement.TryGetInt64(out var number)
            || number <= 0
            || String(item, "html_url") is not { } htmlUrl)
        {
            return null;
        }

        var labels = new List<string>();
        if (item.TryGetProperty("labels", out var labelsElement) && labelsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var label in labelsElement.EnumerateArray())
            {
                var labelName = label.ValueKind == JsonValueKind.String ? label.GetString() : label.ValueKind == JsonValueKind.Object ? String(label, "name") : null;
                if (!string.IsNullOrWhiteSpace(labelName))
                {
                    labels.Add(labelName);
                }
            }
        }

        var updatedAt = String(item, "updated_at") is { } updated
            && DateTimeOffset.TryParse(updated, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed
                : DateTimeOffset.MinValue;
        return new GitHubIssueSummary(number, TextLimits.Truncate(String(item, "title") ?? string.Empty, 300), htmlUrl, labels, updatedAt);
    }

    internal static GitHubAppRegistration? ParseRegistration(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("id", out var idElement)
            || !idElement.TryGetInt64(out var id)
            || id <= 0
            || String(root, "slug") is not { } slug
            || String(root, "html_url") is not { } htmlUrl
            || String(root, "client_id") is not { } clientId
            || String(root, "client_secret") is not { } clientSecret
            || String(root, "pem") is not { } pem
            || !root.TryGetProperty("owner", out var owner)
            || owner.ValueKind != JsonValueKind.Object
            || String(owner, "login") is not { } ownerLogin)
        {
            return null;
        }

        return new GitHubAppRegistration(
            id,
            slug,
            htmlUrl,
            clientId,
            clientSecret,
            String(root, "webhook_secret"),
            pem,
            ownerLogin,
            String(owner, "type") ?? "User");
    }

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;
}
