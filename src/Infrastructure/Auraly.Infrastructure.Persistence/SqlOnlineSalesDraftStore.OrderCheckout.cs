using System.Text.Json;
using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Auraly.Application.Sales;
using Auraly.BuildingBlocks.Domain.Documents;
using Auraly.Contracts.Fiscal;
using Auraly.Contracts.Sales;
using Auraly.Fiscal.Core;
using Microsoft.Data.SqlClient;
using PaymentTransactionStatus = Auraly.Platform.Domain.Enums.PaymentTransactionStatus;

namespace Auraly.Infrastructure.Persistence;

public sealed partial class SqlOnlineSalesDraftStore
{
    private sealed record CapturedCheckoutSource(
        Guid BusinessId, Guid WarehouseId, Guid WorkSessionId,
        Guid? CustomerId, Guid? CustomerPartySiteId,
        IReadOnlyList<OnlineSalesOrderCheckoutLine> Lines,
        IReadOnlyList<AppliedInvoiceCharge>? Charges,
        Guid? SourceOrderId, Guid? TableId, bool PaymentAlreadyConfirmed = false)
    {
        public static CapturedCheckoutSource FromOrder(
            OnlineSalesOrderCheckoutSource source) => new(
                source.BusinessId, source.WarehouseId, source.WorkSessionId,
                source.CustomerId, source.CustomerPartySiteId, source.Lines,
                source.Charges, source.OrderId, null, source.PaymentAlreadyConfirmed);

        public static CapturedCheckoutSource FromRestaurant(
            OnlineSalesRestaurantCheckoutSource source) => new(
                source.BusinessId, source.WarehouseId, source.WorkSessionId,
                source.CustomerId, source.CustomerPartySiteId, source.Lines,
                null, null, source.TableId);
    }

