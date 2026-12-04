---
title: 'Historia 10.3: Panel más intuitivo y cuidado'
type: 'feature'
created: '2026-12-04'
status: 'done'
baseline_commit: 'bde44f6'
route: 'dispatch'
review_loop_iteration: 0
context:
  - '{project-root}/_bmad-output/implementation-artifacts/spec-10-2-limpiar-historial.md'
---

<frozen-after-approval reason="human-owned intent — do not modify unless human renegotiates">

## Intent

**Problem:** El Panel parece hecho a máquina: mucho texto, poca jerarquía, y no se entiende de un vistazo qué pasa ni qué hacer.

**Approach:**
1. Revisar todas las vistas, listar los problemas concretos por impacto (máximo 15) y corregirlos.
2. Objetivos:
   - Estado entendible sin leer: color + icono + una palabra (*En curso*, *PR abierta*, *Falló*, *Cancelada*).
   - Menos texto y detalles técnicos plegados.
   - Una acción principal clara por pantalla.
   - Estados vacíos útiles, cargas con indicador, errores en aviso breve y confirmación en lo destructivo.
   - Navegación coherente; tipografía y espaciado con variables CSS.
   - Bien en un portátil de 13" y accesible (contraste, teclado, foco visible).
3. No cambiar la API. Conservar los roles y textos que usan las pruebas, o actualizarlas si el cambio lo justifica.

## Boundaries & Constraints

**Always:**
- Textos en español, cortos, sin jerga.
- CSS propio con variables; sin dependencias de interfaz nuevas.
- Lo de la 10.2 (borrar por fila, «Limpiar historial…», eventos ignorados, pestaña CI) se integra en el diseño nuevo, con las mismas confirmaciones que dicen cuántos se borran y que GitHub no se toca.

**Never:**
- Cambiar la API, `openapi/v1.json` o `generated.ts`.
- Quitar información: lo que antes se veía ahora se pliega, no desaparece.

</frozen-after-approval>

## Problemas encontrados (por impacto)

1. **El estado no se entendía sin leer.** Un «pill» de texto, con palabras distintas según la pantalla («PR abierto», «Fallida», «Analizando», «Recibida»…) y sin icono: el color era lo único que lo distinguía.
2. **Barra superior saturada.** Cuatro botones del mismo peso («Lanzar trabajo», «Actualizar», «Configuración», «Cambiar token»), una etiqueta «Listo» que no informaba de nada y otra de conexión en vivo.
3. **No había una acción principal.** «Lanzar trabajo» competía con «Actualizar», y en cada detalle «Cancelar» y «Ver en vivo» pesaban igual.
4. **Estado vacío inútil.** «CodeNetix está en marcha» con un comando de Docker a la vista, sin botón para empezar.
5. **Detalle de una Ejecución como muro de texto.** Cinco tarjetas de métricas, desglose de tokens, Spec, Veredictos y Pruebas, todo abierto, y el resultado (PR o fallo) enterrado.
6. **Datos técnicos siempre visibles.** Rama, commit, diff, rutas protegidas, número de secuencia de cada evento, «Último seq»…
7. **Lista de Ejecuciones difícil de recorrer.** Lo primero era un identificador (`#a1b2c3d4`) en vez de qué repo/issue es; fecha con segundos; estado al final.
8. **Borrar y limpiar (10.2) con demasiado ruido.** Un botón «Borrar» con texto en cada fila y «Limpiar historial…» a ancho completo aunque no hubiera nada.
9. **Cargas sin indicador.** Frases sueltas («Cargando…») sin icono ni lugar fijo.
10. **Errores y avisos sin icono** y con estilos distintos según la pantalla.
11. **Foco con teclado invisible.** Solo los campos de texto tenían contorno; botones, pestañas y filas no.
12. **Pestaña CI verbosa.** Título largo, subtítulo de dos líneas, un párrafo de 30 palabras en el estado vacío y la rama/commit en cada fallo.
13. **Espaciado y tipografía sin sistema.** `px` y `rem` mezclados, 23 tamaños de letra distintos, radios y márgenes a ojo.
14. **Mal en portátil de 13".** Terminal y eventos ocupaban 290 px fijos, siempre abiertos, y se comían casi la mitad de una ventana de 720 px de alto; la lista lateral, 300 px.
15. **Pantalla de acceso con jerga** (rutas de ficheros y nombres de variables en el párrafo principal).

## Qué cambió en cada vista

### En todas
- **`StatusBadge`** (nuevo, `components/StatusBadge.tsx`): icono SVG + color + una palabra. Las Ejecuciones se resumen en cuatro: *En curso* (azul, girando), *PR abierta* (verde, ✓), *Falló* (rojo, ✕) y *Cancelada* (ámbar, ⊘). La fase concreta («Analizando», «Revisando»…) queda como ayuda al pasar el ratón y en la cabecera de la vista en vivo. Se usa también para veredictos, pruebas, checks de la PR y estado de repos/fallos de CI.
- **Variables CSS** para color, espaciado (escala de 4), tipografía (6 tamaños), radios, sombra y anillo de foco; `styles.css` reorganizado por secciones.
- **Foco visible** en todo lo que se puede pulsar (`:focus-visible`), respeto de `prefers-reduced-motion`, contraste del texto atenuado subido.
- **Avisos** (`error`, `info`, `success`, `warning`) con icono puesto por CSS: se ven igual en todas partes.
- **Cargas** con indicador (`Loading`) y **estados vacíos** con una frase, una pista y una acción (`EmptyState`).
- **Portátil de 13"**: lista lateral de 264 px bajo 1400 px de ancho; el panel inferior mide entre 180 y 240 px según el alto de la ventana y se puede plegar.

