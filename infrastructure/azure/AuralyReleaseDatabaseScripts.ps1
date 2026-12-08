function Get-AuralyReleaseDatabaseScripts {
    param([Parameter(Mandatory)]$Manifest)

    foreach ($phase in 'cutover', 'pre', 'post') {
        $fileName = $Manifest.databaseScripts.$phase
        if ([string]::IsNullOrEmpty($fileName)) { continue }
        if ($fileName -cne "auraly-database-$phase-$($Manifest.version).sql") {
            throw "El nombre del script $phase no pertenece al release archivado."
        }
        $entry = @($Manifest.artifacts | Where-Object name -CEQ $fileName)
        if ($entry.Count -ne 1 -or $entry[0].sha256 -notmatch '^[a-f0-9]{64}$') {
            throw "Falta el archivo SQL $phase con su hash en el manifiesto."
        }
        [pscustomobject]@{ Phase = $phase; FileName = $fileName; Sha256 = $entry[0].sha256 }
    }
}

function Read-AuralyReleaseSql {
    param([Parameter(Mandatory)][string]$Path, [switch]$ReadOnly)

    $sql = [IO.File]::ReadAllText($Path)
    if ([string]::IsNullOrWhiteSpace($sql)) { throw "El script del release está vacío: $Path" }
    # Preserve offsets and line breaks so GO inside quoted text or comments
    # does not split the SQL sent to the server.
    $literals = '(?s)/\*.*?\*/|--[^\r\n]*|''(?:''''|[^''])*''|"(?:""|[^"])*"|\[(?:\]\]|[^\]])*\]'
    $structure = [regex]::Replace($sql, $literals, { param($match) $match.Value -replace '[^\r\n]', ' ' })
    if ($sql -match '\$\([A-Za-z_][A-Za-z0-9_]*\)' -or
        $structure -match '(?im)^[ \t]*(?::|!!|GO[ \t]+\d+)' -or
        $structure -match '(?i)\b(?:COMMIT|ROLLBACK|BEGIN\s+(?:DISTRIBUTED\s+)?TRAN(?:SACTION)?|SAVE\s+TRAN(?:SACTION)?|IMPLICIT_TRANSACTIONS)\b') {
        throw "El script $Path debe usar la transacción del release y no admite variables, directivas SQLCMD ni repeticiones GO."
    }
    if ($sql -match '(?i)\b(?:AppRoles|RolePermissions|UserRoles|TenantBootstrapAdministratorProvision|RestaurantWaiterRoleEnsure)\b') {
        throw "El script $Path referencia datos de acceso administrados por Identidad."
    }
    if ($ReadOnly -and $structure -match '(?i)\b(?:INSERT|UPDATE|DELETE|MERGE|INTO|CREATE|ALTER|DROP|TRUNCATE|EXEC(?:UTE)?|GRANT|DENY|REVOKE|USE|DBCC|BACKUP|RESTORE|OPENROWSET|OPENDATASOURCE)\b') {
        throw "La comprobación de corte $Path debe ser de solo lectura."
    }

    $separators = @([regex]::Matches($structure, '(?im)^[ \t]*GO[ \t]*\r?$'))
    $separators += [pscustomobject]@{ Index = $sql.Length; Length = 0 }
    $offset = 0
    foreach ($separator in $separators) {
        $length = $separator.Index - $offset
        $batch = $sql.Substring($offset, $length)
        $batchStructure = $structure.Substring($offset, $length)
        # Additions to the permission catalog have their own batch. Batches
        # that reference it may not modify existing definitions.
        if ($batch -match '(?i)\bPermissions\b' -and
            $batchStructure -match '(?i)\b(?:UPDATE|DELETE|MERGE|TRUNCATE|ALTER|DROP|EXEC(?:UTE)?)\b') {
            throw "El script $Path debe conservar las definiciones de permisos existentes."
        }
        if (-not [string]::IsNullOrWhiteSpace($batch)) { $batch }
        $offset = $separator.Index + $separator.Length
    }
}

function Confirm-AuralyReleaseCutover {
    param(
        [Parameter(Mandatory)][System.Data.SqlClient.SqlConnection]$Connection,
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$Sha256
    )

    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $Sha256) {
        throw 'La comprobación de corte no coincide con el hash archivado.'
    }
    $batches = @(Read-AuralyReleaseSql -Path $Path -ReadOnly)
    $command = $Connection.CreateCommand()
    try {
        $command.CommandTimeout = 30
        foreach ($batch in $batches) {
            $command.CommandText = $batch
            [void]$command.ExecuteNonQuery()
        }
    }
    finally { $command.Dispose() }
}

function Invoke-AuralyReleaseSqlOnce {
    param(
        [Parameter(Mandatory)][System.Data.SqlClient.SqlConnection]$Connection,
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$Sha256,
        [Parameter(Mandatory)][string]$ReleaseVersion,
        [Parameter(Mandatory)][ValidateSet('pre', 'post')][string]$Phase
    )
    if ($Sha256 -notmatch '^[a-f0-9]{64}$' -or
        (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $Sha256) {
        throw "La integridad SQL no coincide con el release para $Phase."
    }
    $batches = @(Read-AuralyReleaseSql -Path $Path)
    $receipt = "Auraly.ReleaseSql.$($Sha256.ToLowerInvariant())"
    $transaction = $Connection.BeginTransaction()
    try {
        $command = $Connection.CreateCommand()
        try {
            $command.Transaction = $transaction
            $command.CommandTimeout = 120
            [void]$command.Parameters.AddWithValue('@Receipt', $receipt)
            $command.CommandText = @'
DECLARE @LockResult int;
EXEC @LockResult = sys.sp_getapplock @Resource=@Receipt, @LockMode='Exclusive',
    @LockOwner='Transaction', @LockTimeout=60000;
IF @LockResult < 0 THROW 51490, 'Release SQL could not acquire its execution lock.', 1;
SELECT COUNT(*) FROM sys.extended_properties
WHERE class=0 AND major_id=0 AND minor_id=0 AND name=@Receipt;
'@
            if ([int]$command.ExecuteScalar() -gt 0) {
                $transaction.Commit()
                return $false
            }

            $command.Parameters.Clear()
            foreach ($batch in $batches) {
                $command.CommandText = $batch
                [void]$command.ExecuteNonQuery()
            }
            $command.CommandText = 'EXEC sys.sp_addextendedproperty @name=@Receipt, @value=@Version;'
            [void]$command.Parameters.AddWithValue('@Receipt', $receipt)
            [void]$command.Parameters.AddWithValue('@Version', "$ReleaseVersion/$Phase")
            [void]$command.ExecuteNonQuery()
            $transaction.Commit()
            return $true
        }
        finally { $command.Dispose() }
    }
    finally { $transaction.Dispose() }
}
