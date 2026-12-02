---
title: 'Historia 9.1: Conectar con GitHub y elegir repos desde el Panel'
type: 'feature'
created: '2026-12-02'
status: 'done'
baseline_commit: '109887ecea8b5ecbad200b7282bd270643345280'
route: 'dispatch'
review_loop_iteration: 0
context:
  - '{project-root}/_bmad-output/planning-artifacts/architecture/architecture-Codenetix-2026-10-26/ARCHITECTURE-SPINE.md'
  - '{project-root}/_bmad-output/implementation-artifacts/spec-8-1-configuracion-de-claves-desde-el-panel.md'
---

<frozen-after-approval reason="human-owned intent — do not modify unless human renegotiates">

## Intent

**Problem:** Para que CodeNetix trabaje en un repositorio hay que crear a mano un token *fine-grained* en GitHub, acertar con los permisos y el acceso a cada repo, y pegarlo en el Panel. Después, para lanzar trabajo, hay que copiar la URL de una issue. Es el primer muro de la experiencia, y para una empresa un token personal es la peor opción: va a nombre de una persona, dura meses y no lo controla el administrador de la organización.

**Approach:** El Panel ofrece **"Conectar con GitHub"**. Con un clic, la instancia registra **su propia GitHub App** mediante el *manifest flow* de GitHub. No hay servidor central: las claves de la app quedan cifradas en el directorio de datos, como las de la 8.1. Después, GitHub muestra la pantalla de instalación, donde el usuario o el administrador de la organización **elige los repos con casillas**. CodeNetix trabaja con **tokens de instalación**, que duran una hora y se renuevan solos, y las PRs quedan firmadas por `<slug>[bot]`. En el Panel, el usuario **elige un repo en un desplegable, ve sus issues abiertas y pulsa "Arreglar"**. El token personal sigue disponible como alternativa avanzada.

## Boundaries & Constraints

**Always:**
- **Una app por instancia:** se registra con el *manifest flow* (`POST {web}/settings/apps/new` o `{web}/organizations/{org}/settings/apps/new`, más `POST {ApiUrl}/app-manifests/{code}/conversions`). `{web}` es `GitHubOptions.CloneBaseUrl` (por defecto `https://github.com`), lo que permite GitHub Enterprise Server.
  - No existe ninguna app compartida, servidor intermediario ni clave por defecto.
  - **Manifest:**
    - `name`: `CodeNetix-` más 6 caracteres aleatorios `[a-z0-9]`, como máximo 34 caracteres.
    - `url`: `https://github.com/N3rvs/Codenetix`.
    - `redirect_url`: `{origen}/api/github/app/callback`.
    - `setup_url`: `{origen}/api/github/app/installed`, con `setup_on_update: true`.
    - `public: false`.
    - `default_permissions`: `contents`, `issues` y `pull_requests` en `write`, y `metadata` en `read`.
    - `default_events: []`, sin webhook activo (`hook_attributes` con `active: false`, si GitHub lo exige). Comprobad el formato en la documentación oficial de *manifests*.
- **Origen:** lo envía el Panel (`window.location.origin`) y el Host lo valida. Debe ser una URL absoluta http(s) sin ruta, *query* ni *userinfo*, e **igual al esquema y host de la propia petición**. Si no, `400`.
- **State:** 32 bytes aleatorios en base64url, de un solo uso, en memoria, con caducidad de 60 minutos (el límite de GitHub) y un máximo de 5 pendientes; el más antiguo se descarta. Un `state` ausente, desconocido, caducado o reutilizado no intercambia el `code`.
- **Credenciales de la app:** `id`, `slug`, `html_url`, `client_id`, `client_secret`, `webhook_secret`, `pem` y la cuenta dueña.
  - Se guardan **cifradas** en el mismo almacén de la 8.1 (`panel-secrets.enc`, AES-256-GCM), nunca en SQLite, logs, `RunEvent` ni respuestas.
  - Al recibirlas entran en el redactor **antes de cualquier E/S posterior**. Los tokens de instalación se añaden al redactor en cuanto se emiten.
- **Modo de credencial (precedencia):**
  1. Un token en entorno o YAML (`CODENETIX__GitHub__Token`) gana siempre: modo `Token`, porque es una decisión explícita del operador.
  2. Si no lo hay y hay una app conectada, modo `App`. El token guardado en el Panel se ignora mientras la app esté conectada; el Panel lo dice.
  3. Si no, el token del Panel: modo `Token`.
  4. Si no hay nada: `None`, y la instancia sigue en `Diagnostic` por falta de credenciales de GitHub.
  
  El modo `action` (GitHub Actions) no cambia.