    public async Task<OnlineSalesFiscalKeyContext> ResolveOrderFiscalKeyContextAsync(
        OnlineSalesUserIdentity user,
        OnlineSalesOrderCheckoutSource source,
        CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT TOP(2) fiscalAuthorization.FiscalAuthorizationId,
                   fiscalAuthorization.AuthorizationNumber,
                   fiscalAuthorization.TechnicalKeyVersion,fiscalAuthorization.Environment,
                   orderRow.BusinessId
            FROM dbo.Orders orderRow
            JOIN dbo.Businesses business
              ON business.BusinessId=orderRow.BusinessId
             AND business.TenantId=@TenantId AND business.IsActive=1
            JOIN dbo.WorkSessions sessionRow
              ON sessionRow.WorkSessionId=@WorkSessionId
             AND sessionRow.BusinessId=orderRow.BusinessId
             AND sessionRow.UserId=@UserId AND sessionRow.TenantId=@TenantId
             AND sessionRow.Status=N'Open' AND sessionRow.Kind=N'Normal'
            JOIN dbo.FiscalSeries series
              ON series.BusinessId=orderRow.BusinessId AND series.DeviceId IS NULL
             AND series.EmitterKind=N'Server'
             AND series.DocumentType=@DocumentType AND series.IsActive=1
            JOIN dbo.FiscalAuthorizations fiscalAuthorization
              ON fiscalAuthorization.FiscalAuthorizationId=series.FiscalAuthorizationId
             AND fiscalAuthorization.BusinessId=orderRow.BusinessId
             AND fiscalAuthorization.IsActive=1
            WHERE orderRow.OrderId=@OrderId AND orderRow.BusinessId=@BusinessId
              AND CONVERT(date,@Now) BETWEEN fiscalAuthorization.ValidFrom AND fiscalAuthorization.ValidUntil
            ORDER BY series.SeriesId;
            """;
        command.Parameters.AddRange([
            P("@TenantId", user.TenantId), P("@UserId", user.UserId),
            P("@WorkSessionId", source.WorkSessionId), P("@OrderId", source.OrderId),
            P("@BusinessId", source.BusinessId),
            P("@DocumentType", PosSaleDocumentTypes.Invoice), P("@Now", time.GetUtcNow())
        ]);
        var rows = new List<OnlineSalesFiscalKeyContext>(2);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(new(new FiscalKeyReference(
                user.TenantId, reader.GetGuid(4), reader.GetGuid(0),
                reader.GetString(1), reader.GetString(2),
                (FiscalEnvironment)reader.GetByte(3))));
        if (rows.Count != 1)
            throw new OnlineSalesDraftValidationException(
                rows.Count == 0
                    ? "La sede no tiene una resolución fiscal activa y vigente."
                    : "La sede tiene más de una serie fiscal activa.");
        return rows[0];
    }

    public Task<PreparedOnlineOrderCheckout> PrepareOrderAsync(
        OnlineSalesUserIdentity user,
        OnlineSalesOrderCheckoutSource source,
        CompleteOnlineSalesDraftRequest request,
        string idempotencyKey,
        FiscalVerificationMaterial? fiscalMaterial,
        PreparedOnlineSaleSettlement settlement,
        CancellationToken cancellationToken) =>
        RetryOrderCheckoutDeadlockAsync(
            () => PrepareOrderAttemptAsync(user, source, request, idempotencyKey, fiscalMaterial,
                settlement, cancellationToken),
            cancellationToken);

    private static async Task<T> RetryOrderCheckoutDeadlockAsync<T>(
        Func<Task<T>> executeTransaction,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await executeTransaction();
            }
            catch (SqlException exception) when (exception.Number == 1205 && attempt < 4)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25 * attempt), cancellationToken);
            }
        }
    }

    private async Task<PreparedOnlineOrderCheckout> PrepareOrderAttemptAsync(
        OnlineSalesUserIdentity user,
        OnlineSalesOrderCheckoutSource source,
        CompleteOnlineSalesDraftRequest request,
        string idempotencyKey,
        FiscalVerificationMaterial? fiscalMaterial,
        PreparedOnlineSaleSettlement settlement,
        CancellationToken ct)
    {
        var requestHash = CapturedCheckoutHash(
            source.OperationId, source.OrderId, source.SnapshotVersion,
            source.Charges, request with { CostCenterId = null });
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable, ct);
        var replay = await ReadOrderCheckoutReceiptAsync(
            connection, transaction, user, source, idempotencyKey, requestHash, ct);
        if (replay is not null)
        {
            await transaction.CommitAsync(ct);
            return replay;
        }

        var (confirmedPayment, orderCenter) = await DemandCurrentOrderSourceAsync(connection, transaction, user, source, ct);
        request = request with { CostCenterId = orderCenter };
        var upload = await BuildCapturedSaleUploadAsync(
            connection, transaction, user, CapturedCheckoutSource.FromOrder(source),
            request, fiscalMaterial,
            settlement, ct);
        if(confirmedPayment is {} paid && (upload.Payments.Sum(payment=>payment.CollectedAmount)!=paid.AmountInCents/100m ||
            source.Lines.Any(line=>!string.Equals(line.CurrencyCode,paid.Currency,StringComparison.OrdinalIgnoreCase))))
            throw new OnlineSalesDraftValidationException("El pago confirmado no coincide con el importe y la moneda de esta factura. Revisa el cobro y los valores antes de emitirla.");
        var now = settlement.Context.OccurredAt;

        await ExecuteAsync(connection, transaction, """
            INSERT dbo.OnlineSalesCheckoutReceipts(
              OnlineSalesCheckoutReceiptId,BusinessId,SalesDraftId,NextSalesDraftId,
              SourceOrderId,OperationId,IdempotencyKey,RequestHash,DocumentId,
              PayloadJson,Status,CreatedAt)
            VALUES(
              @ReceiptId,@BusinessId,NULL,NULL,@OrderId,@OperationId,@Key,@Hash,
              @DocumentId,@Payload,N'Prepared',@Now);
            """, [
                P("@ReceiptId", ids.NewId()), P("@BusinessId", source.BusinessId),
                P("@OrderId", source.OrderId), P("@OperationId", source.OperationId),
                P("@Key", idempotencyKey), P("@Hash", requestHash),
                P("@DocumentId", upload.DocumentId),
                P("@Payload", PosSaleContractSerializer.Serialize(upload)), P("@Now", now)
            ], ct, acceptedCostCenterId: request.CostCenterId, tenantId: user.TenantId);
        await transaction.CommitAsync(ct);
        return new(upload, false);
    }

    private async Task<PosSaleUploadRequest> BuildCapturedSaleUploadAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        OnlineSalesUserIdentity user,
        CapturedCheckoutSource source,
        CompleteOnlineSalesDraftRequest request,
        FiscalVerificationMaterial? fiscalMaterial,
        PreparedOnlineSaleSettlement settlement,
        CancellationToken ct)
    {
        var lines = BuildOrderSaleLines(source.Lines);
        var untaxed = lines.Sum(line => line.UntaxedAmount) +
            (source.Charges?.Sum(charge => charge.InvoicedUntaxedAmount) ?? 0m);
        var taxAmount = lines.Sum(line => line.TaxAmount) +
            (source.Charges?.Sum(charge => charge.InvoicedTaxAmount) ?? 0m);
        var payable = lines.Sum(line => line.LineTotal) +
            (source.Charges?.Sum(charge => charge.InvoicedAmount) ?? 0m);
        if (settlement.Context.BusinessId != source.BusinessId ||
            settlement.Context.CustomerId != source.CustomerId ||
            settlement.Context.TaxExclusiveAmount != untaxed ||
            settlement.Context.VatAmount != taxAmount ||
            settlement.Withholding.GrossAmount != payable ||
            settlement.Withholding.NetAmount + settlement.Withholding.WithholdingTotal != payable)
            throw new OnlineSalesDraftConcurrencyException(
                "El pedido cambió mientras se calculaban sus valores de facturación.");
        var roundingAdjustment = source.TableId is not null
            ? request.Payments.Sum(payment => payment.RoundingAdjustment)
            : PosPaymentRoundingPolicy.Adjustment(settlement.Withholding.NetAmount);
        if (request.Payments.Sum(payment => payment.CollectedAmount) +
            (request.Credit?.Amount ?? 0m) !=
                settlement.Withholding.NetAmount + roundingAdjustment)
            throw new OnlineSalesDraftValidationException(
                "Los pagos reales y el saldo financiado deben ser iguales al total de la venta.");

        await SqlPaymentMethodResolver.ValidateOnlineSaleAsync(connection, transaction, user.TenantId,
            request.Payments, request.Credit, ct);
        var now = settlement.Context.OccurredAt;
        var creditValidation = await ValidateCreditAsync(
            connection, transaction, user.TenantId, source.BusinessId, source.CustomerId,
            source.CustomerPartySiteId, request.Credit, now, ct);
        var payments = request.Payments.Select((payment, index) =>
            new PosSalePaymentContract(
                index + 1, payment.MethodCode, payment.Amount,
                string.IsNullOrWhiteSpace(payment.Reference) ? null : payment.Reference.Trim(),
                string.IsNullOrWhiteSpace(payment.CardFranchiseCode) ? null : payment.CardFranchiseCode.Trim(),
                string.IsNullOrWhiteSpace(payment.ApprovalNumber) ? null : payment.ApprovalNumber.Trim(),
                payment.BankAccountId,
                string.IsNullOrWhiteSpace(payment.Notes) ? null : payment.Notes.Trim(),
                payment.TenderedAmount,
                payment.RoundingAdjustment,payment.PaymentMethodId,payment.PaymentMethodVersion,
                payment.PaymentMethodCode,payment.PaymentMethodName,payment.AccountId)).ToArray();
        if (!PosPaymentRoundingPolicy.IsValid(settlement.Withholding.NetAmount, payments,
                source.TableId is not null ? roundingAdjustment : null))
            throw new OnlineSalesDraftValidationException(
                "El ajuste al peso no corresponde al total original de la venta.");
        var taxes = PosSaleTaxSummary.Calculate(
            lines.Select(line => new PosSaleTaxContract(line.TaxCode, line.TaxAmount)),
            source.Charges);

        var documentId = ids.NewId();
        PosSaleUploadRequest upload;
        if (request.DocumentType == PosSaleDocumentTypes.Invoice)
        {
            if (fiscalMaterial is null)
                throw new OnlineSalesDraftValidationException(
                    "La factura electrónica requiere material fiscal activo.");
            var configuration = await ReadCheckoutConfigurationAsync(
                connection, transaction, source.BusinessId,
                PosSaleDocumentTypes.Invoice, PosSaleDocumentTypes.Invoice,
                now, ct);
            if (configuration.SupplierTaxId != fiscalMaterial.SupplierTaxId ||
                configuration.Environment != fiscalMaterial.Environment)
                throw new OnlineSalesDraftValidationException(
                    "La clave técnica no corresponde al emisor y ambiente de la resolución.");
            if (!await SqlDianDocumentQuota.TryReserveAsync(
                    connection, transaction, source.BusinessId, documentId,
                    "Invoice", now, ct))
                throw new PosSaleInvalidException(
                    "No hay cupo de documentos DIAN. Amplía el paquete antes de emitir la factura electrónica.");
            var documentConsecutive = await ConsumeDocumentNumberAsync(
                connection, transaction, configuration, now, ct);
            var fiscalConsecutive = await ConsumeFiscalNumberAsync(
                connection, transaction, configuration, now, ct);
            var documentNumber = AuralyDocumentNumberAssignment.Create(
                configuration.DocumentSeriesId, PosSaleDocumentTypes.Invoice,
                configuration.DocumentPrefix, configuration.SeriesCode,
                documentConsecutive, configuration.Padding);
            var fiscalNumber = $"{configuration.FiscalPrefix}{fiscalConsecutive}";
            var customer = await ReadCustomerPartyAsync(
                connection, transaction, source.BusinessId, source.CustomerId,
                source.CustomerPartySiteId, configuration, ct);
            var cufe = CufeCalculator.Calculate(new CufeInput(
                fiscalNumber, now, untaxed, payable + roundingAdjustment,
                configuration.SupplierTaxId, customer.Identification,
                fiscalMaterial.TechnicalKey, fiscalMaterial.Environment,
                taxes.Select(value => new FiscalTaxAmount(value.Code, value.Amount))),
                fiscalMaterial.QrValidationUrl);
            upload = new PosSaleUploadRequest(
                user.TenantId, source.BusinessId, source.WarehouseId, Guid.Empty,
                source.WorkSessionId, user.UserId, documentId,
                new PosSaleDocumentNumberContract(
                    documentNumber.SeriesId, documentNumber.DocumentType,
                    documentNumber.Prefix, documentNumber.SeriesCode,
                    documentNumber.Consecutive, documentNumber.Padding,
                    documentNumber.FullNumber),
                new PosSaleCommercialSnapshotContract(
                    PosSaleDocumentTypes.Invoice, now, customer.Identification,
                    taxes, untaxed, taxAmount, payable + roundingAdjustment,
                    settlement.Withholding, roundingAdjustment),
                new PosSaleFiscalSnapshotContract(
                    configuration.FiscalSeriesId, configuration.FiscalAuthorizationId,
                    configuration.AuthorizationNumber, PosSaleDocumentTypes.Invoice,
                    fiscalNumber, configuration.FiscalPrefix, fiscalConsecutive, now,
                    configuration.SupplierTaxId, customer.Identification,
                    (int)configuration.Environment, configuration.TechnicalKeyVersion,
                    taxes, untaxed, taxAmount, payable + roundingAdjustment,
                    cufe.Cufe, cufe.QrPayload, roundingAdjustment),
                lines, payments,
                new PosSaleUblSnapshotContract(
                    configuration.FiscalIssuerConfigurationId,
                    source.Lines.Select(line => line.CurrencyCode)
                        .Distinct(StringComparer.Ordinal).Single(),
                    "01", configuration.Supplier, customer,
                    new PosSaleUblAuthorizationContract(
                        configuration.AuthorizationNumber, configuration.ValidFrom,
                        configuration.ValidUntil, configuration.FiscalPrefix,
                        configuration.AuthorizationRangeStart,
                        configuration.AuthorizationRangeEnd),
                    configuration.SoftwareIdentificationCode,
                    source.Lines.Select((line, index) => new PosSaleUblLineContract(
                        index + 1, line.ProductCode, "999", line.UnitCode,
                        PosSaleFiscalMappings.TaxName(line.TaxCode), line.TaxRate)).ToArray(),
                    request.Credit is null ? "1" : "2",
                    payments.Length == 0 ? "ZZZ" :
                        PosSaleFiscalMappings.PaymentMeansCode(payments[0].MethodCode)
                        ?? throw new OnlineSalesDraftValidationException(
                            "El medio de pago no tiene equivalencia fiscal configurada."),
                    DateOnly.FromDateTime((creditValidation?.DueDate ?? now).Date),
                    payments.Select(payment => payment.Reference)
                        .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))),
                source.CustomerId, SaleSourceModes.Online,
                source.SourceOrderId,
                BuildOrderCredit(user, source, request, creditValidation),
                CustomerPartySiteId: source.CustomerPartySiteId,
                Charges: source.Charges is { Count: > 0 } ? source.Charges : null,
                TableId: source.TableId, CostCenterId:request.CostCenterId);
        }
        else
        {
            await DemandCustomerAllowsSalesReceiptAsync(
                connection, transaction, source.BusinessId, source.CustomerId, ct);
            var series = await ReadSalesReceiptSeriesAsync(
                connection, transaction, source.BusinessId, ct);
            var consecutive = await ConsumeSalesReceiptNumberAsync(
                connection, transaction, series, now, ct);
            var number = AuralyDocumentNumberAssignment.Create(
                series.SeriesId, PosSaleDocumentTypes.Receipt, series.Prefix,
                series.SeriesCode, consecutive, series.Padding);
            var customer = await ReadReceiptCustomerAsync(
                connection, transaction, source.BusinessId, source.CustomerId, source.CustomerPartySiteId, ct);
            upload = new PosSaleUploadRequest(
                user.TenantId, source.BusinessId, source.WarehouseId, Guid.Empty,
                source.WorkSessionId, user.UserId, documentId,
                new PosSaleDocumentNumberContract(
                    number.SeriesId, number.DocumentType, number.Prefix,
                    number.SeriesCode, number.Consecutive, number.Padding,
                    number.FullNumber),
                new PosSaleCommercialSnapshotContract(
                    PosSaleDocumentTypes.Receipt, now, customer.Identification,
                    taxes, untaxed, taxAmount, payable + roundingAdjustment,
                    settlement.Withholding, roundingAdjustment, CustomerName: customer.Name,
                    CustomerAddress: customer.Address, CustomerPhone: customer.Phone),
                null, lines, payments, null, source.CustomerId,
                SaleSourceModes.Online,
                source.SourceOrderId,
                BuildOrderCredit(user, source, request, creditValidation),
                CustomerPartySiteId: source.CustomerPartySiteId,
                Charges: source.Charges is { Count: > 0 } ? source.Charges : null,
                TableId: source.TableId, CostCenterId:request.CostCenterId);
        }

        if (upload.FiscalSnapshot is not null)
            DemandValidPreparedFiscalSnapshot(upload, fiscalMaterial!);

        return upload;
    }

    public Task MarkOrderResultAsync(
        OnlineSalesUserIdentity user,
        OnlineSalesOrderCheckoutSource source,
        Guid documentId,
        string status,
        CancellationToken cancellationToken)
    {
        if (status is not ("Completed" or "FiscalConflict"))
            throw new ArgumentOutOfRangeException(nameof(status));

        // Retry only the rolled-back finalization. The sale has already been received.
        return RetryOrderCheckoutDeadlockAsync(
            () => MarkOrderResultAttemptAsync(user, source, documentId, status, cancellationToken),
            cancellationToken);
    }

    private async Task<int> MarkOrderResultAttemptAsync(
        OnlineSalesUserIdentity user,
        OnlineSalesOrderCheckoutSource source,
        Guid documentId,
        string status,
        CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE receipt
            SET Status=@Status,
                CompletedAt=CASE WHEN @Status=N'Completed' THEN @Now ELSE NULL END
            FROM dbo.OnlineSalesCheckoutReceipts receipt
            JOIN dbo.OrderInvoiceBatchReceipts operation
              ON operation.OperationId=receipt.OperationId
            WHERE receipt.SourceOrderId=@OrderId AND receipt.OperationId=@OperationId
              AND receipt.DocumentId=@DocumentId AND receipt.BusinessId=@BusinessId
              AND operation.UserId=@UserId AND operation.BusinessId=@BusinessId
              AND receipt.Status IN(N'Prepared',@Status);
            IF @@ROWCOUNT=0
                THROW 51022,'La emisión del pedido no pertenece al usuario autenticado.',1;

            INSERT dbo.OrderInvoiceLinks(
              OrderInvoiceLinkId,BusinessId,OrderId,DocumentId,OperationId,CreatedAt)
            SELECT @LinkId,@BusinessId,@OrderId,@DocumentId,@OperationId,@Now
            WHERE @Status=N'Completed' AND NOT EXISTS(
              SELECT 1 FROM dbo.OrderInvoiceLinks WHERE OrderId=@OrderId);

            UPDATE dbo.OrderClaims SET ReleasedAt=COALESCE(ReleasedAt,@Now)
            WHERE OrderId=@OrderId AND BusinessId=@BusinessId AND ReleasedAt IS NULL;
            """;
        command.Parameters.AddRange([
            P("@Status", status), P("@Now", time.GetUtcNow()),
            P("@LinkId", ids.NewId()), P("@OrderId", source.OrderId),
            P("@OperationId", source.OperationId), P("@DocumentId", documentId),
            P("@BusinessId", source.BusinessId), P("@UserId", user.UserId)
        ]);
        var affected = await command.ExecuteNonQueryAsync(cancellationToken);
        if (affected == 0)
            throw new OnlineSalesDraftForbiddenException(
                "La emisión del pedido no pertenece al usuario autenticado.");
        await transaction.CommitAsync(cancellationToken);
        return affected;
    }

