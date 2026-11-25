# Version actual

Version actual del proyecto: `V-03.03`

Fecha de registro: 2026-11-25

## Fuentes de version

- Runtime backend: `Atlas Balance/Directory.Build.props` (`3.3.0` / `V-03.03`)
- Runtime frontend: `Atlas Balance/frontend/package.json` (`3.3.0` / `V-03.03`)
- Trazabilidad de paquete: `Atlas Balance/VERSION` (`V-03.03`)
- Documentacion de version: `Documentacion/Versiones/v-03.03.md`

El script `Atlas Balance/scripts/Check-VersionAlignment.ps1` verifica las fuentes de version y configuracion de release.

## Base anterior

- Version anterior: `V-03.02`
- Documentacion historica: `Documentacion/Versiones/v-03.02.md`

## Reglas

- Toda modificacion se registra bajo la version actual.
- Antes de implementar cambios, revisar los archivos de esta carpeta cuyo nombre empiece por `v` o `version`.
- Si se crea una version nueva, actualizar este archivo antes de cerrar la tarea.
- Si se pide subir a GitHub, crear una rama con el nombre de esta version y hacer push a esa rama.

## Origen de la version

La rama `V-03.03` parte de `main` en el commit `c57e53c` el 2026-11-25.
