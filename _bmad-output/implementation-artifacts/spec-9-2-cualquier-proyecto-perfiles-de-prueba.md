---
title: 'Historia 9.2: Cualquier proyecto — perfiles de instalación y pruebas'
type: 'feature'
created: '2026-12-02'
status: 'done'
baseline_commit: '69ed7ff'
route: 'dispatch'
review_loop_iteration: 0
context:
  - '{project-root}/_bmad-output/planning-artifacts/architecture/architecture-Codenetix-2026-10-26/ARCHITECTURE-SPINE.md'
---

<frozen-after-approval reason="human-owned intent — do not modify unless human renegotiates">

## Intent

**Problem:** CodeNetix solo sabe validar proyectos .NET.
- `DotnetTestRunner` siempre ejecuta `dotnet build` y `dotnet test` y solo lee TRX.
- El Sandbox solo deja salir hacia NuGet.
- Un test que **ya fallaba antes** bloquea la ejecución como si lo hubiera roto la IA.

Por eso un repo TypeScript, Python o Java no se puede usar, y uno .NET con tests rotos previos tampoco. El agente que programa (Claude Code) ya trabaja en cualquier lenguaje: lo atado a .NET es **cómo se instala, se prueba y se leen los resultados**.

**Approach:** Introducir **perfiles de proyecto**.
- Cada repo declara en `codenetix.yml` cómo se instala, compila y prueba; si no lo declara, CodeNetix **lo detecta**.
- Los resultados se leen en el formato estándar del sector (**JUnit XML**), además de TRX (.NET) y el JSON de Jest.
- La línea base guarda **el resultado de cada test**, y solo bloquea un test que pasaba y ahora falla, o un test nuevo que falla.
- Esta historia deja funcionando **.NET** (igual que hoy) y **Node/TypeScript**, porque la imagen actual ya trae Node 24, y abre la salida al registro de npm.
- Python y Java (imágenes y registros) son la historia 9.3. El motor de esta historia ya debe servirles sin cambios.

## Boundaries & Constraints

**Always:**
- **Configuración (`codenetix.yml`, `schemas/codenetix.v1.json`):** sección opcional `project`. Todos los campos son opcionales:

  ```yaml
  project:
    profile: node        # dotnet | node | python | java | custom; si falta, se detecta
    workdir: .           # subcarpeta (monorepos); relativa, sin '..', dentro del repo
    install: npm ci
    build: npm run build --if-present
    test: npx vitest run --reporter=junit --outputFile=$CODENETIX_RESULTS/vitest.xml
    test_results: $CODENETIX_RESULTS/*.xml   # glob, relativo a workdir o con $CODENETIX_RESULTS
    test_format: junit   # junit | trx | jest-json; si falta, se deduce del perfil o del contenido
    timeout_minutes: 10  # por comando, de 1 a 30
  ```

  - Los comandos van dentro del Sandbox con `sh -c`, en `workdir` y con el usuario `sandbox`. **Nunca se ejecutan en el host.** Ya hoy los tests del repo ejecutan código del repo dentro del Sandbox, así que el nivel de confianza no cambia.
  - `$CODENETIX_RESULTS` es una carpeta vacía en `/tmp`, creada antes de cada ejecución de pruebas.
  - Si el perfil es `custom`, `test` es obligatorio.
  - Un valor que no valida contra el esquema hace fallar la ejecución con un mensaje claro, sin ejecutar nada.
- **Detección (sin `project.profile`),** en este orden y sobre `workdir`:
  1. **dotnet:** `*.sln`, `*.slnx` o `*.csproj`. Comportamiento **idéntico al actual**: mismos comandos y TRX. Ningún test existente debe cambiar.
  2. **node:** `package.json`.
     - Gestor según el lockfile:
       - `pnpm-lock.yaml`: `corepack pnpm install --frozen-lockfile`.
       - `yarn.lock`: `corepack yarn install --immutable`, o `--frozen-lockfile` en yarn 1.
       - `package-lock.json`: `npm ci`.
       - Sin lockfile: `npm install`.
     - Build: `<gestor> run build --if-present`, o equivalente.
     - Test según `devDependencies`/`dependencies`:
       - `vitest`: `vitest run --reporter=junit --outputFile=$CODENETIX_RESULTS/vitest.xml`.
       - `jest`: `jest --ci --json --outputFile=$CODENETIX_RESULTS/jest.json`, formato `jest-json`.
       - Otro caso: si `scripts.test` existe y no es el valor por defecto de `npm init`, `<gestor> test` **sin informe**. Ver "Sin informe" más abajo.
  3. **python:** `pyproject.toml`, `setup.py` o `requirements*.txt`.
     - Instalación en un venv de `/tmp`:
       - `uv.lock`: `uv sync`.
       - `poetry.lock`: `poetry install`.
       - Otro caso: `pip install -r` de cada `requirements*.txt` y `pip install -e .` si hay `pyproject.toml` o `setup.py`. Después `pip install pytest` si no está.
     - Test: `python -m pytest --junitxml=$CODENETIX_RESULTS/pytest.xml`.
  4. **java:** `pom.xml` o `build.gradle(.kts)`.
     - Maven: `mvn -B -q -DskipTests install` y `mvn -B test`, con resultados en `**/target/surefire-reports/*.xml`.
     - Gradle: `./gradlew` si existe el wrapper (si no, `gradle`), con `assemble` y `test` y resultados en `**/build/test-results/test/*.xml`.
  5. **Nada detectado y sin `project.test`:** la ejecución falla **antes de programar**, con el motivo en español "No sé cómo probar este proyecto: añade `project.test` en codenetix.yml (ver documentación)".
  
  Si un perfil necesita una herramienta que la imagen no trae, como Python o Java en esta historia, la ejecución falla con "Este proyecto es Python/Java y la imagen del Sandbox aún no trae sus herramientas", no con un error críptico.
