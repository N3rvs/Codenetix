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
    string? CsrfToken);

/// <summary>Lista de acceso al Panel (<c>GET /api/auth/access</c>).</summary>
public sealed record AccessPolicyResponse(
    string? OwnerLogin,
    IReadOnlyList<string> AllowedUsers,
    string? AllowedOrganization,
    bool CanEdit,
    bool CanEditOwner = false);

/// <summary>
/// Actualización de usuarios y organización permitidos (<c>PUT /api/auth/access</c>). <paramref name="OwnerLogin"/>
/// (opcional) fija la propietaria y solo se admite con el token de administrador.
/// </summary>
public sealed record UpdateAccessPolicyRequest(
    IReadOnlyList<string> AllowedUsers,
    string? AllowedOrganization,
    string? OwnerLogin = null);
