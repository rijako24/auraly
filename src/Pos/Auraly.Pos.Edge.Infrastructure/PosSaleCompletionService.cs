using System.Data;
using Auraly.Application.Sales;
using Auraly.BuildingBlocks.Domain.Documents;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.BuildingBlocks.Domain.Payments;
using Auraly.Contracts.Catalog;
using Auraly.Contracts.Authorization;
using Auraly.Contracts.Fiscal;
using Auraly.Contracts.Organization;
using Auraly.Contracts.Sales;
using Auraly.Commerce.Taxation.Contracts;
using Auraly.Commerce.Taxation.Application;
using Auraly.Commerce.Taxation.Domain;
using Auraly.Fiscal.Core;
using Microsoft.Data.Sqlite;

namespace Auraly.Pos.Edge.Infrastructure;

public sealed record PosReceiptLine(
    string ProductCode,
    string Description,
    decimal Quantity,
    decimal UnitPrice,
    decimal Discount,
    decimal Tax,
    decimal Total,
    string TaxCode = "01",
    decimal TaxRate = 0,
    string UnitCode = "EA");

public sealed record PosReceipt(
    Guid PrintJobId,
    DocumentId DocumentId,
    string DocumentNumber,
    string? FiscalNumber,
    DateTimeOffset IssuedAt,
    string CustomerIdentification,
    IReadOnlyCollection<PosReceiptLine> Lines,
    IReadOnlyCollection<OfflineSalePayment> Payments,
    decimal UntaxedAmount,
    decimal TaxAmount,
    decimal PayableAmount,
    string? Cufe,
    string? QrPayload,
    int PaperWidthMillimeters,
    string DocumentType = PosSaleDocumentTypes.Invoice,
    string? CompanyName = null,
    string? CompanyLogoSource = null,
    decimal WithholdingTotal = 0m,
    decimal NetPayableAmount = 0m,
    IReadOnlyList<WithholdingLineSnapshot>? Withholdings = null,
    string? CustomerName = null,
    string? BusinessName = null,
    string? WarehouseName = null,
    CreditSaleAcknowledgement? CreditAcknowledgement = null,
    SalesInvoicePrintDetails? InvoicePrintDetails = null,
    string? CustomerPhone = null,
    string? CustomerAddress = null,
    decimal PayableRoundingAmount = 0m,
    string? FiscalStatus = null,
    SalesReturnPrintDetails? SalesReturnPrintDetails = null);

public interface IPosReceiptPrinter
{
    Task PrintAsync(PosReceipt receipt, CancellationToken cancellationToken = default);
}

public sealed record CompletePosSaleCommand(
    UserId UserId,
    SalesExecutionContext Context,
    DateTimeOffset IssuedAt,
    string? SupplierTaxId,
    string CustomerIdentification,
    FiscalTechnicalKey? TechnicalKey,
    FiscalEnvironment? Environment,
    string? QrValidationUrl,
    IReadOnlyCollection<OfflineSalePayment> Payments,
    int PaperWidthMillimeters = 80,
    PosSaleUblSnapshotContract? UblSnapshot = null,
    string DocumentType = PosSaleDocumentTypes.Invoice,
    IReadOnlySet<string>? Permissions = null,
    PosSaleCreditTerms? Credit = null,
    string SoldByName = "Usuario",
    Guid? CostCenterId = null,
    IReadOnlyList<WithholdingAdjustmentRequest>? WithholdingAdjustments = null);

public sealed record PosSaleCreditTerms(
    Guid CustomerId,
    decimal Amount,
    DateTimeOffset DueDate,
    decimal? RemainingCredit = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? PaymentMethodId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? PaymentMethodVersion = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? PaymentMethodCode = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? PaymentMethodName = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? AccountId = null);

public sealed record CompletePosSaleResult(
    PosEdgeIssueResult IssuedSale,
    PosDraft NextDraft,
    PosDocumentNumberPreview NextDocumentNumber,
    PosFiscalNumberPreview? NextFiscalNumber,
    PosReceipt Receipt,
    bool PrintedDirectly,
    string? PrintError);

