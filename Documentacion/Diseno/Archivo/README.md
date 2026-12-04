# Archivo de material obsoleto de diseño

Contenido retirado del árbol activo de `Documentacion/Diseno/` en el **LOTE 8** de la
revisión integral (rama V-03.02), el **2026-11-18**, y **borrado del repositorio** en la
limpieza de V-03.03.

Nada de lo que había aquí se usaba en runtime, en el build ni en la documentación viva.
Primero se **archivó** (movido, reversible con `git mv` / `git revert`) y en V-03.03 se
**borró**: hoy esta carpeta solo contiene este README, que deja constancia del motivo.
Todo el material es recuperable desde el historial de Git.

## Contenido retirado

| Ruta anterior | Motivo de la retirada |
|---|---|
| `Documentacion/Diseno/design-tokens.css` | Snapshot del sistema de diseño **anterior** al rediseño (paleta fría, Hind Madurai / National Park, sombras en escalera). El propio archivo lo marcaba como `OBSOLETO (2026-08-25)` y no tenía ninguna referencia en el repo. |
| `Documentacion/Diseno/Diseño/` | 18 capturas `.png` (213 B – 2,7 KB) y `Palesta Y tipografia.txt`. Las capturas pesan menos de 3 KB y no sirven como evidencia visual (ver `Documentacion/Diseno/INFORME_IMPECCABLE_CRITIQUE_AUDIT_V-03.02.md`, sección "No hay captura renderizada"). El nombre de la carpeta además colisionaba visualmente con `Diseno/` por la tilde, lo que invitaba a errores de ruta. |

## Fuentes vivas (no confundir con lo archivado)

- Tokens de runtime: `Atlas Balance/frontend/src/styles/variables.css`
- Capa de tokens del proyecto de diseño: `Atlas Balance/frontend/src/styles/design-system/tokens/*.css`
- Capa de componentes: `Documentacion/Diseno/design-system/`
- Especificación: `Documentacion/Diseno/DESIGN.md`

## Nota sobre referencias

Antes de mover, se hizo `grep` de `design-tokens` y de sus tokens principales
(`--ease-premium`, `--duration-instant`, `--control-height`, `--chart-ingresos`,
`--font-family-heading`, `--radius-shell`, `--bg-surface-soft`) en todo el repositorio.
**No hay ningún `@import`, enlace ni uso en código**; las únicas apariciones son
menciones históricas en prosa:

- `Documentacion/DOCUMENTACION_TECNICA.md`
- `Documentacion/Versiones/v-02.08.md`
- `Documentacion/Versiones/v-02.09.md`
- `Documentacion/INFORME_REVISION_INTEGRAL_2026-11-16.md`

Esas menciones son histórico de versiones y describen el estado del archivo en su
momento; apuntan a la ruta antigua. Las de `Documentacion/Versiones/v-02.08.md` y
`Documentacion/Versiones/v-02.09.md` son historia y no se tocan.

Para recuperar el material borrado: `git log --diff-filter=D -- Documentacion/Diseno/Archivo/`
y `git show` del commit anterior a la limpieza de V-03.03.
