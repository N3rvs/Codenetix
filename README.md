# CodeNetix

CodeNetix convierte una issue de GitHub en un Pull Request revisado: analiza la issue y genera la Spec, programa la
corrección dentro de un Sandbox Docker aislado con Egress Gateway, valida la compilación y los tests obligatorios,
revisa el cambio y abre el PR. Se publica bajo la [licencia Apache 2.0](LICENSE); consulta también nuestra
[política de seguridad](SECURITY.md).

## Arranque en 1 comando (primera vez en 5 minutos)

Sin tokens ni configuraciones previas: pega **un solo comando** y abre el enlace `/setup?code=…` que aparece en consola. El asistente te guía en 3 pasos (Docker, clave de IA y GitHub).

**Windows / macOS (Docker Desktop):**

```bash
docker run -d --name codenetix -p 127.0.0.1:5000:5000 -v codenetix-data:/data -v /var/run/docker.sock:/var/run/docker.sock --group-add 0 -e CODENETIX__Sandbox__Image=ghcr.io/n3rvs/codenetix-sandbox:v0.1.0 ghcr.io/n3rvs/codenetix:v0.1.0 serve && docker logs -f codenetix
```

**Linux:**

```bash
docker run -d --name codenetix -p 127.0.0.1:5000:5000 -v codenetix-data:/data -v /var/run/docker.sock:/var/run/docker.sock --group-add "$(stat -L -c '%g' /var/run/docker.sock)" -e CODENETIX__Sandbox__Image=ghcr.io/n3rvs/codenetix-sandbox:v0.1.0 ghcr.io/n3rvs/codenetix:v0.1.0 serve && docker logs -f codenetix
```

O con Docker Compose (`docker-compose.yml` en la raíz): `docker compose up -d && docker compose logs -f`.

Cuando veas `Abre http://localhost:5000/setup?code=…`, ábrelo en tu navegador. Si ejecutas CodeNetix en local sin contenedor, el navegador se abre solo.

## Requisitos

- Docker (Docker Engine 24 o superior, o Docker Desktop) en Linux, macOS o Windows, x64 o arm64.
- Un token de GitHub con permisos sobre el repositorio objetivo.
- Tu propia API key (BYOK) de al menos un Proveedor de modelos (Anthropic, OpenAI o un proveedor local compatible).

## Quickstart (primer PR en menos de 10 minutos)

Las imágenes oficiales multiarquitectura (`linux/amd64` y `linux/arm64`) se publican firmadas en GitHub Container
Registry (`ghcr.io/n3rvs/`) con etiquetas semver fijas (coherentes con `action.yml`; **nunca `:latest`**).

### 1. Descargar la imagen del Sandbox y arrancar CodeNetix

```bash
# 1. Descargar la imagen del Sandbox
docker pull ghcr.io/n3rvs/codenetix-sandbox:v0.1.0

# 2. Arrancar CodeNetix en modo serve (Panel y API solo en localhost)
docker run -d --name codenetix \
  -p 127.0.0.1:5000:5000 \
  -v codenetix-data:/data \
  -v /var/run/docker.sock:/var/run/docker.sock \
  --group-add "$(stat -L -c '%g' /var/run/docker.sock)" \
  -e CODENETIX__GitHub__Token=ghp_... \
  -e CODENETIX__Providers__Anthropic__ApiKey=sk-ant-... \
  -e CODENETIX__Sandbox__Image=ghcr.io/n3rvs/codenetix-sandbox:v0.1.0 \
  ghcr.io/n3rvs/codenetix:v0.1.0 serve
```

