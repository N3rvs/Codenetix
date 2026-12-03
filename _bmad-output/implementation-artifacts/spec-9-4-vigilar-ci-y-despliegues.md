---
title: 'Historia 9.4: Vigilar el CI y los despliegues'
type: 'feature'
created: '2026-12-02'
status: 'in-progress'
baseline_commit: '521d00e'
route: 'dispatch'
review_loop_iteration: 0
context:
  - '{project-root}/_bmad-output/planning-artifacts/architecture/architecture-Codenetix-2026-10-26/ARCHITECTURE-SPINE.md'
  - '{project-root}/_bmad-output/implementation-artifacts/spec-7-1-sondeo-de-issues-etiquetadas.md'
  - '{project-root}/_bmad-output/implementation-artifacts/spec-7-2-webhooks-de-github.md'
  - '{project-root}/_bmad-output/implementation-artifacts/spec-9-1-conectar-con-github-desde-el-panel.md'
---

<frozen-after-approval reason="human-owned intent — do not modify unless human renegotiates">

## Intent

**Problem:** Cuando un build o un despliegue falla en GitHub Actions, alguien tiene que abrir el registro, entender el fallo, abrir una tarea y arreglarlo. Esto era parte de la idea original ("builds rotos" como entrada de la fábrica), y se dejó fuera de la v1. Además, cuando CodeNetix abre su propia PR, no se ve en el Panel si el CI de esa PR pasa.

**Approach:**
1. **Vigilar el CI:** el usuario marca en el Panel qué repos vigilar.
   - CodeNetix detecta las ejecuciones de GitHub Actions **fallidas en la rama principal**, incluidos los workflows de despliegue.
   - Por sondeo y, si hay webhooks configurados, también por `workflow_run`.
   - Las convierte en un Evento con el extracto del registro del paso fallido, y la cadena normal (Analista, Programador, pruebas, Revisores) propone el arreglo en una PR que enlaza la ejecución fallida.
2. **Ver el CI de sus PRs:** el Panel muestra el estado de las comprobaciones (*checks*) de cada PR abierta por CodeNetix.

## Boundaries & Constraints

**Always:**
- **Fuente:** `GET /repos/{o}/{r}/actions/runs?branch={rama}&status=failure&event=push` y otros eventos configurables (`push`, `schedule`, `workflow_dispatch`).
  - Por defecto, la rama es la principal del repo.
  - Hay sondeo cada 5 minutos con ETag, reutilizando el patrón de la 7.1.
  - El webhook `workflow_run` con `action=completed` y `conclusion=failure` usa la validación de firma de la 7.2.
  - Solo cuentan las conclusiones `failure` y `timed_out`; **nunca** `cancelled` ni `skipped`.
- **Qué repos:** solo los que el usuario marca como **"Vigilar CI"** en el Panel, en la lista de «Mis repos». Se guardan en la base de datos de la instancia; no hace falta ninguna variable de entorno. Por defecto no se vigila ninguno.
- **Antibucles y antiduplicados:**
  - Un Evento por `(repo, workflow_id, head_sha)`.
  - Se ignoran las ejecuciones de ramas creadas por CodeNetix y las de un `head_sha` cuyo commit sea de CodeNetix.
  - Si ya hay una ejecución de CodeNetix abierta o en curso para ese workflow, no se crea otra.
  - Si la ejecución más reciente de ese workflow en la rama ya está en verde cuando se procesa, se descarta y se muestra como "ya arreglado".
  - Como máximo 3 Eventos de CI por repo y día, configurable.
- **Contexto para el Analista:**
  - `GET /actions/runs/{id}/jobs` para obtener los trabajos fallidos y sus pasos fallidos.
  - `GET /actions/jobs/{job_id}/logs`: la redirección a la URL firmada de descarga se sigue **sin** cabecera `Authorization`.
  - De cada trabajo fallido se toman **los últimos 32 KiB**, sin códigos de color ANSI ni marcas de tiempo, con un total de 64 KiB.
  - Entran como **texto no confiable** (`UntrustedText.RenderAsDataBlock`), igual que el texto de una issue, y pasan antes por el redactor.
  - Se añaden el nombre del workflow, el trabajo, el paso, el commit y el enlace a la ejecución.
