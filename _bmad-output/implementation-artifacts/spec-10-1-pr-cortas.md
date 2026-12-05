---
title: 'Historia 10.1: PRs cortas y fáciles de leer'
type: 'feature'
created: '2026-12-04'
status: 'done'
baseline_commit: '57b9ac1'
route: 'dispatch'
review_loop_iteration: 0
context:
  - '{project-root}/_bmad-output/implementation-artifacts/spec-9-4-vigilar-ci-y-despliegues.md'
---

<frozen-after-approval reason="human-owned intent — do not modify unless human renegotiates">

## Intent

**Problem:** El cuerpo de la PR es un muro de texto (spec entera, todos los avisos de los tres revisores, informe completo) y el título es larguísimo, p. ej. `fix(ci): CI — The 'Run host unit and Docker integration tests' step of the CI workflow fails...`.

**Approach:**
1. El análisis gana un campo `summary` opcional: una frase de 100 caracteres como mucho, en el idioma del repo. Título de la PR: `fix(#N): <summary>` o `fix(ci): <summary>` (se conserva el prefijo de tipo de hoy). Si falta, se recorta el título actual a 72 caracteres con «…».
2. El cuerpo empieza con un resumen de 5 líneas como mucho: Qué fallaba, Qué cambia, Pruebas, Revisión y Coste (esta, solo si hay dato).
3. Debajo, solo los avisos de severidad media o superior, uno por línea con `archivo:línea`.
4. El resto (origen, spec completa, veredictos con avisos low/info, informe de tests, riesgo, coste) va en bloques `<details>`. No se pierde información.

## Boundaries & Constraints

**Always:**
- `summary` es opcional: una Spec sin él (o guardada antes de esta historia) sigue siendo válida.
- Todo el texto sigue pasando por el redactor de secretos; el título se redacta antes de recortarlo.
- La issue se sigue cerrando con `Closes #N` visible (fuera de los `<details>`); en una PR de CI se ve el enlace a la ejecución fallida.
- Los avisos de la cabecera son los de la última ronda de cada revisor.

**Never:**
- Quitar información del cuerpo: todo lo que había antes sigue ahí, plegado.
- Cambiar el esquema de configuración `schemas/codenetix.v1.json` (no tiene relación: es el de `codenetix.yml`).

## I/O & Edge-Case Matrix

| Escenario | Resultado |
|---|---|
| Spec con `summary` | Título `fix(#7): Corrige el login con correos vacíos` |
| Spec sin `summary` | Título anterior recortado a 72 caracteres, terminado en «…» |
| Aviso `high` en `src/Auth.cs:18` | Visible bajo el resumen; también en el bloque de veredictos |
| Aviso `low` o `info` | Solo dentro de `<details>` |
| Sin coste ni duración | La línea «Coste» se omite |
| Pruebas sin recuento | «⚠️ sin recuento (decidido por el código de salida)» |

</frozen-after-approval>

## Cambios

- `src/CodeNetix.Contracts/Spec.cs` y `schemas/spec.v1.json`: campo `summary` (opcional, máx. 100) y su regla en `SpecRules`. Cambia el contrato de la API (la Spec sale en el detalle de la Ejecución): regenerados `panel/openapi/v1.json` y `panel/src/api/generated.ts`.
- `src/CodeNetix.Agents/Features/AnalyzeIssue/AnalystPrompt.cs`: pide el resumen y que la primera frase de problema y cambio se entienda sola.
- `src/CodeNetix.Pipeline/Features/RunPipeline/PullRequestBodyBuilder.cs`: títulos y mensaje de commit con `summary`; cuerpo nuevo (cabecera, avisos medium+, bloques `<details>`).
- `RunOrchestrator.cs`: pasa `spec.Summary` y la duración de la Ejecución al constructor.

## Verification

- `dotnet build`, pruebas del Host y de arquitectura, `npm test`, `check:api` y `build` del Panel en verde.
- Pruebas nuevas en `PullRequestTests`: título corto con y sin `summary`; resumen arriba, aviso medium visible y avisos low/info solo en `<details>`; línea de coste omitida. Actualizadas `MergePolicyTests` y `BudgetLedgerTests` (los encabezados `##` son ahora `<summary>`).
