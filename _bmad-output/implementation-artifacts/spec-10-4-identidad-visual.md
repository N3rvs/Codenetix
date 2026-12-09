---
title: 'Historia 10.4: Identidad visual artesanal'
type: 'feature'
created: '2026-12-09'
status: 'done'
baseline_commit: '4ff6479'
route: 'dispatch'
review_loop_iteration: 0
context:
  - '{project-root}/_bmad-output/implementation-artifacts/spec-10-3-panel-intuitivo.md'
---

<frozen-after-approval reason="human-owned intent — do not modify unless human renegotiates">

## Intent

**Problem:** El Panel usaba los colores típicos de herramienta generada (azul eléctrico, verde neón, fondo oscuro frío) y no tenía personalidad ni logotipo propio.

**Approach:**
1. Paleta cálida, tierra y café en variables CSS (`panel/src/styles.css`), con modo claro por defecto y modo oscuro «espresso» que sigue a `prefers-color-scheme` más un interruptor en el menú «⋯».
2. Tipografía autoalojada con `@fontsource/fraunces` (títulos y marca) y `@fontsource/inter` (cuerpo), sin CDN.
3. Logotipo SVG propio (monograma «C» con rama de git en terracota), en `panel/public/favicon.svg`, `panel/src/assets/logo-light.svg`, `panel/src/assets/logo-dark.svg` y `BrandMark.tsx`.
4. Detalles artesanales moderados: textura sutil de papel en el fondo, sombras cálidas, bordes redondeados y aplicación uniforme en todas las vistas, incluidas Configuración y GitHub.
5. Sin cambios de API.

</frozen-after-approval>

## Paleta y contraste WCAG AA (texto normal ≥ 4,5:1)

### Modo claro (crema y tierra)
Fondo `#F6F0E6` · Superficie `#FBF7F0` · Elevada `#FFFDF8` · Borde `#E3D6C2`

| Uso | Color | Sobre fondo | Sobre superficie |
| --- | --- | --- | --- |
| Texto principal | `#2E2119` | 13,75:1 | 14,59:1 |
| Texto secundario | `#6B5747` | 6,02:1 | 6,39:1 |
| Principal café | `#6F4E37` (hover `#5A3E2B`) | 6,57:1 | 6,97:1 (texto `#FFFDF8` sobre café: >7,3:1) |
| Terracota (texto / borde) | `#9B4F29` / `#B5653B` | 5,23:1 | 5,55:1 |
| Éxito oliva (texto / borde) | `#4E5B2E` / `#6B7A45` | 6,48:1 | 6,88:1 |
| Aviso ocre (texto / borde) | `#7D5814` / `#B8862F` | 5,65:1 | 6,00:1 |
| Error óxido | `#A3472F` | 5,29:1 | 5,62:1 |
| Info pizarra | `#5B6670` | 5,18:1 | 5,49:1 |

### Modo oscuro «espresso»
Fondo `#1F1813` · Superficie `#2A211A` · Elevada `#332920` · Borde `#4A3B2E`

| Uso | Color | Sobre fondo | Sobre superficie |
| --- | --- | --- | --- |
| Texto principal | `#EFE6D8` | 14,17:1 | 12,76:1 |
| Texto secundario | `#C4B4A2` | 8,68:1 | 7,81:1 |
| Principal caramelo | `#C9986B` (texto `#1F1813`) | 6,83:1 | 6,15:1 |
| Terracota | `#D98A5F` | 6,47:1 | 5,82:1 |
| Éxito salvia | `#9EB06F` | 7,42:1 | 6,68:1 |
| Aviso ocre | `#E0AD52` | 8,57:1 | 7,72:1 |
| Error óxido | `#E07A5F` | 5,94:1 | 5,35:1 |
| Info pizarra | `#9BA7B2` | 7,15:1 | 6,43:1 |

## Qué cambió

- **`panel/src/styles.css`**: variables de color claro/oscuro, tipografía `Fraunces` + `Inter`, textura sutil de papel, eliminación de todos los hexadecimales fríos/neón, tarjetas de instalaciones en GitHub y estados con `StatusBadge`.
- **`panel/src/theme.ts` y `panel/src/App.tsx`**: detección de `prefers-color-scheme`, persistencia en `localStorage` (`codenetix.theme`) e interruptor «Modo espresso (oscuro)» / «Modo crema (claro)» en el menú «⋯».
- **Logotipo**: `panel/public/favicon.svg`, `panel/src/assets/logo-light.svg`, `panel/src/assets/logo-dark.svg`, `panel/src/components/BrandMark.tsx` e enlace en `panel/index.html`.
- **`panel/src/components/SecretsSettings.tsx` y `GitHubConnection.tsx`**: uso de `StatusBadge` y tarjetas limpias coherentes con el resto del Panel.
- **`panel/src/components/LiveTerminal.tsx`**: paleta espresso cálida para xterm.js.

## Pruebas

- `panel`: 150 pruebas en verde (148 existentes + 2 nuevas en `theme.test.ts`), `check:api` y `build` sin errores.
- `.NET`: `CodeNetix.Host.Tests` y `CodeNetix.ArchitectureTests` en verde.