- **Tokens de instalación:**
  - **JWT RS256** firmado con la `pem`: `iat = ahora − 60 s`, `exp = ahora + 9 min`, `iss = AppId`. Se construye con `System.Security.Cryptography` y `RSA.ImportFromPem`, **sin paquetes nuevos**.
  - Correspondencia **dueño del repo → instalación** con `GET /app/installations` (JWT, paginado). Se cachea 5 minutos y se refresca al encontrar un dueño desconocido.
  - El token sale de `POST /app/installations/{id}/access_tokens` y se cachea hasta `expires_at − 5 min`. Hay un cerrojo por instalación, de modo que peticiones concurrentes piden **un solo** token.
  - **Si no hay ninguna instalación para ese dueño:** error claro en español, "La app de GitHub no tiene acceso a {owner}/{repo}: añádelo desde «Elegir repos»". No se toma una instalación al azar.
- **Integración sin romper lo existente:**
  - Un proveedor de credenciales interno del módulo GitHub, por ejemplo `GitHubCredentials.GetTokenAsync(owner, ct)`, sustituye a la lectura directa de `options.Value.Token` en `GitHubApiClient` y en `RepositoryWorkspace`, tanto al clonar como al hacer push con `x-access-token`.
  - Auditad **todas** las llamadas para saber qué dueño corresponde a cada una (`repos/{owner}/{repo}/…`, búsquedas, `/user`).
  - En modo `App`, la identidad (`GitHubIdentity`) es `<slug>[bot]` y no llama a `GET /user`.
  - El modo `Token` se comporta exactamente como hoy: todos los tests existentes siguen en verde.
- **API (`:5000`):**

  | Método y ruta | Acceso | Qué hace |
  |---|---|---|
  | `GET /api/github/connection` | `admin-token` | Devuelve el modo (`None`, `Token` o `App`), el origen del token (como en la 8.1), los datos públicos de la app (`slug`, cuenta, `htmlUrl`, `installUrl`) y las instalaciones (`id`, cuenta, tipo, si son todos los repos o una selección, y `manageUrl`). Nunca devuelve secretos. |
  | `POST /api/github/app/manifest` `{ organization?, origin }` | `admin-token` | Devuelve `{ postUrl, manifest, state }`. Si ya hay app conectada, `409`. La organización se valida con `^[A-Za-z0-9-]{1,39}$`. |
  | `GET /api/github/app/callback?code&state` | **Sin `admin-token`** (llega del navegador desde GitHub), protegida por el `state` | Intercambia, guarda, aplica en caliente y responde `302` a `{html_url}/installations/new`. Si hay error, `302` a `/?github=error&reason=<codigo>`, con códigos fijos y sin secretos. |
  | `GET /api/github/app/installed?installation_id&setup_action` | **Sin `admin-token`** | Solo verifica con JWT que la instalación es de esta app, refresca las cachés y reevalúa la salud, igual que la 8.1 (`Diagnostic` pasa a `Ready` sin reiniciar). Responde `302` a `/?github=connected`; si falla, `302` a `/?github=error&reason=…`. No acepta ningún dato que modifique estado. |
  | `DELETE /api/github/app` | `admin-token` | Olvida las credenciales locales y devuelve el `htmlUrl` de ajustes de la app, para que el usuario la borre en GitHub. |
  | `GET /api/github/repositories` | `admin-token` | Repos accesibles, con `fullName`, `owner`, `name`, `private`, `defaultBranch` y `htmlUrl`, ordenados por nombre y hasta 1000. En modo `App`, `GET /installation/repositories` por instalación; en modo `Token`, `GET /user/repos?affiliation=owner,collaborator,organization_member`. Ambos paginados. |
  | `GET /api/github/repositories/{owner}/{repo}/issues` | `admin-token` | Hasta 50 issues abiertas, **sin PRs**, ordenadas por última actualización: `number`, `title`, `htmlUrl`, etiquetas y `updatedAt`. `owner` y `repo` se validan con las mismas reglas que el resto del módulo. |

  La exención del `admin-token` afecta **solo** a esas dos rutas de *callback*.
- **Panel:**
  - **Configuración (y pantalla inicial en `Diagnostic`):** la sección GitHub muestra como acción principal **"Conectar con GitHub"**, con un campo opcional "en una organización". Al pulsar, el Panel pide el manifest y envía un formulario `POST` creado al vuelo hacia `postUrl`.
  - **Ya conectado:** muestra el nombre de la app, las cuentas instaladas, "Elegir repos" (enlace a `manageUrl` o `installUrl`) y "Desconectar".
  - **El token personal** queda en un desplegable, "Usar un token en su lugar (avanzado)", con el aviso de que se ignora mientras haya app.
  - **Al cargar con `?github=connected`:** mensaje de éxito; con `?github=error`, mensaje en español según el código. Después se limpia la URL.
  - **Lanzar trabajo:** con credenciales, la pestaña por defecto es **"Mis repos"**: selector de repo con búsqueda, lista de issues abiertas y botón **"Arreglar"** en cada una. Reutiliza el flujo de envío actual con la URL de la issue. Sigue existiendo la pestaña "Pegar enlace".
  - **Estados obligatorios:** cargando, sin repos ("La app no tiene repos: Elegir repos"), sin issues y error.
