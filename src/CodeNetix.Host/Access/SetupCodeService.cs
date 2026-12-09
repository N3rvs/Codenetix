using System.Security.Cryptography;
using System.Text;
using CodeNetix.Host.Configuration;

namespace CodeNetix.Host.Access;

/// <summary>
/// Código de configuración inicial de un solo uso (historia 10.7): solo en memoria, caduca en 1 h, se imprime en consola
/// al arrancar mientras la instancia no tenga GitHub conectado ni propietaria.
/// </summary>
internal sealed class SetupCodeService(
    PanelSecretStore secretStore,
    PanelAccessPolicyStore policyStore,
    TimeProvider time)
{
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromHours(1);

    private readonly Lock _lock = new();
    private (string Code, DateTimeOffset ExpiresAt)? _current;

    /// <summary>
    /// <c>true</c> solo mientras la instancia no esté configurada (sin GitHub App ni propietaria).
    /// Una vez configurada, <c>/setup</c> nunca vuelve a dar acceso.
    /// </summary>
    public bool IsSetupEligible() =>
        secretStore.Current.GitHubApp is null
        && string.IsNullOrWhiteSpace(policyStore.GetPolicy().OwnerLogin);

    public string? GetOrCreateCode()
    {
        if (!IsSetupEligible())
        {
            return null;
        }

        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (_current is { } active && active.ExpiresAt > now)
            {
                return active.Code;
            }

            var code = Base64Url(RandomNumberGenerator.GetBytes(16));
            _current = (code, now.Add(CodeLifetime));
            return code;
        }
    }

    public bool TryRedeem(string? presented)
    {
        if (!IsSetupEligible() || string.IsNullOrWhiteSpace(presented))
        {
            return false;
        }

        var candidate = presented.Trim();
        var now = time.GetUtcNow();

        lock (_lock)
        {
            if (_current is not { } active)
            {
                return false;
            }

            if (active.ExpiresAt <= now)
            {
                _current = null;
                return false;
            }

            var expectedBytes = Encoding.UTF8.GetBytes(active.Code);
            var candidateBytes = Encoding.UTF8.GetBytes(candidate);
            if (expectedBytes.Length != candidateBytes.Length
                || !CryptographicOperations.FixedTimeEquals(expectedBytes, candidateBytes))
            {
                return false;
            }

            // De un solo uso: se consume al canjearlo.
            _current = null;
            return true;
        }
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
