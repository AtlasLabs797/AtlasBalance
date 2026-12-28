# Version actual

Version actual del proyecto: `V-03.04`

Fecha de registro: 2026-12-26

## Fuentes de version

- Runtime backend: `Atlas Balance/Directory.Build.props` (`3.4.0` / `V-03.04`)
- Runtime frontend: `Atlas Balance/frontend/package.json` (`3.4.0` / `V-03.04`)
- Trazabilidad de paquete: `Atlas Balance/VERSION` (`V-03.04`)
- Documentacion de version: `Documentacion/Versiones/v-03.04.md`

El script `Atlas Balance/scripts/Check-VersionAlignment.ps1` verifica las fuentes de version y configuracion de release.

## Base anterior

- Version anterior: `V-03.03`
- Documentacion historica: `Documentacion/Versiones/v-03.03.md`

## Reglas

- Toda modificacion se registra bajo la version actual.
- Antes de implementar cambios, revisar los archivos de esta carpeta cuyo nombre empiece por `v` o `version`.
- Si se crea una version nueva, actualizar este archivo antes de cerrar la tarea.
- Si se pide subir a GitHub, crear una rama con el nombre de esta version y hacer push a esa rama.

## Origen de la version

La rama `V-03.04` parte de `main` en el commit `4ea5433` el 2026-12-26.
