$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or !$IsWindows) {
    throw 'Se requiere un runner Windows desechable.'
}
$installation = Join-Path $env:ProgramFiles 'Auraly'
$operationalData = Join-Path $env:ProgramData 'Auraly/PosEdge'
if ((Get-Service AuralyPosEdge -ErrorAction SilentlyContinue) -or
    (Test-Path -LiteralPath $installation) -or (Test-Path -LiteralPath $operationalData)) {
    throw 'La máquina de ensayo ya contiene una instalación o datos de Auraly.'
}

$previous = '0.1.1-rc92'
$version = '0.1.1-rc101'
$apiUrl = 'https://api-auraly-prod-7sov4nxc.azurewebsites.net'
$fixture = Join-Path $env:PUBLIC "AuralyQa-$env:GITHUB_RUN_ID-$env:GITHUB_RUN_ATTEMPT"
New-Item -ItemType Directory -Path $fixture | Out-Null

function ReadArchivedFile([string]$Release, [string]$Name) {
    $destination = Join-Path $env:RUNNER_TEMP "$Release-$Name"
    az storage blob download --account-name stauralydevw5usmo6w --container-name auraly-releases --name "$Release/$Name" --file $destination --auth-mode login --no-progress --output none
    if ($LASTEXITCODE -ne 0) { throw "No se pudo descargar $Name de $Release." }
    return $destination
}

function InstallArchivedPackage([string]$Release) {
    $manifest = Get-Content -LiteralPath (ReadArchivedFile $Release 'manifest.json') -Raw | ConvertFrom-Json
    $tag = git ls-remote --tags origin "refs/tags/auraly-v$Release"
    if ($LASTEXITCODE -ne 0 -or "$tag" -notlike "$($manifest.commit)*" -or $manifest.version -ne $Release) {
        throw "El manifiesto no corresponde al tag de $Release."
    }
    $posName = "auraly-pos-prod-$Release.exe"
    $artifact = $manifest.artifacts | Where-Object name -eq $posName
    $setupPath = ReadArchivedFile $Release $posName
    $signature = Get-AuthenticodeSignature -LiteralPath $setupPath
    $publishedSigner = 'A5CE56783FBE0FBA135F3E507CEA00DE65EFA1B0'
    if (!$artifact -or (Get-FileHash -LiteralPath $setupPath).Hash -ne $artifact.sha256 -or
        (Get-Item -LiteralPath $setupPath).Length -ne $artifact.bytes -or
        $signature.SignerCertificate.Thumbprint -ne $publishedSigner -or
        $signature.Status -notin @('Valid', 'NotTrusted', 'UnknownError')) {
        throw "El instalador $Release no coincide con el archivo firmado esperado."
    }
    $log = Join-Path $env:RUNNER_TEMP "auraly-qa-$Release-setup.log"
    $setup = Start-Process -FilePath $setupPath -ArgumentList ('-quiet -norestart -log "{0}"' -f $log) -PassThru -Wait -WindowStyle Hidden
    if ($setup.ExitCode -ne 0) {
        Get-Content -LiteralPath $log -Tail 32 -ErrorAction SilentlyContinue
        throw "El instalador $Release devolvió $($setup.ExitCode)."
    }
    $settings = Get-Content -LiteralPath (Join-Path $installation 'desktopsettings.json') -Raw | ConvertFrom-Json
    if ($settings.version -ne $Release -or $settings.apiUrl -ne $apiUrl) {
        throw "El bundle instalado no corresponde a $Release."
    }
    Write-Host "Instalador $Release de PROD comprobado por hash, firmante y versión. Authenticode del runner: $($signature.Status)."
    return $settings
}