public sealed class PosDraftIssuanceStore(
    string connectionString,
    IAuralyIdGenerator idGenerator,
    TimeProvider timeProvider)
{
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA foreign_keys=ON;
            CREATE TABLE IF NOT EXISTS PosDraftDocuments(
              DraftId TEXT PRIMARY KEY,
              DocumentId TEXT NOT NULL UNIQUE,
              PrintJobId TEXT NOT NULL UNIQUE,
              CreatedAt TEXT NOT NULL,
              CompletedAt TEXT NULL,
              FOREIGN KEY(DraftId) REFERENCES PosDrafts(DraftId));
            """;
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<(DocumentId DocumentId, Guid PrintJobId)> GetOrCreateAsync(
        DraftId draftId,
        CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
        await using var read = connection.CreateCommand();
        read.Transaction = transaction;
        read.CommandText =
            "SELECT DocumentId,PrintJobId FROM PosDraftDocuments WHERE DraftId=@DraftId;";
        read.Parameters.AddWithValue("@DraftId", draftId.Value.ToString("D"));
        await using var reader = await read.ExecuteReaderAsync(ct);
        if (await reader.ReadAsync(ct))
        {
            var value = (
                new DocumentId(Guid.Parse(reader.GetString(0))),
                Guid.Parse(reader.GetString(1)));
            await reader.DisposeAsync();
            await transaction.CommitAsync(ct);
            return value;
        }
        await reader.DisposeAsync();
        var documentId = new DocumentId(idGenerator.NewId());
        var printJobId = idGenerator.NewId();
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = """
            INSERT INTO PosDraftDocuments(DraftId,DocumentId,PrintJobId,CreatedAt)
            VALUES(@DraftId,@DocumentId,@PrintJobId,@CreatedAt);
            """;
        insert.Parameters.AddWithValue("@DraftId", draftId.Value.ToString("D"));
        insert.Parameters.AddWithValue("@DocumentId", documentId.Value.ToString("D"));
        insert.Parameters.AddWithValue("@PrintJobId", printJobId.ToString("D"));
        insert.Parameters.AddWithValue("@CreatedAt", timeProvider.GetUtcNow().ToString("O"));
        await insert.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return (documentId, printJobId);
    }

    public async Task CompleteAsync(
        DraftId draftId,
        DocumentId documentId,
        CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE PosDrafts
            SET Status='Consumed',ConsumedAt=@Now,UpdatedAt=@Now
            WHERE DraftId=@DraftId AND Status='Active' AND IssuedAt IS NOT NULL;
            UPDATE PosDraftDocuments SET CompletedAt=@Now
            WHERE DraftId=@DraftId AND DocumentId=@DocumentId;
            INSERT INTO PosDraftAudit(AuditId,DraftId,Action,RelatedDraftId,OccurredAt)
            SELECT @AuditId,@DraftId,'Issued',@DocumentId,@Now
            WHERE changes()>0;
            """;
        command.Parameters.AddWithValue("@Now", timeProvider.GetUtcNow().ToString("O"));
        command.Parameters.AddWithValue("@DraftId", draftId.Value.ToString("D"));
        command.Parameters.AddWithValue("@DocumentId", documentId.Value.ToString("D"));
        command.Parameters.AddWithValue("@AuditId", idGenerator.NewId().ToString("D"));
        await command.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task MarkIssuedAsync(
        DraftId draftId,
        DocumentId documentId,
        CancellationToken ct = default)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE PosDrafts
            SET IssuedAt=COALESCE(IssuedAt,@Now),UpdatedAt=@Now
            WHERE DraftId=@DraftId AND Status='Active'
              AND EXISTS(
                SELECT 1 FROM PosDraftDocuments
                WHERE DraftId=@DraftId AND DocumentId=@DocumentId);
            """;
        command.Parameters.AddWithValue("@Now", timeProvider.GetUtcNow().ToString("O"));
        command.Parameters.AddWithValue("@DraftId", draftId.Value.ToString("D"));
        command.Parameters.AddWithValue("@DocumentId", documentId.Value.ToString("D"));
        var affected = await command.ExecuteNonQueryAsync(ct);
        if (affected != 1)
            throw new InvalidOperationException("No fue posible bloquear el borrador de la venta emitida.");
        await transaction.CommitAsync(ct);
    }
}

public sealed class PosSaleCompletionService(
    PosDraftStore drafts,
    PosDraftIssuanceStore issuance,
    PosEdgeSaleStore sales,
    IPosReceiptPrinter printer,
    TimeProvider? timeProvider = null,
    PosCatalogStore? catalog = null)
{
    public async Task<CompletePosSaleResult> CompleteAsync(
        DraftId draftId,
        CompletePosSaleCommand command,
        CancellationToken ct = default,
        Func<PosDraft, DocumentId, CancellationToken, Task>? prepareRecoveredOrder = null)
    {
        if (command.PaperWidthMillimeters is not (58 or 80))
            throw new ArgumentOutOfRangeException(nameof(command), "El ancho del recibo debe ser de 58 u 80 mm.");
        var draft = await drafts.GetAsync(draftId, ct)
            ?? throw new KeyNotFoundException("La venta activa no existe.");
        if (draft.Scope.UserId != command.UserId || draft.Scope.WorkSessionId != command.Context.WorkSessionId ||
            draft.Scope.DeviceId != command.Context.DeviceId || draft.Scope.BusinessId != command.Context.BusinessId ||
            draft.Scope.WarehouseId != command.Context.WarehouseId)
            throw new UnauthorizedAccessException("La venta activa pertenece a otra sesión de caja.");
        if (draft.OrderRecoveryClaimId.HasValue && prepareRecoveredOrder is null)
            throw new InvalidOperationException("La recuperación de este pedido requiere validación con Auraly.");
        if (command.Payments.Any(payment => !PortfolioPaymentMethods.IsSupported(payment.MethodCode)))
            throw new InvalidOperationException("Selecciona un medio de dinero válido. La cartera se registra mediante Crédito cliente.");
        if (draft.Status != PosDraftStatus.Active || draft.Lines.Count == 0)
            throw new InvalidOperationException("Sólo se puede finalizar una venta activa con productos.");
        if (draft.Lines.Any(line => SaleBelowCostPolicy.IsBelowCost(
                line.Quantity, line.Net, line.DocumentUnitCost)) &&
            command.Permissions?.Contains(CommercePermissionCodes.SalesBelowCost) != true)
            throw new UnauthorizedAccessException(
                "No tienes permiso para vender por debajo del costo.");
        var withholding = await CalculateWithholdingAsync(draft, command, ct);
        if ((command.Payments.Count == 0 && command.Credit is null) ||
            command.Payments.Sum(payment => payment.CollectedAmount) +
                (command.Credit?.Amount ?? 0m) !=
                    PosPaymentRoundingPolicy.RoundedTotal(withholding.NetAmount))
            throw new InvalidOperationException(
                "Los pagos reales y el saldo financiado deben ser iguales al total de la venta.");
        if (command.Payments.Any(payment => payment.TenderedAmount is { } tendered &&
                (payment.MethodCode != "Cash" || tendered < payment.CollectedAmount)) ||
            command.Payments.Count(payment => payment.RoundingAdjustment != 0m) > 1 ||
            command.Payments.Any(payment => payment.RoundingAdjustment is <= -50m or > 50m ||
                payment.CollectedAmount <= 0m) ||
            (command.Payments.Sum(payment => payment.RoundingAdjustment) is var adjustment &&
             command.Payments.Count > 0 &&
             adjustment != PosPaymentRoundingPolicy.Adjustment(withholding.NetAmount)))
            throw new InvalidOperationException(
                "El ajuste de pago o el efectivo recibido no corresponde al total de la venta.");
        var customer = draft.CustomerId is null || catalog is null
            ? null
            : await catalog.GetCustomerAsync(draft.CustomerId.Value, ct);
        var receiptCustomerSite = command.DocumentType == PosSaleDocumentTypes.Receipt
            ? customer?.Sites?.SingleOrDefault(site => site.PartySiteId == draft.CustomerPartySiteId)
            : null;
        if (command.Credit is not null &&
            (draft.CustomerId != command.Credit.CustomerId ||
             command.Credit.Amount <= 0))
            throw new InvalidOperationException(
                "El cliente o valor del crédito no coincide con la venta activa.");
        if (command.DocumentType == PosSaleDocumentTypes.Receipt && draft.CustomerId is not null)
        {
            if (customer?.RequiresElectronicInvoice == true)
                throw new InvalidOperationException(
                    "Este cliente esta configurado para recibir siempre factura electronica.");
        }

        var identity = await issuance.GetOrCreateAsync(draftId, ct);
        var lines = draft.Lines.Select(line =>
        {
            var fiscal = SaleLineMonetaryPolicy.FromClosedPublishedAmounts(
                line.Quantity, line.Net, line.Discount,
                line.PromotionDiscount, line.TaxRate);
            return new OfflineSaleLine(
                new PosCatalogProduct(
                    line.ProductId,
                    line.ProductCode,
                    line.Description,
                    [],
                    true,
                    false,
                    line.TaxCode,
                    line.TaxRate),
                line.Quantity,
                fiscal.UnitPrice,
                fiscal.DiscountAmount - fiscal.PromotionDiscountAmount,
                line.Tax,
                line.DocumentUnitCost,
                line.Net,
                line.Total,
                fiscal.PromotionDiscountAmount,
                line.AllowsDocumentCostOverride);
        }).ToArray();
        var issued = await sales.IssueAsync(
            new PosEdgeIssueCommand(
                command.UserId,
                identity.DocumentId,
                command.Context,
                command.IssuedAt,
                command.SupplierTaxId,
                command.CustomerIdentification,
                command.TechnicalKey,
                command.Environment,
                command.QrValidationUrl,
                lines,
                command.Payments,
                command.UblSnapshot,
                draft.CustomerId,
                draft.SourceOrderId,
                command.DocumentType,
                withholding,
                command.Credit is null ? null : new PosSaleCreditContract(
                    command.Credit.CustomerId,
                    command.Credit.Amount,
                    command.Credit.DueDate,
                    command.Credit.RemainingCredit,
                    command.SoldByName,
                    draft.CustomerPartySiteId,command.Credit.PaymentMethodId,command.Credit.PaymentMethodVersion,
                    command.Credit.PaymentMethodCode,command.Credit.PaymentMethodName,command.Credit.AccountId),
                customer?.Name,
                draft.CustomerPartySiteId, draft.Charges,
                CustomerAddress: receiptCustomerSite?.AddressLine,
                CustomerPhone: receiptCustomerSite?.Phone, SellerId:draft.SellerId, CostCenterId:command.CostCenterId,
                OrderRecoveryClaimId: draft.OrderRecoveryClaimId),
            ct,
            draft.SourceOrderId.HasValue && prepareRecoveredOrder is not null
                ? token => prepareRecoveredOrder(draft, identity.DocumentId, token) : null,
            recoveredDraftId: draftId);
        await issuance.MarkIssuedAsync(draftId, issued.DocumentId, ct);
        var immutable = issued.Upload;
        var payload = SalesInvoicePresentationMapper.From(immutable, null)
            .ToPosReceipt(identity.PrintJobId, command.PaperWidthMillimeters);

        // Issuance owns the sale lifecycle. Printing is a post-effect and must
        // never keep an already issued sale or its next draft in limbo.
        await issuance.CompleteAsync(draftId, issued.DocumentId, ct);
        var nextDraft = await drafts.GetOrCreateActiveAsync(draft.Scope, ct);
        var nextDocumentNumber = await sales.PreviewNextDocumentNumberAsync(
            command.Context.DeviceId ?? throw new InvalidOperationException("La venta local requiere identificar el dispositivo."),
            command.DocumentType,
            ct);
        var nextFiscalNumber = PosSaleDocumentTypes.IsFiscal(command.DocumentType)
            ? await sales.PreviewNextFiscalNumberAsync(
                command.Context.DeviceId ?? throw new InvalidOperationException("La venta local requiere identificar el dispositivo."),
                command.IssuedAt,
                ct)
            : null;
        return new CompletePosSaleResult(
            issued,
            nextDraft,
            nextDocumentNumber,
            nextFiscalNumber,
            payload,
            PrintedDirectly: false,
            PrintError: null);
    }
    public async Task ReprintAsync(
        DocumentId documentId,
        UserId userId,
        int paperWidthMillimeters,
        CancellationToken ct = default)
    {
        if (paperWidthMillimeters is not (58 or 80))
            throw new ArgumentOutOfRangeException(
                nameof(paperWidthMillimeters), "El ancho del recibo debe ser de 58 u 80 mm.");
        var immutable = await sales.GetIssuedUploadAsync(documentId, ct)
            ?? throw new KeyNotFoundException("La venta emitida no existe en este equipo.");
        var payload = SalesInvoicePresentationMapper.From(immutable, null)
            .ToPosReceipt(Guid.NewGuid(), paperWidthMillimeters);

        await printer.PrintAsync(payload, ct);
        await sales.RecordReprintAsync(
            documentId,
            userId,
            timeProvider?.GetUtcNow() ?? DateTimeOffset.UtcNow,
            ct);
    }

    public async Task<WithholdingCalculationSnapshot> PreviewSettlementAsync(
        DraftId draftId,
        CancellationToken ct = default)
    {
        var draft = await drafts.GetAsync(draftId, ct)
            ?? throw new KeyNotFoundException("La venta activa no existe.");
        return new(draft.PayableAmount, 0m, draft.PayableAmount, []);
    }

    private async Task<WithholdingCalculationSnapshot> CalculateWithholdingAsync(
        PosDraft draft, CompletePosSaleCommand command, CancellationToken ct)
    {
        if (command.WithholdingAdjustments is not { Count: > 0 })
            return new(draft.PayableAmount, 0m, draft.PayableAmount, []);
        if (command.Permissions?.Contains(TaxationPermissionCodes.ManageWithholdingRules) != true)
            throw new UnauthorizedAccessException("No tienes permiso para aplicar retenciones.");
        if (draft.CustomerId is null || catalog is null)
            throw new InvalidOperationException("Selecciona el cliente que practica la retención y verifica el catálogo.");
        var businessId = draft.Scope.BusinessId.Value;
        var rules = await catalog.GetSaleWithholdingsAsync(ct);
        var plan = new WithholdingCalculationPlan(businessId, rules.ToDictionary(rule => rule.RuleId,
            rule => WithholdingRule.Create(rule.RuleId, businessId, rule.Version, rule.Code, rule.Name,
                Enum.Parse<WithholdingKind>(rule.Kind), rule.JurisdictionCode, rule.Rate, rule.MinimumBase,
                true, null, rule.SaleAccountId)));
        try
        {
            var result = WithholdingService.Calculate(new WithholdingEngine(), plan, WithholdingDirection.Sale,
                draft.UntaxedAmount, draft.Lines.Where(line => line.TaxCode == "01").Sum(line => line.Tax),
                command.WithholdingAdjustments, command.UserId.Value);
            return result with { GrossAmount = draft.PayableAmount, NetAmount = draft.PayableAmount - result.WithholdingTotal };
        }
        catch (TaxationValidationException error) { throw new InvalidOperationException(error.Message, error); }
    }
}
