using Auraly.Contracts.Purchasing;
using Auraly.Domain.Purchasing;
using Auraly.BuildingBlocks.Domain.RestaurantDemand;

namespace Auraly.Application.Purchasing;

public interface IPurchaseOrderStore
{
    Task<PurchaseOrderPage> ListAsync(PurchasingUserIdentity user, string? search, string? status,
        int page, int pageSize, CancellationToken cancellationToken);
    Task<PurchaseOrderDetail?> GetAsync(PurchasingUserIdentity user, Guid id, CancellationToken cancellationToken);
    Task<PurchaseOrderReceiptSource?> GetReceiptSourceAsync(PurchasingUserIdentity user, Guid id, CancellationToken cancellationToken);
    Task<PurchaseOrderDetail> SaveDraftAsync(PurchasingUserIdentity user, SavePurchaseOrderDraftRequest request,
        PurchaseOrderCalculation? calculation, CancellationToken cancellationToken);
    Task DeleteDraftAsync(PurchasingUserIdentity user, Guid id, string concurrencyToken,
        CancellationToken cancellationToken);
    Task<PurchaseOrderConfirmation> ConfirmAsync(PurchasingUserIdentity user, string idempotencyKey,
        ConfirmPurchaseOrderRequest request, PurchaseOrderCalculation calculation, CancellationToken cancellationToken);
    Task CloseAsync(PurchasingUserIdentity user, Guid id, ClosePurchaseOrderRequest request, CancellationToken cancellationToken);
    Task<PurchaseOrderSuggestionSnapshot> SuggestionInputsAsync(
        PurchasingUserIdentity user, PurchaseOrderSuggestionRequest request,
        CancellationToken cancellationToken);
}

public sealed record PurchaseOrderSuggestionSnapshot(
    IReadOnlyList<PurchaseOrderSuggestionInput> Inputs,
    IReadOnlyList<RestaurantDemandSale> Sales,
    IReadOnlyList<DateOnly> OpenDates,
    IReadOnlyList<RestaurantRecipeComponent> Recipes,
    IReadOnlyList<RestaurantDemandStock> Stocks);

public sealed record PurchaseOrderSuggestionInput(
    Guid ProductId, decimal Rotation30Days, decimal Rotation90Days,
    decimal DailyDemand90Days, decimal CurrentStock, decimal IncomingQuantity,
    string PresentationName, decimal UnitsPerPresentation, DateTimeOffset? RotationCalculatedAt, string BaseUnitName);

public sealed class PurchaseOrderService(IPurchaseOrderStore store, TimeProvider time)
{
    public Task<PurchaseOrderPage> ListAsync(PurchasingUserIdentity user, string? search,
        string? status, int page, int pageSize, CancellationToken cancellationToken = default)
    {
        Require(user, PurchasingPermissionCodes.ReadPurchaseOrders);
        ValidatePage(page, pageSize);
        if (status is not null && status is not (PurchaseOrderStatuses.Draft or PurchaseOrderStatuses.Open or
            PurchaseOrderStatuses.PartiallyReceived or PurchaseOrderStatuses.Received or
            PurchaseOrderStatuses.Closed or PurchaseOrderStatuses.Cancelled))
            throw new PurchasingValidationException("El estado de la orden de compra no es válido.");
        return store.ListAsync(user, Normalize(search, 160), status, page, pageSize, cancellationToken);
    }

    public Task<PurchaseOrderDetail?> GetAsync(PurchasingUserIdentity user, Guid id,
        CancellationToken cancellationToken = default)
    {
        Require(user, PurchasingPermissionCodes.ReadPurchaseOrders);
        if (id == Guid.Empty) throw new PurchasingValidationException("Se requiere una orden de compra válida.");
        return store.GetAsync(user, id, cancellationToken);
    }

    public Task<PurchaseOrderReceiptSource?> GetReceiptSourceAsync(PurchasingUserIdentity user, Guid id,
        CancellationToken cancellationToken = default)
    {
        Require(user, PurchasingPermissionCodes.ReadGoodsReceipts);
        Require(user, PurchasingPermissionCodes.ReadPurchaseOrders);
        if (id == Guid.Empty) throw new PurchasingValidationException("Se requiere una orden de compra válida.");
        return store.GetReceiptSourceAsync(user, id, cancellationToken);
    }

    public Task<PurchaseOrderDetail> SaveDraftAsync(PurchasingUserIdentity user,
        SavePurchaseOrderDraftRequest request, CancellationToken cancellationToken = default)
    {
        Require(user, PurchasingPermissionCodes.CreatePurchaseOrders);
        Scope(user, request.BusinessId);
        ValidateHeader(request.PurchaseOrderId, request.OrderedAt, request.ExpectedAt, request.CurrencyCode);
        var lines = Normalize(request.Lines);
        var calculation = lines.Length == 0 ? null : Calculate(lines);
        return store.SaveDraftAsync(user, request with
        {
            CurrencyCode = request.CurrencyCode.Trim().ToUpperInvariant(),
            Notes = Normalize(request.Notes, 1000), Lines = lines
        }, calculation, cancellationToken);
    }

