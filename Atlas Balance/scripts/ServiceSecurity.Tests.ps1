$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

function Assert-True {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) { throw $Message }
}

function Read-ParsedScript {
    param([Parameter(Mandatory = $true)][string]$Path)

    $tokens = $null
    $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($Path, [ref]$tokens, [ref]$errors)
    Assert-True ($errors.Count -eq 0) "Sintaxis invalida en $Path."
    return [pscustomobject]@{ Text = Get-Content -LiteralPath $Path -Raw; Ast = $ast }
}

$installServices = Read-ParsedScript -Path (Join-Path $PSScriptRoot "install-services.ps1")
$securityModule = Read-ParsedScript -Path (Join-Path $PSScriptRoot "ServiceSecurity.ps1")
$mainInstaller = Read-ParsedScript -Path (Join-Path $PSScriptRoot "Instalar-AtlasBalance.ps1")
$updateScript = Read-ParsedScript -Path (Join-Path $PSScriptRoot "Actualizar-AtlasBalance.ps1")

Assert-True ($installServices.Text -match '\[string\]\$ApiServiceAccount') "Falta una cuenta especifica para API."
Assert-True ($installServices.Text -match '\[string\]\$WatchdogServiceAccount') "Falta una cuenta especifica para Watchdog."
Assert-True ($installServices.Text -match '(?s)Install-AtlasService.*-Credential\s+\$watchdogAccount\.Credential') "Watchdog no se registra con credencial explicita."
Assert-True ($installServices.Text -match '(?s)Install-AtlasService.*-Credential\s+\$apiAccount\.Credential') "API no se registra con credencial explicita."
Assert-True ($installServices.Text -notmatch '(?s)New-Service(?!.*-Credential)') "Existe un registro New-Service sin credencial explicita."
Assert-True ($securityModule.Text -match 'RejectBuiltIn') "No se rechazan cuentas integradas."
Assert-True ($securityModule.Text -match 'SeServiceLogonRight') "No se configura Log on as a service."
Assert-True ($securityModule.Text -match 'SeDenyServiceLogonRight') "No se validan denegaciones de inicio de servicio."
Assert-True ($mainInstaller.Text -match 'SeDenyServiceLogonRight') "El instalador principal no valida denegaciones de inicio de servicio."
Assert-True ($securityModule.Text -match 'S-1-5-32-551' -and $securityModule.Text -match 'S-1-5-32-549') "No se rechazan grupos locales privilegiados relevantes."
Assert-True ($securityModule.Text -match 'CCLCSWRPWPLOCRRC' -and $securityModule.Text -match '\[regex\]::Replace') "El control del servicio no se normaliza a una mascara exacta."
Assert-True ($securityModule.Text -match 'ApiAccount\.ComputerPrincipal.*:R') "No se concede lectura minima a la configuracion API."
Assert-True ($securityModule.Text -match 'WatchdogAccount\.ComputerPrincipal.*:R') "No se concede lectura minima a la configuracion Watchdog."
Assert-True ($securityModule.Text -match 'Grant-AtlasServiceControl') "No se limita el control del servicio API al Watchdog."
Assert-True ($securityModule.Text -match 'Install-AtlasUpdateTask') "No existe una ruta protegida para el actualizador elevado."
Assert-True ($securityModule.Text -match 'Register-ScheduledTask') "No se registra la tarea de actualización protegida."
Assert-True ($securityModule.Text -match '<UserId>S-1-5-18</UserId>') "La tarea protegida no se ejecuta como SYSTEM."
Assert-True ($securityModule.Text -match '<RunLevel>HighestAvailable</RunLevel>') "La tarea protegida no solicita el nivel de ejecución necesario."
Assert-True ($securityModule.Text -match 'GRGX.*\$\(\$WatchdogAccount\.Sid\)') "Watchdog no tiene únicamente lectura y ejecución sobre la tarea protegida."
Assert-True ($securityModule.Text -notmatch 'SecurityDescriptor>D:\(A;;FA;;;SY\)\(A;;FA;;;BA\)\(A;;FA;;;\$\(\$WatchdogAccount\.Sid\)\)') "Watchdog conserva control total sobre la tarea protegida."
Assert-True ($securityModule.Text -notmatch 'GetNetworkCredential\(\)\.Password') "La contraseña de la cuenta Watchdog se expone al registrar la tarea."
Assert-True ($securityModule.Text -match '\$\(\$WatchdogAccount\.ComputerPrincipal\):\(OI\)\(CI\)M') "Watchdog no conserva Modify sobre el area de solicitudes/actualizaciones."
Assert-True ($securityModule.Text -match '\$\(\$WatchdogAccount\.ComputerPrincipal\):\(OI\)\(CI\)RX') "Watchdog no queda limitado a lectura/ejecucion sobre los binarios."
Assert-True ($securityModule.Text -notmatch 'UpdaterAccount|AtlasBalanceUpdaterSvc') "La cuenta actualizadora separada podría conservar una vía de escalada."
Assert-True ($mainInstaller.Text -match 'ApiAccount\.ComputerPrincipal.*:R') "El instalador principal no concede lectura minima a la configuracion API."
Assert-True ($mainInstaller.Text -match 'WatchdogAccount\.ComputerPrincipal.*:R') "El instalador principal no concede lectura minima a la configuracion Watchdog."
Assert-True ($mainInstaller.Text -match 'certsPath') "El instalador principal no concede lectura del certificado a API."
Assert-True ($mainInstaller.Text -match '"/remove:g"\) \+ \$normalSids \+ @\("/remove:d"\) \+ \$normalSids') "El instalador principal concatena mal los grupos en icacls."
Assert-True ($mainInstaller.Text -match '"/setowner", "\*S-1-5-32-544"') "El instalador principal no fija el propietario del arbol de instalacion."
Assert-True ($updateScript.Text -match 'Assert-AtlasServiceIdentities') "La actualizacion no valida las identidades de servicio."
Assert-True ($updateScript.Text -match 'ElevatedUpdate') "La actualizacion no tiene una ruta explícita para el actualizador dedicado."

