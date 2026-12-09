---
title: 'Historia 10.7: Primera vez en 5 minutos'
type: 'feature'
created: '2026-12-09'
status: 'done'
baseline_commit: '75e1f1c'
route: 'dispatch'
review_loop_iteration: 0
context:
  - '{project-root}/_bmad-output/implementation-artifacts/spec-10-6-login-github.md'
---

<frozen-after-approval reason="human-owned intent — do not modify unless human renegotiates">

## Intent

**Problem:** Arrancar CodeNetix por primera vez requería leer documentación, copiar un `admin-token` de archivo o consola, entender jerga de Docker/variables y reiniciar tras ajustar parámetros.

**Approach:**
1. Arranque en un comando (`README.md` + `docker-compose.yml`), consola con `Abre http://localhost:5000/setup?code=XXXX` y apertura automática del navegador en ejecución local.
2. Código de configuración de un solo uso (`SetupCodeService`, 1 h, solo en memoria) que `/setup?code=...` canjea por cookie HttpOnly mientras la instancia no esté configurada. El token queda plegado como «Acceso de emergencia».
3. Asistente de 3 pasos (Docker con sondeo en vivo cada 5 s, Clave de IA con Anthropic/OpenAI/Ollama y comprobación previa, GitHub con manifest y usuario propietario) + pantalla final «Todo listo 🎉».
4. Salud estructurada (`InstanceHealthReason`) sin jerga fuera de «Detalles técnicos» plegados, y transición `Diagnostic` → `Ready` en vivo sin reiniciar (`DiagnosticHealthMonitor`).
5. Guarda de «Redirect URI» en «Entrar con GitHub» («Falta un paso en GitHub» + «Ya lo he hecho») y botón «Rehacer la App de GitHub» con confirmación.

</frozen-after-approval>

## Cambios de mensajes de error (lenguaje llano + detalle técnico plegado)

1. `SandboxHealthCheck` / `InstanceHealthClassifier`: Docker cerrado -> «Docker está cerrado — Abre Docker Desktop y espera a que diga «Engine running». Seguimos solos.»
2. `InstanceHealthClassifier`: Docker iniciándose -> «Docker se está iniciando… — Espera unos segundos, seguimos solos.»
3. `InstanceHealthClassifier`: En contenedor sin socket -> «Falta el acceso a Docker — Vuelve a arrancar con el comando del README.» (sin mencionar `npipe`, `socket` ni `--group-add` fuera de detalles).
4. `InstanceHealthClassifier`: Imagen ausente -> «Falta la imagen de trabajo — Descarga la imagen de trabajo con el comando del README.»
5. `InstanceHealthClassifier`: Falta clave de IA -> «Falta tu clave de IA — Elige un proveedor (Anthropic, OpenAI u Ollama) y pega tu clave.»
6. `InstanceHealthClassifier`: Falta GitHub -> «Falta conectar GitHub — Conecta tu cuenta de GitHub en un clic.»
7. `InstanceHealthClassifier`: Faltan repos -> «Falta elegir repositorios — Elige en qué repositorios puede trabajar CodeNetix.»
8. `InstanceHealthClassifier`: Motivos de arranque -> «Hace falta reiniciar CodeNetix — Reinicia CodeNetix para cerrar las ejecuciones anteriores.»
9. `RunHistoryView.tsx`: fallo de ejecución resumido en «La ejecución no pudo completarse.» con `failureReason` y `failureDetail` dentro de «Detalles técnicos».
10. `GitHubConnection.tsx`: «Callback URL» renombrado a «Redirect URI».
11. `LoginScreen.tsx`: «Entrar con token» renombrado a «Acceso de emergencia».
12. `LoginScreen.tsx`: detección previa de Redirect URI desactualizada -> «Falta un paso en GitHub» con URI copiable y «Ya lo he hecho».

## Pruebas

- `.NET`: `FirstRunSetupTests` + suite completa (`CodeNetix.Host.Tests` y `CodeNetix.ArchitectureTests`) en verde.
- `panel`: `setup.test.ts` + suite completa, `check:api` y `build` en verde.
