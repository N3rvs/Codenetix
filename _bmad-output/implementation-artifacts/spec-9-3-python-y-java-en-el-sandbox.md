---
title: 'Historia 9.3: Python y Java en el Sandbox'
type: 'feature'
created: '2026-12-02'
status: 'done'
baseline_commit: 'ba4c1ec'
route: 'dispatch'
review_loop_iteration: 0
context:
  - '{project-root}/_bmad-output/planning-artifacts/architecture/architecture-Codenetix-2026-10-26/ARCHITECTURE-SPINE.md'
  - '{project-root}/_bmad-output/implementation-artifacts/spec-9-2-cualquier-proyecto-perfiles-de-prueba.md'
---

<frozen-after-approval reason="human-owned intent — do not modify unless human renegotiates">

## Intent

**Problem:** Con la 9.2, CodeNetix ya sabe **detectar** y **probar** proyectos Python y Java, porque el motor de perfiles, los lectores JUnit y la línea base por test son comunes. Pero la imagen del Sandbox no trae sus herramientas y el proxy no deja salir a sus registros. Hoy estos repos fallan con "la imagen del Sandbox aún no trae sus herramientas".

**Approach:** Meter en la **misma** imagen `codenetix-sandbox` las herramientas de Python y Java, abrir sus registros en la lista de hosts por perfil y conseguir que cada herramienta use el proxy y escriba sus cachés en `/tmp`, porque la raíz es de solo lectura. El objetivo es que un repo Python con pytest y uno Java con Maven o Gradle funcionen igual que uno Node.

## Boundaries & Constraints

**Always:**
- **Imagen (`docker/sandbox.Dockerfile`):** una sola imagen, sin variantes, para que la instalación siga siendo un `docker build`.
  - **Python:** Python 3.12 o superior, con `pip` y `venv`. Además `uv` (binario oficial, copiado de su imagen) y `poetry`, este último instalado aislado, por ejemplo con `uv tool` o `pipx` en una ruta de la imagen y no en `/tmp`.
  - **Java:** JDK 21 LTS (Eclipse Temurin, copiado de su imagen oficial), Maven 3.9 y Gradle 8 (binario, para repos sin wrapper).
  - Versiones fijadas en el Dockerfile; se comprueban con `--version` en el build, igual que Node.
  - Documentar en el README el tamaño aproximado resultante de la imagen.
- **Cachés y HOME en `/tmp`:** `PIP_CACHE_DIR`, `UV_CACHE_DIR`, `POETRY_CACHE_DIR`, el venv del perfil python, el repositorio local de Maven (`-Dmaven.repo.local` o `settings.xml`) y `GRADLE_USER_HOME`. Comprobar que el tamaño del tmpfs de `/tmp` del Sandbox es suficiente para un proyecto Java típico. Si no lo es, ampliarlo de forma configurable y documentarlo.
- **Proxy:**
  - Python (`pip`, `uv`, `poetry`) respeta `HTTPS_PROXY`. Comprobarlo.
  - La JVM **no** lee `HTTPS_PROXY`. Configurar `https.proxyHost` y `https.proxyPort` (y los equivalentes `http.`) a partir de la configuración actual del proxy, mediante `JAVA_TOOL_OPTIONS` o `MAVEN_OPTS` más `GRADLE_OPTS` o `gradle.properties` en `GRADLE_USER_HOME`. Debe valer para Maven, Gradle y la **descarga del Gradle Wrapper**.
  - Que no aparezcan en los registros avisos de `JAVA_TOOL_OPTIONS` que confundan el informe de pruebas; si salen, usar las variables específicas.
- **Red por perfil**, ampliando la de la 9.2:
  - `python`: `pypi.org` y `files.pythonhosted.org`.
  - `java`: `repo.maven.apache.org`, `repo1.maven.org`, `plugins.gradle.org`, `plugins-artifacts.gradle.org`, `services.gradle.org` y `downloads.gradle.org`, más los que hagan falta para la descarga del wrapper. Comprobar las redirecciones reales y documentar cada host añadido.
  - Se sigue pudiendo ampliar con `CODENETIX__Sandbox__ExtraAllowedHosts`, como en la 9.2.
- **Perfiles:** los comandos de la 9.2 se quedan como están salvo que no funcionen de verdad en la imagen. Si hay que cambiar alguno, documentar el motivo en la spec.
  - El mensaje "la imagen aún no trae sus herramientas" se mantiene para imágenes antiguas: se decide comprobando la herramienta dentro del contenedor, no por versión.
- **Corrección pendiente de la 9.2 (`node_modules` versionado):**
  - Si el repo **versiona** `node_modules` (`git ls-files` devuelve algo bajo esa carpeta), la exportación y la detección de cambios **no** lo excluyen.
  - Así la PR nunca muestra esos archivos como borrados.
  - Hace falta un test.
- **Prompts:** el Programador escribe los tests en el framework que el repo ya usa (pytest, JUnit 5…). Esto ya lo cubre la 9.2; solo hay que comprobarlo.

**Ask First:**
- Imágenes separadas por lenguaje, o descargar herramientas en tiempo de ejecución.
- Abrir hosts que no sean registros de paquetes.

**Never:**
- Ejecutar comandos del repo en el host.
- Cambiar el comportamiento de los repos .NET o Node existentes.
- Desactivar la verificación TLS o poner `trusted-host` para esquivar el proxy.

## I/O & Edge-Case Matrix

