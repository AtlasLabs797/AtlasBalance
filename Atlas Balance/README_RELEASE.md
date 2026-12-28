# Atlas Balance V-03.04 - release Windows x64

Este paquete es autonomo para servidor Windows: el frontend ya esta compilado, el backend y Watchdog van publicados self-contained y la base de datos se prepara desde el instalador.

El ZIP `main` de GitHub no sirve como instalador. Usa `AtlasBalance-V-03-04-win-x64.zip`; dentro deben existir `api\AtlasBalance.API.exe` y `watchdog\AtlasBalance.Watchdog.exe`.

## Actualizacion de una instalacion existente

- Comprueba la copia de PostgreSQL antes de actualizar. Al arrancar, la API traslada las claves de IA a Conexiones y elimina los valores anteriores. La creacion del indice de columnas extra bloquea temporalmente las escrituras en esa tabla.
- En Configuracion, abre la conexion de IA y pulsa «Actualizar modelos».
- En Usuarios, revisa quien debe confirmar lotes. Activa «Confirmar importaciones» para esas personas. En «Pendientes» aparecen tambien los lotes antiguos sin confirmar.

## Scripts de un clic

El lanzador canonico de cada operacion lleva el nombre en espanol. Los lanzadores en ingles son alias finos que delegan en el canonico y se pueden usar indistintamente.

- `Instalar Atlas Balance.cmd` (alias `install.cmd`): instala dependencias, prepara PostgreSQL, crea base de datos, copia API/Watchdog/frontend estatico, genera configuracion de produccion, servicios Windows y atajos. En modo directo genera certificado local; en modo reverse proxy deja TLS al proxy.
- `Actualizar Atlas Balance.cmd` (alias `update.cmd`): actualiza una instalacion existente, crea backup previo de PostgreSQL, conserva configuracion y deja que la API aplique migraciones al arrancar.
- `Atlas Balance.cmd`: arranca PostgreSQL gestionado, Watchdog y API en ese orden; el frontend se sirve desde la API. Opera por defecto sobre la instalacion que contiene el propio lanzador.
- `start.cmd`: mismo arranque que `Atlas Balance.cmd` (`scripts\start.ps1` -> `scripts\Launch-AtlasBalance.ps1`), pero apuntando por defecto a `C:\AtlasBalance`.
- `uninstall.cmd`: elimina servicios, reglas de firewall, atajos, claves de Data Protection, carpeta instalada y PostgreSQL gestionado si lo instalo Atlas Balance.

## Uso rapido

Ejecuta los `.cmd` con doble clic. Si Windows pide permisos de administrador, aceptalo; sin eso no se pueden crear servicios ni abrir firewall.

```powershell
& ".\Instalar Atlas Balance.cmd"
& ".\Atlas Balance.cmd"
& ".\Actualizar Atlas Balance.cmd"
.\uninstall.cmd
```

Por defecto la instalacion queda en `C:\AtlasBalance`. Para usar otra ruta:

```powershell
& ".\Instalar Atlas Balance.cmd" -InstallPath D:\AtlasBalance
& ".\Atlas Balance.cmd" -InstallPath D:\AtlasBalance
& ".\Actualizar Atlas Balance.cmd" -InstallPath D:\AtlasBalance
.\uninstall.cmd -InstallPath D:\AtlasBalance
```

## Base de datos

El requisito real es PostgreSQL 16+. PostgreSQL 17 es valido.

En Windows Server 2019, instala PostgreSQL manualmente si `winget` falla o no esta disponible. `winget` no es una base fiable para prometer instalacion "one click" en servidores limpios.

El instalador genera passwords fuertes y guarda las credenciales iniciales en:

```text
C:\AtlasBalance\config\INSTALL_CREDENTIALS_ONCE.txt
```

El directorio `config` queda restringido a Administrators/SYSTEM antes de escribir ese archivo. Guarda ese contenido en un gestor de passwords y borra el archivo despues del primer acceso. Si se queda en el servidor, quedan credenciales recuperables.