    public async Task AbandonUnissuedOrderAsync(
        OnlineSalesUserIdentity user,
        OnlineSalesOrderCheckoutSource source,
        Guid documentId,
        CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @Deleted TABLE(DocumentId uniqueidentifier);
            DELETE receipt
            OUTPUT deleted.DocumentId INTO @Deleted
            FROM dbo.OnlineSalesCheckoutReceipts receipt
            JOIN dbo.OrderInvoiceBatchReceipts operation
              ON operation.OperationId=receipt.OperationId
            WHERE receipt.BusinessId=@BusinessId AND receipt.SourceOrderId=@OrderId
              AND receipt.OperationId=@OperationId AND receipt.DocumentId=@DocumentId
              AND receipt.Status=N'Prepared' AND operation.UserId=@UserId
              AND NOT EXISTS(SELECT 1 FROM dbo.SalesDocuments document
                             WHERE document.DocumentId=receipt.DocumentId);

            IF EXISTS(SELECT 1 FROM @Deleted)
            BEGIN
                DECLARE @Released bit;
                EXEC dbo.TenantDianDocumentQuotaReserve
                  @BusinessId=@BusinessId,@DocumentId=@DocumentId,
                  @DocumentKind=N'Invoice',@Now=@Now,
                  @Reserved=@Released OUTPUT,@Release=1;
            END;
            """;
        command.Parameters.AddRange([
            P("@BusinessId", source.BusinessId), P("@OrderId", source.OrderId),
            P("@OperationId", source.OperationId), P("@DocumentId", documentId),
            P("@UserId", user.UserId), P("@Now", time.GetUtcNow())
        ]);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static PosSaleLineContract[] BuildOrderSaleLines(
        IReadOnlyList<OnlineSalesOrderCheckoutLine> source) =>
        OnlineSalesOrderCheckoutLineMapper.Normalize(source).Select((line, index) =>
        {
            var fiscal = Fiscalize(line);
            return new PosSaleLineContract(
                index + 1, line.ProductId, line.Description, line.TaxCode,
                line.Quantity, fiscal.UnitPrice, fiscal.Discount,
                line.Tax, line.Net, line.Total,
                line.TaxRate, line.DocumentUnitCost, fiscal.PromotionDiscount,
                line.AllowsDocumentCostOverride, line.ProductCode,
                source[index].AddedByUserId, source[index].AddedAt);
        }).ToArray();

    private static PosSaleCreditContract? BuildOrderCredit(
        OnlineSalesUserIdentity user,
        CapturedCheckoutSource source,
        CompleteOnlineSalesDraftRequest request,
        PosCreditValidationResult? validation) =>
        request.Credit is null || source.CustomerId is null
            ? null
            : new PosSaleCreditContract(
                source.CustomerId.Value, request.Credit.Amount,
                validation!.DueDate!.Value,
                validation.AvailableCredit is null ? null : Math.Max(
                    0m, validation.AvailableCredit.Value - request.Credit.Amount),
                user.UserName, source.CustomerPartySiteId,request.Credit.PaymentMethodId,request.Credit.PaymentMethodVersion,
                request.Credit.PaymentMethodCode,request.Credit.PaymentMethodName,request.Credit.AccountId);

    private static Guid ReadOrderCostCenter(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal)
            ? throw new OnlineSalesDraftValidationException("El pedido no tiene centro de costo. Revisa su asignación antes de facturar.")
            : reader.GetGuid(ordinal);

    private static async Task<((long AmountInCents,string Currency)? Payment, Guid CostCenterId)> DemandCurrentOrderSourceAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        OnlineSalesUserIdentity user,
        OnlineSalesOrderCheckoutSource source,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("@ConfirmedPaymentStatus",(int)PaymentTransactionStatus.Confirmed);
        command.CommandText = """
            SELECT orderRow.Status,orderRow.CustomerConfirmed,
                   COALESCE(orderRow.WarehouseId,TRY_CONVERT(uniqueidentifier,JSON_VALUE(orderRow.CustomAttributesJson,'$.WarehouseId'))),
                   orderRow.CustomerId,orderRow.PartySiteId,orderRow.RowVersion,
                   CASE WHEN link.OrderId IS NULL THEN 0 ELSE 1 END,
                   CONVERT(bit,CASE WHEN payment.Status=@ConfirmedPaymentStatus THEN 1 ELSE 0 END),payment.AmountInCents,payment.Currency,
                   CONVERT(bit,CASE WHEN orderRow.PaymentTransactionId IS NOT NULL AND payment.PaymentTransactionId IS NULL THEN 1 ELSE 0 END),orderRow.CostCenterId
            FROM dbo.Orders orderRow WITH(UPDLOCK,HOLDLOCK)
            JOIN dbo.Businesses business
              ON business.BusinessId=orderRow.BusinessId
             AND business.TenantId=@TenantId AND business.IsActive=1
            JOIN dbo.WorkSessions sessionRow
              ON sessionRow.WorkSessionId=@WorkSessionId
             AND sessionRow.BusinessId=orderRow.BusinessId
             AND sessionRow.UserId=@UserId AND sessionRow.TenantId=@TenantId
             AND sessionRow.Status=N'Open' AND sessionRow.Kind=N'Normal'
            LEFT JOIN dbo.OrderInvoiceLinks link ON link.OrderId=orderRow.OrderId
            LEFT JOIN dbo.PaymentTransactions payment ON payment.PaymentTransactionId=orderRow.PaymentTransactionId
              AND payment.BusinessId=orderRow.BusinessId
            WHERE orderRow.OrderId=@OrderId AND orderRow.BusinessId=@BusinessId;
            """;
        command.Parameters.AddRange([
            P("@TenantId", user.TenantId), P("@UserId", user.UserId),
            P("@WorkSessionId", source.WorkSessionId), P("@OrderId", source.OrderId),
            P("@BusinessId", source.BusinessId)
        ]);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new OnlineSalesDraftForbiddenException(
                "El pedido o la sesión de trabajo no pertenecen al usuario autenticado.");
        var status = reader.GetInt32(0);
        var storedWarehouse = reader.IsDBNull(2) ? (Guid?)null : reader.GetGuid(2);
        var storedCustomer = reader.IsDBNull(3) ? (Guid?)null : reader.GetGuid(3);
        var storedSite = reader.IsDBNull(4) ? (Guid?)null : reader.GetGuid(4);
        var version = (byte[])reader.GetValue(5);
        if (reader.GetBoolean(10))
            throw new OnlineSalesDraftConcurrencyException(
                "El pago vinculado al pedido no pertenece a esta sede o ya no está disponible.");
        if (!reader.GetBoolean(1) || status is not (2 or 4 or 5) ||
            reader.GetInt32(6) != 0 || storedWarehouse != source.WarehouseId ||
            storedCustomer != source.CustomerId || storedSite != source.CustomerPartySiteId ||
            reader.GetBoolean(7)!=source.PaymentAlreadyConfirmed)
            throw new OnlineSalesDraftConcurrencyException(
                "El pedido ya no está disponible o cambió antes de facturarse.");
        if (!version.AsSpan().SequenceEqual(source.SnapshotVersion))
            throw new OnlineSalesDraftConcurrencyException(
                "El pedido fue editado antes de facturarse. Actualiza la lista e inténtalo nuevamente.");
        return (source.PaymentAlreadyConfirmed ? (reader.GetInt64(8),reader.GetString(9)) : null, ReadOrderCostCenter(reader, 11));
    }

    private static async Task<PreparedOnlineOrderCheckout?> ReadOrderCheckoutReceiptAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        OnlineSalesUserIdentity user,
        OnlineSalesOrderCheckoutSource source,
        string idempotencyKey,
        string requestHash,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT receipt.IdempotencyKey,receipt.RequestHash,receipt.PayloadJson
            FROM dbo.OnlineSalesCheckoutReceipts receipt WITH(UPDLOCK,HOLDLOCK)
            JOIN dbo.OrderInvoiceBatchReceipts operation
              ON operation.OperationId=receipt.OperationId
            WHERE receipt.SourceOrderId=@OrderId AND receipt.BusinessId=@BusinessId
              AND operation.UserId=@UserId;
            """;
        command.Parameters.AddRange([
            P("@OrderId", source.OrderId), P("@BusinessId", source.BusinessId),
            P("@UserId", user.UserId)
        ]);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        if (!string.Equals(reader.GetString(0), idempotencyKey, StringComparison.Ordinal) ||
            !string.Equals(reader.GetString(1), requestHash, StringComparison.Ordinal))
            throw new OnlineSalesDraftConcurrencyException(
                "El pedido ya tiene una emisión preparada con otra solicitud.");
        return new(
            PosSaleContractSerializer.Deserialize(reader.GetString(2)), true);
    }

