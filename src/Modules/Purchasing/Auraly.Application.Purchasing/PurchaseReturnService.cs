using Auraly.Application.DocumentProcessing;
using Auraly.Contracts.Purchasing;

namespace Auraly.Application.Purchasing;

public interface IPurchaseReturnStore
{
    Task<SupplierNotePage> ListNotesAsync(PurchasingUserIdentity user, SupplierNoteQuery query, CancellationToken token);
    Task<SupplierNoteDetail?> GetNoteAsync(PurchasingUserIdentity user, Guid id, CancellationToken token);
    Task<PurchaseReturnFormOptions> GetFormOptionsAsync(PurchasingUserIdentity user, CancellationToken token);
    Task<ReturnableGoodsReceiptPage> ListReturnableReceiptsAsync(
        PurchasingUserIdentity user, string? search, DateOnly? from, DateOnly? to,
        bool? withAvailableQuantity, int page, int pageSize,
        CancellationToken cancellationToken);
    Task<ReturnableGoodsReceipt?> GetReturnableReceiptAsync(
        PurchasingUserIdentity user, Guid goodsReceiptId,
        CancellationToken cancellationToken);
    Task<PurchaseReturnAcceptance> AcceptAsync(
        PurchasingUserIdentity user, string idempotencyKey,
        ConfirmPurchaseReturnRequest request, CancellationToken cancellationToken);
}

