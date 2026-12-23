using Auraly.BuildingBlocks.Domain.Payments;
using Auraly.Contracts.Authorization;
using Auraly.Contracts.Fiscal;
using Auraly.Contracts.Sales;
using Auraly.Commerce.Taxation.Contracts;

namespace Auraly.Application.Sales;

public sealed record OnlineSalesFiscalKeyContext(FiscalKeyReference Reference);

public sealed record PreparedOnlineSalesCheckout(
    PosSaleUploadRequest Request,
    OnlineSalesDraft NextDraft,
    bool IsReplay);

public sealed record PreparedOnlineOrderCheckout(
    PosSaleUploadRequest Request,
    bool IsReplay);

public sealed record OnlineSalesOrderCheckoutLine(
    Guid LineId,
    Guid ProductId,
    string ProductCode,
    string Description,
    string UnitCode,
    string TaxCode,
    decimal TaxRate,
    decimal Quantity,
    decimal PublicUnitPrice,
    decimal DiscountAmount,
    decimal PublicLineTotal,
    decimal DocumentUnitCost,
    string CurrencyCode,
    string PriceSource,
    bool IsGenericProductSnapshot = false,
    Guid? AddedByUserId = null,
    DateTimeOffset? AddedAt = null,
    Guid? RecipeVersionId = null);

public sealed record OnlineSalesOrderCheckoutSource(
    Guid OperationId,
    Guid OrderId,
    Guid BusinessId,
    Guid WarehouseId,
    Guid WorkSessionId,
    Guid? CustomerId,
    Guid? CustomerPartySiteId,
    byte[] SnapshotVersion,
    IReadOnlyList<OnlineSalesOrderCheckoutLine> Lines,
    IReadOnlyList<AppliedInvoiceCharge>? Charges = null,
    Guid? TableId = null,
    bool PaymentAlreadyConfirmed = false);

public sealed record OnlineSalesRestaurantCheckoutSource(
    Guid AccountId,
    Guid BusinessId,
    Guid TableId,
    Guid WarehouseId,
    Guid WorkSessionId,
    long Version,
    IReadOnlyList<OnlineSalesOrderCheckoutLine> Lines,
    Guid? CustomerId = null, Guid? CustomerPartySiteId = null);

public static class OnlineSalesOrderCheckoutLineMapper
{
    public static OnlineSalesDraftLine[] Normalize(
        IReadOnlyList<OnlineSalesOrderCheckoutLine> source) =>
        source.Select(line =>
        {
            var unitPrice = decimal.Round(
                line.PublicUnitPrice / (1m + line.TaxRate / 100m),
                6, MidpointRounding.AwayFromZero);
            var net = decimal.Round(
                line.PublicLineTotal / (1m + line.TaxRate / 100m),
                2, MidpointRounding.ToEven);
            var promotion = string.Equals(
                line.PriceSource, "Promotion", StringComparison.OrdinalIgnoreCase);
            return new OnlineSalesDraftLine(
                line.LineId, line.ProductId, line.ProductCode, line.Description,
                line.UnitCode, line.TaxCode, line.TaxRate, line.Quantity,
                unitPrice, unitPrice, line.CurrencyCode, line.PriceSource,
                promotion ? 0m : line.DiscountAmount,
                line.DocumentUnitCost, line.IsGenericProductSnapshot, true,
                net, line.PublicLineTotal - net, line.PublicLineTotal,
                promotion ? line.DiscountAmount : 0m,
                line.PublicUnitPrice, line.PublicLineTotal);
        }).ToArray();
}

public sealed record CompleteOnlineOrderSaleResponse(
    OnlineSalesReceipt Receipt,
    bool IsReplay,
    PosSaleUploadRequest? ConfirmedSale = null);

public sealed record OnlineSaleSettlementContext(
    Guid BusinessId,
    Guid? CustomerId,
    decimal TaxExclusiveAmount,
    decimal VatAmount,
    DateTimeOffset OccurredAt,
    bool HasBelowCostLine = false,
    decimal? EligibleVat = null,
    Guid OperatorId = default,
    IReadOnlyList<WithholdingAdjustmentRequest>? Selections = null);