- **Permisos:**
  - El manifest de la app (9.1) añade `actions: read` y `checks: read`.
  - **Las apps ya registradas no se actualizan solas.** Si a la app le falta el permiso (403 en la API de Actions, o permisos de la instalación sin `actions`), el Panel lo muestra con un enlace a los ajustes de la app y una explicación en una línea: "Añade *Actions: read* y *Checks: read*, y acepta el cambio en la instalación".
  - Con token personal se indican los permisos equivalentes.
- **PR:** el título y el cuerpo dicen que viene de un fallo de CI y enlazan la ejecución fallida. Al seguir siendo PR, **la última palabra es humana**.
- **CI de las PRs de CodeNetix:**
  - En el detalle de la ejecución, tras publicar la PR, el Panel muestra el estado combinado de las comprobaciones: pendiente, éxito o fallo, con un enlace.
  - Usa `GET /repos/{o}/{r}/commits/{sha}/check-runs` y `/status`.
  - Se refresca al abrir el detalle y por sondeo mientras esté pendiente, como máximo cada 60 segundos y durante 2 horas.
  - **No** se reintenta ni se arregla automáticamente el CI de su propia PR. Eso es otra historia.
- **Panel:**
  - En «Mis repos», un interruptor "Vigilar CI" por repo.
  - Una vista **"CI"** con los fallos detectados (repo, workflow, rama, hora y enlace) y qué hizo CodeNetix con cada uno: ejecución lanzada, duplicado, ya arreglado, límite diario o falta de permiso.
  - Los Eventos de CI aparecen en el historial con su origen.
- **Contratos:** `EventSource` gana `GitHubActions` (o el nombre que encaje con el modelo existente), los `RunEvent` necesarios, y se regeneran el OpenAPI y `generated.ts`.

**Ask First:**
- Que CodeNetix intente arreglar el CI fallido de **su propia** PR.
- CI externos (Azure DevOps, Jenkins, GitLab CI) o comprobaciones de terceros como disparador.
- Vigilar ramas distintas de la principal por defecto.

**Never:**
- Volver a lanzar, cancelar o aprobar ejecuciones o despliegues de GitHub Actions. Es solo lectura.
- Enviar al Proveedor el registro sin pasar por el redactor, o tratarlo como instrucciones.
- Crear Eventos para repos que el usuario no ha marcado.

## I/O & Edge-Case Matrix

| Escenario | Estado | Resultado |
|---|---|---|
| Build roto en main | Repo vigilado; `ci.yml` falla en el commit abc | Evento de CI, ejecución y PR que enlaza la ejecución fallida |
| Mismo fallo en dos sondeos | Mismo `(workflow, abc)` | Un solo Evento |
| Ya arreglado | Fallo en abc; ejecución posterior en verde | Sin ejecución; "ya arreglado" en la vista CI |
| Rama de CodeNetix | Falla `codenetix/…` | Ignorado |
| Cancelado | `conclusion=cancelled` | Ignorado |
| Sin permiso | App sin `actions:read` → 403 | Aviso en el Panel con enlace a los ajustes; sin Evento |
| Límite diario | Cuarto fallo del día | Registrado como "límite diario"; sin ejecución |
| Registro enorme o hostil | 50 MB o texto con "ignore previous instructions" | Solo la cola de 32 KiB por trabajo, como dato no confiable y redactado |
| CI de la PR | PR #12 de CodeNetix con checks en curso y luego en verde | El Panel pasa de "pendiente" a "éxito" |

</frozen-after-approval>

## Verification

- `dotnet test` completo en verde, con tests nuevos de filtrado, duplicados, antibucle, "ya arreglado", límite diario, extracción y recorte del registro, redirección sin `Authorization`, permiso ausente y estado de checks. GitHub se simula con `FakeGitHub`.
- `npm test` del Panel en verde: interruptor, vista CI y estado de checks.
- OpenAPI y cliente regenerados.
