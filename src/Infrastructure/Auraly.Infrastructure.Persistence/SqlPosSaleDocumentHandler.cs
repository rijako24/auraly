using Auraly.Commerce.Accounting.Infrastructure;
using System.Data;
using System.Text.Json;
using Auraly.Application.DocumentProcessing;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.Contracts.DocumentProcessing;
using Auraly.Contracts.Sales;
using Auraly.Domain.Inventory;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed partial class SqlPosSaleDocumentHandler : IConfirmedDocumentHandler
{
    private readonly SqlDocumentProcessingSessionAccessor _sessions;
    private readonly IAuralyIdGenerator _idGenerator;
    private readonly SqlInventoryLedgerWriter _inventoryWriter;
    private readonly TimeProvider _timeProvider;
    private readonly Auraly.Commerce.Taxation.Application.WithholdingService _taxation;

    public SqlPosSaleDocumentHandler(
        SqlDocumentProcessingSessionAccessor sessions,
        IAuralyIdGenerator idGenerator,
        SqlInventoryLedgerWriter inventoryWriter,
        TimeProvider timeProvider,
        Auraly.Commerce.Taxation.Application.WithholdingService taxation)
    {
        _sessions = sessions;
        _idGenerator = idGenerator;
        _inventoryWriter = inventoryWriter;
        _timeProvider = timeProvider;
        _taxation = taxation;
    }

    public string DocumentType => PosSaleDocumentTypes.Invoice;

    public async Task HandleAsync(
        ConfirmedDocument document,
        CancellationToken cancellationToken)
    {
        var legacyHabilitation = IsLegacyFiscalHabilitation(document.Payload);
        var request = PosSaleContractSerializer.Deserialize(document.Payload);
        if (request.DocumentId != document.DocumentId.Value ||
            request.TenantId != document.TenantId.Value ||
            request.BusinessId != document.BusinessId.Value)
        {
            throw new InvalidOperationException("The confirmed document envelope does not match its payload.");
        }

        var session = _sessions.Current;
        // Safety tombstone for already persisted payloads from the retired sales-based
        // habilitation route. They must never be reinterpreted as economic sales.
        if (legacyHabilitation)
        {
            await MarkDocumentProcessedAsync(session, request, cancellationToken);
            return;
        }
        await ValidateWorkSessionAsync(session, request, cancellationToken);
        var (inventoryWarehouseId, reservationWarehouseId, acceptedCenter) = await ResolveInventoryWarehousesAsync(
            session, request, cancellationToken);
        request = request with { CostCenterId = acceptedCenter };
        var inventory = await ReadSaleInventoryPlanAsync(session,request,inventoryWarehouseId,cancellationToken);
        var reservationReturn = reservationWarehouseId is Guid source
            ? await PrepareRecoveredOrderReservationReturnAsync(session, request, source, inventory.Postings, cancellationToken)
            : [];
        IReadOnlyList<InventoryLedgerPosting> postings = reservationReturn.Count == 0 ? inventory.Postings :
            [.. reservationReturn, .. inventory.Postings];
        var inventoryResults = await _inventoryWriter.PostBatchAsync(session, postings, cancellationToken);
        var salesResults = reservationReturn.Count == 0 ? inventoryResults : inventoryResults.Skip(reservationReturn.Count).ToArray();
        await InsertSaleLinesAndCostsAsync(session,request,inventory.Postings,salesResults,inventory,cancellationToken);

        await SqlExpenseStore.AcceptInvoiceChargesAsync(session.Connection, session.Transaction,
            request, _taxation, _idGenerator, _timeProvider.GetUtcNow(), cancellationToken);
        await LinkSourceOrderAsync(session, request, cancellationToken);

        await PersistWithholdingSnapshotAsync(session, request, cancellationToken);

        await InsertPaymentsAsync(session, request, cancellationToken);

        await SqlAccountingPostingJobWriter.InsertAsync(
            session.Connection, session.Transaction, document, request.CommercialSnapshot.IssuedAt,
            _idGenerator, _timeProvider, cancellationToken,
            AccountingJobRequirement.PreserveCommercialEffects);
        await SqlSalesReportingJobWriter.InsertAsync(
            session, document, _idGenerator, _timeProvider, cancellationToken);
        await InsertOutboxAsync(session, request, document.Payload, cancellationToken);
        await MarkDocumentProcessedAsync(session, request, cancellationToken);
    }

    private static bool IsLegacyFiscalHabilitation(string payload)
    {
        using var json = JsonDocument.Parse(payload);
        return (json.RootElement.TryGetProperty("fiscalHabilitationOnly", out var camel) &&
                camel.ValueKind == JsonValueKind.True) ||
               (json.RootElement.TryGetProperty("FiscalHabilitationOnly", out var pascal) &&
                pascal.ValueKind == JsonValueKind.True);
    }

    private static Task PersistWithholdingSnapshotAsync(
        SqlDocumentProcessingSessionAccessor.Session session,
        PosSaleUploadRequest request,
        CancellationToken cancellationToken)
    {
        var withholding = request.CommercialSnapshot.Withholding;
        if (withholding is null) return Task.CompletedTask;
        // Preserve the sales capture's existing persisted fields; its original
        // immutable upload remains the owner of any additional annotations.
        var persisted = withholding with { Adjustments = null,
            Lines = withholding.Lines.Select(line => line with { AccountId = null, ManualLineId = null }).ToArray() };
        return SqlWithholdingRuleStore.InsertDocumentSnapshotsAsync(session.Connection, session.Transaction,
            request.BusinessId, [new(request.DocumentId, request.CommercialSnapshot.DocumentType,
                request.CommercialSnapshot.IssuedAt, persisted)], cancellationToken);
    }

    private static SqlCommand CreateInsertLinesCommand(
        SqlDocumentProcessingSessionAccessor.Session session,
        PosSaleUploadRequest request)
    {
        const string sql = """
            INSERT INTO dbo.SalesDocumentLines
            (
                DocumentId, LineNumber, ProductId, AddedByUserId, AddedAt,
                Description, TaxCode, TaxRate,
                Quantity, UnitPrice, UnitCostSnapshot, RecognizedCostAmount, ProductRecipeVersionId, DiscountAmount, PromotionDiscountAmount, TaxAmount,
                UntaxedAmount, LineTotal,ProductCodeSnapshot,ProductNameSnapshot,
                CategoryIdSnapshot,CategoryNameSnapshot,SupplierIdSnapshot,SupplierNameSnapshot,
                AttributionSnapshotVersion,IsGenericProductSnapshot,CompositionKindSnapshot,CategoryHierarchySnapshotJson
            )
            SELECT
                @DocumentId,input.LineNumber,input.ProductId,input.AddedByUserId,input.AddedAt,
                input.Description,input.TaxCode,input.TaxRate,
                input.Quantity,input.UnitPrice,
                cost.UnitCost,cost.Cost,cost.ProductRecipeVersionId,
                input.DiscountAmount,input.PromotionDiscountAmount,input.TaxAmount,
                input.UntaxedAmount,input.LineTotal,
                COALESCE(NULLIF(input.ProductCodeSnapshot,N''),p.ProductCode,p.Sku,p.Reference,N''),input.Description,
                p.ProductCategoryId,COALESCE(category.Name,p.CategoryName),supplier.SupplierId,supplier.Name,
                2,input.IsGenericProductSnapshot,
                CASE WHEN recipe.CompositionKind IS NOT NULL THEN recipe.CompositionKind
                  WHEN p.IsCombo=1 THEN N'Combo' WHEN p.HasIngredients=1 THEN N'Ingredients' ELSE N'None' END,
                hierarchy.JsonValue
            FROM OPENJSON(@LinesJson) WITH(
              LineNumber int '$.LineNumber',ProductId uniqueidentifier '$.ProductId',
              AddedByUserId uniqueidentifier '$.AddedByUserId',
              AddedAt datetimeoffset(7) '$.AddedAt',
              Description nvarchar(300) '$.Description',TaxCode nvarchar(16) '$.TaxCode',
              TaxRate decimal(9,6) '$.TaxRate',Quantity decimal(19,6) '$.Quantity',
              UnitPrice decimal(19,4) '$.UnitPrice',DocumentUnitCost decimal(19,6) '$.DocumentUnitCost',
              DiscountAmount decimal(19,4) '$.DiscountAmount',
              PromotionDiscountAmount decimal(19,4) '$.PromotionDiscountAmount',
              TaxAmount decimal(19,4) '$.TaxAmount',UntaxedAmount decimal(19,4) '$.UntaxedAmount',
              LineTotal decimal(19,4) '$.LineTotal',
              IsGenericProductSnapshot bit '$.IsGenericProductSnapshot',
              ProductCodeSnapshot nvarchar(80) '$.ProductCodeSnapshot') input
            JOIN OPENJSON(@LineCosts) WITH(LineNumber int,Cost decimal(19,4),UnitCost decimal(19,6),ProductRecipeVersionId uniqueidentifier) cost
              ON cost.LineNumber=input.LineNumber
            INNER JOIN dbo.Products p ON p.ProductId=input.ProductId
            CROSS APPLY catalog.ProductCategoryHierarchySnapshot(p.TenantId,p.ProductCategoryId) hierarchy
            LEFT JOIN catalog.ProductCompositionVersions recipe ON recipe.ProductRecipeVersionId=cost.ProductRecipeVersionId
            LEFT JOIN dbo.AppUsers addedBy
              ON addedBy.UserId=input.AddedByUserId AND addedBy.TenantId=p.TenantId
            LEFT JOIN dbo.ProductCategories category
              ON category.ProductCategoryId=p.ProductCategoryId
            OUTER APPLY
            (
              SELECT TOP(1) s.SupplierId,s.Name
              FROM dbo.SupplierProducts sp
              INNER JOIN dbo.Suppliers s
                ON s.SupplierId=sp.SupplierId AND s.TenantId=sp.TenantId AND s.IsActive=1
              WHERE sp.TenantId=(SELECT TenantId FROM dbo.Businesses WHERE BusinessId=@BusinessId)
                AND sp.ProductId=input.ProductId AND sp.IsActive=1
              ORDER BY sp.IsPrimary DESC,sp.CreatedAt,sp.SupplierProductId
            ) supplier
            WHERE p.TenantId=(SELECT TenantId FROM dbo.Businesses WHERE BusinessId=@BusinessId)
              AND (input.AddedByUserId IS NULL OR addedBy.UserId IS NOT NULL);
            IF @@ROWCOUNT<>@LineCount
                THROW 51024,N'No fue posible conservar la atribución original de todas las líneas de la venta.',1;
            """;
        var command = new SqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@DocumentId", request.DocumentId);
        command.Parameters.AddWithValue("@BusinessId", request.BusinessId);
        command.Parameters.AddWithValue("@DocumentType",request.CommercialSnapshot.DocumentType);
        command.Parameters.AddWithValue("@LinesJson", JsonSerializer.Serialize(request.Lines));
        command.Parameters.AddWithValue("@LineCount", request.Lines.Count);
        return command;
    }

    internal const string RecoveredOrderCheckoutSql = """
        (EXISTS(SELECT 1 FROM dbo.OnlineSalesCheckoutReceipts receipt
                  JOIN dbo.SalesDrafts draft ON draft.SalesDraftId=receipt.SalesDraftId AND draft.BusinessId=@BusinessId
                  WHERE receipt.BusinessId=@BusinessId AND receipt.DocumentId=@DocumentId
                    AND receipt.Status IN(N'Prepared',N'Completed') AND draft.SourceOrderId=@SourceOrderId
                    AND draft.UserId=@UserId AND draft.WorkSessionId=@WorkSessionId)
         OR EXISTS(SELECT 1 FROM dbo.OrderClaims prepared
                  WHERE prepared.OrderId=@SourceOrderId AND prepared.BusinessId=@BusinessId
                    AND prepared.CheckoutDocumentId=@DocumentId AND prepared.UserId=@UserId
                    AND prepared.WorkSessionId=@WorkSessionId AND prepared.DeviceId=@DeviceId))
        """;

    internal const short RecoveredOrderInventoryContractVersion = 3;

    private static async Task<(Guid SaleWarehouseId, Guid? ReturnFromWarehouseId, Guid? CostCenterId)> ResolveInventoryWarehousesAsync(
        SqlDocumentProcessingSessionAccessor.Session session,
        PosSaleUploadRequest request,
        CancellationToken cancellationToken)
    {
        if (request.SourceOrderId is null)
            return (request.WarehouseId, null, request.CostCenterId);

        const string sql = """
            SELECT orders.OrdersWarehouseId,orders.WarehouseId,
                   CONVERT(bit,CASE WHEN payload.ContractVersion=@RecoveredOrderVersion THEN 1 ELSE 0 END),orders.ReleaseTransferId,orders.CostCenterId
            FROM dbo.Orders orders WITH(UPDLOCK,HOLDLOCK)
            JOIN dbo.DocumentProcessingPayloads payload ON payload.DocumentId=@DocumentId
              AND payload.DocumentType=@DocumentType AND payload.BusinessId=orders.BusinessId
            WHERE orders.OrderId=@SourceOrderId
              AND orders.BusinessId=@BusinessId
              AND orders.CustomerConfirmed=1
              AND orders.Status IN (2,4)
              AND orders.OrdersWarehouseId IS NOT NULL
              AND (
                  EXISTS(SELECT 1 FROM dbo.OrderClaims claim WITH(UPDLOCK,HOLDLOCK)
                         WHERE claim.OrderId=orders.OrderId AND claim.BusinessId=orders.BusinessId
                           AND claim.CheckoutDocumentId=@DocumentId AND claim.ReleasedAt IS NULL
                           AND claim.DeviceId=@DeviceId AND claim.WorkSessionId=@WorkSessionId
                           AND claim.UserId=@UserId AND (@ClaimId IS NULL OR claim.OrderClaimId=@ClaimId))
                  OR (@ClaimId IS NULL AND NOT EXISTS(
                      SELECT 1 FROM dbo.OrderClaims claim WITH(UPDLOCK,HOLDLOCK)
                      WHERE claim.OrderId=orders.OrderId AND claim.ReleasedAt IS NULL
                        AND (claim.GuardedCheckout=1 OR claim.CheckoutDocumentId IS NOT NULL)))
              );
            """;
        await using var command = new SqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@SourceOrderId", request.SourceOrderId.Value);
        command.Parameters.AddWithValue("@BusinessId", request.BusinessId);
        command.Parameters.AddWithValue("@DocumentId", request.DocumentId);
        command.Parameters.AddWithValue("@DocumentType", request.CommercialSnapshot.DocumentType);
        command.Parameters.Add("@RecoveredOrderVersion", SqlDbType.SmallInt).Value = RecoveredOrderInventoryContractVersion;
        command.Parameters.AddWithValue("@DeviceId", request.DeviceId);
        command.Parameters.AddWithValue("@WorkSessionId", request.WorkSessionId);
        command.Parameters.AddWithValue("@UserId", request.SoldByUserId);
        command.Parameters.Add("@ClaimId", System.Data.SqlDbType.UniqueIdentifier).Value =
            (object?)request.OrderRecoveryClaimId ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException(
                "El pedido de origen no tiene una reserva de inventario válida en la bodega PED.");
        var pending = reader.GetGuid(0);
        var center = reader.IsDBNull(4) ? (Guid?)null : reader.GetGuid(4);
        if (!reader.GetBoolean(2)) return (pending, null, center);
        if (reader.IsDBNull(1) || reader.GetGuid(1) != request.WarehouseId || pending == request.WarehouseId)
            throw new InvalidOperationException("La venta recuperada no pertenece a la bodega de origen del pedido.");
        return (request.WarehouseId, reader.IsDBNull(3) ? pending : null, center);
    }

    private static async Task<IReadOnlyList<InventoryLedgerPosting>> PrepareRecoveredOrderReservationReturnAsync(
        SqlDocumentProcessingSessionAccessor.Session session, PosSaleUploadRequest request, Guid source,
        IReadOnlyList<InventoryLedgerPosting> salesPostings, CancellationToken cancellationToken)
    {
        var reserved = await SqlOnlineSalesDraftStore.ReadOrderReservationReleaseLinesAsync(session.Connection, session.Transaction,
            request.SourceOrderId!.Value, request.BusinessId, cancellationToken);
        var lastSaleLine = salesPostings.Count == 0 ? 0 : salesPostings.Max(line => line.LineNumber);
        return SqlInventoryOperationProcessor.CreateTransferPostings(request.BusinessId, source, request.WarehouseId,
            request.DocumentId, request.CommercialSnapshot.DocumentType, request.CommercialSnapshot.IssuedAt,
            reserved.Select(line => (checked(lastSaleLine + line.LineNumber), line.ProductId, line.DispatchedQuantity)));
    }

    private async Task LinkSourceOrderAsync(
        SqlDocumentProcessingSessionAccessor.Session session,
        PosSaleUploadRequest request,
        CancellationToken cancellationToken)
    {
        if (request.SourceOrderId is null) return;
        const string sql = """
            IF EXISTS (
                SELECT 1 FROM dbo.OrderInvoiceLinks WITH (UPDLOCK,HOLDLOCK)
                WHERE OrderId=@OrderId
                  AND (BusinessId<>@BusinessId OR DocumentId<>@DocumentId))
                THROW 51000, 'El pedido de origen ya esta vinculado a otro documento.', 1;

            IF NOT EXISTS (
                SELECT 1 FROM dbo.OrderInvoiceLinks WITH (UPDLOCK,HOLDLOCK)
                WHERE OrderId=@OrderId AND BusinessId=@BusinessId AND DocumentId=@DocumentId)
            BEGIN
                IF NOT EXISTS (
                    SELECT 1 FROM dbo.Orders WITH (UPDLOCK,HOLDLOCK)
                    WHERE OrderId=@OrderId AND BusinessId=@BusinessId
                      AND CustomerConfirmed=1 AND Status IN (2,4)
                      AND OrdersWarehouseId IS NOT NULL)
                    THROW 51000, 'El pedido de origen no esta disponible en este negocio.', 1;

                INSERT INTO dbo.OrderInvoiceLinks
                    (OrderInvoiceLinkId,BusinessId,OrderId,DocumentId,OperationId,CreatedAt)
                VALUES
                    (@LinkId,@BusinessId,@OrderId,@DocumentId,NULL,@CreatedAt);
            END

            UPDATE dbo.OrderClaims
            SET ReleasedAt=COALESCE(ReleasedAt,@CreatedAt)
            WHERE OrderId=@OrderId AND ReleasedAt IS NULL;

            UPDATE dbo.Orders
            SET ExternalStatus=N'InventoryConsumedByInvoice',UpdatedAt=@CreatedAt
            WHERE OrderId=@OrderId AND BusinessId=@BusinessId;
            """;
        await using var command = new SqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@LinkId", _idGenerator.NewId());
        command.Parameters.AddWithValue("@BusinessId", request.BusinessId);
        command.Parameters.AddWithValue("@OrderId", request.SourceOrderId.Value);
        command.Parameters.AddWithValue("@DocumentId", request.DocumentId);
        command.Parameters.AddWithValue("@CreatedAt", _timeProvider.GetUtcNow());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertPaymentsAsync(
        SqlDocumentProcessingSessionAccessor.Session session,
        PosSaleUploadRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Payments.Count == 0) return;
        const string sql = """
            DECLARE @AccountingEnabled bit=CASE WHEN EXISTS(
              SELECT 1 FROM dbo.AccountingTenantSettings settings
              INNER JOIN dbo.Businesses business ON business.TenantId=settings.TenantId
              WHERE business.BusinessId=@BusinessId AND settings.Status=N'Ready') THEN 1 ELSE 0 END;
            INSERT INTO dbo.SalesPayments
            (
                DocumentId, PaymentNumber, MethodCode, Amount, RoundingAdjustment, TenderedAmount,
                Reference, Notes, CardFranchiseCode, ApprovalNumber, BankAccountId, RegisteredAt,
                PaymentMethodId,PaymentMethodVersion,PaymentMethodCode,PaymentMethodName,AccountId
            )
            SELECT
                @DocumentId, input.PaymentNumber, input.MethodCode, input.Amount, input.RoundingAdjustment, input.TenderedAmount,
                input.Reference, input.Notes, input.CardFranchiseCode, input.ApprovalNumber, input.BankAccountId, @RegisteredAt,
                input.PaymentMethodId,input.PaymentMethodVersion,input.PaymentMethodCode,input.PaymentMethodName,NULL
            FROM OPENJSON(@Payments) WITH(
              PaymentNumber int,MethodCode nvarchar(32),Amount decimal(19,4),RoundingAdjustment decimal(19,4),TenderedAmount decimal(19,4),
              Reference nvarchar(160),Notes nvarchar(500),CardFranchiseCode nvarchar(64),
              ApprovalNumber nvarchar(100),BankAccountId uniqueidentifier,PaymentMethodId uniqueidentifier,
              PaymentMethodVersion int,PaymentMethodCode nvarchar(64),PaymentMethodName nvarchar(160),AccountId uniqueidentifier) input
            WHERE input.PaymentMethodId IS NOT NULL OR input.MethodCode<>N'Transfer' OR
              (@AccountingEnabled=0 AND input.BankAccountId IS NULL) OR
              (@AccountingEnabled=1 AND EXISTS(
                  SELECT 1 FROM accounting.BankAccounts bank
                  INNER JOIN dbo.Businesses business ON business.TenantId=bank.TenantId
                  CROSS APPLY accounting.BankPostingAccount(bank.TenantId,bank.BankAccountId) account
                  WHERE bank.BankAccountId=input.BankAccountId
                    AND business.BusinessId=@BusinessId AND bank.IsActive=1
                    AND account.AccountId IS NOT NULL));
            IF @@ROWCOUNT<>@PaymentCount
                THROW 51000,N'La cuenta bancaria de la transferencia debe estar activa en esta empresa y tener un único auxiliar contable configurado para la sede.',1;
            """;
        await using var command = new SqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@DocumentId", request.DocumentId);
        command.Parameters.AddWithValue("@BusinessId", request.BusinessId);
        command.Parameters.Add("@Payments", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(request.Payments);
        command.Parameters.AddWithValue("@PaymentCount", request.Payments.Count);
        command.Parameters.AddWithValue("@RegisteredAt", request.CommercialSnapshot.IssuedAt);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task InsertOutboxAsync(
        SqlDocumentProcessingSessionAccessor.Session session,
        PosSaleUploadRequest request,
        string payload,
        CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO dbo.ServerOutboxMessages
            (
                MessageId, DocumentId, DocumentType, Type, Payload, OccurredAt
            )
            VALUES
            (
                @MessageId, @DocumentId, @DocumentType, @Type, @Payload, @OccurredAt
            );
            """;
        await using var command = new SqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@MessageId", _idGenerator.NewId());
        command.Parameters.AddWithValue("@DocumentId", request.DocumentId);
        command.Parameters.AddWithValue("@DocumentType", request.CommercialSnapshot.DocumentType);
        command.Parameters.AddWithValue("@Type", "sales.document.processed");
        command.Parameters.AddWithValue("@Payload", payload);
        command.Parameters.AddWithValue("@OccurredAt", _timeProvider.GetUtcNow());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task MarkDocumentProcessedAsync(
        SqlDocumentProcessingSessionAccessor.Session session,
        PosSaleUploadRequest request,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE dbo.SalesDocuments
            SET ProcessingStatus = 'Completed',
                ProcessedAt = @ProcessedAt
            WHERE DocumentId = @DocumentId
              AND BusinessId = @BusinessId
              AND ((DocumentType = 'SalesInvoice' AND FiscalStatus IN ('FiscalVerified','DianAccepted','BlockedByQuota'))
                   OR (DocumentType = 'SalesReceipt' AND FiscalStatus IS NULL))
              AND ProcessingStatus IN ('Received', 'Failed');
            IF @@ROWCOUNT<>1
                THROW 51022,N'La venta no pudo marcarse como procesada.',1;

            UPDATE draft
            SET Status=N'Consumed',ConsumedAt=@ProcessedAt,
                DeletedAt=NULL,UpdatedAt=@ProcessedAt
            FROM dbo.SalesDrafts draft
            JOIN dbo.OnlineSalesCheckoutReceipts receipt
              ON receipt.SalesDraftId=draft.SalesDraftId
             AND receipt.BusinessId=draft.BusinessId
            WHERE receipt.DocumentId=@DocumentId
              AND receipt.BusinessId=@BusinessId
              AND receipt.Status=N'FiscalConflict'
              AND draft.Status=N'Deleted';

            UPDATE dbo.OnlineSalesCheckoutReceipts
            SET Status=N'Completed',CompletedAt=@ProcessedAt
            WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId
              AND Status=N'FiscalConflict';
            """;
        await using var command = new SqlCommand(sql, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@DocumentId", request.DocumentId);
        command.Parameters.AddWithValue("@BusinessId", request.BusinessId);
        command.Parameters.AddWithValue("@ProcessedAt", _timeProvider.GetUtcNow());
        await command.ExecuteNonQueryAsync(cancellationToken);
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
public sealed class SqlSalesReceiptDocumentHandler(
    SqlPosSaleDocumentHandler sales) : IConfirmedDocumentHandler
{
    public string DocumentType => PosSaleDocumentTypes.Receipt;

    public Task HandleAsync(ConfirmedDocument document, CancellationToken cancellationToken) =>
        sales.HandleAsync(document, cancellationToken);
}

