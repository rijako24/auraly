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

$version = '0.1.1-rc101'
$fixture = Join-Path $env:PUBLIC "AuralyQa-$env:GITHUB_RUN_ID-$env:GITHUB_RUN_ATTEMPT"
New-Item -ItemType Directory -Path $fixture | Out-Null
$manifests = @{}
foreach ($release in @('0.1.1-rc97','0.1.1-rc98','0.1.1-rc99',$version)) {
    $file = Join-Path $env:RUNNER_TEMP "$release-manifest.json"
    az storage blob download --account-name stauralydevw5usmo6w --container-name auraly-releases --name "$release/manifest.json" --file $file --auth-mode login --output none
    if ($LASTEXITCODE -ne 0) { throw "No se pudo leer el manifiesto archivado de $release." }
    $manifest = Get-Content -LiteralPath $file -Raw | ConvertFrom-Json
    $tag = git ls-remote --tags origin "refs/tags/auraly-v$release"
    if ($LASTEXITCODE -ne 0 -or "$tag" -notlike "$($manifest.commit)*" -or $manifest.version -ne $release) {
        throw "El manifiesto no corresponde al tag de $release."
    }
    $scope = & ./infrastructure/azure/Resolve-AuralyDeploymentComponents.ps1 -Environment prod -ManifestPath $file
    $manifests[$release] = $manifest
    Write-Output "Archivo verificado: $release, $($manifest.commit), $($scope.Csv)."
}

$posName = "auraly-pos-$version.exe"
$setupPath = Join-Path $env:RUNNER_TEMP $posName
az storage blob download --account-name stauralydevw5usmo6w --container-name auraly-releases --name "$version/$posName" --file $setupPath --auth-mode login --output none
if ($LASTEXITCODE -ne 0) { throw 'No se pudo descargar el instalador archivado de DEV.' }
$artifact = $manifests[$version].artifacts | Where-Object name -eq $posName
$signature = Get-AuthenticodeSignature -LiteralPath $setupPath
$publishedSigner = 'A5CE56783FBE0FBA135F3E507CEA00DE65EFA1B0'
if (!$artifact -or (Get-FileHash -LiteralPath $setupPath).Hash -ne $artifact.sha256 -or
    (Get-Item -LiteralPath $setupPath).Length -ne $artifact.bytes -or
    $signature.SignerCertificate.Thumbprint -ne $publishedSigner -or
    $signature.Status -notin @('Valid', 'NotTrusted', 'UnknownError')) {
    Write-Output "Estado Authenticode del runner: $($signature.Status)."
    throw 'El instalador no coincide con el archivo firmado de DEV.'
}
Write-Output "El archivo coincide byte por byte con el release y el firmante observado en DEV. Estado Authenticode del runner: $($signature.Status)."
$log = Join-Path $env:RUNNER_TEMP 'auraly-qa-setup.log'
$setup = Start-Process -FilePath $setupPath -ArgumentList ('-quiet -norestart -log "{0}"' -f $log) -PassThru -Wait -WindowStyle Hidden
if ($setup.ExitCode -ne 0) {
    Get-Content -LiteralPath $log -Tail 30 -ErrorAction SilentlyContinue
    throw "El instalador devolvió $($setup.ExitCode)."
}
$settings = Get-Content -LiteralPath (Join-Path $installation 'desktopsettings.json') -Raw | ConvertFrom-Json
if ($settings.version -ne $version -or $settings.apiUrl -ne 'https://api-auraly-dev-w5usmo6w.azurewebsites.net') {
    throw 'El bundle instalado no es RC101 de DEV.'
}
$service = Get-Service AuralyPosEdge
$service.WaitForStatus('Running', [TimeSpan]::FromSeconds(25))
Stop-Service -Name AuralyPosEdge
$service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(25))
foreach ($binary in @('edge/Auraly.Pos.Edge.Host.exe','runtime/node.exe')) {
    New-NetFirewallRule -DisplayName "Auraly QA - $binary" -Direction Outbound -Action Block -Protocol TCP -RemotePort 443 -Program (Join-Path $installation $binary) | Out-Null
}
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
if ((Get-Service AuralyPosEdge).Status -ne 'Stopped') { throw 'Edge debe estar detenido antes de abrir Desktop.' }
$watch = [Diagnostics.Stopwatch]::StartNew()
$start = Start-Process -FilePath 'powershell.exe' -Credential $credential -LoadUserProfile -WorkingDirectory $fixture -ArgumentList ('-NoProfile -File "{0}"' -f $launcher) -PassThru -WindowStyle Hidden
if (!$start.WaitForExit(15000) -or $start.ExitCode -ne 0) {
    throw 'No se pudo ejecutar el lanzador como usuario estándar.'
}
$service.WaitForStatus('Running', [TimeSpan]::FromSeconds(55))
Write-Output "El usuario estándar inició Edge desde Desktop en $($watch.ElapsedMilliseconds) ms."
node "$PSScriptRoot/check-browser.mjs" "$fixture/expected.json" $settings.webPort $settings.edgePort
if ($LASTEXITCODE -ne 0) {
    Get-Content -LiteralPath "$fixture/desktop-profile/logs/desktop-error.log" -Tail 18 -ErrorAction SilentlyContinue
    throw 'No se pudo corroborar el acceso local a la caja durante el ensayo.'
}