    private static string CapturedCheckoutHash(
        Guid operationId,
        Guid sourceId,
        byte[] snapshotVersion,
        IReadOnlyList<AppliedInvoiceCharge>? charges,
        CompleteOnlineSalesDraftRequest request)
    {
        var value = new StringBuilder()
            .Append(operationId.ToString("D")).Append('|')
            .Append(sourceId.ToString("D")).Append('|')
            .Append(Convert.ToHexString(snapshotVersion)).Append('|')
            .Append(request.DocumentType);
        if (request.CostCenterId is { } center) value.Append("|cost-center:").Append(center.ToString("D"));
        foreach (var payment in request.Payments)
            value.Append('|').Append(payment.MethodCode).Append(':')
                .Append(payment.Amount.ToString(CultureInfo.InvariantCulture)).Append(':')
                .Append(payment.RoundingAdjustment.ToString(CultureInfo.InvariantCulture)).Append(':')
                .Append(payment.Reference?.Trim()).Append(':')
                .Append(payment.BankAccountId?.ToString("D")).Append(':')
                .Append(payment.Notes?.Trim());
        if(request.Payments.Any(payment=>payment.PaymentMethodId.HasValue))
            value.Append("|forms:").Append(JsonSerializer.Serialize(request.Payments));
        if (request.Credit is not null)
            value.Append("|credit:")
                .Append(request.Credit.Amount.ToString(CultureInfo.InvariantCulture));
        if (request.Credit?.PaymentMethodId is not null)
            value.Append("|credit-form:").Append(JsonSerializer.Serialize(request.Credit));
        foreach (var charge in charges ?? [])
            value.Append("|charge:").Append(charge.AppliedChargeId.ToString("D")).Append(':')
                .Append(charge.ChargeId.ToString("D")).Append(':').Append(charge.Version).Append(':')
                .Append(charge.Amount.ToString(CultureInfo.InvariantCulture));
        return Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(value.ToString())));
    }
}
