using Auraly.Contracts.Authorization;
using Auraly.Contracts.Sales;

namespace Auraly.Application.Sales;

public sealed record OnlineSalesUserIdentity(
    Guid UserId,
    Guid TenantId,
    IReadOnlySet<string> Permissions,
    string UserName = "Usuario",
    Guid? DeviceId = null,
    Guid? SelectedBusinessId = null);

public interface IOnlineSalesDraftStore
{
    Task<OnlineSalesDraft> SaveChargeAsync(OnlineSalesUserIdentity user, Guid draftId,
        InvoiceChargeDraftRequest request, string idempotencyKey, CancellationToken ct);
    Task<OnlineSalesDraft> RemoveChargeAsync(OnlineSalesUserIdentity user, Guid draftId,
        Guid appliedChargeId, long expectedVersion, string idempotencyKey, CancellationToken ct);
    Task<OnlineSalesDraft> GetOrCreateActiveAsync(
        OnlineSalesUserIdentity user,
        OnlineSalesDraftContext context,
        CancellationToken cancellationToken);

    Task<OnlineSalesDraft> AddProductAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        string selector,
        decimal quantity,
        long expectedVersion,
        string idempotencyKey,
        CancellationToken cancellationToken);

    Task<OnlineSalesDraft> ChangeQuantityAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        Guid lineId,
        decimal quantity,
        long expectedVersion,
        string idempotencyKey,
        CancellationToken cancellationToken);

    Task<OnlineSalesDraft> SetDiscountAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        Guid lineId,
        decimal discount,
        long expectedVersion,
        string idempotencyKey,
        CancellationToken cancellationToken);

    Task<OnlineSalesDraft> RemoveLineAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        Guid lineId,
        long expectedVersion,
        string idempotencyKey,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<RestaurantPriceChannelOption>> PriceChannelsAsync(OnlineSalesUserIdentity user,
        Guid draftId, string? search, int skip, int take, CancellationToken ct);
    Task<OnlineSalesDraft> SelectPriceChannelAsync(OnlineSalesUserIdentity user, Guid draftId,
        SelectSalesPriceChannelRequest request, string idempotencyKey, CancellationToken ct);
    Task<OnlineSalesDraft> SetObservationAsync(OnlineSalesUserIdentity user, Guid draftId,
        SetOrderObservationRequest request, string idempotencyKey, CancellationToken ct);

    Task<OnlineSalesDraft> SelectSellerAsync(OnlineSalesUserIdentity user, Guid draftId,
        Guid? sellerId, long expectedVersion, string idempotencyKey, CancellationToken cancellationToken);

    Task<OnlineSalesCustomerSelection> SelectCustomerAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        Guid? customerId,
        Guid? partySiteId,
        long expectedVersion,
        string idempotencyKey,
        CancellationToken cancellationToken);

    Task<OnlineSalesProductPage> SearchProductsAsync(
        OnlineSalesUserIdentity user,
        SearchOnlineSalesRequest request,
        CancellationToken cancellationToken);

    Task<OnlineSalesCustomerPage> SearchCustomersAsync(
        OnlineSalesUserIdentity user,
        SearchOnlineSalesRequest request,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<OnlineSalesDraft>> ListTemporariesAsync(
        OnlineSalesUserIdentity user,
        SearchOnlineSalesRequest request,
        CancellationToken cancellationToken);

    Task<OnlineSalesDraft> PauseAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        PauseOnlineSalesDraftRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken);

    Task<OnlineSalesDraft> RecoverTemporaryAsync(
        OnlineSalesUserIdentity user,
        Guid temporaryDraftId,
        RecoverOnlineSalesDraftRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken);

    Task<OnlineSalesDraft> UpdateLinesAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        IReadOnlyList<UpdateSalesDraftLineRequest> lines,
        bool includesProratedDiscount,
        long expectedVersion,
        string idempotencyKey,
        CancellationToken cancellationToken);

    Task<OnlineSalesInventoryValidation> ValidateInventoryAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        CancellationToken cancellationToken);

    Task<OnlineSalesDraft> RemoveTemporaryAsync(
        OnlineSalesUserIdentity user,
        Guid temporaryDraftId,
        RemoveOnlineSalesTemporaryRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken);

    Task<OnlineSalesDraft> ResetAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        long expectedVersion,
        bool cancelSourceOrder,
        string idempotencyKey,
        CancellationToken cancellationToken);

    Task<OnlineSalesDraft> DiscardUnpricedGenericLineAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        Guid lineId,
        long expectedVersion,
        string idempotencyKey,
        CancellationToken cancellationToken);

    Task<OnlineSalesDraft> ResetAfterOrderAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        Guid orderId,
        long expectedVersion,
        string idempotencyKey,
        CancellationToken cancellationToken);
}