### Barra superior
- **Antes:** marca · pestañas · «Listo» · estado en vivo · Reconectar · **Lanzar trabajo** · Actualizar · Configuración · Cambiar token.
- **Después:** marca con logotipo · pestañas · **Lanzar trabajo** (única acción destacada) · menú «⋯» con *Configuración* y *Cambiar token* (Escape y clic fuera lo cierran). «Actualizar» pasa a la lista de cada vista; «Listo» desaparece y el estado de conexión va con la Ejecución.

### En vivo
- **Antes:** lista con `#id`, etiqueta de texto y fecha completa; cabecera «Ejecución #id · repo#n» con una frase «Estado: … · Coste: … · Motivo: … — detalle»; terminal y eventos siempre abiertos con `#seq` y tipo técnico; vacío con comando de Docker.
- **Después:** cada fila muestra qué es (repo/issue), su estado con icono y la hora; el `#id` y el origen quedan como dato menor. La cabecera lleva el título, el estado, la fase, el coste y un punto «En vivo / Reconectando… / Sin conexión» (con «Reconectar» solo si hace falta); el motivo del fallo va en un aviso rojo debajo. **Ver PR #n** es el botón principal y **Cancelar** el secundario. Las etapas del gráfico llevan icono. «Terminal y actividad» se pliega con un botón; la actividad pierde el número de secuencia. Vacío: «Aún no hay ejecuciones» + botón **Lanzar el primer trabajo**; el comando de terminal queda en un bloque plegado.

### Historial
- **Antes:** «Historial (3/10)», filas con identificador, etiqueta, fallo, duración, coste y fecha; botón «Borrar» con texto en cada fila; «Limpiar historial…» siempre visible; detalle con 5 tarjetas y 5 secciones abiertas.
- **Después:** contador sobrio («3 de 10»); filas con repo/issue, estado y fecha corta. El **icono de papelera** aparece al pasar el ratón o con el foco (siempre visible en táctil), deshabilitado con explicación si la Ejecución sigue en marcha; confirmación en la misma fila. «Limpiar historial…» solo aparece si hay algo que limpiar y mantiene su confirmación con el recuento. Filtros sin resultados: «Nada coincide» + **Quitar filtros**.
- **Detalle:** primero lo que pasó (aviso del fallo o tarjeta de la **PR** con su botón y sus comprobaciones), luego una línea de resumen (duración · coste · tokens · inicio). Rama, commit, diff y rutas protegidas, y el desglose de tokens, van plegados. **Spec**, **Veredictos** y **Pruebas** son secciones plegables con su resumen en la cabecera («3/3 aprobada», «120 pasan», «2 fallan»); Veredictos y Pruebas se abren solos si algo salió mal.
- **Eventos ignorados:** mismo bloque plegable, con papelera discreta por fila y la misma limpieza.

### CI
- **Antes:** «Vigilancia del CI y despliegues», subtítulo de dos líneas, párrafo largo sin repos vigilados, cada fallo con cuatro datos en línea y tres botones.
- **Después:** «Vigilancia del CI» con una frase; **Mis repos** como acción principal. Sin repos: «Aún no vigilas ningún repositorio» + **Elegir repos →**. Con repos y sin fallos: «Todo en verde». Cada fallo muestra repo, workflow, resultado y hora; rama y commit quedan en «Detalles técnicos». Botones: **Ver ejecución →** (principal), «Ver en GitHub» y la papelera. El estado de cada repo y el resultado de cada fallo usan `StatusBadge`.

### Diálogos (Lanzar trabajo, Configuración) y acceso
- **Lanzar trabajo:** descripciones de una línea; las cargas usan `Loading`.
- **Configuración / GitHub:** las cargas usan `Loading`; sin cambios de contenido.
- **Acceso:** logotipo, un título («Entra al Panel») y una frase; dónde está el token va en «¿Dónde está el token?», plegado. Las pantallas «Arrancando» y «Sin conexión» muestran el indicador de carga.

## Pruebas

- 148 pruebas del Panel en verde. Se actualizaron dos aserciones de `ci.test.ts` por los textos nuevos («Elegir repos», «Ver ejecución»); el resto sigue igual porque los textos importantes se conservaron.
- `npm run check:api` (la API no cambia) y `npm run build` correctos.

## Pendiente

- No se ha podido revisar a ojo con un navegador en esta sesión: conviene echar un vistazo a 1280×720 y 1920×1080.
- Los diálogos y la pantalla de Configuración conservan su estructura; solo heredan variables, foco y avisos nuevos.
