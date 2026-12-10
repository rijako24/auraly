using System.Diagnostics;
using System.Text.Json;

namespace Auraly.Foundation.Tests;

public sealed class DatabaseUpgradeMigrationTests
{
    [Theory]
    [InlineData("Valid", true)]
    [InlineData("Tampered", false)]
    [InlineData("MissingAdmin", false)]
    [InlineData("MissingReportingMaintenance", false)]
    [InlineData("InvalidReportingVersion", false)]
    [InlineData("WrongVersion", false)]
    [InlineData("PathEscape", false)]
    public async Task Immutable_release_validation_checks_actual_artifacts_before_publication(string scenario, bool expected)
    {
        var script = Path.Combine(FindRepositoryRoot(), "infrastructure", "azure", "Test-AuralyReleaseArtifacts.ps1");
        var folder = Path.Combine(Path.GetTempPath(), $"auraly-release-proof-{Guid.NewGuid():N}");
        try
        {
            using var result = JsonDocument.Parse(await RunPowerShellAsync("""
                param([string]$Entry,[string]$Folder,[string]$Scenario)
                $ErrorActionPreference='Stop'
                New-Item -ItemType Directory -Path $Folder | Out-Null
                $version='0.1.1-proof'
                $names=@('auraly-admin-0.1.1-proof.zip','auraly-api-0.1.1-proof.zip','auraly-function-0.1.1-proof.zip',
                  'auraly-database-0.1.1-proof.dacpac','auraly-pos-0.1.1-proof.exe','auraly-pos-prod-0.1.1-proof.exe',
                  'auraly-reporting-maintenance-0.1.1-proof.zip')
                $artifacts=@(foreach($name in $names){
                  $path=Join-Path $Folder $name; [IO.File]::WriteAllBytes($path,[byte[]](1,2,3))
                  @{name=$name;bytes=3;sha256=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()}
                })
                if($Scenario -eq 'MissingAdmin'){$artifacts=@($artifacts|Where-Object {$_.name -notlike 'auraly-admin-*'})}
                if($Scenario -eq 'MissingReportingMaintenance'){$artifacts=@($artifacts|Where-Object {$_.name -notlike 'auraly-reporting-maintenance-*'})}
                if($Scenario -eq 'PathEscape'){$artifacts[0].name='../outside.zip'}
                if($Scenario -eq 'WrongVersion'){$version='0.1.2-proof'}
                $projectionVersion=if($Scenario -eq 'InvalidReportingVersion'){0}else{6}
                @{product='AURALY';version=$version;commit=('a'*40);dirty=$false;artifacts=$artifacts;reportingProjectionVersion=$projectionVersion}|ConvertTo-Json -Depth 6|Set-Content (Join-Path $Folder 'manifest.json')
                if($Scenario -eq 'Tampered'){[IO.File]::WriteAllBytes((Join-Path $Folder $names[0]),[byte[]](3,2,1))}
                $passed=$false
                try{$manifest=& $Entry -ReleaseRoot $Folder -ReleaseVersion '0.1.1-proof';$passed=$manifest.version -eq '0.1.1-proof'}catch{$passed=$false}
                @{passed=$passed}|ConvertTo-Json -Compress
                """, script, folder, scenario));
            Assert.Equal(expected, result.RootElement.GetProperty("passed").GetBoolean());
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task Reviewed_opening_preview_is_read_only_and_has_the_same_source_hash_in_fresh_processes()
    {
        var script = Path.Combine(FindRepositoryRoot(), "infrastructure", "azure", "Invoke-ReviewedMegafruverOpening.ps1");
        var evidence = Path.Combine(Path.GetTempPath(), $"auraly-opening-preview-{Guid.NewGuid():N}.json");
        string? hash = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            using var preview = JsonDocument.Parse(await RunPowerShellAsync("""
                param([string]$Entry,[string]$Evidence)
                function az { throw 'Preview attempted Azure access.' }
                & $Entry -ActorUserId ([guid]::Empty) -Preview -EvidencePath $Evidence
                """, script, evidence));
            var root = preview.RootElement;
            Assert.False(root.GetProperty("DatabaseTouched").GetBoolean());
            Assert.Equal("auraly-release-closure-20261116", root.GetProperty("TargetDatabase").GetString());
            var actualHash = root.GetProperty("PayloadHash").GetString();
            Assert.Equal(64, actualHash!.Length);
            Assert.Equal("E725DB7AC6579B75E3A6A2ACF501F17305E724A81FEA9F0641C83B136963FA50", actualHash);
            Assert.Equal("2026-09-15T00:00:00-05:00", root.GetProperty("Plan").GetProperty("OccurredAt").GetString());
            hash ??= actualHash;
            Assert.Equal(hash, actualHash);
            Assert.False(File.Exists(evidence));
        }
    }

    [Fact]
    public async Task Reviewed_opening_rejects_unconfirmed_production_before_any_access()
    {
        var script = Path.Combine(FindRepositoryRoot(), "infrastructure", "azure", "Invoke-ReviewedMegafruverOpening.ps1");
        var result = await RunPowerShellAsync("""
            param([string]$Entry)
            $ErrorActionPreference='Stop'
            function az { throw 'Unauthorized Azure access.' }
            try {
              & $Entry -ActorUserId ([guid]::Empty) -Environment prod -Apply -EvidencePath 'unused.json'
              throw 'Production was not blocked.'
            } catch {
              if($_.Exception.Message -notlike 'Producción exige*'){throw}
              'BlockedBeforeAccess'
            }
            """, script);
        Assert.Equal("BlockedBeforeAccess", result.Trim());
    }

    [Fact]
    public void Database_release_uses_only_its_archived_pre_and_post_scripts()
    {
        var pipeline = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "infrastructure", "azure", "Publish-AuralyReleasePipeline.ps1"));
        var pre = pipeline.IndexOf("Phase = 'pre'", StringComparison.Ordinal);
        var plan = pipeline.IndexOf("'/Action:DeployReport'", StringComparison.Ordinal);
        var publish = pipeline.IndexOf("'/Action:Publish'", plan, StringComparison.Ordinal);
        var post = pipeline.IndexOf("Phase = 'post'", publish, StringComparison.Ordinal);
        Assert.True(pre >= 0 && plan > pre && publish > plan && post > publish);
        Assert.Contains("'/p:IgnorePreDeployScript=True'", pipeline, StringComparison.Ordinal);
        Assert.Contains("'/p:IgnorePostDeployScript=True'", pipeline, StringComparison.Ordinal);
        Assert.Contains("'/p:DropExtendedPropertiesNotInSource=False'", pipeline, StringComparison.Ordinal);
        Assert.DoesNotContain("$reviewedMigrations", pipeline, StringComparison.Ordinal);
        Assert.DoesNotContain("20261113_RetireAcceptedAccountConfiguration.sql", pipeline, StringComparison.Ordinal);
        Assert.DoesNotContain("20261121_BackfillReportingSourceReferences.sql", pipeline, StringComparison.Ordinal);
        Assert.DoesNotContain("20261121_ProjectReturnOfficialTotals.sql", pipeline, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Direct_local_publication_refuses_azure_and_cloud_bootstrap_checks_for_an_empty_database()
    {
        var root = FindRepositoryRoot();
        var local = Path.Combine(root, "database", "Auraly.Database", "Scripts", "Publish.ps1");
        var result = await RunPowerShellAsync("""
            param([string]$Entry)
            function dotnet { throw 'Attempted a direct publication.' }
            try { & $Entry -ServerInstance 'tcp:auraly-dev.database.windows.net,1433' -DatabaseName 'auraly-dev' }
            catch { $_.Exception.Message }
            """, local);
        Assert.Contains("publica el release", result, StringComparison.Ordinal);

        var bootstrap = File.ReadAllText(Path.Combine(root, "infrastructure", "azure", "Publish-AuralyDatabase.ps1"));
        var onlyEmpty = bootstrap.IndexOf("SELECT COUNT(*) FROM sys.tables WHERE is_ms_shipped = 0", StringComparison.Ordinal);
        var publish = bootstrap.IndexOf("'/Action:Publish'", StringComparison.Ordinal);
        Assert.True(onlyEmpty >= 0 && publish > onlyEmpty);
    }

    [Theory]
    // Every installer publication restarts the API to activate its descriptor.
    [InlineData("pos-installer", "database,api,function,admin,pos-installer", 1)]
    [InlineData("pos-installer", "pos-installer", 1)]
    [InlineData("api", "api", 1)]
    [InlineData("api", "database,api,function,admin,pos-installer", 1)]
    [InlineData("function", "function", 0)]
    [InlineData("api,pos-installer", "database,api,function,admin,pos-installer", 1)]
    public async Task Installer_publication_waits_for_the_restarted_api_in_every_release_scope(
        string components, string recordedScope, int expectedChecks)
    {
        var pipeline = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "infrastructure", "azure", "Publish-AuralyReleasePipeline.ps1"));
        var start = pipeline.IndexOf("$apiStatus = if (", StringComparison.Ordinal);
        var end = pipeline.IndexOf("$functionStatus = if (", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var script = $$"""
            $ErrorActionPreference='Stop'
            $selectedComponents='{{components}}'.Split(',')
            $manifest=@{deploymentComponents='{{recordedScope}}'.Split(',')}
            $configuration=@{Api='api.test'}
            $checks=[Collections.Generic.List[string]]::new()
            function Wait-HttpHealthy { param([string]$Uri) $checks.Add($Uri); return @{status=200} }
            {{pipeline[start..end]}}
            ConvertTo-Json -InputObject @($checks.ToArray()) -Compress
            """;
        using var result = JsonDocument.Parse(await RunPowerShellAsync(script));
        Assert.Equal(expectedChecks, result.RootElement.GetArrayLength());
        Assert.All(result.RootElement.EnumerateArray(), check =>
            Assert.Equal("https://api.test.azurewebsites.net/health", check.GetString()));
    }