public sealed class OnlineSalesDraftForbiddenException(string message) : Exception(message);
public sealed class OnlineSalesDraftValidationException(string message) : Exception(message);
public sealed class OnlineSalesDraftConcurrencyException(string message) : Exception(message);
public sealed class OnlineSalesDraftIdempotencyException(string message) : Exception(message);

public sealed class OnlineSalesDraftService(
    IOnlineSalesDraftStore drafts)
{
    public async Task<OnlineSalesDraft> OpenAsync(
        OnlineSalesUserIdentity user,
        OpenOnlineSalesDraftRequest request,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        if (request.Context.BusinessId == Guid.Empty ||
            request.Context.WarehouseId == Guid.Empty ||
            request.Context.WorkSessionId == Guid.Empty)
            throw new OnlineSalesDraftValidationException(
                "Negocio, bodega y sesión de trabajo son obligatorios.");
        return await drafts.GetOrCreateActiveAsync(
            user, request.Context, cancellationToken);
    }

    public async Task<OnlineSalesInventoryValidation> ValidateInventoryAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        if (draftId == Guid.Empty)
            throw new OnlineSalesDraftValidationException("La venta es obligatoria.");
        return await drafts.ValidateInventoryAsync(user, draftId, cancellationToken);
    }

    public async Task<OnlineSalesDraft> AddProductAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        AddOnlineSalesDraftItemRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        ValidateMutation(draftId, request.ExpectedVersion, idempotencyKey);
        var selector = request.Selector?.Trim();
        if (request.Quantity <= 0 || string.IsNullOrWhiteSpace(selector) ||
            selector.Length > 160)
            throw new OnlineSalesDraftValidationException(
                "Selector de producto y cantidad positiva son obligatorios.");
        return await drafts.AddProductAsync(
            user, draftId, selector, request.Quantity,
            request.ExpectedVersion, idempotencyKey, cancellationToken);
    }

    public async Task<OnlineSalesDraft> ChangeQuantityAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        Guid lineId,
        ChangeOnlineSalesDraftQuantityRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        ValidateMutation(draftId, request.ExpectedVersion, idempotencyKey);
        if (lineId == Guid.Empty || request.Quantity <= 0)
            throw new OnlineSalesDraftValidationException(
                "Línea y cantidad positiva son obligatorias.");
        return await drafts.ChangeQuantityAsync(
            user, draftId, lineId, request.Quantity,
            request.ExpectedVersion, idempotencyKey, cancellationToken);
    }

    public async Task<OnlineSalesDraft> SetDiscountAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        Guid lineId,
        SetOnlineSalesDraftDiscountRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        ValidateMutation(draftId, request.ExpectedVersion, idempotencyKey);
        if (lineId == Guid.Empty || request.Discount < 0)
            throw new OnlineSalesDraftValidationException(
                "Línea y descuento no negativo son obligatorios.");
        return await drafts.SetDiscountAsync(
            user, draftId, lineId, request.Discount,
            request.ExpectedVersion, idempotencyKey, cancellationToken);
    }

    public async Task<OnlineSalesDraft> UpdateLinesAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        UpdateOnlineSalesDraftLinesRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        ValidateMutation(draftId, request.ExpectedVersion, idempotencyKey);
        if (request.Lines.Count == 0 ||
            request.Lines.Select(line => line.LineId).Distinct().Count() != request.Lines.Count ||
            request.Lines.Any(line =>
                line.LineId == Guid.Empty ||
                string.IsNullOrWhiteSpace(line.Description) ||
                line.Description.Trim().Length > 250 ||
                line.PublicUnitPrice < 0 ||
                line.Discount < 0 ||
                line.DocumentUnitCost < 0))
            throw new OnlineSalesDraftValidationException(
                "Cada línea debe tener un identificador único, una descripción y valores no negativos.");
        return await drafts.UpdateLinesAsync(
            user, draftId, request.Lines, request.IncludesProratedDiscount,
            request.ExpectedVersion,
            idempotencyKey, cancellationToken);
    }

    public async Task<OnlineSalesDraft> RemoveLineAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        Guid lineId,
        RemoveOnlineSalesDraftLineRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        ValidateMutation(draftId, request.ExpectedVersion, idempotencyKey);
        if (lineId == Guid.Empty)
            throw new OnlineSalesDraftValidationException(
                "La línea es obligatoria.");
        return await drafts.RemoveLineAsync(
            user, draftId, lineId, request.ExpectedVersion,
            idempotencyKey, cancellationToken);
    }

    public Task<IReadOnlyList<RestaurantPriceChannelOption>> PriceChannelsAsync(OnlineSalesUserIdentity user,
        Guid draftId, string? search, int skip, int take, CancellationToken ct)
    {
        DemandPermission(user);
        DemandPermission(user, CommercePermissionCodes.SalesSelectPriceChannel);
        if (draftId == Guid.Empty || skip < 0 || take is < 1 or > 51 || search?.Length > 120)
            throw new OnlineSalesDraftValidationException("La consulta de canales no es válida.");
        return drafts.PriceChannelsAsync(user, draftId, search?.Trim(), skip, take, ct);
    }

    public Task<OnlineSalesDraft> SelectPriceChannelAsync(OnlineSalesUserIdentity user, Guid draftId,
        SelectSalesPriceChannelRequest request, string idempotencyKey, CancellationToken ct)
    {
        DemandPermission(user);
        DemandPermission(user, CommercePermissionCodes.SalesSelectPriceChannel);
        ValidateMutation(draftId, request.ExpectedVersion, idempotencyKey);
        if (request.PriceChannelId == Guid.Empty)
            throw new OnlineSalesDraftValidationException("El canal de precios no es válido.");
        return drafts.SelectPriceChannelAsync(user, draftId, request, idempotencyKey.Trim(), ct);
    }

    public Task<OnlineSalesDraft> SetObservationAsync(OnlineSalesUserIdentity user, Guid draftId,
        SetOrderObservationRequest request, string idempotencyKey, CancellationToken ct)
    {
        DemandPermission(user);
        ValidateMutation(draftId, request.ExpectedVersion, idempotencyKey);
        if (request.Observation?.Length > 1000)
            throw new OnlineSalesDraftValidationException("La observación admite hasta 1000 caracteres.");
        return drafts.SetObservationAsync(user, draftId, request, idempotencyKey.Trim(), ct);
    }

    public Task<OnlineSalesDraft> SelectSellerAsync(OnlineSalesUserIdentity user, Guid draftId,
        SelectOnlineSalesDraftSellerRequest request, string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        ValidateMutation(draftId, request.ExpectedVersion, idempotencyKey);
        if (request.SellerId == Guid.Empty)
            throw new OnlineSalesDraftValidationException("El vendedor seleccionado no es válido.");
        return drafts.SelectSellerAsync(user, draftId, request.SellerId, request.ExpectedVersion,
            idempotencyKey, cancellationToken);
    }

    public async Task<OnlineSalesCustomerSelection> SelectCustomerAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        SelectOnlineSalesDraftCustomerRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        ValidateMutation(draftId, request.ExpectedVersion, idempotencyKey);
        return await drafts.SelectCustomerAsync(
            user, draftId, request.CustomerId, request.PartySiteId, request.ExpectedVersion,
            idempotencyKey, cancellationToken);
    }

    public async Task<OnlineSalesProductPage> SearchProductsAsync(
        OnlineSalesUserIdentity user,
        SearchOnlineSalesRequest request,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        ValidateSearch(request);
        return await drafts.SearchProductsAsync(user, request, cancellationToken);
    }

    public async Task<OnlineSalesCustomerPage> SearchCustomersAsync(
        OnlineSalesUserIdentity user,
        SearchOnlineSalesRequest request,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        ValidateSearch(request);
        return await drafts.SearchCustomersAsync(user, request, cancellationToken);
    }

    public async Task<IReadOnlyList<OnlineSalesDraft>> ListTemporariesAsync(
        OnlineSalesUserIdentity user,
        SearchOnlineSalesRequest request,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        ValidateSearch(request);
        return await drafts.ListTemporariesAsync(user, request, cancellationToken);
    }

    public async Task<OnlineSalesDraft> PauseAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        PauseOnlineSalesDraftRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        ValidateMutation(draftId, request.ExpectedVersion, idempotencyKey);
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 120 ||
            request.Reference?.Length > 120 || request.Observation?.Length > 1000)
            throw new OnlineSalesDraftValidationException(
                "El nombre es obligatorio y los textos superan la longitud permitida.");
        return await drafts.PauseAsync(
            user, draftId, request with { Name = request.Name.Trim() },
            idempotencyKey, cancellationToken);
    }

    public async Task<OnlineSalesDraft> RecoverTemporaryAsync(
        OnlineSalesUserIdentity user,
        Guid temporaryDraftId,
        RecoverOnlineSalesDraftRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        ValidateMutation(
            temporaryDraftId, request.ExpectedTemporaryVersion, idempotencyKey);
        if (request.ExpectedActiveVersion < 1)
            throw new OnlineSalesDraftValidationException(
                "La versión de la venta activa es obligatoria.");
        return await drafts.RecoverTemporaryAsync(
            user, temporaryDraftId, request, idempotencyKey, cancellationToken);
    }

    public async Task<OnlineSalesDraft> RemoveTemporaryAsync(
        OnlineSalesUserIdentity user,
        Guid temporaryDraftId,
        RemoveOnlineSalesTemporaryRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        DemandPermission(user, CommercePermissionCodes.SalesDeletePausedDraft);
        ValidateMutation(temporaryDraftId, request.ExpectedVersion, idempotencyKey);
        return await drafts.RemoveTemporaryAsync(
            user, temporaryDraftId, request, idempotencyKey, cancellationToken);
    }

    public async Task<OnlineSalesDraft> ResetAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        ResetOnlineSalesDraftRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        ValidateMutation(draftId, request.ExpectedVersion, idempotencyKey);
        return await drafts.ResetAsync(
            user, draftId, request.ExpectedVersion, cancelSourceOrder: true,
            idempotencyKey, cancellationToken);
    }

    public Task<OnlineSalesDraft> SaveChargeAsync(OnlineSalesUserIdentity user, Guid draftId,
        InvoiceChargeDraftRequest request, string idempotencyKey, CancellationToken ct = default)
    {
        DemandPermission(user);
        ValidateMutation(draftId, request.ExpectedVersion, idempotencyKey);
        if (request.AppliedChargeId == Guid.Empty || request.ChargeId == Guid.Empty ||
            request.SupplierId == Guid.Empty || request.ChargeVersion < 1)
            throw new OnlineSalesDraftValidationException("Selecciona un cargo y su proveedor.");
        return drafts.SaveChargeAsync(user, draftId, request, idempotencyKey, ct);
    }

    public Task<OnlineSalesDraft> RemoveChargeAsync(OnlineSalesUserIdentity user, Guid draftId,
        Guid appliedChargeId, long expectedVersion, string idempotencyKey, CancellationToken ct = default)
    {
        DemandPermission(user);
        ValidateMutation(draftId, expectedVersion, idempotencyKey);
        if (appliedChargeId == Guid.Empty) throw new OnlineSalesDraftValidationException("El cargo es obligatorio.");
        return drafts.RemoveChargeAsync(user, draftId, appliedChargeId, expectedVersion, idempotencyKey, ct);
    }

    public async Task<OnlineSalesDraft> DiscardUnpricedGenericLineAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        Guid lineId,
        RemoveOnlineSalesDraftLineRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        ValidateMutation(draftId, request.ExpectedVersion, idempotencyKey);
        if (lineId == Guid.Empty)
            throw new OnlineSalesDraftValidationException("La línea es obligatoria.");
        return await drafts.DiscardUnpricedGenericLineAsync(
            user, draftId, lineId, request.ExpectedVersion,
            idempotencyKey, cancellationToken);
    }

    public async Task<OnlineSalesDraft> ResetAfterFailedOrderAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        ResetOnlineSalesDraftRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        ValidateMutation(draftId, request.ExpectedVersion, idempotencyKey);
        return await drafts.ResetAsync(
            user, draftId, request.ExpectedVersion, cancelSourceOrder: false,
            idempotencyKey, cancellationToken);
    }

    public async Task<OnlineSalesDraft> ResetAfterOrderAsync(
        OnlineSalesUserIdentity user,
        Guid draftId,
        CompleteOnlineSalesOrderDraftRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        DemandPermission(user);
        ValidateMutation(draftId, request.ExpectedVersion, idempotencyKey);
        if (request.OrderId == Guid.Empty)
            throw new OnlineSalesDraftValidationException(
                "El pedido guardado es obligatorio para limpiar la venta.");
        return await drafts.ResetAfterOrderAsync(
            user, draftId, request.OrderId, request.ExpectedVersion,
            idempotencyKey, cancellationToken);
    }

    private static void DemandPermission(OnlineSalesUserIdentity user)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!user.Permissions.Contains(CommercePermissionCodes.SalesCreate))
            throw new OnlineSalesDraftForbiddenException(
                $"No tienes permiso para crear ventas.");
    }

    private static void DemandPermission(OnlineSalesUserIdentity user, string permission)
    {
        if (!user.Permissions.Contains(permission))
            throw new OnlineSalesDraftForbiddenException(
                $"No tienes permiso para realizar esta acción.");
    }

    private static void ValidateMutation(
        Guid draftId,
        long expectedVersion,
        string idempotencyKey)
    {
        if (draftId == Guid.Empty || expectedVersion < 1)
            throw new OnlineSalesDraftValidationException(
                "Borrador y versión esperada son obligatorios.");
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 100)
            throw new OnlineSalesDraftValidationException(
                "Idempotency-Key es obligatorio y admite máximo 100 caracteres.");
    }

    private static void ValidateSearch(SearchOnlineSalesRequest request)
    {
        if (request.Context.BusinessId == Guid.Empty ||
            request.Context.WarehouseId == Guid.Empty ||
            request.Context.WorkSessionId == Guid.Empty)
            throw new OnlineSalesDraftValidationException(
                "Negocio, bodega y sesión de trabajo son obligatorios.");
        if (request.Skip < 0 || request.Take is < 1 or > 100)
            throw new OnlineSalesDraftValidationException(
                "La paginación solicitada no es válida.");
        if (request.Search?.Length > 120)
            throw new OnlineSalesDraftValidationException(
                "La búsqueda admite máximo 120 caracteres.");
    }
}
