$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or !$IsWindows) {
    throw 'Se requiere un runner Windows desechable.'
}
. ./infrastructure/azure/AuralyReleaseDatabaseScripts.ps1
$package = Join-Path $HOME '.dotnet/tools/sqlpackage.exe'
$root = Join-Path $env:RUNNER_TEMP 'auraly-qa-schema'
New-Item -ItemType Directory -Path $root | Out-Null

function ReadArchivedFile([string]$Version, [string]$Name) {
    $destination = Join-Path $root "$Version-$Name"
    az storage blob download --account-name stauralydevw5usmo6w --container-name auraly-releases --name "$Version/$Name" --file $destination --auth-mode login --output none
    if ($LASTEXITCODE) { throw "No se pudo obtener $Name de $Version." }
    return $destination
}

function ReadVerifiedArtifact($Manifest, [string]$Name) {
    $expected = $Manifest.artifacts | Where-Object name -CEQ $Name
    $file = ReadArchivedFile $Manifest.version $Name
    if (!$expected -or (Get-FileHash -LiteralPath $file).Hash -ne $expected.sha256) {
        throw "El artefacto $Name no coincide con el manifiesto."
    }
    return $file
}

$baseline = Get-Content -LiteralPath (ReadArchivedFile '0.1.1-rc97' 'manifest.json') -Raw | ConvertFrom-Json
$target = Get-Content -LiteralPath (ReadArchivedFile '0.1.1-rc99' 'manifest.json') -Raw | ConvertFrom-Json
if ($baseline.commit -ne '44d03080e4fdc909ad873acda54c4f2b7e61434a' -or
    $target.commit -ne 'e94c50a6c5ecc42c5d7505fcbf2851b27876fdf9') {
    throw 'Los manifiestos no corresponden a los commits de RC97 y RC99.'
}
$baselineDacpac = ReadVerifiedArtifact $baseline "auraly-database-$($baseline.version).dacpac"
$targetDacpac = ReadVerifiedArtifact $target "auraly-database-$($target.version).dacpac"
$scripts = @(Get-AuralyReleaseDatabaseScripts -Manifest $target)
$database = 'auraly-qa-rc97-rc99-' + [guid]::NewGuid().ToString('N').Substring(0, 8)
$connectionString = "Server=(localdb)\MSSQLLocalDB;Initial Catalog=$database;Integrated Security=True;Encrypt=False;"
$arguments = @(
    "/TargetConnectionString:$connectionString", '/p:AllowIncompatiblePlatform=True',
    '/p:IgnorePreDeployScript=True', '/p:IgnorePostDeployScript=True', '/p:IgnorePermissions=True',
    '/p:IgnoreRoleMembership=True', '/p:DropExtendedPropertiesNotInSource=False',
    '/p:BlockOnPossibleDataLoss=True', '/p:DropObjectsNotInSource=False',
    '/p:IgnoreColumnOrder=True', '/p:IgnoreWithNocheckOnForeignKeys=True', '/p:CommandTimeout=120'
)

& $package /Action:Publish "/SourceFile:$baselineDacpac" @arguments
if ($LASTEXITCODE) { throw 'No se pudo establecer el esquema inicial exacto de RC97.' }
$connection = [System.Data.SqlClient.SqlConnection]::new($connectionString)
try {
    $connection.Open()
    foreach ($script in $scripts | Where-Object Phase -eq 'cutover') {
        Confirm-AuralyReleaseCutover -Connection $connection -Path (ReadVerifiedArtifact $target $script.FileName) -Sha256 $script.Sha256
    }
    foreach ($script in $scripts | Where-Object Phase -eq 'pre') {
        if (!(Invoke-AuralyReleaseSqlOnce -Connection $connection -Path (ReadVerifiedArtifact $target $script.FileName) -Sha256 $script.Sha256 -ReleaseVersion $target.version -Phase pre)) {
            throw 'El script previo no se ejecutó en el primer intento.'
        }
    }
    $reportPath = Join-Path $root 'direct-upgrade.xml'
    & $package /Action:DeployReport "/SourceFile:$targetDacpac" @arguments "/OutputPath:$reportPath"
    if ($LASTEXITCODE) { throw 'No se pudo generar el plan RC97 a RC99.' }
    [xml]$report = Get-Content -LiteralPath $reportPath -Raw
    $namespace = [Xml.XmlNamespaceManager]::new($report.NameTable)
    $namespace.AddNamespace('d', 'http://schemas.microsoft.com/sqlserver/dac/DeployReport/2012/02')
    $drop = @($report.SelectNodes("//d:Operation[@Name='Drop']/d:Item[@Type='SqlTable' or @Type='SqlColumn']", $namespace))
    if ($drop.Count) { throw 'El plan contiene borrado de tablas o columnas.' }
    & $package /Action:Publish "/SourceFile:$targetDacpac" @arguments
    if ($LASTEXITCODE) { throw 'No se pudo aplicar el esquema exacto de RC99 sobre RC97.' }
    foreach ($script in $scripts | Where-Object Phase -eq 'post') {
        $postFile = ReadVerifiedArtifact $target $script.FileName
        if (!(Invoke-AuralyReleaseSqlOnce -Connection $connection -Path $postFile -Sha256 $script.Sha256 -ReleaseVersion $target.version -Phase post)) {
            throw 'El script posterior no se ejecutó en el primer intento.'
        }
        if (Invoke-AuralyReleaseSqlOnce -Connection $connection -Path $postFile -Sha256 $script.Sha256 -ReleaseVersion $target.version -Phase post) {
            throw 'Se volvió a ejecutar el script posterior ya confirmado.'
        }
    }
    $check = $connection.CreateCommand()
    try {
        $check.CommandText = @'
IF OBJECT_ID(N'purchasing.LatestReceiptPriceCosts', N'IF') IS NULL
    THROW 51000, N'Falta la función de costos de compras de RC99.', 1;
SELECT COUNT(*) FROM reference.Options
WHERE CatalogCode=N'inventory-movement-type' AND Code=N'GoodsReceiptQuantityCorrection' AND IsActive=1;
'@
        if ([int]$check.ExecuteScalar() -ne 1) { throw 'El motivo agregado por RC98 no quedó activo y único.' }
    } finally { $check.Dispose() }
    [pscustomobject]@{from=$baseline.version; to=$target.version; droppedTablesOrColumns=$drop.Count; idempotentPost=$true; catalogPreserved=$true} | ConvertTo-Json -Compress
} finally { $connection.Dispose() }