| Escenario | Repo | Resultado |
|---|---|---|
| Python con pip | `requirements.txt` + `tests/test_x.py` | venv en `/tmp`, pytest y JUnit leído; tests nuevos contados |
| Python con uv | `pyproject.toml` + `uv.lock` | `uv sync`, pytest y resultados |
| Python con poetry | `poetry.lock` | `poetry install`, pytest y resultados |
| Maven | `pom.xml` con JUnit 5 | Descarga desde Maven Central por el proxy; resultados de Surefire leídos |
| Gradle con wrapper | `gradlew` + `build.gradle.kts` | Descarga del wrapper y de las dependencias por el proxy; resultados leídos |
| Gradle sin wrapper | `build.gradle` | Usa el `gradle` de la imagen |
| Host no permitido | Dependencia de un repositorio privado | Falla con un mensaje que indica el host bloqueado y cómo ampliarlo (`ExtraAllowedHosts`) |
| Imagen antigua | Imagen sin Python | "la imagen aún no trae Python", igual que en la 9.2 |
| `node_modules` versionado | Repo con `node_modules/` en git | La PR no lo borra |

</frozen-after-approval>

## Verification

- `dotnet build` y `dotnet test` en verde, con tests de la configuración del proxy de Java, de los hosts por perfil y de `node_modules` versionado.
- Con Docker y la imagen reconstruida: pruebas de integración de un repo Python mínimo con pytest y de uno Java mínimo con Maven, **y** con Gradle Wrapper si da tiempo. Como descargan paquetes, van tras `CODENETIX_TEST_NETWORK=1`, igual que las existentes.
- `docker build -f docker/sandbox.Dockerfile -t codenetix-sandbox .` correcto, con el tamaño final anotado.

### Notas de implementación (2026-12-02)

- **Comandos de la 9.2:** solo cambia Gradle: `./gradlew`/`gradle` llevan ahora `--project-cache-dir /tmp/gradle-project`
  (revisión 9.3: la caché `.gradle/` del proyecto no debe quedar en `/workspace`). pip, uv, poetry y Maven, sin cambios;
  todos probados con `CODENETIX_TEST_NETWORK=1`.
- **Imagen:** una sola, ~2,57 GB en disco (~790 MB comprimidos; antes 1,51 GB). Imágenes base fijadas por `tag@sha256`.
  Python 3.12 de Ubuntu 24.04 (paquete `python3.12`), uv 0.10.5 (`ghcr.io/astral-sh/uv`, que es la oficial; el
  argumento `UV_IMAGE` permite usar `astral/uv` de Docker Hub con el mismo digest si ghcr.io no está accesible),
  poetry 2.2.1 (`uv tool` en `/opt/uv`), Temurin 21.0.12+8, Maven 3.9.15 y Gradle 8.14.6.
- **Proxy de Maven:** el transporte HTTP nativo de Maven 3.9 **no** lee `https.proxyHost` de `MAVEN_OPTS`, y su
  `settings.xml` no admite variables en `<port>`. Por eso la imagen tiene un punto de entrada
  (`docker/sandbox-entrypoint.sh`) que escribe `~/.m2/settings.xml` (en `/tmp`) con `CODENETIX_PROXY_HOST/PORT` si
  falta; el ejecutor de pruebas lo vuelve a llamar antes de los pasos `java`, así que un `settings.xml` borrado se
  regenera. Gradle sí respeta `GRADLE_OPTS` (wrapper y compilación).
- **Gradle Wrapper y GitHub:** `services.gradle.org/distributions/…` responde 307 a `github.com/…/releases/…` y GitHub
  302 a `release-assets.githubusercontent.com`. Como `github.com` admite `git push` con cualquier token, esos dos hosts
  no están en el perfil `java`: se abren con un permiso temporal por Ejecución solo si el commit base trae
  `gradle/wrapper/gradle-wrapper.properties` en `workdir`, y solo durante la instalación, compilación y pruebas del
  ejecutor (nunca en la sesión del Programador). Un wrapper generado en el Sandbox no puede descargar.
- **tmpfs de `/tmp`:** 2 GiB es suficiente; Maven + Gradle + wrapper del proyecto de prueba usan ~175 MB y Python con
  pip/uv/poetry ~60 MB. No se amplía (cuenta dentro de la memoria del contenedor).
- **Avisos de la JVM:** no se usa `JAVA_TOOL_OPTIONS` (escribe "Picked up…" en cada JVM); se comprueba que no aparece.
- **Host bloqueado:** el proxy anota el destino (CONNECT y HTTP plano) antes de responder 403, solo si es un
  `host:puerto` válido (normalizado a minúsculas; lo demás se descarta). El informe pide comprobar que es un registro
  legítimo antes de añadirlo a `CODENETIX__Sandbox__ExtraAllowedHosts`.
- **`node_modules` versionado:** se toman las rutas exactas versionadas del tar de `git archive` del `BaseSha`. La huella
  principal y el tar siguen excluyendo `node_modules`; esas rutas tienen huella propia y se añaden una a una al tar
  (las que ya no existen se saltan: el borrado llega a la PR). La instalación del perfil no puede tocarlas: se guardan
  en `/tmp` antes y se restauran después (`npm ci` vacía `node_modules`).
- **Salidas de Maven y Gradle:** `target/`, `build/` y `.gradle/` sin nada versionado no llegan a la PR (como `bin/obj`).
