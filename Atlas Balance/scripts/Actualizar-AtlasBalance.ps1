param(
    [string]$InstallPath = "C:\AtlasBalance",
    [string]$PackageRoot = "",
    [switch]$ElevatedUpdate,
    [switch]$SkipBackup,
    [switch]$PromptForDbOwnerCredentials,
    [string]$DbOwnerUser = "",
    # V-03.01 (P-UPGRADE): nombres de cuenta dedicada usados solo cuando la
    # instalacion detectada es legado (LocalSystem u otra cuenta que no
    # cumple las reglas actuales) y hay que migrarla. Mismos valores por
    # defecto que usa Instalar-AtlasBalance.ps1 en una instalacion nueva.
    [string]$ApiServiceAccount = "AtlasBalanceApiSvc",
    [string]$WatchdogServiceAccount = "AtlasBalanceWdogSvc"
)

$ErrorActionPreference = "Stop"
$serviceSecurityPath = Join-Path $PSScriptRoot "ServiceSecurity.ps1"
if (-not (Test-Path -LiteralPath $serviceSecurityPath)) {
    throw "No se encontro ServiceSecurity.ps1; se aborta para no actualizar una instalacion sin validar las identidades de sus servicios."
}
. $serviceSecurityPath
$ApiServiceName = "AtlasBalance.API"
$WatchdogServiceName = "AtlasBalance.Watchdog"

# StartName del servicio instalado, o $null si no se puede leer.
function Get-AtlasInstalledStartName {
    param([string]$Name)

    try {
        $service = Get-AtlasWindowsService -Name $Name
        if ($null -eq $service) { return $null }
        return [string]$service.StartName
    } catch {
        return $null
    }
}

function Test-IsAdmin {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Protect-RestrictedDirectory {
    param([string]$Path)

    New-Item -ItemType Directory -Path $Path -Force | Out-Null
    $acl = New-Object System.Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true, $false)
    $inheritance = [System.Security.AccessControl.InheritanceFlags]::ContainerInherit -bor [System.Security.AccessControl.InheritanceFlags]::ObjectInherit
    $propagation = [System.Security.AccessControl.PropagationFlags]::None
    foreach ($sid in @("S-1-5-32-544", "S-1-5-18")) {
        $identity = New-Object System.Security.Principal.SecurityIdentifier($sid)
        $rule = New-Object System.Security.AccessControl.FileSystemAccessRule($identity, "FullControl", $inheritance, $propagation, "Allow")
        $acl.AddAccessRule($rule)
    }

    Set-Acl -LiteralPath $Path -AclObject $acl -ErrorAction Stop
}

function Convert-SecureStringToPlain {
    param([Security.SecureString]$Value)

    if ($null -eq $Value) {
        return ""
    }

    $ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Value)
    try {
        return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr)
    } finally {
        [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr)
    }
}

