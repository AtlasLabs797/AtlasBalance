<#
    Alias fino en ingles del actualizador canonico Actualizar-AtlasBalance.ps1.
    Aporta solo autoelevacion y validacion previa del paquete de origen.
#>

param(
    [string]$PackagePath = "",
    [string]$InstallPath = "C:\AtlasBalance",
    [switch]$SkipBackup,
    [switch]$PromptForDbOwnerCredentials,
    [string]$DbOwnerUser = ""
)

$ErrorActionPreference = "Stop"

function Test-IsAdmin {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Quote-Argument {
    param([string]$Value)

    if ($Value -notmatch "[\s']") {
        return $Value
    }

    return "'" + ($Value -replace "'", "''") + "'"
}

function Get-UpdaterArguments {
    param(
        [string]$InstallPath,
        [switch]$SkipBackup,
        [switch]$PromptForDbOwnerCredentials,
        [string]$DbOwnerUser = ""
    )

    $arguments = @{ InstallPath = $InstallPath }
    if ($SkipBackup) {
        $arguments["SkipBackup"] = $true
    }
    if ($PromptForDbOwnerCredentials) {
        $arguments["PromptForDbOwnerCredentials"] = $true
    }
    if (-not [string]::IsNullOrWhiteSpace($DbOwnerUser)) {
        $arguments["DbOwnerUser"] = $DbOwnerUser
    }
    return $arguments
}

$scriptPath = $MyInvocation.MyCommand.Path
$packageRoot = if ([string]::IsNullOrWhiteSpace($PackagePath)) {
    Split-Path -Parent $PSScriptRoot
} else {
    [IO.Path]::GetFullPath($PackagePath)
}
$scriptsRoot = Join-Path $packageRoot "scripts"
$updater = Join-Path $scriptsRoot "Actualizar-AtlasBalance.ps1"
if (-not (Test-Path $updater)) {
    throw "No se encontro $updater."
}

$apiExe = Join-Path $packageRoot "api\AtlasBalance.API.exe"
$watchdogExe = Join-Path $packageRoot "watchdog\AtlasBalance.Watchdog.exe"
if (-not (Test-Path $apiExe) -or -not (Test-Path $watchdogExe)) {
    throw "Esta carpeta no es el paquete de actualizacion. Usa -PackagePath con la carpeta descomprimida de AtlasBalance-V-XX-win-x64 o ejecuta Actualizar Atlas Balance.cmd desde dentro del paquete."
}

if (-not (Test-IsAdmin)) {
    $argumentList = @(
        "-NoProfile",
        "-ExecutionPolicy", "Bypass",
        "-File", (Quote-Argument $scriptPath),
        "-PackagePath", (Quote-Argument $packageRoot),
        "-InstallPath", (Quote-Argument $InstallPath)
    )
    if ($SkipBackup) {
        $argumentList += "-SkipBackup"
    }
    if ($PromptForDbOwnerCredentials) {
        $argumentList += "-PromptForDbOwnerCredentials"
    }
    if (-not [string]::IsNullOrWhiteSpace($DbOwnerUser)) {
        $argumentList += @("-DbOwnerUser", (Quote-Argument $DbOwnerUser))
    }

    Start-Process -FilePath "powershell.exe" -ArgumentList ($argumentList -join " ") -Verb RunAs | Out-Null
    exit 0
}

$updaterArgs = Get-UpdaterArguments -InstallPath $InstallPath -SkipBackup:$SkipBackup -PromptForDbOwnerCredentials:$PromptForDbOwnerCredentials -DbOwnerUser $DbOwnerUser

# Splatting con hashtable: un array pasaria los elementos de forma posicional
# y "-InstallPath" acabaria como valor literal del primer parametro.
& $updater @updaterArgs