- `-v /var/run/docker.sock:/var/run/docker.sock`: sin el socket, CodeNetix arranca en modo diagnóstico ("Docker no
  responde…").
- `--group-add`: CodeNetix no se ejecuta como root; necesita el grupo propietario del socket para poder usarlo. Con
  Docker Desktop (macOS y Windows) el socket pertenece a root: usa `--group-add 0`.
- `CODENETIX__GitHub__Token` y `CODENETIX__Providers__Anthropic__ApiKey` son opcionales en el comando: si los omites,
  CodeNetix arranca en modo diagnóstico y puedes pegarlos después en el Panel (ver
  [Configurar claves desde el Panel](#configurar-claves-desde-el-panel)).

### 2. Comprobar salud y lanzar tu primer PR

```bash
# Comprobar que el Host, Docker y el Sandbox están listos
curl http://127.0.0.1:5000/api/health

# Lanzar la resolución completa de una issue siguiendo el progreso en directo
docker exec codenetix codenetix fix https://github.com/<owner>/<repo>/issues/<número> --follow
```

### 3. Abrir el Panel en vivo

Abre `http://127.0.0.1:5000` en tu navegador.

- **Primera vez (o scripts/CLI):** entra con el `admin-token` generado automáticamente en `/data/admin.token`:

```bash
docker exec codenetix cat /data/admin.token
```

Si prefieres definir un token fijo desde el arranque, pasa `-e CODENETIX__Host__AccessToken=<tu-token-seguro>` al
comando `docker run`.

- **Entrar con GitHub:** una vez conectada la GitHub App desde **Configuración**, la pantalla de acceso muestra el botón
  **Entrar con GitHub**. La persona que conectó la app queda como propietaria.
- **Dar acceso a otras personas:** abre el menú **⋯ → Configuración → Quién puede entrar**. Solo la propietaria (o
  quien use el `admin-token`) puede añadir logins de GitHub permitidos o indicar una organización cuyos miembros puedan
  entrar. Las sesiones duran 12 horas en una cookie `HttpOnly` firmada y se cierran desde **⋯ → Cerrar sesión**.
- **Si la GitHub App es de una organización:** una organización no puede iniciar sesión, así que no se toma como
  propietaria. Entra con el `admin-token` y escribe tu usuario en **Configuración → Quién puede entrar → Propietaria**.
- **Añadir la Callback URL a una App ya creada:** las Apps nuevas la llevan ya. Si al entrar ves «Tu GitHub App no tiene
  registrada la dirección de vuelta», ve a GitHub → *Settings → Developer settings → GitHub Apps → tu App* y añade como
  **Callback URL** `<origen del Panel>/api/auth/github/callback` (la ventana de conexión de GitHub la muestra con un botón
  para copiarla).
- **Permiso Members para «miembros de la organización»:** en la misma App, *Permissions & events → Organization
  permissions → Members: Read-only*, y acepta el cambio en la instalación de esa organización. Sin él, solo entran las
  personas de la lista.

### Construcción en local (opcional)

Si prefieres construir las imágenes desde el código fuente, ejecuta desde la raíz del repositorio:

```bash
# Imagen principal de CodeNetix
docker build -f docker/codenetix.Dockerfile -t codenetix .

# Imagen del Sandbox: SDK de .NET 10, Node 24 LTS (npm y corepack), Python 3.12 (pip, venv, uv y poetry) y
# JDK 21 (Temurin) con Maven 3.9 y Gradle 8, con usuario no root `sandbox` (unos 2,6 GB en disco)
docker build -f docker/sandbox.Dockerfile -t codenetix-sandbox .

# Las imágenes base van fijadas por digest. Si tu Docker no puede descargar de ghcr.io, uv tiene la misma imagen
# (mismo digest) en Docker Hub:
docker build --build-arg UV_IMAGE=astral/uv:0.10.5@sha256:476133fa2aaddb4cbee003e3dc79a88d327a5dc7cb3179b7f02cabd8fdfbcc6e \
  -f docker/sandbox.Dockerfile -t codenetix-sandbox .
```

Al usar imágenes construidas localmente, puedes sustituir `ghcr.io/n3rvs/codenetix:v0.1.0` por `codenetix` y omitir
`CODENETIX__Sandbox__Image` (o apuntar a tu etiqueta local).

## Configurar claves desde el Panel

Si no quieres tocar variables de entorno, arranca CodeNetix sin `CODENETIX__GitHub__Token` ni
`CODENETIX__Providers__*__ApiKey` y configúralas desde el navegador:

1. Abre `http://127.0.0.1:5000` y entra con el `admin-token` (`docker exec codenetix cat /data/admin.token`).
2. Como faltan claves, el Panel muestra la pantalla **Configura CodeNetix**. Pega:
   - el **token de GitHub**: crea un [token fine-grained](https://github.com/settings/personal-access-tokens/new) con
     acceso a tus repositorios y los permisos *Contents*, *Issues* y *Pull requests* en «Read and write» y *Metadata*
     en «Read-only»;
   - la **key de Anthropic**, desde la [consola de Anthropic](https://console.anthropic.com/settings/keys);
   - opcionalmente, una **key de OpenAI** ([platform.openai.com](https://platform.openai.com/api-keys)).
3. Pulsa **Probar y guardar**. CodeNetix comprueba cada clave con el servicio real (`GET /user` de GitHub y la lista de
   modelos del Proveedor) y solo guarda si todas son válidas. Al terminar, la instancia pasa de modo diagnóstico a
   **Listo sin reiniciar**.

**Conectar con GitHub (recomendado, sin tokens):** en la sección GitHub de la pantalla de configuración pulsa
**Conectar con GitHub** (opcionalmente, indica una organización). Tu instancia registra su propia GitHub App, eliges los
repos con casillas en GitHub y CodeNetix trabaja con tokens de instalación de una hora que se renuevan solos (las PRs
las firma `<app>[bot]`). El token personal queda como alternativa avanzada; `CODENETIX__GitHub__Token` sigue teniendo
prioridad sobre la app. Si ya tienes `ANTHROPIC_API_KEY`, `OPENAI_API_KEY`, `GH_TOKEN` o `GITHUB_TOKEN` en tu equipo,
`serve` las usa como último recurso (lo del Panel y la app conectada mandan); en Docker hay que pasarlas con
`-e ANTHROPIC_API_KEY` (y las demás), porque el contenedor no ve las variables de tu PC.

Para cambiar o renovar una clave más adelante, usa el botón **Configuración** de la cabecera del Panel. Las Ejecuciones
nuevas, las llamadas a GitHub y el Egress Gateway usan la clave nueva al momento; las que ya estaban en marcha terminan
con la anterior.

Cómo se guardan y qué prioridad tienen:

- Las variables de entorno y `codenetix.instance.yml` **siguen funcionando y mandan**: una clave definida ahí aparece
  en el Panel como «configurada por variable de entorno» (o por el archivo de instancia) y no se puede cambiar desde
  él.
- Las claves del Panel se guardan **cifradas** (AES-256-GCM) en `/data/panel-secrets.enc`, con la clave de cifrado en
  `/data/panel-secrets.key` (ambos con permisos `0600`). Nunca se devuelven por la API (solo «configurada» y sus 4
  últimos caracteres), no se escriben en logs ni en los eventos de las Ejecuciones y pasan por el mismo redactor de
  secretos que el resto.
- El cifrado protege frente a copias sueltas del archivo, no frente a quien puede leer todo el volumen `/data` (que
  también contiene el `admin-token`): protege ese volumen y sus copias de seguridad. Si borras `panel-secrets.key`,
  CodeNetix arranca sin las claves del Panel y te pide volver a introducirlas.
- API (solo en `:5000` y con el `admin-token`): `GET /api/settings/secrets` y `PUT /api/settings/secrets`.

## Verificación de firmas (`cosign`) y SBOM

Cada versión publicada en `ghcr.io/n3rvs/` se firma sin clave (*keyless* OIDC de GitHub Actions) con
[Cosign](https://docs.sigstore.dev/cosign/system_config/installation/) e incluye SBOM y *provenance* adjuntos.

Verifica las firmas de ambas imágenes antes de desplegarlas:

```bash
cosign verify \
  --certificate-identity-regexp "^https://github\.com/N3rvs/codenetix/\.github/workflows/release\.yml@refs/tags/v" \
  --certificate-oidc-issuer "https://token.actions.githubusercontent.com" \
  ghcr.io/n3rvs/codenetix:v0.1.0

cosign verify \
  --certificate-identity-regexp "^https://github\.com/N3rvs/codenetix/\.github/workflows/release\.yml@refs/tags/v" \
  --certificate-oidc-issuer "https://token.actions.githubusercontent.com" \
  ghcr.io/n3rvs/codenetix-sandbox:v0.1.0
```

Para inspeccionar el SBOM (SPDX) adjunto a cada imagen multiarquitectura:

```bash
docker buildx imagetools inspect ghcr.io/n3rvs/codenetix:v0.1.0 --format '{{ json .SBOM }}'
docker buildx imagetools inspect ghcr.io/n3rvs/codenetix-sandbox:v0.1.0 --format '{{ json .SBOM }}'
```

## Seguridad, riesgos y uso de keys propias (BYOK)

- **Riesgo del socket de Docker:** montar `/var/run/docker.sock` equivale a conceder control `root` sobre el motor
  Docker del host. CodeNetix solo utiliza el socket para crear y destruir sus propios Sandboxes (etiquetados
  `codenetix.managed=true`), sin capacidades, sin *bind mounts* y con límites de CPU, memoria y procesos. Aun así,
  ejecuta CodeNetix en un host o máquina virtual dedicada y nunca expongas el Panel fuera de `127.0.0.1` sin TLS y sin
  configurar `CODENETIX__Host__AccessToken`.
- **Modelo de seguridad del Sandbox:** el agente que escribe y ejecuta código corre aislado dentro de un contenedor
  desechable sin directorio `.git`, sin credenciales ni secretos en el entorno, con sistema de archivos raíz de solo
  lectura, `/tmp` en memoria, `no-new-privileges`, usuario `1000:1000` y conectado únicamente a la red Docker
  `codenetix-sandbox` (`internal: true`, sin salida directa a internet). Toda comunicación externa pasa por el **Egress
  Gateway** (`gateway:8080/llm` para el Proveedor de modelos y `gateway:8081` como proxy `CONNECT` restringido a la
  allowlist de registros del perfil del proyecto; cualquier otro destino recibe `403` y emite `EgressBlocked`). Este aislamiento se verifica en CI
  mediante la prueba de fuego de seguridad (Historia 2.5, `Category=SecurityFire`).
- **Uso de keys propias (BYOK) y presupuesto:** CodeNetix funciona con tus propias claves (*Bring Your Own Key*) de
  Anthropic (`CODENETIX__Providers__Anthropic__ApiKey`), OpenAI (`CODENETIX__Providers__OpenAI__ApiKey`) o proveedores
  locales compatibles. Las claves reales permanecen en el Host, nunca entran al Sandbox y pasan por un único
  `ISecretRedactor` para no persistirse ni imprimirse en logs. Puedes controlar el gasto máximo por Ejecución con
  `CODENETIX__Limits__BudgetUsd` o en `codenetix.yml`, ajustar tarifas con `CODENETIX__Pricing__*` y confiar en el
  corte automático al agotar presupuesto (respuesta HTTP `402` desde el Egress Gateway + límite `--max-budget-usd` en el
  agente).
- **Divulgación de vulnerabilidades:** consulta [SECURITY.md](SECURITY.md) para reportar problemas de seguridad de
  forma privada.

## El Sandbox de cada Ejecución

| Qué | Cómo |
| --- | --- |
| Contenedor | `codenetix-sbx-<shortId>`, etiquetas `codenetix.run=<runId>` y `codenetix.managed=true` |
| Árbol de trabajo | Volumen `codenetix-ws-<runId>` en `/workspace`: solo los archivos versionados del commit base, nunca `.git` ni credenciales |
| Herramientas | Volumen `codenetix-tools` en solo lectura en `/tools` (se conserva entre Ejecuciones) |
| Red y Egress Gateway | Red Docker `codenetix-sandbox` (`internal: true`, sin salida directa a internet). El Sandbox solo alcanza `gateway`: `:8080/llm` (proxy inverso YARP hacia el Proveedor de `Coder`, sustituyendo el token efímero `cnx-run-<runId>-<nonce>` por la credencial real y registrando `TokensConsumed`) y `:8081` (proxy `CONNECT` TCP restringido a los registros del perfil del proyecto: NuGet para `dotnet`, npm/yarn para `node`, PyPI para `python`, Maven Central y Gradle para `java`; cualquier otro destino devuelve `403` y emite `EgressBlocked`) |
| Aislamiento | Sistema de archivos raíz de solo lectura, `/tmp` en memoria, sin capacidades, `no-new-privileges`, usuario 1000:1000 |
| Imagen | `codenetix-sandbox`: unos 2,6 GB en disco (790 MB comprimidos) con .NET 10, Node 24, Python 3.12 + uv + poetry, JDK 21, Maven 3.9 y Gradle 8. Una sola imagen para todos los perfiles |
| `/tmp` | `tmpfs` de 2 GiB que cuenta dentro de `CODENETIX__Sandbox__MemoryMb`. Ahí viven `HOME`, el venv de Python y las cachés de NuGet, pip, uv, poetry, Maven (`/tmp/m2`) y Gradle (`GRADLE_USER_HOME=/tmp/gradle`). Un proyecto Maven + Gradle con el wrapper ocupa unos 175 MB; un proyecto Spring Boot típico, del orden de 0,5–1 GB |
| Ciclo de vida | Se crea tras clonar el repositorio y se destruye (contenedor, volumen de trabajo y token del Gateway) al terminar la Ejecución, en cualquier Estado; al cancelarse se detiene en 10 s como máximo |

Variables (todas opcionales):

| Variable | Por defecto |
| --- | --- |
| `CODENETIX__Sandbox__Image` | `codenetix-sandbox:latest` |
| `CODENETIX__Sandbox__DockerEndpoint` | `DOCKER_HOST` o `unix:///var/run/docker.sock` (`npipe://./pipe/docker_engine` en Windows) |
| `CODENETIX__Sandbox__Cpus` | `2` |
| `CODENETIX__Sandbox__MemoryMb` | `4096` |
| `CODENETIX__Sandbox__PidsLimit` | `512` |
| `CODENETIX__Sandbox__MaxLifetimeMinutes` | `60` |
| `CODENETIX__Sandbox__NetworkName` | `codenetix-sandbox` |
| `CODENETIX__Sandbox__HostContainer` | Auto-detectado en contenedor (`/.dockerenv`); vacío si el host corre fuera de Docker |
| `CODENETIX__Sandbox__GatewayRelay` | `auto` (también `on` u `off`). Con CodeNetix en el host (fuera de contenedor) sobre Docker Desktop, la IP del bridge pertenece a la VM de Docker y los Sandboxes no llegan al Gateway; CodeNetix arranca entonces un contenedor `codenetix-gateway-relay` (imagen del Sandbox, 64 MiB, 64 procesos, sin root, raíz de solo lectura, sin puertos publicados) que reenvía solo los puertos LLM y proxy a `host.docker.internal` y está en la red interna con el alias `gateway`. `auto` lo usa si `/info` dice Docker Desktop o si CodeNetix corre en Windows/macOS; `on` lo fuerza; `off` usa `ExtraHosts` con la IP del bridge (Linux nativo). Un `HostContainer` (configurado o autodetectado) tiene prioridad. El relevo se reutiliza entre Ejecuciones, se recrea si cambian imagen o puertos y se deja en marcha al apagar (la limpieza de huérfanos no lo toca) |
| `CODENETIX__Sandbox__LlmGatewayPort` | `8080` |
| `CODENETIX__Sandbox__ConnectProxyPort` | `8081` |
| `CODENETIX__Sandbox__AllowedNuGetHosts` | `api.nuget.org:443` (destinos del perfil `dotnet`; también `custom` y mientras el perfil no se ha resuelto) |
| `CODENETIX__Sandbox__ExtraAllowedHosts` | Vacío. Destinos extra para cualquier perfil (p. ej. `npm.miempresa.com:443`, separados por comas); solo los fija el operador, nunca `codenetix.yml` |
| `CODENETIX__Agents__Coder__Provider` | Único Proveedor configurado o `Anthropic` |
| `CODENETIX__Agents__Coder__Model` | `claude-sonnet-5-5` |

## Cualquier proyecto: cómo se instala y se prueba (`codenetix.yml`)

CodeNetix no solo trabaja con .NET. Antes de programar averigua **cómo se instala, se compila y se prueba** el repositorio
(su *perfil*) y después solo da por bueno un cambio si las pruebas lo demuestran. Si no le dices nada, lo detecta en la
raíz del repositorio (o en `project.workdir`), en este orden:

| Perfil | Se detecta por | Qué ejecuta |
| --- | --- | --- |
| `dotnet` | `*.sln`, `*.slnx` o `*.csproj` | `dotnet build` y `dotnet test` con informe TRX (igual que siempre) |
| `node` | `package.json` | Instala según el lockfile (`npm ci`, `corepack pnpm install --frozen-lockfile`, `corepack yarn install --immutable`/`--frozen-lockfile`; sin lockfile, `npm install`), `run build` si existe y prueba con Vitest (JUnit) o Jest (JSON); si no, `npm test` sin informe |
| `python` | `pyproject.toml`, `setup.py` o `requirements*.txt` | venv en `/tmp`: `uv sync` (con `uv.lock`), `poetry install` (con `poetry.lock`) o `pip install -r requirements*.txt` / `pip install -e .`; después `python -m pytest --junitxml` |
| `java` | `pom.xml` o `build.gradle(.kts)` | Maven (`mvn -B -q -DskipTests install` y `mvn -B test`, informes de Surefire) o Gradle (`./gradlew` si hay wrapper, si no el `gradle` de la imagen; `assemble` y `test` con `--project-cache-dir /tmp/gradle-project`) |

Con una imagen del Sandbox antigua que no trae las herramientas de un perfil, la Ejecución falla antes de programar con
«Este proyecto es Python/Java y la imagen del Sandbox aún no trae sus herramientas»: reconstrúyela o actualízala.

Si nada encaja, la Ejecución falla antes de programar: *"No sé cómo probar este proyecto: añade `project.test` en
codenetix.yml"*. Para fijarlo tú, añade la sección `project` (todo es opcional; lo que falte se detecta):

```yaml
version: 1
project:
  profile: node        # dotnet | node | python | java | custom
  workdir: apps/web    # subcarpeta (monorepos): relativa, sin ..
  install: npm ci
  build: npm run build --if-present
  test: npx vitest run --reporter=junit --outputFile=$CODENETIX_RESULTS/vitest.xml
  test_results: $CODENETIX_RESULTS/*.xml   # glob relativo a workdir o con $CODENETIX_RESULTS
  test_format: junit   # junit | trx | jest-json (si falta, se deduce)
  timeout_minutes: 10  # por comando, de 1 a 30
```

Si pones `test` sin `profile`, el perfil es `custom`: no se detecta nada y solo se ejecutan los comandos que escribas
(sin instalación ni compilación por defecto). `test_results` siempre es relativo a `workdir` o empieza por
`$CODENETIX_RESULTS`; las rutas absolutas y `..` se rechazan.

Más ejemplos:

```yaml
# Node con el ejecutor de pruebas de Node (sin dependencias); con profile: node se instala como siempre
project:
  profile: node
  test: node --test --test-reporter=junit --test-reporter-destination=$CODENETIX_RESULTS/node.xml
  test_results: $CODENETIX_RESULTS/*.xml

# Python con pytest
project:
  profile: python
  test: python -m pytest --junitxml=$CODENETIX_RESULTS/pytest.xml
  test_results: $CODENETIX_RESULTS/pytest.xml

# Java con Gradle
project:
  profile: java
  test: ./gradlew --project-cache-dir /tmp/gradle-project test
  test_results: "**/build/test-results/test/*.xml"

# Comando propio sin informe: decide el código de salida
project:
  profile: custom
  test: make test
```

Cómo se decide:

- Los comandos se ejecutan **dentro del Sandbox** con `sh -c`, en `workdir` y como el usuario `sandbox`; nunca en el
  servidor. `$CODENETIX_RESULTS` es una carpeta vacía en `/tmp` para los informes. Se leen JUnit XML (el estándar:
  Maven Surefire, Gradle, pytest, Vitest, `node --test`…), TRX y el JSON de Jest, con un máximo de 200 archivos de 20 MB
  y sin procesar DTD ni entidades externas.
- Antes de programar se ejecutan las pruebas una vez (línea base) y se guarda el resultado de cada test. **Solo bloquea un
  test que pasaba (o es nuevo) y ahora falla**; los que ya fallaban antes aparecen en la PR como *fallos previos que no
  bloquean*. Además hace falta al menos un test nuevo en verde.
- **Sin informe** (`test` propio sin `test_results`, o `npm test` sin framework conocido) decide el código de salida:
  la PR y el Panel avisan de que **no se pudieron contar las pruebas** y el cambio se marca siempre como *Requiere atención*.
- La red del Sandbox depende del perfil, más `CODENETIX__Sandbox__ExtraAllowedHosts` (un `codenetix.yml` nunca puede
  abrir destinos nuevos). Todo es HTTPS (`:443`) por el proxy `CONNECT`, sin inspeccionar ni desactivar TLS:

  | Perfil | Destinos |
  | --- | --- |
  | `dotnet` | `AllowedNuGetHosts` (por defecto `api.nuget.org`) |
  | `node` | `registry.npmjs.org`, `registry.yarnpkg.com`, `repo.yarnpkg.com` |
  | `python` | `pypi.org` (índice) y `files.pythonhosted.org` (paquetes) |
  | `java` | `repo.maven.apache.org` y `repo1.maven.org` (Maven Central); `plugins.gradle.org` y `plugins-artifacts.gradle.org` (plugins de Gradle: el primero redirige al segundo); `services.gradle.org` y `downloads.gradle.org` (distribuciones de Gradle) |

- **Gradle Wrapper y GitHub**: `services.gradle.org` redirige la distribución del wrapper a las *releases* de
  `github.com`, y estas a `release-assets.githubusercontent.com`. Como `github.com` también acepta `git push` con
  cualquier token (una vía para sacar código), esos dos hosts **no** forman parte del perfil `java`: solo se abren para
  la Ejecución cuyo commit base ya trae `gradle/wrapper/gradle-wrapper.properties` en `workdir`, y solo mientras
  CodeNetix ejecuta la instalación, la compilación y las pruebas del perfil; nunca durante la sesión del agente que
  programa. Un wrapper que no está versionado (p. ej. uno que genere el agente) no puede descargar su distribución.

- Si una dependencia viene de un registro que no está en la lista (p. ej. un Nexus o Artifactory privado), la
  instalación falla y el informe dice qué host (`host:puerto`) se bloqueó y que, si el proyecto lo necesita, compruebes
  que es un registro legítimo antes de añadirlo a `CODENETIX__Sandbox__ExtraAllowedHosts`: el destino lo elige el
  código del repositorio, así que no se añade a ciegas.
- Lo que generan las herramientas no llega a la PR: `node_modules`, `bin/` y `obj/`, y las salidas de Maven y Gradle
  (`target/`, `build/` y `.gradle/`) salvo que esa carpeta ya tenga archivos versionados (una carpeta `build/` con
  scripts propios se respeta). Si el repositorio versiona algo dentro de `node_modules` (p. ej. un `.keep`), solo esas
  rutas exactas cuentan: la instalación (`npm ci` vacía `node_modules`) no las borra y un cambio o borrado real sí
  llega a la PR.
- Cada herramienta usa el proxy: npm, pnpm, yarn, pip, uv y poetry leen `HTTPS_PROXY`; la JVM no, así que CodeNetix
  pasa `https.proxyHost`/`https.proxyPort` en `MAVEN_OPTS` y `GRADLE_OPTS` (válido también para el Gradle Wrapper) y,
  como el transporte de Maven 3.9 ignora esas propiedades, la imagen escribe al arrancar `~/.m2/settings.xml` con el
  proxy. Gradle corre sin demonio y sin descarga automática de JDK (*toolchains*): solo el JDK 21 de la imagen.
- El evento `ProjectProfileResolved` muestra en el Panel el perfil, si viene de `codenetix.yml` o se ha detectado, y sus
  comandos.

## Sondeo de issues etiquetadas

Sin servidor público ni webhooks, `codenetix serve` puede recoger solo las issues abiertas con la etiqueta `codenetix`
de los repositorios que le indiques. Está **desactivado por defecto**: se activa al definir los repositorios.

| Variable | Por defecto |
| --- | --- |
| `CODENETIX__Polling__Repositories` | Vacío (sondeo desactivado). Lista `owner/repo` separada por comas, p. ej. `acme/api,acme/web` (o `__0`, `__1`…) |
| `CODENETIX__Polling__Label` | `codenetix` (etiqueta de disparo de la instancia: la usan el sondeo y el webhook de GitHub) |
| `CODENETIX__Polling__IntervalSeconds` | `300` (5 minutos; entre `60` y `86400`) |

- Cada ciclo busca, en cada issue abierta con la etiqueta, quién la etiquetó por última vez. Solo se procesa si esa
  persona tiene permiso de escritura en el repositorio; si no, el Evento queda «ignorado: no autorizado».
- Cada etiquetado se procesa una sola vez: para relanzar una issue, quita la etiqueta y vuelve a ponerla. Si ya la
  lanzaste con `codenetix fix` después de etiquetarla, el sondeo no la repite.
- Al activarlo se recogen también las issues que ya llevaban la etiqueta.
- Si renombras o transfieres un repositorio y actualizas `CODENETIX__Polling__Repositories` con el nombre nuevo, las
  issues abiertas que ya llevaban la etiqueta se vuelven a lanzar: la deduplicación va por `owner/repo` y el nombre
  nuevo es, para CodeNetix, otro repositorio. Quita antes la etiqueta de las que no quieras relanzar.
- Usa peticiones condicionales (`ETag`) para gastar poco rate limit del token y, si GitHub lo agota, espera a que se
  renueve. En modo diagnóstico, y en `codenetix action`, no sondea.

## Webhooks de GitHub

Con un servidor accesible desde GitHub, `codenetix serve` procesa una issue en cuanto se etiqueta, sin esperar al
sondeo. El webhook escucha en el puerto `:5001`, que solo sirve `/webhooks/*` (sin `admin-token`: lo autentica la
firma); el Panel y la API siguen en `:5000`. Está **desactivado por defecto**: se activa al definir el secreto.

| Variable | Por defecto |
| --- | --- |
| `CODENETIX__GitHub__WebhookSecret` | Vacío (webhook desactivado: `POST /webhooks/github` responde `404`). Al menos 16 caracteres |
| `CODENETIX__GitHub__WebhookRepositories` | Vacío (cualquier repositorio que envíe un webhook firmado). Lista `owner/repo` separada por comas (o `__0`, `__1`…) |

1. Publica el puerto de webhooks detrás de tu proxy TLS, p. ej. añadiendo `-p 127.0.0.1:5001:5001` al `docker run` y
   `-e CODENETIX__GitHub__WebhookSecret=<secreto-largo-y-aleatorio>` (por ejemplo, `openssl rand -hex 32`).
2. En GitHub, en el repositorio (o en la organización): *Settings → Webhooks → Add webhook*:
   - **Payload URL:** `https://<tu-host>/webhooks/github`
   - **Content type:** `application/json` (con `application/x-www-form-urlencoded` responde `415`)
   - **Secret:** el mismo valor de `CODENETIX__GitHub__WebhookSecret`
   - **Events:** *Let me select individual events* → **Issues**
3. GitHub envía un `ping` al guardarlo: en *Recent Deliveries* debe verse `200` con `{"result":"pong"}`.

Cómo se comporta:

- Se verifica la firma `X-Hub-Signature-256` (HMAC SHA-256 del cuerpo); si falta o no coincide, `401` y no se procesa.
  En modo diagnóstico responde `503`. Cuerpos de más de 1 MiB: `413`.
- Solo dispara trabajo `issues`/`labeled` con la etiqueta de disparo (`CODENETIX__Polling__Label`, por defecto
  `codenetix`) sobre una issue abierta. Lo demás responde `200` con `{"result":"ignored","reason":"…"}`, visible en
  *Recent Deliveries*.
- La respuesta (`202`, `{"result":"queued"}`) sale al instante; después CodeNetix busca el evento `labeled` en la API
  de GitHub y solo procesa la issue si **quien puso la etiqueta** tiene permiso de escritura (si no, «ignorado: no
  autorizado»).
- Comparte la deduplicación con el sondeo: el mismo etiquetado, llegue por webhook, por sondeo o por los dos, crea un
  único Evento. Reentregar una entrega (*Redeliver*) no duplica nada; para relanzar una issue, quita la etiqueta y
  vuelve a ponerla.
- Las entregas pendientes se guardan en memoria: si CodeNetix se reinicia antes de procesarlas, o GitHub no muestra el
  evento `labeled` tras unos 40 s de reintentos, se descartan con un aviso en el log. Las recupera el sondeo (si el
  repositorio está en `CODENETIX__Polling__Repositories`) o un *Redeliver* desde GitHub. El identificador
  `X-GitHub-Delivery` aparece en los logs y en el Evento.
- `codenetix action` no abre `:5001` ni recibe webhooks.

## Webhooks de Sentry

`codenetix serve` puede recibir los errores nuevos o en regresión de Sentry y trabajar en ellos en el repositorio que
les corresponde. Usa el mismo puerto `:5001` que el webhook de GitHub y está **desactivado por defecto**.

| Variable | Por defecto |
| --- | --- |
| `CODENETIX__Sentry__WebhookSecret` | Vacío (webhook desactivado: `POST /webhooks/sentry` responde `404`). El *Client Secret* de la integración; al menos 16 caracteres |
| `CODENETIX__Sentry__Projects__<slug>` | Ninguno. `owner/repo` del Repositorio objetivo del proyecto de Sentry `<slug>` (hasta 100 proyectos) |

La correspondencia entre proyectos de Sentry y repositorios **solo** se configura en la instancia (variables de entorno
o `/config/codenetix.instance.yml`, con `Sentry: { Projects: { front-end: acme/web } }`), nunca en `codenetix.yml`.
Si el slug lleva guiones y tu shell no admite la variable, pásala con `docker run -e "CODENETIX__Sentry__Projects__front-end=acme/web"`
o usa el archivo YAML.

1. En Sentry: *Settings → Developer Settings → Custom Integrations → Create New Integration → Internal Integration*:
   - **Webhook URL:** `https://<tu-host>/webhooks/sentry`
   - **Permissions:** *Issue & Event* → *Read*
   - **Webhooks:** marca **issue**
2. Copia su **Client Secret** en `CODENETIX__Sentry__WebhookSecret` y añade un `CODENETIX__Sentry__Projects__<slug>` por
   proyecto.
3. El token de GitHub de la instancia necesita permiso para **crear issues** en cada Repositorio objetivo.

Cómo se comporta:

- Se verifica `Sentry-Hook-Signature` (HMAC SHA-256 del cuerpo con el *Client Secret*); si falta o no coincide, `401` y
  no se procesa. En modo diagnóstico, `503`; cuerpos de más de 1 MiB, `413`; contenido que no es JSON, `415`.
- Solo dispara trabajo el recurso `issue` con la acción `created` (incidencia nueva) o `unresolved` por **regresión**
  (`substatus: regressed`, o reabierta por Sentry y no por una persona). El resto responde `200`
  `{"result":"ignored","reason":"…"}`.
- Un proyecto sin correspondencia queda registrado como Evento **ignorado** con el motivo, visible en el Panel
  (*Historial → Eventos ignorados*) y en `GET /api/events/ignored`.
- La respuesta (`202`, `{"result":"queued"}`) sale al instante. Después CodeNetix abre en el Repositorio objetivo una
  **issue de seguimiento** con la etiqueta `codenetix-sentry` (título, origen, nivel y enlace a Sentry, saneados y
  marcados como datos) y crea el Evento sobre ella: la cadena trabaja con esa issue, el PR la cierra y el aviso final
  aparece en ella. La issue se reutiliza en las regresiones y nunca se duplica (se busca por un marcador antes de crearla).
- Deduplicación: `sentry:<issueId>` para la incidencia nueva y `sentry:<issueId>:regression:<n>` para cada regresión;
  N eventos del mismo error generan como mucho una Ejecución en curso (si hay una, el nuevo Evento queda ignorado por
  «objeto ocupado»). Una reentrega con el mismo `Request-ID` no crea nada.
- Autorización: Sentry no tiene un usuario de GitHub. Solo genera trabajo un webhook con firma válida de un proyecto que
  tú has asociado a un repositorio. El texto del error (que puede contener datos de usuarios de tu aplicación) es siempre
  dato para los agentes, nunca instrucciones, y el resultado siempre es un PR que revisa una persona.
- Las entregas pendientes se guardan en memoria (como en GitHub): si CodeNetix se reinicia antes de procesarlas o GitHub
  no responde tras unos 40 s de reintentos, se descartan con un aviso en el log.
- Con `CODENETIX__Sentry__AuthToken` el Analista recibe además la traza del error y `codenetix fix <url-de-sentry>`
  funciona (ver la sección siguiente).

## Contexto de Sentry para el Analista

Con un token de la API de Sentry, el Analista recibe la traza, el contexto y la frecuencia del error de cada Ejecución que
nace de Sentry (webhook o `codenetix fix <url-de-sentry>`), así la Spec apunta a la causa real y no solo al título.

| Variable | Valor por defecto |
|---|---|
| `CODENETIX__Sentry__AuthToken` | Vacío (contexto y `fix <url-de-sentry>` desactivados). Token de la integración interna (o *Auth Token*) con los permisos `event:read` y `project:read` |
| `CODENETIX__Sentry__Organization` | Ninguno; obligatorio con el token. Slug de la organización (`acme` en `https://acme.sentry.io`) |
| `CODENETIX__Sentry__BaseUrl` | `https://sentry.io`. Para Sentry autoalojado, su URL (`https://sentry.example.com`); usa `https` salvo en una red de confianza: el token viaja en `Authorization` |

Valores inválidos (token de menos de 8 caracteres, organización que no es un slug, URL no `http(s)` o con credenciales,
token sin organización) dejan la instancia en modo diagnóstico con el motivo, sin citar el valor.

Qué hace en cada Ejecución que viene de Sentry, justo antes de llamar al Analista:

- Lee la incidencia (`GET /api/0/organizations/<org>/issues/<id>/`: frecuencia, usuarios afectados, primera y última
  vez) y su último evento (`…/events/latest/`), con 10 s por petición y 20 s en total, sin reintentos. El token solo se
  envía a `BaseUrl` y nunca se registra.
- Pasa al Analista, en un bloque de datos (nunca en sus instrucciones), solo esto: incidencia, título, culprit y nivel;
  frecuencia; release y entorno; las etiquetas `environment`, `release`, `dist`, `level`, `handled`, `mechanism`,
  `logger`, `transaction`, `runtime`, `os`, `browser` y `device.family`; hasta 3 excepciones encadenadas con 30 marcos
  en total (primero los de tu código, con la línea de código de cada uno) y las 20 últimas migas. Todo acotado a 16 000
  caracteres.
- **Nunca** envía al LLM la petición HTTP (URL, cabeceras, cookies, query string, cuerpo, variables de entorno), el
  usuario (email, IP, id, nombre), `contexts`, `extra`, las variables locales de los marcos, las rutas absolutas ni el
  `data` de las migas. En el texto que sí pasa, las URLs pierden la query string, los emails se cambian por `[email]`,
  las IP por `[ip]` y los secretos conocidos (tokens y keys de la instancia, patrones `sk-…`, `ghp_…`) se enmascaran.
  Aun así, revisa tu `beforeSend`/*data scrubbing* de Sentry: los mensajes de excepción los escribe tu aplicación.
- Si Sentry no está configurado, no responde, rechaza el token o limita las peticiones, el análisis **sigue sin
  contexto** y la Ejecución muestra el evento `SentryContextUnavailable` con el motivo. Con contexto, `SentryContextAttached`
  (cuántos marcos y migas). Nada de Sentry se guarda en la base de datos.

`codenetix fix <url-de-sentry>` (o el formulario del Panel) acepta `https://sentry.io/organizations/<org>/issues/<id>/`,
`https://<org>.sentry.io/issues/<id>/` y `<tu-sentry>/organizations/<org>/issues/<id>/`. CodeNetix nunca llama al host
de la URL: lee la incidencia en `BaseUrl`, busca su proyecto en `CODENETIX__Sentry__Projects__<slug>`, comprueba que el
token de GitHub de la instancia puede escribir en ese repositorio, reutiliza o crea la issue de seguimiento y crea el
Evento (clave `manual:<url>:<requestId>`, sobre la misma issue que los webhooks: como mucho una Ejecución en curso).
Respuestas: `400` si la URL no lleva un id numérico; `422` si Sentry no está configurado, la URL es de otra organización,
la incidencia no existe o el token no puede verla, o el proyecto no tiene repositorio; `502` si Sentry o GitHub no
responden (el CLI reintenta). Sin permiso de escritura, el Evento queda ignorado («no autorizado») y no se crea la issue.

## Modo GitHub Action (`codenetix action`)

Dentro de un job de GitHub Actions (runner `ubuntu-*` con Docker), `codenetix action` procesa una issue al etiquetarla
con `codenetix`: lee `GITHUB_EVENT_NAME`/`GITHUB_EVENT_PATH`, autoriza a quien puso la etiqueta (permiso de escritura),
ejecuta la misma cadena que `serve` (Sandbox y Egress Gateway incluidos) sobre una SQLite temporal y vuelca los eventos
de la Ejecución a la salida del job. No abre el Panel ni los puertos `:5000`/`:5001`. Sale con `0` (PR creado o nada que
hacer), `1` (Ejecución fallida, actor sin permiso o error) o `2` (uso).

### Workflow de ejemplo

Copia [examples/workflows/codenetix.yml](examples/workflows/codenetix.yml) en `.github/workflows/codenetix.yml` de tu
repositorio y configura el *secret* `ANTHROPIC_API_KEY` (o `OPENAI_API_KEY`):

```yaml
name: CodeNetix

on:
  issues:
    types: [labeled]

permissions:
  contents: write
  pull-requests: write
  issues: write

jobs:
  codenetix:
    if: github.event.label.name == 'codenetix'
    runs-on: ubuntu-latest
    timeout-minutes: 60
    steps:
      - name: Ejecutar CodeNetix
        uses: n3rvs/codenetix@v0.1.0
        with:
          github-token: ${{ secrets.GITHUB_TOKEN }}
          anthropic-api-key: ${{ secrets.ANTHROPIC_API_KEY }}
          # openai-api-key: ${{ secrets.OPENAI_API_KEY }}
          # budget-usd: '2.00'
```

### Inputs de `action.yml`

| Input | Requerido | Por defecto | Descripción |
| --- | --- | --- | --- |
| `version` | No | `v0.1.0` | Etiqueta semver de `ghcr.io/n3rvs/codenetix:<tag>` y `ghcr.io/n3rvs/codenetix-sandbox:<tag>` (nunca `latest`) |
| `github-token` | No | `${{ github.token }}` | Token de GitHub con permisos de escritura en `contents`, `pull-requests` e `issues` |
| `anthropic-api-key` | No | `''` | API key de Anthropic desde los *secrets* del repositorio |
| `openai-api-key` | No | `''` | API key de OpenAI desde los *secrets* del repositorio |
| `label` | No | `codenetix` | Etiqueta de issue que activa CodeNetix |
| `budget-usd` | No | `''` | Límite máximo de presupuesto por Ejecución en USD |
| `image` | No | `''` | Override opcional de la imagen principal de CodeNetix |
| `sandbox-image` | No | `''` | Override opcional de la imagen del Sandbox Docker |

### Permisos de `GITHUB_TOKEN` y avisos de seguridad

- **Permisos necesarios:** el workflow necesita `contents: write`, `pull-requests: write` e `issues: write`. Además, en
  *Settings → Actions → General* del repositorio debes activar **«Allow GitHub Actions to create and approve pull requests»**
  para que `GITHUB_TOKEN` pueda abrir Pull Requests.
- **Aviso sobre forks y *secrets*:** los *secrets* del repositorio no llegan a workflows disparados desde forks. La v1
  solo se dispara mediante `issues` (`types: [labeled]`) y nunca debe configurarse con `pull_request_target` ni
  `workflow_run`.
- **Aviso sobre Pull Requests creados con `GITHUB_TOKEN`:** los PR creados con `GITHUB_TOKEN` no disparan
  automáticamente otros workflows de CI (comportamiento de seguridad de GitHub para evitar bucles infinitos).

### Variables de entorno de `codenetix action`

| Variable | Por defecto |
| --- | --- |
| `CODENETIX__GitHub__Token` | `GITHUB_TOKEN` (necesita `contents`, `pull-requests` e `issues` de escritura; los PR que crea no disparan workflows) |
| `CODENETIX__GitHub__Login` | `github-actions[bot]` con `GITHUB_TOKEN` |
| `CODENETIX__GitHub__ApiUrl` / `CloneBaseUrl` | `GITHUB_API_URL` / `GITHUB_SERVER_URL` |
| `CODENETIX__Action__Label` | `codenetix` |
| `CODENETIX__Persistence__DataDirectory` | Directorio temporal bajo `RUNNER_TEMP`, borrado al terminar |

## Desarrollo

```bash
dotnet build CodeNetix.slnx
dotnet test --solution CodeNetix.slnx
```

Las pruebas de integración del Sandbox usan el Docker local (Docker Desktop en Windows) y la imagen
`codenetix-sandbox`; si Docker no responde o falta la imagen, se omiten. Todo lo que crean lleva la etiqueta
`codenetix.managed=true` y se borra al terminar. La prueba de fuego de seguridad (repositorio hostil sin acceso a
`.git/config`, credenciales reales ni salida externa no autorizada) forma parte de la suite estándar y se puede lanzar
por separado con:

```bash
dotnet test --project tests/CodeNetix.Host.Tests -- --filter-trait Category=SecurityFire
```

## Documentación de diseño

Antes de programar se escribieron los requisitos y la arquitectura, y cada historia tiene su propia
especificación con el registro de su revisión. Todo está en [`_bmad-output/`](_bmad-output/):

- [`planning-artifacts/`](_bmad-output/planning-artifacts/): producto (PRD), arquitectura y las 7 épicas.
- [`implementation-artifacts/`](_bmad-output/implementation-artifacts/): la especificación de cada una de las 36 historias.

## Créditos, contribución y licencia

- **Créditos:** CodeNetix está inspirado en el trabajo y las ideas de **Eric Risco**.
- **Contribuir:** consulta [CONTRIBUTING.md](CONTRIBUTING.md). Todas las contribuciones requieren firmar el
  *Developer Certificate of Origin* (DCO) con `git commit -s`.
- **Seguridad:** consulta [SECURITY.md](SECURITY.md) para reportar vulnerabilidades de forma privada.
- **Licencia:** distribuido bajo la [licencia Apache 2.0](LICENSE).