# P-UPGRADE: una instalacion V-02.09 (LocalSystem) debe migrarse, no abortar.
# La actualizacion SI puede volver a registrar el servicio durante esa
# migracion (Install-AtlasService), asi que la asercion anterior que lo
# prohibia por completo se sustituye por una mas precisa: solo se permite
# dentro de la ruta de migracion (Repair-AtlasServiceIdentities), nunca fuera.
Assert-True ($updateScript.Text -match 'Repair-AtlasServiceIdentities') "La actualizacion no migra instalaciones heredadas con cuentas integradas a cuentas dedicadas."
Assert-True ($updateScript.Text -match '(?s)try\s*\{\s*\$serviceIdentities\s*=\s*Assert-AtlasServiceIdentities.*catch\s*\{.*Repair-AtlasServiceIdentities') "La migracion de identidades no esta enganchada al fallo de Assert-AtlasServiceIdentities."
Assert-True ($securityModule.Text -match 'function Repair-AtlasServiceIdentities') "Falta la funcion compartida de migracion de identidades de servicio."
Assert-True ($securityModule.Text -match '(?s)function Repair-AtlasServiceIdentities.*Get-AtlasServiceLogonPolicy.*Initialize-AtlasServiceAccount.*Grant-AtlasLogOnAsService.*Protect-AtlasInstallTree.*Install-AtlasUpdateTask.*Install-AtlasService.*Grant-AtlasServiceControl') "La migracion no valida primero (politica) y despues reusa las mismas funciones que el instalador."

# P1b: config\update-runner ya no debe conceder escritura a Watchdog; solo
# Administrators/SYSTEM escriben ahi (el runner elevado corre como SYSTEM).
Assert-True ($securityModule.Text -notmatch '(?s)update-runner"\s*\r?\n\s*New-Item[^\r\n]*\r?\n\s*Invoke-AtlasIcacls[^\r\n]*WatchdogAccount') "config\update-runner sigue concediendo acceso de escritura a Watchdog."
Assert-True ($mainInstaller.Text -notmatch '(?s)update-runner"\s*\r?\n\s*New-Item[^\r\n]*\r?\n\s*Invoke-Icacls[^\r\n]*WatchdogAccount') "El instalador principal sigue concediendo acceso de escritura a Watchdog sobre update-runner."

# P1a: la API necesita Modify sobre la raiz de updates\ (descarga/verifica/
# extrae el paquete ahi con ActualizacionService); Watchdog se queda en RX
# ahi y solo tiene Modify sobre updates\requests, donde la API NO debe
# escribir (el runner elevado SYSTEM es el unico que reextrae y confia en un
# paquete, y lo hace desde su propia copia verificada, no desde updates\
# directamente escrito por nadie mas).
function Get-AtlasIcaclsBlock {
    param([string]$Text, [string]$Anchor)
    $match = [regex]::Match($Text, [regex]::Escape($Anchor) + '(?s).*?(?=\r?\n\s*\}\s*(elseif|else)\b)')
    Assert-True $match.Success "No se encontro el bloque de ACL para '$Anchor'."
    return $match.Value
}

$updatesBlockSecurityModule = Get-AtlasIcaclsBlock -Text $securityModule.Text -Anchor '$relative -eq "updates")'
Assert-True ($updatesBlockSecurityModule -match 'ApiAccount\.ComputerPrincipal\):\(OI\)\(CI\)M') "ServiceSecurity.ps1 no concede Modify a la API sobre la raiz de updates\ (la API descarga/extrae el paquete ahi)."
Assert-True ($updatesBlockSecurityModule -match 'WatchdogAccount\.ComputerPrincipal\):\(OI\)\(CI\)RX') "ServiceSecurity.ps1 concede a Watchdog algo distinto de RX sobre la raiz de updates\."

$updatesBlockMainInstaller = Get-AtlasIcaclsBlock -Text $mainInstaller.Text -Anchor '$relative -eq "updates")'
Assert-True ($updatesBlockMainInstaller -match 'ApiAccount\.ComputerPrincipal\):\(OI\)\(CI\)M') "El instalador principal no concede Modify a la API sobre la raiz de updates\."
Assert-True ($updatesBlockMainInstaller -match 'WatchdogAccount\.ComputerPrincipal\):\(OI\)\(CI\)RX') "El instalador principal concede a Watchdog algo distinto de RX sobre la raiz de updates\."

$requestsBlockSecurityModule = ($securityModule.Text -split '\$requestPath = Join-Path \$InstallPath "updates\\requests"')[1].Substring(0, 400)
Assert-True ($requestsBlockSecurityModule -notmatch 'ApiAccount\.ComputerPrincipal') "ServiceSecurity.ps1 concede a la API acceso sobre updates\requests; solo Watchdog debe depositar solicitudes ahi."
Assert-True ($requestsBlockSecurityModule -match 'WatchdogAccount\.ComputerPrincipal\):\(OI\)\(CI\)M') "ServiceSecurity.ps1 no concede Modify a Watchdog sobre updates\requests."

# P6: regex de cuentas integradas y calificacion de dominio/host.
Assert-True ($securityModule.Text -match 'NT AUTHORITY\\\\\.\+') "El regex de cuentas integradas no cubre NT AUTHORITY\\<cuenta> con sufijo."
Assert-True ($securityModule.Text -match 'NT SERVICE\\\\\.\+') "El regex de cuentas integradas no cubre NT SERVICE\\<cuenta> con sufijo."
Assert-True ($securityModule.Text -match 'allowedPrefixes') "No se restringe el prefijo de dominio/host aceptado para cuentas de servicio locales."

