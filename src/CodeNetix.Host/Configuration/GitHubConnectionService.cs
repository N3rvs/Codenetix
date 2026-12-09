using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNetix.Contracts;
using CodeNetix.GitHub;
using CodeNetix.Host.Access;
using CodeNetix.Host.Secrets;
using Microsoft.Extensions.Options;

namespace CodeNetix.Host.Configuration;

/// <summary>Resultado de <see cref="GitHubConnectionService.CreateManifest"/>.</summary>
internal enum ManifestOutcome
{
    Created,
    Invalid,
    AlreadyConnected,
}

internal sealed record ManifestResult(ManifestOutcome Outcome, string? Detail, string? PostUrl, string? Manifest, string? State);

/// <summary>Datos públicos de la conexión con GitHub (nunca secretos).</summary>
internal sealed record GitHubConnectionState(
    GitHubCredentialMode Mode,
    SecretSource TokenSource,
    string? TokenVariable,
    bool PanelTokenIgnored,
    StoredGitHubApp? App,
    string? InstallUrl,
    string? SettingsUrl,
    IReadOnlyList<(GitHubInstallation Installation, string ManageUrl)> Installations,
    string? InstallationsError);

/// <summary>
/// "Conectar con GitHub" (historia 9.1): cada instancia registra su propia GitHub App con el <i>manifest flow</i> (sin
/// servidor central ni app compartida) y la guarda cifrada en el almacén de la 8.1.
/// <list type="bullet">
/// <item><c>state</c>: 32 bytes aleatorios en base64url, de un solo uso, en memoria, 60 minutos (el límite de GitHub) y como
/// mucho 5 pendientes (se descarta el más antiguo).</item>
/// <item>Callback: solo con un <c>state</c> válido se intercambia el <c>code</c>; las credenciales entran en el redactor
/// antes de cualquier E/S posterior, se guardan, se aplican en caliente y se redirige a la instalación.</item>
/// <item>Instalación: se comprueba con JWT que es de esta app; entonces la app cuenta como instalada y se reevalúa la salud.</item>
/// </list>
/// Las redirecciones de error usan códigos fijos (<see cref="ErrorReasons"/>), nunca texto de GitHub ni secretos.
/// </summary>
internal sealed partial class GitHubConnectionService(
    PanelSecretStore store,
    PanelSecretsService secrets,
    SecretRedactor redactor,
    IGitHubAppSetup setup,
    IGitHubRepositoryBrowser browser,
    IConfiguration configuration,
    IOptions<GitHubOptions> gitHubOptions,
    PanelAccessPolicyStore accessPolicyStore,
    TimeProvider time,
    ILogger<GitHubConnectionService> logger)
{
    public const string CallbackRoute = "/api/github/app/callback";
    public const string InstalledRoute = "/api/github/app/installed";

    public const string ProjectUrl = "https://github.com/N3rvs/Codenetix";

    public const int MaxPendingStates = 5;

    public static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(60);

    /// <summary>Códigos de <c>/?github=error&amp;reason=…</c>.</summary>
    public static class ErrorReasons
    {
        public const string State = "state";
        public const string Exchange = "exchange";
        public const string Unavailable = "unavailable";
        public const string Conflict = "conflict";
        public const string Storage = "storage";
        public const string Installation = "installation";
        public const string Busy = "busy";
        public const string Requested = "requested";
    }

    public const string ConnectedRedirect = "/?github=connected";

    private sealed record PendingManifest(
        string State,
        DateTimeOffset CreatedAt,
        string Origin,
        bool ReplaceExisting,
        string? OwnerLogin);

    private readonly Lock _lock = new();
    private readonly List<PendingManifest> _pending = [];

    /// <summary>Manifest y URL del formulario de GitHub; <c>409</c> si ya hay una app conectada (salvo <paramref name="replaceExisting"/>).</summary>
    public ManifestResult CreateManifest(
        string? organization,
        string? origin,
        HttpRequest request,
        bool replaceExisting = false,
        string? ownerLogin = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!replaceExisting && store.Current.GitHubApp is not null)
        {
            return new ManifestResult(ManifestOutcome.AlreadyConnected, "Ya hay una app de GitHub conectada: desconéctala antes de crear otra.", null, null, null);
        }

        var org = string.IsNullOrWhiteSpace(organization) ? null : organization.Trim();
        if (org is not null && !OrganizationPattern().IsMatch(org))
        {
            return new ManifestResult(ManifestOutcome.Invalid, "El nombre de la organización no es válido (letras, números y guiones, hasta 39 caracteres).", null, null, null);
        }

        if (NormalizeOrigin(origin, request) is not { } normalizedOrigin)
        {
            return new ManifestResult(ManifestOutcome.Invalid, "El origen del Panel no es válido: debe ser la dirección (esquema y host, sin ruta) desde la que se abre este Panel.", null, null, null);
        }

        var state = NewState(normalizedOrigin, replaceExisting, string.IsNullOrWhiteSpace(ownerLogin) ? null : ownerLogin.Trim().TrimStart('@'));
        var web = WebBaseUrl();
        var postUrl = org is null
            ? $"{web}/settings/apps/new?state={state}"
            : $"{web}/organizations/{org}/settings/apps/new?state={state}";
        var manifest = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["name"] = "CodeNetix-" + RandomSuffix(),
            ["url"] = ProjectUrl,
            ["description"] = "CodeNetix: convierte issues en pull requests revisadas. App propia de esta instancia.",
            ["redirect_url"] = normalizedOrigin + CallbackRoute,
            ["setup_url"] = normalizedOrigin + InstalledRoute,
            // «Entrar con GitHub» (10.6): GitHub exige que el redirect_uri de OAuth esté registrado como Callback URL.
            ["callback_urls"] = new[] { normalizedOrigin + Features.Auth.AuthEndpoint.GitHubCallbackRoute },
            ["request_oauth_on_install"] = false,
            ["setup_on_update"] = true,
            ["public"] = false,
            ["default_permissions"] = new Dictionary<string, string>
            {
                ["members"] = "read", // Permiso de organización: comprobar la pertenencia al entrar con GitHub.
                ["contents"] = "write",
                ["issues"] = "write",
                ["pull_requests"] = "write",
                ["metadata"] = "read",
                ["actions"] = "read",
                ["checks"] = "read",
            },
            ["default_events"] = Array.Empty<string>(),
        });
        LogManifestCreated(org ?? "cuenta personal");
        return new ManifestResult(ManifestOutcome.Created, null, postUrl, manifest, state);
    }

    /// <summary>
    /// <c>GET /api/github/app/callback</c>: destino de la redirección (instalación de la app o <c>/?github=error</c>). No
    /// depende de que el navegador siga conectado: el <c>code</c> ya se ha gastado.
    /// </summary>
    public async Task<string> HandleCallbackAsync(string? code, string? state)
    {
        if (!TryConsumePending(state, out var pending))
        {
            LogCallbackRejected(ErrorReasons.State);
            return ErrorRedirect(ErrorReasons.State);
        }

        if (string.IsNullOrWhiteSpace(code) || !CodePattern().IsMatch(code.Trim()))
        {
            return ErrorRedirect(ErrorReasons.Exchange);
        }

        if (!pending.ReplaceExisting && store.Current.GitHubApp is not null)
        {
            return ErrorRedirect(ErrorReasons.Conflict);
        }

        var conversion = await setup.ConvertManifestAsync(code.Trim(), CancellationToken.None).ConfigureAwait(false);
        if (conversion is not { Status: GitHubManifestConversionStatus.Converted, Registration: { } registration })
        {
            var reason = conversion.Status == GitHubManifestConversionStatus.Rejected ? ErrorReasons.Exchange : ErrorReasons.Unavailable;
            LogCallbackRejected(reason);
            return ErrorRedirect(reason);
        }

        // Antes de cualquier E/S posterior (guardar, registrar, responder).
        redactor.AddSecrets(registration.SecretValues());

        var app = StoredGitHubApp.From(registration, pending.Origin);
        var outcome = await secrets.UpdateGitHubAppAsync(
            current => pending.ReplaceExisting || current.GitHubApp is null ? current.WithGitHubApp(app) : null,
            CancellationToken.None).ConfigureAwait(false);
        switch (outcome)
        {
            // La app ya existe en GitHub pero no se ha guardado aquí: el Panel pide borrarla (huérfana) y nombra su slug.
            case GitHubAppUpdateOutcome.Conflict:
                return ErrorRedirect(ErrorReasons.Conflict, app.Slug);
            case GitHubAppUpdateOutcome.StorageFailed:
                return ErrorRedirect(ErrorReasons.Storage, app.Slug);
        }

        setup.ResetCaches();
        // Si la app es de una organización, esa cuenta no es una persona: se usa el usuario indicado (si lo hay).
        if (!PanelAccessPolicyStore.IsOrganizationOwner(app.OwnerType))
        {
            accessPolicyStore.SetOwner(app.OwnerLogin);
        }
        else if (!string.IsNullOrWhiteSpace(pending.OwnerLogin))
        {
            accessPolicyStore.SetOwner(pending.OwnerLogin);
        }

        LogConnected(app.Slug, app.OwnerLogin);
        return InstallUrlOf(app);
    }

    /// <summary>
    /// <c>GET /api/github/app/installed</c> (sin <c>admin-token</c>): solo comprueba con JWT que la instalación es de esta
    /// app (el <c>installation_id</c> de la URL no es de fiar) y, si eso cambia el estado, guarda, refresca cachés y
    /// reevalúa la salud. Como cualquiera puede llamarla, es idempotente y barata de repetir:
    /// <list type="bullet">
    /// <item>una instalación ya comprobada (o ya en la caché de instalaciones) con la app instalada → <c>connected</c> sin
    /// llamar a GitHub, sin escribir y sin vaciar cachés;</item>
    /// <item>como mucho una comprobación contra GitHub cada <see cref="VerificationInterval"/>; las sobrantes → <c>connected</c>
    /// si la app ya está instalada, o <c>busy</c> si no;</item>
    /// <item><c>setup_action=request</c> (un miembro sin permisos ha solicitado la instalación en una organización) →
    /// <c>requested</c>.</item>
    /// </list>
    /// </summary>
    public async Task<string> HandleInstalledAsync(string? installationId, string? setupAction = null)
    {
        if (string.Equals(setupAction?.Trim(), "request", StringComparison.OrdinalIgnoreCase))
        {
            return ErrorRedirect(ErrorReasons.Requested);
        }

        if (!long.TryParse(installationId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
            || id <= 0
            || store.Current.GitHubApp is not { } app)
        {
            return ErrorRedirect(ErrorReasons.Installation);
        }

        if (app.Installed && (IsVerified(app.Id, id) || setup.IsKnownInstallation(app.Credentials, id)))
        {
            return ConnectedRedirect;
        }

        if (!TryStartVerification())
        {
            return app.Installed ? ConnectedRedirect : ErrorRedirect(ErrorReasons.Busy);
        }

        GitHubInstallation? installation;
        try
        {
            installation = await setup.GetInstallationAsync(app.Credentials, id, CancellationToken.None).ConfigureAwait(false);
        }
        catch (GitHubUnavailableException)
        {
            return ErrorRedirect(ErrorReasons.Unavailable);
        }

        if (installation is null)
        {
            LogInstallationRejected();
            return ErrorRedirect(ErrorReasons.Installation);
        }

        RecordVerified(app.Id, id);
        var outcome = app.Installed ? GitHubAppUpdateOutcome.Conflict : await MarkInstalledAsync(app.Id).ConfigureAwait(false);
        if (outcome == GitHubAppUpdateOutcome.StorageFailed)
        {
            return ErrorRedirect(ErrorReasons.Storage);
        }

        if (outcome == GitHubAppUpdateOutcome.Saved)
        {
            // Solo si el estado ha cambiado (pendiente → instalada).
            setup.ResetCaches();
            LogInstalled(installation.AccountLogin);
        }

        return ConnectedRedirect;
    }

    /// <summary>Intervalo mínimo entre comprobaciones anónimas contra GitHub (5 s; las pruebas pueden cambiarlo).</summary>
    internal TimeSpan VerificationInterval { get; set; } = TimeSpan.FromSeconds(5);

    private DateTimeOffset? _lastVerification;
    private readonly HashSet<(long AppId, long InstallationId)> _verified = [];

    private bool TryStartVerification()
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (_lastVerification is { } last && now - last < VerificationInterval)
            {
                return false;
            }

            _lastVerification = now;
            return true;
        }
    }

    private bool IsVerified(long appId, long installationId)
    {
        lock (_lock)
        {
            return _verified.Contains((appId, installationId));
        }
    }

    private void RecordVerified(long appId, long installationId)
    {
        lock (_lock)
        {
            _verified.Add((appId, installationId));
        }
    }

    /// <summary>Olvida las credenciales locales; devuelve la página de ajustes de la app para borrarla en GitHub, o <c>null</c> si no había app.</summary>
    public async Task<(bool Removed, string? SettingsUrl, bool StorageFailed)> DisconnectAsync(CancellationToken cancellationToken)
    {
        if (store.Current.GitHubApp is not { } app)
        {
            return (false, null, false);
        }

        var outcome = await secrets.UpdateGitHubAppAsync(
            current => current.GitHubApp is null ? null : current.WithGitHubApp(null),
            cancellationToken).ConfigureAwait(false);
        setup.ResetCaches();
        return outcome switch
        {
            GitHubAppUpdateOutcome.Saved => (true, SettingsUrlOf(app), false),
            GitHubAppUpdateOutcome.StorageFailed => (false, null, true),
            _ => (false, null, false),
        };
    }

    /// <summary>Modo, origen del token, app e instalaciones (consultadas a GitHub con JWT). Nunca secretos.</summary>
    public async Task<GitHubConnectionState> GetStateAsync(CancellationToken cancellationToken)
    {
        var panel = store.Current;
        var app = panel.GitHubApp;
        var tokenSource = PanelSecretCatalog.SourceOf(configuration, PanelSecretId.GitHubToken, panel);
        var tokenVariable = tokenSource switch
        {
            SecretSource.StandardVariable => PanelSecretCatalog.StandardValue(configuration, PanelSecretId.GitHubToken)?.Variable,
            SecretSource.Environment => PanelSecretCatalog.EnvironmentVariable(PanelSecretId.GitHubToken),
            _ => null,
        };
        var appActive = app is not null && !PanelSecretCatalog.IsSetByConfiguration(configuration, PanelSecretId.GitHubToken);
        var panelTokenIgnored = appActive && tokenSource is SecretSource.Panel or SecretSource.StandardVariable;

        var installations = new List<(GitHubInstallation, string)>();
        string? installationsError = null;
        if (app is not null)
        {
            try
            {
                foreach (var installation in await setup.ListInstallationsAsync(app.Credentials, cancellationToken).ConfigureAwait(false))
                {
                    installations.Add((installation, ManageUrlOf(installation)));
                }

                // La instalación pudo hacerse sin volver por setup_url (p. ej. desde GitHub): se reconoce aquí.
                if (!app.Installed && installations.Any(i => !i.Item1.Suspended))
                {
                    await MarkInstalledAsync(app.Id).ConfigureAwait(false);
                    app = store.Current.GitHubApp ?? app;
                }
            }
            catch (GitHubUnavailableException ex)
            {
                installationsError = ex.Message;
            }
        }

        return new GitHubConnectionState(
            browser.Mode,
            tokenSource,
            tokenVariable,
            panelTokenIgnored,
            app,
            app is null ? null : InstallUrlOf(app),
            app is null ? null : SettingsUrlOf(app),
            installations,
            installationsError);
    }

    /// <summary><c>Saved</c> solo si pasa de pendiente a instalada; si ya lo estaba (u otra app), <c>Conflict</c> sin escribir nada.</summary>
    private Task<GitHubAppUpdateOutcome> MarkInstalledAsync(long appId) =>
        secrets.UpdateGitHubAppAsync(
            current => current.GitHubApp is { Installed: false } stored && stored.Id == appId ? current.WithGitHubApp(stored with { Installed = true }) : null,
            CancellationToken.None);

    /// <summary>Base web de GitHub: <c>CODENETIX__GitHub__CloneBaseUrl</c> si es http(s) (GitHub Enterprise Server), si no <c>https://github.com</c>.</summary>
    public string WebBaseUrl()
    {
        var configured = gitHubOptions.Value.CloneBaseUrl;
        if (!string.IsNullOrWhiteSpace(configured)
            && Uri.TryCreate(configured.Trim(), UriKind.Absolute, out var uri)
            && uri.Scheme is "https" or "http"
            && string.IsNullOrEmpty(uri.UserInfo)
            && string.IsNullOrEmpty(uri.Query))
        {
            return uri.AbsoluteUri.TrimEnd('/');
        }

        return GitHubOptions.DefaultCloneBaseUrl;
    }

    /// <summary><c>{html_url}/installations/new</c> si <c>html_url</c> es de la misma web de GitHub; si no, <c>{web}/apps/{slug}/installations/new</c>.</summary>
    public string InstallUrlOf(StoredGitHubApp app) => (SameWeb(app.HtmlUrl) ?? $"{WebBaseUrl()}/apps/{Uri.EscapeDataString(app.Slug)}") + "/installations/new";

    public string SettingsUrlOf(StoredGitHubApp app) =>
        string.Equals(app.OwnerType, "Organization", StringComparison.OrdinalIgnoreCase)
            ? $"{WebBaseUrl()}/organizations/{Uri.EscapeDataString(app.OwnerLogin)}/settings/apps/{Uri.EscapeDataString(app.Slug)}"
            : $"{WebBaseUrl()}/settings/apps/{Uri.EscapeDataString(app.Slug)}";

    public string ManageUrlOf(GitHubInstallation installation) =>
        SameWeb(installation.HtmlUrl)
        ?? (string.Equals(installation.AccountType, "Organization", StringComparison.OrdinalIgnoreCase)
            ? $"{WebBaseUrl()}/organizations/{Uri.EscapeDataString(installation.AccountLogin)}/settings/installations/{installation.Id}"
            : $"{WebBaseUrl()}/settings/installations/{installation.Id}");

    /// <summary>La URL si es http(s) del mismo host que la web de GitHub (nunca se redirige a otro sitio), sin barra final.</summary>
    private string? SameWeb(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)
            || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var candidate)
            || candidate.Scheme is not ("https" or "http")
            || !string.IsNullOrEmpty(candidate.UserInfo)
            || !string.IsNullOrEmpty(candidate.Query)
            || !Uri.TryCreate(WebBaseUrl(), UriKind.Absolute, out var web)
            || !string.Equals(candidate.Scheme, web.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(candidate.Authority, web.Authority, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return candidate.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    /// <summary>
    /// Origen enviado por el Panel (<c>window.location.origin</c>): URL absoluta http(s) sin ruta, <i>query</i> ni
    /// <i>userinfo</i>, e igual al esquema y host de la propia petición. Normalizado como <c>esquema://host[:puerto]</c>.
    /// </summary>
    internal static string? NormalizeOrigin(string? origin, HttpRequest request)
    {
        if (string.IsNullOrWhiteSpace(origin)
            || !Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.AbsolutePath != "/"
            || origin.Trim().TrimEnd('/').Length != $"{uri.Scheme}://{uri.Authority}".Length
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || !string.Equals(uri.Scheme, request.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return $"{uri.Scheme}://{uri.Authority}";
    }

    /// <summary>
    /// <c>/?github=error&amp;reason=…</c>; con <paramref name="appSlug"/> (solo <c>[a-z0-9-]</c>, validado) añade <c>&amp;app=</c>
    /// para que el Panel nombre la app que ha quedado huérfana en GitHub.
    /// </summary>
    internal static string ErrorRedirect(string reason, string? appSlug = null) =>
        "/?github=error&reason=" + reason
        + (appSlug is not null && SlugPattern().IsMatch(appSlug) ? "&app=" + appSlug : string.Empty);

    public static string CurrentOrigin(HttpRequest request) =>
        $"{request.Scheme}://{request.Host}".TrimEnd('/');

    public static bool IsRedirectUriValid(StoredGitHubApp app, HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(request);

        var currentOrigin = CurrentOrigin(request);
        if (string.IsNullOrWhiteSpace(app.CreatedOrigin))
        {
            return app.RedirectUriConfirmed;
        }

        return string.Equals(app.CreatedOrigin, currentOrigin, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<bool> ConfirmRedirectUriAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var origin = CurrentOrigin(request);
        var outcome = await secrets.UpdateGitHubAppAsync(
            current => current.GitHubApp is { } app
                ? current.WithGitHubApp(app with { CreatedOrigin = origin, RedirectUriConfirmed = true })
                : null,
            cancellationToken).ConfigureAwait(false);
        return outcome == GitHubAppUpdateOutcome.Saved;
    }

    /// <summary>Nuevo <c>state</c>: se descartan los caducados y, si hay 5 pendientes, el más antiguo.</summary>
    internal string NewState() => NewState(string.Empty, replaceExisting: false, ownerLogin: null);

    private string NewState(string origin, bool replaceExisting, string? ownerLogin)
    {
        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var now = time.GetUtcNow();
        lock (_lock)
        {
            _pending.RemoveAll(p => now - p.CreatedAt >= StateLifetime);
            while (_pending.Count >= MaxPendingStates)
            {
                _pending.RemoveAt(0);
            }

            _pending.Add(new PendingManifest(state, now, origin, replaceExisting, ownerLogin));
        }

        return state;
    }

    /// <summary>De un solo uso: un <c>state</c> ausente, desconocido, caducado o reutilizado no vale.</summary>
    internal bool TryConsumeState(string? state) => TryConsumePending(state, out _);

    private bool TryConsumePending(string? state, out PendingManifest pending)
    {
        pending = default!;
        if (string.IsNullOrWhiteSpace(state))
        {
            return false;
        }

        var now = time.GetUtcNow();
        lock (_lock)
        {
            var index = _pending.FindIndex(p => CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.ASCII.GetBytes(p.State),
                System.Text.Encoding.ASCII.GetBytes(state.Trim())));
            if (index < 0)
            {
                return false;
            }

            var found = _pending[index];
            _pending.RemoveAt(index);
            if (now - found.CreatedAt >= StateLifetime)
            {
                return false;
            }

            pending = found;
            return true;
        }
    }

    private static string RandomSuffix()
    {
        const string Alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
        return string.Create(6, 0, (span, _) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
            }
        });
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [GeneratedRegex("^[A-Za-z0-9-]{1,39}$", RegexOptions.CultureInvariant)]
    private static partial Regex OrganizationPattern();

    [GeneratedRegex("^[A-Za-z0-9_-]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();

    [GeneratedRegex("^[a-z0-9-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex SlugPattern();

    [LoggerMessage(Level = LogLevel.Information, Message = "Manifest de la app de GitHub preparado ({Account}).")]
    private partial void LogManifestCreated(string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Callback de la app de GitHub rechazado ({Reason}).")]
    private partial void LogCallbackRejected(string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "App de GitHub {Slug} conectada (cuenta {Owner}); falta instalarla.")]
    private partial void LogConnected(string slug, string owner);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Instalación de GitHub rechazada: no es de la app de esta instancia.")]
    private partial void LogInstallationRejected();

    [LoggerMessage(Level = LogLevel.Information, Message = "App de GitHub instalada en {Account}.")]
    private partial void LogInstalled(string account);
}