# Block the Windows executables' HTTPS requests before installing either bundle.
Set-NetFirewallProfile -Profile Domain,Private,Public -Enabled True
foreach ($binary in @('Auraly.Desktop.exe','edge/Auraly.Pos.Edge.Host.exe','runtime/node.exe')) {
    New-NetFirewallRule -DisplayName "Auraly QA - $binary" -Direction Outbound -Action Block -Protocol TCP -RemotePort 443 -Program (Join-Path $installation $binary) | Out-Null
}
$settings = InstallArchivedPackage $previous
$service = Get-Service AuralyPosEdge
$service.WaitForStatus('Running', [TimeSpan]::FromSeconds(25))
Stop-Service -Name AuralyPosEdge
$service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(25))
dotnet run --project "$PSScriptRoot/PosInstalledRehearsal.csproj" -c Release -- "$fixture/expected.json"
if ($LASTEXITCODE -ne 0) { throw 'Falló el aprovisionamiento aislado de la caja ficticia.' }

$user = 'AuralyQaCashier'
$password = ConvertTo-SecureString ("Qa!" + [guid]::NewGuid().ToString("N") + 'Z2') -AsPlainText -Force
New-LocalUser -Name $user -Password $password | Out-Null
$account = "$env:COMPUTERNAME\$user"
$usersGroup = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-545')
if ((Get-LocalGroupMember -SID $usersGroup).Name -notcontains $account) {
    Add-LocalGroupMember -SID $usersGroup -Member $account
}
$credential = [PSCredential]::new($account, $password)
$null = & icacls.exe $fixture /grant ($account + ':(OI)(CI)M')
if ($LASTEXITCODE -ne 0) { throw 'No se pudo habilitar la carpeta temporal del usuario de prueba.' }
$launcher = Join-Path $fixture 'start-pos.ps1'
@'
$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if ([Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'El cajero ficticio no debe ser administrador.'
}
$env:AURALY_POS_DATA_DIRECTORY = Join-Path $PSScriptRoot 'desktop-profile'
$env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = '--remote-debugging-port=49177 --remote-debugging-address=127.0.0.1'
$app = Start-Process -FilePath (Join-Path $env:ProgramFiles 'Auraly/Auraly.Desktop.exe') -PassThru -WindowStyle Hidden
$app.Id | Set-Content -LiteralPath (Join-Path $PSScriptRoot 'desktop-pid.txt')
'@ | Set-Content -LiteralPath $launcher

function RunCashierDesktop($Settings, [string]$Phase) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $start = Start-Process -FilePath 'powershell.exe' -Credential $credential -LoadUserProfile -WorkingDirectory $fixture -ArgumentList ('-NoProfile -File "{0}"' -f $launcher) -PassThru -WindowStyle Hidden
    if (!$start.WaitForExit(25000) -or $start.ExitCode -ne 0) {
        throw 'No se pudo ejecutar el lanzador como usuario estándar.'
    }
    (Get-Service AuralyPosEdge).WaitForStatus('Running', [TimeSpan]::FromSeconds(55))
    Write-Output "Edge está en ejecución durante $Phase. Tiempo observado: $($watch.ElapsedMilliseconds) ms."
    node "$PSScriptRoot/check-browser.mjs" "$fixture/expected.json" $Settings.webPort $Settings.edgePort $Phase "$fixture/before.json"
    if ($LASTEXITCODE -ne 0) {
        Get-Content -LiteralPath "$fixture/desktop-profile/logs/desktop-error.log" -Tail 18 -ErrorAction SilentlyContinue
        throw "No se pudo comprobar la caja durante $Phase."
    }
}

Start-Service AuralyPosEdge
RunCashierDesktop $settings before
$oldDesktop = [int](Get-Content -LiteralPath "$fixture/desktop-pid.txt" -Raw)
$settings = InstallArchivedPackage $version
if (Get-Process -Id $oldDesktop -ErrorAction SilentlyContinue) {
    throw 'La actualización dejó abierto el escritorio de la versión anterior.'
}
$service = Get-Service AuralyPosEdge
$service.WaitForStatus('Running', [TimeSpan]::FromSeconds(25))
Stop-Service -Name AuralyPosEdge
$service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(25))
if ((Get-Service AuralyPosEdge).Status -ne 'Stopped') { throw 'Edge debe estar detenido antes de abrir RC101.' }
RunCashierDesktop $settings after