- **Lectores de resultados (en `CodeNetix.Sandbox`, puros y con tests):**
  - **TRX:** el actual.
  - **JUnit XML:** raíz `testsuites` o `testsuite`, anidados. `testcase` con `failure` o `error` falla; con `skipped`, se omite. Las variantes de Maven Surefire, Gradle, pytest y Vitest deben leerse. El nombre canónico es `classname.name`.
  - **Jest JSON:** `testResults[].assertionResults[]`, con `fullName` o `ancestorTitles` y `title`, y estado `passed`, `failed`, `pending` o `skipped`.
  - **Límites:** XML con `DtdProcessing.Prohibit`, sin resolver entidades externas, a lo sumo 20 MB por archivo y 200 archivos. Si se superan, error controlado.
- **Línea base y criterio de aprobado:**
  - `TestBaseline` guarda el resultado de cada test: pasaba, fallaba u omitido.
  - `TestReport` añade `PreexistingFailures`: tests que ya fallaban en la línea base y siguen fallando. **No bloquean.**
  - `Passed` = compila **y** ningún test que pasaba (o era nuevo) falla **y** hay al menos un test nuevo. Un test que fallaba y ahora pasa cuenta como mejora.
  - Si la línea base no se puede obtener porque el proyecto no compila antes del cambio, se registra y el criterio sigue igual que hoy.
- **Sin informe** (perfil detectado o comando propio sin `test_results`): se decide por el código de salida. Si es 0, `Passed` (sin "tests nuevos" medibles). Si es distinto de 0, falla.
  - La PR y el Panel dicen que **no se pudieron contar las pruebas**, y el `Decider` lo trata como evidencia débil: nunca auto-merge, que de todos modos hoy no existe.
- **Salida de red (Sandbox):** la lista de destinos permitidos del proxy CONNECT pasa a ser **por perfil**.
  - `dotnet`: los hosts de NuGet actuales.
  - `node`: `registry.npmjs.org`, `registry.yarnpkg.com` y `repo.yarnpkg.com`.
  - Comprobad que npm, pnpm y yarn respetan `HTTPS_PROXY` en el Sandbox.
  - Se puede ampliar con `CODENETIX__Sandbox__ExtraAllowedHosts`, para registros privados. Lo configura el operador, **nunca el repo**.
  - El nombre `AllowedNuGetHosts` sigue funcionando por compatibilidad.
- **Programador (`CoderPrompt`):** recibe el perfil y los comandos de instalación y prueba resueltos, con la instrucción de escribir los tests nuevos en el framework que el repo ya usa.
- **Visibilidad:**
  - Un `RunEvent` nuevo, `ProjectProfileResolved`, con el perfil, su origen (`config` o `detected`) y los comandos, sin secretos. El Panel lo muestra en la lista de eventos.
  - El cuerpo de la PR incluye el perfil, el comando de pruebas, los totales, los tests nuevos y las **fallas previas que no bloquean**.
- **Contrato:** si cambia la API, se regeneran el OpenAPI y `panel/src/api/generated.ts`.

**Ask First:**
- Permitir que `codenetix.yml` (del repo) amplíe los destinos de red.
- Ejecutar comandos fuera del Sandbox.

**Never:**
- Ejecutar un comando del repo en el host.
- Cambiar el comportamiento de los repos .NET existentes.
- Bloquear una ejecución por tests que ya fallaban antes del cambio.

## I/O & Edge-Case Matrix

| Escenario | Repo | Resultado |
|---|---|---|
| .NET sin config | `X.slnx` | Igual que hoy (tests existentes en verde) |
| Node con Vitest | `package.json` + `package-lock.json` + vitest | `npm ci`, `vitest run` en JUnit; tests nuevos contados |
| Node con Jest | jest en devDependencies | `jest --json`; leído como `jest-json` |
| pnpm | `pnpm-lock.yaml` | `corepack pnpm install --frozen-lockfile` |
| Comando propio | `project.test: make test`, sin `test_results` | Decide el código de salida; la PR indica "pruebas sin contar" |
| Monorepo | `project.workdir: apps/web` | Todo en esa carpeta; `..` → error de configuración |
| Fallo previo | Test A falla antes y después; nuevo B pasa | `Passed`; A aparece como fallo previo en la PR |
| Regresión | Test A pasaba y ahora falla | No pasa; A en `FailedTestCases` |
| Python sin herramientas | `pyproject.toml` | Falla antes de programar: "la imagen aún no trae Python" |
| Nada reconocible | Solo `README.md` | Falla antes de programar: "añade project.test" |
| XML hostil | JUnit con DTD o entidad externa | Error controlado; no se resuelve nada |

</frozen-after-approval>

## Verification

- `dotnet build` y `dotnet test` en verde: todos los existentes y nuevos de detección (cada lockfile y framework), de los tres lectores con muestras reales de Surefire, Gradle, pytest, Vitest y Jest, de línea base y criterio, de la validación del esquema y de la lista de hosts por perfil.
- Si Docker está disponible: una prueba de integración con un repo Node mínimo, que puede usar `node --test` con el reportero JUnit (no necesita descargar paquetes), dentro de la imagen real del Sandbox.
- `npm test` del Panel en verde si se toca.