Si ya tienes PostgreSQL y quieres usarlo:

```powershell
& ".\Instalar Atlas Balance.cmd" -PostgresAdminPassword "PASSWORD_POSTGRES" -PostgresBinPath "C:\Program Files\PostgreSQL\17\bin"
```

No documentes passwords reales en tickets, docs ni chats.

Si reinstalas sobre una BD existente, las credenciales iniciales no se regeneran. Usa el admin ya creado o:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File ".\scripts\Reset-AdminPassword.ps1" -InstallPath C:\AtlasBalance -AdminEmail admin@atlasbalance.local -GeneratePassword
```

Ejecuta el reset como Administrador. Si usas `-GeneratePassword`, la password temporal queda en `C:\AtlasBalance\config\RESET_ADMIN_CREDENTIALS_ONCE.txt`.

Health check recomendado:

```powershell
curl.exe -k -v https://localhost/api/health
```

## Publicar por Internet con dominio propio

Para exponer la app en `https://balance.tudominio.com`, instala Atlas Balance detras de un proxy inverso. La API queda solo en loopback, la URL base se siembra con el dominio publico y el certificado lo gestiona el proxy:

```powershell
& ".\Instalar Atlas Balance.cmd" -InstallPath C:\AtlasBalance -UseReverseProxy -PublicHost balance.tudominio.com -InternalApiPort 5000 -PostgresAdminPassword "PASSWORD_POSTGRES" -PostgresBinPath "C:\Program Files\PostgreSQL\17\bin"
```

Despues configura el proxy para reenviar a `http://127.0.0.1:5000`. El paquete incluye `scripts\Caddyfile.example`:

```caddyfile
balance.tudominio.com {
    encode zstd gzip
    reverse_proxy 127.0.0.1:5000
}
```

En DNS, apunta el dominio al servidor. En firewall, deja abiertos solo `80/tcp` y `443/tcp` hacia Internet. PostgreSQL, Watchdog y el puerto interno de la API no se exponen.

## Actualizar una instalacion existente

Desde la carpeta descomprimida de este paquete:

```powershell
& ".\Actualizar Atlas Balance.cmd" -InstallPath C:\AtlasBalance
```

Si la instalacion ya tiene los scripts nuevos, tambien puedes lanzar desde la carpeta instalada apuntando al paquete:

```powershell
C:\AtlasBalance\Actualizar Atlas Balance.cmd -PackagePath C:\Temp\AtlasBalance-V-03-04-win-x64 -InstallPath C:\AtlasBalance
```

El actualizador crea backup previo, conserva configuracion, reemplaza API/Watchdog, actualiza scripts operativos instalados, actualiza `VERSION`/runtime y valida `/api/health` con `curl.exe -k`.

## Actualizacion desde la app

En `Configuracion > Sistema`, deja el repositorio:

```text
https://github.com/AtlasLabs797/AtlasBalance
```

`Verificar actualizacion` consulta el ultimo GitHub Release. `Actualizar ahora` descarga el asset `AtlasBalance-*-win-x64.zip`, lo valida, lo prepara en `C:\AtlasBalance\updates` y pide al Watchdog aplicar la API nueva.

Si marcas `Actualizar automaticamente desde GitHub`, la API revisa una vez al dia desde la hora UTC configurada y solicita al Watchdog la instalacion cuando detecta una version superior. Viene apagado por defecto para no reiniciar una instalacion productiva sin una decision explicita del admin.

El Watchdog crea backup PostgreSQL previo, rollback de binarios y health check posterior. Si no puede crear backup o la API no responde despues de actualizar, revierte o rechaza la operacion.

El ZIP online debe incluir digest SHA-256 del asset de GitHub y firma `.zip.sig`; ademas se rechazan paquetes demasiado grandes, con demasiadas entradas o con rutas fuera de la carpeta segura de extraccion.
