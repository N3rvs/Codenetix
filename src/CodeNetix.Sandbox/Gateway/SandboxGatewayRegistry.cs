using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using CodeNetix.Contracts;

namespace CodeNetix.Sandbox.Gateway;

/// <summary>
/// Registro en memoria de las sesiones activas del Sandbox en el Egress Gateway (AD-7). Mantiene por <c>runId</c> su
/// credencial efímera <c>cnx-run-&lt;runId&gt;-&lt;nonce&gt;</c> y la IP del contenedor en <c>codenetix-sandbox</c>, y las
/// revoca al detener o liberar la sesión.
/// </summary>
public sealed class SandboxGatewayRegistry : ISandboxGateway
{
    public const string TokenPrefix = "cnx-run-";

    private static readonly byte[] DummyHash = new byte[SHA256.HashSizeInBytes];

    private readonly ConcurrentDictionary<Guid, Entry> _sessions = new();

    /// <summary>Genera una credencial efímera <c>cnx-run-&lt;runId&gt;-&lt;nonce&gt;</c> (nonce de 32 hex).</summary>
    public static string GenerateToken(Guid runId)
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return $"{TokenPrefix}{runId:D}-{Convert.ToHexStringLower(bytes)}";
    }

    public SandboxGatewaySession Register(Guid runId) =>
        Register(runId, GenerateToken(runId), containerIp: null);

    public SandboxGatewaySession Register(Guid runId, string token, string? containerIp = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        var trimmed = token.Trim();
        var session = new SandboxGatewaySession(runId, trimmed, NormalizeIp(containerIp));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
        _sessions[runId] = new Entry(session, hash);
        return session;
    }

    public void UpdateContainerIp(Guid runId, string? containerIp)
    {
        var normalized = NormalizeIp(containerIp);
        while (_sessions.TryGetValue(runId, out var existing))
        {
            var updated = existing with { Session = existing.Session with { ContainerIp = normalized } };
            if (_sessions.TryUpdate(runId, updated, existing))
            {
                break;
            }
        }
    }

    public bool Revoke(Guid runId) => _sessions.TryRemove(runId, out _);

    /// <summary>
    /// Fija el perfil de proyecto de la sesión activa de <paramref name="runId"/> (historia 9.2): decide qué destinos deja
    /// pasar el proxy <c>CONNECT</c>. Se olvida al revocar la sesión.
    /// </summary>
    public void SetProjectProfile(Guid runId, ProjectProfileKind profile)
    {
        while (_sessions.TryGetValue(runId, out var existing))
        {
            if (_sessions.TryUpdate(runId, existing with { Profile = profile }, existing))
            {
                break;
            }
        }
    }

    /// <summary>Perfil de proyecto de la sesión activa de <paramref name="runId"/>, o <c>null</c> si aún no se ha resuelto.</summary>
    public ProjectProfileKind? GetProjectProfile(Guid runId) =>
        _sessions.TryGetValue(runId, out var entry) ? entry.Profile : null;

    /// <summary>Máximo de destinos bloqueados distintos que se recuerdan por sesión.</summary>
    internal const int MaxBlockedTargets = 10;

    /// <summary>
    /// Anota que el proxy <c>CONNECT</c> ha bloqueado <paramref name="target"/> para la sesión activa de
    /// <paramref name="runId"/> (historia 9.3), para explicar después por qué ha fallado la instalación. Como mucho
    /// <see cref="MaxBlockedTargets"/> destinos distintos; sin sesión activa no hace nada.
    /// </summary>
    public void RecordBlockedTarget(Guid runId, string target)
    {
        // El destino lo escribe el código del repositorio: solo se guarda un host:puerto válido y normalizado, y lo
        // que no se pueda interpretar así se descarta (nunca llega al informe).
        if (NormalizeHostPort(target) is not { } clean || !_sessions.TryGetValue(runId, out var entry))
        {
            return;
        }

        lock (entry.BlockedTargets)
        {
            if (entry.BlockedTargets.Count < MaxBlockedTargets && !entry.BlockedTargets.Contains(clean, StringComparer.OrdinalIgnoreCase))
            {
                entry.BlockedTargets.Add(clean);
            }
        }
    }

    /// <summary>
    /// Abre <paramref name="hostPorts"/> en el proxy <c>CONNECT</c> solo para la sesión de <paramref name="runId"/> y
    /// hasta que se libere el <see cref="IDisposable"/> devuelto (historia 9.3: la descarga del Gradle Wrapper durante la
    /// instalación, compilación y pruebas, nunca mientras programa el agente). Admite aperturas anidadas; sin sesión
    /// activa no abre nada. Revocar la sesión también lo cierra.
    /// </summary>
    public IDisposable AllowTemporarily(Guid runId, IEnumerable<string> hostPorts)
    {
        ArgumentNullException.ThrowIfNull(hostPorts);
        if (!_sessions.TryGetValue(runId, out var entry))
        {
            return NoopLease.Instance;
        }

        var keys = hostPorts.Select(NormalizeHostPort).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        lock (entry.TemporaryHosts)
        {
            foreach (var key in keys)
            {
                entry.TemporaryHosts[key] = entry.TemporaryHosts.GetValueOrDefault(key) + 1;
            }
        }

        return new TemporaryLease(entry.TemporaryHosts, keys);
    }

    /// <summary>¿Está <paramref name="target"/> abierto temporalmente para la sesión activa de <paramref name="runId"/>?</summary>
    public bool IsTemporarilyAllowed(Guid runId, string target)
    {
        if (NormalizeHostPort(target) is not { } key || !_sessions.TryGetValue(runId, out var entry))
        {
            return false;
        }

        lock (entry.TemporaryHosts)
        {
            return entry.TemporaryHosts.GetValueOrDefault(key) > 0;
        }
    }

    private sealed class TemporaryLease(Dictionary<string, int> hosts, string[] keys) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 1)
            {
                return;
            }

            lock (hosts)
            {
                foreach (var key in keys)
                {
                    if (hosts.TryGetValue(key, out var count) && count > 1)
                    {
                        hosts[key] = count - 1;
                    }
                    else
                    {
                        hosts.Remove(key);
                    }
                }
            }
        }
    }

    private sealed class NoopLease : IDisposable
    {
        public static readonly NoopLease Instance = new();

        public void Dispose()
        {
        }
    }

    /// <summary>
    /// <c>host:puerto</c> en minúsculas si <paramref name="target"/> es un nombre de host DNS (<c>[A-Za-z0-9.-]</c>, como
    /// mucho 253 caracteres) seguido de un puerto 1–65535; si no, <c>null</c>.
    /// </summary>
    internal static string? NormalizeHostPort(string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return null;
        }

        var trimmed = target.Trim();
        var colon = trimmed.LastIndexOf(':');
        if (colon <= 0 || colon > 253)
        {
            return null;
        }

        var host = trimmed[..colon];
        var portText = trimmed[(colon + 1)..];
        if (host.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-'))
            || host.StartsWith('.') || host.StartsWith('-')
            || portText.Length is 0 or > 5
            || !portText.All(char.IsAsciiDigit)
            || !int.TryParse(portText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
        {
            return null;
        }

        return $"{host.ToLowerInvariant()}:{port.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
    }

    /// <summary>Devuelve y olvida los destinos bloqueados anotados para <paramref name="runId"/> (vacío si no hay sesión).</summary>
    public IReadOnlyList<string> TakeBlockedTargets(Guid runId)
    {
        if (!_sessions.TryGetValue(runId, out var entry))
        {
            return [];
        }

        lock (entry.BlockedTargets)
        {
            var taken = entry.BlockedTargets.ToArray();
            entry.BlockedTargets.Clear();
            return taken;
        }
    }

    public bool TryGet(Guid runId, out SandboxGatewaySession? session)
    {
        if (_sessions.TryGetValue(runId, out var entry))
        {
            session = entry.Session;
            return true;
        }

        session = null;
        return false;
    }

    public SandboxGatewaySession? TryAuthenticate(string? token) =>
        TryAuthenticate(token, out var session) ? session : null;

    public bool TryAuthenticate(string? token, out SandboxGatewaySession? session)
    {
        session = null;
        var candidate = token?.Trim() ?? string.Empty;
        Span<byte> presentedHash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(candidate), presentedHash);

        if (candidate.Length == 0)
        {
            _ = CryptographicOperations.FixedTimeEquals(presentedHash, DummyHash);
            return false;
        }

        var snapshot = _sessions.Values;
        if (snapshot.Count == 0)
        {
            _ = CryptographicOperations.FixedTimeEquals(presentedHash, DummyHash);
            return false;
        }

        SandboxGatewaySession? matched = null;
        foreach (var entry in snapshot)
        {
            if (CryptographicOperations.FixedTimeEquals(presentedHash, entry.TokenHash))
            {
                matched = entry.Session;
            }
        }

        session = matched;
        return matched is not null;
    }

    public Guid? ResolveRunId(string? proxyAuthorization, string? remoteIp)
    {
        if (!string.IsNullOrWhiteSpace(proxyAuthorization))
        {
            var resolved = ResolveFromProxyAuthorization(proxyAuthorization.Trim());
            if (resolved is not null)
            {
                return resolved;
            }
        }

        var normalizedIp = NormalizeIp(remoteIp);
        if (!string.IsNullOrEmpty(normalizedIp))
        {
            foreach (var entry in _sessions.Values)
            {
                if (string.Equals(entry.Session.ContainerIp, normalizedIp, StringComparison.OrdinalIgnoreCase))
                {
                    return entry.Session.RunId;
                }
            }
        }

        var values = _sessions.Values;
        if (values.Count == 1)
        {
            foreach (var entry in values)
            {
                if (string.IsNullOrEmpty(entry.Session.ContainerIp) || IsNullOrLoopback(normalizedIp))
                {
                    return entry.Session.RunId;
                }
            }
        }

        return null;
    }

    private Guid? ResolveFromProxyAuthorization(string header)
    {
        var value = header;
        var space = header.IndexOf(' ', StringComparison.Ordinal);
        if (space > 0)
        {
            var scheme = header.AsSpan(0, space);
            var parameter = header[(space + 1)..].Trim();
            if (scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
            {
                value = parameter;
            }
            else if (scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(parameter));
                    var colon = decoded.IndexOf(':', StringComparison.Ordinal);
                    if (colon >= 0)
                    {
                        var user = decoded[..colon];
                        var pass = decoded[(colon + 1)..];
                        if (TryAuthenticate(user, out var byUser))
                        {
                            return byUser!.RunId;
                        }

                        if (TryAuthenticate(pass, out var byPass))
                        {
                            return byPass!.RunId;
                        }

                        return null;
                    }

                    value = decoded;
                }
                catch (FormatException)
                {
                    return null;
                }
            }
        }

        return TryAuthenticate(value, out var session) ? session!.RunId : null;
    }

    private static bool IsNullOrLoopback(string? ip) =>
        string.IsNullOrEmpty(ip)
        || (IPAddress.TryParse(ip, out var parsed) && IPAddress.IsLoopback(parsed));

    internal static bool TryExtractRunIdFromTokenFormat(string? token, out Guid runId)
    {
        runId = default;
        if (string.IsNullOrWhiteSpace(token) || !token.StartsWith(TokenPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        // cnx-run-<36 chars GUID>-<nonce>
        var rest = token.AsSpan(TokenPrefix.Length);
        return rest.Length > 37 && rest[36] == '-' && Guid.TryParse(rest[..36], out runId);
    }

    private static string? NormalizeIp(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip))
        {
            return null;
        }

        var trimmed = ip.Trim();
        if (IPAddress.TryParse(trimmed, out var parsed))
        {
            return (parsed.IsIPv4MappedToIPv6 ? parsed.MapToIPv4() : parsed).ToString();
        }

        return trimmed;
    }

    private sealed record Entry(SandboxGatewaySession Session, byte[] TokenHash)
    {
        public ProjectProfileKind? Profile { get; init; }

        /// <summary>Destinos bloqueados (compartida entre las copias del registro con <c>with</c>; se protege con <c>lock</c>).</summary>
        public List<string> BlockedTargets { get; init; } = [];

        /// <summary>Destinos abiertos temporalmente para esta sesión, con cuenta de referencias (protegido con <c>lock</c>).</summary>
        public Dictionary<string, int> TemporaryHosts { get; init; } = new(StringComparer.Ordinal);
    }
}
