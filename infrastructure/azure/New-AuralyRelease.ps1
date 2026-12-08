#Requires -Version 5.1

[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?$')]
    [string]$Version,

    [string]$OutputRoot,

    [switch]$AllowDirty,

    [ValidatePattern('^https://')]
    [string]$PosApiUrl,

    [ValidatePattern('^https://')]
    [string]$ProdPosApiUrl,

    [ValidatePattern('^[0-9A-Fa-f]{40}$')]
    [string]$SigningCertificateThumbprint,

    [ValidatePattern('^https://')]
    [string]$SigningTimestampUrl = 'https://timestamp.digicert.com',

    [Parameter(Mandatory)]
    [string]$PrebuiltAdminPackagePath,

    [string]$IntegrationTestFilter,

    [string]$BaselineQualityRunId
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'AuralyReleaseDatabaseScripts.ps1')
$targetedValidation = -not [string]::IsNullOrWhiteSpace($IntegrationTestFilter)
if ($targetedValidation -and $BaselineQualityRunId -notmatch '^[1-9][0-9]*$') {
    throw 'La validación puntual requiere identificar la regresión base revisada.'
}
if (-not $targetedValidation -and -not [string]::IsNullOrWhiteSpace($BaselineQualityRunId)) {
    throw 'Una regresión base sólo se indica junto al filtro de pruebas puntual.'
}
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    $OutputRoot = Join-Path $repoRoot 'artifacts\releases'
}
$outputRootPath = [IO.Path]::GetFullPath($OutputRoot)
$releasePath = Join-Path $outputRootPath $Version