- **Contrato (AD-14):** OpenAPI exportado y `panel/src/api/generated.ts` regenerado con `npm run generate:api`.
- **Variables estándar del equipo** (ampliación pedida por el usuario, solo en `serve`; `action` no cambia):
  - `ANTHROPIC_API_KEY` equivale a `CODENETIX:Providers:Anthropic:ApiKey`; `OPENAI_API_KEY` a `CODENETIX:Providers:OpenAI:ApiKey`; `GH_TOKEN` y, si no, `GITHUB_TOKEN` a `CODENETIX:GitHub:Token`.
  - Son **solo un respaldo de último nivel**: `CODENETIX__*` de entorno / YAML > Panel (y app de GitHub conectada) > variable estándar. No bloquean ni sombrean lo del Panel: guardar una clave en el Panel o conectar la app gana (a diferencia de `CODENETIX__*`, que es de solo lectura). Un `GITHUB_TOKEN` olvidado en el PC nunca tapa la app.
  - Panel: origen nuevo `StandardVariable`, mostrado como "Detectada en tu equipo (ANTHROPIC_API_KEY)" con pista enmascarada; el campo sigue editable. En la conexión de GitHub: modo `Token` con ese origen si no hay app, y "Conectar con GitHub" sigue visible.
  - Valores con formato inválido (vacíos, espacios, fuera de 8–1024 ASCII imprimible) se ignoran como si no existieran. Los válidos entran en el redactor desde el arranque.
  - En Docker hay que pasarlas con `-e ANTHROPIC_API_KEY` (y las demás): el contenedor no ve las variables del PC.

**Ask First:**
- Activar webhooks de la app o el sondeo automático de los repos instalados (eso es otra historia).
- Una app pública o compartida entre instancias.

**Never:**
- Devolver, registrar o persistir en claro la `pem`, `client_secret`, `webhook_secret` o un token de instalación.
- Intercambiar un `code` sin un `state` válido de un solo uso.
- Seguir redirecciones con credenciales hacia otro host.
- Hacer merge (sigue prohibido por `GitSafetyGuard`).

## I/O & Edge-Case Matrix

| Escenario | Entrada / estado | Resultado |
|---|---|---|
| Conectar (cuenta personal) | Sin credenciales; `POST manifest {origin}` | `postUrl = https://github.com/settings/apps/new?state=…`; manifest válido |
| Conectar (organización) | `organization: "acme"` | `postUrl = https://github.com/organizations/acme/settings/apps/new?state=…` |
| Callback correcto | `code` y `state` válidos | Credenciales cifradas; `302` a `…/installations/new`; el `state` queda consumido |
| State reutilizado o caducado | Segundo uso, o más de 60 min | `302` a `/?github=error&reason=state`; no se llama a GitHub |
| GitHub rechaza el code | 404/422 en la conversión | `302` a `/?github=error&reason=exchange`; nada guardado |
| Instalación hecha | `installed?installation_id=…` de esta app | `302` a `/?github=connected`; `Diagnostic` pasa a `Ready` |
| Instalación ajena | `installation_id` que la app no ve | `302` a `/?github=error&reason=installation`; sin cambios |
| Token por entorno | `CODENETIX__GitHub__Token` y app conectada | Modo `Token`; el Panel indica que el entorno manda |
| Repo no instalado | Run sobre `otro/repo` sin instalación | Fallo claro "La app de GitHub no tiene acceso a otro/repo…" |
| Token a punto de caducar | `expires_at` dentro de 4 min | Se pide uno nuevo antes de usarlo |
| Concurrencia | 10 peticiones simultáneas, sin token en caché | Un solo `POST access_tokens` |
| Desconectar | `DELETE /api/github/app` | Modo `Token` o `None`; las credenciales se borran del almacén |

</frozen-after-approval>

## Verification

- `dotnet build` y `dotnet test` en verde: los tests existentes siguen intactos y hay tests nuevos de JWT, caché y renovación de tokens, correspondencia dueño→instalación, `state`, manifest, *callbacks*, precedencia, exención de `admin-token` limitada a dos rutas, listados y redacción de secretos. GitHub se simula con un `HttpMessageHandler` falso.
- `npm test` del Panel en verde, con tests del botón Conectar, el estado conectado, los mensajes `?github=` y el selector Mis repos (repos, issues y Arreglar).
- OpenAPI y cliente regenerados.