public sealed class PurchaseReturnService(
    IPurchaseReturnStore store,
    IDocumentProcessingSignalPublisher signalPublisher)
{
    public Task<SupplierNotePage> ListNotesAsync(PurchasingUserIdentity user, SupplierNoteQuery query, CancellationToken token)
    {
        Require(user, PurchasingPermissionCodes.ReadPurchaseReturns);
        if (query.Page < 1 || query.PageSize is < 1 or > 100)
            throw new PurchasingValidationException("La paginación no es válida.");
        if (query.SupplierId == Guid.Empty || query.From > query.To || query.To == DateOnly.MaxValue)
            throw new PurchasingValidationException("El proveedor o el rango de fechas no es válido.");
        if (query.SortBy is not ("documentNumber" or "supplierName" or "returnedAt" or "totalAmount") ||
            query.SortDirection is not ("asc" or "desc"))
            throw new PurchasingValidationException("El orden de las devoluciones no es válido.");
        return store.ListNotesAsync(user, query with { Search = Normalize(query.Search, 160) }, token);
    }

    public Task<SupplierNoteDetail?> GetNoteAsync(PurchasingUserIdentity user, Guid id, CancellationToken token)
    {
        Require(user, PurchasingPermissionCodes.ReadPurchaseReturns);
        return store.GetNoteAsync(user, id, token);
    }

    public Task<PurchaseReturnFormOptions> GetFormOptionsAsync(PurchasingUserIdentity user, CancellationToken token)
    {
        Require(user, PurchasingPermissionCodes.ReadPurchaseReturns);
        return store.GetFormOptionsAsync(user, token);
    }

    public Task<ReturnableGoodsReceiptPage> ListReturnableReceiptsAsync(
        PurchasingUserIdentity user, string? search, DateOnly? from, DateOnly? to,
        bool? withAvailableQuantity, int page, int pageSize,
        CancellationToken cancellationToken = default)
    {
        Require(user, PurchasingPermissionCodes.ReadPurchaseReturns);
        if (page < 1) throw new PurchasingValidationException("La página debe ser mayor que cero.");
        if (pageSize is < 1 or > 100)
            throw new PurchasingValidationException("La cantidad de registros por página debe estar entre 1 y 100.");
        return store.ListReturnableReceiptsAsync(
            user, Normalize(search, 160), from, to, withAvailableQuantity,
            page, pageSize, cancellationToken);
    }

    public Task<ReturnableGoodsReceipt?> GetReturnableReceiptAsync(
        PurchasingUserIdentity user, Guid goodsReceiptId,
        CancellationToken cancellationToken = default)
    {
        Require(user, PurchasingPermissionCodes.ReadPurchaseReturns);
        if (goodsReceiptId == Guid.Empty)
            throw new PurchasingValidationException("Se requiere una recepción de compra válida.");
        return store.GetReturnableReceiptAsync(user, goodsReceiptId, cancellationToken);
    }

    public async Task<PurchaseReturnAcceptance> ConfirmAsync(
        PurchasingUserIdentity user, string idempotencyKey,
        ConfirmPurchaseReturnRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(request);
        if (user.BusinessId != request.BusinessId)
            throw new PurchasingForbiddenException("La devolución de compra pertenece a otra sede.");
        Require(user, PurchasingPermissionCodes.CreatePurchaseReturns);
        Require(user, PurchasingPermissionCodes.ConfirmPurchaseReturns);
        if (request.ReturnId == Guid.Empty || request.ReplacesReturnId == Guid.Empty || request.ReplacesReturnId == request.ReturnId)
            throw new PurchasingValidationException("Se requiere una devolución válida.");
        if (request.ReplacesReturnId.HasValue)
            Require(user, PurchasingPermissionCodes.ReadPurchaseReturns);
        if (request.Lines is null)
            throw new PurchasingValidationException("Indica el detalle de la nota crédito.");
        if (request.Unlinked is { } unlinked)
        {
            if (request.OriginalGoodsReceiptId is not null || request.Discount is not null || request.Lines.Count != 0 ||
                unlinked.SupplierId == Guid.Empty || unlinked.PartySiteId == Guid.Empty || unlinked.WarehouseId == Guid.Empty ||
                unlinked.CostCenterId == Guid.Empty || unlinked.Lines is null || unlinked.Lines.Count is < 1 or > 200 ||
                unlinked.Lines.Any(line => line is null || line.ProductId == Guid.Empty || line.Quantity <= 0 || line.Quantity >= 1_000_000_000_000m ||
                    decimal.Round(line.Quantity, 6) != line.Quantity || line.UnitValue <= 0 || line.UnitValue >= 1_000_000_000_000m ||
                    decimal.Round(line.UnitValue, 6) != line.UnitValue) ||
                unlinked.Lines.Select(line => line.ProductId).Distinct().Count() != unlinked.Lines.Count)
                throw new PurchasingValidationException("Indica proveedor, sede, bodega, centro de costo y productos únicos con cantidades y valores positivos.");
        }
        else if (request.Discount is { } discount)
        {
            if (request.OriginalGoodsReceiptId.HasValue || request.Lines.Count != 0 ||
                discount.SupplierId == Guid.Empty || discount.PartySiteId == Guid.Empty ||
                discount.AccountId == Guid.Empty || discount.CostCenterId == Guid.Empty || discount.PayableId == Guid.Empty ||
                discount.Amount <= 0 || discount.Amount >= 1_000_000_000_000_000m ||
                decimal.Round(discount.Amount, 4) != discount.Amount)
                throw new PurchasingValidationException("El descuento por valor requiere proveedor, sede, cuenta, centro y valor positivo sin recepción ni productos.");
        }
        else if (request.OriginalGoodsReceiptId is null || request.OriginalGoodsReceiptId == Guid.Empty)
            throw new PurchasingValidationException("Selecciona la recepción de compra original.");
        if (request.ReturnedAt == default)
            throw new PurchasingValidationException("Indica la fecha de devolución.");
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 160)
            throw new PurchasingValidationException("No se pudo identificar la operación. Vuelve a intentarlo con la misma solicitud.");
        if (string.IsNullOrWhiteSpace(request.ReasonCode) || request.ReasonCode.Trim().Length > 32)
            throw new PurchasingValidationException("Selecciona un motivo.");
        if (request.Discount is null && request.Unlinked is null && request.Lines.Count is (< 1 or > 200))
            throw new PurchasingValidationException("La devolución debe contener entre 1 y 200 líneas.");
        if (request.Lines.Any(line => line.OriginalLineNumber <= 0 || line.Quantity <= 0))
            throw new PurchasingValidationException("Cada línea de devolución requiere una línea original y una cantidad válidas.");
        if (request.Lines.Select(line => line.OriginalLineNumber).Distinct().Count() != request.Lines.Count)
            throw new PurchasingValidationException("Una línea de la recepción original no puede repetirse.");

        var normalized = request with { Notes = Normalize(request.Notes, 1000) };
        var acceptance = await store.AcceptAsync(
            user, idempotencyKey.Trim(), normalized, cancellationToken);
        if (acceptance.Status != "Processed")
            await signalPublisher.PublishAsync(new DocumentProcessingSignal(
                acceptance.MovementId, request.BusinessId, request.ReturnId,
                PurchasingDocumentTypes.PurchaseReturn), cancellationToken);
        return acceptance;
    }

    private static string? Normalize(string? value, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = value.Trim();
        if (normalized.Length > maximumLength)
            throw new PurchasingValidationException($"El valor admite máximo {maximumLength} caracteres.");
        return normalized;
    }

    private static void Require(PurchasingUserIdentity user, string permission)
    {
        if (!user.Permissions.Contains(permission))
            throw new PurchasingForbiddenException($"No tienes permiso para realizar esta acción.");
    }
}