    [Fact]
    public void Database_cutover_stops_old_writers_and_requires_compatible_binaries_in_every_environment()
    {
        var pipeline = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "infrastructure", "azure", "Publish-AuralyReleasePipeline.ps1"));
        var cutover = pipeline.IndexOf("$databaseCutover =", StringComparison.Ordinal);
        var stopApi = pipeline.IndexOf("az webapp stop", cutover, StringComparison.Ordinal);
        var stopWorker = pipeline.IndexOf("az functionapp stop", cutover, StringComparison.Ordinal);
        var stopped = pipeline.IndexOf("$apiState -ne 'Stopped' -or $workerState -ne 'Stopped'", cutover, StringComparison.Ordinal);
        var publish = pipeline.IndexOf("    Publish-Database\n", cutover, StringComparison.Ordinal);
        if (publish < 0) publish = pipeline.IndexOf("    Publish-Database\r\n", cutover, StringComparison.Ordinal);
        Assert.True(cutover >= 0 && stopApi > cutover && stopWorker > stopApi && stopped > stopWorker && publish > stopped);
        Assert.Contains("$databaseCutover = $selectedComponents -contains 'database'", pipeline, StringComparison.Ordinal);
        Assert.Contains("$selectedComponents -notcontains 'api' -or $selectedComponents -notcontains 'function'", pipeline, StringComparison.Ordinal);
        Assert.Contains("$manifest.deploymentComponents -notcontains 'admin'", pipeline, StringComparison.Ordinal);
        Assert.Contains("Publish-AuralyApiPackage.ps1", pipeline, StringComparison.Ordinal);
        Assert.Contains("az functionapp start", pipeline, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("dev", "database,api,function,admin", false, "Stopped", 2, 1, null)]
    [InlineData("dev", "database,api,function,admin", false, "Stopped", 0, 0, "pre.sql o post.sql", null, false)]
    [InlineData("prod", "database,api,function,admin", false, "Stopped", 0, 0, "pre.sql o post.sql", null, false)]
    [InlineData("prod", "database,api,function,admin", false, "Stopped", 2, 1, null)]
    [InlineData("dev", "database,api,function", false, "Stopped", 0, 0, "junto con Admin")]
    [InlineData("dev", "database,api", false, "Stopped", 0, 0, "API y Worker compatibles")]
    [InlineData("dev", "database,function", false, "Stopped", 0, 0, "API y Worker compatibles")]
    [InlineData("dev", "database,api,function,admin", true, "Stopped", 1, 0, "detener la API")]
    [InlineData("dev", "database,api,function,admin", false, "Running", 2, 0, "detención")]
    [InlineData("dev", "api,function", false, "Stopped", 0, 0, null)]
    [InlineData("dev", "database,api,function,admin", false, "Stopped", 0, 0, "requiere un paquete compatible", "Stopped")]
    [InlineData("dev", "database,api,function,admin,engines-function", false, "Stopped", 0, 0, "debe estar aprovisionada")]
    [InlineData("dev", "database,api,function,admin,engines-function", false, "Stopped", 3, 0, "detención de la Function de motores", "Running")]
    [InlineData("dev", "database,api,function,admin,engines-function", false, "Stopped", 3, 1, null, "Stopped")]
    [InlineData("prod", "database,api,function,admin", false, "Stopped", 0, 0, "validación de corte", null, true, false)]
    [InlineData("dev", "database,api,function,admin", false, "Stopped", 2, 1, null, null, true, true)]
    public async Task Canonical_cutover_guards_execute_before_publication(
        string environment, string components, bool failStop, string observedState, int expectedStops, int expectedStarts,
        string? expectedIssue, string? enginesState = null, bool hasScript = true, bool? cutoverPasses = null)
    {
        var pipeline = await File.ReadAllTextAsync(Path.Combine(FindRepositoryRoot(), "infrastructure", "azure", "Publish-AuralyReleasePipeline.ps1"));
        var start = pipeline.IndexOf("$databaseCutover =", StringComparison.Ordinal);
        var end = pipeline.IndexOf("if ($selectedComponents -contains 'database')", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        // Execute the real guard with Azure replaced at its I/O boundary. Never
        // run publication or duplicate the deployment conditions in the test.
        var guard = pipeline[start..end];
        var published = pipeline.IndexOf("Assert-LastExitCode 'OneDeploy de Function fallo'", StringComparison.Ordinal);
        var restartStart = pipeline.IndexOf("        if (", published, StringComparison.Ordinal);
        var restartEnd = pipeline.IndexOf("        Sync-FunctionRuntimeSettingsFromApi", restartStart, StringComparison.Ordinal);
        Assert.True(published >= 0 && restartStart > published && restartEnd > restartStart);
        // This is the real post-publication start branch, executed only after
        // successful guards and a simulated successful package publication.
        var restart = pipeline[restartStart..restartEnd];
        var script = $$"""
            $ErrorActionPreference='Stop'
            $Environment='{{environment}}'
            # The workflow publishes Admin in its own job. The cloud adapter
            # receives only its components; the immutable manifest owns the
            # complete scope used to require the coordinated Admin cutover.
            $manifest=@{deploymentComponents='{{components}}'.Split(',')}
            $selectedComponents=@($manifest.deploymentComponents|Where-Object {$_ -ne 'admin'})
            $manifest.enginesFunction=$selectedComponents -contains 'engines-function'
            $configuration=@{ResourceGroup='test';Api='api';Function='worker';EnginesFunction='engines'}
            $events=[Collections.Generic.List[string]]::new()
            $releasePath='fixture'
            function Get-AuralyReleaseDatabaseScripts {
                param($Manifest)
                if ({{(hasScript ? "$true" : "$false")}} -and $selectedComponents -contains 'database') {
                    [pscustomobject]@{FileName='pre.sql';Phase='pre'}
                }
                if ({{(cutoverPasses.HasValue ? "$true" : "$false")}}) {
                    [pscustomobject]@{FileName='cutover.sql';Phase='cutover'}
                }
            }
            function Read-AuralyReleaseSql { param([string]$Path,[switch]$ReadOnly) }
            function Publish-Database {
                param([switch]$CheckCutover)
                if (-not $CheckCutover) { throw 'Esta prueba no publica la base de datos.' }
                $events.Add('cutover')
                if ({{(cutoverPasses == false ? "$true" : "$false")}}) { throw 'Falló la validación de corte' }
            }
            function az {
              $events.Add(($args -join ' '))
              $global:LASTEXITCODE={{(failStop ? 1 : 0)}}
            }
            function Assert-LastExitCode { param([string]$Message) if($LASTEXITCODE -ne 0){throw $Message} }
            function Assert-OfflineLeaseSigningConfiguration {}
            function Invoke-AzJson {
              param([string[]]$Arguments)
              if ($Arguments[0] -eq 'resource') {
                if ('{{enginesState}}') { [pscustomobject]@{name='engines'} }
                return
              }
              if ($Arguments -contains 'engines') {
                return [pscustomobject]@{state='{{enginesState}}';properties=@{state='{{enginesState}}'} }
              }
              return [pscustomobject]@{state='{{observedState}}'}
            }
            $issue=$null
            try {
            {{guard}}
            {{restart}}
            } catch {$issue=$_.Exception.Message}
            [pscustomobject]@{events=$events.ToArray();issue=$issue}|ConvertTo-Json -Compress
            """;
        using var result = JsonDocument.Parse(await RunPowerShellAsync(script));
        var events = result.RootElement.GetProperty("events").EnumerateArray().Select(item => item.GetString()!).ToArray();
        if (cutoverPasses.HasValue) Assert.Equal("cutover", events[0]);
        var stops = events.Where(item => item.Contains(" stop ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(expectedStops, stops.Length);
        Assert.Equal(expectedStarts, events.Count(item => item.StartsWith("functionapp start ", StringComparison.Ordinal)));
        if (expectedStops > 0) Assert.StartsWith("webapp stop ", stops[0]);
        if (expectedStops > 1) Assert.StartsWith("functionapp stop ", stops[1]);
        if (expectedStops > 2) Assert.Contains("--name engines", stops[2], StringComparison.Ordinal);
        var issue = result.RootElement.GetProperty("issue");
        if (expectedIssue is null) Assert.Equal(JsonValueKind.Null, issue.ValueKind);
        else Assert.Contains(expectedIssue, issue.GetString(), StringComparison.Ordinal);

    }

    [Theory]
    [InlineData("SELECT N'GO\nGO';\nGO\nSELECT 2;", true)]
    [InlineData("SELECT N'$(Unexpected)';\nGO\n", false)]
    [InlineData("BEGIN TRANSACTION;\nSELECT 1;\nCOMMIT;", false)]
    [InlineData("SELECT 1;\nGO 2\n", false)]
    [InlineData("DELETE FROM dbo.UserRoles;", false)]
    [InlineData("DELETE p FROM [dbo].[Permissions] AS p;", false)]
    [InlineData("UPDATE p SET Resource=N'new' FROM dbo.Permissions AS p;", false)]
    [InlineData("UPDATE dbo.Businesses SET IsActive=0;\nGO\nDELETE p FROM [dbo].[Permissions] AS p;", false)]
    [InlineData("UPDATE dbo.Businesses SET IsActive=0;\nGO\nDELETE FROM dbo.UserRoles;", false)]
    [InlineData("SELECT N'GO\nGO';\nGO\nSELECT 2;", true, true)]
    [InlineData("UPDATE dbo.Businesses SET IsActive=0;", false, true)]
    [InlineData("EXEC(N'SELECT 1');", false, true)]
    [InlineData("SELECT * INTO dbo.Copy FROM dbo.Businesses;", false, true)]
    public async Task Release_sql_preserves_batches_and_rejects_commands_outside_its_contract(
        string contents, bool valid, bool readOnly = false)
    {
        var helper = Path.Combine(FindRepositoryRoot(), "infrastructure", "azure", "AuralyReleaseDatabaseScripts.ps1");
        var path = Path.Combine(Path.GetTempPath(), $"auraly-release-{Guid.NewGuid():N}.sql");
        try
        {
            await File.WriteAllTextAsync(path, contents);
            using var result = JsonDocument.Parse(await RunPowerShellAsync("""
                param([string]$Entry,[string]$Path,[string]$ReadOnly)
                . $Entry
                $issue=$null
                try { $batches=@(Read-AuralyReleaseSql -Path $Path -ReadOnly:($ReadOnly -eq 'True')) }
                catch { $issue=$_.Exception.Message }
                @{batches=$batches;issue=$issue} | ConvertTo-Json -Compress
                """, helper, path, readOnly.ToString()));
            Assert.Equal(valid, result.RootElement.GetProperty("issue").ValueKind == JsonValueKind.Null);
            if (valid)
            {
                var batches = result.RootElement.GetProperty("batches");
                Assert.Equal(2, batches.GetArrayLength());
                Assert.Contains("GO\nGO", batches[0].GetString(), StringComparison.Ordinal);
                Assert.Equal("SELECT 2;", batches[1].GetString()!.Trim());
            }
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    [Fact]
    public async Task Release_sql_allows_the_new_order_permission_in_a_separate_batch_from_accounting_updates()
    {
        var root = FindRepositoryRoot();
        var helper = Path.Combine(root, "infrastructure", "azure", "AuralyReleaseDatabaseScripts.ps1");
        var release = Path.Combine(root, "database", "Auraly.Database", "Scripts", "Releases", "0.1.1-rc77");
        using var result = JsonDocument.Parse(await RunPowerShellAsync("""
            param([string]$Entry,[string]$Release)
            $ErrorActionPreference = 'Stop'
            . $Entry
            $batches = @(Read-AuralyReleaseSql -Path (Join-Path $Release 'post.sql'))
            @{batches=$batches} | ConvertTo-Json -Compress
            """, helper, release));
        var batches = result.RootElement.GetProperty("batches").EnumerateArray()
            .Select(batch => batch.GetString()!).ToArray();
        var permissionBatch = Assert.Single(batches, batch => batch.Contains("INSERT dbo.Permissions", StringComparison.Ordinal));
        Assert.Contains("WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions", permissionBatch, StringComparison.Ordinal);
        Assert.Contains(batches, batch => batch.Contains("UPDATE reason SET CounterpartAccountId", StringComparison.Ordinal));
        Assert.DoesNotContain("UPDATE reason", permissionBatch, StringComparison.Ordinal);
        Assert.Contains(batches, batch => batch.Contains("inventory.OrderReservedInventory", StringComparison.Ordinal));
    }

    [Fact]
    public void Order_site_backfill_precedes_the_constraint_and_has_one_historical_owner()
    {
        var root = FindRepositoryRoot();
        const string migrationName = "20260914_BackfillSellerOrderSites.sql";
        var migration = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "Migrations", migrationName));
        var pipeline = File.ReadAllText(Path.Combine(
            root, "infrastructure", "azure", "Publish-AuralyReleasePipeline.ps1"));
        var fastDevelopment = File.ReadAllText(Path.Combine(
            root, ".github", "workflows", "deploy-dev-fast.yml"));
        Assert.DoesNotContain(migrationName, pipeline, StringComparison.Ordinal);
        Assert.DoesNotContain(migrationName, fastDevelopment, StringComparison.Ordinal);
        Assert.Contains("WHERE orders.CustomerId IS NOT NULL AND orders.PartySiteId IS NULL", migration,
            StringComparison.Ordinal);
        Assert.Contains("ORDER BY candidate.IsPrimary DESC", migration, StringComparison.Ordinal);
        Assert.Contains("BEGIN TRANSACTION", migration, StringComparison.Ordinal);
        Assert.Contains("COMMIT TRANSACTION", migration, StringComparison.Ordinal);
        Assert.Contains("THROW 51320", migration, StringComparison.Ordinal);
        Assert.Contains("THROW 51321", migration, StringComparison.Ordinal);
        Assert.Contains("reporting.SalesReportingJobs", migration, StringComparison.Ordinal);
        Assert.Contains("JSON_MODIFY(job.SourcePayloadJson,'$.partySiteId'", migration,
            StringComparison.Ordinal);
        Assert.Contains("SourcePayloadHash=HASHBYTES('SHA2_256'", migration,
            StringComparison.Ordinal);
        Assert.Contains("Latin1_General_100_BIN2_UTF8", migration, StringComparison.Ordinal);
        Assert.Contains("job.Status IN(N'Pending',N'Failed')", migration,
            StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE dbo.SalesDocuments ADD CustomerPartySiteId", migration,
            StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE dbo.SalesDrafts ADD CustomerPartySiteId", migration,
            StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE dbo.Receivables ADD PartySiteId", migration,
            StringComparison.Ordinal);
        Assert.Contains("THROW 51325", migration, StringComparison.Ordinal);
        Assert.Contains("THROW 51326", migration, StringComparison.Ordinal);
        Assert.Contains("THROW 51327", migration, StringComparison.Ordinal);
        Assert.Contains("SET CustomerPartySiteId=orders.PartySiteId", migration,
            StringComparison.Ordinal);
        Assert.Contains("SET PartySiteId=document.CustomerPartySiteId", migration,
            StringComparison.Ordinal);
        Assert.Contains("ORDER BY candidate.IsPrimary DESC", migration,
            StringComparison.Ordinal);

        var drafts = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Tables", "SalesDrafts.sql"));
        var documents = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Tables", "SalesDocuments.sql"));
        var receivables = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Tables", "Receivables.sql"));
        Assert.Contains("CK_SalesDrafts_CustomerSitePair", drafts, StringComparison.Ordinal);
        Assert.Contains("CK_SalesDocuments_CustomerSitePair", documents, StringComparison.Ordinal);
        Assert.Contains("[PartySiteId] UNIQUEIDENTIFIER NULL", receivables,
            StringComparison.Ordinal);
        Assert.Contains("CK_Receivables_Debtor", receivables,
            StringComparison.Ordinal);
        Assert.Contains("[CustomerId] IS NOT NULL AND [PartyId] IS NULL AND [PartySiteId] IS NOT NULL", receivables,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Reporting_site_backfill_is_part_of_post_deployment_and_uses_canonical_documents()
    {
        var root = FindRepositoryRoot();
        const string migrationName = "20260914_BackfillReportingPartySites.sql";
        var migration = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "Migrations", migrationName));
        var postDeployment = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "PostDeployment.sql"));

        Assert.Contains(migrationName, postDeployment, StringComparison.Ordinal);
        Assert.Contains("document.CustomerPartySiteId", migration, StringComparison.Ordinal);
        Assert.Contains("orders.PartySiteId", migration, StringComparison.Ordinal);
        Assert.Contains("SET CustomerPartySiteId=orders.PartySiteId", migration,
            StringComparison.Ordinal);
        Assert.Contains("SET PartySiteId=document.CustomerPartySiteId", migration,
            StringComparison.Ordinal);
        Assert.Contains("BEGIN TRANSACTION", migration, StringComparison.Ordinal);
        Assert.Contains("COMMIT TRANSACTION", migration, StringComparison.Ordinal);
        Assert.Contains("THROW 51322", migration, StringComparison.Ordinal);
        Assert.Contains("THROW 51323", migration, StringComparison.Ordinal);
        Assert.Contains("WHERE orders.Source=1 AND document.CustomerId IS NOT NULL", migration,
            StringComparison.Ordinal);
        Assert.Contains("THROW 51324", migration, StringComparison.Ordinal);
        Assert.DoesNotContain("PartySites candidate", migration, StringComparison.Ordinal);
    }

    [Fact]
    public void Historical_receivables_cutover_is_not_replayed_and_never_retro_posts()
    {
        var root = FindRepositoryRoot();
        var pipeline = File.ReadAllText(Path.Combine(root, "infrastructure", "azure",
            "Publish-AuralyReleasePipeline.ps1"));
        var migration = File.ReadAllText(Path.Combine(root, "database",
            "Auraly.Database", "Scripts", "Migrations",
            "20260907_AlignReceivablesWithAccountingSource.sql"));
        Assert.DoesNotContain("20260907_AlignReceivablesWithAccountingSource.sql", pipeline, StringComparison.Ordinal);
        Assert.Contains("AccountingEntryRequired,", migration, StringComparison.Ordinal);
        Assert.Contains("N'CommercialEffectsApplied'", migration, StringComparison.Ordinal);
        Assert.DoesNotContain("AccountingTenantSettings", migration, StringComparison.Ordinal);
        Assert.Contains("THROW 51407", migration, StringComparison.Ordinal);
    }

    [Fact]
    public void Organization_scope_cutover_is_safe_after_legacy_columns_were_removed()
    {
        var migration = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "database", "Auraly.Database", "Scripts",
            "Migrations", "20260730_CollapseOrganizationScope.sql"));

        Assert.Contains("BusinessId on each canonical table already",
            migration, StringComparison.Ordinal);
        Assert.Contains("@DropLegacyLocationForeignKeys",
            migration, StringComparison.Ordinal);
        Assert.Contains("@DropLegacyLocationColumns",
            migration, StringComparison.Ordinal);
        Assert.DoesNotContain("l.BusinessId", migration,
            StringComparison.Ordinal);

        var pipeline = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "infrastructure", "azure",
            "Publish-AuralyReleasePipeline.ps1"));
        Assert.DoesNotContain("20260730_CollapseOrganizationScope.sql", pipeline, StringComparison.Ordinal);

        var preDeployment = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "database", "Auraly.Database", "Scripts",
            "PreDeployment.sql"));
        Assert.DoesNotContain("20260730_CollapseOrganizationScope.sql",
            preDeployment, StringComparison.Ordinal);
    }

    [Fact]
    public void Fiscal_document_backfill_runs_after_the_dacpac_and_binds_legacy_columns_dynamically()
    {
        var root = FindRepositoryRoot();
        var migration = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "Migrations",
            "20260801_CreateFiscalDocumentRoot.sql"));
        var preDeployment = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "PreDeployment.sql"));
        var postDeployment = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "PostDeployment.sql"));

        Assert.DoesNotContain("CREATE TABLE dbo.FiscalDocuments", migration,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("EXEC sys.sp_executesql", migration,
            StringComparison.Ordinal);
        Assert.Contains("COL_LENGTH(N'dbo.SalesDocuments',N'BusinessId') IS NOT NULL",
            migration, StringComparison.Ordinal);
        Assert.DoesNotContain("20260801_CreateFiscalDocumentRoot.sql", preDeployment,
            StringComparison.Ordinal);
        Assert.Contains("20260801_CreateFiscalDocumentRoot.sql", postDeployment,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Pricing_cutover_preserves_historical_scope_and_expires_ambiguous_catalog_sessions()
    {
        var root = FindRepositoryRoot();
        var preDeployment = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "PreDeployment.sql"));
        var pipeline = File.ReadAllText(Path.Combine(
            root, "infrastructure", "azure", "Publish-AuralyReleasePipeline.ps1"));
        var migration = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "Migrations",
            "20260904_MigratePromotionAndChannelPricing.sql"));
        var postDeployment = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "PostDeployment.sql"));
        var completion = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "Migrations",
            "20260904_CompletePromotionScopeMigration.sql"));

        Assert.DoesNotContain("20260904_MigratePromotionAndChannelPricing.sql", preDeployment,
            StringComparison.Ordinal);
        Assert.DoesNotContain("20260904_MigratePromotionAndChannelPricing.sql", pipeline,
            StringComparison.Ordinal);
        Assert.Contains("INSERT dbo.PriceChannelItemMigration", migration,
            StringComparison.Ordinal);
        Assert.DoesNotContain("sp_rename N'dbo.ResolvedPriceChannelItems'", migration,
            StringComparison.Ordinal);
        Assert.Contains("DELETE FROM dbo.CatalogSyncSessions", migration,
            StringComparison.Ordinal);
        Assert.Contains("INSERT dbo.PromotionBusinessScopeMigration", migration,
            StringComparison.Ordinal);
        Assert.Contains("COL_LENGTH(N'dbo.Promotions', N'BusinessId') IS NOT NULL",
            migration, StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE SCHEMA pricing", migration,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("20260904_CompletePromotionScopeMigration.sql", postDeployment,
            StringComparison.Ordinal);
        Assert.Contains("INSERT pricing.PromotionBusinessScopes", completion,
            StringComparison.Ordinal);
        Assert.Contains("DROP TABLE dbo.PromotionBusinessScopeMigration", completion,
            StringComparison.Ordinal);
        Assert.Contains("INSERT dbo.PriceChannelItems", completion,
            StringComparison.Ordinal);
        Assert.Contains("DROP TABLE dbo.ResolvedPriceChannelItems", completion,
            StringComparison.Ordinal);
        Assert.Contains("SET TenantId=promotion.TenantId", migration,
            StringComparison.Ordinal);
        Assert.Contains("different tenant than its promotion", migration,
            StringComparison.Ordinal);
        var resolveCategory = migration.IndexOf(
            "SET ProductCategoryId=category.ProductCategoryId", StringComparison.Ordinal);
        var removeConditionName = migration.IndexOf(
            "ALTER TABLE dbo.PromotionConditions DROP COLUMN CategoryName", StringComparison.Ordinal);
        var removeBenefitName = migration.IndexOf(
            "ALTER TABLE dbo.PromotionBenefits DROP COLUMN CategoryName", StringComparison.Ordinal);
        Assert.True(resolveCategory >= 0 && removeConditionName > resolveCategory,
            "Promotion category identifiers must be preserved before removing condition names.");
        Assert.True(removeBenefitName > resolveCategory,
            "Promotion category identifiers must be preserved before removing benefit names.");
        Assert.Contains("must resolve to exactly one category in its business", migration,
            StringComparison.Ordinal);
        Assert.Contains("COL_LENGTH(N'dbo.PromotionConditions', N'CategoryName') IS NOT NULL",
            migration, StringComparison.Ordinal);
        Assert.Contains("COL_LENGTH(N'dbo.PromotionBenefits', N'CategoryName') IS NOT NULL",
            migration, StringComparison.Ordinal);
        Assert.Contains("@LegacyConditionCategoryRows > 0", migration,
            StringComparison.Ordinal);
        Assert.Contains("@LegacyBenefitCategoryRows > 0", migration,
            StringComparison.Ordinal);
        Assert.Contains("NULLIF(LTRIM(RTRIM(CategoryName))", migration,
            StringComparison.Ordinal);
        Assert.DoesNotContain("DROP TABLE dbo.Promotions", migration,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Production_database_deployment_skips_demo_tenant_seeds()
    {
        var root = FindRepositoryRoot();
        var databaseRoot = Path.Combine(root, "database", "Auraly.Database");
        var demoSeeds = new[]
        {
            "SeedAdminUser.sql",
            "SeedDevBusiness.sql",
            "SeedRadaConcept.sql",
            "SeedInmobiliariaDemo.sql",
            "SeedLuisPetitBarber.sql",
            "SeedSolorzanoBusinessIdentity.sql",
            "SeedSolorzanoAgentConfiguration.sql",
            "SeedCJDistribuciones.sql",
            "SeedDigitalShop.sql",
            "SeedAndinaSantander.sql",
            "SeedAndinaProductCategories.sql",
            "SeedMedidental.sql",
            "SeedCJWhatsAppNumber.sql"
        };

        foreach (var seed in demoSeeds)
        {
            var contents = File.ReadAllText(Path.Combine(
                databaseRoot, "Scripts", "Seeds", seed));
            Assert.Contains("LOWER(N'$(DeploymentEnvironment)') = N'prod'", contents,
                StringComparison.Ordinal);
            Assert.Contains("RETURN;", contents, StringComparison.Ordinal);
        }

        foreach (var migration in new[]
                 {
                     "RenameDigitalShopAgentCatalina.sql"
                 })
        {
            var contents = File.ReadAllText(Path.Combine(
                databaseRoot, "Scripts", "Migrations", migration));
            Assert.Contains("LOWER(N'$(DeploymentEnvironment)') = N'prod'", contents,
                StringComparison.Ordinal);
            Assert.Contains("RETURN;", contents, StringComparison.Ordinal);
        }

        var auralySeed = File.ReadAllText(Path.Combine(
            databaseRoot, "Scripts", "Seeds", "SeedAuraly.sql"));
        Assert.DoesNotContain("seed de demostración omitido", auralySeed,
            StringComparison.OrdinalIgnoreCase);

        var project = File.ReadAllText(Path.Combine(
            databaseRoot, "Auraly.Database.sqlproj"));
        Assert.Contains("SqlCmdVariable Include=\"DeploymentEnvironment\"", project,
            StringComparison.Ordinal);
        Assert.Contains("<DefaultValue>dev</DefaultValue>", project,
            StringComparison.Ordinal);

        var pipeline = File.ReadAllText(Path.Combine(
            root, "infrastructure", "azure", "Publish-AuralyReleasePipeline.ps1"));
        Assert.Contains("/p:IgnorePostDeployScript=True", pipeline,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Tax_responsibilities_and_certificate_alert_permission_are_seeded_canonically()
    {
        var root = FindRepositoryRoot();
        var options = File.ReadAllText(Path.Combine(root, "database", "Auraly.Database",
            "Scripts", "Seeds", "SeedReferenceOptions.sql"));
        var platform = File.ReadAllText(Path.Combine(root, "database", "Auraly.Database",
            "Scripts", "Seeds", "SeedAuralyPlatformAdministration.sql"));

        Assert.Contains("N'tax-responsibility'", options, StringComparison.Ordinal);
        Assert.Contains("N'R-99-PN'", options, StringComparison.Ordinal);
        Assert.Contains("N'O-13'", options, StringComparison.Ordinal);
        Assert.Contains("platform.fiscal_certificates.expiry.read", platform,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Database_deployment_does_not_reconcile_roles_or_assignments()
    {
        var root = FindRepositoryRoot();
        var scripts = Path.Combine(root, "database", "Auraly.Database", "Scripts");
        var deployment = File.ReadAllText(Path.Combine(scripts, "PostDeployment.sql"));
        var includes = deployment.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith(@":r .\", StringComparison.Ordinal))
            .Select(line => line[5..].Replace('\\', Path.DirectorySeparatorChar));
        foreach (var include in includes)
        {
            var script = File.ReadAllText(Path.Combine(scripts, include));
            Assert.DoesNotMatch(@"(?i)\bdbo\]?\s*\.\s*\[?(AppRoles|RolePermissions|UserRoles)\b", script);
            Assert.DoesNotMatch(@"(?im)^\s*DELETE\s+(?:FROM\s+)?(?:\[?dbo\]?\.)?\[?Permissions\b", script);
            Assert.DoesNotContain("EXEC dbo.RestaurantWaiterRoleEnsure", script, StringComparison.OrdinalIgnoreCase);
        }

        var releasePipeline = File.ReadAllText(Path.Combine(root,
            "infrastructure", "azure", "Publish-AuralyReleasePipeline.ps1"));
        Assert.DoesNotMatch(@"(?i)\bdbo\.(AppRoles|RolePermissions|UserRoles)\b", releasePipeline);
    }

    [Fact]
    public void Canonical_seed_keeps_roles_and_supplier_but_creates_no_fictitious_people()
    {
        var root = FindRepositoryRoot();
        var databaseRoot = Path.Combine(root, "database", "Auraly.Database");
        var auraly = File.ReadAllText(Path.Combine(
            databaseRoot, "Scripts", "Seeds", "SeedAuraly.sql"));
        var roles = File.ReadAllText(Path.Combine(
            root, "src", "Infrastructure", "Auraly.Platform.Infrastructure", "Identity",
            "SqlTenantProvisioningStore.cs"));
        var accounting = File.ReadAllText(Path.Combine(
            databaseRoot, "StoredProcedures", "AccountingDefaultsProvision.sql"));

        Assert.DoesNotContain("INSERT INTO dbo.Employees", auraly,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("INSERT INTO dbo.EmployeeServices", auraly,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("MERGE dbo.EmployeeWorkingHours", auraly,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("RequireEmployee = 0", auraly, StringComparison.Ordinal);
        Assert.Contains("N'Cajero',N'CASHIER'", roles, StringComparison.Ordinal);
        Assert.Contains("N'Supervisor',N'SUPERVISOR'", roles, StringComparison.Ordinal);
        Assert.Contains(
            "N'users.read',N'users.create',N'users.update',N'users.delete',N'users.assign_role',N'users.remove_role'",
            roles,
            StringComparison.Ordinal);
        Assert.Contains(
            "N'roles.read',N'roles.create',N'roles.update',N'roles.delete',N'roles.assign_permissions'",
            roles,
            StringComparison.Ordinal);
        Assert.Contains("N'OCASIONAL'", accounting, StringComparison.Ordinal);
        Assert.Contains("N'Gasto ocasional / sin proveedor'", accounting,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Fiscal_document_backfill_only_migrates_complete_sales_invoices()
    {
        var migration = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "database",
            "Auraly.Database",
            "Scripts",
            "Migrations",
            "20260801_CreateFiscalDocumentRoot.sql"));

        Assert.Contains("d.DocumentType=N''SalesInvoice''", migration, StringComparison.Ordinal);
        Assert.Contains("d.FiscalNumber IS NOT NULL", migration, StringComparison.Ordinal);
        Assert.Contains("d.FiscalStatus IS NOT NULL", migration, StringComparison.Ordinal);
    }

    [Fact]
    public void Canonical_platform_tenant_migration_preserves_key_uniqueness()
    {
        var migration = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "database",
            "Auraly.Database",
            "Scripts",
            "Migrations",
            "20260817_NormalizeAuralyPlatformTenantKey.sql"));

        Assert.Contains("TenantKey=N''@auraly''", migration, StringComparison.Ordinal);
        Assert.Contains("TenantId<>@AuralyTenantId", migration, StringComparison.Ordinal);
        Assert.Contains("UPDATE dbo.Tenants", migration, StringComparison.Ordinal);
    }

    [Fact]
    public void Tenant_branding_migration_preserves_the_existing_business_logo_before_removing_it()
    {
        var migration = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(),
            "database",
            "Auraly.Database",
            "Scripts",
            "Migrations",
            "20260823_MoveBusinessLogoToTenant.sql"));

        var copy = migration.IndexOf(
            "SET LogoMediaRef = business.LogoUrl", StringComparison.Ordinal);
        var remove = migration.IndexOf(
            "ALTER TABLE dbo.Businesses DROP COLUMN LogoUrl", StringComparison.Ordinal);

        Assert.True(copy >= 0, "La migración no preserva el logo existente.");
        Assert.True(remove > copy, "La columna anterior se retira antes de preservar el logo.");
        Assert.Contains("COL_LENGTH(N'dbo.Businesses', N'LogoUrl')", migration,
            StringComparison.Ordinal);
        Assert.Contains("EXEC sys.sp_executesql", migration, StringComparison.Ordinal);

        var pipeline = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "infrastructure", "azure",
            "Publish-AuralyReleasePipeline.ps1"));
        Assert.DoesNotContain("20260823_MoveBusinessLogoToTenant.sql", pipeline,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Fiscal_credentials_migration_consolidates_each_tenant_before_removing_business_scope()
    {
        var root = FindRepositoryRoot();
        var migration = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "Migrations",
            "20260824_MoveFiscalCredentialsToTenant.sql"));

        var consolidate = migration.IndexOf("PARTITION BY TenantId", StringComparison.Ordinal);
        var remove = migration.IndexOf("DROP COLUMN BusinessId", StringComparison.Ordinal);
        Assert.True(consolidate >= 0, "La migración no consolida las credenciales por tenant.");
        Assert.True(remove > consolidate,
            "La migración elimina BusinessId antes de preservar una credencial por tenant.");
        Assert.Contains("FK_FiscalCredentialSecrets_Tenants", migration, StringComparison.Ordinal);
        Assert.Contains("EXEC sys.sp_executesql", migration, StringComparison.Ordinal);
        Assert.True(migration.Split("EXEC sys.sp_executesql", StringSplitOptions.None).Length >= 5,
            "Cada cambio de metadatos dependiente debe compilarse después del anterior.");

        var preDeployment = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "PreDeployment.sql"));
        Assert.DoesNotContain("20260824_MoveFiscalCredentialsToTenant.sql", preDeployment,
            StringComparison.Ordinal);

        var pipeline = File.ReadAllText(Path.Combine(
            root, "infrastructure", "azure", "Publish-AuralyReleasePipeline.ps1"));
        Assert.DoesNotContain("20260824_MoveFiscalCredentialsToTenant.sql", pipeline, StringComparison.Ordinal);
    }

    [Fact]
    public void Purchase_evidence_migration_compiles_column_dependent_work_after_the_alter()
    {
        var root = FindRepositoryRoot();
        var migration = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "Migrations",
            "20260825_AddPurchaseEvidence.sql"));

        var addColumn = migration.IndexOf(
            "ALTER TABLE dbo.GoodsReceipts ADD PurchaseEvidenceType", StringComparison.Ordinal);
        var deferredBackfill = migration.IndexOf(
            "EXEC sys.sp_executesql", addColumn, StringComparison.Ordinal);
        Assert.True(addColumn >= 0 && deferredBackfill > addColumn,
            "El backfill debe compilarse después de crear PurchaseEvidenceType.");
        Assert.DoesNotContain("\nGO", migration.Replace("\r\n", "\n"),
            StringComparison.Ordinal);

        var pipeline = File.ReadAllText(Path.Combine(
            root, "infrastructure", "azure", "Publish-AuralyReleasePipeline.ps1"));
        Assert.DoesNotContain("20260825_AddPurchaseEvidence.sql", pipeline, StringComparison.Ordinal);
    }

    [Fact]
    public void Price_channel_upgrade_normalizes_legacy_values_before_checks_are_revalidated()
    {
        var root = FindRepositoryRoot();
        var migration = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "Migrations",
            "20260828_NormalizePriceChannelValues.sql"));
        var pipeline = File.ReadAllText(Path.Combine(
            root, "infrastructure", "azure", "Publish-AuralyReleasePipeline.ps1"));

        Assert.Contains("Strategy = N''FixedMarginOverAverageCost''", migration,
            StringComparison.Ordinal);
        Assert.Contains("Value IS NULL OR Value < 0", migration,
            StringComparison.Ordinal);
        Assert.Contains("WHEN Value IS NULL OR Value < 0 THEN 0", migration,
            StringComparison.Ordinal);
        Assert.Contains("Strategy = N''PercentageOverAverageCost''", migration,
            StringComparison.Ordinal);
        Assert.Contains("Strategy = N''ProductMarginAdjustment''", migration,
            StringComparison.Ordinal);
        Assert.DoesNotContain("\nGO", migration.Replace("\r\n", "\n"),
            StringComparison.Ordinal);
        Assert.DoesNotContain("RETURN", migration, StringComparison.Ordinal);
        Assert.DoesNotContain("20260828_NormalizePriceChannelValues.sql", pipeline,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Price_channel_upgrade_converts_average_cost_markup_to_latest_cost_margin_before_dacpac()
    {
        var root = FindRepositoryRoot();
        var migrationName = "20260828_ReplaceAverageCostMarkupWithLatestCostMargin.sql";
        var migration = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "Migrations", migrationName));
        var pipeline = File.ReadAllText(Path.Combine(
            root, "infrastructure", "azure", "Publish-AuralyReleasePipeline.ps1"));

        Assert.Contains("NOCHECK CONSTRAINT CK_PriceChannels_Strategy", migration, StringComparison.Ordinal);
        Assert.Contains("NOCHECK CONSTRAINT CK_PriceChannels_Value", migration, StringComparison.Ordinal);
        Assert.DoesNotContain("DROP CONSTRAINT CK_PriceChannels", migration, StringComparison.Ordinal);
        Assert.Contains("Strategy = N''MarginOverLatestCost''", migration, StringComparison.Ordinal);
        Assert.Contains("100 * Value / (100 + Value)", migration, StringComparison.Ordinal);
        Assert.Contains("WHERE Strategy = N''PercentageOverAverageCost''", migration, StringComparison.Ordinal);
        Assert.DoesNotContain("\nGO", migration.Replace("\r\n", "\n"), StringComparison.Ordinal);
        Assert.DoesNotContain(migrationName, pipeline, StringComparison.Ordinal);
    }

    [Fact]
    public void Release_pipeline_publishes_installer_version_and_manifest_hash_atomically()
    {
        var pipeline = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "infrastructure", "azure",
            "Publish-AuralyReleasePipeline.ps1"));

        Assert.Contains("auraly-pos-$ReleaseVersion.exe", pipeline,
            StringComparison.Ordinal);
        Assert.Contains("auraly-pos-prod-$ReleaseVersion.exe", pipeline,
            StringComparison.Ordinal);
        Assert.Contains("PosInstaller__Version=$ReleaseVersion", pipeline,
            StringComparison.Ordinal);
        Assert.Contains("PosInstaller__Sha256=$($installerArtifact.sha256)", pipeline,
            StringComparison.Ordinal);
        Assert.Contains("$installerVersion -ne $ReleaseVersion", pipeline,
            StringComparison.Ordinal);
        Assert.Contains("$installerSha256 -ne \"$($installerMetadata.sha256)\"", pipeline,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("dev", "None", true, 4, null)]
    [InlineData("prod", "None", true, 4, null)]
    [InlineData("dev", "None", false, 4, null)]
    [InlineData("dev", "Upload", true, 1, "publicar el instalador")]
    [InlineData("dev", "Settings", true, 2, "registrar la version")]
    [InlineData("dev", "Restart", true, 3, "reiniciar la API")]
    [InlineData("dev", "Health", true, 4, "Health failed")]
    public async Task Installer_publication_restarts_its_api_and_waits_for_runtime_configuration(
        string environment, string failStage, bool recordedDatabase, int expectedEvents, string? expectedIssue)
    {
        var pipeline = await File.ReadAllTextAsync(Path.Combine(FindRepositoryRoot(),
            "infrastructure", "azure", "Publish-AuralyReleasePipeline.ps1"));
        var start = pipeline.IndexOf("function Publish-PosInstallerIfPresent", StringComparison.Ordinal);
        var end = pipeline.IndexOf("$manifest = Test-Release", start, StringComparison.Ordinal);
        var healthStart = pipeline.IndexOf("$apiStatus = if", end, StringComparison.Ordinal);
        var healthEnd = pipeline.IndexOf("$functionStatus = if", healthStart, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start && healthStart > end && healthEnd > healthStart);
        var folder = Path.Combine(Path.GetTempPath(), $"auraly-installer-config-{Guid.NewGuid():N}");
        var filename = environment == "prod" ? "auraly-pos-prod-1.2.3.exe" : "auraly-pos-1.2.3.exe";
        Directory.CreateDirectory(folder);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder, filename), "test upload boundary");
            // Execute the real publisher and health branch. Only Azure/HTTP I/O
            // is replaced; a full manifest still invokes the installer alone.
            var script = $$"""
                param([string]$Root)
                $ErrorActionPreference='Stop'
                $Environment='{{environment}}';$ReleaseVersion='1.2.3';$releasePath=$Root
                $configuration=@{Storage='test';ResourceGroup='test';Api='api'}
                $manifest=@{artifacts=@(@{name='{{filename}}';sha256=('a'*64)});deploymentComponents=@({{(recordedDatabase ? "'database','api','function','admin','pos-installer'" : "'pos-installer'")}})}
                $selectedComponents=@('pos-installer');$events=[Collections.Generic.List[string]]::new()
                function az {
                  $stage=if($args[0] -eq 'storage'){'Upload'}elseif($args[1] -eq 'restart'){'Restart'}else{'Settings'}
                  $events.Add($stage);$global:LASTEXITCODE=if($stage -eq '{{failStage}}'){1}else{0}
                }
                function Assert-LastExitCode {param([string]$Message)if($LASTEXITCODE -ne 0){throw $Message} }
                function Wait-HttpHealthy {param([string]$Url)$events.Add('Health');if('{{failStage}}' -eq 'Health'){throw 'Health failed'};return 'Healthy'}
                {{pipeline[start..end]}}
                $issue=$null
                try {$metadata=Publish-PosInstallerIfPresent
                {{pipeline[healthStart..healthEnd]}}
                } catch {$issue=$_.Exception.Message}
                [pscustomobject]@{events=$events.ToArray();issue=$issue;status=$apiStatus}|ConvertTo-Json -Compress
                """;
            using var result = JsonDocument.Parse(await RunPowerShellAsync(script, folder));
            var events = result.RootElement.GetProperty("events").EnumerateArray().Select(item => item.GetString()).ToArray();
            Assert.Equal(new[] { "Upload", "Settings", "Restart", "Health" }.Take(expectedEvents), events);
            var issue = result.RootElement.GetProperty("issue");
            if (expectedIssue is null)
            {
                Assert.Equal(JsonValueKind.Null, issue.ValueKind);
                Assert.Equal("Healthy", result.RootElement.GetProperty("status").GetString());
            }
            else Assert.Contains(expectedIssue, issue.GetString(), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(Path.Combine(folder, filename));
            Directory.Delete(folder);
        }
    }

    [Fact]
    public void WhatsApp_configuration_uses_the_app_configuration_data_plane()
    {
        var root = FindRepositoryRoot();
        var pipeline = File.ReadAllText(Path.Combine(
            root, "infrastructure", "azure", "Publish-AuralyReleasePipeline.ps1"));
        var syncWorkflow = File.ReadAllText(Path.Combine(
            root, ".github", "workflows", "sync-cj-whatsapp-dev.yml"));

        Assert.Contains("az appconfig kv set", pipeline, StringComparison.Ordinal);
        Assert.Contains("--auth-mode login", pipeline, StringComparison.Ordinal);
        Assert.Contains("az appconfig kv set", syncWorkflow, StringComparison.Ordinal);
        Assert.DoesNotContain("whatsapp-config.bicep", pipeline, StringComparison.Ordinal);
        Assert.DoesNotContain("whatsapp-config.bicep", syncWorkflow, StringComparison.Ordinal);
    }

    [Fact]
    public void Release_pipeline_syncs_and_verifies_all_function_triggers()
    {
        var pipeline = File.ReadAllText(Path.Combine(
            FindRepositoryRoot(), "infrastructure", "azure",
            "Publish-AuralyReleasePipeline.ps1"));

        Assert.Contains("syncfunctiontriggers?api-version=2024-04-01", pipeline,
            StringComparison.Ordinal);
        Assert.Contains("Sync-AndAssertFunctionTriggers", pipeline,
            StringComparison.Ordinal);
        Assert.Contains("functions.metadata", pipeline,
            StringComparison.Ordinal);
        Assert.Contains("az functionapp function list", pipeline,
            StringComparison.Ordinal);
        Assert.Contains("Sync-AndAssertFunctionTriggers -PackagePath $zip", pipeline,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Authentication_session_schema_enforces_one_active_login_per_user()
    {
        var root = FindRepositoryRoot();
        var table = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Tables",
            "AuthenticationSessions.sql"));
        var pipeline = File.ReadAllText(Path.Combine(
            root, "infrastructure", "azure", "Publish-AuralyReleasePipeline.ps1"));
        var migration = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "Migrations",
            "20260831_EnforceExclusiveUserSessions.sql"));

        Assert.Contains("UX_AuthenticationSessions_User_Active", table,
            StringComparison.Ordinal);
        Assert.DoesNotContain("UX_AuthenticationSessions_User_Client_Active", table,
            StringComparison.Ordinal);
        Assert.DoesNotContain("DROP INDEX [UX_AuthenticationSessions_User_Client_Active]", migration,
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("20260831_EnforceExclusiveUserSessions.sql", pipeline,
            StringComparison.Ordinal);
        Assert.DoesNotContain("DROP INDEX [UX_WorkSessions_User_Open]", migration,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Work_session_schema_enforces_tenant_user_and_business_scope()
    {
        var root = FindRepositoryRoot();
        var workSessions = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Tables", "WorkSessions.sql"));
        var exclusiveSessionMigration = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "Migrations",
            "20260831_EnforceExclusiveUserSessions.sql"));
        var tenantScopeMigration = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "Migrations",
            "20260902_ScopeWorkSessionsByTenant.sql"));
        var sales = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Tables", "SalesDocuments.sql"));
        var cash = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Tables", "CashMovementDocuments.sql"));
        var returns = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Tables", "SalesReturns.sql"));
        var dispatchSettlements = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Tables", "DispatchSettlementOperations.sql"));
        var dispatchBackfill = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "Migrations",
            "20260903_BackfillDispatchSettlementWorkSessions.sql"));
        var damageBackfill = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "Migrations",
            "20260903_BackfillLegacyDamageWarehouses.sql"));
        var users = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Tables", "AppUsers.sql"));
        var devices = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Tables", "EnrolledDevices.sql"));
        var preDeployment = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "PreDeployment.sql"));
        var pipeline = File.ReadAllText(Path.Combine(
            root, "infrastructure", "azure", "Publish-AuralyReleasePipeline.ps1"));

        Assert.Contains("UX_WorkSessions_Web_User_Open", workSessions,
            StringComparison.Ordinal);
        Assert.Contains("UX_WorkSessions_Device_User_Open", workSessions,
            StringComparison.Ordinal);
        Assert.Contains(
            "business.TenantId,session.BusinessId,session.UserId,session.DeviceId",
            exclusiveSessionMigration,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "GROUP BY business.TenantId,session.UserId",
            exclusiveSessionMigration,
            StringComparison.Ordinal);
        Assert.Contains("UX_WorkSessions_Web_User_Open", tenantScopeMigration,
            StringComparison.Ordinal);
        Assert.Contains("UX_WorkSessions_Device_User_Open", tenantScopeMigration,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "CREATE UNIQUE INDEX UX_WorkSessions_Tenant_User_Open",
            tenantScopeMigration,
            StringComparison.Ordinal);
        Assert.Contains("[WarehouseId] UNIQUEIDENTIFIER NULL", workSessions,
            StringComparison.Ordinal);
        Assert.Contains("FK_WorkSessions_BusinessTenant", workSessions,
            StringComparison.Ordinal);
        Assert.Contains("FK_WorkSessions_BusinessWarehouse", workSessions,
            StringComparison.Ordinal);
        Assert.Contains("FK_WorkSessions_UserTenant", workSessions,
            StringComparison.Ordinal);
        Assert.Contains("FK_WorkSessions_DeviceTenant", workSessions,
            StringComparison.Ordinal);
        Assert.Contains("UQ_AppUsers_User_Tenant", users,
            StringComparison.Ordinal);
        Assert.Contains("UQ_EnrolledDevices_Device_Tenant", devices,
            StringComparison.Ordinal);
        Assert.Contains("FK_SalesDocuments_WorkSessionBusiness", sales,
            StringComparison.Ordinal);
        Assert.Contains("FK_CashMovementDocuments_SessionBusiness", cash,
            StringComparison.Ordinal);
        Assert.Contains("FK_SalesReturns_WorkSessionBusiness", returns,
            StringComparison.Ordinal);
        Assert.Contains("[WorkSessionId] UNIQUEIDENTIFIER NOT NULL", dispatchSettlements,
            StringComparison.Ordinal);
        Assert.Contains("ALTER COLUMN WorkSessionId UNIQUEIDENTIFIER NOT NULL", dispatchBackfill,
            StringComparison.Ordinal);
        Assert.Contains("INSERT dbo.WorkSessions", dispatchBackfill,
            StringComparison.Ordinal);
        Assert.Contains("operation.DocumentType=N'Damage'", damageBackfill,
            StringComparison.Ordinal);
        Assert.Contains("operation.DestinationWarehouseId IS NULL", damageBackfill,
            StringComparison.Ordinal);
        Assert.DoesNotContain("20260902_ScopeWorkSessionsByTenant.sql", preDeployment,
            StringComparison.Ordinal);
        Assert.DoesNotContain("20260902_ScopeWorkSessionsByTenant.sql", pipeline, StringComparison.Ordinal);
        Assert.DoesNotContain("20260903_BackfillDispatchSettlementWorkSessions.sql", pipeline, StringComparison.Ordinal);
        Assert.DoesNotContain("20260903_BackfillLegacyDamageWarehouses.sql", pipeline, StringComparison.Ordinal);
        Assert.Contains("/p:IgnoreWithNocheckOnForeignKeys=True", pipeline,
            StringComparison.Ordinal);
        var releasePipeline = File.ReadAllText(Path.Combine(
            root, "infrastructure", "azure", "Publish-AuralyReleasePipeline.ps1"));
        Assert.Contains("AllowRecordedComponentSubset", releasePipeline,
            StringComparison.Ordinal);

        var workflow = File.ReadAllText(Path.Combine(
            root, ".github", "workflows", "deploy-auraly-release.yml"));
        Assert.Contains("pos_installer:", workflow, StringComparison.Ordinal);
        Assert.Contains("name: Publish signed POS installer", workflow, StringComparison.Ordinal);
        Assert.Contains("Where-Object { $_ -notin @('admin', 'pos-installer') }", workflow,
            StringComparison.Ordinal);
    }

    [Fact]
    public void System_warehouse_migration_backfills_the_orders_warehouse_after_business_seeds()
    {
        var root = FindRepositoryRoot();
        var databaseRoot = Path.Combine(root, "database", "Auraly.Database");
        var migration = File.ReadAllText(Path.Combine(
            databaseRoot, "Scripts", "Migrations", "ClassifySystemWarehouses.sql"));
        var postDeployment = File.ReadAllText(Path.Combine(
            databaseRoot, "Scripts", "PostDeployment.sql"));

        Assert.Contains("b.BusinessId,N'PED',N'Bodega de pedidos'", migration,
            StringComparison.Ordinal);
        Assert.Contains("w.BusinessId=b.BusinessId AND w.Code=N'PED'", migration,
            StringComparison.Ordinal);
        Assert.Contains("IsSystem,UseForSales,UseForGoodsReceipts,IsInventoryVisible,IsActive", migration,
            StringComparison.Ordinal);

        var lastBusinessSeed = postDeployment.LastIndexOf(
            ":r .\\Seeds\\SeedMedidental.sql", StringComparison.Ordinal);
        var finalWarehouseBackfill = postDeployment.LastIndexOf(
            ":r .\\Migrations\\ClassifySystemWarehouses.sql", StringComparison.Ordinal);
        Assert.True(lastBusinessSeed >= 0 && finalWarehouseBackfill > lastBusinessSeed,
            "La bodega interna de pedidos debe garantizarse después de crear todos los negocios sembrados.");
    }

    [Fact]
    public void Commercial_snapshot_columns_are_created_in_a_separate_batch_before_backfill()
    {
        var root = FindRepositoryRoot();
        var migrations = Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "Migrations");
        var addColumns = File.ReadAllText(Path.Combine(
            migrations, "20260916_AddCommercialLineSnapshotColumns.sql"));
        var align = File.ReadAllText(Path.Combine(
            migrations, "20260916_AlignCommercialLineSnapshots.sql"));
        var pipeline = File.ReadAllText(Path.Combine(
            root, "infrastructure", "azure", "Publish-AuralyReleasePipeline.ps1"));

        Assert.Contains("ALTER TABLE dbo.OrderItems ADD DocumentUnitCost", addColumns,
            StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE dbo.SalesDraftLines ADD PublicUnitPrice", addColumns,
            StringComparison.Ordinal);
        Assert.DoesNotContain("ADD DocumentUnitCost", align, StringComparison.Ordinal);
        Assert.DoesNotContain("ADD PublicUnitPrice", align, StringComparison.Ordinal);

        Assert.DoesNotContain("20260916_AddCommercialLineSnapshotColumns.sql", pipeline, StringComparison.Ordinal);
        Assert.DoesNotContain("20260916_AlignCommercialLineSnapshots.sql", pipeline, StringComparison.Ordinal);
    }

    [Fact]
    public void Historical_generic_product_and_reporting_migrations_are_not_republished()
    {
        var root = FindRepositoryRoot();
        var pipeline = File.ReadAllText(Path.Combine(
            root, "infrastructure", "azure", "Publish-AuralyReleasePipeline.ps1"));

        Assert.DoesNotContain("20260916_AddGenericProductMode.sql", pipeline, StringComparison.Ordinal);
        Assert.DoesNotContain("20260916_RemoveNonOperationalReportingSources.sql", pipeline, StringComparison.Ordinal);
    }

    [Fact]
    public void Order_item_quantity_precision_is_migrated_before_the_dacpac()
    {
        var root = FindRepositoryRoot();
        var migration = File.ReadAllText(Path.Combine(
            root, "database", "Auraly.Database", "Scripts", "Migrations",
            "20260921_PreserveOrderItemQuantityPrecision.sql"));
        var pipeline = File.ReadAllText(Path.Combine(
            root, "infrastructure", "azure", "Publish-AuralyReleasePipeline.ps1"));

        Assert.Contains("precision <> 19 OR scale <> 6", migration,
            StringComparison.Ordinal);
        Assert.Contains(
            "ALTER TABLE dbo.OrderItems ALTER COLUMN Quantity decimal(19, 6) NOT NULL",
            migration,
            StringComparison.Ordinal);
        Assert.DoesNotContain("20260921_PreserveOrderItemQuantityPrecision.sql", pipeline,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("completed", true, true)]
    [InlineData("first-deployment", true, true)]
    [InlineData("previous-success", false, true)]
    [InlineData("accepted", false, true)]
    [InlineData("failed", false, true)]
    [InlineData("missing-id", false, true)]
    [InlineData("missing-completion", false, true)]
    [InlineData("invalid-json", false, true)]
    [InlineData("deploy-error", false, true)]
    [InlineData("lookup-error", false, false)]
    [InlineData("stop-error", false, false)]
    [InlineData("still-running", false, false)]
    [InlineData("timeout", false, true)]
    public async Task Api_publication_accepts_only_its_new_completed_extraction(
        string scenario, bool starts, bool deploys)
    {
        var package = Path.GetTempFileName();
        var commandDirectory = Directory.CreateTempSubdirectory("auraly-publication-test-").FullName;
        try
        {
            var source = Path.Combine(FindRepositoryRoot(), "infrastructure", "azure", "Publish-AuralyApiPackage.ps1");
            var script = $$"""
                $ErrorActionPreference='Stop'
                $commandDirectory=$args[2]
                $env:AURALY_PUBLICATION_TEST_SCENARIO='{{scenario}}'
                $env:AURALY_PUBLICATION_TEST_LOG=Join-Path $commandDirectory 'calls.jsonl'
                $fakeAz=Join-Path $commandDirectory 'az.ps1'
                @'
                  $scenario=$env:AURALY_PUBLICATION_TEST_SCENARIO
                  $command=$args -join ' '
                  ConvertTo-Json -InputObject $command -Compress | Add-Content -LiteralPath $env:AURALY_PUBLICATION_TEST_LOG
                  if($command.StartsWith('webapp log deployment list ')) {
                    if($scenario -eq 'lookup-error'){exit 1}
                    if($scenario -ne 'first-deployment'){'previous-deployment'}
                    exit 0
                  }
                  if($command.StartsWith('webapp stop ')) {
                    if($scenario -eq 'stop-error'){exit 1}
                    exit 0
                  }
                  if($command.StartsWith('webapp show ')) {
                    @{state=$(if($scenario -eq 'still-running'){'Running'}else{'Stopped'})}|ConvertTo-Json -Compress
                    exit 0
                  }
                  if($command.StartsWith('webapp deploy ')) {
                    if($scenario -eq 'timeout'){Start-Sleep -Seconds 10}
                    if($scenario -eq 'deploy-error'){exit 1}
                    if($scenario -eq 'invalid-json'){'{';exit 0}
                    $result=@{id='current-deployment';status=4;complete=$true}
                    if($scenario -eq 'previous-success'){$result.id='previous-deployment'}
                    if($scenario -eq 'accepted'){$result.status=1;$result.complete=$false}
                    if($scenario -eq 'failed'){$result.status=3}
                    if($scenario -eq 'missing-id'){$result.Remove('id')}
                    if($scenario -eq 'missing-completion'){$result.Remove('complete')}
                    $result|ConvertTo-Json -Compress
                    exit 0
                  }
                  if($command.StartsWith('webapp start ')){exit 0}
                  throw 'Unexpected Azure command in publication test.'
                '@ | Set-Content -LiteralPath $fakeAz
                $env:PATH=$commandDirectory+[IO.Path]::PathSeparator+$env:PATH
                if((Get-Command az).Path -ne $fakeAz){throw 'Fake Azure command was not selected; no cloud access is permitted.'}
                $issue=$null
                $timer=[Diagnostics.Stopwatch]::StartNew()
                try {& $args[0] -ResourceGroup 'qa' -AppName 'api-qa' -PackagePath $args[1] -TimeoutSeconds $(if('{{scenario}}' -eq 'timeout'){2}else{10})}
                catch {$issue=$_.Exception.Message}
                $events=@(Get-Content -LiteralPath $env:AURALY_PUBLICATION_TEST_LOG | ForEach-Object {ConvertFrom-Json $_})
                @{events=$events;issue=$issue;elapsed=$timer.Elapsed.TotalSeconds}|ConvertTo-Json -Depth 4 -Compress
                """;
            using var result = JsonDocument.Parse(await RunPowerShellAsync(script, source, package, commandDirectory));
            var events = result.RootElement.GetProperty("events").EnumerateArray().Select(item => item.GetString()!).ToArray();
            Assert.Equal(starts, events.Any(item => item.StartsWith("webapp start ", StringComparison.Ordinal)));
            Assert.Equal(deploys, events.Any(item => item.StartsWith("webapp deploy ", StringComparison.Ordinal)));
            if (starts) Assert.Equal(JsonValueKind.Null, result.RootElement.GetProperty("issue").ValueKind);
            else Assert.Equal(JsonValueKind.String, result.RootElement.GetProperty("issue").ValueKind);
            if (scenario == "timeout")
            {
                Assert.Contains("tiempo máximo", result.RootElement.GetProperty("issue").GetString(), StringComparison.Ordinal);
                Assert.True(result.RootElement.GetProperty("elapsed").GetDouble() < 9, "Publication did not enforce its deadline.");
            }
            if (deploys)
            {
                var command = Assert.Single(events.Where(item => item.StartsWith("webapp deploy ", StringComparison.Ordinal)));
                Assert.Contains("--async true --track-status false", command, StringComparison.Ordinal);
                Assert.Contains("--restart false", command, StringComparison.Ordinal);
            }
        }
        finally
        {
            File.Delete(package);
            Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), Path.GetFullPath(commandDirectory), StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith("auraly-publication-test-", Path.GetFileName(commandDirectory), StringComparison.Ordinal);
            Directory.Delete(commandDirectory, recursive: true);
        }
    }

    private static async Task<string> RunPowerShellAsync(string script, params string[] arguments)
    {
        var path = Path.Combine(Path.GetTempPath(), $"auraly-migration-check-{Guid.NewGuid():N}.ps1");
        try
        {
            await File.WriteAllTextAsync(path, script);
            using var process = new Process { StartInfo = new("pwsh")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            }};
            foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-File", path }.Concat(arguments))
                process.StartInfo.ArgumentList.Add(argument);
            process.Start();
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
            catch (TimeoutException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                throw;
            }
            Assert.True(process.ExitCode == 0, await error);
            return await output;
        }
        finally { File.Delete(path); }
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Directory.Build.props")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate the Auraly repository root.");
    }
}
