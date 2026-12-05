---
title: 'Historia 10.2: Borrar y limpiar el historial'
type: 'feature'
created: '2026-12-04'
status: 'done'
baseline_commit: '50626b2'
route: 'dispatch'
review_loop_iteration: 0
context:
  - '{project-root}/_bmad-output/implementation-artifacts/spec-9-4-vigilar-ci-y-despliegues.md'
  - '{project-root}/_bmad-output/implementation-artifacts/spec-10-1-pr-cortas.md'
---

<frozen-after-approval reason="human-owned intent — do not modify unless human renegotiates">

## Intent

**Problem:** El historial de Ejecuciones, los Eventos ignorados y los fallos de CI registrados solo crecen: no hay forma de borrarlos.

**Approach:**
1. **API** (mismo `admin-token` que el resto):
   - `DELETE /api/runs/{id}`: borra una Ejecución solo si está terminada (`PullRequestCreated`, `Failed`, que incluye `NotAutomatable`, o `Cancelled`). Si sigue en marcha, `409` con un mensaje claro; si no existe, `404`.
   - `DELETE /api/runs?olderThanDays=N`: borra las terminadas con más de N días; sin `olderThanDays`, todas las terminadas. Responde cuántas ha borrado.
   - Lo mismo para Eventos ignorados (`/api/events/ignored/{id}` y `/api/events/ignored`) y fallos de CI (`/api/ci/failures/{id}` y `/api/ci/failures`).
   - `dryRun=true` en la limpieza masiva no borra nada y devuelve cuántos se borrarían, para poder pedir confirmación.
   - Se borran también los datos asociados, sin dejar huérfanos, y respetando los límites entre módulos.
2. **Panel:** botón «Borrar» por fila en el historial, en Eventos ignorados y en la pestaña CI, y un botón «Limpiar historial…» (más de 7 días, más de 30 días, todo lo terminado). Siempre con confirmación que dice cuántos se borrarán y que GitHub no se toca.
3. **Pruebas:** borrar una, `409` si está en marcha, `404`, limpieza por antigüedad, sin huérfanos, `401` sin token, y pruebas del Panel.

## Boundaries & Constraints

**Always:**
- Una Ejecución en marcha (`Received`, `Analyzing`, `Coding`, `Reviewing`, `Deciding`) nunca se borra; ni suelta ni en una limpieza masiva.
- La antigüedad de una Ejecución es la de su última actividad (`updated_at`); la de un Evento ignorado, cuándo se recibió; la de un fallo de CI, cuándo se detectó.
- Cada módulo borra solo lo suyo. Pipeline no conoce las tablas de GitHub ni de Ingestion: les avisa por un contrato (`IRunDataPurger`).

**Never:**
- Tocar GitHub: no se cierran PRs, no se borran ramas ni comentarios. El Panel lo dice en cada confirmación.
- Borrar sin que la confirmación haya dicho cuántos elementos se borrarán.

## I/O & Edge-Case Matrix

| Escenario | Resultado |
|---|---|
| `DELETE /api/runs/{id}` de una Ejecución terminada | `204`; desaparece con todo lo suyo |
| Ejecución en marcha | `409`: «La Ejecución #… sigue en marcha. Cancélala y, cuando termine, podrás borrarla.» |
| Id que no existe o no es válido | `404` |
| Sin token | `401` |
| `?olderThanDays=7` | Borra las terminadas con más de 7 días; las recientes y las que están en marcha se quedan |
| `?olderThanDays=0` o negativo | `400` |
| Evento que no está ignorado | `409`: solo se borran los ignorados |

</frozen-after-approval>

## Qué se guarda y dónde (investigación)

