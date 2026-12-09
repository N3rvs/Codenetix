---
title: 'Historia 10.6: Entrar con GitHub (pantalla de acceso)'
type: 'feature'
created: '2026-12-09'
status: 'done'
baseline_commit: 'd1e3f1e'
route: 'dispatch'
review_loop_iteration: 0
context:
  - '{project-root}/_bmad-output/implementation-artifacts/spec-10-5-formularios.md'
---

<frozen-after-approval reason="human-owned intent — do not modify unless human renegotiates">

## Intent

**Problem:** Para entrar al Panel había que pegar el `admin-token` manualmente, lo que resultaba incómodo y poco profesional.

**Approach:**
1. Reutilizar el `client_id` y `client_secret` de la GitHub App conectada con el manifest flow para el inicio de sesión OAuth (*user-to-server*) con `state` de un solo uso y PKCE (`S256`).
2. Guardar la sesión (solo `login`, `id`, `avatarUrl` y pertenencia a la organización) en una cookie `HttpOnly`, `SameSite=Lax`, `Secure` (en HTTPS), firmada con ASP.NET Data Protection (12 h renovables) y protección anti-CSRF (`codenetix_csrf` + `X-CSRF-Token`). El token OAuth de usuario se descarta en el servidor tras consultar `/user`.
3. Guardar a la propietaria al conectar la app y permitirle gestionar desde Configuración la lista de usuarios permitidos y una organización opcional. Cualquier otra cuenta recibe `403` con «No tienes acceso a este CodeNetix. Pide acceso a <propietaria>».
4. Mantener el `admin-token` para primera configuración, scripts y CLI, plegado en la pantalla de acceso.
5. Pantalla de acceso con logotipo, frase («Del aviso a la pull request, con control»), botón «Entrar con GitHub» con el icono oficial y barra superior con avatar, `@login` y «Cerrar sesión» en el menú «⋯».

</frozen-after-approval>

## Qué cambió

### Backend
- **`src/CodeNetix.Contracts/PanelAuth.cs`**: DTOs `AuthUserResponse`, `AuthSessionResponse`, `AccessPolicyResponse`, `UpdateAccessPolicyRequest`.
- **`src/CodeNetix.GitHub/GitHubUserAuth.cs` y `GitHubServiceCollectionExtensions.cs`**: `IGitHubUserAuth` intercambia `code` + `code_verifier`, consulta `/user` y `/user/orgs`, y descarta el token de usuario en memoria.
- **`src/CodeNetix.Host/Access/PanelAccessPolicyStore.cs`**: persistencia en `<DataDirectory>/panel-access.json` de propietaria, usuarios permitidos y organización.
- **`src/CodeNetix.Host/Access/GitHubSessionService.cs`**: retos OAuth con `state` + PKCE, cookies `HttpOnly` firmadas con Data Protection y validación anti-CSRF.
- **`src/CodeNetix.Host/Access/AdminTokenMiddleware.cs`**: acepta `admin-token` o sesión de GitHub con comprobación de acceso y anti-CSRF en mutaciones.
- **`src/CodeNetix.Host/Features/Auth/AuthEndpoint.cs`**: `/api/auth/session`, `/api/auth/github/login`, `/api/auth/github/callback`, `/api/auth/logout`, `/api/auth/access`.
- **`src/CodeNetix.Host/Configuration/GitHubConnectionService.cs` y `ServeMode.cs`**: guarda la propietaria al conectar la app y registra Data Protection y rutas de autenticación.

### Panel y documentación
- **`panel/openapi/v1.json` y `panel/src/api/generated.ts`**: contrato OpenAPI regenerado (82 esquemas).
- **`panel/src/api/client.ts`**: soporte de sesión por cookie + cabecera `X-CSRF-Token`, más funciones de sesión y acceso.
- **`panel/src/components/LoginScreen.tsx`**: nueva pantalla de acceso con logo, lema, botón oficial de GitHub y opción plegada de `admin-token`.
- **`panel/src/components/AccessSettings.tsx` y `SecretsSettings.tsx`**: gestión de usuarios/organización permitidos en Configuración (solo editable por la propietaria o con token).
- **`panel/src/App.tsx`**: comprobación inicial de sesión, avatar y `@login` en la barra superior, y «Cerrar sesión» en «⋯».
- **`README.md`**: documentado cómo entrar con GitHub o token y cómo dar acceso a otras personas.

## Pruebas

- `.NET`: `GitHubLoginTests` (6 pruebas nuevas con `FakeGitHub`), `AccessTests`, `OpenApiContractTests`, `CodeNetix.ArchitectureTests` y toda la suite en verde.
- `panel`: `login.test.ts` (6 pruebas nuevas), `check:api` y `build` en verde.

## Correcciones de auditoría

1. **Callback URL de OAuth.** El manifest incluye `callback_urls: [<origen>/api/auth/github/callback]` y `request_oauth_on_install: false`. En el callback, `access_denied` redirige con `reason=denied` y cualquier otro error (p. ej. `redirect_uri_mismatch`) con `reason=callback`; la pantalla de acceso explica qué Callback URL añadir a una App ya creada y la ventana de conexión de GitHub la muestra con botón «Copiar».
2. **Vista En vivo con sesión de GitHub.** El Panel envía `X-CSRF-Token` (cookie `codenetix_csrf`) en el `negotiate` de SignalR y el servidor exime de CSRF solo `POST /hubs/<hub>/negotiate` (ruta exacta; sigue exigiendo sesión válida). El resto de POST/PUT/DELETE sigue exigiendo CSRF.
3. **Propietaria que es una organización.** Si el registro de la App tiene `OwnerType = Organization` (viene de `owner.type` en la conversión del manifest; los registros antiguos sin tipo cuentan como persona), esa cuenta no se usa como propietaria ni se guarda al conectar. Con el `admin-token`, `PUT /api/auth/access` admite `ownerLogin` (validado) y `GET` devuelve `canEditOwner`; con sesión de GitHub fijar la propietaria da `403`. Configuración → Acceso muestra «Propietaria (usuario de GitHub)» solo con token y avisa si no hay propietaria.
4. **Miembros de una organización.** Se quita `scope=read:org` (las GitHub Apps lo ignoran). El manifest pide el permiso de organización `members: read` y `GitHubUserAuth` consulta `GET /user/memberships/orgs/{org}` con el token de usuario: solo `state == "active"` cuenta; 404/403/pending = no miembro. Configuración muestra que hace falta el permiso Members (lectura) e instalar la App en esa organización.
5. **Menores.** Las claves de Data Protection se guardan siempre en `<DataDirectory>/keys` (por defecto `PersistenceOptions.DefaultDataDirectory`), así las sesiones sobreviven a reinicios. `PanelAccessPolicyStore` ya cacheaba la política en memoria (invalidada al guardar); se mantiene.

Pruebas añadidas: `GitHubLoginTests` (callback con error, ausencia de `scope`, negociación de hub sin CSRF, App de organización y fijado de propietaria, pertenencia activa/pendiente/inexistente), `GitHubAppConnectionTests` (manifest con `callback_urls`, `request_oauth_on_install` y `members`) y `login.test.ts` (mensaje de Callback URL, `CallbackUrlHelp`, campo Propietaria).