if ($outputRootPath -ne $repoRoot -and
    -not $outputRootPath.StartsWith($repoRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'OutputRoot debe estar dentro del repositorio.'
}
if ([string]::IsNullOrWhiteSpace($PosApiUrl) -ne [string]::IsNullOrWhiteSpace($ProdPosApiUrl)) {
    throw 'PosApiUrl y ProdPosApiUrl deben configurarse juntos para producir los dos instaladores promovibles.'
}

if (Test-Path -LiteralPath $releasePath) {
    throw "El release $Version ya existe. Los releases son inmutables."
}

$gitStatus = (& git -C $repoRoot status --porcelain=v1)
if (-not $AllowDirty -and $gitStatus) {
    throw 'El arbol de Git tiene cambios. Confirme los cambios antes de crear un release reproducible.'
}

$commit = (& git -C $repoRoot rev-parse HEAD).Trim()
$commitTimestampText = (& git -C $repoRoot show -s --format=%cI $commit).Trim()
$commitTimestamp = [DateTimeOffset]::Parse($commitTimestampText).ToUniversalTime()
$databaseScriptPaths = [ordered]@{}
foreach ($phase in 'cutover', 'pre', 'post') {
    $source = Join-Path $repoRoot "database/Auraly.Database/Scripts/Releases/$Version/$phase.sql"
    if (Test-Path -LiteralPath $source -PathType Leaf) {
        $null = Read-AuralyReleaseSql -Path $source -ReadOnly:($phase -eq 'cutover')
        $databaseScriptPaths[$phase] = $source
    }
}
$temporaryToken = [guid]::NewGuid().ToString('N').Substring(0, 12)
# Next.js standalone output contains deeply nested route segments. Keep the
# staging root intentionally short so WiX never reaches the classic MAX_PATH
# boundary while it binds those immutable payload files.
$temporaryPath = Join-Path ([IO.Path]::GetTempPath()) "ar-$PID-$temporaryToken"
$publishPath = Join-Path $temporaryPath 'publish'

function New-DeterministicZip {
    param(
        [Parameter(Mandatory)][string]$SourceDirectory,
        [Parameter(Mandatory)][string]$DestinationPath
    )

    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem

    $stream = [IO.File]::Open($DestinationPath, [IO.FileMode]::CreateNew)
    try {
        $archive = [IO.Compression.ZipArchive]::new(
            $stream,
            [IO.Compression.ZipArchiveMode]::Create,
            $false)
        try {
            Get-ChildItem -LiteralPath $SourceDirectory -File -Recurse |
                Sort-Object { $_.FullName.Substring($SourceDirectory.Length) } |
                ForEach-Object {
                    $relativePath = $_.FullName.Substring($SourceDirectory.Length).
                        TrimStart('\', '/').Replace('\', '/')
                    $entry = $archive.CreateEntry(
                        $relativePath,
                        [IO.Compression.CompressionLevel]::Optimal)
                    # Stable for the same commit, but distinct between releases so
                    # Azure/Kudu cannot mistake a changed same-size DLL for an old file.
                    $entry.LastWriteTime = $commitTimestamp
                    $input = [IO.File]::OpenRead($_.FullName)
                    $output = $entry.Open()
                    try {
                        $input.CopyTo($output)
                    }
                    finally {
                        $output.Dispose()
                        $input.Dispose()
                    }
                }
        }
        finally {
            $archive.Dispose()
        }
    }
    finally {
        $stream.Dispose()
    }
}

try {
    New-Item -ItemType Directory -Path $releasePath -Force | Out-Null
    New-Item -ItemType Directory -Path $publishPath -Force | Out-Null

    $adminPackage = Get-Item -LiteralPath $PrebuiltAdminPackagePath
    $adminEvidencePath = Join-Path $adminPackage.DirectoryName 'admin-package.json'
    $adminEvidence = Get-Content -LiteralPath $adminEvidencePath -Raw | ConvertFrom-Json
    if ($adminPackage.Name -ne "auraly-admin-$Version.zip" -or $adminEvidence.version -ne $Version -or
        $adminEvidence.commit -ne $commit -or $adminEvidence.platform -ne 'linux-x64' -or
        $adminEvidence.name -ne $adminPackage.Name -or $adminEvidence.bytes -ne $adminPackage.Length -or
        $adminEvidence.sha256 -ne (Get-FileHash -LiteralPath $adminPackage.FullName -Algorithm SHA256).Hash.ToLowerInvariant()) {
        throw 'El frontend precompilado no coincide con el commit, versión, plataforma o hash del release.'
    }
    Copy-Item -LiteralPath $adminPackage.FullName -Destination (Join-Path $releasePath $adminPackage.Name)
    Copy-Item -LiteralPath $adminEvidencePath -Destination (Join-Path $releasePath 'admin-package.json')


    & dotnet restore (Join-Path $repoRoot 'Auraly.Commerce.sln') --locked-mode
    if ($LASTEXITCODE) { throw 'dotnet restore fallo.' }
    & dotnet restore `
        (Join-Path $repoRoot 'src\API\Auraly.Platform.Worker\Auraly.Platform.Worker.csproj') `
        --locked-mode
    if ($LASTEXITCODE) { throw 'dotnet restore de Function fallo.' }
    & dotnet restore `
        (Join-Path $repoRoot 'src\Tests\Auraly.Platform.Tests\Auraly.Platform.Tests.csproj') `
        --locked-mode
    if ($LASTEXITCODE) { throw 'dotnet restore de regresion legacy fallo.' }

    & dotnet build (Join-Path $repoRoot 'Auraly.Commerce.sln') `
        -c Release --no-restore --warnaserror `
        -p:ContinuousIntegrationBuild=true `
        -p:Deterministic=true `
        "-p:PathMap=$repoRoot=/_/src"
    if ($LASTEXITCODE) { throw 'dotnet build de Auraly Commerce fallo.' }

    & dotnet build `
        (Join-Path $repoRoot 'src\API\Auraly.Platform.Worker\Auraly.Platform.Worker.csproj') `
        -c Release --no-restore --warnaserror `
        -p:ContinuousIntegrationBuild=true `
        -p:Deterministic=true `
        "-p:PathMap=$repoRoot=/_/src"
    if ($LASTEXITCODE) { throw 'dotnet build de Function fallo.' }

    & dotnet build `
        (Join-Path $repoRoot 'src\Tests\Auraly.Platform.Tests\Auraly.Platform.Tests.csproj') `
        -c Release --no-restore --warnaserror `
        -p:ContinuousIntegrationBuild=true `
        -p:Deterministic=true `
        "-p:PathMap=$repoRoot=/_/src"
    if ($LASTEXITCODE) { throw 'dotnet build de regresion legacy fallo.' }

    # Latency gates measure the application, without retaining the solution's
    # MSBuild nodes and compiler server alongside the test host and SQL Server.
    & dotnet build-server shutdown
    if ($LASTEXITCODE) { throw 'No se pudieron liberar los servidores de compilación antes de medir.' }

    if ($targetedValidation) {
        $testResults = Join-Path $temporaryPath 'targeted-test-results'
        & dotnet test (Join-Path $repoRoot 'tests\Auraly.ServerSlice.IntegrationTests\Auraly.ServerSlice.IntegrationTests.csproj') `
            -c Release --no-build --filter $IntegrationTestFilter `
            --logger 'trx;LogFileName=targeted.trx' --results-directory $testResults
        if ($LASTEXITCODE) { throw 'La validación puntual del release falló.' }
        [xml]$testReport = Get-Content (Join-Path $testResults 'targeted.trx') -Raw
        if ([int]$testReport.TestRun.ResultSummary.Counters.executed -eq 0) {
            throw 'El filtro puntual no ejecutó ninguna prueba.'
        }
    }
    else {
        & dotnet test (Join-Path $repoRoot 'src\Tests\Auraly.Platform.Tests\Auraly.Platform.Tests.csproj') `
            -c Release --no-build --logger 'console;verbosity=minimal'
        if ($LASTEXITCODE) { throw 'La regresion legacy fallo.' }

        & (Join-Path $repoRoot 'tests\Auraly.Foundation.Tests\bin\Release\net8.0\playwright.ps1') install --only-shell chromium
        if ($LASTEXITCODE) { throw 'No se pudo instalar el navegador PDF fijado por el release.' }

        & dotnet test (Join-Path $repoRoot 'tests\Auraly.Foundation.Tests\Auraly.Foundation.Tests.csproj') `
            -c Release --no-build --logger 'console;verbosity=minimal'
        if ($LASTEXITCODE) { throw 'Las pruebas de Auraly Foundation fallaron.' }

        & dotnet test (Join-Path $repoRoot 'tests\Auraly.Pos.Edge.Host.Tests\Auraly.Pos.Edge.Host.Tests.csproj') `
            -c Release --no-build --logger 'console;verbosity=minimal'
        if ($LASTEXITCODE) { throw 'Las pruebas de POS Edge fallaron.' }

        & dotnet test (Join-Path $repoRoot 'tests\Auraly.Desktop.Tests\Auraly.Desktop.Tests.csproj') `
            -c Release --no-build --logger 'console;verbosity=minimal'
        if ($LASTEXITCODE) { throw 'Las pruebas del actualizador de escritorio fallaron.' }

        & dotnet test (Join-Path $repoRoot 'tests\Auraly.ServerSlice.IntegrationTests\Auraly.ServerSlice.IntegrationTests.csproj') `
            -c Release --no-build --filter 'Isolation!=FreshProcess' --logger 'console;verbosity=minimal'
        if ($LASTEXITCODE) { throw 'Las regresiones reales de API, pedidos y facturación fallaron.' }

        # Measure portfolio workloads after the general test host exits, using
        # the same memory and latency gates as the isolated quality run.
        & dotnet test (Join-Path $repoRoot 'tests\Auraly.ServerSlice.IntegrationTests\Auraly.ServerSlice.IntegrationTests.csproj') `
            -c Release --no-build --filter 'Isolation=FreshProcess' --logger 'console;verbosity=minimal'
        if ($LASTEXITCODE) { throw 'El presupuesto de rendimiento de cartera no se cumplió.' }
    }

    $functionPublish = Join-Path $publishPath 'function'
    & dotnet publish (Join-Path $repoRoot 'src\API\Auraly.Platform.Worker\Auraly.Platform.Worker.csproj') `
        -c Release --no-restore -o $functionPublish `
        -p:ContinuousIntegrationBuild=true `
        -p:Deterministic=true `
        "-p:PathMap=$repoRoot=/_/src"
    if ($LASTEXITCODE) { throw 'La publicacion de Function fallo.' }

    $enginesPublish = Join-Path $publishPath 'engines-function'
    Push-Location (Join-Path $repoRoot 'src\API\Auraly.Commerce.Worker')
    try {
        & dotnet restore Auraly.Commerce.Worker.csproj --locked-mode
        if ($LASTEXITCODE) { throw 'La restauración de la Function de motores falló.' }
        & dotnet publish Auraly.Commerce.Worker.csproj -c Release --no-restore -o $enginesPublish `
            -p:ContinuousIntegrationBuild=true -p:Deterministic=true "-p:PathMap=$repoRoot=/_/src"
        if ($LASTEXITCODE) { throw 'La publicación de la Function de motores falló.' }
    }
    finally {
        Pop-Location
    }

    $apiPublish = Join-Path $publishPath 'api'
    & dotnet publish (Join-Path $repoRoot 'src\API\Auraly.Api\Auraly.Api.csproj') `
        -c Release --no-restore -o $apiPublish `
        -p:PlaywrightPlatform=linux-x64 `
        -p:ContinuousIntegrationBuild=true `
        -p:Deterministic=true `
        "-p:PathMap=$repoRoot=/_/src"
    if ($LASTEXITCODE) { throw 'La publicacion de Auraly API fallo.' }
    if (-not (Test-Path (Join-Path $apiPublish '.playwright/node/linux-x64/node'))) {
        throw 'El paquete API no contiene el driver PDF para Linux.'
    }

    $consoleProject = Join-Path $repoRoot 'src/Console/Auraly.Console/Auraly.Console.csproj'
    $consoleMetadata = & dotnet (Join-Path $repoRoot 'src/Console/Auraly.Console/bin/Release/net8.0/Auraly.Console.dll') reporting-projection-version
    if ($LASTEXITCODE -or "$consoleMetadata" -notmatch '^[1-9][0-9]*$') {
        throw 'No se pudo leer la versión canónica de reporting del binario del release.'
    }
    $reportingProjectionVersion = [int]$consoleMetadata
    $reportingPublish = Join-Path $publishPath 'reporting-maintenance'
    & dotnet publish $consoleProject -c Release --no-restore -o $reportingPublish `
        -p:PlaywrightPlatform=linux-x64 -p:ContinuousIntegrationBuild=true -p:Deterministic=true "-p:PathMap=$repoRoot=/_/src"
    if ($LASTEXITCODE) { throw 'Falló la publicación de la consola canónica de reporting.' }
    foreach ($settingsName in @('appsettings.json','appSettings.json')) {
        $settingsPath = Join-Path $reportingPublish $settingsName
        if (Test-Path -LiteralPath $settingsPath) { Remove-Item -LiteralPath $settingsPath }
    }

    & dotnet build (Join-Path $repoRoot 'database\Auraly.Database\Auraly.Database.sqlproj') `
        -c Release --no-restore
    if ($LASTEXITCODE) { throw 'La compilacion de base de datos fallo.' }

    if ($PosApiUrl) {
        $adminPath = Join-Path $repoRoot 'admin'
        $nextOutputPath = Join-Path $adminPath '.next'
        if (Test-Path -LiteralPath $nextOutputPath) {
            [IO.Directory]::Delete($nextOutputPath, $true)
        }
        Push-Location $adminPath
        try {
            & npm ci
            if ($LASTEXITCODE) { throw 'npm ci fallo.' }
        }
        finally {
            Pop-Location
        }
    }

    $posInstallerHashes = @{}
    if ($PosApiUrl) {
        $posTargets = @(
            @{ Key = 'dev'; ApiUrl = $PosApiUrl; Name = "auraly-pos-$Version.exe" },
            @{ Key = 'prod'; ApiUrl = $ProdPosApiUrl; Name = "auraly-pos-prod-$Version.exe" }
        )
        foreach ($target in $posTargets) {
            $posArtifactPath = Join-Path $temporaryPath "pos-installer-$($target.Key)"
            & (Join-Path $repoRoot 'scripts\Build-AuralyPosInstaller.ps1') `
                -ApiUrl $target.ApiUrl `
                -Version $Version `
                -Configuration Release `
                -ArtifactPath $posArtifactPath `
                -SigningCertificateThumbprint $SigningCertificateThumbprint `
                -SigningTimestampUrl $SigningTimestampUrl `
                -RequireSignature
            if ($LASTEXITCODE) { throw "La construcción del instalador POS $($target.Key) falló." }
            $posSetup = Join-Path $posArtifactPath 'Auraly Setup.exe'
            if (-not (Test-Path -LiteralPath $posSetup)) {
                throw "La construcción del instalador POS $($target.Key) no produjo Auraly Setup.exe."
            }
            $destination = Join-Path $releasePath $target.Name
            Copy-Item -LiteralPath $posSetup -Destination $destination
            $posInstallerHashes[$target.Key] =
                (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash.ToLowerInvariant()
        }
        if ($PosApiUrl -ne $ProdPosApiUrl -and
            $posInstallerHashes['dev'] -eq $posInstallerHashes['prod']) {
            throw 'Los instaladores DEV y PROD resultaron idénticos aunque usan endpoints distintos.'
        }
    }
    New-DeterministicZip `
        -SourceDirectory $functionPublish `
        -DestinationPath (Join-Path $releasePath "auraly-function-$Version.zip")
    New-DeterministicZip `
        -SourceDirectory $enginesPublish `
        -DestinationPath (Join-Path $releasePath "auraly-engines-function-$Version.zip")
    New-DeterministicZip `
        -SourceDirectory $apiPublish `
        -DestinationPath (Join-Path $releasePath "auraly-api-$Version.zip")
    New-DeterministicZip `
        -SourceDirectory $reportingPublish `
        -DestinationPath (Join-Path $releasePath "auraly-reporting-maintenance-$Version.zip")

    Copy-Item -LiteralPath `
        (Join-Path $repoRoot 'database\Auraly.Database\bin\Release\Auraly.Database.dacpac') `
        -Destination (Join-Path $releasePath "auraly-database-$Version.dacpac")

    $databaseScripts = [ordered]@{}
    foreach ($phase in $databaseScriptPaths.Keys) {
        $artifactName = "auraly-database-$phase-$Version.sql"
        Copy-Item -LiteralPath $databaseScriptPaths[$phase] -Destination (Join-Path $releasePath $artifactName)
        $databaseScripts[$phase] = $artifactName
    }

    $artifacts = Get-ChildItem -LiteralPath $releasePath -File |
        Sort-Object Name |
        ForEach-Object {
            [ordered]@{
                name = $_.Name
                bytes = $_.Length
                sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            }
        }

    $manifest = [ordered]@{
        product = 'AURALY'
        version = $Version
        commit = $commit
        reportingProjectionVersion = $reportingProjectionVersion
        enginesFunction = $true
        databaseScripts = $databaseScripts
        dirty = [bool]$gitStatus
        validation = [ordered]@{
            scope = if ($targetedValidation) { 'Targeted' } else { 'Full' }
            baselineQualityRunId = $BaselineQualityRunId
            integrationTestFilter = $IntegrationTestFilter
        }
        createdUtc = [DateTimeOffset]::UtcNow.ToString('O')
        dotnetSdk = (& dotnet --version).Trim()
        node = (& node --version).Trim()
        npm = (& npm --version).Trim()
        posInstallers = if ($PosApiUrl) {
            @(
                [ordered]@{
                    environment = 'dev'
                    apiUrl = $PosApiUrl
                    name = "auraly-pos-$Version.exe"
                    sha256 = $posInstallerHashes['dev']
                },
                [ordered]@{
                    environment = 'prod'
                    apiUrl = $ProdPosApiUrl
                    name = "auraly-pos-prod-$Version.exe"
                    sha256 = $posInstallerHashes['prod']
                })
        }
        else { @() }
        artifacts = @($artifacts)
    }
    $manifestJson = $manifest | ConvertTo-Json -Depth 5
    [IO.File]::WriteAllText(
        (Join-Path $releasePath 'manifest.json'),
        $manifestJson,
        [Text.UTF8Encoding]::new($false))

    Write-Host "Release AURALY $Version creado en $releasePath" -ForegroundColor Green
}
catch {
    if (Test-Path -LiteralPath $releasePath) {
        Remove-Item -LiteralPath $releasePath -Recurse -Force
    }
    throw
}
finally {
    if (Test-Path -LiteralPath $temporaryPath) {
        $temporaryRemoved = $false
        for ($attempt = 1; $attempt -le 6 -and -not $temporaryRemoved; $attempt++) {
            try {
                Remove-Item -LiteralPath $temporaryPath -Recurse -Force -ErrorAction Stop
                $temporaryRemoved = $true
            }
            catch {
                if ($attempt -eq 6) {
                    Write-Warning "No fue posible limpiar el directorio temporal '$temporaryPath': $($_.Exception.Message)"
                }
                else {
                    Start-Sleep -Seconds 1
                }
            }
        }
    }
}