| Módulo | Tablas | Qué cuelga de una Ejecución | Qué se hace al borrarla |
|---|---|---|---|
| Pipeline (`run`) | `run_runs`, `run_events`, `run_specs`, `run_test_reports`, `run_stages`, `run_verdicts`, `run_budget` | Todo, por `run_id` con clave foránea en cascada | Se borra la fila de `run_runs` y el resto se va con ella. La salida del terminal son `OutputAppended` en `run_events`: se va también. |
| GitHub (`gh`) | `gh_pull_requests`, `gh_notifications` | `run_id` sin clave foránea (cada módulo es dueño de lo suyo) | `GitHubRunDataPurger` borra las filas locales. No llama a GitHub. |
| Ingestion (`ing`) | `ing_events`, `ing_ci_failures`, `ing_ci_watched_repos` | `ing_events.run_id` apunta a la Ejecución que originó el Evento | `IngestionHistory.PurgeRunsAsync` pone `run_id` a `NULL`; el Evento **se conserva** (ver abajo). |
| Sandbox | nada persistente | El contenedor y el árbol de trabajo se liberan al terminar la Ejecución | Nada que borrar. |

Decisiones:
- **El Evento de origen de una Ejecución borrada se conserva** (sin enlace a ella). Si se borrase, su clave de deduplicación desaparecería y el sondeo volvería a recoger la misma issue o el mismo fallo de CI, lanzando otra Ejecución por su cuenta (y gastando dinero). Quien quiera borrar la fila puede hacerlo cuando deje de ser relevante.
- Al borrar un **Evento ignorado** sí se borra su fila (y su clave de deduplicación): como nunca llegó a ser Ejecución, lo peor que pasa es que vuelva a llegar y vuelva a ignorarse. Los fallos de CI que lo apuntaban se conservan con `event_id = NULL`.
- Al borrar un **fallo de CI** el Evento que creó se conserva (misma razón). Si el sondeo vuelve a ver ese fallo, queda registrado como «Duplicado».
- **Orden y consistencia:** primero cada módulo borra lo suyo (`IRunDataPurger`) y al final se borra `run_runs`. Si algo falla a medias queda una Ejecución a la que le falta algo, nunca datos sin Ejecución. El borrado final solo afecta a filas terminadas (`state IN (…)`), así que una Ejecución no puede borrarse si vuelve a estar activa.

## Cambios

- `src/CodeNetix.Contracts/HistoryCleanup.cs`: `IRunHistory`, `IRunDataPurger`, `IIgnoredEventHistory`, `ICiFailureHistory` y sus resultados.
- `src/CodeNetix.Pipeline/Features/CleanHistory/RunHistory.cs`: borrado y limpieza de Ejecuciones.
- `src/CodeNetix.GitHub/Features/CleanHistory/GitHubRunDataPurger.cs` y `src/CodeNetix.Ingestion/Features/CleanHistory/IngestionHistory.cs`: lo de cada módulo.
- `src/CodeNetix.Host/Features/CleanHistory/CleanHistoryEndpoint.cs`: los seis `DELETE`. Sin migraciones de EF: no cambia ninguna tabla (las claves foráneas en cascada ya existían).
- `panel/openapi/v1.json` y `panel/src/api/generated.ts` regenerados (`CleanupResponse`).
- Panel: `components/HistoryCleanup.tsx` (botón «Limpiar historial…», confirmación y botón «Borrar» de fila), usado en `RunHistoryView`, `IgnoredEventsList` y `CiWatchView`; `api/client.ts` (`deleteHistoryItem`, `cleanHistory`).

## Verification

- `dotnet build`, pruebas del Host y de arquitectura, `npm test`, `check:api` y `build` del Panel en verde.
- `CleanHistoryTests`: borrar una Ejecución terminada y todo lo suyo en los tres módulos, `409` en cada estado en marcha, `404`, `401` en las seis rutas, limpieza por antigüedad (con `dryRun`), sin huérfanos, Eventos ignorados y fallos de CI.
- `cleanup.test.ts` (Panel): llamadas a la API, textos de confirmación con el recuento, botones por fila y «Limpiar historial…» en las tres vistas.
