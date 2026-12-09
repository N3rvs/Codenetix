namespace CodeNetix.Contracts;

/// <summary>Usuario autenticado con GitHub en la sesión del Panel (historia 10.6). Nunca contiene tokens.</summary>
public sealed record AuthUserResponse(string Login, long Id, string AvatarUrl, bool IsOwner);

/// <summary>Estado de la sesión actual del Panel (<c>GET /api/auth/session</c>).</summary>
public sealed record AuthSessionResponse(
    bool Authenticated,
    string Method,
    bool GitHubConnected,
    string? OwnerLogin,
    AuthUserResponse? User,
    string? CsrfToken,
    bool IsSetupSession = false,
    bool SetupAvailable = false,
    bool RedirectUriMismatch = false,
    string? ExpectedRedirectUri = null,
    string? AppSettingsUrl = null);

/// <summary>Lista de acceso al Panel (<c>GET /api/auth/access</c>).</summary>
public sealed record AccessPolicyResponse(
    string? OwnerLogin,
    IReadOnlyList<string> AllowedUsers,
    string? AllowedOrganization,
    bool CanEdit,
    bool CanEditOwner = false);

/// <summary>Actualización de usuarios y organización permitidos (<c>PUT /api/auth/access</c>).</summary>
public sealed record UpdateAccessPolicyRequest(
    IReadOnlyList<string> AllowedUsers,
    string? AllowedOrganization,
    string? OwnerLogin = null);

/// <summary>Estado del paso 1 (Docker) en el asistente de primera vez (historia 10.7).</summary>
public sealed record SetupDockerStatus(
    bool Ok,
    string State,
    string Title,
    string Action,
    string? TechnicalDetail);

/// <summary>Estado del paso 2 (IA) en el asistente de primera vez (historia 10.7).</summary>
public sealed record SetupAiStatus(
    bool Ok,
    string? Provider,
    string Title,
    string Action);

/// <summary>Estado del paso 3 (GitHub) en el asistente de primera vez (historia 10.7).</summary>
public sealed record SetupGitHubStatus(
    bool Ok,
    bool AppConnected,
    bool Installed,
    string? OwnerLogin,
    string Title,
    string Action);

/// <summary>Estado completo del asistente de primera vez (<c>GET /api/setup/status</c>).</summary>
public sealed record SetupStatusResponse(
    bool Ready,
    bool SetupEligible,
    SetupDockerStatus Docker,
    SetupAiStatus Ai,
    SetupGitHubStatus GitHub);

/// <summary>Comprobación rápida de clave de proveedor en el paso 2 (<c>POST /api/setup/check-provider</c>).</summary>
public sealed record SetupProviderCheckRequest(string Provider, string? ApiKey, string? BaseUrl = null);

/// <summary>Resultado de comprobar la clave de proveedor.</summary>
public sealed record SetupProviderCheckResponse(bool Valid, string Message);