# V-02-06 (RLS-SEC-01): generador local de secretos aleatorios criptograficos.
# Mantenido igual que New-RandomSecret del instalador para no acoplar
# dependencias. La funcion NO imprime ni devuelve el valor por stdout para
# evitar que quede en transcript/logs; el caller debe persistirlo y nunca
# devolverlo al usuario.
function New-RandomSecret {
    param([int]$Length)
    if ($Length -lt 32) { $Length = 32 }
    $bytes = New-Object byte[] $Length
    [System.Security.Cryptography.RandomNumberGenerator]::Fill($bytes)
    return [Convert]::ToBase64String($bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=').Substring(0, $Length)
}

function Get-RelativePathCompat {
    param([string]$BasePath, [string]$FullPath)

    $base = [IO.Path]::GetFullPath($BasePath).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
    $base = $base + [IO.Path]::DirectorySeparatorChar
    $path = [IO.Path]::GetFullPath($FullPath)

    if ($path.StartsWith($base, [StringComparison]::OrdinalIgnoreCase)) {
        return $path.Substring($base.Length)
    }

    return Split-Path -Leaf $FullPath
}

function Sync-DirectoryPreserveConfig {
    param(
        [string]$Source,
        [string]$Target
    )

    if (-not (Test-Path $Source)) {
        throw "No existe la carpeta origen: $Source"
    }

    New-Item -ItemType Directory -Path $Target -Force | Out-Null
    $sourceFiles = Get-ChildItem -LiteralPath $Source -Recurse -File
    $relativeFiles = New-Object "System.Collections.Generic.HashSet[string]" -ArgumentList ([StringComparer]::OrdinalIgnoreCase)

    foreach ($file in $sourceFiles) {
        $relative = Get-RelativePathCompat -BasePath $Source -FullPath $file.FullName
        [void]$relativeFiles.Add($relative)

        if ($relative -like "appsettings.Production.json" -and (Test-Path (Join-Path $Target $relative))) {
            continue
        }

        $destination = Join-Path $Target $relative
        New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $destination -Force
    }

    $targetFiles = Get-ChildItem -LiteralPath $Target -Recurse -File
    foreach ($file in $targetFiles) {
        $relative = Get-RelativePathCompat -BasePath $Target -FullPath $file.FullName
        if ($relativeFiles.Contains($relative)) {
            continue
        }
        if ($relative -like "appsettings*.json" -or $relative -like "logs\*") {
            continue
        }
        Remove-Item -LiteralPath $file.FullName -Force
    }
}

function Parse-ConnectionString {
    param([string]$ConnectionString)

    $map = @{}
    foreach ($part in $ConnectionString.Split(";")) {
        if ([string]::IsNullOrWhiteSpace($part) -or $part.IndexOf("=") -lt 0) {
            continue
        }

        $key = $part.Substring(0, $part.IndexOf("=")).Trim().ToLowerInvariant()
        $value = $part.Substring($part.IndexOf("=") + 1).Trim()
        $map[$key] = $value
    }

    return [ordered]@{
        Host = if ($map.ContainsKey("host")) { $map["host"] } else { "localhost" }
        Port = if ($map.ContainsKey("port")) { $map["port"] } else { "5432" }
        Database = if ($map.ContainsKey("database")) { $map["database"] } else { "atlas_balance" }
        Username = if ($map.ContainsKey("username")) { $map["username"] } elseif ($map.ContainsKey("user id")) { $map["user id"] } else { "atlas_balance_app" }
        Password = if ($map.ContainsKey("password")) { $map["password"] } else { "" }
        ApplicationName = if ($map.ContainsKey("application name")) { $map["application name"] } else { "" }
        MaximumPoolSize = if ($map.ContainsKey("maximum pool size")) { $map["maximum pool size"] } else { "" }
        MinimumPoolSize = if ($map.ContainsKey("minimum pool size")) { $map["minimum pool size"] } else { "" }
    }
}

function Get-ConfigValue {
    param([object]$Object, [string]$Name)

    if ($null -eq $Object) {
        return $null
    }

    $property = $Object.PSObject.Properties[$Name]
    if ($property) {
        return $property.Value
    }

    return $null
}

function Get-EnvironmentValue {
    param([string[]]$Names)

    foreach ($target in @(
        [EnvironmentVariableTarget]::Process,
        [EnvironmentVariableTarget]::User,
        [EnvironmentVariableTarget]::Machine
    )) {
        foreach ($name in $Names) {
            $value = [Environment]::GetEnvironmentVariable($name, $target)
            if (-not [string]::IsNullOrWhiteSpace($value)) {
                return $value
            }
        }
    }

    return ""
}

function Read-InstallCredentialValue {
    param([string]$InstallPath, [string]$LabelPrefix)

    $credentialsPath = Join-Path (Join-Path $InstallPath "config") "INSTALL_CREDENTIALS_ONCE.txt"
    if (-not (Test-Path -LiteralPath $credentialsPath)) {
        return ""
    }

    foreach ($line in Get-Content -LiteralPath $credentialsPath -ErrorAction SilentlyContinue) {
        if ($line -like "$LabelPrefix*") {
            $separator = $line.IndexOf(":")
            if ($separator -ge 0) {
                return $line.Substring($separator + 1).Trim()
            }
        }
    }

    return ""
}

function New-OwnerConnection {
    param(
        [object]$BaseConnection,
        [object]$WatchdogSettings,
        [string]$OwnerUser,
        [string]$OwnerPassword,
        [string]$Source
    )

    $dbHost = Get-ConfigValue -Object $WatchdogSettings -Name "DbHost"
    $dbPort = Get-ConfigValue -Object $WatchdogSettings -Name "DbPort"
    $dbName = Get-ConfigValue -Object $WatchdogSettings -Name "DbName"

    return [ordered]@{
        Host = if ([string]::IsNullOrWhiteSpace([string]$dbHost)) { $BaseConnection.Host } else { [string]$dbHost }
        Port = if ([string]::IsNullOrWhiteSpace([string]$dbPort)) { $BaseConnection.Port } else { [string]$dbPort }
        Database = if ([string]::IsNullOrWhiteSpace([string]$dbName)) { $BaseConnection.Database } else { [string]$dbName }
        Username = [string]$OwnerUser
        Password = [string]$OwnerPassword
        Source = $Source
    }
}

function Get-ExplicitOwnerCredentials {
    $ownerUser = $DbOwnerUser
    if ([string]::IsNullOrWhiteSpace($ownerUser)) {
        $ownerUser = Get-EnvironmentValue -Names @("ATLAS_DB_OWNER_USER", "ATLAS_BALANCE_DB_OWNER_USER")
    }

    $ownerPassword = Get-EnvironmentValue -Names @("ATLAS_DB_OWNER_PASSWORD", "ATLAS_BALANCE_DB_OWNER_PASSWORD")
    if (-not [string]::IsNullOrWhiteSpace($ownerUser) -and
        -not [string]::IsNullOrWhiteSpace($ownerPassword)) {
        return [ordered]@{
            Username = [string]$ownerUser
            Password = [string]$ownerPassword
            Source = "param/env owner credentials"
        }
    }

    return $null
}

function Get-InstallFileOwnerCredentials {
    param([string]$InstallPath)

    $ownerUser = Read-InstallCredentialValue -InstallPath $InstallPath -LabelPrefix "Usuario DB migraci"
    $ownerPassword = Read-InstallCredentialValue -InstallPath $InstallPath -LabelPrefix "Password DB migraci"
    if (-not [string]::IsNullOrWhiteSpace($ownerUser) -and
        -not [string]::IsNullOrWhiteSpace($ownerPassword)) {
        return [ordered]@{
            Username = [string]$ownerUser
            Password = [string]$ownerPassword
            Source = "INSTALL_CREDENTIALS_ONCE.txt"
        }
    }

    return $null
}

function Request-OwnerCredentials {
    if (-not $PromptForDbOwnerCredentials) {
        return $null
    }

    $ownerUser = $DbOwnerUser
    if ([string]::IsNullOrWhiteSpace($ownerUser)) {
        $enteredUser = Read-Host "Usuario PostgreSQL owner/migracion [atlas_balance_owner]"
        $ownerUser = if ([string]::IsNullOrWhiteSpace($enteredUser)) { "atlas_balance_owner" } else { $enteredUser.Trim() }
    }

    $ownerPassword = Convert-SecureStringToPlain (Read-Host "Password PostgreSQL owner/migracion" -AsSecureString)
    if (-not [string]::IsNullOrWhiteSpace($ownerUser) -and
        -not [string]::IsNullOrWhiteSpace($ownerPassword)) {
        return [ordered]@{
            Username = [string]$ownerUser
            Password = [string]$ownerPassword
            Source = "interactive owner credentials"
        }
    }

    return $null
}

function Resolve-BackupConnection {
    param(
        [object]$ApiConfig,
        [object]$WatchdogConfig,
        [string]$InstallPath
    )

    $connectionStrings = Get-ConfigValue -Object $ApiConfig -Name "ConnectionStrings"
    $migrationConnection = Get-ConfigValue -Object $connectionStrings -Name "MigrationConnection"
    if (-not [string]::IsNullOrWhiteSpace([string]$migrationConnection)) {
        $connection = Parse-ConnectionString -ConnectionString ([string]$migrationConnection)
        $connection["Source"] = "MigrationConnection"
        return $connection
    }

    $environmentMigrationConnection = Get-EnvironmentValue -Names @("ATLAS_DB_MIGRATION_CONNECTION", "ATLAS_BALANCE_MIGRATION_CONNECTION")
    if (-not [string]::IsNullOrWhiteSpace([string]$environmentMigrationConnection)) {
        $connection = Parse-ConnectionString -ConnectionString ([string]$environmentMigrationConnection)
        $connection["Source"] = "environment MigrationConnection"
        return $connection
    }

    $defaultConnectionRaw = Get-ConfigValue -Object $connectionStrings -Name "DefaultConnection"
    if ([string]::IsNullOrWhiteSpace([string]$defaultConnectionRaw)) {
        throw "appsettings.Production.json no contiene ConnectionStrings:DefaultConnection."
    }

    $defaultConnection = Parse-ConnectionString -ConnectionString ([string]$defaultConnectionRaw)
    $watchdogSettings = Get-ConfigValue -Object $WatchdogConfig -Name "WatchdogSettings"

    $explicitOwner = Get-ExplicitOwnerCredentials
    if ($null -ne $explicitOwner) {
        return New-OwnerConnection `
            -BaseConnection $defaultConnection `
            -WatchdogSettings $watchdogSettings `
            -OwnerUser $explicitOwner.Username `
            -OwnerPassword $explicitOwner.Password `
            -Source $explicitOwner.Source
    }

    $ownerUser = Get-ConfigValue -Object $watchdogSettings -Name "DbOwnerUser"
    $ownerPassword = Get-ConfigValue -Object $watchdogSettings -Name "DbOwnerPassword"

    if (-not [string]::IsNullOrWhiteSpace([string]$ownerUser) -and
        -not [string]::IsNullOrWhiteSpace([string]$ownerPassword)) {
        return New-OwnerConnection `
            -BaseConnection $defaultConnection `
            -WatchdogSettings $watchdogSettings `
            -OwnerUser ([string]$ownerUser) `
            -OwnerPassword ([string]$ownerPassword) `
            -Source "WatchdogSettings.DbOwnerUser"
    }

    $installFileOwner = Get-InstallFileOwnerCredentials -InstallPath $InstallPath
    if ($null -ne $installFileOwner) {
        return New-OwnerConnection `
            -BaseConnection $defaultConnection `
            -WatchdogSettings $watchdogSettings `
            -OwnerUser $installFileOwner.Username `
            -OwnerPassword $installFileOwner.Password `
            -Source $installFileOwner.Source
    }

    $promptOwner = Request-OwnerCredentials
    if ($null -ne $promptOwner) {
        return New-OwnerConnection `
            -BaseConnection $defaultConnection `
            -WatchdogSettings $watchdogSettings `
            -OwnerUser $promptOwner.Username `
            -OwnerPassword $promptOwner.Password `
            -Source $promptOwner.Source
    }

    $defaultConnection["Source"] = "DefaultConnection"
    return $defaultConnection
}

# V-02-06 (BACKUP-02): devuelve una cadena de conexion owner completa o vacia,
# reutilizando la misma cascada que Resolve-BackupConnection. Solo se usa para
# rellenar appsettings.Production.json cuando el operador nunca configuro
# ConnectionStrings:MigrationConnection. No imprime credenciales.
function Resolve-MigrationConnectionForConfig {
    param([string]$ApiConfigPath)

    if (-not (Test-Path -LiteralPath $ApiConfigPath)) {
        return ""
    }

    $apiConfig = Read-JsonFile -Path $ApiConfigPath
    $watchdogPath = Join-Path (Split-Path -Parent $ApiConfigPath) "..\watchdog\appsettings.Production.json"
    $watchdogPath = [IO.Path]::GetFullPath($watchdogPath)
    $watchdogConfig = if (Test-Path -LiteralPath $watchdogPath) { Read-JsonFile -Path $watchdogPath } else { [pscustomobject]@{} }
    $installPath = Split-Path -Parent (Split-Path -Parent $ApiConfigPath)

    try {
        $ownerConn = Resolve-BackupConnection `
            -ApiConfig $apiConfig `
            -WatchdogConfig $watchdogConfig `
            -InstallPath $installPath
    } catch {
        return ""
    }

    if (-not $ownerConn -or $ownerConn.Source -eq "DefaultConnection") {
        return ""
    }

    # V-02.09 (fix): $host es una variable automatica readonly de PowerShell;
    # asignarla lanza un error terminante y mataba la actualizacion en
    # instalaciones legacy sin MigrationConnection configurada.
    $pgHost = [string]$ownerConn.Host
    $port = if ([int]$ownerConn.Port -gt 0) { [int]$ownerConn.Port } else { 5432 }
    $database = [string]$ownerConn.Database
    $user = [string]$ownerConn.Username
    $password = [string]$ownerConn.Password
    if ([string]::IsNullOrWhiteSpace($user) -or [string]::IsNullOrWhiteSpace($password) -or [string]::IsNullOrWhiteSpace($database)) {
        return ""
    }

    # sslmode=require si el host no es localhost/127.0.0.1, igual que el
    # instalador. Mantener consistencia para que la API y el actualizador
    # usen el mismo modo SSL.
    $sslMode = if ($pgHost -eq "localhost" -or $pgHost -eq "127.0.0.1") { "" } else { ";sslmode=require" }
    $applicationName = if ([string]::IsNullOrWhiteSpace($ownerConn.ApplicationName)) { "AtlasBalance.Migrate" } else { $ownerConn.ApplicationName }
    $maximumPoolSize = if ([string]::IsNullOrWhiteSpace($ownerConn.MaximumPoolSize)) { "4" } else { $ownerConn.MaximumPoolSize }
    $minimumPoolSize = if ([string]::IsNullOrWhiteSpace($ownerConn.MinimumPoolSize)) { "0" } else { $ownerConn.MinimumPoolSize }
    return "Host=$pgHost;Port=$port;Database=$database;Username=$user;Password=$password$sslMode;Application Name=$applicationName;Maximum Pool Size=$maximumPoolSize;Minimum Pool Size=$minimumPoolSize"
}

function Find-PostgresDump {
    param([string]$ConfiguredBinPath)

    if (-not [string]::IsNullOrWhiteSpace($ConfiguredBinPath)) {
        $candidate = Join-Path $ConfiguredBinPath "pg_dump.exe"
        if (Test-Path $candidate) {
            return $candidate
        }
    }

    $command = Get-Command "pg_dump.exe" -ErrorAction SilentlyContinue
    if ($command) {
        return $command.Source
    }

    foreach ($candidateBin in @(
        "C:\Program Files\PostgreSQL\18\bin",
        "C:\Program Files\PostgreSQL\17\bin",
        "C:\Program Files\PostgreSQL\16\bin",
        "C:\Program Files\PostgreSQL\15\bin",
        "C:\Program Files\PostgreSQL\16\bin"
    )) {
        $candidate = Join-Path $candidateBin "pg_dump.exe"
        if (Test-Path $candidate) {
            return $candidate
        }
    }

    return ""
}

function Stop-ServiceIfExists {
    param([string]$Name)

    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($service -and $service.Status -ne "Stopped") {
        Stop-Service -Name $Name -Force
        $service.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(45))
    }
}

function Start-ServiceIfExists {
    param([string]$Name)

    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if ($service -and $service.Status -ne "Running") {
        Start-Service -Name $Name
        $service.WaitForStatus("Running", [TimeSpan]::FromSeconds(45))
    }
}

function Set-ServiceBinaryPathIfExists {
    param(
        [string]$Name,
        [string]$ExePath
    )

    $service = Get-Service -Name $Name -ErrorAction SilentlyContinue
    if (-not $service) {
        return
    }

    $quotedPath = '"' + $ExePath + '"'
    $result = & sc.exe config $Name binPath= $quotedPath
    if ($LASTEXITCODE -ne 0) {
        throw "No se pudo actualizar la ruta binaria del servicio $Name. sc.exe devolvio $LASTEXITCODE. $result"
    }
}

function Read-RuntimeConfig {
    param([string]$BasePath)

    $runtimePath = Join-Path $BasePath "atlas-balance.runtime.json"
    if (-not (Test-Path $runtimePath)) {
        return $null
    }

    try {
        return Get-Content -LiteralPath $runtimePath -Raw | ConvertFrom-Json
    } catch {
        return $null
    }
}

function Start-ManagedPostgresIfNeeded {
    param([object]$Runtime)

    if (-not $Runtime -or
        -not $Runtime.ManagedPostgres -or
        [string]::IsNullOrWhiteSpace([string]$Runtime.PostgresServiceName)) {
        return
    }

    Start-ServiceIfExists -Name ([string]$Runtime.PostgresServiceName)
    Start-Sleep -Seconds 2
}

function Backup-Database {
    param(
        [object]$ApiConfig,
        [object]$WatchdogConfig,
        [string]$Version
    )

    $connection = Resolve-BackupConnection -ApiConfig $ApiConfig -WatchdogConfig $WatchdogConfig -InstallPath $InstallPath
    $pgDump = Find-PostgresDump -ConfiguredBinPath $WatchdogConfig.WatchdogSettings.PostgresBinPath
    if ([string]::IsNullOrWhiteSpace($pgDump)) {
        throw "No se encontro pg_dump.exe. No actualizo sin backup."
    }

    $backupDir = Join-Path $InstallPath "backups"
    New-Item -ItemType Directory -Path $backupDir -Force | Out-Null
    $safeVersion = $Version.Replace(":", "-").Replace("/", "-").Replace("\", "-")
    $backupPath = Join-Path $backupDir ("pre_update_{0}_{1}.dump" -f $safeVersion, (Get-Date -Format "yyyyMMdd_HHmmss"))

    $previousPassword = $env:PGPASSWORD
    $env:PGPASSWORD = $connection.Password
    try {
        & $pgDump `
            "-h" $connection.Host `
            "-p" $connection.Port `
            "-U" $connection.Username `
            "-F" "c" `
            "-b" `
            "-v" `
            "-f" $backupPath `
            $connection.Database

        if ($LASTEXITCODE -ne 0) {
            if ($connection.Source -eq "DefaultConnection") {
                throw "pg_dump devolvio codigo $LASTEXITCODE. No hay MigrationConnection ni credenciales owner/migracion disponibles. Ejecuta update.cmd -PromptForDbOwnerCredentials o define ATLAS_DB_MIGRATION_CONNECTION antes de actualizar. El usuario runtime puede quedar bloqueado por RLS y no sirve para un backup completo."
            }

            throw "pg_dump devolvio codigo $LASTEXITCODE usando $($connection.Source)"
        }
    } finally {
        $env:PGPASSWORD = $previousPassword
    }

    return $backupPath
}

function Read-JsonFile {
    param([string]$Path)
    return Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
}

function Write-JsonFile {
    param([object]$Value, [string]$Path)

    $json = $Value | ConvertTo-Json -Depth 20
    Set-Content -LiteralPath $Path -Value $json -Encoding UTF8
}

function Ensure-JsonObjectProperty {
    param([object]$Object, [string]$Name)

    if (-not ($Object.PSObject.Properties.Name -contains $Name) -or $null -eq $Object.$Name) {
        $Object | Add-Member -NotePropertyName $Name -NotePropertyValue ([pscustomobject]@{}) -Force
    }
}

function Set-JsonDefault {
    param(
        [object]$Object,
        [string]$Name,
        [object]$Value,
        [switch]$ReplaceBlank
    )

    $hasProperty = $Object.PSObject.Properties.Name -contains $Name
    if (-not $hasProperty) {
        $Object | Add-Member -NotePropertyName $Name -NotePropertyValue $Value -Force
        return $true
    }

    if ($ReplaceBlank -and $Object.$Name -is [string] -and [string]::IsNullOrWhiteSpace([string]$Object.$Name)) {
        $Object.$Name = $Value
        return $true
    }

    return $false
}

# V-02.09: migra WatchdogSettings:ApiHealthUrl de /api/health (liveness) a
# /api/health/functional. Set-JsonDefault no sobreescribe valores presentes y
# las instalaciones existentes ya traen la URL antigua escrita por el
# instalador: sin esta migracion seguirian verificando solo liveness, con lo
# que una actualizacion que dejara el login roto con proceso vivo daria SUCCESS.
function Update-JsonHealthUrlToFunctional {
    param([object]$Object)

    $hasProperty = $Object.PSObject.Properties.Name -contains "ApiHealthUrl"
    if (-not $hasProperty) {
        return $false
    }
    $current = [string]$Object.ApiHealthUrl
    if ([string]::IsNullOrWhiteSpace($current) -or $current -notmatch '/api/health$') {
        return $false
    }
    $Object.ApiHealthUrl = ($current -replace '/api/health$', '/api/health/functional')
    return $true
}

function Get-PackagedReleasePublicKey {
    param([string]$ApiSource)

    # El paquete NO incluye appsettings.Production.json.template (los csproj lo
    # excluyen de publish a proposito), asi que normalmente se cae a la clave
    # embebida. No se copia la clave de la config instalada de la API: el
    # Watchdog verifica las firmas con su propia clave y no debe heredarla de
    # un fichero que la API lee. Set-JsonDefault -ReplaceBlank respeta una
    # clave ya configurada, asi que una clave personalizada no se pisa.
    $templatePath = Join-Path $ApiSource "appsettings.Production.json.template"
    if (Test-Path -LiteralPath $templatePath) {
        try {
            $template = Read-JsonFile -Path $templatePath
            $packagedKey = [string]$template.UpdateSecurity.ReleaseSigningPublicKeyPem
            if (-not [string]::IsNullOrWhiteSpace($packagedKey)) { return $packagedKey }
        } catch {
            # Plantilla ilegible: se usa la clave embebida.
        }
    }

    return Get-AtlasDefaultReleaseSigningPublicKeyPem
}

function Update-ProductionConfigDefaults {
    param(
        [string]$ApiConfigPath,
        [string]$WatchdogConfigPath,
        [string]$ApiSource,
        [string]$InstallPath,
        [object]$Runtime
    )

    $changed = $false
    $apiConfig = Read-JsonFile -Path $ApiConfigPath
    Ensure-JsonObjectProperty -Object $apiConfig -Name "Security"
    Ensure-JsonObjectProperty -Object $apiConfig -Name "App"
    Ensure-JsonObjectProperty -Object $apiConfig -Name "Ia"
    Ensure-JsonObjectProperty -Object $apiConfig -Name "ForwardedHeaders"
    Ensure-JsonObjectProperty -Object $apiConfig -Name "WatchdogSettings"
    Ensure-JsonObjectProperty -Object $apiConfig -Name "GitHubSettings"
    Ensure-JsonObjectProperty -Object $apiConfig -Name "UpdateSecurity"
    Ensure-JsonObjectProperty -Object $apiConfig -Name "DataProtection"

    # V-02-06 (BACKUP-02): persistir ConnectionStrings:MigrationConnection
    # cuando el operador la dejo vacia en una instalacion legacy. Solo se
    # rellena si se ha podido resolver un owner por las vias ya existentes
    # (MigrationConnection > env > INSTALL_CREDENTIALS_ONCE > prompt > runtime).
    # La cadena nunca se imprime; se escribe atomica y protege via la ACL
    # que el instalador ya aplica al appsettings de produccion.
    $ownerResolved = Resolve-MigrationConnectionForConfig -ApiConfigPath $ApiConfigPath
    Ensure-JsonObjectProperty -Object $apiConfig -Name "ConnectionStrings"
    Ensure-JsonObjectProperty -Object $apiConfig.ConnectionStrings -Name "MigrationConnection"
    $existingMigration = [string]$apiConfig.ConnectionStrings.MigrationConnection
    if ([string]::IsNullOrWhiteSpace($existingMigration) -and -not [string]::IsNullOrWhiteSpace($ownerResolved)) {
        $apiConfig.ConnectionStrings.MigrationConnection = $ownerResolved
        $changed = $true
        Write-Host "ConnectionStrings:MigrationConnection regenerado en appsettings.Production.json (no se imprime)." -ForegroundColor Cyan
    }

    $useReverseProxy = $Runtime -and $Runtime.UseReverseProxy
    $apiPort = if ($Runtime -and $Runtime.ApiPort) { [int]$Runtime.ApiPort } else { 443 }
    $internalApiPort = if ($Runtime -and $Runtime.InternalApiPort) { [int]$Runtime.InternalApiPort } else { 5000 }
    $apiHealthUrl = if ($useReverseProxy) { "http://localhost:$internalApiPort/api/health" } elseif ($apiPort -eq 443) { "https://localhost/api/health" } else { "https://localhost`:$apiPort/api/health" }
    # V-02.09: el Watchdog debe golpear la sonda funcional, no liveness.
    $apiFunctionalHealthUrl = $apiHealthUrl -replace '/api/health$', '/api/health/functional'
    $appBaseUrl = if ($Runtime -and $Runtime.AppUrl) { [string]$Runtime.AppUrl } else { "" }
    $publicKey = Get-PackagedReleasePublicKey -ApiSource $ApiSource

    $changed = (Set-JsonDefault -Object $apiConfig.Security -Name "RequireMfaForWebUsers" -Value $true) -or $changed

    # V-02-06 (RLS-SEC-01): persistir Security:RlsContextSecret si la
    # instalacion viene de versiones anteriores que no lo generaban. Solo se
    # escribe cuando esta vacio; nunca se rota ni se imprime. El valor se
    # queda dentro del mismo appsettings al que ya tienen acceso Administradores
    # y SYSTEM. Mantenemos el JWT y el secreto RLS siempre distintos.
    $rlsHasProperty = $apiConfig.Security.PSObject.Properties.Name -contains "RlsContextSecret"
    $rlsCurrent = if ($rlsHasProperty) { [string]$apiConfig.Security.RlsContextSecret } else { "" }
    $jwtCurrent = [string]$apiConfig.JwtSettings.Secret
    $needsRls = [string]::IsNullOrWhiteSpace($rlsCurrent) `
        -or $rlsCurrent -eq $jwtCurrent `
        -or $rlsCurrent.Length -lt 32
    if ($needsRls -and -not [string]::IsNullOrWhiteSpace($jwtCurrent)) {
        $newSecret = New-RandomSecret 64
        if ($rlsHasProperty) {
            $apiConfig.Security.RlsContextSecret = $newSecret
        } else {
            $apiConfig.Security | Add-Member -NotePropertyName "RlsContextSecret" -NotePropertyValue $newSecret -Force
        }
        $changed = $true
        Write-Host "Security:RlsContextSecret generado y persistido en appsettings.Production.json (no se imprime)." -ForegroundColor Cyan
    } elseif (-not $needsRls) {
        # Asegurar que la clave existe aun cuando ya estaba rellenada (defensivo
        # para upgrades que borraron la entrada manualmente).
        if (-not $rlsHasProperty) {
            $newSecret = New-RandomSecret 64
            $apiConfig.Security | Add-Member -NotePropertyName "RlsContextSecret" -NotePropertyValue $newSecret -Force
            $changed = $true
        }
    }
    # V-02.07: misma politica para Security:AuditSigningKey, la clave con la que
    # se firma cada fila de AUDITORIAS. Solo se genera si falta o es debil; NUNCA
    # se rota en una actualizacion, porque rotarla invalidaria la verificacion de
    # todas las filas ya firmadas y /api/auditoria/integridad las reportaria como
    # no verificables. Tambien se exige distinta de JWT y de RLS: si coincidiera,
    # comprometer cualquiera de las dos permitiria forjar auditoria.
    $auditHasProperty = $apiConfig.Security.PSObject.Properties.Name -contains "AuditSigningKey"
    $auditCurrent = if ($auditHasProperty) { [string]$apiConfig.Security.AuditSigningKey } else { "" }
    $rlsEffective = [string]$apiConfig.Security.RlsContextSecret
    $needsAuditKey = [string]::IsNullOrWhiteSpace($auditCurrent) `
        -or $auditCurrent -eq $jwtCurrent `
        -or $auditCurrent -eq $rlsEffective `
        -or $auditCurrent.Length -lt 32
    if ($needsAuditKey) {
        $newAuditKey = New-RandomSecret 64
        if ($auditHasProperty) {
            $apiConfig.Security.AuditSigningKey = $newAuditKey
        } else {
            $apiConfig.Security | Add-Member -NotePropertyName "AuditSigningKey" -NotePropertyValue $newAuditKey -Force
        }
        $changed = $true
        Write-Host "Security:AuditSigningKey generado y persistido en appsettings.Production.json (no se imprime)." -ForegroundColor Cyan
        Write-Host "  Las filas de AUDITORIAS anteriores a esta actualizacion no llevan firma: se reportan como 'sin firma', no como manipuladas." -ForegroundColor DarkGray
    }

    $changed = (Set-JsonDefault -Object $apiConfig.Security -Name "MirrorToWindowsEventLog" -Value $true) -or $changed

    if (-not [string]::IsNullOrWhiteSpace($appBaseUrl)) {
        $changed = (Set-JsonDefault -Object $apiConfig.App -Name "BaseUrl" -Value $appBaseUrl) -or $changed
    }
    $changed = (Set-JsonDefault -Object $apiConfig.Ia -Name "UseSystemProxy" -Value $false) -or $changed
    $changed = (Set-JsonDefault -Object $apiConfig.Ia -Name "ProxyUrl" -Value "") -or $changed
    $changed = (Set-JsonDefault -Object $apiConfig.ForwardedHeaders -Name "KnownProxies" -Value @()) -or $changed
    $changed = (Set-JsonDefault -Object $apiConfig.ForwardedHeaders -Name "KnownNetworks" -Value @()) -or $changed
    $changed = (Set-JsonDefault -Object $apiConfig.WatchdogSettings -Name "UpdateSourceRoot" -Value (Join-Path $InstallPath "updates")) -or $changed
    $changed = (Set-JsonDefault -Object $apiConfig.WatchdogSettings -Name "UpdateInstallPath" -Value $InstallPath) -or $changed
    $changed = (Set-JsonDefault -Object $apiConfig.WatchdogSettings -Name "UpdateTargetPath" -Value (Join-Path $InstallPath "api")) -or $changed
    $changed = (Set-JsonDefault -Object $apiConfig.WatchdogSettings -Name "RequireDatabaseBackupBeforeUpdate" -Value $true) -or $changed
    $changed = (Set-JsonDefault -Object $apiConfig.WatchdogSettings -Name "RequireHealthCheckAfterUpdate" -Value $true) -or $changed
    $changed = (Set-JsonDefault -Object $apiConfig.WatchdogSettings -Name "ApiHealthUrl" -Value $apiFunctionalHealthUrl) -or $changed
    $changed = (Update-JsonHealthUrlToFunctional -Object $apiConfig.WatchdogSettings) -or $changed
    $changed = (Set-JsonDefault -Object $apiConfig.GitHubSettings -Name "UpdateToken" -Value "") -or $changed
    if (-not [string]::IsNullOrWhiteSpace($publicKey)) {
        $changed = (Set-JsonDefault -Object $apiConfig.UpdateSecurity -Name "ReleaseSigningPublicKeyPem" -Value $publicKey -ReplaceBlank) -or $changed
    }
    $changed = (Set-JsonDefault -Object $apiConfig.DataProtection -Name "KeysPath" -Value "C:\ProgramData\AtlasBalance\keys") -or $changed

    if ($changed) {
        Write-JsonFile -Value $apiConfig -Path $ApiConfigPath
        Write-Host "Config API actualizada con claves no secretas faltantes." -ForegroundColor Cyan
    }

    if (Test-Path -LiteralPath $WatchdogConfigPath) {
        $watchdogChanged = $false
        $watchdogConfig = Read-JsonFile -Path $WatchdogConfigPath
        Ensure-JsonObjectProperty -Object $watchdogConfig -Name "WatchdogSettings"
        Ensure-JsonObjectProperty -Object $watchdogConfig -Name "UpdateSecurity"
        $watchdogChanged = (Set-JsonDefault -Object $watchdogConfig.WatchdogSettings -Name "UpdateSourceRoot" -Value (Join-Path $InstallPath "updates")) -or $watchdogChanged
        $watchdogChanged = (Set-JsonDefault -Object $watchdogConfig.WatchdogSettings -Name "UpdateInstallPath" -Value $InstallPath) -or $watchdogChanged
        $watchdogChanged = (Set-JsonDefault -Object $watchdogConfig.WatchdogSettings -Name "UpdateTargetPath" -Value (Join-Path $InstallPath "api")) -or $watchdogChanged
        $watchdogChanged = (Set-JsonDefault -Object $watchdogConfig.WatchdogSettings -Name "RequireDatabaseBackupBeforeUpdate" -Value $true) -or $watchdogChanged
        $watchdogChanged = (Set-JsonDefault -Object $watchdogConfig.WatchdogSettings -Name "RequireHealthCheckAfterUpdate" -Value $true) -or $watchdogChanged
        $watchdogChanged = (Set-JsonDefault -Object $watchdogConfig.WatchdogSettings -Name "ApiHealthUrl" -Value $apiFunctionalHealthUrl) -or $watchdogChanged
        $watchdogChanged = (Update-JsonHealthUrlToFunctional -Object $watchdogConfig.WatchdogSettings) -or $watchdogChanged
        # V-03.01: con la cuenta dedicada, la raiz de instalacion y
        # %ProgramData% no son escribibles por el Watchdog. Logs y estado van
        # a los directorios propios que prepara Protect-AtlasInstallTree.
        $watchdogChanged = (Set-JsonDefault -Object $watchdogConfig.WatchdogSettings -Name "LogDirectory" -Value (Join-Path $InstallPath "watchdog\logs")) -or $watchdogChanged
        $newStateFile = Join-Path $InstallPath "state\watchdog-state.json"
        $legacyStateFile = Join-Path $InstallPath "watchdog-state.json"
        $currentStateFile = [string](Get-ConfigValue -Object $watchdogConfig.WatchdogSettings -Name "StateFilePath")
        if ([string]::IsNullOrWhiteSpace($currentStateFile) -or [string]::Equals($currentStateFile, $legacyStateFile, [StringComparison]::OrdinalIgnoreCase)) {
            $watchdogConfig.WatchdogSettings | Add-Member -NotePropertyName "StateFilePath" -NotePropertyValue $newStateFile -Force
            $watchdogChanged = $true
        }
        if (-not [string]::IsNullOrWhiteSpace($publicKey)) {
            $watchdogChanged = (Set-JsonDefault -Object $watchdogConfig.UpdateSecurity -Name "ReleaseSigningPublicKeyPem" -Value $publicKey -ReplaceBlank) -or $watchdogChanged
        }
        if ($watchdogChanged) {
            Write-JsonFile -Value $watchdogConfig -Path $WatchdogConfigPath
            Write-Host "Config Watchdog actualizada con claves no secretas faltantes." -ForegroundColor Cyan
        }
    }
}

function Restore-UpdatedBinaries {
    param(
        [string]$RollbackRoot,
        [string]$InstallPath,
        [string]$ApiTarget,
        [string]$WatchdogTarget
    )

    # V-02.08 (fix): copia con reintento. Antes, un DLL bloqueado durante el
    # borrado dejaba una mezcla viejo/nuevo silenciosa (SilentlyContinue) y
    # el propio rollback restauraba a medias.
    function Copy-RollbackTree {
        param([string]$From, [string]$To)

        for ($attempt = 1; $attempt -le 2; $attempt++) {
            Remove-Item -LiteralPath $To -Recurse -Force -ErrorAction SilentlyContinue
            try {
                Copy-Item -LiteralPath $From -Destination $To -Recurse -Force -ErrorAction Stop
                return
            } catch {
                if ($attempt -eq 2) { throw }
                Write-Warning "Copia de rollback bloqueada ($($_.Exception.Message)); reintento en 3 segundos."
                Start-Sleep -Seconds 3
            }
        }
    }

    Write-Warning "Health check fallido. Restaurando binarios anteriores desde $RollbackRoot."
    Stop-ServiceIfExists -Name $ApiServiceName
    Stop-ServiceIfExists -Name $WatchdogServiceName

    if (Test-Path -LiteralPath (Join-Path $RollbackRoot "api")) {
        Copy-RollbackTree -From (Join-Path $RollbackRoot "api") -To $ApiTarget
        if (-not (Test-Path (Join-Path $ApiTarget "AtlasBalance.API.exe"))) {
            throw "El rollback no restauro AtlasBalance.API.exe; revisa $ApiTarget manualmente desde $RollbackRoot."
        }
    }
    if (Test-Path -LiteralPath (Join-Path $RollbackRoot "watchdog")) {
        Copy-RollbackTree -From (Join-Path $RollbackRoot "watchdog") -To $WatchdogTarget
        if (-not (Test-Path (Join-Path $WatchdogTarget "AtlasBalance.Watchdog.exe"))) {
            throw "El rollback no restauro AtlasBalance.Watchdog.exe; revisa $WatchdogTarget manualmente desde $RollbackRoot."
        }
    }
    Copy-IfExists -Source (Join-Path $RollbackRoot "VERSION") -Destination (Join-Path $InstallPath "VERSION")
    Copy-IfExists -Source (Join-Path $RollbackRoot "atlas-balance.runtime.json") -Destination (Join-Path $InstallPath "atlas-balance.runtime.json")

    Set-ServiceBinaryPathIfExists -Name $WatchdogServiceName -ExePath (Join-Path $WatchdogTarget "AtlasBalance.Watchdog.exe")
    Set-ServiceBinaryPathIfExists -Name $ApiServiceName -ExePath (Join-Path $ApiTarget "AtlasBalance.API.exe")
    Start-ServiceIfExists -Name $WatchdogServiceName
    Start-ServiceIfExists -Name $ApiServiceName
}

function Read-PackageVersion {
    param([string]$PackageRoot)

    $versionPath = Join-Path $PackageRoot "VERSION"
    if (Test-Path $versionPath) {
        return (Get-Content -LiteralPath $versionPath -Raw).Trim()
    }
    return "desconocida"
}

function Copy-IfExists {
    param([string]$Source, [string]$Destination)

    if (Test-Path $Source) {
        New-Item -ItemType Directory -Path (Split-Path -Parent $Destination) -Force | Out-Null
        Copy-Item -LiteralPath $Source -Destination $Destination -Force
    }
}

$packageRoot = if ([string]::IsNullOrWhiteSpace($PackageRoot)) {
    Split-Path -Parent $PSScriptRoot
} else {
    [IO.Path]::GetFullPath($PackageRoot)
}
$apiSource = Join-Path $packageRoot "api"
$watchdogSource = Join-Path $packageRoot "watchdog"
$apiTarget = Join-Path $InstallPath "api"
$watchdogTarget = Join-Path $InstallPath "watchdog"

if (-not (Test-Path (Join-Path $apiSource "AtlasBalance.API.exe")) -or
    -not (Test-Path (Join-Path $watchdogSource "AtlasBalance.Watchdog.exe"))) {
    throw "Esta carpeta no es el paquete de actualizacion. Ejecuta update.cmd desde la carpeta descomprimida que contiene api\AtlasBalance.API.exe, watchdog\AtlasBalance.Watchdog.exe y scripts."
}
if (-not (Test-Path (Join-Path $apiTarget "appsettings.Production.json"))) {
    throw "No se encontro una instalacion existente en $InstallPath."
}

if (-not (Test-IsAdmin) -and -not $ElevatedUpdate) {
    throw "Ejecuta este actualizador como Administrador."
}

try {
    $serviceIdentities = Assert-AtlasServiceIdentities `
        -ApiServiceName $ApiServiceName `
        -WatchdogServiceName $WatchdogServiceName `
        -InstallPath $InstallPath
} catch {
    # V-03.01 (P-UPGRADE): una instalacion anterior a V-03.01 (p.ej. V-02.09)
    # registra los servicios como LocalSystem; Assert-AtlasServiceIdentities
    # los rechaza con -RejectBuiltIn. Antes esto abortaba la actualizacion sin
    # tocar nada. Ahora se migra a cuentas dedicadas con las mismas funciones
    # que usa el instalador (ver Repair-AtlasServiceIdentities en
    # ServiceSecurity.ps1) y se reintenta la validacion. Si la migracion
    # tambien falla, se intenta reiniciar los servicios tal como estaban
    # (LocalSystem) antes de propagar el error: no debe quedar el sistema
    # con servicios parados o borrados.
    Write-Warning "Identidades de servicio no conformes ($($_.Exception.Message)). Migrando instalacion heredada a cuentas dedicadas."
    try {
        # Install-AtlasUpdateTask exige el runner en $InstallPath\scripts, pero
        # una instalacion heredada aun no lo tiene: los scripts del paquete se
        # copian al final de la actualizacion, despues de esta migracion.
        $installScriptsDir = Join-Path $InstallPath "scripts"
        New-Item -ItemType Directory -Path $installScriptsDir -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $packageRoot "scripts\Run-AtlasElevatedUpdate.ps1") -Destination (Join-Path $installScriptsDir "Run-AtlasElevatedUpdate.ps1") -Force

        # Sin -ApiServiceAccount/-WatchdogServiceAccount explicitos se reutiliza la
        # cuenta bajo la que ya corre cada servicio (si es una cuenta local
        # valida) en vez de imponer el nombre por defecto.
        $apiAccountName = Resolve-AtlasServiceAccountName -DefaultName $ApiServiceAccount `
            -InstalledStartName ([string](Get-AtlasInstalledStartName -Name $ApiServiceName)) `
            -Explicit:$PSBoundParameters.ContainsKey('ApiServiceAccount')
        $watchdogAccountName = Resolve-AtlasServiceAccountName -DefaultName $WatchdogServiceAccount `
            -InstalledStartName ([string](Get-AtlasInstalledStartName -Name $WatchdogServiceName)) `
            -Explicit:$PSBoundParameters.ContainsKey('WatchdogServiceAccount')

        Repair-AtlasServiceIdentities `
            -ApiServiceName $ApiServiceName `
            -WatchdogServiceName $WatchdogServiceName `
            -InstallPath $InstallPath `
            -ApiServiceAccountName $apiAccountName `
            -WatchdogServiceAccountName $watchdogAccountName | Out-Null
    } catch {
        Start-ServiceIfExists -Name $ApiServiceName
        Start-ServiceIfExists -Name $WatchdogServiceName
        throw "La migracion de identidades de servicio fallo: $($_.Exception.Message). Se intento reiniciar los servicios en su estado previo."
    }

    $serviceIdentities = Assert-AtlasServiceIdentities `
        -ApiServiceName $ApiServiceName `
        -WatchdogServiceName $WatchdogServiceName `
        -InstallPath $InstallPath
    Write-Host "Migracion de identidades de servicio completada." -ForegroundColor Green
}
$apiServiceUserName = ([string]$serviceIdentities.Api.StartName -split '\\')[-1]
$watchdogServiceUserName = ([string]$serviceIdentities.Watchdog.StartName -split '\\')[-1]
$apiServiceUser = Get-LocalUser -Name $apiServiceUserName -ErrorAction Stop
$watchdogServiceUser = Get-LocalUser -Name $watchdogServiceUserName -ErrorAction Stop
# No reutilizar el nombre de los parametros: PowerShell no distingue mayusculas y
# $apiServiceAccount (tipado [string]) convertiria este objeto en texto.
$apiServicePrincipal = [pscustomobject]@{
    ComputerPrincipal = "$env:COMPUTERNAME\$apiServiceUserName"
    Sid = $apiServiceUser.SID.Value
}
$watchdogServicePrincipal = [pscustomobject]@{
    ComputerPrincipal = "$env:COMPUTERNAME\$watchdogServiceUserName"
    Sid = $watchdogServiceUser.SID.Value
}

# Repara tambien instalaciones anteriores: backups y exportaciones contienen
# datos financieros y PII, y no deben heredar lectura para usuarios locales.
if (-not $ElevatedUpdate) {
    Protect-RestrictedDirectory -Path (Join-Path $InstallPath "backups")
    Protect-RestrictedDirectory -Path (Join-Path $InstallPath "exports")
    # Protect-RestrictedDirectory reemplaza la DACL entera: sin esto la API
    # y el Watchdog pierden el Modify que les da Protect-AtlasInstallTree y
    # fallan backups, exportaciones y el backup previo a actualizar.
    Invoke-AtlasIcacls -Arguments @((Join-Path $InstallPath "backups"), "/grant:r", "$($apiServicePrincipal.ComputerPrincipal):(OI)(CI)M", "$($watchdogServicePrincipal.ComputerPrincipal):(OI)(CI)M")
    Invoke-AtlasIcacls -Arguments @((Join-Path $InstallPath "exports"), "/grant:r", "$($apiServicePrincipal.ComputerPrincipal):(OI)(CI)M", "$($watchdogServicePrincipal.ComputerPrincipal):(OI)(CI)RX")
}

$newVersion = Read-PackageVersion -PackageRoot $packageRoot
$runtime = Read-RuntimeConfig -BasePath $InstallPath
$previousVersion = if ($runtime -and $runtime.Version) { [string]$runtime.Version } elseif (Test-Path (Join-Path $InstallPath "VERSION")) { (Get-Content -LiteralPath (Join-Path $InstallPath "VERSION") -Raw).Trim() } else { "desconocida" }
Start-ManagedPostgresIfNeeded -Runtime $runtime
$apiConfig = Read-JsonFile -Path (Join-Path $apiTarget "appsettings.Production.json")
$watchdogConfigPath = Join-Path $watchdogTarget "appsettings.Production.json"
$watchdogConfig = if (Test-Path $watchdogConfigPath) { Read-JsonFile -Path $watchdogConfigPath } else { [pscustomobject]@{ WatchdogSettings = [pscustomobject]@{ PostgresBinPath = "" } } }

if (-not $SkipBackup) {
    $backupPath = Backup-Database -ApiConfig $apiConfig -WatchdogConfig $watchdogConfig -Version $newVersion
    Write-Host "Backup previo creado: $backupPath" -ForegroundColor Green
} else {
    Write-Host "Actualizacion sin backup por -SkipBackup. Mala idea salvo que ya tengas uno reciente." -ForegroundColor Yellow
}

Stop-ServiceIfExists -Name $ApiServiceName
Stop-ServiceIfExists -Name $WatchdogServiceName

$rollbackRoot = Join-Path (Join-Path $InstallPath "backups") ("app_before_update_{0}" -f (Get-Date -Format "yyyyMMdd_HHmmss"))
New-Item -ItemType Directory -Path $rollbackRoot -Force | Out-Null
Copy-Item -LiteralPath $apiTarget -Destination (Join-Path $rollbackRoot "api") -Recurse -Force
Copy-Item -LiteralPath $watchdogTarget -Destination (Join-Path $rollbackRoot "watchdog") -Recurse -Force
Copy-IfExists -Source (Join-Path $InstallPath "VERSION") -Destination (Join-Path $rollbackRoot "VERSION")
Copy-IfExists -Source (Join-Path $InstallPath "atlas-balance.runtime.json") -Destination (Join-Path $rollbackRoot "atlas-balance.runtime.json")

# V-02.08 (fix): antes solo un healthcheck negativo disparaba rollback;
# cualquier excepcion entre la copia y el healthcheck (JSON de config,
# sc.exe, Copy-Item bloqueado por AV...) moria con EAP=Stop dejando
# servicios parados, VERSION ya escrita y binarios a medias, sin restaurar.
$updateSucceeded = $false
try {
    Sync-DirectoryPreserveConfig -Source $apiSource -Target $apiTarget
    Sync-DirectoryPreserveConfig -Source $watchdogSource -Target $watchdogTarget
    Update-ProductionConfigDefaults `
        -ApiConfigPath (Join-Path $apiTarget "appsettings.Production.json") `
        -WatchdogConfigPath (Join-Path $watchdogTarget "appsettings.Production.json") `
        -ApiSource $apiSource `
        -InstallPath $InstallPath `
        -Runtime $runtime

    Set-ServiceBinaryPathIfExists -Name $WatchdogServiceName -ExePath (Join-Path $watchdogTarget "AtlasBalance.Watchdog.exe")
    Set-ServiceBinaryPathIfExists -Name $ApiServiceName -ExePath (Join-Path $apiTarget "AtlasBalance.API.exe")

    Set-Content -LiteralPath (Join-Path $InstallPath "VERSION") -Value $newVersion -Encoding UTF8

$installScriptsPath = Join-Path $InstallPath "scripts"
New-Item -ItemType Directory -Path $installScriptsPath -Force | Out-Null
foreach ($script in @(
    "Actualizar-AtlasBalance.ps1",
    "Instalar-AtlasBalance.ps1",
    "Launch-AtlasBalance.ps1",
    "Reset-AdminPassword.ps1",
    "Repair-RlsContext.ps1",
    "Deploy-RlsHotfix.ps1",
    "Grant-OwnerBypassRls.ps1",
    "Test-BackupRestore.ps1",
    "Test-AtlasSecrets.ps1",
    "Test-AtlasSmtp.ps1",
    "Smoke-Test-AtlasBalance.ps1",
    "Mfa-Totp.ps1",
    "Mfa-Totp.Tests.ps1",
    "ServiceSecurity.ps1",
    "Run-AtlasElevatedUpdate.ps1",
    "Sync-AtlasDirectory.ps1",
    "Sync-AtlasDirectory.Tests.ps1",
    "install-cert-client.ps1",
    "install.ps1",
    "start.ps1",
    "uninstall-services.ps1",
    "uninstall.ps1",
    "update.ps1"
)) {
    Copy-IfExists -Source (Join-Path $packageRoot "scripts\$script") -Destination (Join-Path $installScriptsPath $script)
}

foreach ($cmd in @(
    "Atlas Balance.cmd",
    "Actualizar Atlas Balance.cmd",
    "Instalar Atlas Balance.cmd",
    "install.cmd",
    "start.cmd",
    "uninstall.cmd",
    "update.cmd"
)) {
    Copy-IfExists -Source (Join-Path $packageRoot $cmd) -Destination (Join-Path $InstallPath $cmd)
}

$runtimePath = Join-Path $InstallPath "atlas-balance.runtime.json"
if ($runtime) {
    $runtime.Version = $newVersion
    if (-not ($runtime.PSObject.Properties.Name -contains "PreviousVersion")) {
        $runtime | Add-Member -NotePropertyName "PreviousVersion" -NotePropertyValue $previousVersion
    } else {
        $runtime.PreviousVersion = $previousVersion
    }
    if (-not ($runtime.PSObject.Properties.Name -contains "UpdatedAt")) {
        $runtime | Add-Member -NotePropertyName "UpdatedAt" -NotePropertyValue (Get-Date).ToString("o")
    } else {
        $runtime.UpdatedAt = (Get-Date).ToString("o")
    }
    Write-JsonFile -Value $runtime -Path $runtimePath
}

Start-ServiceIfExists -Name $WatchdogServiceName
Start-ServiceIfExists -Name $ApiServiceName
$updateSucceeded = $true
} catch {
    Write-Warning "La actualizacion fallo antes del health check: $($_.Exception.Message)"
    Restore-UpdatedBinaries -RollbackRoot $rollbackRoot -InstallPath $InstallPath -ApiTarget $apiTarget -WatchdogTarget $watchdogTarget
    throw "La actualizacion fallo y se restauraron los binarios anteriores desde $rollbackRoot. Causa: $($_.Exception.Message)"
}

$appUrl = if ($runtime -and $runtime.AppUrl) { [string]$runtime.AppUrl } else { "" }
if ([string]::IsNullOrWhiteSpace($appUrl)) {
    $appUrl = "https://localhost"
}

Start-Sleep -Seconds 5
$healthOk = $false
# V-02.08: el incidente V-02.07 demostro que /api/health devuelve 200 con
# login 500. Si el actualizador se conforma con eso, declara OK un sistema
# roto. /api/health/functional verifica que el contexto RLS esta firmado
# y que un INSERT firmado en AUDITORIAS funciona con el rol runtime. Si
# falla, el actualizador hace rollback del DLL.
$healthPath = "/api/health/functional"
# V-02.09 (fix): sondeo con reintentos acotado a un presupuesto global de
# ~90 s en lugar de un intento unico. El primer arranque post-actualizacion
# aplica migraciones EF y puede superar los 5 s originales; un falso negativo
# aqui revierte una actualizacion buena. Se prueba tambien la URL interna
# directa (http://localhost:$internalApiPort), util cuando la publicacion
# externa o el certificado aun no responden. Cada intento individual lleva
# timeout corto (5 s): con 3 candidatas a 20 s por intento el bucle podia
# sumar ~19 min antes del rollback en vez de los ~90 s anunciados; el
# deadline global lo impide y el caso rapido (puerto cerrado) sigue
# reintentando cada 5 s como antes (18 pasadas en 90 s).
$internalApiPort = if ($runtime -and $runtime.InternalApiPort) { [int]$runtime.InternalApiPort } else { 5000 }
$healthCandidates = @(
    "$appUrl$healthPath",
    "https://localhost$healthPath",
    "http://localhost:$internalApiPort$healthPath"
) | Select-Object -Unique

function Test-FunctionalHealthUrl {
    param([string]$Url)
    if (Get-Command "curl.exe" -ErrorAction SilentlyContinue) {
        # V-02.08 (fix): redirigir stderr de un nativo bajo EAP=Stop convierte
        # cada linea en ErrorRecord terminating; un warning de TLS/proxy mataba
        # el script. La asignacion dentro de la funcion es local y no toca la
        # preferencia global del script.
        $ErrorActionPreference = "Continue"
        $statusCode = (& curl.exe -k -s -m 5 --connect-timeout 3 -o NUL -w "%{http_code}" "$Url" 2>$null)
        return ($LASTEXITCODE -eq 0 -and $statusCode -eq "200")
    }
    try {
        if ($PSVersionTable.PSVersion.Major -ge 6) {
            # V-02-05 (CONFIG-020): evitar tocar el callback global. Usar -SkipCertificateCheck
            # en este request especifico (es un health check self-signed durante instalacion).
            $health = Invoke-WebRequest -Uri "$Url" -UseBasicParsing -TimeoutSec 5 -SkipCertificateCheck
            return ($health.StatusCode -eq 200)
        }
        # V-02.08 (fix): -SkipCertificateCheck no existe en PS 5.1 (Windows
        # Server 2016 sin curl.exe): el binding error se tragaba el catch,
        # healthOk quedaba false y el actualizador hacia rollback SIEMPRE.
        # Callback TLS acotado a esta peticion, con restauracion garantizada.
        $previousCallback = [System.Net.ServicePointManager]::ServerCertificateValidationCallback
        try {
            [System.Net.ServicePointManager]::ServerCertificateValidationCallback = { $true }
            $health = Invoke-WebRequest -Uri "$Url" -UseBasicParsing -TimeoutSec 5
            return ($health.StatusCode -eq 200)
        } finally {
            [System.Net.ServicePointManager]::ServerCertificateValidationCallback = $previousCallback
        }
    } catch {
        return $false
    }
}

$healthBudgetSec = 90
$healthDeadline = (Get-Date).AddSeconds($healthBudgetSec)
$intentoHealth = 0
while ((Get-Date) -lt $healthDeadline) {
    $intentoHealth++
    foreach ($candidateUrl in $healthCandidates) {
        if (Test-FunctionalHealthUrl -Url $candidateUrl) {
            $healthOk = $true
            $appUrl = $candidateUrl.Substring(0, $candidateUrl.Length - $healthPath.Length)
            break
        }
    }
    if ($healthOk) { break }
    $remainingSec = [int](($healthDeadline - (Get-Date)).TotalSeconds)
    if ($remainingSec -le 0) { break }
    $waitSec = [Math]::Min(5, $remainingSec)
    Write-Host "Health check funcional pendiente (intento $intentoHealth, quedan ~$remainingSec s de $healthBudgetSec s). Esperando $waitSec segundos..." -ForegroundColor DarkGray
    Start-Sleep -Seconds $waitSec
}

if (-not $healthOk) {
    Restore-UpdatedBinaries -RollbackRoot $rollbackRoot -InstallPath $InstallPath -ApiTarget $apiTarget -WatchdogTarget $watchdogTarget
    throw "La actualizacion fallo porque la API no respondio al health check funcional ($healthPath). Se restauraron los binarios anteriores desde $rollbackRoot."
}

Write-Host ""
Write-Host "Atlas Balance actualizado a $newVersion." -ForegroundColor Green
Write-Host "Copia rollback de binarios: $rollbackRoot" -ForegroundColor Cyan
Write-Host "La base de datos no se reemplazo; las migraciones se aplican al arrancar la API." -ForegroundColor Cyan
Write-Host "Health check OK: $appUrl$healthPath" -ForegroundColor Green