Write-Host "ServiceSecurity static tests OK."

# --- Pruebas funcionales puras (sin dependencias del SO) --------------------
. (Join-Path $PSScriptRoot "ServiceSecurity.ps1")

$builtInCases = @(
    "LocalSystem", "LocalService", "NetworkService", "SYSTEM",
    "NT AUTHORITY\LocalService", "NT AUTHORITY\NetworkService", "NT AUTHORITY\SYSTEM",
    "NT SERVICE\TrustedInstaller", "NT SERVICE\MSSQLSERVER", ""
)
foreach ($case in $builtInCases) {
    Assert-True (Test-AtlasBuiltInServiceAccount -StartName $case) "Test-AtlasBuiltInServiceAccount deberia rechazar '$case' (P6)."
}

$nonBuiltInCases = @(".\AtlasBalanceApiSvc", "$env:COMPUTERNAME\AtlasBalanceWdogSvc", "AtlasBalanceApiSvc")
foreach ($case in $nonBuiltInCases) {
    Assert-True (-not (Test-AtlasBuiltInServiceAccount -StartName $case)) "Test-AtlasBuiltInServiceAccount no deberia rechazar la cuenta dedicada '$case' (P6)."
}

Write-Host "ServiceSecurity functional tests OK."

# =============================================================================
# V-03.03: regresiones del incidente de actualizacion a V-03.02.
# Todo es puro: stubs en memoria y ficheros temporales; no toca cuentas, ACL,
# servicios ni politicas del equipo (funciona igual en Linux/CI).
# =============================================================================

function Get-ScriptFunctionText {
    param([Parameter(Mandatory = $true)][string]$Path, [Parameter(Mandatory = $true)][string]$Name)

    $tokens = $null
    $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($Path, [ref]$tokens, [ref]$errors)
    $found = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $Name }, $true)
    Assert-True ($null -ne $found) "No se encontro la funcion $Name en $Path."
    return $found.Extent.Text
}

$newTempRoot = Join-Path ([IO.Path]::GetTempPath()) ("atlas-scripts-tests-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $newTempRoot -Force | Out-Null

try {
    # --- 4. ${Variable.Propiedad} no interpola la propiedad -------------------
    $scriptFiles = @(Get-ChildItem -LiteralPath $PSScriptRoot -Filter "*.ps1" -File | Where-Object { $_.Name -notlike "*.Tests.ps1" })
    Assert-True ($scriptFiles.Count -gt 10) "No se enumeraron los scripts para la comprobacion de `${Variable.Propiedad}."
    foreach ($scriptFile in $scriptFiles) {
        $scriptText = Get-Content -LiteralPath $scriptFile.FullName -Raw
        Assert-True ($scriptText -notmatch '\$\{\w+\.\w+') "$($scriptFile.Name) usa `${Variable.Propiedad}: PowerShell lo lee como una variable llamada 'Variable.Propiedad' (vacia). Usa `$(`$Variable.Propiedad)."
    }

    # --- 2. Nombres de cuenta por defecto validos (<= 20 caracteres) ----------
    foreach ($scriptFile in $scriptFiles) {
        Assert-True ((Get-Content -LiteralPath $scriptFile.FullName -Raw) -notmatch 'AtlasBalanceWatchdogSvc') "$($scriptFile.Name) conserva el nombre de cuenta de 23 caracteres (maximo de Windows: 20)."
        $tokens = $null
        $errors = $null
        $scriptAst = [System.Management.Automation.Language.Parser]::ParseFile($scriptFile.FullName, [ref]$tokens, [ref]$errors)
        if ($null -eq $scriptAst.ParamBlock) { continue }
        foreach ($parameter in $scriptAst.ParamBlock.Parameters) {
            $parameterName = $parameter.Name.VariablePath.UserPath
            if ($parameterName -notin @("ApiServiceAccount", "WatchdogServiceAccount")) { continue }
            Assert-True ($parameter.DefaultValue -is [System.Management.Automation.Language.StringConstantExpressionAst]) "$($scriptFile.Name): -$parameterName debe tener un valor por defecto literal."
            $default = $parameter.DefaultValue.Value
            Assert-True ($default.Length -le 20) "$($scriptFile.Name): -$parameterName por defecto '$default' supera los 20 caracteres."
            Test-AtlasServiceAccountName -Name $default
        }
    }

    # Una variable de script no puede tener el mismo nombre (sin distinguir
    # mayusculas) que un parametro tipado: PowerShell convertiria el objeto en texto.
    foreach ($scriptName in @("Actualizar-AtlasBalance.ps1", "Instalar-AtlasBalance.ps1", "install-services.ps1", "update.ps1")) {
        $tokens = $null
        $errors = $null
        $scriptAst = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot $scriptName), [ref]$tokens, [ref]$errors)
        $parameterNames = @($scriptAst.ParamBlock.Parameters | ForEach-Object { $_.Name.VariablePath.UserPath.ToLowerInvariant() })
        $assignments = $scriptAst.FindAll({ param($node) $node -is [System.Management.Automation.Language.AssignmentStatementAst] }, $true)
        foreach ($assignment in $assignments) {
            $inFunction = $false
            for ($parent = $assignment.Parent; $null -ne $parent; $parent = $parent.Parent) {
                if ($parent -is [System.Management.Automation.Language.FunctionDefinitionAst]) { $inFunction = $true; break }
            }
            if ($inFunction) { continue }
            $target = $assignment.Left
            if ($target -isnot [System.Management.Automation.Language.VariableExpressionAst]) { continue }
            # Reasignar un [string] con otro texto es inofensivo; el bug es guardar un objeto.
            if ($null -eq $assignment.Right.Find({ param($node) $node -is [System.Management.Automation.Language.HashtableAst] }, $true)) { continue }
            Assert-True ($parameterNames -notcontains $target.VariablePath.UserPath.ToLowerInvariant()) "${scriptName}: la variable `$$($target.VariablePath.UserPath) reasigna un parametro (PowerShell no distingue mayusculas)."
        }
    }

    # --- 1. update.ps1: splatting con hashtable --------------------------------
    $updatePath = Join-Path $PSScriptRoot "update.ps1"
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path $updatePath -Name "Get-UpdaterArguments")))
    $updateText = Get-Content -LiteralPath $updatePath -Raw
    Assert-True ($updateText -match '\$updaterArgs\s*=\s*Get-UpdaterArguments') "update.ps1 no construye los argumentos con Get-UpdaterArguments (hashtable)."
    Assert-True ($updateText -match '&\s+\$updater\s+@updaterArgs') "update.ps1 no invoca al actualizador con splatting."
    Assert-True ($updateText -notmatch '\$updaterArgs\s*=\s*@\(') "update.ps1 vuelve a construir los argumentos como array (splatting posicional)."

    $stubUpdater = Join-Path $newTempRoot "Stub-Updater.ps1"
    Set-Content -LiteralPath $stubUpdater -Encoding UTF8 -Value @'
