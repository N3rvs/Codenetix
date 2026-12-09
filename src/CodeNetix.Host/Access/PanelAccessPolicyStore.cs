using System.Text.Json;
using CodeNetix.Host.Configuration;
using CodeNetix.Persistence;
using Microsoft.Extensions.Options;

namespace CodeNetix.Host.Access;

internal sealed record PanelAccessPolicy(
    string? OwnerLogin,
    IReadOnlyList<string> AllowedUsers,
    string? AllowedOrganization)
{
    public static readonly PanelAccessPolicy Empty = new(null, [], null);
}

/// <summary>
/// Política de acceso con GitHub (historia 10.6): propietaria de la instancia, lista de logins permitidos
/// y organización opcional cuyos miembros pueden entrar. Se guarda en <c>&lt;DataDirectory&gt;/panel-access.json</c>.
/// </summary>
internal sealed class PanelAccessPolicyStore(
    IOptions<PersistenceOptions> persistenceOptions,
    PanelSecretStore secretStore)
{
    public const string FileName = "panel-access.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly Lock _lock = new();
    private PanelAccessPolicy? _cached;

    private string PolicyFilePath
    {
        get
        {
            var dataDir = persistenceOptions.Value.DataDirectory;
            var dir = Path.GetFullPath(string.IsNullOrWhiteSpace(dataDir) ? PersistenceOptions.DefaultDataDirectory : dataDir);
            return Path.Combine(dir, FileName);
        }
    }

    public PanelAccessPolicy GetPolicy()
    {
        lock (_lock)
        {
            return GetPolicyLocked(LoadLocked());
        }
    }

    private PanelAccessPolicy GetPolicyLocked(PanelAccessPolicy policy)
    {
        var app = secretStore.Current.GitHubApp;
        var appIsOrg = app is not null && IsOrganizationOwner(app.OwnerType);

        // Una organización no es una persona que pueda iniciar sesión: ni la guardada por versiones anteriores
        // ni la dueña de la app cuentan como propietaria.
        var stored = appIsOrg && string.Equals(policy.OwnerLogin, app!.OwnerLogin, StringComparison.OrdinalIgnoreCase)
            ? null
            : policy.OwnerLogin;
        var owner = stored ?? (appIsOrg ? null : app?.OwnerLogin);
        return policy with { OwnerLogin = owner };
    }

    /// <summary>¿El tipo de cuenta de la dueña de la app es una organización? Vacío (registros antiguos) = persona.</summary>
    public static bool IsOrganizationOwner(string? ownerType) =>
        string.Equals(ownerType, "Organization", StringComparison.OrdinalIgnoreCase);

    /// <summary>Login de GitHub válido (letras, números y guiones, hasta 39 caracteres).</summary>
    public static bool IsValidLogin(string? login) =>
        login is { Length: > 0 and <= 39 }
        && login.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
        && login[0] != '-';

    /// <summary>Fija la propietaria (solo con el token de administrador). Devuelve <c>false</c> si el login no es válido.</summary>
    public bool TrySetOwner(string? ownerLogin)
    {
        var normalized = NormalizeLogin(ownerLogin);
        if (!IsValidLogin(normalized))
        {
            return false;
        }

        SetOwner(normalized);
        return true;
    }

    public void SetOwner(string? ownerLogin)
    {
        var normalized = NormalizeLogin(ownerLogin);
        lock (_lock)
        {
            var current = LoadLocked();
            var next = current with { OwnerLogin = normalized };
            SaveLocked(next);
        }
    }

    public PanelAccessPolicy UpdateAccess(IReadOnlyList<string> allowedUsers, string? allowedOrganization)
    {
        var normalizedUsers = allowedUsers
            .Select(NormalizeLogin)
            .Where(u => u is not null)
            .Select(u => u!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(u => u, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var normalizedOrg = NormalizeLogin(allowedOrganization);

        lock (_lock)
        {
            var current = LoadLocked();
            // La propietaria derivada de la app se calcula al leer: aquí solo se conserva la guardada.
            var next = new PanelAccessPolicy(current.OwnerLogin, normalizedUsers, normalizedOrg);
            SaveLocked(next);
            return GetPolicyLocked(next);
        }
    }

    public bool IsOwner(string? login)
    {
        if (string.IsNullOrWhiteSpace(login))
        {
            return false;
        }

        var owner = GetPolicy().OwnerLogin;
        return !string.IsNullOrWhiteSpace(owner)
            && string.Equals(owner, login.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public bool IsUserAllowed(string login, bool isOrganizationMember)
    {
        if (string.IsNullOrWhiteSpace(login))
        {
            return false;
        }

        var trimmed = login.Trim();
        var policy = GetPolicy();

        if (!string.IsNullOrWhiteSpace(policy.OwnerLogin)
            && string.Equals(policy.OwnerLogin, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (policy.AllowedUsers.Any(u => string.Equals(u, trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(policy.AllowedOrganization) && isOrganizationMember)
        {
            return true;
        }

        return false;
    }

    public static string AccessDeniedMessage(string? ownerLogin) =>
        string.IsNullOrWhiteSpace(ownerLogin)
            ? "No tienes acceso a este CodeNetix. Pide acceso a quien lo administra."
            : $"No tienes acceso a este CodeNetix. Pide acceso a {ownerLogin}.";

    private static string? NormalizeLogin(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return raw.Trim().TrimStart('@');
    }

    private PanelAccessPolicy LoadLocked()
    {
        if (_cached is not null)
        {
            return _cached;
        }

        var path = PolicyFilePath;
        if (path is null || !File.Exists(path))
        {
            _cached = PanelAccessPolicy.Empty;
            return _cached;
        }

        try
        {
            var json = File.ReadAllText(path);
            var loaded = JsonSerializer.Deserialize<PanelAccessPolicy>(json, Json);
            _cached = loaded is null
                ? PanelAccessPolicy.Empty
                : loaded with { AllowedUsers = loaded.AllowedUsers ?? [] };
        }
        catch (Exception)
        {
            _cached = PanelAccessPolicy.Empty;
        }

        return _cached;
    }

    private void SaveLocked(PanelAccessPolicy policy)
    {
        _cached = policy;
        var path = PolicyFilePath;
        if (path is null)
        {
            return;
        }

        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = path + ".tmp." + Guid.NewGuid().ToString("N");
        File.WriteAllText(tempPath, JsonSerializer.Serialize(policy, Json));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(tempPath, path, overwrite: true);
    }
}