public sealed record PreparedOnlineSaleSettlement(
    OnlineSaleSettlementContext Context,
    WithholdingCalculationSnapshot Withholding);

public sealed record OnlineOrderCreditValidationIssue(
    Guid? CustomerId,
    string CustomerName,
    string? CustomerIdentification,
    decimal RequestedAmount,
    decimal? AvailableCredit,
    string Reason,
    int? OverdueInvoiceCount = null,
    int? MaximumOverdueInvoices = null);

public interface IOnlineSaleWithholdingCalculator
{
    Task<WithholdingCalculationSnapshot> CalculateAsync(
        Guid tenantId,
        OnlineSaleSettlementContext context,
        CancellationToken cancellationToken);
}

public interface IOnlineSalesCheckoutStore
{
    Task<OnlineSaleSettlementContext> ReadSettlementContextAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<OnlineOrderCreditValidationIssue>> ValidateOrderCreditBatchAsync(
        OnlineSalesUserIdentity user,
        Guid businessId,
        IReadOnlyDictionary<Guid, decimal> orderAmounts,
        CancellationToken cancellationToken);

    Task<OnlineSalesFiscalKeyContext> ResolveFiscalKeyContextAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        CancellationToken cancellationToken);

    Task<PreparedOnlineSalesCheckout> PrepareAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        CompleteOnlineSalesDraftRequest request,
        string idempotencyKey,
        FiscalVerificationMaterial? fiscalMaterial,
        PreparedOnlineSaleSettlement settlement,
        CancellationToken cancellationToken);

    Task<OnlineSalesFiscalKeyContext> ResolveOrderFiscalKeyContextAsync(
        OnlineSalesUserIdentity user,
        OnlineSalesOrderCheckoutSource source,
        CancellationToken cancellationToken);

    Task<PreparedOnlineOrderCheckout> PrepareOrderAsync(
        OnlineSalesUserIdentity user,
        OnlineSalesOrderCheckoutSource source,
        CompleteOnlineSalesDraftRequest request,
        string idempotencyKey,
        FiscalVerificationMaterial? fiscalMaterial,
        PreparedOnlineSaleSettlement settlement,
        CancellationToken cancellationToken);

    Task<OnlineSalesRestaurantCheckoutSource> ReadRestaurantSourceAsync(
        OnlineSalesUserIdentity user,
        Guid accountId,
        Guid workSessionId,
        CancellationToken cancellationToken);

    Task<PreparedOnlineOrderCheckout?> FindRestaurantReplayAsync(
        OnlineSalesUserIdentity user,
        Guid accountId,
        Guid workSessionId,
        CompleteOnlineSalesDraftRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken);

    Task<OnlineSalesFiscalKeyContext> ResolveRestaurantFiscalKeyContextAsync(
        OnlineSalesUserIdentity user,
        OnlineSalesRestaurantCheckoutSource source,
        CancellationToken cancellationToken);

    Task<PreparedOnlineOrderCheckout> PrepareRestaurantAsync(
        OnlineSalesUserIdentity user,
        OnlineSalesRestaurantCheckoutSource source,
        CompleteOnlineSalesDraftRequest request,
        string idempotencyKey,
        FiscalVerificationMaterial? fiscalMaterial,
        PreparedOnlineSaleSettlement settlement,
        decimal restaurantTipAmount,
        CancellationToken cancellationToken);

    Task AbandonUnissuedRestaurantAsync(
        OnlineSalesUserIdentity user,
        OnlineSalesRestaurantCheckoutSource source,
        Guid documentId,
        CancellationToken cancellationToken);

    Task MarkRestaurantResultAsync(
        OnlineSalesUserIdentity user,
        OnlineSalesRestaurantCheckoutSource source,
        Guid documentId,
        string status,
        CancellationToken cancellationToken);

    Task AbandonUnissuedOrderAsync(
        OnlineSalesUserIdentity user,
        OnlineSalesOrderCheckoutSource source,
        Guid documentId,
        CancellationToken cancellationToken);

    Task MarkResultAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        Guid documentId,
        string status,
        CancellationToken cancellationToken);

    Task MarkOrderResultAsync(
        OnlineSalesUserIdentity user,
        OnlineSalesOrderCheckoutSource source,
        Guid documentId,
        string status,
        CancellationToken cancellationToken);
}