    public Task<PurchaseOrderConfirmation> ConfirmAsync(PurchasingUserIdentity user, string idempotencyKey,
        ConfirmPurchaseOrderRequest request, CancellationToken cancellationToken = default)
    {
        if (request.AmendmentReason is null)
        {
            Require(user, PurchasingPermissionCodes.CreatePurchaseOrders);
            Require(user, PurchasingPermissionCodes.ConfirmPurchaseOrders);
        }
        else
        {
            Require(user, PurchasingPermissionCodes.EditConfirmedPurchaseOrders);
            if (string.IsNullOrWhiteSpace(request.DraftConcurrencyToken) ||
                string.IsNullOrWhiteSpace(request.AmendmentReason) || request.AmendmentReason.Trim().Length > 500)
                throw new PurchasingValidationException("Se requiere la versión de la orden y un motivo de hasta 500 caracteres.");
        }
        Scope(user, request.BusinessId);
        ValidateHeader(request.PurchaseOrderId, request.OrderedAt, request.ExpectedAt, request.CurrencyCode);
        if (request.WarehouseId == Guid.Empty || request.SupplierId == Guid.Empty)
            throw new PurchasingValidationException("Selecciona una bodega y un proveedor.");
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 160)
            throw new PurchasingValidationException("No se pudo identificar la operación. Vuelve a intentarlo con la misma solicitud.");
        var lines = Normalize(request.Lines);
        var calculation = Calculate(lines);
        return store.ConfirmAsync(user, idempotencyKey.Trim(), request with
        {
            CurrencyCode = request.CurrencyCode.Trim().ToUpperInvariant(),
            Notes = Normalize(request.Notes, 1000), Lines = lines, AmendmentReason = request.AmendmentReason?.Trim()
        }, calculation, cancellationToken);
    }

    public Task CloseAsync(PurchasingUserIdentity user, Guid id, ClosePurchaseOrderRequest request,
        CancellationToken cancellationToken = default)
    {
        Require(user, PurchasingPermissionCodes.ClosePurchaseOrders);
        if (id == Guid.Empty || string.IsNullOrWhiteSpace(request.Reason) ||
            string.IsNullOrWhiteSpace(request.ConcurrencyToken))
            throw new PurchasingValidationException("Se requiere una orden de compra, un motivo y una versión de edición válidos.");
        return store.CloseAsync(user, id, request with { Reason = Normalize(request.Reason, 500)! }, cancellationToken);
    }

    public Task DeleteDraftAsync(PurchasingUserIdentity user, Guid id, string concurrencyToken,
        CancellationToken cancellationToken = default)
    {
        Require(user, PurchasingPermissionCodes.CreatePurchaseOrders);
        if (id == Guid.Empty || string.IsNullOrWhiteSpace(concurrencyToken))
            throw new PurchasingValidationException("Se requiere un borrador de orden de compra y una versión de edición válidos.");
        return store.DeleteDraftAsync(user, id, concurrencyToken, cancellationToken);
    }

    public async Task<IReadOnlyList<PurchaseOrderSuggestion>> SuggestionsAsync(
        PurchasingUserIdentity user, PurchaseOrderSuggestionRequest request,
        CancellationToken cancellationToken = default)
    {
        Require(user, PurchasingPermissionCodes.CreatePurchaseOrders);
        Scope(user, request.BusinessId);
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        if (request.WarehouseId == Guid.Empty || request.SupplierId == Guid.Empty ||
            request.ProductIds.Count is < 1 or > 100 || request.ProductIds.Any(x => x == Guid.Empty) ||
            request.ProductIds.Distinct().Count() != request.ProductIds.Count ||
            request.TargetCoverageDays is < 1 or > 90 ||
            request.RestaurantWeekdayPlan && (request.StartDate is null ||
                request.StartDate < today.AddDays(-1) ||
                request.StartDate > today.AddDays(365)))
            throw new PurchasingValidationException("La solicitud de sugeridos de compra no es válida.");
        var snapshot = await store.SuggestionInputsAsync(user, request, cancellationToken);
        var planned = request.RestaurantWeekdayPlan
            ? RestaurantDemandPlanner.Forecast(request.StartDate!.Value,
                request.TargetCoverageDays, snapshot.OpenDates, snapshot.Sales,
                snapshot.Recipes, snapshot.Stocks,
                today < request.StartDate.Value ? today : request.StartDate.Value) : null;
        var comparable = request.RestaurantWeekdayPlan
            ? RestaurantDemandPlanner.ComparableDayCount(request.StartDate!.Value,
                request.TargetCoverageDays, snapshot.OpenDates,
                today < request.StartDate.Value ? today : request.StartDate.Value) : 0;
        return snapshot.Inputs.Select(input =>
        {
            if (planned is not null)
            {
                var demand = planned.GetValueOrDefault(input.ProductId);
                var uncovered = demand?.UncoveredQuantity ?? 0;
                var isProduced = snapshot.Recipes.Any(recipe => recipe.ProductId == input.ProductId);
                var packs = !isProduced && uncovered > 0
                    ? decimal.Ceiling(uncovered / input.UnitsPerPresentation) : 0;
                return new PurchaseOrderSuggestion(input.ProductId, request.TargetCoverageDays,
                    input.Rotation30Days, input.Rotation90Days, input.DailyDemand90Days,
                    demand?.GrossQuantity / request.TargetCoverageDays ?? 0,
                    input.CurrentStock, input.IncomingQuantity, input.PresentationName,
                    input.UnitsPerPresentation, packs * input.UnitsPerPresentation,
                    packs, input.RotationCalculatedAt, true, comparable,
                    isProduced ? uncovered : 0, isProduced, input.BaseUnitName);
            }
            var forecast = PurchaseOrderCalculator.ForecastDailyDemand(
                input.Rotation30Days, input.Rotation90Days);
            var suggested = PurchaseOrderCalculator.Suggest(forecast,
                input.CurrentStock, input.IncomingQuantity, input.UnitsPerPresentation,
                request.TargetCoverageDays);
            return new PurchaseOrderSuggestion(input.ProductId, request.TargetCoverageDays,
                input.Rotation30Days, input.Rotation90Days, input.DailyDemand90Days,
                forecast, input.CurrentStock, input.IncomingQuantity, input.PresentationName,
                input.UnitsPerPresentation, suggested.Quantity,
                suggested.PresentationQuantity, input.RotationCalculatedAt, BaseUnitName: input.BaseUnitName);
        }).ToArray();
    }

    private static PurchaseOrderLineRequest[] Normalize(IReadOnlyCollection<PurchaseOrderLineRequest> lines) =>
        lines.OrderBy(x => x.LineNumber).Select((line, index) => line with
        {
            LineNumber = index + 1, Description = line.Description.Trim(),
            TaxCode = line.TaxCode.Trim(), TaxTreatment = line.TaxTreatment.Trim(),
            PresentationName = string.IsNullOrWhiteSpace(line.PresentationName) ? "Unidad" : line.PresentationName.Trim()
        }).ToArray();

    private static PurchaseOrderCalculation Calculate(PurchaseOrderLineRequest[] lines)
    {
        try
        {
            return PurchaseOrderCalculator.Calculate(lines.Select(line =>
            {
                var convertedQuantity = line.PresentationQuantity * line.UnitsPerPresentation;
                if (line.PresentationQuantity <= 0 || line.UnitsPerPresentation <= 0 ||
                    decimal.Round(line.OrderedQuantity, 6, MidpointRounding.AwayFromZero) !=
                    decimal.Round(convertedQuantity, 6, MidpointRounding.AwayFromZero))
                    throw new ArgumentException("La cantidad ordenada debe corresponder a la presentación de compra.");

                // Preserve the quantity representation of requests that already reconcile exactly.
                var quantity = line.OrderedQuantity == convertedQuantity ? line.OrderedQuantity : convertedQuantity;
                return (line.LineId, line.LineNumber, line.ProductId, line.Description, quantity,
                    line.UnitCost, line.DiscountAmount, line.TaxCode, line.TaxRate, line.TaxTreatment);
            }));
        }
        catch (ArgumentException exception) { throw new PurchasingValidationException(exception.Message, exception); }
    }

    private static void ValidateHeader(Guid id, DateTimeOffset orderedAt, DateTimeOffset? expectedAt, string currency)
    {
        if (id == Guid.Empty || orderedAt == default) throw new PurchasingValidationException("Se requiere una orden de compra y su fecha.");
        if (expectedAt < orderedAt) throw new PurchasingValidationException("La fecha esperada no puede ser anterior a la fecha de la orden.");
        if (currency.Trim().Length != 3) throw new PurchasingValidationException("El código de la moneda debe tener tres caracteres.");
    }
    private static void Scope(PurchasingUserIdentity user, Guid businessId)
    { if (user.BusinessId != businessId) throw new PurchasingForbiddenException("La orden de compra pertenece a otra sede."); }
    private static void Require(PurchasingUserIdentity user, string permission)
    { if (!user.Permissions.Contains(permission)) throw new PurchasingForbiddenException($"No tienes permiso para realizar esta acción."); }
    private static void ValidatePage(int page, int size)
    { if (page < 1 || size is < 1 or > 100) throw new PurchasingValidationException("La página y la cantidad de registros no son válidas."); }
    private static string? Normalize(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var result = value.Trim();
        if (result.Length > max) throw new PurchasingValidationException($"El valor admite máximo {max} caracteres.");
        return result;
    }
}
