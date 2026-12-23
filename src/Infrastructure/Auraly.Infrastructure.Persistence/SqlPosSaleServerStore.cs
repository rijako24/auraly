using System.Data;
using System.Text.Json;
using Auraly.Commerce.Taxation.Application;
using Auraly.Commerce.Taxation.Contracts;
using Auraly.Commerce.Taxation.Domain;
using Auraly.Application.Sales;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.Contracts.Fiscal;
using Auraly.Contracts.Sales;
using Auraly.Domain.Inventory;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed partial class SqlPosSaleServerStore(
    SqlServerConnectionFactory connections,
    IAuralyIdGenerator idGenerator)
    : IPosSaleServerStore
{
    private async Task ValidateUploadedWithholdingsAsync(PosSaleUploadRequest request,
        WithholdingCalculationSnapshot snapshot, CancellationToken token)
    {
        if (request.CustomerId is null || snapshot.Adjustments is not { Count: > 0 } selections ||
            selections.Count != snapshot.Lines.Count || selections.Any(item => item is null || item.ManualLineId is null))
            throw new PosSaleInvalidException("La retención requiere un cliente y el detalle de la selección.");

        // A register can synchronize later. Verify the immutable version used at issue time,
        // even if a subsequent version has been published since the last synchronization.
        await using var connection = connections.Create();
        await connection.OpenAsync(token);
        await using var command = new SqlCommand("""
            SELECT r.RuleId,r.BusinessId,r.Version,r.Code,r.Name,r.Kind,r.JurisdictionCode,r.Rate,r.MinimumBase,
                   r.IsActive,r.DefaultAccountId,r.SaleAccountId,purchase.Code,purchase.Name,sale.Code,sale.Name
            FROM OPENJSON(@Rules) WITH (RuleId uniqueidentifier, RuleVersion int) wanted
            JOIN dbo.WithholdingRules r ON r.RuleId=wanted.RuleId AND r.Version=wanted.RuleVersion
                AND r.BusinessId=@BusinessId AND r.AppliesAutomatically=0 AND r.IsActive=1
            JOIN dbo.Businesses b ON b.BusinessId=r.BusinessId AND b.TenantId=@TenantId
            JOIN dbo.AccountingAccounts sale ON sale.AccountId=r.SaleAccountId AND sale.TenantId=@TenantId
            LEFT JOIN dbo.AccountingAccounts purchase ON purchase.AccountId=r.DefaultAccountId AND purchase.TenantId=@TenantId
            WHERE EXISTS (
                SELECT 1 FROM dbo.UserRoles assignment
                JOIN dbo.AppRoles role ON role.RoleId=assignment.RoleId AND role.IsActive=1
                    AND (role.TenantId IS NULL OR role.TenantId=@TenantId)
                JOIN dbo.RolePermissions rp ON rp.RoleId=role.RoleId
                JOIN dbo.Permissions permission ON permission.PermissionId=rp.PermissionId
                WHERE assignment.UserId=@UserId AND (assignment.BusinessId IS NULL OR assignment.BusinessId=@BusinessId)
                  AND permission.Resource=@Permission)
            """, connection);
        command.Parameters.AddWithValue("@BusinessId", request.BusinessId);
        command.Parameters.AddWithValue("@TenantId", request.TenantId);
        command.Parameters.AddWithValue("@UserId", request.SoldByUserId);
        command.Parameters.AddWithValue("@Permission", TaxationPermissionCodes.ManageWithholdingRules);
        command.Parameters.Add("@Rules", SqlDbType.NVarChar, -1).Value =
            JsonSerializer.Serialize(selections.Select(item => new { item.RuleId, item.RuleVersion }));
        var catalog = new Dictionary<Guid, WithholdingRule>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var rule = SqlWithholdingRuleStore.Read(reader);
            if (!catalog.TryAdd(rule.RuleId, rule))
                throw new PosSaleInvalidException("No repitas la retención en la venta.");
        }
        try
        {
            var canonical = WithholdingService.Calculate(new WithholdingEngine(),
                new(request.BusinessId, catalog), WithholdingDirection.Sale,
                request.CommercialSnapshot.UntaxedAmount, request.Lines.Where(line => line.TaxCode == "01").Sum(line => line.TaxAmount),
                selections.Select(item => new WithholdingAdjustmentRequest(item.RuleId, item.RuleVersion,
                    item.ManualLineId!.Value, item.HasExplicitBase ? item.TaxableBase : null,
                    item.HasExplicitAmount ? item.Amount : null, item.Reason)).ToArray(), request.SoldByUserId);
            if (!canonical.Lines.SequenceEqual(snapshot.Lines) || !canonical.Adjustments!.SequenceEqual(selections))
                throw new PosSaleInvalidException("La retención recibida no coincide con el catálogo de la sede.");
        }
        catch (TaxationValidationException error) { throw new PosSaleInvalidException(error.Message); }
    }

    public async Task<PosSaleContextValidation> ValidateContextAsync(
        PosSaleUploadRequest request,
        CancellationToken cancellationToken)
    {
        if (request.CommercialSnapshot.Withholding is { Lines.Count: > 0 } snapshotWithLines)
            await ValidateUploadedWithholdingsAsync(request, snapshotWithLines, cancellationToken);
        if (request.FiscalSnapshot is null)
            return await ValidateCommercialContextAsync(request, cancellationToken);

        const string sql = """
            SELECT COUNT_BIG(1)
            FROM dbo.FiscalSeries s
            INNER JOIN dbo.FiscalAuthorizations a
                ON a.FiscalAuthorizationId=s.FiscalAuthorizationId
            INNER JOIN dbo.Businesses b
                ON b.BusinessId=s.BusinessId
            INNER JOIN dbo.Warehouses w
                ON w.WarehouseId=@WarehouseId
               AND w.BusinessId=b.BusinessId
               AND w.IsActive=1
               AND w.UseForSales=1
            INNER JOIN dbo.AppUsers u
                ON u.UserId=@SoldByUserId
               AND u.TenantId=b.TenantId
            INNER JOIN dbo.DocumentSeries ds
                ON ds.DocumentSeriesId=@DocumentSeriesId
               AND ds.BusinessId=b.BusinessId
            INNER JOIN dbo.EnrolledDevices d
                ON d.DeviceId=@DeviceId
               AND d.TenantId=b.TenantId
            WHERE s.SeriesId=@SeriesId
              AND s.BusinessId=@BusinessId
              AND s.DeviceId=@DeviceId
              AND s.EmitterKind=N'Device'
              AND a.FiscalAuthorizationId=@FiscalAuthorizationId
              AND b.TenantId=@TenantId
              AND (@SelectedSellerId IS NULL OR EXISTS(SELECT 1 FROM dbo.CommerceSellers seller
                WHERE seller.SellerId=@SelectedSellerId AND seller.TenantId=@TenantId))
              AND b.IsActive=1
              AND w.IsActive=1
              AND u.IsActive=1
              AND d.IsActive=1
              AND ds.DeviceId=@DeviceId
              AND ds.DocumentType=@DocumentType
              AND ds.Prefix=@DocumentPrefix
              AND ds.SeriesCode=@DocumentSeriesCode
              AND @DocumentConsecutive BETWEEN ds.RangeStart AND ds.RangeEnd
              AND ds.IsOfflineCapable=1
              AND ds.IsActive=1
              AND s.DocumentType=@DocumentType
              AND s.Prefix=@Prefix
              AND @Consecutive BETWEEN s.RangeStart AND s.RangeEnd
              -- A delayed offline document keeps the assignment that was valid when issued.
              -- IsActive governs new issuance and must not invalidate historical reception.
              AND a.AuthorizationNumber=@AuthorizationNumber
              AND a.SupplierTaxId=@SupplierTaxId
              AND a.Environment=@Environment
              AND CONVERT(date,@IssuedAt) BETWEEN a.ValidFrom AND a.ValidUntil
              ;
            """;

        var snapshot = request.FiscalSnapshot;
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@SeriesId", snapshot.SeriesId);
        command.Parameters.AddWithValue("@DocumentSeriesId", request.DocumentNumber.SeriesId);
        command.Parameters.AddWithValue("@DocumentPrefix", request.DocumentNumber.Prefix);
        command.Parameters.AddWithValue("@DocumentSeriesCode", request.DocumentNumber.SeriesCode);
        command.Parameters.AddWithValue("@DocumentConsecutive", request.DocumentNumber.Consecutive);
        command.Parameters.AddWithValue("@FiscalAuthorizationId", snapshot.FiscalAuthorizationId);
        command.Parameters.AddWithValue("@TenantId", request.TenantId);
        command.Parameters.AddWithValue("@SelectedSellerId", (object?)request.SellerId ?? DBNull.Value);
        command.Parameters.AddWithValue("@SoldByUserId", request.SoldByUserId);
        command.Parameters.AddWithValue("@BusinessId", request.BusinessId);
        command.Parameters.AddWithValue("@WarehouseId", request.WarehouseId);
        command.Parameters.AddWithValue("@DeviceId", request.DeviceId);
        command.Parameters.AddWithValue("@DocumentType", snapshot.DocumentType);
        command.Parameters.AddWithValue("@Prefix", snapshot.Prefix);
        command.Parameters.AddWithValue("@Consecutive", snapshot.Consecutive);
        command.Parameters.AddWithValue("@AuthorizationNumber", snapshot.AuthorizationNumber);
        command.Parameters.AddWithValue("@SupplierTaxId", snapshot.SupplierTaxId);
        command.Parameters.AddWithValue("@Environment", snapshot.Environment);
        command.Parameters.AddWithValue("@IssuedAt", snapshot.IssuedAt);
        var count = (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
        return count == 1
            ? PosSaleContextValidation.Valid()
            : PosSaleContextValidation.Invalid(
                "The fiscal series, authorization, business, warehouse or device assignment is invalid.");
    }

    private async Task<PosSaleContextValidation> ValidateCommercialContextAsync(
        PosSaleUploadRequest request,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT COUNT_BIG(1)
            FROM dbo.DocumentSeries ds
            JOIN dbo.Businesses b ON b.BusinessId=ds.BusinessId
            JOIN dbo.Warehouses w ON w.WarehouseId=@WarehouseId AND w.BusinessId=b.BusinessId
            JOIN dbo.AppUsers u ON u.UserId=@SoldByUserId AND u.TenantId=b.TenantId
            JOIN dbo.EnrolledDevices d ON d.DeviceId=@DeviceId AND d.TenantId=b.TenantId
            WHERE ds.DocumentSeriesId=@DocumentSeriesId
              AND ds.BusinessId=@BusinessId AND b.TenantId=@TenantId
              AND ds.DeviceId=@DeviceId AND ds.DocumentType=@DocumentType
              AND ds.Prefix=@Prefix AND ds.SeriesCode=@SeriesCode
              AND @Consecutive BETWEEN ds.RangeStart AND ds.RangeEnd
              AND ds.IsOfflineCapable=1 AND ds.IsActive=1
              AND b.IsActive=1 AND w.IsActive=1 AND w.UseForSales=1 AND u.IsActive=1 AND d.IsActive=1
              AND (@SelectedSellerId IS NULL OR EXISTS(SELECT 1 FROM dbo.CommerceSellers seller
                WHERE seller.SellerId=@SelectedSellerId AND seller.TenantId=@TenantId));
            """;
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@DocumentSeriesId", request.DocumentNumber.SeriesId);
        command.Parameters.AddWithValue("@BusinessId", request.BusinessId);
        command.Parameters.AddWithValue("@TenantId", request.TenantId);
        command.Parameters.AddWithValue("@SelectedSellerId", (object?)request.SellerId ?? DBNull.Value);
        command.Parameters.AddWithValue("@WarehouseId", request.WarehouseId);
        command.Parameters.AddWithValue("@SoldByUserId", request.SoldByUserId);
        command.Parameters.AddWithValue("@DeviceId", request.DeviceId);
        command.Parameters.AddWithValue("@DocumentType", request.CommercialSnapshot.DocumentType);
        command.Parameters.AddWithValue("@Prefix", request.DocumentNumber.Prefix);
        command.Parameters.AddWithValue("@SeriesCode", request.DocumentNumber.SeriesCode);
        command.Parameters.AddWithValue("@Consecutive", request.DocumentNumber.Consecutive);
        var count = (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
        return count == 1 ? PosSaleContextValidation.Valid() : PosSaleContextValidation.Invalid(
            "The business, warehouse, device or commercial series assignment is invalid.");
    }
    public async Task<StoredPosSale?> FindAsync(
        Guid businessId,
        Guid documentId,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var connection = connections.Create();
                await connection.OpenAsync(cancellationToken);
                return await FindInternalAsync(
                    connection,
                    transaction: null,
                    businessId,
                    documentId,
                    idempotencyKey,
                    cancellationToken);
            }
            catch (SqlException exception)
                when (exception.Number == 1205 && attempt < 4)
            {
                await Task.Delay(
                    TimeSpan.FromMilliseconds(25 * attempt),
                    cancellationToken);
            }
        }
    }

    public Task<StoredPosSale> StoreReceptionAsync(
        StorePosSaleReceptionCommand command,
        CancellationToken cancellationToken) =>
        StoreReceptionCoreAsync(command, 0, cancellationToken);

    public Task<StoredPosSale> RecoverFiscalIntegrityConflictAsync(
        StorePosSaleReceptionCommand command,
        CancellationToken cancellationToken) =>
        RecoverFiscalIntegrityConflictCoreAsync(command, 0, cancellationToken);

    public async Task<StoredFiscalIntegrityConflict?> LoadFiscalIntegrityConflictAsync(
        Guid businessId,
        Guid documentId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT d.IdempotencyKey,s.SnapshotJson
            FROM dbo.SalesDocuments d
            INNER JOIN dbo.FiscalSnapshots s ON s.DocumentId=d.DocumentId
            INNER JOIN dbo.FiscalDocumentProcesses p
              ON p.DocumentId=d.DocumentId AND p.BusinessId=d.BusinessId
            WHERE d.BusinessId=@BusinessId
              AND d.DocumentId=@DocumentId
              AND d.ProcessingStatus=N'Blocked'
              AND d.FiscalStatus=@FiscalIntegrityConflict
              AND s.IntegrityStatus=@FiscalIntegrityConflict
              AND p.Status=@FiscalIntegrityConflict;
            """;
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@DocumentId", documentId);
        command.Parameters.AddWithValue(
            "@FiscalIntegrityConflict",
            FiscalDocumentStatusCodes.FiscalIntegrityConflict);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new StoredFiscalIntegrityConflict(reader.GetString(0), reader.GetString(1))
            : null;
    }

    private async Task<StoredPosSale> RecoverFiscalIntegrityConflictCoreAsync(
        StorePosSaleReceptionCommand command,
        int deadlockAttempt,
        CancellationToken cancellationToken)
    {
        if (!command.Verification.IsVerified || command.Request.FiscalSnapshot is null)
            throw new ArgumentException(
                "Only a verified fiscal snapshot can recover an integrity conflict.",
                nameof(command));

        var request = command.Request;
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);
        try
        {
            await EnsureAndLockBusinessCursorAsync(
                connection, transaction, request.BusinessId,
                command.ReceivedAt, cancellationToken);

            await using var state = new SqlCommand("""
                SELECT d.ProcessingStatus,d.FiscalStatus,s.IntegrityStatus,p.Status
                FROM dbo.SalesDocuments d WITH(UPDLOCK,HOLDLOCK)
                JOIN dbo.FiscalSnapshots s WITH(UPDLOCK,HOLDLOCK)
                  ON s.DocumentId=d.DocumentId
                JOIN dbo.FiscalDocumentProcesses p WITH(UPDLOCK,HOLDLOCK)
                  ON p.DocumentId=d.DocumentId AND p.BusinessId=d.BusinessId
                WHERE d.DocumentId=@DocumentId AND d.BusinessId=@BusinessId;
                """, connection, transaction);
            state.Parameters.AddWithValue("@DocumentId", request.DocumentId);
            state.Parameters.AddWithValue("@BusinessId", request.BusinessId);
            var canRecover = false;
            await using (var reader = await state.ExecuteReaderAsync(cancellationToken))
            {
                if (!await reader.ReadAsync(cancellationToken))
                    throw new InvalidOperationException(
                        "The fiscal conflict no longer has its durable document roots.");
                canRecover = reader.GetString(0) == "Blocked" &&
                    reader.GetString(1) == PosSaleRemoteStatuses.FiscalIntegrityConflict &&
                    reader.GetString(2) == PosSaleRemoteStatuses.FiscalIntegrityConflict &&
                    reader.GetString(3) == FiscalDocumentStatusCodes.FiscalIntegrityConflict;
            }

            if (!canRecover)
            {
                await transaction.CommitAsync(cancellationToken);
                return await FindAsync(request.BusinessId, request.DocumentId,
                           command.IdempotencyKey, cancellationToken)
                       ?? throw new InvalidOperationException(
                           "The fiscal document changed while its recovery was being prepared.");
            }

            var hasDianQuota = await SqlDianDocumentQuota.TryReserveAsync(
                connection, transaction, request.BusinessId, request.DocumentId,
                "Invoice", command.ReceivedAt, cancellationToken);
            if (!hasDianQuota && request.SourceMode == SaleSourceModes.Online)
                throw new PosSaleInvalidException(
                    "No hay cupo de documentos DIAN. Compra un paquete antes de recuperar la factura electrónica.");

            var fiscalStatus = hasDianQuota
                ? PosSaleRemoteStatuses.FiscalVerified
                : FiscalDocumentStatusCodes.BlockedByQuota;
            await using (var update = new SqlCommand("""
                UPDATE dbo.FiscalSnapshots
                SET IntegrityStatus=@FiscalStatus,VerifiedAt=@Now,ConflictReason=NULL,
                    CufeCalculated=@CufeCalculated
                WHERE DocumentId=@DocumentId
                  AND IntegrityStatus=@FiscalIntegrityConflict;

                UPDATE dbo.SalesDocuments
                SET ProcessingStatus=N'Received',FiscalStatus=@FiscalStatus,
                    CufeCalculated=@CufeCalculated
                WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId
                  AND ProcessingStatus=N'Blocked'
                  AND FiscalStatus=@FiscalIntegrityConflict;

                UPDATE dbo.FiscalDocuments
                SET FiscalStatus=@FiscalStatus,UpdatedAt=@Now
                WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId
                  AND FiscalStatus=@FiscalIntegrityConflict;

                UPDATE dbo.FiscalDocumentProcesses
                SET Status=@ProcessStatus,NextAttemptAt=NULL,LockedAt=NULL,LockedBy=NULL,
                    LastErrorCode=NULL,LastErrorMessage=NULL,UpdatedAt=@Now,
                    QuotaBlockedAt=CASE WHEN @ProcessStatus=@BlockedByQuota THEN @Now END
                WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId
                  AND Status=@FiscalIntegrityConflict;
                """, connection, transaction))
            {
                update.Parameters.AddWithValue("@DocumentId", request.DocumentId);
                update.Parameters.AddWithValue("@BusinessId", request.BusinessId);
                update.Parameters.AddWithValue("@Now", command.ReceivedAt);
                update.Parameters.AddWithValue("@CufeCalculated",
                    command.Verification.CufeCalculated ?? request.FiscalSnapshot.Cufe);
                update.Parameters.AddWithValue("@FiscalStatus", fiscalStatus);
                update.Parameters.AddWithValue("@ProcessStatus", hasDianQuota
                    ? FiscalDocumentStatusCodes.PendingGeneration
                    : FiscalDocumentStatusCodes.BlockedByQuota);
                update.Parameters.AddWithValue("@BlockedByQuota",
                    FiscalDocumentStatusCodes.BlockedByQuota);
                update.Parameters.AddWithValue("@FiscalIntegrityConflict",
                    FiscalDocumentStatusCodes.FiscalIntegrityConflict);
                if (await update.ExecuteNonQueryAsync(cancellationToken) != 4)
                    throw new DBConcurrencyException(
                        "The fiscal conflict changed while it was being recovered.");
            }

            await EnqueueDocumentAsync(connection, transaction, command, cancellationToken,
                validateAvailability: false);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (SqlException exception) when (exception.Number == 1205)
        {
            if (transaction.Connection is not null)
                await transaction.RollbackAsync(CancellationToken.None);
            if (deadlockAttempt >= 4) throw;
            await Task.Delay(TimeSpan.FromMilliseconds(25 * (deadlockAttempt + 1)),
                cancellationToken);
            return await RecoverFiscalIntegrityConflictCoreAsync(
                command, deadlockAttempt + 1, cancellationToken);
        }
        catch
        {
            if (transaction.Connection is not null)
                await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }

        return await FindAsync(request.BusinessId, request.DocumentId,
                   command.IdempotencyKey, cancellationToken)
               ?? throw new InvalidOperationException(
                   "The recovered fiscal document could not be loaded.");
    }

    private async Task<StoredPosSale> StoreReceptionCoreAsync(
        StorePosSaleReceptionCommand command,
        int deadlockAttempt,
        CancellationToken cancellationToken)
    {
        var request = command.Request;
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable,
            cancellationToken);
        try
        {
            // Reception and processing acquire locks in the same order:
            // business cursor first, then document and session rows.
            await EnsureAndLockBusinessCursorAsync(
                connection, transaction, request.BusinessId,
                command.ReceivedAt, cancellationToken);

            var existing = await FindInternalAsync(
                connection,
                transaction,
                request.BusinessId,
                request.DocumentId,
                command.IdempotencyKey,
                cancellationToken);
            if (existing is not null)
            {
                await transaction.CommitAsync(cancellationToken);
                return existing;
            }

            await SqlPaymentMethodResolver.ValidateSaleAsync(connection,transaction,request,cancellationToken);
            await ValidateRestaurantProductModeAsync(connection, transaction,
                request, cancellationToken);
            await SqlInvoiceChargeStore.ValidateIssuedAsync(connection, transaction, request, cancellationToken);
            await ValidateSaleReferencesAsync(
                connection, transaction, request, cancellationToken);
            await ValidateCreditAsync(
                connection, transaction, request, command.ReceivedAt, cancellationToken);

            var isFiscal = request.FiscalSnapshot is not null;
            var hasDianQuota = !isFiscal || !command.Verification.IsVerified ||
                await SqlDianDocumentQuota.TryReserveAsync(connection, transaction,
                    request.BusinessId, request.DocumentId, "Invoice", command.ReceivedAt,
                    cancellationToken);
            if (isFiscal && command.Verification.IsVerified && !hasDianQuota
                && request.SourceMode == SaleSourceModes.Online)
                throw new PosSaleInvalidException(
                    "No hay cupo de documentos DIAN. Cambia manualmente a comprobante o compra un paquete antes de emitir la factura electrónica.");
            var processingStatus = command.Verification.IsVerified ? "Received" : "Blocked";
            string? fiscalStatus = !isFiscal ? null : command.Verification.IsVerified
                ? hasDianQuota
                    ? PosSaleRemoteStatuses.FiscalVerified
                    : FiscalDocumentStatusCodes.BlockedByQuota
                : PosSaleRemoteStatuses.FiscalIntegrityConflict;
            await InsertDocumentAsync(
                connection,
                transaction,
                command,
                fiscalStatus,
                processingStatus,
                cancellationToken);
            if (isFiscal)
            {
                await InsertFiscalDocumentAsync(
                    connection, transaction, command,
                    fiscalStatus!, cancellationToken);
                await InsertSnapshotAsync(
                    connection, transaction, command,
                    fiscalStatus!, cancellationToken);
                await InsertFiscalProcessAsync(
                    connection, transaction, command,
                    command.Verification.IsVerified && hasDianQuota
                        ? FiscalDocumentStatusCodes.PendingGeneration
                        : command.Verification.IsVerified
                            ? FiscalDocumentStatusCodes.BlockedByQuota
                            : FiscalDocumentStatusCodes.FiscalIntegrityConflict,
                    cancellationToken);
            }

            if (command.Verification.IsVerified)
            {
                await EnqueueDocumentAsync(
                    connection,
                    transaction,
                    command,
                    cancellationToken,
                    validateAvailability: true);
            }


            await transaction.CommitAsync(cancellationToken);
        }
        catch (SqlException exception) when (exception.Number == 1205)
        {
            if (transaction.Connection is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
            if (deadlockAttempt >= 4) throw;
            await Task.Delay(
                TimeSpan.FromMilliseconds(25 * (deadlockAttempt + 1)),
                cancellationToken);
            return await StoreReceptionCoreAsync(
                command,
                deadlockAttempt + 1,
                cancellationToken);
        }
        catch (SqlException exception) when (exception.Number is 2601 or 2627)
        {
            if (transaction.Connection is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
        }

        return await FindAsync(request.BusinessId, request.DocumentId, command.IdempotencyKey, cancellationToken)
            ?? throw new InvalidOperationException("The idempotent sale transaction completed without a persisted document.");
    }

    private static async Task ValidateCreditAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        PosSaleUploadRequest request,
        DateTimeOffset evaluationAt,
        CancellationToken cancellationToken)
    {
        if (request.Credit is null) return;
        var enrolledDeviceId = request.DeviceId == Guid.Empty
            ? (Guid?)null
            : request.DeviceId;
        var validation = await SqlCustomerCreditValidator.ValidateWithinTransactionAsync(
            connection,
            transaction,
            request.TenantId,
            enrolledDeviceId,
            request.BusinessId,
            request.Credit.CustomerId,
            request.Credit.Amount,
            request.CommercialSnapshot.IssuedAt,
            evaluationAt,
            cancellationToken,
            request.CustomerPartySiteId);
        if (!validation.IsAllowed)
            throw new PosSaleInvalidException(
                validation.RejectionReason ?? "No fue posible validar el cupo del cliente.");
        if (request.Credit.PartySiteId != request.CustomerPartySiteId)
            throw new PosSaleInvalidException(
                "La sede congelada del crédito no coincide con la sede de la venta.");
    }

    private static async Task ValidateSaleReferencesAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        PosSaleUploadRequest request,
        CancellationToken cancellationToken)
    {
        if (request.CustomerId is null && request.CustomerPartySiteId is not null)
            throw new PosSaleInvalidException("La sede seleccionada requiere un cliente en la venta.");
        if (request.CustomerId is not null && request.CustomerPartySiteId is null)
            throw new PosSaleInvalidException("Selecciona la sede del cliente para emitir la venta.");
        if (request.SourceOrderId is null && request.CostCenterId is null)
            throw new PosSaleInvalidException("Selecciona el centro de costo de la caja.");
        await using var command = new SqlCommand("""
            SELECT CASE
              WHEN @OrderId IS NOT NULL AND NOT EXISTS(
                SELECT 1 FROM dbo.Orders o JOIN dbo.AccountingCostCenters c
                  ON c.CostCenterId=o.CostCenterId AND c.TenantId=@Tenant
                WHERE o.OrderId=@OrderId AND o.BusinessId=@BusinessId) THEN 1
              WHEN @OrderId IS NULL AND NOT EXISTS(
                SELECT 1 FROM dbo.AccountingCostCenters WHERE CostCenterId=@Center AND TenantId=@Tenant) THEN 1
              WHEN @CustomerId IS NOT NULL AND NOT EXISTS(
                SELECT 1 FROM dbo.Customers customer
                JOIN dbo.PartySites site ON site.PartyId=customer.PartyId AND site.IsActive=1
                WHERE customer.CustomerId=@CustomerId AND customer.TenantId=@Tenant AND customer.IsActive=1
                  AND site.PartySiteId=@PartySiteId) THEN 2
              ELSE 0 END;
            """, connection, transaction);
        command.Parameters.AddWithValue("@OrderId", (object?)request.SourceOrderId ?? DBNull.Value);
        command.Parameters.AddWithValue("@BusinessId", request.BusinessId);
        command.Parameters.AddWithValue("@Center", (object?)request.CostCenterId ?? DBNull.Value);
        command.Parameters.AddWithValue("@Tenant", request.TenantId);
        command.Parameters.AddWithValue("@CustomerId", (object?)request.CustomerId ?? DBNull.Value);
        command.Parameters.AddWithValue("@PartySiteId", (object?)request.CustomerPartySiteId ?? DBNull.Value);
        var invalid = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
        if (invalid==1) throw new PosSaleInvalidException("El centro de costo de la venta no pertenece a esta empresa. Revisa la configuración de facturación.");
        if (invalid==2) throw new PosSaleInvalidException("La sede seleccionada no pertenece al cliente de la venta.");
    }

    private static async Task InsertFiscalDocumentAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        StorePosSaleReceptionCommand command,
        string fiscalStatus,
        CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT dbo.FiscalDocuments
              (DocumentId,BusinessId,SourceDocumentType,FiscalDocumentType,
               AuralyDocumentNumber,FiscalNumber,UniqueCodeType,UniqueCode,
               IssuedAt,FiscalStatus,CreatedAt,UpdatedAt)
            VALUES
              (@DocumentId,@BusinessId,N'SalesInvoice',N'Invoice',
               @AuralyNumber,@FiscalNumber,N'CUFE',@UniqueCode,
               @IssuedAt,@FiscalStatus,@CreatedAt,@CreatedAt);
            """;
        var request = command.Request;
        var fiscal = request.FiscalSnapshot
            ?? throw new InvalidOperationException("A fiscal document requires its fiscal snapshot.");
        await using var sqlCommand = new SqlCommand(sql, connection, transaction);
        sqlCommand.Parameters.AddWithValue("@DocumentId", request.DocumentId);
        sqlCommand.Parameters.AddWithValue("@BusinessId", request.BusinessId);
        sqlCommand.Parameters.AddWithValue("@AuralyNumber", request.DocumentNumber.FullNumber);
        sqlCommand.Parameters.AddWithValue("@FiscalNumber", fiscal.FiscalNumber);
        sqlCommand.Parameters.AddWithValue("@UniqueCode", fiscal.Cufe);
        sqlCommand.Parameters.AddWithValue("@IssuedAt", fiscal.IssuedAt);
        sqlCommand.Parameters.AddWithValue("@FiscalStatus", fiscalStatus);
        sqlCommand.Parameters.AddWithValue("@CreatedAt", command.ReceivedAt);
        await sqlCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertDocumentAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        StorePosSaleReceptionCommand command,
        string? fiscalStatus,
        string processingStatus,
        CancellationToken cancellationToken)
    {
        const string sql = """
            DECLARE @AttributedWorkSessionId uniqueidentifier;
            IF @SourceMode=@OnlineSourceMode
                SET @AttributedWorkSessionId=@WorkSessionId;
            ELSE IF @SourceMode=@EdgeSourceMode AND @ProcessingStatus=N'Received' AND @OrderRecoveryClaimId IS NOT NULL
            BEGIN
                SELECT @AttributedWorkSessionId=sessionValue.WorkSessionId
                FROM dbo.WorkSessions sessionValue WITH (UPDLOCK,HOLDLOCK)
                WHERE sessionValue.WorkSessionId=@WorkSessionId AND sessionValue.TenantId=@TenantId
                  AND sessionValue.BusinessId=@BusinessId AND sessionValue.UserId=@SoldByUserId
                  AND sessionValue.DeviceId=@DeviceId AND sessionValue.Kind=N'Normal' AND sessionValue.Status=N'Open'
                  AND EXISTS(
                      SELECT 1 FROM dbo.OrderClaims claim
                      WHERE claim.OrderClaimId=@OrderRecoveryClaimId AND claim.OrderId=@SourceOrderId
                        AND claim.BusinessId=sessionValue.BusinessId AND claim.WorkSessionId=sessionValue.WorkSessionId
                        AND claim.UserId=sessionValue.UserId AND claim.DeviceId=sessionValue.DeviceId
                        AND claim.CheckoutDocumentId=@DocumentId AND claim.GuardedCheckout=1 AND claim.ReleasedAt IS NULL
                  );
            END;

            INSERT INTO dbo.SalesDocuments
            (
                DocumentId, BusinessId, WarehouseId, CostCenterId, TableId,
                DeviceId, WorkSessionId, CollectionMode, SourceMode, DocumentSeriesId, DocumentNumber,
                DocumentPrefix, DocumentSeriesCode, DocumentConsecutive,
                FiscalSeriesId, FiscalAuthorizationId,
                DocumentType, IdempotencyKey, PayloadHash, FiscalNumber,
                FiscalPrefix, FiscalConsecutive, IssuedAt, CustomerIdentification, CustomerId, CustomerPartySiteId,
                UntaxedAmount, TaxAmount, PayableAmount, CreditAmount, CreditDueDate,
                CreditPaymentMethodId,CreditPaymentMethodVersion,CreditPaymentMethodCode,CreditPaymentMethodName,CufeReceived,
                CufeCalculated, FiscalStatus, ProcessingStatus, ReceivedAt,
                CreatedByDeviceId, SoldByUserId, SoldByNameSnapshot,TableNameSnapshot
            )
            VALUES
            (
                @DocumentId, @BusinessId, @WarehouseId,
                CASE WHEN @SourceOrderId IS NULL THEN @CostCenterId ELSE
                    (SELECT CostCenterId FROM dbo.Orders WHERE OrderId=@SourceOrderId AND BusinessId=@BusinessId) END, @TableId,
                @DeviceId, @AttributedWorkSessionId, @CollectionMode, @SourceMode, @DocumentSeriesId, @DocumentNumber,
                @DocumentPrefix, @DocumentSeriesCode, @DocumentConsecutive,
                @FiscalSeriesId, @FiscalAuthorizationId,
                @DocumentType, @IdempotencyKey, @PayloadHash, @FiscalNumber,
                @FiscalPrefix, @FiscalConsecutive, @IssuedAt, @CustomerIdentification, @CustomerId, @CustomerPartySiteId,
                @UntaxedAmount, @TaxAmount, @PayableAmount, @CreditAmount, @CreditDueDate,
                @CreditForm,@CreditFormVersion,@CreditFormCode,@CreditFormName,@CufeReceived,
                @CufeCalculated, @FiscalStatus, @ProcessingStatus, @ReceivedAt,
                @DeviceId, @SoldByUserId,
                (SELECT COALESCE(NULLIF(CONCAT(FirstName,N' ',LastName),N' '),Username) FROM dbo.AppUsers WHERE UserId=@SoldByUserId),
                (SELECT CONCAT(Code,CASE WHEN NULLIF(Name,N'') IS NOT NULL THEN N' · '+Name ELSE N'' END)
                  FROM sales.RestaurantTables WHERE TableId=@TableId AND BusinessId=@BusinessId)
            );
            UPDATE document SET CustomerNameSnapshot=COALESCE(NULLIF(customerParty.DisplayName,N''),NULLIF(customerParty.LegalName,N''),N'Consumidor final'),
              WarehouseNameSnapshot=warehouseValue.Name,SellerIdSnapshot=seller.SellerId,
              SellerNameSnapshot=COALESCE(NULLIF(sellerParty.DisplayName,N''),NULLIF(sellerParty.LegalName,N''),seller.Code),
              AttributionSnapshotVersion=1
            FROM dbo.SalesDocuments document
            JOIN dbo.Businesses businessValue ON businessValue.BusinessId=document.BusinessId
            JOIN dbo.AppUsers actor ON actor.UserId=@SoldByUserId AND actor.TenantId=businessValue.TenantId
            JOIN dbo.Warehouses warehouseValue ON warehouseValue.WarehouseId=document.WarehouseId
            LEFT JOIN dbo.Customers customer ON customer.CustomerId=document.CustomerId
            LEFT JOIN dbo.Parties customerParty ON customerParty.PartyId=customer.PartyId
            LEFT JOIN dbo.Orders originalOrder ON originalOrder.OrderId=@SourceOrderId AND originalOrder.BusinessId=@BusinessId
            LEFT JOIN dbo.CommerceSellers seller ON seller.TenantId=businessValue.TenantId
              AND ((@SelectedSellerId IS NOT NULL AND seller.SellerId=@SelectedSellerId)
                OR (@SelectedSellerId IS NULL AND ((@SourceOrderId IS NOT NULL AND seller.SellerId=originalOrder.SellerId)
                  OR (@SourceOrderId IS NULL AND seller.PartyId=actor.PartyId))))
            LEFT JOIN dbo.Parties sellerParty ON sellerParty.PartyId=seller.PartyId
            WHERE document.DocumentId=@DocumentId;
            """;
        var request = command.Request;
        var commercial = request.CommercialSnapshot;
        var fiscal = request.FiscalSnapshot;
        await using var sqlCommand = new SqlCommand(sql, connection, transaction);
        sqlCommand.Parameters.AddWithValue("@DocumentId", request.DocumentId);
        sqlCommand.Parameters.AddWithValue("@TenantId", request.TenantId);
        sqlCommand.Parameters.AddWithValue("@BusinessId", request.BusinessId);
        sqlCommand.Parameters.AddWithValue("@WarehouseId", request.WarehouseId);
        sqlCommand.Parameters.Add("@CostCenterId", SqlDbType.UniqueIdentifier).Value = (object?)request.CostCenterId ?? DBNull.Value;
        sqlCommand.Parameters.Add("@TableId", SqlDbType.UniqueIdentifier).Value =
            request.TableId is { } tableId ? tableId : DBNull.Value;
        // The confirmed recovery claim establishes the session before an immediate close.
        sqlCommand.Parameters.AddWithValue("@WorkSessionId", request.WorkSessionId);
        sqlCommand.Parameters.Add("@OrderRecoveryClaimId", SqlDbType.UniqueIdentifier).Value =
            (object?)request.OrderRecoveryClaimId ?? DBNull.Value;
        sqlCommand.Parameters.AddWithValue("@DeviceId", request.DeviceId == Guid.Empty ? DBNull.Value : request.DeviceId);
        sqlCommand.Parameters.AddWithValue("@SourceMode", request.SourceMode);
        sqlCommand.Parameters.AddWithValue("@OnlineSourceMode", SaleSourceModes.Online);
        sqlCommand.Parameters.AddWithValue("@EdgeSourceMode", SaleSourceModes.PosEdge);
        sqlCommand.Parameters.AddWithValue("@DocumentSeriesId", request.DocumentNumber.SeriesId);
        sqlCommand.Parameters.AddWithValue("@SoldByUserId", request.SoldByUserId);
        sqlCommand.Parameters.Add("@SelectedSellerId", SqlDbType.UniqueIdentifier).Value = (object?)request.SellerId ?? DBNull.Value;
        sqlCommand.Parameters.AddWithValue("@SourceOrderId", (object?)request.SourceOrderId ?? DBNull.Value);
        sqlCommand.Parameters.AddWithValue("@DocumentNumber", request.DocumentNumber.FullNumber);
        sqlCommand.Parameters.AddWithValue("@DocumentPrefix", request.DocumentNumber.Prefix);
        sqlCommand.Parameters.AddWithValue("@DocumentSeriesCode", request.DocumentNumber.SeriesCode);
        sqlCommand.Parameters.AddWithValue("@DocumentConsecutive", request.DocumentNumber.Consecutive);
        sqlCommand.Parameters.AddWithValue("@FiscalSeriesId", (object?)fiscal?.SeriesId ?? DBNull.Value);
        sqlCommand.Parameters.AddWithValue("@FiscalAuthorizationId", (object?)fiscal?.FiscalAuthorizationId ?? DBNull.Value);
        sqlCommand.Parameters.AddWithValue("@DocumentType", commercial.DocumentType);
        sqlCommand.Parameters.AddWithValue("@IdempotencyKey", command.IdempotencyKey);
        sqlCommand.Parameters.Add("@PayloadHash", SqlDbType.Binary, 32).Value = command.PayloadHash;
        sqlCommand.Parameters.AddWithValue("@FiscalNumber", (object?)fiscal?.FiscalNumber ?? DBNull.Value);
        sqlCommand.Parameters.AddWithValue("@FiscalPrefix", (object?)fiscal?.Prefix ?? DBNull.Value);
        sqlCommand.Parameters.AddWithValue("@FiscalConsecutive", (object?)fiscal?.Consecutive ?? DBNull.Value);
        sqlCommand.Parameters.AddWithValue("@IssuedAt", commercial.IssuedAt);
        sqlCommand.Parameters.AddWithValue("@CustomerIdentification", commercial.CustomerIdentification);
        AddDecimal(sqlCommand, "@UntaxedAmount", commercial.UntaxedAmount, 19, 4);
        sqlCommand.Parameters.AddWithValue("@CustomerId", (object?)request.CustomerId ?? DBNull.Value);
        sqlCommand.Parameters.AddWithValue("@CustomerPartySiteId", (object?)request.CustomerPartySiteId ?? DBNull.Value);
        AddDecimal(sqlCommand, "@TaxAmount", commercial.TaxAmount, 19, 4);
        AddDecimal(sqlCommand, "@PayableAmount", commercial.PayableAmount, 19, 4);
        AddDecimal(sqlCommand, "@CreditAmount", request.Credit?.Amount ?? 0m, 19, 4);
        sqlCommand.Parameters.AddWithValue("@CreditDueDate", (object?)request.Credit?.DueDate ?? DBNull.Value);
        sqlCommand.Parameters.AddWithValue("@CreditForm", (object?)request.Credit?.PaymentMethodId ?? DBNull.Value);
        sqlCommand.Parameters.AddWithValue("@CreditFormVersion", (object?)request.Credit?.PaymentMethodVersion ?? DBNull.Value);
        sqlCommand.Parameters.AddWithValue("@CollectionMode",request.CollectionMode.ToString());
        sqlCommand.Parameters.AddWithValue("@CreditFormCode", (object?)request.Credit?.PaymentMethodCode ?? DBNull.Value);
        sqlCommand.Parameters.AddWithValue("@CreditFormName", (object?)request.Credit?.PaymentMethodName ?? DBNull.Value);
        sqlCommand.Parameters.AddWithValue("@CufeReceived", (object?)fiscal?.Cufe ?? DBNull.Value);
        sqlCommand.Parameters.AddWithValue(
            "@CufeCalculated",
            (object?)command.Verification.CufeCalculated ?? DBNull.Value);
        sqlCommand.Parameters.AddWithValue("@FiscalStatus", (object?)fiscalStatus ?? DBNull.Value);
        sqlCommand.Parameters.AddWithValue("@ProcessingStatus", processingStatus);
        sqlCommand.Parameters.AddWithValue("@ReceivedAt", command.ReceivedAt);
        await sqlCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertSnapshotAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        StorePosSaleReceptionCommand command,
        string integrityStatus,
        CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO dbo.FiscalSnapshots
            (
                DocumentId, SnapshotJson, PayloadHash, TechnicalKeyVersion,
                Environment, CufeReceived, CufeCalculated, QrPayload,
                IntegrityStatus, VerifiedAt, ConflictReason, CreatedAt
            )
            VALUES
            (
                @DocumentId, @SnapshotJson, @PayloadHash, @TechnicalKeyVersion,
                @Environment, @CufeReceived, @CufeCalculated, @QrPayload,
                @IntegrityStatus, @VerifiedAt, @ConflictReason, @CreatedAt
            );
            """;
        var snapshot = command.Request.FiscalSnapshot
            ?? throw new InvalidOperationException("A fiscal document requires its fiscal snapshot.");
        await using var sqlCommand = new SqlCommand(sql, connection, transaction);
        sqlCommand.Parameters.AddWithValue("@DocumentId", command.Request.DocumentId);
        sqlCommand.Parameters.AddWithValue("@SnapshotJson", command.SnapshotJson);
        sqlCommand.Parameters.Add("@PayloadHash", SqlDbType.Binary, 32).Value = command.PayloadHash;
        sqlCommand.Parameters.AddWithValue("@TechnicalKeyVersion", snapshot.TechnicalKeyVersion);
        sqlCommand.Parameters.AddWithValue("@Environment", snapshot.Environment);
        sqlCommand.Parameters.AddWithValue("@CufeReceived", snapshot.Cufe);
        sqlCommand.Parameters.AddWithValue(
            "@CufeCalculated",
            (object?)command.Verification.CufeCalculated ?? DBNull.Value);
        sqlCommand.Parameters.AddWithValue("@QrPayload", snapshot.QrPayload);
        sqlCommand.Parameters.AddWithValue("@IntegrityStatus", integrityStatus);
        sqlCommand.Parameters.AddWithValue(
            "@VerifiedAt",
            command.Verification.IsVerified ? command.ReceivedAt : DBNull.Value);
        sqlCommand.Parameters.AddWithValue(
            "@ConflictReason",
            (object?)command.Verification.ConflictReason ?? DBNull.Value);
        sqlCommand.Parameters.AddWithValue("@CreatedAt", command.ReceivedAt);
        await sqlCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertFiscalProcessAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        StorePosSaleReceptionCommand command,
        string status,
        CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO dbo.FiscalDocumentProcesses
            (
                DocumentId, BusinessId, FiscalIssuerConfigurationId, Status,
                AttemptCount, QuotaBlockedAt, CreatedAt, UpdatedAt
            )
            VALUES
            (
                @DocumentId, @BusinessId, @FiscalIssuerConfigurationId, @Status,
                0, CASE WHEN @Status=@BlockedByQuota THEN @CreatedAt END,
                @CreatedAt, @CreatedAt
            );
            """;
        await using var sqlCommand = new SqlCommand(sql, connection, transaction);
        sqlCommand.Parameters.AddWithValue("@DocumentId", command.Request.DocumentId);
        sqlCommand.Parameters.AddWithValue("@BusinessId", command.Request.BusinessId);
        sqlCommand.Parameters.AddWithValue(
            "@FiscalIssuerConfigurationId",
            (object?)command.Request.UblSnapshot?.FiscalIssuerConfigurationId ?? DBNull.Value);
        sqlCommand.Parameters.AddWithValue("@Status", status);
        sqlCommand.Parameters.AddWithValue("@BlockedByQuota", FiscalDocumentStatusCodes.BlockedByQuota);
        sqlCommand.Parameters.AddWithValue("@CreatedAt", command.ReceivedAt);
        await sqlCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task EnqueueDocumentAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        StorePosSaleReceptionCommand command,
        CancellationToken cancellationToken,
        bool validateAvailability)
    {
        var (composition, recoveredCheckout) = await ReadInventoryCompositionAsync(
            connection, transaction, command, validateAvailability, cancellationToken);
        const string sql = """
            DECLARE @Assigned TABLE (ProcessingSequence BIGINT NOT NULL);

            UPDATE dbo.BusinessProcessingCursors WITH (UPDLOCK, HOLDLOCK)
            SET LastAssignedSequence = LastAssignedSequence + 1,
                UpdatedAt = @CreatedAt
            OUTPUT INSERTED.LastAssignedSequence INTO @Assigned (ProcessingSequence)
            WHERE BusinessId = @BusinessId;

            INSERT INTO dbo.DocumentProcessingJobs
            (
                JobId, BusinessId, ProcessingSequence, DocumentId, DocumentType,
                Status, AttemptCount, AvailableAt, CreatedAt
            )
            SELECT
                @JobId, @BusinessId, ProcessingSequence, @DocumentId, @DocumentType,
                N'Pending', 0, @CreatedAt, @CreatedAt
            FROM @Assigned;

            INSERT INTO dbo.DocumentProcessingPayloads
            (
                DocumentId, DocumentType, BusinessId, ContractVersion,
                PayloadJson, PayloadHash, AcceptedAt, InventoryCompositionJson
            )
            VALUES
            (
                @DocumentId, @DocumentType, @BusinessId, @ContractVersion,
                @PayloadJson, @PayloadHash, @CreatedAt,
                @Composition
            );
            """;

        await using var sqlCommand = new SqlCommand(sql, connection, transaction);
        sqlCommand.Parameters.AddWithValue("@JobId", idGenerator.NewId());
        sqlCommand.Parameters.AddWithValue("@BusinessId", command.Request.BusinessId);
        sqlCommand.Parameters.Add("@Composition", SqlDbType.NVarChar, -1).Value = (object?)composition ?? DBNull.Value;
        sqlCommand.Parameters.Add("@ContractVersion", SqlDbType.SmallInt).Value = recoveredCheckout
            ? SqlPosSaleDocumentHandler.RecoveredOrderInventoryContractVersion : 2;
        sqlCommand.Parameters.AddWithValue("@DocumentId", command.Request.DocumentId);
        sqlCommand.Parameters.AddWithValue(
            "@DocumentType",
            command.Request.CommercialSnapshot.DocumentType);
        sqlCommand.Parameters.AddWithValue("@PayloadJson", command.SnapshotJson);
        sqlCommand.Parameters.Add("@PayloadHash", SqlDbType.Binary, 32).Value = command.PayloadHash;
        sqlCommand.Parameters.AddWithValue("@CreatedAt", command.ReceivedAt);
        if (await sqlCommand.ExecuteNonQueryAsync(cancellationToken) < 3)
        {
            throw new DBConcurrencyException(
                "The business sequence, durable job and immutable payload were not created atomically.");
        }
    }

    private static async Task<(string? Composition, bool RecoveredCheckout)> ReadInventoryCompositionAsync(
        SqlConnection connection, SqlTransaction transaction,
        StorePosSaleReceptionCommand command, bool validateAvailability,
        CancellationToken cancellationToken)
    {
        await using var query = new SqlCommand($"""
            DECLARE @Composition nvarchar(max)=NULLIF((
                SELECT frozen.* FROM inventory.SaleCompositionSnapshot(@TenantId,@DocumentId,@PayloadJson) frozen
                ORDER BY frozen.LineNumber FOR JSON PATH,INCLUDE_NULL_VALUES),N'[]');
            DECLARE @ChangedOrder bit=0,@RecoveredCheckout bit=0;
            IF @SourceOrderId IS NOT NULL AND {SqlPosSaleDocumentHandler.RecoveredOrderCheckoutSql}
                SET @RecoveredCheckout=1;
            IF EXISTS (SELECT 1 FROM dbo.OrderItems item
                JOIN dbo.Orders orders ON orders.OrderId=item.OrderId AND orders.BusinessId=item.BusinessId AND orders.Source IN(1,3)
                WHERE item.OrderId=@SourceOrderId AND item.BusinessId=@BusinessId AND item.RemovedAt IS NULL
                  AND JSON_VALUE(item.RawPayloadJson,'$.ReservedRecipeVersionId') IS NOT NULL)
            BEGIN
                WITH differences AS (
                    SELECT input.ProductId,input.Quantity,1 Delta
                    FROM OPENJSON(@PayloadJson,'$.lines') WITH(ProductId uniqueidentifier '$.productId',Quantity decimal(19,6) '$.quantity') input
                    UNION ALL
                    SELECT item.ProductId,item.Quantity,-1 FROM dbo.OrderItems item
                    WHERE item.OrderId=@SourceOrderId AND item.BusinessId=@BusinessId AND item.RemovedAt IS NULL
                )
                SELECT @ChangedOrder=1 FROM differences
                WHERE @RecoveredCheckout=0
                GROUP BY ProductId,Quantity HAVING SUM(Delta)<>0;
                IF EXISTS (SELECT 1 FROM OPENJSON(@Composition) WITH(ReservedInOrder bit,ManageStock bit) frozen
                           WHERE frozen.ReservedInOrder=1 AND frozen.ManageStock=1)
                    SET @ChangedOrder=1;
            END;
            SELECT @Composition,@ChangedOrder,@RecoveredCheckout;
            -- Revalidate the frozen version only for a new online confirmation.
            -- Synchronization and recovery must preserve an already issued fact.
            IF @ValidateAvailability=1 AND @SourceMode=N'Online'
               AND (@RecoveredCheckout=1 OR EXISTS(SELECT 1 FROM OPENJSON(@Composition) WITH(ManageStock bit) frozen WHERE frozen.ManageStock=0))
               AND EXISTS(SELECT 1 FROM dbo.Warehouses WHERE WarehouseId=@WarehouseId AND BusinessId=@BusinessId AND AllowNegativeStockSales=0)
                SELECT input.ProductId,input.Quantity,target.InventoryProductId,target.InventoryFactor,
                       COALESCE(balance.QuantityOnHand,0)+COALESCE(held.Quantity,0)
                FROM OPENJSON(@PayloadJson,'$.lines') WITH
                  (LineNumber int '$.lineNumber',ProductId uniqueidentifier '$.productId',Quantity decimal(19,6) '$.quantity') input
                JOIN dbo.Products product ON product.ProductId=input.ProductId AND product.TenantId=@TenantId
                LEFT JOIN OPENJSON(@Composition) WITH
                  (LineNumber int,ManageStock bit,ProductRecipeVersionId uniqueidentifier,ReservedInOrder bit) frozen
                  ON frozen.LineNumber=input.LineNumber
                CROSS APPLY inventory.ProductConsumption(@TenantId,input.ProductId,
                    COALESCE(frozen.ManageStock,product.ManageStock),frozen.ProductRecipeVersionId) target
                LEFT JOIN dbo.InventoryBalances balance WITH(UPDLOCK,HOLDLOCK)
                  ON balance.BusinessId=@BusinessId AND balance.WarehouseId=@WarehouseId
                 AND balance.ProductId=target.InventoryProductId
                LEFT JOIN inventory.OrderReservedInventory(@BusinessId,CASE WHEN @RecoveredCheckout=1 THEN @SourceOrderId END) held
                  ON held.ProductId=target.InventoryProductId
                WHERE product.IsGenericProduct=0 AND target.ManageStock=1
                  AND (@RecoveredCheckout=1 OR @HasSourceOrder=0 OR (target.IsComponent=1 AND COALESCE(frozen.ReservedInOrder,0)=0));
            """, connection, transaction);
        query.Parameters.AddWithValue("@TenantId", command.Request.TenantId);
        query.Parameters.AddWithValue("@DocumentId", command.Request.DocumentId);
        query.Parameters.AddWithValue("@BusinessId", command.Request.BusinessId);
        query.Parameters.AddWithValue("@WarehouseId", command.Request.WarehouseId);
        query.Parameters.AddWithValue("@HasSourceOrder", command.Request.SourceOrderId is not null);
        query.Parameters.Add("@SourceOrderId", SqlDbType.UniqueIdentifier).Value = (object?)command.Request.SourceOrderId ?? DBNull.Value;
        query.Parameters.AddWithValue("@UserId", command.Request.SoldByUserId);
        query.Parameters.AddWithValue("@WorkSessionId", command.Request.WorkSessionId);
        query.Parameters.AddWithValue("@DeviceId", command.Request.DeviceId);
        query.Parameters.AddWithValue("@ValidateAvailability", validateAvailability);
        query.Parameters.AddWithValue("@SourceMode", command.Request.SourceMode);
        query.Parameters.Add("@PayloadJson", SqlDbType.NVarChar, -1).Value = command.SnapshotJson;
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var composition = reader.IsDBNull(0) ? null : reader.GetString(0);
        if (reader.GetBoolean(1))
            throw new PosSaleInvalidException("Las cantidades o el control de inventario cambiaron. Revisa la reserva del pedido antes de facturar.");
        var recoveredCheckout = reader.GetBoolean(2);
        if (await reader.NextResultAsync(cancellationToken))
        {
            var lines = new List<InventoryDemandLine>();
            var available = new Dictionary<Guid, decimal>();
            while (await reader.ReadAsync(cancellationToken))
            {
                var target = reader.GetGuid(2);
                lines.Add(new(Guid.Empty, reader.GetGuid(0), target,
                    reader.GetDecimal(3), reader.GetDecimal(1), true));
                available.TryAdd(target, reader.GetDecimal(4));
            }
            if (InventoryDemandResolver.Resolve(lines).Any(demand =>
                demand.RequiredInventoryQuantity > available.GetValueOrDefault(demand.InventoryProductId)))
                throw new PosSaleInvalidException("Inventario insuficiente para los ingredientes o componentes de la venta.");
        }
        return (composition, recoveredCheckout);
    }

    private static async Task EnsureAndLockBusinessCursorAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid businessId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("""
            IF NOT EXISTS
            (
                SELECT 1
                FROM dbo.BusinessProcessingCursors WITH (UPDLOCK,HOLDLOCK)
                WHERE BusinessId=@BusinessId
            )
            BEGIN
                INSERT dbo.BusinessProcessingCursors
                  (BusinessId,LastAssignedSequence,LastCompletedSequence,UpdatedAt)
                VALUES
                  (@BusinessId,0,0,@Now);
            END;

            SELECT LastAssignedSequence
            FROM dbo.BusinessProcessingCursors WITH (UPDLOCK,HOLDLOCK)
            WHERE BusinessId=@BusinessId;
            """, connection, transaction);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@Now", now);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        if (value is null || value is DBNull)
            throw new DBConcurrencyException(
                "The business processing cursor could not be locked.");
    }

    private static async Task<StoredPosSale?> FindInternalAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        Guid businessId,
        Guid documentId,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT d.DocumentId,
                   j.JobId,
                   b.TenantId,
                   d.IdempotencyKey,
                   d.PayloadHash,
                   d.FiscalStatus,
                   d.ProcessingStatus,
                   d.CufeReceived,
                   d.CufeCalculated,
                   COALESCE(j.JobId,d.DocumentId),
                   d.ReceivedAt,
                   d.ProcessedAt,
                   COALESCE(s.ConflictReason,j.LastError)
            FROM dbo.SalesDocuments d
            INNER JOIN dbo.Businesses b ON b.BusinessId = d.BusinessId
            LEFT JOIN dbo.FiscalSnapshots s ON s.DocumentId = d.DocumentId
            LEFT JOIN dbo.DocumentProcessingJobs j
                ON j.DocumentId=d.DocumentId
               AND j.DocumentType=d.DocumentType
            WHERE d.BusinessId = @BusinessId
              AND (d.DocumentId = @DocumentId OR d.IdempotencyKey = @IdempotencyKey)
            ORDER BY CASE WHEN d.DocumentId = @DocumentId THEN 0 ELSE 1 END;
            """;
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@DocumentId", documentId);
        command.Parameters.AddWithValue("@IdempotencyKey", idempotencyKey.Trim());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var result = new StoredPosSale(
            reader.GetGuid(0),
            reader.IsDBNull(1) ? null : reader.GetGuid(1),
            reader.GetGuid(2),
            reader.GetString(3),
            (byte[])reader[4],
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetGuid(9),
            reader.GetDateTimeOffset(10),
            reader.IsDBNull(11) ? null : reader.GetDateTimeOffset(11),
            reader.IsDBNull(12) ? null : reader.GetString(12));
        if (await reader.ReadAsync(cancellationToken))
        {
            throw new PosSaleIdempotencyConflictException(
                "The document ID and idempotency key refer to different sales.");
        }

        return result;
    }

    private static void AddDecimal(
        SqlCommand command,
        string name,
        decimal value,
        byte precision,
        byte scale)
    {
        var parameter = command.Parameters.Add(name, SqlDbType.Decimal);
        parameter.Precision = precision;
        parameter.Scale = scale;
        parameter.Value = value;
    }
}