public sealed class OnlineSalesCheckoutService(
    IOnlineSalesCheckoutStore checkouts,
    IRestaurantCollectionStore restaurantCollections,
    IFiscalTechnicalKeyProvider technicalKeys,
    ReceivePosSaleService receiver,
    IOnlineSaleWithholdingCalculator withholdings,
    TimeProvider time)
{
    // The service is request-scoped. A batch can issue several documents with
    // the same authorization, so resolve protected key material once per key
    // instead of performing a secret/database read for every document.
    private readonly Dictionary<FiscalKeyReference, FiscalVerificationMaterial?>
        _fiscalMaterialByReference = [];
    private readonly Dictionary<Guid, OnlineSalesFiscalKeyContext>
        _fiscalKeyContextByBusiness = [];


    public Task<IReadOnlyList<OnlineOrderCreditValidationIssue>> ValidateOrderCreditBatchAsync(
        OnlineSalesUserIdentity user,
        Guid businessId,
        IReadOnlyDictionary<Guid, decimal> orderAmounts,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        ArgumentNullException.ThrowIfNull(orderAmounts);
        if (businessId == Guid.Empty || orderAmounts.Count is < 1 or > 50 ||
            orderAmounts.Any(item => item.Key == Guid.Empty || item.Value < 0m))
            throw new OnlineSalesDraftValidationException(
                "Selecciona entre 1 y 50 pedidos válidos para validar el crédito.");
        return checkouts.ValidateOrderCreditBatchAsync(
            user, businessId, orderAmounts, cancellationToken);
    }

    public async Task<CompleteOnlineSalesDraftResponse> CompleteAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        CompleteOnlineSalesDraftRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        Validate(draftId, request, idempotencyKey);
        var settlement = await PrepareSettlementAsync(
            user, draftId, cancellationToken, request.WithholdingAdjustments);
        return await CompletePreparedAsync(
            user, draftId, request, idempotencyKey, settlement, cancellationToken);
    }

    public async Task<CompleteOnlineSalesDraftResponse> CompleteKnownDraftAsync(
        OnlineSalesUserIdentity user,
        OnlineSalesDraft draft,
        CompleteOnlineSalesDraftRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        ArgumentNullException.ThrowIfNull(draft);
        Validate(draft.DraftId, request, idempotencyKey);
        if (draft.UserId != user.UserId ||
            draft.Version != request.ExpectedVersion ||
            !string.Equals(draft.Status, "Active", StringComparison.Ordinal))
            throw new OnlineSalesDraftConcurrencyException(
                "El borrador preparado ya no coincide con la venta que se intenta completar.");
        var context = new OnlineSaleSettlementContext(
            draft.BusinessId,
            draft.CustomerId,
            draft.UntaxedAmount,
            draft.TaxAmount,
            draft.UpdatedAt,
            draft.Lines.Any(line => SaleBelowCostPolicy.IsBelowCost(
                line.Quantity, line.Net, line.DocumentUnitCost)),
            EligibleVat: draft.Lines.Where(line => line.TaxCode == "01").Sum(line => line.Tax));
        var withholding = await withholdings.CalculateAsync(
            user.TenantId, ForPayment(user, context, request.WithholdingAdjustments), cancellationToken);
        return await CompletePreparedAsync(
            user,
            draft.DraftId,
            request,
            idempotencyKey,
            new PreparedOnlineSaleSettlement(context, withholding),
            cancellationToken);
    }

    public async Task<CompleteOnlineOrderSaleResponse> CompleteOrderAsync(
        OnlineSalesUserIdentity user,
        OnlineSalesOrderCheckoutSource source,
        CompleteOnlineSalesDraftRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        ArgumentNullException.ThrowIfNull(source);
        ValidateOrderSource(source, request, idempotencyKey);
        var lines = OnlineSalesOrderCheckoutLineMapper.Normalize(source.Lines);
        var context = new OnlineSaleSettlementContext(
            source.BusinessId,
            source.CustomerId,
            lines.Sum(line => line.Net) + (source.Charges?.Sum(charge => charge.InvoicedUntaxedAmount) ?? 0m),
            lines.Sum(line => line.Tax) + (source.Charges?.Sum(charge => charge.InvoicedTaxAmount) ?? 0m),
            time.GetUtcNow(),
            lines.Any(line => SaleBelowCostPolicy.IsBelowCost(
                line.Quantity, line.Net, line.DocumentUnitCost)),
            EligibleVat: lines.Where(line => line.TaxCode == "01").Sum(line => line.Tax));
        var withholding = await withholdings.CalculateAsync(
            user.TenantId, ForPayment(user, context, request.WithholdingAdjustments), cancellationToken);
        var settlement = new PreparedOnlineSaleSettlement(context, withholding);
        if (context.HasBelowCostLine &&
            !user.Permissions.Contains(CommercePermissionCodes.SalesBelowCost))
            throw new OnlineSalesDraftForbiddenException(
                $"No tienes permiso para vender por debajo del costo.");

        FiscalVerificationMaterial? material = null;
        if (PosSaleDocumentTypes.IsFiscal(request.DocumentType))
        {
            var cacheKey = source.BusinessId;
            if (!_fiscalKeyContextByBusiness.TryGetValue(cacheKey, out var keyContext))
            {
                keyContext = await checkouts.ResolveOrderFiscalKeyContextAsync(
                    user, source, cancellationToken);
                _fiscalKeyContextByBusiness.Add(cacheKey, keyContext);
            }
            material = await ResolveFiscalMaterialAsync(
                keyContext.Reference, cancellationToken)
                ?? throw new OnlineSalesDraftValidationException(
                    "La clave técnica de la resolución fiscal activa no está disponible.");
        }

        var prepared = await checkouts.PrepareOrderAsync(
            user, source, request, idempotencyKey.Trim(), material,
            settlement, cancellationToken);
        PosSaleUploadResponse reception;
        try
        {
            reception = await receiver.ReceivePreparedOnlineAsync(
                user,
                $"online:{prepared.Request.DocumentId:N}",
                prepared.Request,
                prepared.IsReplay,
                cancellationToken);
        }
        catch
        {
            await checkouts.AbandonUnissuedOrderAsync(
                user, source, prepared.Request.DocumentId, CancellationToken.None);
            throw;
        }
        var status = reception.Status == PosSaleRemoteStatuses.FiscalIntegrityConflict
            ? "FiscalConflict"
            : "Completed";
        await checkouts.MarkOrderResultAsync(
            user, source, prepared.Request.DocumentId, status, cancellationToken);
        if (status == "FiscalConflict")
            throw new OnlineSalesDraftValidationException(
                "La factura no superó la validación fiscal interna y no fue enviada a la DIAN. " +
                "Consulta el documento fiscal antes de volver a facturar el pedido.");
        return new(
            SalesInvoicePresentationMapper.From(prepared.Request, reception.Status),
            prepared.IsReplay || reception.IsDuplicate,
            prepared.Request);
    }

    public async Task<CompleteOnlineOrderSaleResponse> CompleteRestaurantAsync(
        OnlineSalesUserIdentity user,
        Guid accountId,
        Guid workSessionId,
        CompleteOnlineSalesDraftRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        Validate(accountId, request, idempotencyKey);
        if (workSessionId == Guid.Empty)
            throw new OnlineSalesDraftValidationException(
                "Abre tu sesión de caja antes de facturar la mesa.");
        var prepared = await checkouts.FindRestaurantReplayAsync(
            user, accountId, workSessionId, request,
            idempotencyKey.Trim(), cancellationToken);
        OnlineSalesRestaurantCheckoutSource source;
        RestaurantCollectionSummary? collectedSummary = null;
        if (prepared is null)
        {
            source = await checkouts.ReadRestaurantSourceAsync(
                user, accountId, workSessionId, cancellationToken);
            if (source.Version != request.ExpectedVersion ||
                source.Lines.Count is < 1 or > 500 ||
                source.Lines.Any(line => line.AddedByUserId is null ||
                    line.AddedAt is null || line.ProductId == Guid.Empty ||
                    line.Quantity <= 0 || line.PublicLineTotal < 0))
                throw new OnlineSalesDraftConcurrencyException(
                    "La cuenta cambió o no tiene productos válidos para facturar.");
            var settlement = await PrepareRestaurantSettlementAsync(
                user, source, cancellationToken, request.WithholdingAdjustments);
            var collections = await restaurantCollections.GetAsync(
                new RestaurantAccountActor(user.UserId, user.TenantId,
                    source.BusinessId, user.Permissions), accountId,
                cancellationToken);
            collectedSummary = collections;
            if (collections.Collections.Count > 0)
            {
                if (collections.Collections.Any(item =>
                        item.WorkSessionId != workSessionId) ||
                    collections.CoveredQuantities.Count != source.Lines.Count ||
                    source.Lines.Any(line => collections.CoveredQuantities
                        .SingleOrDefault(item => item.AdditionId == line.LineId)
                        ?.Quantity != line.Quantity) ||
                    collections.Remaining != 0 ||
                    collections.Collected != settlement.Withholding.NetAmount)
                    throw new OnlineSalesDraftValidationException(
                        "La mesa aún tiene un saldo o cantidades sin cubrir. Revisa sus cobros.");
                var storedPayments = collections.Collections
                    .SelectMany(item => item.Payments).ToList();
                var cash = storedPayments.Where(item => item.MethodCode == "Cash")
                    .ToArray();
                if (cash.Length > 1)
                {
                    storedPayments.RemoveAll(item => item.MethodCode == "Cash");
                    storedPayments.InsertRange(0, cash.GroupBy(item => item.PaymentMethodId).Select(group =>
                        group.First() with {
                            Amount = group.Sum(item => item.Amount),
                            TenderedAmount = group.Sum(item => item.TenderedAmount ?? item.CollectedAmount),
                            RoundingAdjustment = group.Sum(item => item.RoundingAdjustment)
                        }));
                }
                if (storedPayments.Count > 10 ||
                    !request.Payments.SequenceEqual(storedPayments))
                    throw new OnlineSalesDraftValidationException(
                        "Los medios de pago cambiaron. Actualiza el cobro de la mesa.");
            }
            else if (!PosPaymentRoundingPolicy.IsValidAdjustment(settlement.Withholding.NetAmount,
                request.Payments.Select(payment => payment.RoundingAdjustment)))
                throw new OnlineSalesDraftValidationException(
                    "El ajuste al centenar no corresponde al cobro de la mesa.");
            if (settlement.Context.HasBelowCostLine &&
                !user.Permissions.Contains(CommercePermissionCodes.SalesBelowCost))
                throw new OnlineSalesDraftForbiddenException(
                    $"No tienes permiso para vender por debajo del costo.");
            FiscalVerificationMaterial? material = null;
            if (PosSaleDocumentTypes.IsFiscal(request.DocumentType))
            {
                var keyContext = await checkouts.ResolveRestaurantFiscalKeyContextAsync(
                    user, source, cancellationToken);
                material = await ResolveFiscalMaterialAsync(
                    keyContext.Reference, cancellationToken)
                    ?? throw new OnlineSalesDraftValidationException(
                        "La clave técnica de la resolución fiscal activa no está disponible.");
            }
            prepared = await checkouts.PrepareRestaurantAsync(
                user, source, request, idempotencyKey.Trim(), material,
                settlement, collectedSummary!.TipsCollected, cancellationToken);
        }
        else
        {
            source = new OnlineSalesRestaurantCheckoutSource(
                accountId, prepared.Request.BusinessId,
                prepared.Request.TableId ?? throw new InvalidDataException(
                    "El recibo de mesa perdió su origen."),
                prepared.Request.WarehouseId, workSessionId,
                request.ExpectedVersion, []);
        }
        PosSaleUploadResponse reception;
        try
        {
            reception = await receiver.ReceivePreparedOnlineAsync(
                user, $"online:{prepared.Request.DocumentId:N}",
                prepared.Request, prepared.IsReplay, cancellationToken);
        }
        catch
        {
            await checkouts.AbandonUnissuedRestaurantAsync(
                user, source, prepared.Request.DocumentId,
                CancellationToken.None);
            throw;
        }
        var status = reception.Status == PosSaleRemoteStatuses.FiscalIntegrityConflict
            ? "FiscalConflict" : "Completed";
        await checkouts.MarkRestaurantResultAsync(
            user, source, prepared.Request.DocumentId, status,
            cancellationToken);
        if (status == "FiscalConflict")
            throw new OnlineSalesDraftValidationException(
                "La factura no superó la validación fiscal interna y no fue enviada a la DIAN. " +
                "Consulta el documento fiscal antes de volver a facturar la mesa.");
        return new(
            SalesInvoicePresentationMapper.From(prepared.Request, reception.Status),
            prepared.IsReplay || reception.IsDuplicate);
    }

    public sealed record RestaurantSettlementPreview(decimal GrossAmount, decimal WithholdingTotal,
        decimal NetAmount, decimal Subtotal, decimal Vat);

    public async Task<RestaurantSettlementPreview> PreviewRestaurantSettlementAsync(
        OnlineSalesUserIdentity user, Guid accountId, Guid workSessionId,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        if (accountId == Guid.Empty || workSessionId == Guid.Empty)
            throw new OnlineSalesDraftValidationException(
                "La cuenta y la sesión de caja son obligatorias.");
        var source = await checkouts.ReadRestaurantSourceAsync(
            user, accountId, workSessionId, cancellationToken);
        if (source.Lines.Count == 0)
            throw new OnlineSalesDraftValidationException(
                "La cuenta no tiene productos para facturar.");
        var settlement = await PrepareRestaurantSettlementAsync(user, source, cancellationToken);
        return new(settlement.Withholding.GrossAmount, settlement.Withholding.WithholdingTotal,
            settlement.Withholding.NetAmount, settlement.Context.TaxExclusiveAmount, settlement.Context.EligibleVat ?? 0);
    }

    private async Task<PreparedOnlineSaleSettlement> PrepareRestaurantSettlementAsync(
        OnlineSalesUserIdentity user,
        OnlineSalesRestaurantCheckoutSource source,
        CancellationToken cancellationToken, IReadOnlyList<WithholdingAdjustmentRequest>? selections = null)
    {
        var lines = OnlineSalesOrderCheckoutLineMapper.Normalize(source.Lines);
        var context = new OnlineSaleSettlementContext(
            source.BusinessId, source.CustomerId,
            lines.Sum(line => line.Net),
            lines.Sum(line => line.Tax),
            time.GetUtcNow(),
            lines.Any(line => SaleBelowCostPolicy.IsBelowCost(
                line.Quantity, line.Net, line.DocumentUnitCost)),
            EligibleVat: lines.Where(line => line.TaxCode == "01").Sum(line => line.Tax));
        var withholding = await withholdings.CalculateAsync(
            user.TenantId, ForPayment(user, context, selections), cancellationToken);
        return new(context, withholding);
    }

    private async Task<CompleteOnlineSalesDraftResponse> CompletePreparedAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        CompleteOnlineSalesDraftRequest request,
        string idempotencyKey,
        PreparedOnlineSaleSettlement settlement,
        CancellationToken cancellationToken)
    {
        if (settlement.Context.HasBelowCostLine &&
            !user.Permissions.Contains(CommercePermissionCodes.SalesBelowCost))
            throw new OnlineSalesDraftForbiddenException(
                $"No tienes permiso para vender por debajo del costo.");
        FiscalVerificationMaterial? material = null;
        if (PosSaleDocumentTypes.IsFiscal(request.DocumentType))
        {
            var cacheKey = settlement.Context.BusinessId;
            if (!_fiscalKeyContextByBusiness.TryGetValue(cacheKey, out var keyContext))
            {
                keyContext = await checkouts.ResolveFiscalKeyContextAsync(
                    user, draftId, cancellationToken);
                _fiscalKeyContextByBusiness.Add(cacheKey, keyContext);
            }
            material = await ResolveFiscalMaterialAsync(
                keyContext.Reference, cancellationToken)
                ?? throw new OnlineSalesDraftValidationException(
                    "La clave técnica de la resolución fiscal activa no está disponible.");
        }
        var prepared = await checkouts.PrepareAsync(
            user, draftId, request, idempotencyKey.Trim(),
            material, settlement, cancellationToken);
        var reception = await receiver.ReceivePreparedOnlineAsync(
            user,
            $"online:{prepared.Request.DocumentId:N}",
            prepared.Request,
            prepared.IsReplay,
            cancellationToken);
        await checkouts.MarkResultAsync(
            user,
            draftId,
            prepared.Request.DocumentId,
            reception.Status == PosSaleRemoteStatuses.FiscalIntegrityConflict
                ? "FiscalConflict"
                : "Completed",
            cancellationToken);
        if (reception.Status == PosSaleRemoteStatuses.FiscalIntegrityConflict)
            throw new OnlineSalesDraftValidationException(
                "La factura no superó la validación fiscal interna y no fue enviada a la DIAN. " +
                "Consulta el documento fiscal antes de volver a facturar el pedido.");
        return new CompleteOnlineSalesDraftResponse(
            SalesInvoicePresentationMapper.From(prepared.Request, reception.Status),
            prepared.NextDraft,
            prepared.IsReplay || reception.IsDuplicate);
    }

    private async Task<FiscalVerificationMaterial?> ResolveFiscalMaterialAsync(
        FiscalKeyReference reference,
        CancellationToken cancellationToken)
    {
        if (_fiscalMaterialByReference.TryGetValue(reference, out var cached))
            return cached;
        var resolved = await technicalKeys.ResolveAsync(reference, cancellationToken);
        _fiscalMaterialByReference.Add(reference, resolved);
        return resolved;
    }

    public async Task<WithholdingCalculationSnapshot> PreviewSettlementAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        if (draftId == Guid.Empty)
            throw new OnlineSalesDraftValidationException("El borrador es obligatorio.");
        return (await PrepareSettlementAsync(user, draftId, cancellationToken))
            .Withholding;
    }

    private async Task<PreparedOnlineSaleSettlement> PrepareSettlementAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        CancellationToken cancellationToken, IReadOnlyList<WithholdingAdjustmentRequest>? selections = null)
    {
        var context = await checkouts.ReadSettlementContextAsync(
            user, draftId, cancellationToken);
        var withholding = await withholdings.CalculateAsync(
            user.TenantId, ForPayment(user, context, selections), cancellationToken);
        return new PreparedOnlineSaleSettlement(context, withholding);
    }

    private static OnlineSaleSettlementContext ForPayment(OnlineSalesUserIdentity user,
        OnlineSaleSettlementContext context, IReadOnlyList<WithholdingAdjustmentRequest>? selections)
    {
        if (selections is not { Count: > 0 }) return context;
        if (!user.Permissions.Contains(TaxationPermissionCodes.ManageWithholdingRules))
            throw new OnlineSalesDraftForbiddenException("No tienes permiso para aplicar retenciones.");
        if (context.CustomerId is null)
            throw new OnlineSalesDraftValidationException("Selecciona el cliente que practica la retención.");
        return context with { OperatorId = user.UserId, Selections = selections };
    }

    private static void DemandPermission(OnlineSalesUserIdentity user)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!user.Permissions.Contains(CommercePermissionCodes.SalesCreate))
            throw new OnlineSalesDraftForbiddenException(
                $"No tienes permiso para crear ventas.");
    }

    private static void Validate(
        Guid draftId,
        CompleteOnlineSalesDraftRequest request,
        string idempotencyKey)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!PosSaleDocumentTypes.IsSupported(request.DocumentType))
            throw new OnlineSalesDraftValidationException(
                "El tipo de documento de venta no es valido.");
        if (draftId == Guid.Empty || request.ExpectedVersion < 1)
            throw new OnlineSalesDraftValidationException(
                "Borrador y versión esperada son obligatorios.");
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 100)
            throw new OnlineSalesDraftValidationException(
                "Idempotency-Key es obligatorio y admite máximo 100 caracteres.");
        if (request.Payments.Count > 10 ||
            (request.Payments.Count == 0 && request.Credit is null))
            throw new OnlineSalesDraftValidationException(
                "La venta requiere pagos reales, saldo a crédito o ambos.");
        if (!PaymentMethodEvidence.IsValidSale(request.Payments.Select(payment => new PaymentMethodEvidence(
                payment.PaymentMethodId, payment.PaymentMethodVersion, payment.PaymentMethodCode,
                payment.PaymentMethodName, payment.AccountId)), request.Credit is { } credit ?
                new PaymentMethodEvidence(credit.PaymentMethodId,credit.PaymentMethodVersion,
                    credit.PaymentMethodCode,credit.PaymentMethodName,credit.AccountId) : null))
            throw new OnlineSalesDraftValidationException("La identidad de las formas de pago no es válida.");
        if (request.Payments.Any(payment =>
                !PortfolioPaymentMethods.IsSupported(payment.MethodCode) ||
                payment.Amount <= 0 ||
                payment.Amount + payment.RoundingAdjustment <= 0m ||
                payment.Reference?.Length > 160 ||
                payment.Notes?.Length > 500 ||
                payment.CardFranchiseCode?.Length > 64 ||
                payment.ApprovalNumber?.Length > 100 ||
                (payment.MethodCode is "Card" or "DebitCard" or "CreditCard") !=
                (!string.IsNullOrWhiteSpace(payment.CardFranchiseCode) && !string.IsNullOrWhiteSpace(payment.ApprovalNumber)) ||
                (payment.MethodCode == "Transfer" && string.IsNullOrWhiteSpace(payment.Reference)) ||
                (payment.MethodCode != "Transfer" && (payment.BankAccountId is not null || payment.Notes is not null))))
            throw new OnlineSalesDraftValidationException(
                "Uno de los medios de pago no es válido.");
        if (request.Payments.Any(payment => payment.TenderedAmount is { } tendered &&
                (payment.MethodCode != "Cash" || tendered < payment.Amount + payment.RoundingAdjustment)))
            throw new OnlineSalesDraftValidationException(
                "El efectivo recibido debe corresponder al pago en efectivo y no puede ser menor al valor aplicado.");
        if (request.Payments.Count(payment => payment.MethodCode == "Cash" && payment.PaymentMethodId is null) > 1)
            throw new OnlineSalesDraftValidationException(
                "La venta admite una sola línea de efectivo.");
        if (request.Credit is not null && request.Credit.Amount <= 0)
            throw new OnlineSalesDraftValidationException(
                "El valor del crédito no es válido.");

    }

    private static void ValidateOrderSource(
        OnlineSalesOrderCheckoutSource source,
        CompleteOnlineSalesDraftRequest request,
        string idempotencyKey)
    {
        Validate(source.OrderId, request, idempotencyKey);
        if (source.OperationId == Guid.Empty || source.OrderId == Guid.Empty ||
            source.BusinessId == Guid.Empty || source.WarehouseId == Guid.Empty ||
            source.WorkSessionId == Guid.Empty || source.SnapshotVersion.Length == 0 ||
            source.Lines.Count is < 1 or > 500 ||
            source.Lines.Any(line => line.LineId == Guid.Empty ||
                line.ProductId == Guid.Empty || line.Quantity <= 0 ||
                line.PublicUnitPrice < 0 || line.DiscountAmount < 0 ||
                line.PublicLineTotal < 0 || line.DocumentUnitCost < 0 ||
                line.TaxRate is < 0 or > 100) ||
            string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 100)
            throw new OnlineSalesDraftValidationException(
                "El pedido no contiene datos comerciales válidos para facturar.");
    }

}
