using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Auraly.Application.Purchasing;
using Auraly.BuildingBlocks.Domain.Documents;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.BuildingBlocks.Infrastructure.Persistence;
using Auraly.Commerce.Accounting.Contracts;
using Auraly.Contracts.Fiscal;
using Auraly.Contracts.Purchasing;
using Auraly.Domain.Purchasing;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed partial class SqlPurchaseReturnStore(
    SqlServerConnectionFactory connections,
    IAuralyIdGenerator ids,
    TimeProvider timeProvider) : IPurchaseReturnStore
{
    public async Task<SupplierNotePage> ListNotesAsync(PurchasingUserIdentity user, SupplierNoteQuery query, CancellationToken token)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(token);
        var zone = query.From.HasValue || query.To.HasValue
            ? await SqlBusinessLocalDates.ReadTimeZoneAsync(connection, user.TenantId, user.BusinessId, token)
                ?? throw new PurchasingForbiddenException("La sede no pertenece a la empresa activa.")
            : TimeZoneInfo.Utc;
        const string scope = """
            FROM dbo.PurchaseReturns r
            JOIN dbo.Suppliers s ON s.SupplierId=r.SupplierId AND s.TenantId=@Tenant
            LEFT JOIN dbo.GoodsReceipts receipt ON receipt.GoodsReceiptId=r.OriginalGoodsReceiptId AND receipt.BusinessId=r.BusinessId
            WHERE r.BusinessId=@Business
              AND NOT EXISTS(SELECT 1 FROM dbo.PurchaseReturns revision WHERE revision.ReplacesReturnId=r.PurchaseReturnId)
              AND (@SupplierId IS NULL OR r.SupplierId=@SupplierId)
              AND (@From IS NULL OR r.ReturnedAt>=@From)
              AND (@To IS NULL OR r.ReturnedAt<@To)
              AND (@Search IS NULL OR CHARINDEX(@Search,r.DocumentNumber)>0 OR CHARINDEX(@Search,s.Name)>0
                OR CHARINDEX(@Search,receipt.DocumentNumber)>0 OR CHARINDEX(@Search,receipt.SupplierInvoiceNumber)>0)
            """;
        var (sourceSort, pageSort) = query.SortBy switch
        {
            "documentNumber" => ("r.DocumentNumber", "DocumentNumber"),
            "supplierName" => ("s.Name", "SupplierName"),
            "totalAmount" => ("r.TotalAmount", "TotalAmount"),
            _ => ("r.ReturnedAt", "ReturnedAt")
        };
        var direction = query.SortDirection == "asc" ? "ASC" : "DESC";
        await using var command = new SqlCommand($"""
            SELECT COUNT(*) {scope};
            WITH page AS (
              SELECT r.PurchaseReturnId,r.DocumentNumber,s.Name SupplierName,r.ReturnedAt,r.TotalAmount,r.OriginalGoodsReceiptId,
                receipt.DocumentNumber OriginalDocumentNumber,receipt.SupplierInvoiceNumber,r.Status,r.UnlinkedPartySiteId
              {scope}
              ORDER BY {sourceSort} {direction},r.PurchaseReturnId DESC OFFSET @Offset ROWS FETCH NEXT @Limit ROWS ONLY
            )
            SELECT page.PurchaseReturnId,page.DocumentNumber,page.SupplierName,page.ReturnedAt,page.TotalAmount,page.OriginalGoodsReceiptId,
              CONVERT(bit,CASE WHEN job.Status=N'Posted' THEN 1 ELSE 0 END),
              CONVERT(bit,CASE WHEN fiscal.DocumentId IS NULL THEN 0 ELSE 1 END),
              page.OriginalDocumentNumber,page.SupplierInvoiceNumber,page.Status,fiscal.FiscalStatus,job.Status,
              CONVERT(bit,CASE WHEN page.UnlinkedPartySiteId IS NOT NULL THEN 1 ELSE 0 END)
            FROM page
            LEFT JOIN dbo.AccountingPostingJobs job ON job.SourceDocumentId=page.PurchaseReturnId
              AND job.SourceDocumentType=N'PurchaseReturn' AND job.BusinessId=@Business
            LEFT JOIN dbo.FiscalDocuments fiscal ON fiscal.DocumentId=page.PurchaseReturnId AND fiscal.BusinessId=@Business
            ORDER BY page.{pageSort} {direction},page.PurchaseReturnId DESC;
            """,connection);
        command.Parameters.AddWithValue("@Business",user.BusinessId);
        command.Parameters.AddWithValue("@Tenant",user.TenantId);
        command.Parameters.Add("@Search",SqlDbType.NVarChar,160).Value=(object?)query.Search ?? DBNull.Value;
        command.Parameters.Add("@SupplierId",SqlDbType.UniqueIdentifier).Value=(object?)query.SupplierId ?? DBNull.Value;
        SqlBusinessLocalDates.BindDateRange(command, query.From, query.To, zone);
        command.Parameters.AddWithValue("@Offset",(query.Page-1L)*query.PageSize);
        command.Parameters.AddWithValue("@Limit",query.PageSize);
        await using var reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        var count = reader.GetInt32(0);
        await reader.NextResultAsync(token);
        var items = new List<SupplierNoteSummary>();
        while (await reader.ReadAsync(token))
            items.Add(new(reader.GetGuid(0),reader.GetString(1),reader.GetString(2),reader.GetDateTimeOffset(3),
                reader.GetDecimal(4),reader.IsDBNull(5) ? null : reader.GetGuid(5),reader.GetBoolean(6),reader.GetBoolean(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),reader.IsDBNull(9) ? null : reader.GetString(9),reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetString(11),reader.IsDBNull(12) ? null : reader.GetString(12),reader.GetBoolean(13)));
        return new(items,query.Page,query.PageSize,count);
    }

    public async Task<SupplierNoteDetail?> GetNoteAsync(PurchasingUserIdentity user, Guid id, CancellationToken token)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(token);
        await using var command = new SqlCommand("""
            SELECT r.ReasonCode,r.Notes,r.SupplierId,r.DiscountPartySiteId,r.DiscountAccountId,
              r.DiscountCostCenterId,r.TotalAmount,l.OriginalLineNumber,l.Quantity,l.DescriptionSnapshot,l.LineTotal,
              COALESCE(reason.Name,r.ReasonCode),r.NetAmount,r.TaxAmount,effect.PayableCreditAmount,effect.SupplierCreditAmount,
              r.UnlinkedPartySiteId,r.UnlinkedCostCenterId,r.WarehouseId,l.ProductId,l.UnitCost,l.LineNumber,
              COALESCE(withholding.WithholdingTotal,0),creditAccount.AccountId,creditAccount.Code,creditAccount.Name,
              debt.PayableId,debt.DocumentNumber
            FROM dbo.PurchaseReturns r
            JOIN dbo.Suppliers s ON s.SupplierId=r.SupplierId AND s.TenantId=@Tenant
            LEFT JOIN dbo.PurchaseReturnLines l ON l.PurchaseReturnId=r.PurchaseReturnId
            LEFT JOIN dbo.BusinessReasons reason ON reason.BusinessId=r.BusinessId AND reason.ReasonType=N'PurchaseReturn' AND reason.Code=r.ReasonCode
            LEFT JOIN dbo.PurchaseReturnFinancialEffects effect ON effect.PurchaseReturnId=r.PurchaseReturnId
            LEFT JOIN dbo.Payables debt ON debt.PayableId=r.DiscountPayableId AND debt.BusinessId=r.BusinessId
            LEFT JOIN dbo.DocumentWithholdingSnapshots withholding ON withholding.DocumentId=r.PurchaseReturnId
              AND withholding.DocumentType=N'PurchaseReturn' AND withholding.BusinessId=r.BusinessId
            LEFT JOIN dbo.SupplierCredits credit ON credit.SourcePurchaseReturnId=r.PurchaseReturnId AND credit.BusinessId=r.BusinessId
            LEFT JOIN dbo.AccountingEntryLines opening ON opening.EntryId=credit.OpeningEntryId AND opening.LineNumber=credit.OpeningEntryLineNumber
            LEFT JOIN dbo.AccountingAccounts creditAccount ON creditAccount.AccountId=COALESCE(opening.AccountId,r.SupplierCreditAccountId)
              AND creditAccount.TenantId=@Tenant
            WHERE r.BusinessId=@Business AND r.PurchaseReturnId=@Id
              AND NOT EXISTS(SELECT 1 FROM dbo.PurchaseReturns revision WHERE revision.ReplacesReturnId=r.PurchaseReturnId)
            ORDER BY l.LineNumber;
            """,connection);
        command.Parameters.AddWithValue("@Business",user.BusinessId);
        command.Parameters.AddWithValue("@Tenant",user.TenantId);
        command.Parameters.AddWithValue("@Id",id);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        var lines = new List<SupplierNoteLine>();
        var unlinkedLines = new List<PurchaseReturnUnlinkedLine>();
        var unlinked = reader.IsDBNull(16) ? null : new PurchaseReturnUnlinked(reader.GetGuid(2),reader.GetGuid(16),
            reader.GetGuid(18),reader.GetGuid(17),unlinkedLines);
        var detail = new SupplierNoteDetail(reader.GetString(0),reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(3) ? null : new(reader.GetGuid(2),reader.GetGuid(3),
                reader.IsDBNull(4) ? null : reader.GetGuid(4),reader.GetGuid(5),reader.GetDecimal(6),
                reader.IsDBNull(26) ? null : reader.GetGuid(26)),lines,
            reader.GetString(11),reader.GetDecimal(12),reader.GetDecimal(13),
            reader.IsDBNull(14) ? null : reader.GetDecimal(14),reader.IsDBNull(15) ? null : reader.GetDecimal(15),
            unlinked, reader.GetDecimal(22), reader.IsDBNull(23) ? null : new(reader.GetGuid(23), reader.GetString(24), reader.GetString(25)),
            reader.IsDBNull(27) ? null : reader.GetString(27));
        do
        {
            if (reader.IsDBNull(21)) continue;
            lines.Add(new(reader.IsDBNull(7) ? reader.GetInt32(21) : reader.GetInt32(7),
                reader.GetDecimal(8),reader.GetString(9),reader.GetDecimal(10)));
            if (unlinked is not null) unlinkedLines.Add(new(reader.GetGuid(19),reader.GetDecimal(8),reader.GetDecimal(20)));
        } while (await reader.ReadAsync(token));
        return detail;
    }

    public async Task<ReturnableGoodsReceiptPage> ListReturnableReceiptsAsync(
        PurchasingUserIdentity user, string? search, DateOnly? from, DateOnly? to,
        bool? withAvailableQuantity, int page, int pageSize,
        CancellationToken cancellationToken)
    {
        const string sql = """
            WITH Returned AS
            (
              SELECT l.OriginalGoodsReceiptId,l.OriginalLineNumber,
                     SUM(l.Quantity) ReturnedQuantity,SUM(l.LineTotal) ReturnedTotal
              FROM dbo.PurchaseReturnLines l
              INNER JOIN dbo.PurchaseReturns r ON r.PurchaseReturnId=l.PurchaseReturnId
              WHERE r.BusinessId=@BusinessId AND NOT EXISTS (
                SELECT 1 FROM dbo.PurchaseReturns revision WHERE revision.ReplacesReturnId=r.PurchaseReturnId)
              GROUP BY l.OriginalGoodsReceiptId,l.OriginalLineNumber
            ), Receipts AS
            (
              SELECT r.GoodsReceiptId,r.DocumentNumber,s.Name SupplierName,w.Name WarehouseName,
                     r.SupplierInvoiceNumber,r.ReceivedAt,r.GrandTotal,
                     COALESCE(SUM(x.ReturnedTotal),0) ReturnedTotal,
                     CAST(CASE WHEN SUM(CASE WHEN l.Quantity>COALESCE(x.ReturnedQuantity,0)
                                              THEN 1 ELSE 0 END)>0 THEN 1 ELSE 0 END AS BIT) HasAvailableQuantity
              FROM dbo.GoodsReceipts r
              INNER JOIN dbo.Suppliers s ON s.SupplierId=r.SupplierId
              INNER JOIN dbo.Warehouses w ON w.WarehouseId=r.WarehouseId
              INNER JOIN dbo.GoodsReceiptLines l ON l.GoodsReceiptId=r.GoodsReceiptId AND l.IsRemoved=0
              LEFT JOIN Returned x ON x.OriginalGoodsReceiptId=l.GoodsReceiptId
                                  AND x.OriginalLineNumber=l.LineNumber
              WHERE r.BusinessId=@BusinessId AND r.Status=N'Processed'
                AND (@From IS NULL OR r.ReceivedAt>=@From)
                AND (@To IS NULL OR r.ReceivedAt<DATEADD(DAY,1,@To))
                AND (@Search IS NULL OR r.DocumentNumber LIKE N'%'+@Search+N'%'
                  OR s.Name LIKE N'%'+@Search+N'%'
                  OR r.SupplierInvoiceNumber LIKE N'%'+@Search+N'%'
                  OR w.Name LIKE N'%'+@Search+N'%'
                  OR EXISTS(SELECT 1 FROM dbo.Products product
                    WHERE product.ProductId=l.ProductId AND
                      (product.ProductCode LIKE N'%'+@Search+N'%' OR
                       product.Reference LIKE N'%'+@Search+N'%' OR
                       product.Name LIKE N'%'+@Search+N'%')))
              GROUP BY r.GoodsReceiptId,r.DocumentNumber,s.Name,w.Name,
                       r.SupplierInvoiceNumber,r.ReceivedAt,r.GrandTotal
            )
            SELECT GoodsReceiptId,DocumentNumber,SupplierName,WarehouseName,
                   SupplierInvoiceNumber,ReceivedAt,GrandTotal,ReturnedTotal,
                   HasAvailableQuantity,COUNT(*) OVER()
            FROM Receipts
            WHERE @Available IS NULL OR HasAvailableQuantity=@Available
            ORDER BY ReceivedAt DESC,GoodsReceiptId
            OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;
            """;
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@BusinessId", user.BusinessId);
        command.Parameters.AddWithValue("@Search", (object?)search ?? DBNull.Value);
        command.Parameters.AddWithValue("@From", (object?)from?.ToDateTime(TimeOnly.MinValue) ?? DBNull.Value);
        command.Parameters.AddWithValue("@To", (object?)to?.ToDateTime(TimeOnly.MinValue) ?? DBNull.Value);
        command.Parameters.AddWithValue("@Available", (object?)withAvailableQuantity ?? DBNull.Value);
        command.Parameters.AddWithValue("@Offset", (page - 1) * pageSize);
        command.Parameters.AddWithValue("@PageSize", pageSize);
        var items = new List<ReturnableGoodsReceiptListItem>();
        var total = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            total = reader.GetInt32(9);
            items.Add(new ReturnableGoodsReceiptListItem(
                reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetDateTimeOffset(5), reader.GetDecimal(6), reader.GetDecimal(7),
                reader.GetBoolean(8)));
        }
        return new ReturnableGoodsReceiptPage(
            items, page, pageSize, total, (int)Math.Ceiling(total / (double)pageSize));
    }

    public async Task<ReturnableGoodsReceipt?> GetReturnableReceiptAsync(
        PurchasingUserIdentity user, Guid goodsReceiptId,
        CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        const string headerSql = """
            SELECT r.DocumentNumber,r.WarehouseId,w.Name,r.SupplierId,s.Name,
                   r.SupplierInvoiceNumber,r.ReceivedAt,r.CurrencyCode,r.GrandTotal,
                   CASE WHEN center.CostCenterId IS NOT NULL THEN CONCAT(center.Code,N' · ',center.Name) END,
                   r.PurchaseEvidenceType,center.CostCenterId,available.AvailableAmount,
                   CONVERT(bit,CASE WHEN withholding.WithholdingTotal>0 OR
                       JSON_QUERY(payload.PayloadJson,'$.financialDiscount') IS NOT NULL THEN 1 ELSE 0 END)
            FROM dbo.GoodsReceipts r
            INNER JOIN dbo.Warehouses w ON w.WarehouseId=r.WarehouseId
            INNER JOIN dbo.Suppliers s ON s.SupplierId=r.SupplierId
            INNER JOIN dbo.Businesses b ON b.BusinessId=r.BusinessId AND b.TenantId=@TenantId
            OUTER APPLY accounting.ReturnSourceCostCenter(@TenantId,@BusinessId,r.GoodsReceiptId,N'GoodsReceipt') center
            LEFT JOIN dbo.Payables debt ON debt.BusinessId=r.BusinessId AND debt.SourceDocumentId=r.GoodsReceiptId
              AND debt.SourceDocumentType=N'GoodsReceipt' AND debt.SourceLineId IS NULL AND debt.Status<>N'Cancelled'
            OUTER APPLY accounting.ObligationAvailability(debt.BusinessId,N'Payable',debt.PayableId,debt.OutstandingAmount,NULL) available
            LEFT JOIN dbo.DocumentWithholdingSnapshots withholding ON withholding.BusinessId=r.BusinessId
              AND withholding.DocumentType=N'GoodsReceipt' AND withholding.DocumentId=r.GoodsReceiptId
            LEFT JOIN dbo.DocumentProcessingPayloads payload ON payload.BusinessId=r.BusinessId
              AND payload.DocumentType=N'GoodsReceipt' AND payload.DocumentId=r.GoodsReceiptId
            WHERE r.GoodsReceiptId=@Id AND r.BusinessId=@BusinessId AND r.Status=N'Processed';
            """;
        string number; Guid warehouseId; string warehouse; Guid supplierId;
        string supplier; string? supplierInvoice; DateTimeOffset receivedAt;
        decimal? availablePayable; bool hasSettlementAdjustments;
        string currency; decimal total; string? costCenterLabel; string evidenceType; Guid? costCenterId;
        await using (var command = new SqlCommand(headerSql, connection))
        {
            command.Parameters.AddWithValue("@Id", goodsReceiptId);
            command.Parameters.AddWithValue("@BusinessId", user.BusinessId);
            command.Parameters.AddWithValue("@TenantId", user.TenantId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            number=reader.GetString(0); warehouseId=reader.GetGuid(1); warehouse=reader.GetString(2);
            supplierId=reader.GetGuid(3); supplier=reader.GetString(4);
            supplierInvoice=reader.IsDBNull(5)?null:reader.GetString(5);
            receivedAt=reader.GetDateTimeOffset(6); currency=reader.GetString(7); total=reader.GetDecimal(8);
            costCenterLabel=reader.IsDBNull(9)?null:reader.GetString(9);
            evidenceType=reader.GetString(10);
            costCenterId=reader.IsDBNull(11)?null:reader.GetGuid(11);
            availablePayable=reader.IsDBNull(12)?null:reader.GetDecimal(12);
            hasSettlementAdjustments=reader.GetBoolean(13);
        }
        const string linesSql = """
            SELECT l.LineNumber,l.ProductId,l.DescriptionSnapshot,l.Quantity,
                   COALESCE(SUM(prl.Quantity),0),l.UnitCost,l.NetAmount,l.TaxAmount,l.LineTotal
            FROM dbo.GoodsReceiptLines l
            LEFT JOIN dbo.PurchaseReturnLines prl
              ON prl.OriginalGoodsReceiptId=l.GoodsReceiptId
             AND prl.OriginalLineNumber=l.LineNumber
             AND NOT EXISTS (SELECT 1 FROM dbo.PurchaseReturns revision
                WHERE revision.ReplacesReturnId=prl.PurchaseReturnId)
            WHERE l.GoodsReceiptId=@Id AND l.IsRemoved=0
            GROUP BY l.LineNumber,l.ProductId,l.DescriptionSnapshot,l.Quantity,
                     l.UnitCost,l.NetAmount,l.TaxAmount,l.LineTotal
            ORDER BY l.LineNumber;
            """;
        var lines = new List<ReturnableGoodsReceiptLine>();
        await using (var command = new SqlCommand(linesSql, connection))
        {
            command.Parameters.AddWithValue("@Id", goodsReceiptId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var received=reader.GetDecimal(3); var returned=reader.GetDecimal(4);
                lines.Add(new ReturnableGoodsReceiptLine(
                    reader.GetInt32(0),reader.GetGuid(1),reader.GetString(2),received,
                    returned,received-returned,reader.GetDecimal(5),reader.GetDecimal(6),
                    reader.GetDecimal(7),reader.GetDecimal(8)));
            }
        }
        return new ReturnableGoodsReceipt(goodsReceiptId,number,warehouseId,warehouse,
            supplierId,supplier,supplierInvoice,receivedAt,currency,total,lines,costCenterLabel,evidenceType,costCenterId,
            availablePayable,hasSettlementAdjustments);
    }

    public async Task<PurchaseReturnAcceptance> AcceptAsync(
        PurchasingUserIdentity user, string idempotencyKey,
        ConfirmPurchaseReturnRequest request, CancellationToken cancellationToken)
    {
        var requestHash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request));
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await AcceptAttemptAsync(
                    user, idempotencyKey, request, requestHash, cancellationToken);
            }
            catch (SqlException exception) when (exception.Number == 1205 && attempt < 4)
            {
                await Task.Delay(
                    TimeSpan.FromMilliseconds(25 * attempt), timeProvider, cancellationToken);
            }
        }
    }

    private async Task<PurchaseReturnAcceptance> AcceptAttemptAsync(
        PurchasingUserIdentity user, string idempotencyKey,
        ConfirmPurchaseReturnRequest request, byte[] requestHash,
        CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);
        try
        {
            var replay = await TryReplayAsync(connection, transaction, user.BusinessId,
                request.ReturnId, idempotencyKey, requestHash, cancellationToken);
            if (replay is not null)
            {
                await transaction.CommitAsync(cancellationToken);
                return replay;
            }
            await using (var reason = new SqlCommand("""
                SELECT COUNT_BIG(*) FROM dbo.BusinessReasons WITH(UPDLOCK,HOLDLOCK)
                WHERE BusinessId=@BusinessId AND ReasonType=N'PurchaseReturn'
                  AND Code=@Code AND IsActive=1;
                """, connection, transaction))
            {
                reason.Parameters.AddWithValue("@BusinessId", user.BusinessId);
                reason.Parameters.AddWithValue("@Code", request.ReasonCode);
                if (Convert.ToInt64(await reason.ExecuteScalarAsync(cancellationToken)) != 1)
                    throw new PurchasingValidationException("The return reason is not active for this business.");
            }
            var original = request.Unlinked is { } unlinked
                ? await ValidateUnlinkedAsync(connection, transaction, user, unlinked, request.ReturnedAt, cancellationToken)
                : request.Discount is { } discount
                    ? await ValidateDiscountAsync(connection, transaction, user, discount, request.ReturnedAt, cancellationToken)
                    : await LoadOriginalAsync(connection, transaction, user, request, cancellationToken);
            if (request.ReplacesReturnId is { } previous)
            {
                if (original.Support is not null)
                    throw new PurchasingConflictException("La nota de ajuste del documento soporte no se puede editar.");
                await ValidateReplacementAsync(connection, transaction, user, request, original, previous, cancellationToken);
            }
            if (request.ReturnedAt < original.ReceivedAt)
                throw new PurchasingValidationException(
                    "ReturnedAt cannot be earlier than the original receipt.");
            if (request.SupplierCreditAccountId is { } creditAccount)
            {
                await using var eligibility = new SqlCommand("""
                    SELECT 1 FROM accounting.PostingAccountEligibility(@Tenant,@Category,@Account);
                    """, connection, transaction);
                eligibility.Parameters.AddWithValue("@Tenant",user.TenantId);
                eligibility.Parameters.AddWithValue("@Category",AccountingCategories.SupplierCreditsReceivable);
                eligibility.Parameters.AddWithValue("@Account",creditAccount);
                if (await eligibility.ExecuteScalarAsync(cancellationToken) is null)
                    throw new PurchasingValidationException("Selecciona un auxiliar activo para saldos a favor con proveedores.");
            }
            var lines = request.Unlinked is { } standalone
                ? await LoadUnlinkedLinesAsync(connection, transaction, user, standalone, request.ReplacesReturnId, cancellationToken)
                : request.Discount is null ? await AllocateLinesAsync(connection, transaction, request, original, cancellationToken) : [];
            var net=request.Discount?.Amount ?? lines.Sum(line=>line.NetAmount);
            var tax=lines.Sum(line=>line.TaxAmount);
            var total=request.Discount?.Amount ?? lines.Sum(line=>line.LineTotal);
            var withholding = request.OriginalGoodsReceiptId is { } originalId
                ? await SqlWithholdingRuleStore.AllocateReturnAsync(connection, transaction, user.BusinessId, originalId,
                    PurchasingDocumentTypes.GoodsReceipt, request.ReplacesReturnId, net, tax, total, cancellationToken)
                : null;
            if (withholding is not null && withholding.NetAmount <= lines.Sum(line =>
                line.FinancialDiscountAmount + line.FinancialDiscountAdjustment))
                throw new PurchasingValidationException("El valor neto de la devolución debe ser mayor que cero.");
            var now=timeProvider.GetUtcNow();
            SqlGoodsReceiptStore.SupportFiscalAllocation? supportAdjustment = null;
            if (original.Support is not null &&
                !await SqlDianDocumentQuota.TryReserveAsync(connection, transaction,
                    user.BusinessId, request.ReturnId, "SupportDocument", now,
                    cancellationToken))
                throw new PurchasingValidationException(
                    "No hay cupo de documentos DIAN para generar la nota de ajuste del documento soporte.");
            if (original.Support is not null)
                supportAdjustment = await SqlGoodsReceiptStore.AllocateSupportFiscalAsync(
                    connection, transaction, user.BusinessId, original.SupplierId,
                    request.ReturnedAt, now, cancellationToken);
            var number=await AllocateNumberAsync(connection,transaction,user.TenantId,user.BusinessId,now,cancellationToken);
            var sequence=await SqlOperationalDocumentAllocator.AllocateSequenceAsync(
                connection,transaction,user.BusinessId,now,cancellationToken);
            var payload=new PurchaseReturnDocumentPayload(
                user.TenantId,user.BusinessId,request.ReturnId,request.OriginalGoodsReceiptId,
                original.WarehouseId,original.SupplierId,user.UserId,number.FullNumber,
                number.SeriesId,number.Prefix,number.SeriesCode,number.Consecutive,
                request.ReturnedAt,request.ReasonCode,request.Notes,original.CurrencyCode,
                net,tax,total,lines,Discount: request.Discount,ReplacesReturnId: request.ReplacesReturnId,
                UnlinkedPartySiteId: request.Unlinked?.PartySiteId, UnlinkedCostCenterId: request.Unlinked?.CostCenterId,
                Withholding: withholding, SupplierCreditAccountId: request.SupplierCreditAccountId);
            var payloadJson=PurchaseReturnContractSerializer.Serialize(payload);
            var payloadHash=SHA256.HashData(Encoding.UTF8.GetBytes(payloadJson));
            var jobId=ids.NewId();
            await InsertAsync(connection,transaction,request,user,original,number,
                idempotencyKey,requestHash,net,tax,total,lines,jobId,sequence,
                payloadJson,payloadHash,now,cancellationToken);
            if (withholding is not null)
                await SqlWithholdingRuleStore.InsertDocumentSnapshotsAsync(connection, transaction, user.BusinessId,
                    [new(request.ReturnId, PurchasingDocumentTypes.PurchaseReturn, request.ReturnedAt, withholding)], cancellationToken);
            if (original.Support is not null)
                await InsertSupportAdjustmentFiscalAsync(connection, transaction,
                    payload, original.Support, supportAdjustment!, now, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new PurchaseReturnAcceptance(request.ReturnId,jobId,number.FullNumber,
                "Accepted",sequence,false);
        }
        catch (Exception exception)
        {
            if (transaction.Connection?.State == ConnectionState.Open)
                await transaction.RollbackAsync(CancellationToken.None);
            if (exception is SqlException { Number: 2601 or 2627 })
                throw new PurchasingConflictException(
                    "The purchase return number, DocumentId or idempotency key is already in use.", exception);
            throw;
        }
    }

    private static async Task<PurchaseReturnAcceptance?> TryReplayAsync(
        SqlConnection connection, SqlTransaction transaction, Guid businessId,
        Guid returnId, string key, byte[] hash, CancellationToken cancellationToken)
    {
        await using var command=new SqlCommand("""
            SELECT r.PurchaseReturnId,r.DocumentNumber,r.Status,r.PayloadHash,
                   j.ProcessingSequence,j.JobId
            FROM dbo.PurchaseReturns r WITH (UPDLOCK,HOLDLOCK)
            INNER JOIN dbo.DocumentProcessingJobs j
              ON j.DocumentId=r.PurchaseReturnId AND j.DocumentType=N'PurchaseReturn'
            WHERE r.BusinessId=@BusinessId
              AND (r.PurchaseReturnId=@ReturnId OR r.IdempotencyKey=@Key);
            """,connection,transaction);
        command.Parameters.AddWithValue("@BusinessId",businessId);
        command.Parameters.AddWithValue("@ReturnId",returnId);
        command.Parameters.AddWithValue("@Key",key);
        await using var reader=await command.ExecuteReaderAsync(cancellationToken);
        if(!await reader.ReadAsync(cancellationToken))return null;
        if(!reader.GetFieldValue<byte[]>(3).AsSpan().SequenceEqual(hash))
            throw new PurchasingConflictException(
                "The idempotency key or ReturnId was reused with another payload.");
        return new PurchaseReturnAcceptance(reader.GetGuid(0),reader.GetGuid(5),
            reader.GetString(1),reader.GetString(2),reader.GetInt64(4),true);
    }

    private static async Task<OriginalReceipt> LoadOriginalAsync(
        SqlConnection connection, SqlTransaction transaction,
        PurchasingUserIdentity user, ConfirmPurchaseReturnRequest request,
        CancellationToken cancellationToken)
    {
        await using var command=new SqlCommand("""
            SELECT r.WarehouseId,r.SupplierId,r.ReceivedAt,r.CurrencyCode,
                   fiscal.FiscalNumber,fiscal.UniqueCode,fiscal.IssuedAt,
                   fiscal.FiscalStatus,snapshot.SnapshotJson,payload.PayloadJson,
                   discountApplication.FinancialDiscountEarned,discountPayment.Status,
                   CONVERT(bit,CASE WHEN EXISTS (
                       SELECT 1 FROM purchasing.GoodsReceiptCostRevisions revision
                       LEFT JOIN dbo.AccountingPostingJobs posting
                         ON posting.SourceDocumentId=revision.RevisionId
                        AND posting.BusinessId=revision.BusinessId
                        AND posting.SourceDocumentType=N'GoodsReceiptCostRevision'
                       WHERE revision.GoodsReceiptId=r.GoodsReceiptId AND revision.BusinessId=r.BusinessId
                         AND (revision.Status=N'Accepted' OR posting.Status IS NULL
                              OR posting.Status NOT IN(N'Posted',N'CommercialEffectsApplied'))
                   ) THEN 1 ELSE 0 END),r.PurchaseEvidenceType
            FROM dbo.GoodsReceipts r WITH (UPDLOCK,HOLDLOCK)
            INNER JOIN dbo.Businesses b ON b.BusinessId=r.BusinessId AND b.TenantId=@TenantId
            LEFT JOIN dbo.Payables originalBalance WITH(UPDLOCK,HOLDLOCK)
              ON originalBalance.SourceDocumentId=r.GoodsReceiptId
                AND originalBalance.SourceDocumentType=N'GoodsReceipt'
                AND originalBalance.SourceLineId IS NULL AND originalBalance.BusinessId=@BusinessId
            LEFT JOIN dbo.SupplierPaymentApplications discountApplication WITH(UPDLOCK,HOLDLOCK)
              ON discountApplication.PayableId=originalBalance.PayableId
                AND discountApplication.FinancialDiscountEarned IS NOT NULL
            LEFT JOIN dbo.SupplierPayments discountPayment
              ON discountPayment.PaymentId=discountApplication.PaymentId
                AND discountPayment.BusinessId=@BusinessId
            LEFT JOIN dbo.FiscalDocuments fiscal
              ON fiscal.DocumentId=r.GoodsReceiptId
             AND fiscal.BusinessId=r.BusinessId
             AND fiscal.FiscalDocumentType=N'SupportDocument'
            LEFT JOIN fiscal.PurchaseSupportFiscalSnapshots snapshot
              ON snapshot.DocumentId=fiscal.DocumentId
            LEFT JOIN dbo.DocumentProcessingPayloads payload
              ON payload.DocumentId=r.GoodsReceiptId AND payload.DocumentType=N'GoodsReceipt'
                AND payload.BusinessId=r.BusinessId
            WHERE r.GoodsReceiptId=@Id AND r.BusinessId=@BusinessId AND r.Status=N'Processed';
            """,connection,transaction);
        command.Parameters.AddWithValue("@Id",request.OriginalGoodsReceiptId);
        command.Parameters.AddWithValue("@BusinessId",user.BusinessId);
        command.Parameters.AddWithValue("@TenantId",user.TenantId);
        await using var reader=await command.ExecuteReaderAsync(cancellationToken);
        if(!await reader.ReadAsync(cancellationToken))
            throw new PurchasingValidationException(
                "The original goods receipt is not processed or is outside the authenticated business.");
        if(reader.GetBoolean(12))
            throw new PurchasingConflictException(
                "La compra tiene una corrección pendiente. Espera a que termine antes de devolver mercancía.");
        SupportDocumentReference? support = null;
        if (reader.GetString(13) == PurchaseEvidenceTypes.BuyerElectronicSupportDocument)
        {
            if (reader.IsDBNull(4) || reader.IsDBNull(5) || reader.IsDBNull(8))
                throw new PurchasingValidationException(
                    "El documento soporte original todavía no termina su generación fiscal. Reintenta cuando tenga CUDS.");
            var status = reader.GetString(7);
            if (status is "DianRejected" or "PermanentFailure")
                throw new PurchasingValidationException(
                    "El documento soporte original fue rechazado o falló y no puede recibir una nota de ajuste.");
            support = new SupportDocumentReference(reader.GetString(4),
                reader.GetString(5), Auraly.Fiscal.Core.DianFiscalDateTime.DateInColombia(
                    reader.GetDateTimeOffset(6)),
                PurchaseSupportFiscalSnapshotSerializer.Deserialize(reader.GetString(8)));
        }
        var discount = reader.IsDBNull(9) ? null :
            GoodsReceiptContractSerializer.Deserialize(reader.GetString(9)).FinancialDiscount;
        if (!reader.IsDBNull(10) && discount is null)
            throw new PurchasingConflictException(
                "La devolución no se aceptó: falta el descuento congelado de la compra pagada.");
        if (!reader.IsDBNull(10) && (reader.IsDBNull(11) || reader.GetString(11)!="Processed"))
            throw new PurchasingConflictException(
                "La devolución no se aceptó: termina primero el pago que decidió el descuento financiero.");
        var value=new OriginalReceipt(reader.GetGuid(0),reader.GetGuid(1),
            reader.GetDateTimeOffset(2),reader.GetString(3),support,
            discount,reader.IsDBNull(10) ? null : reader.GetBoolean(10));
        if(value.CurrencyCode!="COP")
            throw new PurchasingValidationException(
                "Purchase returns currently require an original receipt in COP.");
        return value;
    }

    private static async Task<IReadOnlyList<PurchaseReturnLineSnapshot>> AllocateLinesAsync(
        SqlConnection connection, SqlTransaction transaction,
        ConfirmPurchaseReturnRequest request, OriginalReceipt original,
        CancellationToken cancellationToken)
    {
        var requestedLines = request.Lines.ToDictionary(line => line.OriginalLineNumber);
        var discountByLine = original.FinancialDiscount?.Lines.ToDictionary(
            line => line.ReceiptLineNumber) ?? [];
        var result=new List<PurchaseReturnLineSnapshot>(requestedLines.Count); var lineNumber=0;
        await using var command=new SqlCommand("""
                DECLARE @Requested TABLE(OriginalLineNumber int PRIMARY KEY);
                INSERT @Requested SELECT OriginalLineNumber FROM OPENJSON(@Lines)
                  WITH(OriginalLineNumber int);
                WITH revised AS
                (
                  SELECT allocation.ReceiptLineNumber,SUM(allocation.FunctionalAmount) Amount
                  FROM purchasing.GoodsReceiptCostDocuments cost
                  JOIN purchasing.GoodsReceiptCostRevisions revision
                    ON revision.RevisionId=cost.CostRevisionId
                  JOIN purchasing.GoodsReceiptCostAllocations allocation
                    ON allocation.CostDocumentId=cost.CostDocumentId
                  JOIN @Requested requested ON requested.OriginalLineNumber=allocation.ReceiptLineNumber
                  WHERE cost.GoodsReceiptId=@ReceiptId
                    AND revision.Status IN(N'Accepted',N'Processed')
                  GROUP BY allocation.ReceiptLineNumber
                )
                SELECT l.ProductId,l.DescriptionSnapshot,l.Quantity,l.UnitCost,
                       l.DiscountAmount,l.TaxCode,l.TaxRate,l.TaxTreatment,
                       l.NetAmount,l.TaxAmount,l.LineTotal,
                       COALESCE(SUM(prl.Quantity),0),COALESCE(SUM(prl.DiscountAmount),0),
                       COALESCE(SUM(prl.NetAmount),0),COALESCE(SUM(prl.TaxAmount),0),
                       COALESCE(SUM(prl.LineTotal),0),
                       l.RecognizedInventoryCostAmount+COALESCE(revised.Amount,0),
                       COALESCE(SUM(prl.FinancialDiscountAmount),0),requested.OriginalLineNumber
                FROM @Requested requested
                LEFT JOIN dbo.GoodsReceiptLines l WITH (UPDLOCK,HOLDLOCK)
                  ON l.GoodsReceiptId=@ReceiptId AND l.LineNumber=requested.OriginalLineNumber AND l.IsRemoved=0
                LEFT JOIN dbo.PurchaseReturnLines prl WITH (UPDLOCK,HOLDLOCK)
                  ON prl.OriginalGoodsReceiptId=l.GoodsReceiptId
                 AND prl.OriginalLineNumber=l.LineNumber
                 AND (@Previous IS NULL OR prl.PurchaseReturnId<>@Previous)
                 AND NOT EXISTS(SELECT 1 FROM dbo.PurchaseReturns revision WHERE revision.ReplacesReturnId=prl.PurchaseReturnId)
                LEFT JOIN revised ON revised.ReceiptLineNumber=l.LineNumber
                GROUP BY requested.OriginalLineNumber,l.ProductId,l.DescriptionSnapshot,l.Quantity,l.UnitCost,
                         l.DiscountAmount,l.TaxCode,l.TaxRate,l.TaxTreatment,
                         l.NetAmount,l.TaxAmount,l.LineTotal,l.RecognizedInventoryCostAmount,revised.Amount
                ORDER BY requested.OriginalLineNumber OPTION(RECOMPILE);
                """,connection,transaction);
        command.Parameters.AddWithValue("@ReceiptId",request.OriginalGoodsReceiptId);
        command.Parameters.Add("@Previous", SqlDbType.UniqueIdentifier).Value = (object?)request.ReplacesReturnId ?? DBNull.Value;
        command.Parameters.Add("@Lines",SqlDbType.NVarChar,-1).Value = JsonSerializer.Serialize(
            request.Lines.Select(line => new { line.OriginalLineNumber }));
        await using var reader=await command.ExecuteReaderAsync(cancellationToken);
        while(await reader.ReadAsync(cancellationToken))
        {
            var requested = requestedLines[reader.GetInt32(18)];
            if(reader.IsDBNull(0))
                throw new PurchasingValidationException(
                    $"Original receipt line {requested.OriginalLineNumber} does not exist.");
            PurchaseReturnAllocation allocation;
            try
            {
                allocation=PurchaseReturnCalculator.Allocate(
                    reader.GetDecimal(2),reader.GetDecimal(11),requested.Quantity,
                    reader.GetDecimal(4),reader.GetDecimal(12),reader.GetDecimal(8),
                    reader.GetDecimal(13),reader.GetDecimal(9),reader.GetDecimal(14),
                    reader.GetDecimal(10),reader.GetDecimal(15));
            }
            catch(ArgumentOutOfRangeException exception)
            {
                throw new PurchasingConflictException(
                    $"Line {requested.OriginalLineNumber} exceeds its quantity available to return: {exception.ParamName}.");
            }
            var recognizedCost=decimal.Round(reader.GetDecimal(16)/reader.GetDecimal(2),6,
                MidpointRounding.AwayFromZero);
            var financialDiscount = 0m;
            var financialAdjustment = 0m;
            if (discountByLine.TryGetValue(requested.OriginalLineNumber, out var originalDiscount))
            {
                var originalNet = reader.GetDecimal(8);
                var alreadyReturned = reader.GetDecimal(13);
                var alreadyDiscounted = reader.GetDecimal(17);
                if (originalNet <= 0 || alreadyDiscounted > originalDiscount.Amount)
                    throw new PurchasingConflictException(
                        "El descuento financiero de la compra requiere revisión antes de devolver mercancía.");
                var completesLine = reader.GetDecimal(11) + allocation.Quantity == reader.GetDecimal(2);
                var targetDiscount = completesLine ? originalDiscount.Amount :
                    decimal.Round(originalDiscount.Amount *
                        (alreadyReturned + allocation.NetAmount) / originalNet, 4,
                        MidpointRounding.AwayFromZero);
                var previousTarget = decimal.Round(originalDiscount.Amount * alreadyReturned / originalNet,
                    4, MidpointRounding.AwayFromZero);
                var priorDiscount = original.FinancialDiscount!.AnticipatedInCost
                    ? alreadyDiscounted : previousTarget;
                var currentDiscount = decimal.Min(originalDiscount.Amount, targetDiscount) - priorDiscount;
                if (currentDiscount < 0 || currentDiscount > allocation.NetAmount)
                    throw new PurchasingConflictException(
                        "El descuento financiero de la devolución no concilia con la compra.");
                financialDiscount = original.FinancialDiscount.AnticipatedInCost ? currentDiscount : 0m;
                if (original.FinancialDiscountEarned is { } earned)
                    financialAdjustment = (earned ? currentDiscount : 0m) - financialDiscount;
            }
            result.Add(new PurchaseReturnLineSnapshot(++lineNumber,
                requested.OriginalLineNumber,reader.GetGuid(0),reader.GetString(1),
                allocation.Quantity,reader.GetDecimal(3),allocation.DiscountAmount,
                reader.GetString(5),reader.GetDecimal(6),reader.GetString(7),
                allocation.NetAmount,allocation.TaxAmount,allocation.LineTotal,recognizedCost,
                financialDiscount,financialAdjustment));
        }
        return result;
    }

    private static async Task<AuralyDocumentNumberAssignment> AllocateNumberAsync(
        SqlConnection connection,SqlTransaction transaction,Guid tenantId,Guid businessId,
        DateTimeOffset now,CancellationToken cancellationToken)
    {
        try
        {
            return await SqlOperationalDocumentAllocator.AllocateExistingNumberAsync(
                connection,transaction,tenantId,businessId,AuralyDocumentTypes.PurchaseReturn,now,cancellationToken);
        }
        catch(SqlException exception) when(exception.Number==51730)
        {
            throw new PurchasingValidationException(
                "No active PurchaseReturn document series is configured for the business.", exception);
        }
        catch(SqlException exception) when(exception.Number==51731)
        {
            throw new PurchasingValidationException("The PurchaseReturn document series is exhausted.", exception);
        }
    }

    private static async Task InsertAsync(
        SqlConnection connection,SqlTransaction transaction,
        ConfirmPurchaseReturnRequest request,PurchasingUserIdentity user,
        OriginalReceipt original,AuralyDocumentNumberAssignment number,
        string key,byte[] requestHash,decimal net,decimal tax,decimal total,
        IReadOnlyList<PurchaseReturnLineSnapshot> lines,Guid jobId,long sequence,
        string payload,byte[] payloadHash,DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using(var command=new SqlCommand("""
            INSERT dbo.PurchaseReturns
              (PurchaseReturnId,BusinessId,OriginalGoodsReceiptId,WarehouseId,SupplierId,
               DocumentSeriesId,DocumentNumber,DocumentPrefix,DocumentSeriesCode,
               DocumentConsecutive,IdempotencyKey,PayloadHash,ReturnedAt,ReasonCode,
               Notes,CurrencyCode,NetAmount,TaxAmount,TotalAmount,Status,
               ConfirmedByUserId,AcceptedAt,DiscountAccountId,DiscountCostCenterId,DiscountPartySiteId,ReplacesReturnId,
               UnlinkedPartySiteId,UnlinkedCostCenterId,SupplierCreditAccountId,DiscountPayableId)
            VALUES(@Id,@BusinessId,@OriginalId,@WarehouseId,@SupplierId,@SeriesId,
               @Number,@Prefix,@SeriesCode,@Consecutive,@Key,@Hash,@ReturnedAt,@Reason,
               @Notes,@Currency,@Net,@Tax,@Total,N'Accepted',@UserId,@Now,@DiscountAccount,@DiscountCenter,@DiscountSite,@Previous,
               @UnlinkedSite,@UnlinkedCenter,@CreditAccount,@DiscountPayable);
            INSERT dbo.PurchaseReturnLines
              (PurchaseReturnId,LineNumber,OriginalGoodsReceiptId,OriginalLineNumber,
               ProductId,DescriptionSnapshot,Quantity,UnitCost,DiscountAmount,TaxCode,
               TaxRate,TaxTreatment,NetAmount,TaxAmount,LineTotal,RecognizedUnitCost,FinancialDiscountAmount)
            SELECT @Id,LineNumber,@OriginalId,NULLIF(OriginalLineNumber,0),ProductId,Description,
              Quantity,UnitCost,DiscountAmount,TaxCode,TaxRate,TaxTreatment,
              NetAmount,TaxAmount,LineTotal,RecognizedUnitCost,COALESCE(FinancialDiscountAmount,0)
            FROM OPENJSON(@Lines) WITH(LineNumber int,OriginalLineNumber int,ProductId uniqueidentifier,
              Description nvarchar(250),Quantity decimal(19,6),UnitCost decimal(19,6),DiscountAmount decimal(19,4),
              TaxCode nvarchar(32),TaxRate decimal(9,6),TaxTreatment nvarchar(32),NetAmount decimal(19,4),
              TaxAmount decimal(19,4),LineTotal decimal(19,4),RecognizedUnitCost decimal(19,6),
              FinancialDiscountAmount decimal(19,4));
            IF @@ROWCOUNT<>@LineCount THROW 50000,N'La devolución de compra quedó incompleta.',1;
            """,connection,transaction))
        {
            command.Parameters.AddWithValue("@Id",request.ReturnId);
            command.Parameters.AddWithValue("@BusinessId",user.BusinessId);
            command.Parameters.Add("@OriginalId",SqlDbType.UniqueIdentifier).Value=(object?)request.OriginalGoodsReceiptId ?? DBNull.Value;
            command.Parameters.Add("@Previous", SqlDbType.UniqueIdentifier).Value = (object?)request.ReplacesReturnId ?? DBNull.Value;
            command.Parameters.Add("@DiscountAccount",SqlDbType.UniqueIdentifier).Value=(object?)request.Discount?.AccountId ?? DBNull.Value;
            command.Parameters.Add("@DiscountCenter",SqlDbType.UniqueIdentifier).Value=(object?)request.Discount?.CostCenterId ?? DBNull.Value;
            command.Parameters.Add("@DiscountSite",SqlDbType.UniqueIdentifier).Value=(object?)request.Discount?.PartySiteId ?? DBNull.Value;
            command.Parameters.Add("@DiscountPayable",SqlDbType.UniqueIdentifier).Value=(object?)request.Discount?.PayableId ?? DBNull.Value;
            command.Parameters.Add("@UnlinkedSite",SqlDbType.UniqueIdentifier).Value=(object?)request.Unlinked?.PartySiteId ?? DBNull.Value;
            command.Parameters.Add("@UnlinkedCenter",SqlDbType.UniqueIdentifier).Value=(object?)request.Unlinked?.CostCenterId ?? DBNull.Value;
            command.Parameters.Add("@CreditAccount",SqlDbType.UniqueIdentifier).Value=(object?)request.SupplierCreditAccountId ?? DBNull.Value;
            command.Parameters.Add("@WarehouseId",SqlDbType.UniqueIdentifier).Value=(object?)original.WarehouseId ?? DBNull.Value;
            command.Parameters.AddWithValue("@SupplierId",original.SupplierId);
            command.Parameters.AddWithValue("@SeriesId",number.SeriesId);
            command.Parameters.AddWithValue("@Number",number.FullNumber);
            command.Parameters.AddWithValue("@Prefix",number.Prefix);
            command.Parameters.AddWithValue("@SeriesCode",number.SeriesCode);
            command.Parameters.AddWithValue("@Consecutive",number.Consecutive);
            command.Parameters.AddWithValue("@Key",key);
            command.Parameters.Add("@Hash",SqlDbType.Binary,32).Value=requestHash;
            command.Parameters.AddWithValue("@ReturnedAt",request.ReturnedAt);
            command.Parameters.AddWithValue("@Reason",request.ReasonCode);
            command.Parameters.AddWithValue("@Notes",(object?)request.Notes??DBNull.Value);
            command.Parameters.AddWithValue("@Currency",original.CurrencyCode);
            AddMoney(command,"@Net",net);AddMoney(command,"@Tax",tax);AddMoney(command,"@Total",total);
            command.Parameters.AddWithValue("@UserId",user.UserId);
            command.Parameters.AddWithValue("@Now",now);
            command.Parameters.Add("@Lines",SqlDbType.NVarChar,-1).Value=JsonSerializer.Serialize(lines);
            command.Parameters.AddWithValue("@LineCount",lines.Count);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await using var job=new SqlCommand("""
            INSERT dbo.DocumentProcessingJobs
              (JobId,BusinessId,ProcessingSequence,DocumentId,DocumentType,Status,AvailableAt,CreatedAt)
            VALUES(@JobId,@BusinessId,@Sequence,@DocumentId,N'PurchaseReturn',N'Pending',@Now,@Now);
            INSERT dbo.DocumentProcessingPayloads
              (DocumentId,DocumentType,BusinessId,ContractVersion,PayloadJson,PayloadHash,AcceptedAt)
            VALUES(@DocumentId,N'PurchaseReturn',@BusinessId,1,@Payload,@PayloadHash,@Now);
            """,connection,transaction);
        job.Parameters.AddWithValue("@JobId",jobId);job.Parameters.AddWithValue("@BusinessId",user.BusinessId);
        job.Parameters.AddWithValue("@Sequence",sequence);job.Parameters.AddWithValue("@DocumentId",request.ReturnId);
        job.Parameters.AddWithValue("@Now",now);job.Parameters.AddWithValue("@Payload",payload);
        job.Parameters.Add("@PayloadHash",SqlDbType.Binary,32).Value=payloadHash;
        await job.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertSupportAdjustmentFiscalAsync(
        SqlConnection connection, SqlTransaction transaction,
        PurchaseReturnDocumentPayload adjustment,
        SupportDocumentReference original,
        SqlGoodsReceiptStore.SupportFiscalAllocation allocation,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var originalMetadata = original.Snapshot.Lines.ToDictionary(line => line.LineNumber);
        var metadata = adjustment.Lines.Select(line =>
        {
            if (!originalMetadata.TryGetValue(line.OriginalLineNumber, out var item))
                throw new PurchasingValidationException(
                    $"La línea original {line.OriginalLineNumber} no tiene metadatos fiscales inmutables.");
            return item with { LineNumber = line.LineNumber };
        }).ToArray();
        var snapshot = new PurchaseSupportFiscalSnapshot(null,
            allocation.IssuerConfigurationId, allocation.FiscalNumber,
            allocation.Environment, allocation.QrValidationUrl, allocation.Seller,
            allocation.Authorization, metadata, Adjustment: adjustment,
            OriginalSupportNumber: original.FiscalNumber,
            OriginalSupportCuds: original.Cuds,
            OriginalSupportIssuedOn: original.IssuedOn,
            SellerPostalZone: allocation.SellerPostalZone);
        await SqlFiscalDocumentStore.InsertPurchaseSupportSourcesAsync(connection, transaction, adjustment.TenantId,
            [new(adjustment.ReturnId, adjustment.BusinessId, PurchasingDocumentTypes.PurchaseReturn,
                FiscalDocumentTypeCodes.SupportDocumentAdjustment, adjustment.DocumentNumber, allocation.FiscalNumber,
                adjustment.ReturnedAt, snapshot.FiscalIssuerConfigurationId, snapshot.Environment,
                PurchaseSupportFiscalSnapshotSerializer.Serialize(snapshot))], now, cancellationToken);
    }

    private static void AddMoney(SqlCommand command,string name,decimal value)=>
        AddDecimal(command,name,value,19,4);
    private static void AddDecimal(SqlCommand command,string name,decimal value,byte precision,byte scale)
    {
        var parameter=command.Parameters.Add(name,SqlDbType.Decimal);
        parameter.Precision=precision;parameter.Scale=scale;parameter.Value=value;
    }
    private static async Task ValidateReplacementAsync(SqlConnection connection, SqlTransaction transaction,
        PurchasingUserIdentity user, ConfirmPurchaseReturnRequest request, OriginalReceipt original,
        Guid previous, CancellationToken token)
    {
        await using var command = new SqlCommand("""
            SELECT CASE
              WHEN r.SupplierId<>@Supplier OR ISNULL(r.OriginalGoodsReceiptId,@Empty)<>ISNULL(@Original,@Empty)
                OR ISNULL(COALESCE(r.DiscountPartySiteId,r.UnlinkedPartySiteId),@Empty)<>ISNULL(@Site,@Empty)
                OR ISNULL(r.WarehouseId,@Empty)<>ISNULL(@Warehouse,@Empty)
                OR ISNULL(r.DiscountPayableId,@Empty)<>ISNULL(@DiscountPayable,@Empty)
                THEN N'Conserva el proveedor, la sede, la bodega y el documento originales.'
              WHEN r.Status<>N'Processed' OR effects.PurchaseReturnId IS NULL
                OR NOT EXISTS(SELECT 1 FROM dbo.AccountingPostingJobs job
                  WHERE job.BusinessId=r.BusinessId AND job.SourceDocumentId=r.PurchaseReturnId
                    AND job.SourceDocumentType=N'PurchaseReturn' AND job.Status=N'Posted')
                THEN N'Solo puedes editar notas contabilizadas.'
              WHEN EXISTS(SELECT 1 FROM dbo.PurchaseReturns revision WITH(UPDLOCK,HOLDLOCK)
                WHERE revision.ReplacesReturnId=r.PurchaseReturnId)
                THEN N'Esta nota ya fue corregida. Actualiza la lista.'
              WHEN @At<r.ReturnedAt OR period.Status IS NULL OR period.Status<>N'Open'
                OR NOT EXISTS(SELECT 1 FROM dbo.AccountingPeriods WITH(UPDLOCK,HOLDLOCK)
                    WHERE TenantId=@Tenant AND Status=N'Open' AND CONVERT(date,@At) BETWEEN StartsOn AND EndsOn)
                THEN N'La corrección debe ser posterior a la nota y ambos períodos deben estar abiertos.'
              WHEN effects.SupplierCreditAmount>0 AND (credit.SupplierCreditId IS NULL OR credit.Status<>N'Open'
                OR credit.AvailableAmount<>effects.SupplierCreditAmount OR available.AvailableAmount<>effects.SupplierCreditAmount)
                THEN N'El saldo a favor ya fue usado o está reservado.'
              WHEN effects.PayableCreditAmount>0 AND (debt.PayableId IS NULL OR debt.Status=N'Cancelled'
                OR debt.OutstandingAmount+effects.PayableCreditAmount>debt.OriginalAmount)
                THEN N'La obligación original no admite la reversión.'
              ELSE N'' END
            FROM dbo.PurchaseReturns r WITH(UPDLOCK,HOLDLOCK)
            LEFT JOIN dbo.PurchaseReturnFinancialEffects effects ON effects.PurchaseReturnId=r.PurchaseReturnId
            LEFT JOIN dbo.Payables debt WITH(UPDLOCK,HOLDLOCK)
              ON debt.PayableId=effects.PayableId AND debt.BusinessId=r.BusinessId
            LEFT JOIN dbo.SupplierCredits credit WITH(UPDLOCK,HOLDLOCK)
              ON credit.SourcePurchaseReturnId=r.PurchaseReturnId AND credit.BusinessId=r.BusinessId
            OUTER APPLY accounting.ObligationAvailability(r.BusinessId,N'SupplierCredit',credit.SupplierCreditId,credit.AvailableAmount,NULL) available
            LEFT JOIN dbo.AccountingEntries entry ON entry.TenantId=@Tenant AND entry.BusinessId=r.BusinessId
              AND entry.SourceDocumentId=r.PurchaseReturnId AND entry.SourceDocumentType=N'PurchaseReturn'
            LEFT JOIN dbo.AccountingPeriods period WITH(UPDLOCK,HOLDLOCK) ON period.PeriodId=entry.PeriodId AND period.TenantId=@Tenant
            WHERE r.PurchaseReturnId=@Previous AND r.BusinessId=@Business;
            """, connection, transaction);
        command.Parameters.AddWithValue("@Business", user.BusinessId);
        command.Parameters.AddWithValue("@Tenant", user.TenantId);
        command.Parameters.AddWithValue("@Supplier", original.SupplierId);
        command.Parameters.AddWithValue("@Previous", previous);
        command.Parameters.AddWithValue("@Empty", Guid.Empty);
        command.Parameters.AddWithValue("@At", request.ReturnedAt);
        command.Parameters.Add("@Original", SqlDbType.UniqueIdentifier).Value = (object?)request.OriginalGoodsReceiptId ?? DBNull.Value;
        command.Parameters.Add("@Site", SqlDbType.UniqueIdentifier).Value = (object?)(request.Discount?.PartySiteId ?? request.Unlinked?.PartySiteId) ?? DBNull.Value;
        command.Parameters.Add("@Warehouse", SqlDbType.UniqueIdentifier).Value = (object?)original.WarehouseId ?? DBNull.Value;
        command.Parameters.Add("@DiscountPayable", SqlDbType.UniqueIdentifier).Value = (object?)request.Discount?.PayableId ?? DBNull.Value;
        var error = await command.ExecuteScalarAsync(token) as string;
        if (error != string.Empty)
            throw new PurchasingConflictException(error ?? "La nota crédito no está disponible para esta sede.");
    }

    private static async Task<OriginalReceipt> ValidateDiscountAsync(SqlConnection connection, SqlTransaction transaction,
        PurchasingUserIdentity user, PurchaseReturnDiscount discount, DateTimeOffset at, CancellationToken token)
    {
        await using var command = new SqlCommand("""
            SELECT 1 FROM dbo.Suppliers s
            JOIN dbo.Parties party ON party.PartyId=s.PartyId AND party.TenantId=s.TenantId AND party.IsActive=1
            JOIN dbo.PartySites site ON site.PartyId=s.PartyId AND site.IsActive=1 AND site.PartySiteId=@Site
            JOIN dbo.AccountingCostCenters c ON c.TenantId=s.TenantId AND c.CostCenterId=@Center AND c.IsActive=1
            JOIN dbo.Businesses b ON b.BusinessId=@Business AND b.TenantId=s.TenantId
            WHERE s.TenantId=@Tenant AND s.SupplierId=@Supplier AND s.IsActive=1
              AND (@Account IS NULL OR EXISTS(
                SELECT 1 FROM dbo.AccountingAccounts a
                WHERE a.TenantId=s.TenantId AND a.AccountId=@Account AND a.IsActive=1 AND a.AllowsPosting=1
                  AND a.AccountType IN(N'Revenue',N'Expense',N'Cost')
                  AND (a.FinancialFunction IS NULL OR a.FinancialFunction=N'General')))
              AND (@Payable IS NULL OR EXISTS(
                SELECT 1 FROM dbo.Payables debt WITH(UPDLOCK,HOLDLOCK)
                WHERE debt.PayableId=@Payable AND debt.BusinessId=b.BusinessId AND debt.SupplierId=s.SupplierId
                  AND debt.PartySiteId=site.PartySiteId AND debt.CurrencyCode=N'COP' AND debt.Status<>N'Cancelled'));
            """, connection, transaction);
        command.Parameters.AddWithValue("@Supplier", discount.SupplierId);
        command.Parameters.AddWithValue("@Site", discount.PartySiteId);
        command.Parameters.AddWithValue("@Business", user.BusinessId);
        command.Parameters.AddWithValue("@Tenant", user.TenantId);
        command.Parameters.Add("@Account",SqlDbType.UniqueIdentifier).Value=(object?)discount.AccountId ?? DBNull.Value;
        command.Parameters.AddWithValue("@Center", discount.CostCenterId);
        command.Parameters.Add("@Payable", SqlDbType.UniqueIdentifier).Value = (object?)discount.PayableId ?? DBNull.Value;
        if (await command.ExecuteScalarAsync(token) is null)
            throw new PurchasingValidationException("Verifica el proveedor, la sede, el centro de costo, el auxiliar y la obligación de la nota.");
        return new(null, discount.SupplierId, at, "COP", null, null, null);
    }

    private sealed record OriginalReceipt(Guid? WarehouseId,Guid SupplierId,
        DateTimeOffset ReceivedAt,string CurrencyCode,SupportDocumentReference? Support,
        GoodsReceiptFinancialDiscountSnapshot? FinancialDiscount,bool? FinancialDiscountEarned);
    private sealed record SupportDocumentReference(string FiscalNumber,string Cuds,
        DateOnly IssuedOn,PurchaseSupportFiscalSnapshot Snapshot);
}