param(
    [string]$InstallPath = "",
    [switch]$SkipBackup,
    [switch]$PromptForDbOwnerCredentials,
    [string]$DbOwnerUser = ""
)
[pscustomobject]@{ InstallPath = $InstallPath; SkipBackup = [bool]$SkipBackup; Prompt = [bool]$PromptForDbOwnerCredentials; DbOwnerUser = $DbOwnerUser }
'@
    $fullArguments = Get-UpdaterArguments -InstallPath "C:\AtlasBalance Test" -SkipBackup -PromptForDbOwnerCredentials -DbOwnerUser "owner"
    $bound = & $stubUpdater @fullArguments
    Assert-True ($bound.InstallPath -eq "C:\AtlasBalance Test") "InstallPath no se enlazo por nombre ('$($bound.InstallPath)')."
    Assert-True ($bound.SkipBackup -and $bound.Prompt -and $bound.DbOwnerUser -eq "owner") "Los switches/valores no se enlazaron por nombre."
    $minimalArguments = Get-UpdaterArguments -InstallPath "C:\AtlasBalance"
    $bound = & $stubUpdater @minimalArguments
    Assert-True ($bound.InstallPath -eq "C:\AtlasBalance" -and -not $bound.SkipBackup -and -not $bound.Prompt -and $bound.DbOwnerUser -eq "") "Sin opciones, el actualizador debe recibir solo InstallPath."
    # Control negativo: con el array antiguo InstallPath recibia el literal '-InstallPath'.
    $legacyArray = @("-InstallPath", "C:\AtlasBalance")
    $legacyBound = & $stubUpdater @legacyArray
    Assert-True ($legacyBound.InstallPath -eq "-InstallPath") "El control negativo (splatting con array) ya no reproduce el bug original; revisa la prueba."

    # Las claves de la hashtable existen como parametros del actualizador real.
    $tokens = $null
    $errors = $null
    $updaterAst = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot "Actualizar-AtlasBalance.ps1"), [ref]$tokens, [ref]$errors)
    $updaterParameters = @($updaterAst.ParamBlock.Parameters | ForEach-Object { $_.Name.VariablePath.UserPath })
    foreach ($key in (Get-UpdaterArguments -InstallPath "x" -SkipBackup -PromptForDbOwnerCredentials -DbOwnerUser "u").Keys) {
        Assert-True ($updaterParameters -contains $key) "update.ps1 pasa -$key, que Actualizar-AtlasBalance.ps1 no declara."
    }

    # --- 2. Resolucion de nombres de cuenta -------------------------------------
    Assert-True ((Resolve-AtlasServiceAccountName -DefaultName "AtlasBalanceWdogSvc" -InstalledStartName ".\WdogCustom" -ComputerName "SRV01") -eq "WdogCustom") "No se reutiliza la cuenta instalada '.\nombre'."
    Assert-True ((Resolve-AtlasServiceAccountName -DefaultName "AtlasBalanceWdogSvc" -InstalledStartName "srv01\WdogCustom" -ComputerName "SRV01") -eq "WdogCustom") "No se reutiliza la cuenta instalada 'EQUIPO\nombre'."
    Assert-True ((Resolve-AtlasServiceAccountName -DefaultName "AtlasBalanceWdogSvc" -InstalledStartName ".\WdogCustom" -ComputerName "SRV01" -Explicit) -eq "AtlasBalanceWdogSvc") "Un nombre explicito no debe sustituirse por el instalado."
    foreach ($notReusable in @("", "LocalSystem", "NT AUTHORITY\NetworkService", "CORP\svc-atlas", "svc@corp.local", ".\AtlasBalanceWatchdogSvc", "OTHERHOST\Svc")) {
        Assert-True ((Resolve-AtlasServiceAccountName -DefaultName "AtlasBalanceWdogSvc" -InstalledStartName $notReusable -ComputerName "SRV01") -eq "AtlasBalanceWdogSvc") "'$notReusable' no deberia reutilizarse; se esperaba el valor por defecto."
    }
    $updaterText = Get-Content -LiteralPath (Join-Path $PSScriptRoot "Actualizar-AtlasBalance.ps1") -Raw
    Assert-True ($updaterText -match "-Explicit:\`$PSBoundParameters\.ContainsKey\('ApiServiceAccount'\)" -and $updaterText -match "-Explicit:\`$PSBoundParameters\.ContainsKey\('WatchdogServiceAccount'\)") "Actualizar no distingue cuentas pasadas explicitamente con `$PSBoundParameters."

    # --- 3. Politica SeServiceLogonRight: nombres y SIDs ------------------------
    $realLine = "SeServiceLogonRight = AtlasBalanceApiSvc,AtlasBalanceWdogSvc,*S-1-5-80-0,*S-1-5-80-4125704326-1262421467-3033805019-4223571327-2118414345"
    $policyInf = "[Unicode]`r`nUnicode=yes`r`n[Version]`r`nsignature=`"`$CHICAGO`$`"`r`nRevision=1`r`n[Privilege Rights]`r`nSeBackupPrivilege = *S-1-5-32-544,*S-1-5-32-551`r`n$realLine`r`nSeDenyServiceLogonRight = Guest`r`n"
    $sidMap = @{ "ATLASBALANCEAPISVC" = "S-1-5-21-1-2-3-1001"; "ATLASBALANCEWDOGSVC" = "S-1-5-21-1-2-3-1002"; "GUEST" = "S-1-5-21-1-2-3-501" }
    # Resolucion de nombres inyectada: no depende de cuentas reales.
    function ConvertTo-AtlasPolicySid {
        param([string]$Entry)
        if ($Entry.StartsWith('*')) { return $Entry.Substring(1).ToUpperInvariant() }
        if ($sidMap.ContainsKey($Entry.ToUpperInvariant())) { return $sidMap[$Entry.ToUpperInvariant()] }
        return $null
    }

    $entries = @(Get-AtlasPolicyRightEntries -Content $policyInf -Right "SeServiceLogonRight")
    Assert-True ($entries.Count -eq 4 -and $entries[0] -eq "AtlasBalanceApiSvc" -and $entries[2] -eq "*S-1-5-80-0") "No se leyeron las entradas por nombre y por *SID de la linea real."
    $sids = @(Get-AtlasPolicyRightSids -Content $policyInf -Right "SeServiceLogonRight")
    foreach ($expected in @("S-1-5-21-1-2-3-1001", "S-1-5-21-1-2-3-1002", "S-1-5-80-0")) {
        Assert-True ($sids -contains $expected) "Falta el SID $expected al resolver la linea real de SeServiceLogonRight."
    }
    Assert-True (@(Get-AtlasPolicyRightSids -Content $policyInf -Right "SeDenyServiceLogonRight") -contains "S-1-5-21-1-2-3-501") "SeDenyServiceLogonRight no resuelve cuentas por nombre."
    Assert-True ($sids -notcontains "S-1-5-21-1-2-3-1003") "El SID nuevo no deberia figurar antes de concederlo."

    $withGhost = $policyInf.Replace("AtlasBalanceApiSvc,", "OldGhostSvc,AtlasBalanceApiSvc,")
    $updated = Add-AtlasPolicyRightSids -Content $withGhost -Right "SeServiceLogonRight" -Sids @("S-1-5-21-1-2-3-1002", "s-1-5-21-1-2-3-1003")
    $updatedEntries = @(Get-AtlasPolicyRightEntries -Content $updated -Right "SeServiceLogonRight")
    Assert-True ($updatedEntries[0] -eq "OldGhostSvc" -and $updatedEntries[1] -eq "AtlasBalanceApiSvc" -and $updatedEntries[2] -eq "AtlasBalanceWdogSvc") "La reescritura no conservo tal cual las entradas existentes (incluida la que no resuelve a SID)."
    Assert-True ($updated -match '(?m)^SeServiceLogonRight = OldGhostSvc,AtlasBalanceApiSvc,AtlasBalanceWdogSvc,\*S-1-5-80-0,\*S-1-5-80-4125704326-1262421467-3033805019-4223571327-2118414345,\*S-1-5-21-1-2-3-1003\r?$') "La linea reescrita no es la esperada: solo debe anadir el SID que faltaba, al final."
    Assert-True (([regex]::Matches($updated, 'S-1-5-21-1-2-3-1002')).Count -eq 0) "Un SID ya concedido por nombre se anadio por duplicado."
    Assert-True ($updated -match 'SeBackupPrivilege = \*S-1-5-32-544,\*S-1-5-32-551' -and $updated -match 'SeDenyServiceLogonRight = Guest') "La reescritura altero otras lineas de la politica."
    $unchanged = Add-AtlasPolicyRightSids -Content $policyInf -Right "SeServiceLogonRight" -Sids @("S-1-5-21-1-2-3-1001")
    Assert-True ($unchanged -eq $policyInf) "Con todos los SID ya concedidos la politica no debe cambiar."

    # Sin la linea: se inserta bajo [Privilege Rights], no al final del fichero.
    $noLine = "[Unicode]`r`nUnicode=yes`r`n[Privilege Rights]`r`nSeBackupPrivilege = *S-1-5-32-544`r`n[Registry Values]`r`nMACHINE\Foo=4,1`r`n"
    $inserted = Add-AtlasPolicyRightSids -Content $noLine -Right "SeServiceLogonRight" -Sids @("S-1-5-21-1-2-3-1001")
    $privilegeIndex = $inserted.IndexOf("[Privilege Rights]")
    $lineIndex = $inserted.IndexOf("SeServiceLogonRight = *S-1-5-21-1-2-3-1001")
    $registryIndex = $inserted.IndexOf("[Registry Values]")
    Assert-True ($lineIndex -gt $privilegeIndex -and $lineIndex -lt $registryIndex) "SeServiceLogonRight no se inserto dentro de [Privilege Rights]."
    $noSection = Add-AtlasPolicyRightSids -Content "[Unicode]`r`nUnicode=yes`r`n" -Right "SeServiceLogonRight" -Sids @("S-1-5-21-1-2-3-1001")
    Assert-True ($noSection -match '\[Privilege Rights\]\r?\nSeServiceLogonRight = \*S-1-5-21-1-2-3-1001') "Sin seccion [Privilege Rights] debe crearse con la linea dentro."
    Assert-True ($mainInstaller.Text -match 'Add-AtlasPolicyRightSids') "El instalador principal no usa la reescritura que conserva entradas existentes."

    # --- 6. Repair-AtlasServiceIdentities: validar antes, no dejar servicios huerfanos
    $repairText = Get-ScriptFunctionText -Path (Join-Path $PSScriptRoot "ServiceSecurity.ps1") -Name "Repair-AtlasServiceIdentities"
    $initializeIndex = $repairText.IndexOf("Initialize-AtlasServiceAccount -Name")
    Assert-True ($initializeIndex -gt 0) "No se localizo la creacion de cuentas en Repair-AtlasServiceIdentities."
    foreach ($validation in @("Test-AtlasServiceAccountName", "Get-AtlasWindowsService", "Test-Path -LiteralPath `$exe", "Get-AtlasServiceLogonPolicy", "Assert-AtlasServiceAccountPreflight")) {
        $validationIndex = $repairText.IndexOf($validation)
        Assert-True ($validationIndex -ge 0 -and $validationIndex -lt $initializeIndex) "Repair-AtlasServiceIdentities debe ejecutar '$validation' ANTES de cambiar ninguna contrasena."
    }
    Assert-True ($repairText -match '(?s)\bcatch\b.*Install-AtlasService.*throw \$failure') "Repair-AtlasServiceIdentities no vuelve a registrar los servicios tras un fallo posterior al cambio de contrasena."

    $repairRoot = Join-Path $newTempRoot "install"
    foreach ($relativeExe in @("api\AtlasBalance.API.exe", "watchdog\AtlasBalance.Watchdog.exe")) {
        $exePath = Join-Path $repairRoot $relativeExe
        New-Item -ItemType Directory -Path (Split-Path -Parent $exePath) -Force | Out-Null
        New-Item -ItemType File -Path $exePath -Force | Out-Null
    }

    $script:calls = New-Object System.Collections.Generic.List[string]
    $script:serviceStartNames = @{ "AtlasBalance.API" = ".\AtlasBalanceApiSvc"; "AtlasBalance.Watchdog" = ".\AtlasBalanceWdogSvc" }
    $script:failAt = ""
    $script:denySids = @()
    $script:localUsers = @{}
    function Get-AtlasWindowsService { param([string]$Name) $script:calls.Add("GetService:$Name"); return [pscustomobject]@{ Name = $Name; StartName = $script:serviceStartNames[$Name] } }
    function Get-AtlasServiceLogonPolicy { param([string]$InstallPath) $script:calls.Add("Policy"); return [pscustomobject]@{ ServiceLogon = @(); DenyServiceLogon = @($script:denySids) } }
    function Get-LocalUser { param([string]$Name, $ErrorAction) if ($script:localUsers.ContainsKey($Name)) { return [pscustomobject]@{ Name = $Name; SID = [pscustomobject]@{ Value = $script:localUsers[$Name] } } } return $null }
    function Test-AtlasLocalGroupMembership { param([string]$MemberSid, [string]$GroupSid) return $false }
    function Initialize-AtlasServiceAccount {
        param([string]$Name, [string]$Description)
        $script:calls.Add("Initialize:$Name")
        if ($script:failAt -eq "Initialize:$Name") { throw "fallo simulado en Initialize $Name" }
        return [pscustomobject]@{ Name = $Name; Principal = ".\$Name"; Sid = "S-1-5-21-9-9-9-" + $Name.Length; Credential = "cred-$Name" }
    }
    function Grant-AtlasLogOnAsService { param($Sids, $InstallPath) $script:calls.Add("GrantLogon"); if ($script:failAt -eq "GrantLogon") { throw "fallo simulado en GrantLogon" } }
    function Protect-AtlasInstallTree { param($InstallPath, $ApiAccount, $WatchdogAccount) $script:calls.Add("Protect"); if ($script:failAt -eq "Protect") { throw "fallo simulado en Protect" } }
    function Install-AtlasUpdateTask { param($InstallPath, $WatchdogAccount) $script:calls.Add("UpdateTask"); if ($script:failAt -eq "UpdateTask") { throw "fallo simulado en UpdateTask" } }
    function Install-AtlasService { param($Name, $DisplayName, $Description, $ExePath, $Credential, $ExpectedPrincipal) $script:calls.Add("Install:${Name}:$Credential") }
    function Grant-AtlasServiceControl { param($ServiceName, $AccountSid) $script:calls.Add("Control:$ServiceName") }

    function Reset-RepairScenario {
        param([string]$FailAt = "", [hashtable]$StartNames = $null)
        $script:calls.Clear()
        $script:failAt = $FailAt
        $script:denySids = @()
        $script:localUsers = @{}
        $script:serviceStartNames = if ($null -ne $StartNames) { $StartNames } else { @{ "AtlasBalance.API" = ".\AtlasBalanceApiSvc"; "AtlasBalance.Watchdog" = ".\AtlasBalanceWdogSvc" } }
    }
    function Get-CallIndex { param([string]$Prefix) for ($i = 0; $i -lt $script:calls.Count; $i++) { if ($script:calls[$i].StartsWith($Prefix)) { return $i } } return -1 }
    function Assert-Throws {
        param([scriptblock]$Action, [string]$Pattern, [string]$Message)
        $thrown = $null
        try { & $Action } catch { $thrown = $_.Exception.Message }
        Assert-True ($null -ne $thrown -and $thrown -match $Pattern) "$Message (excepcion: '$thrown')"
    }

    # Camino feliz: la validacion precede a cualquier cambio.
    Reset-RepairScenario
    $result = Repair-AtlasServiceIdentities -InstallPath $repairRoot
    Assert-True ((Get-CallIndex "Policy") -ge 0 -and (Get-CallIndex "Policy") -lt (Get-CallIndex "Initialize:") -and (Get-CallIndex "GetService:") -lt (Get-CallIndex "Initialize:")) "La validacion no precede a Initialize-AtlasServiceAccount."
    $orderedSteps = @("Initialize:AtlasBalanceApiSvc", "Initialize:AtlasBalanceWdogSvc", "GrantLogon", "Protect", "UpdateTask", "Install:AtlasBalance.Watchdog", "Install:AtlasBalance.API", "Control:AtlasBalance.API", "Control:AtlasBalance.Watchdog")
    $previousIndex = -1
    foreach ($step in $orderedSteps) {
        $stepIndex = Get-CallIndex $step
        Assert-True ($stepIndex -gt $previousIndex) "El paso '$step' no sigue el orden esperado (llamadas: $($script:calls -join ' > '))."
        $previousIndex = $stepIndex
    }
    Assert-True ($result.Api.Name -eq "AtlasBalanceApiSvc" -and $result.Watchdog.Name -eq "AtlasBalanceWdogSvc") "El resultado no devuelve las cuentas migradas."

    # Validaciones que deben abortar SIN cambiar contrasenas.
    Reset-RepairScenario
    Assert-Throws { Repair-AtlasServiceIdentities -InstallPath $repairRoot -WatchdogServiceAccountName "AtlasBalanceWatchdogSvc" } "invalido" "Un nombre de 23 caracteres debe rechazarse"
    Assert-True ((Get-CallIndex "Initialize:") -eq -1) "Se cambio una contrasena pese a un nombre de cuenta invalido."
    Reset-RepairScenario
    Assert-Throws { Repair-AtlasServiceIdentities -InstallPath $repairRoot -ApiServiceAccountName "SameName" -WatchdogServiceAccountName "samename" } "distintas" "Cuentas iguales deben rechazarse"
    Assert-True ((Get-CallIndex "Initialize:") -eq -1) "Se cambio una contrasena con cuentas duplicadas."
    Reset-RepairScenario
    Assert-Throws { Repair-AtlasServiceIdentities -InstallPath (Join-Path $newTempRoot "no-existe") } "falta" "Binarios ausentes deben rechazarse"
    Assert-True ((Get-CallIndex "Initialize:") -eq -1) "Se cambio una contrasena con binarios ausentes."
    Reset-RepairScenario
    $script:localUsers["AtlasBalanceWdogSvc"] = "S-1-5-21-1-2-3-1002"
    $script:denySids = @("S-1-5-21-1-2-3-1002")
    Assert-Throws { Repair-AtlasServiceIdentities -InstallPath $repairRoot } "SeDenyServiceLogonRight" "Una cuenta bloqueada por SeDenyServiceLogonRight debe rechazarse"
    Assert-True ((Get-CallIndex "Initialize:") -eq -1) "Se cambio una contrasena pese a SeDenyServiceLogonRight."

    # Fallo tras cambiar contrasenas: servicios que ya corrian con esa cuenta se re-registran.
    Reset-RepairScenario -FailAt "Protect"
    Assert-Throws { Repair-AtlasServiceIdentities -InstallPath $repairRoot } "fallo simulado en Protect" "Debe relanzarse el error original"
    Assert-True ((Get-CallIndex "Install:AtlasBalance.API:cred-AtlasBalanceApiSvc") -gt (Get-CallIndex "Protect")) "La API no se re-registro con la credencial nueva tras el fallo."
    Assert-True ((Get-CallIndex "Install:AtlasBalance.Watchdog:cred-AtlasBalanceWdogSvc") -gt (Get-CallIndex "Protect")) "El Watchdog no se re-registro con la credencial nueva tras el fallo."
    Reset-RepairScenario -FailAt "UpdateTask"
    Assert-Throws { Repair-AtlasServiceIdentities -InstallPath $repairRoot } "fallo simulado en UpdateTask" "Debe relanzarse el error original"
    Assert-True ((Get-CallIndex "Install:AtlasBalance.API:") -ge 0 -and (Get-CallIndex "Install:AtlasBalance.Watchdog:") -ge 0) "Los servicios no se re-registraron tras fallar la tarea de actualizacion."
    # Fallo en la segunda cuenta: solo la primera tiene credencial nueva.
    Reset-RepairScenario -FailAt "Initialize:AtlasBalanceWdogSvc"
    Assert-Throws { Repair-AtlasServiceIdentities -InstallPath $repairRoot } "fallo simulado en Initialize" "Debe relanzarse el error original"
    Assert-True ((Get-CallIndex "Install:AtlasBalance.API:cred-AtlasBalanceApiSvc") -ge 0 -and (Get-CallIndex "Install:AtlasBalance.Watchdog") -eq -1) "Solo el servicio cuya cuenta cambio de contrasena debe re-registrarse."
    # Instalacion heredada (LocalSystem): seguia funcionando; no se re-registra bajo cuentas sin derecho de inicio.
    Reset-RepairScenario -FailAt "Protect" -StartNames @{ "AtlasBalance.API" = "LocalSystem"; "AtlasBalance.Watchdog" = "LocalSystem" }
    Assert-Throws { Repair-AtlasServiceIdentities -InstallPath $repairRoot } "fallo simulado en Protect" "Debe relanzarse el error original"
    Assert-True ((Get-CallIndex "Install:") -eq -1) "Una instalacion heredada (LocalSystem) no debe re-registrarse bajo cuentas aun no habilitadas."

    # --- 7. Clave publica de release --------------------------------------------
    Assert-True ($mainInstaller.Text -notmatch 'BEGIN PUBLIC KEY') "Instalar-AtlasBalance.ps1 duplica la clave publica embebida; debe usar Get-AtlasDefaultReleaseSigningPublicKeyPem."
    Assert-True ($mainInstaller.Text -match '\$DefaultReleaseSigningPublicKeyPem\s*=\s*Get-AtlasDefaultReleaseSigningPublicKeyPem') "Instalar no obtiene la clave embebida de ServiceSecurity.ps1."
    $embeddedKey = Get-AtlasDefaultReleaseSigningPublicKeyPem
    Assert-True ($embeddedKey -match '^-----BEGIN PUBLIC KEY-----' -and $embeddedKey -match '-----END PUBLIC KEY-----\s*$') "La clave embebida no es un PEM de clave publica."
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path (Join-Path $PSScriptRoot "Actualizar-AtlasBalance.ps1") -Name "Read-JsonFile")))
    . ([scriptblock]::Create((Get-ScriptFunctionText -Path (Join-Path $PSScriptRoot "Actualizar-AtlasBalance.ps1") -Name "Get-PackagedReleasePublicKey")))
    $apiSource = Join-Path $newTempRoot "package-api"
    New-Item -ItemType Directory -Path $apiSource -Force | Out-Null
    Assert-True ((Get-PackagedReleasePublicKey -ApiSource $apiSource) -eq $embeddedKey) "Sin plantilla en el paquete debe usarse la clave embebida."
    $templateFile = Join-Path $apiSource "appsettings.Production.json.template"
    Set-Content -LiteralPath $templateFile -Value '{ "UpdateSecurity": { "ReleaseSigningPublicKeyPem": "PEM-DE-PLANTILLA" } }' -Encoding UTF8
    Assert-True ((Get-PackagedReleasePublicKey -ApiSource $apiSource) -eq "PEM-DE-PLANTILLA") "Con plantilla con clave debe preferirse la del paquete."
    Set-Content -LiteralPath $templateFile -Value '{ "UpdateSecurity": { "ReleaseSigningPublicKeyPem": "" } }' -Encoding UTF8
    Assert-True ((Get-PackagedReleasePublicKey -ApiSource $apiSource) -eq $embeddedKey) "Plantilla con clave en blanco: debe usarse la clave embebida."
    Set-Content -LiteralPath $templateFile -Value 'esto no es json' -Encoding UTF8
    Assert-True ((Get-PackagedReleasePublicKey -ApiSource $apiSource) -eq $embeddedKey) "Plantilla ilegible: debe usarse la clave embebida."

    # --- 5. Orden/ACL de Actualizar y ServiceSecurity ----------------------------
    $copyRunnerIndex = $updaterText.IndexOf('scripts\Run-AtlasElevatedUpdate.ps1") -Destination')
    $repairCallIndex = $updaterText.IndexOf("Repair-AtlasServiceIdentities ``")
    Assert-True ($copyRunnerIndex -gt 0 -and $copyRunnerIndex -lt $repairCallIndex) "Actualizar debe copiar Run-AtlasElevatedUpdate.ps1 a scripts\ antes de migrar identidades."
    $protectIndex = $updaterText.IndexOf('Protect-RestrictedDirectory -Path (Join-Path $InstallPath "exports")')
    $regrantBackups = $updaterText.IndexOf('(Join-Path $InstallPath "backups"), "/grant:r"')
    $regrantExports = $updaterText.IndexOf('(Join-Path $InstallPath "exports"), "/grant:r"')
    Assert-True ($protectIndex -gt 0 -and $regrantBackups -gt $protectIndex -and $regrantExports -gt $regrantBackups) "Actualizar debe volver a conceder Modify a API/Watchdog sobre backups\ y exports\ despues de Protect-RestrictedDirectory."
    Assert-True ($updaterText -match 'exports"\), "/grant:r", "\$\(\$apiServicePrincipal\.ComputerPrincipal\):\(OI\)\(CI\)M", "\$\(\$watchdogServicePrincipal\.ComputerPrincipal\):\(OI\)\(CI\)RX"') "exports\ debe dar Modify a la API y RX al Watchdog."
    Assert-True ($securityModule.Text -match '\*S-1-5-20:\(OI\)\(CI\)RX') "No se concede lectura de PostgreSQL (NetworkService) bajo la raiz protegida."
    Assert-True ($securityModule.Text -match '(?s)"/grant:r".*"/inheritance:r", "/remove:g"') "Protect-AtlasInstallTree debe conceder las ACE antes de cortar la herencia."
    Assert-True ($securityModule.Text -match 'AtlasBalance\\logs') "Protect-AtlasInstallTree no cubre ProgramData\AtlasBalance\logs."
    # La API solo lee su appsettings.Production.json: no puede alterar la clave de firma.
    Assert-True ($securityModule.Text -match 'apiConfigPath, "/inheritance:r", "/grant:r", "\*S-1-5-32-544:F", "\*S-1-5-18:F", "\$\(\$ApiAccount\.ComputerPrincipal\):R"\)') "La API deberia tener solo lectura sobre api\appsettings.Production.json."

    Write-Host "Atlas scripts V-03.03 regression tests OK."
}
finally {
    Remove-Item -LiteralPath $newTempRoot -Recurse -Force -ErrorAction SilentlyContinue
}
