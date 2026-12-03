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

<frozen-after-approval reason="human-owned intent â€” do not modify unless human renegotiates">

## Intent

**Problem:** Con la 9.2, CodeNetix ya sabe **detectar** y **probar** proyectos Python y Java, porque el motor de perfiles, los lectores JUnit y la lÃ­nea base por test son comunes. Pero la imagen del Sandbox no trae sus herramientas y el proxy no deja salir a sus registros. Hoy estos repos fallan con "la imagen del Sandbox aÃºn no trae sus herramientas".

**Approach:** Meter en la **misma** imagen `codenetix-sandbox` las herramientas de Python y Java, abrir sus registros en la lista de hosts por perfil y conseguir que cada herramienta use el proxy y escriba sus cachÃ©s en `/tmp`, porque la raÃ­z es de solo lectura. El objetivo es que un repo Python con pytest y uno Java con Maven o Gradle funcionen igual que uno Node.

## Boundaries & Constraints

**Always:**
- **Imagen (`docker/sandbox.Dockerfile`):** una sola imagen, sin variantes, para que la instalaciÃ³n siga siendo un `docker build`.
  - **Python:** Python 3.12 o superior, con `pip` y `venv`. AdemÃ¡s `uv` (binario oficial, copiado de su imagen) y `poetry`, este Ãºltimo instalado aislado, por ejemplo con `uv tool` o `pipx` en una ruta de la imagen y no en `/tmp`.
  - **Java:** JDK 21 LTS (Eclipse Temurin, copiado de su imagen oficial), Maven 3.9 y Gradle 8 (binario, para repos sin wrapper).
  - Versiones fijadas en el Dockerfile; se comprueban con `--version` en el build, igual que Node.
  - Documentar en el README el tamaÃ±o aproximado resultante de la imagen.
- **CachÃ©s y HOME en `/tmp`:** `PIP_CACHE_DIR`, `UV_CACHE_DIR`, `POETRY_CACHE_DIR`, el venv del perfil python, el repositorio local de Maven (`-Dmaven.repo.local` o `settings.xml`) y `GRADLE_USER_HOME`. Comprobar que el tamaÃ±o del tmpfs de `/tmp` del Sandbox es suficiente para un proyecto Java tÃ­pico. Si no lo es, ampliarlo de forma configurable y documentarlo.
- **Proxy:**
  - Python (`pip`, `uv`, `poetry`) respeta `HTTPS_PROXY`. Comprobarlo.
  - La JVM **no** lee `HTTPS_PROXY`. Configurar `https.proxyHost` y `https.proxyPort` (y los equivalentes `http.`) a partir de la configuraciÃ³n actual del proxy, mediante `JAVA_TOOL_OPTIONS` o `MAVEN_OPTS` mÃ¡s `GRADLE_OPTS` o `gradle.properties` en `GRADLE_USER_HOME`. Debe valer para Maven, Gradle y la **descarga del Gradle Wrapper**.
  - Que no aparezcan en los registros avisos de `JAVA_TOOL_OPTIONS` que confundan el informe de pruebas; si salen, usar las variables especÃ­ficas.
- **Red por perfil**, ampliando la de la 9.2:
  - `python`: `pypi.org` y `files.pythonhosted.org`.
  - `java`: `repo.maven.apache.org`, `repo1.maven.org`, `plugins.gradle.org`, `plugins-artifacts.gradle.org`, `services.gradle.org` y `downloads.gradle.org`, mÃ¡s los que hagan falta para la descarga del wrapper. Comprobar las redirecciones reales y documentar cada host aÃ±adido.
  - Se sigue pudiendo ampliar con `CODENETIX__Sandbox__ExtraAllowedHosts`, como en la 9.2.
- **Perfiles:** los comandos de la 9.2 se quedan como estÃ¡n salvo que no funcionen de verdad en la imagen. Si hay que cambiar alguno, documentar el motivo en la spec.
  - El mensaje "la imagen aÃºn no trae sus herramientas" se mantiene para imÃ¡genes antiguas: se decide comprobando la herramienta dentro del contenedor, no por versiÃ³n.
- **CorrecciÃ³n pendiente de la 9.2 (`node_modules` versionado):**
  - Si el repo **versiona** `node_modules` (`git ls-files` devuelve algo bajo esa carpeta), la exportaciÃ³n y la detecciÃ³n de cambios **no** lo excluyen.
  - AsÃ­ la PR nunca muestra esos archivos como borrados.
  - Hace falta un test.
- **Prompts:** el Programador escribe los tests en el framework que el repo ya usa (pytest, JUnit 5â€¦). Esto ya lo cubre la 9.2; solo hay que comprobarlo.

**Ask First:**
- ImÃ¡genes separadas por lenguaje, o descargar herramientas en tiempo de ejecuciÃ³n.
- Abrir hosts que no sean registros de paquetes.

**Never:**
- Ejecutar comandos del repo en el host.
- Cambiar el comportamiento de los repos .NET o Node existentes.
- Desactivar la verificaciÃ³n TLS o poner `trusted-host` para esquivar el proxy.

## I/O & Edge-Case Matrix

