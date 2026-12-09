---
title: 'Historia 10.5: Formularios e inputs sin errores'
type: 'feature'
created: '2026-12-09'
status: 'done'
baseline_commit: '65dac80'
route: 'dispatch'
review_loop_iteration: 0
context:
  - '{project-root}/_bmad-output/implementation-artifacts/spec-10-4-identidad-visual.md'
---

<frozen-after-approval reason="human-owned intent — do not modify unless human renegotiates">

## Intent

**Problem:** Los formularios e inputs del Panel tenían estilos sueltos, validaciones incompletas, falta de asociación accesible de errores y ausencia de botones mostrar/ocultar en secretos.

**Approach:**
1. Inventariar todos los formularios e inputs del Panel y registrar los fallos por impacto.
2. Crear componentes reutilizables (`Field`, `TextInput`, `SecretInput`, `useModalFocus`) con validación al salir del campo y al enviar, `aria-describedby`, estados consistentes y botón mostrar/ocultar en secretos.
3. Añadir pruebas unitarias de validación, accesibilidad y estados de envío.

</frozen-after-approval>

## Inventario de fallos encontrados (por impacto)

1. **Sin validación de formato en «Pegar enlace» (`LaunchWorkModal.tsx`):** aceptaba cualquier cadena sin validar formato de issue de GitHub al salir del campo o al enviar.
2. **Sin validación al salir ni `aria-describedby` en acceso con token (`App.tsx`):** `#admin-token-input` no marcaba obligatorio ni enlazaba el error al campo.
3. **Campos secretos sin botón mostrar/ocultar (`SecretsSettings.tsx`, `App.tsx`):** los inputs `type="password"` no permitían comprobar lo pegado.
4. **Error de campo en `SecretsSettings.tsx` sin `aria-describedby`:** `.field-error` no tenía `id` enlazado al input ni validación local de espacios/saltos de línea.
5. **`GitHubConnection.tsx` sin `<form>` ni validación de organización:** pulsar Enter en `#github-organization` no enviaba y no validaba el formato de organización.
6. **Foco en diálogos (`LaunchWorkModal`, `SecretsSettings`):** al cerrar un diálogo no se devolvía el foco al botón de origen, y `SecretsSettings` no enfocaba el diálogo al abrir.
7. **Búsqueda en Historial (`RunHistoryView.tsx`) sin `<label>`:** solo tenía `aria-label` y `placeholder`.
8. **Botones de envío sin indicador visual consistente (`TokenScreen`, `GitHubConnection`, `SecretsSettings`):** faltaba `aria-busy` e icono de carga en varios formularios.
9. **Sin componentes reutilizables de campo:** estilos y markup repetidos en 5 archivos distintos.
10. **Falta marca visual y semántica de campo obligatorio** en `#admin-token-input` y `#launch-work-url`.
11. **Panel de limpieza (`HistoryCleanup.tsx`) sin cierre con Escape.**
12. **Estados `:focus`, `:disabled` y `[aria-invalid]` inconsistentes** entre formularios.

## Qué cambió

- **`panel/src/components/FormFields.tsx`** (nuevo): `Field`, `TextInput`, `SecretInput`, `useModalFocus` y validadores `validateIssueUrl`, `validateGitHubOrganization`, `validateAdminToken`, `validateSecretDraft`.
- **`panel/src/components/StatusBadge.tsx`**: iconos `eye` y `eyeOff` para `SecretInput`.
- **`panel/src/App.tsx`, `LaunchWorkModal.tsx`, `RepoIssuePicker.tsx`, `SecretsSettings.tsx`, `GitHubConnection.tsx`, `RunHistoryView.tsx`, `HistoryCleanup.tsx`**: migrados a los componentes reutilizables, con validación `onBlur`/`onSubmit`, recorte de espacios, `aria-describedby`, prevención de envío doble y gestión de foco/Escape.
- **`panel/src/styles.css`**: clases unificadas `.form-field`, `.form-input`, `.secret-input-wrap`, `.field-error`, `.sr-only`.

## Pruebas

- `panel`: `forms.test.ts` (8 pruebas nuevas) + toda la suite en verde (`158` pruebas).
- `check:api`, `build` y suite `.NET` en verde.