| Escenario | Repo | Resultado |
|---|---|---|
| Python con pip | `requirements.txt` + `tests/test_x.py` | venv en `/tmp`, pytest y JUnit leÃ­do; tests nuevos contados |
| Python con uv | `pyproject.toml` + `uv.lock` | `uv sync`, pytest y resultados |
| Python con poetry | `poetry.lock` | `poetry install`, pytest y resultados |
| Maven | `pom.xml` con JUnit 5 | Descarga desde Maven Central por el proxy; resultados de Surefire leÃ­dos |
| Gradle con wrapper | `gradlew` + `build.gradle.kts` | Descarga del wrapper y de las dependencias por el proxy; resultados leÃ­dos |
| Gradle sin wrapper | `build.gradle` | Usa el `gradle` de la imagen |
| Host no permitido | Dependencia de un repositorio privado | Falla con un mensaje que indica el host bloqueado y cÃ³mo ampliarlo (`ExtraAllowedHosts`) |
| Imagen antigua | Imagen sin Python | "la imagen aÃºn no trae Python", igual que en la 9.2 |
| `node_modules` versionado | Repo con `node_modules/` en git | La PR no lo borra |

</frozen-after-approval>

## Verification

- `dotnet build` y `dotnet test` en verde, con tests de la configuraciÃ³n del proxy de Java, de los hosts por perfil y de `node_modules` versionado.
- Con Docker y la imagen reconstruida: pruebas de integraciÃ³n de un repo Python mÃ­nimo con pytest y de uno Java mÃ­nimo con Maven, **y** con Gradle Wrapper si da tiempo. Como descargan paquetes, van tras `CODENETIX_TEST_NETWORK=1`, igual que las existentes.
- `docker build -f docker/sandbox.Dockerfile -t codenetix-sandbox .` correcto, con el tamaÃ±o final anotado.

### Notas de implementaciÃ³n (2026-12-02)

- **Comandos de la 9.2:** solo cambia Gradle: `./gradlew`/`gradle` llevan ahora `--project-cache-dir /tmp/gradle-project`
  (revisiÃ³n 9.3: la cachÃ© `.gradle/` del proyecto no debe quedar en `/workspace`). pip, uv, poetry y Maven, sin cambios;
  todos probados con `CODENETIX_TEST_NETWORK=1`.
- **Imagen:** una sola, ~2,57 GB en disco (~790 MB comprimidos; antes 1,51 GB). ImÃ¡genes base fijadas por `tag@sha256`.
  Python 3.12 de Ubuntu 24.04 (paquete `python3.12`), uv 0.10.5 (`ghcr.io/astral-sh/uv`, que es la oficial; el
  argumento `UV_IMAGE` permite usar `astral/uv` de Docker Hub con el mismo digest si ghcr.io no estÃ¡ accesible),
  poetry 2.2.1 (`uv tool` en `/opt/uv`), Temurin 21.0.12+8, Maven 3.9.15 y Gradle 8.14.6.
- **Proxy de Maven:** el transporte HTTP nativo de Maven 3.9 **no** lee `https.proxyHost` de `MAVEN_OPTS`, y su
  `settings.xml` no admite variables en `<port>`. Por eso la imagen tiene un punto de entrada
  (`docker/sandbox-entrypoint.sh`) que escribe `~/.m2/settings.xml` (en `/tmp`) con `CODENETIX_PROXY_HOST/PORT` si
  falta; el ejecutor de pruebas lo vuelve a llamar antes de los pasos `java`, asÃ­ que un `settings.xml` borrado se
  regenera. Gradle sÃ­ respeta `GRADLE_OPTS` (wrapper y compilaciÃ³n).
- **Gradle Wrapper y GitHub:** `services.gradle.org/distributions/â€¦` responde 307 a `github.com/â€¦/releases/â€¦` y GitHub
  302 a `release-assets.githubusercontent.com`. Como `github.com` admite `git push` con cualquier token, esos dos hosts
  no estÃ¡n en el perfil `java`: se abren con un permiso temporal por EjecuciÃ³n solo si el commit base trae
  `gradle/wrapper/gradle-wrapper.properties` en `workdir`, y solo durante la instalaciÃ³n, compilaciÃ³n y pruebas del
  ejecutor (nunca en la sesiÃ³n del Programador). Un wrapper generado en el Sandbox no puede descargar.
- **tmpfs de `/tmp`:** 2 GiB es suficiente; Maven + Gradle + wrapper del proyecto de prueba usan ~175 MB y Python con
  pip/uv/poetry ~60 MB. No se amplÃ­a (cuenta dentro de la memoria del contenedor).
- **Avisos de la JVM:** no se usa `JAVA_TOOL_OPTIONS` (escribe "Picked upâ€¦" en cada JVM); se comprueba que no aparece.
- **Host bloqueado:** el proxy anota el destino (CONNECT y HTTP plano) antes de responder 403, solo si es un
  `host:puerto` vÃ¡lido (normalizado a minÃºsculas; lo demÃ¡s se descarta). El informe pide comprobar que es un registro
  legÃ­timo antes de aÃ±adirlo a `CODENETIX__Sandbox__ExtraAllowedHosts`.
- **`node_modules` versionado:** se toman las rutas exactas versionadas del tar de `git archive` del `BaseSha`. La huella
  principal y el tar siguen excluyendo `node_modules`; esas rutas tienen huella propia y se aÃ±aden una a una al tar
  (las que ya no existen se saltan: el borrado llega a la PR). La instalaciÃ³n del perfil no puede tocarlas: se guardan
  en `/tmp` antes y se restauran despuÃ©s (`npm ci` vacÃ­a `node_modules`).
- **Salidas de Maven y Gradle:** `target/`, `build/` y `.gradle/` sin nada versionado no llegan a la PR (como `bin/obj`).
