using Auraly.Contracts.Orders;
using Auraly.Contracts.Authorization;
using Auraly.Domain.Orders;
using Auraly.Application.DocumentProcessing;

namespace Auraly.Application.Orders;

public sealed record OrderActor(
    Guid UserId,
    Guid TenantId,
    Guid BusinessId,
    Guid? WorkSessionId,
    Guid? DeviceId,
    IReadOnlySet<string> Permissions);

public interface IOrderStore
{
    Task<OrderPage> PageAsync(
        OrderActor actor,
        OrderPageRequest request,
        CancellationToken cancellationToken);

    Task<OrderDetail?> GetAsync(
        OrderActor actor,
        Guid orderId,
        CancellationToken cancellationToken);

    Task<RestaurantOrderAcceptance> AcceptRestaurantOrderAsync(
        OrderActor actor, Guid orderId, byte[] expectedVersion, CancellationToken cancellationToken);
    Task<OrderDetail> UpdateRestaurantOrderQuantitiesAsync(
        OrderActor actor, Guid orderId, byte[] expectedVersion,
        IReadOnlyList<RestaurantOrderQuantity> lines, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<Guid, OrderDetail>> GetBatchAsync(
        OrderActor actor,
        IReadOnlyCollection<Guid> orderIds,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<OrderPrintDocument>> GetPrintBatchAsync(
        OrderActor actor,
        IReadOnlyCollection<Guid> orderIds,
        CancellationToken cancellationToken);

    Task<OrderClaimSummary> ClaimAsync(
        OrderActor actor,
        Guid orderId,
        Guid workSessionId,
        int leaseMinutes,
        bool releaseOtherClaims,
        CancellationToken cancellationToken,
        bool guardedCheckout = false);

    Task ReleaseClaimAsync(
        OrderActor actor,
        Guid orderId,
        Guid workSessionId,
        bool onlyIfUnused,
        CancellationToken cancellationToken,
        Guid? claimId = null,
        Guid? unissuedCheckoutDocumentId = null);
    Task<ReleasedOccupiedOrder> ReleaseOccupiedOrderAsync(
        OrderActor actor, Guid orderId, ReleaseOccupiedOrderRequest request,
        CancellationToken cancellationToken);
    Task PrepareRecoveredOrderCheckoutAsync(OrderActor actor, Guid orderId,
        PrepareRecoveredOrderCheckoutRequest request, CancellationToken cancellationToken);

    Task<OrderEmissionRetry> PrepareEmissionRetryAsync(
        OrderActor actor,
        Guid orderId,
        CancellationToken cancellationToken);
}

public sealed record OrderEmissionRetry(
    Guid JobId,
    Guid BusinessId,
    Guid DocumentId,
    string DocumentType);

public sealed class OrderService(
    IOrderStore orders,
    IDocumentProcessingSignalPublisher processingSignals)
{
    public Task<OrderPage> PageAsync(
        OrderActor actor,
        OrderPageRequest request,
        CancellationToken cancellationToken = default)
    {
        Demand(actor, OrderPermissionCodes.Read);
        if (request.Page < 1 || request.PageSize is < 1 or > 100)
            throw new OrderValidationException(
                "La página y el tamaño solicitado no son válidos.");
        if (request.CreatedFrom > request.CreatedTo)
            throw new OrderValidationException(
                "La fecha inicial no puede superar la fecha final.");
        ValidateText(request.OrderNumber, 120);
        ValidateText(request.Customer, 160);
        ValidateText(request.Product, 160);
        ValidateText(request.Status, 32);
        return orders.PageAsync(actor, request, cancellationToken);
    }

    public async Task<OrderDetail> GetAsync(
        OrderActor actor,
        Guid orderId,
        CancellationToken cancellationToken = default)
    {
        Demand(actor, OrderPermissionCodes.Read);
        if (orderId == Guid.Empty)
            throw new OrderValidationException("El pedido es obligatorio.");
        return await orders.GetAsync(actor, orderId, cancellationToken)
            ?? throw new OrderNotFoundException("El pedido no existe en esta sede.");
    }

    public Task<RestaurantOrderAcceptance> AcceptRestaurantOrderAsync(
        OrderActor actor, Guid orderId, AcceptRestaurantOrderRequest request, CancellationToken ct)
    {
        Demand(actor, OrderPermissionCodes.Review);
        return orders.AcceptRestaurantOrderAsync(actor, orderId, ParseRestaurantOrderVersion(orderId, request.ExpectedVersion), ct);
    }

    public Task<OrderDetail> UpdateRestaurantOrderQuantitiesAsync(
        OrderActor actor, Guid orderId, UpdateRestaurantOrderQuantitiesRequest request, CancellationToken ct)
    {
        Demand(actor, OrderPermissionCodes.Update);
        Demand(actor, OrderPermissionCodes.Read);
        if (request.Lines is not { Count: > 0 and <= 840 } || request.Lines.Any(line =>
            line is null || line.OrderItemId == Guid.Empty || line.Quantity is < 0 or > 2500 ||
            decimal.Round(line.Quantity, 3) != line.Quantity) ||
            request.Lines.Select(line => line.OrderItemId).Distinct().Count() != request.Lines.Count)
            throw new OrderValidationException("Revisa las cantidades ingresadas. Usa hasta tres decimales y una cantidad por producto.");
        return orders.UpdateRestaurantOrderQuantitiesAsync(actor, orderId,
            ParseRestaurantOrderVersion(orderId, request.ExpectedVersion), request.Lines, ct);
    }

    private static byte[] ParseRestaurantOrderVersion(Guid orderId, string expectedVersion)
    {
        var version = new byte[8];
        if (orderId == Guid.Empty || expectedVersion is not { Length: 12 } ||
            !Convert.TryFromBase64String(expectedVersion, version, out var written) ||
            written != version.Length)
            throw new OrderValidationException("Abre el detalle actualizado antes de continuar con el pedido.");
        return version;
    }

    internal Task<IReadOnlyDictionary<Guid, OrderDetail>> GetBatchAsync(
        OrderActor actor,
        IReadOnlyCollection<Guid> orderIds,
        CancellationToken cancellationToken = default)
    {
        Demand(actor, OrderPermissionCodes.Read);
        ArgumentNullException.ThrowIfNull(orderIds);
        if (orderIds.Count is < 1 or > 50 || orderIds.Any(id => id == Guid.Empty))
            throw new OrderValidationException(
                "Selecciona entre 1 y 50 pedidos válidos.");
        return orders.GetBatchAsync(actor, orderIds, cancellationToken);
    }

    public async Task<IReadOnlyList<OrderPrintDocument>> GetPrintBatchAsync(
        OrderActor actor,
        OrderPrintBatchRequest request,
        CancellationToken cancellationToken = default)
    {
        Demand(actor, OrderPermissionCodes.Read);
        ArgumentNullException.ThrowIfNull(request);
        var orderIds = request.OrderIds?.Distinct().ToArray() ?? [];
        if (orderIds.Length is < 1 or > 500 || orderIds.Any(id => id == Guid.Empty))
            throw new OrderValidationException(
                "Selecciona entre 1 y 500 pedidos válidos para imprimir.");
        var documents = await orders.GetPrintBatchAsync(actor, orderIds, cancellationToken);
        if (documents.Count != orderIds.Length)
            throw new OrderNotFoundException(
                "Uno o más pedidos no existen en la sede autenticada.");
        return documents;
    }

    public Task<OrderClaimSummary> ClaimAsync(
        OrderActor actor,
        Guid orderId,
        ClaimOrderRequest request,
        CancellationToken cancellationToken = default)
    {
        Demand(actor, OrderPermissionCodes.Recover);
        ValidateActorRequest(actor, orderId, request.WorkSessionId, request.UserId);
        return orders.ClaimAsync(
            actor,
            orderId,
            request.WorkSessionId,
            OrderRules.LeaseMinutes(request.LeaseMinutes),
            releaseOtherClaims: false,
            cancellationToken, guardedCheckout: request.GuardedCheckout && actor.DeviceId.HasValue);
    }

    internal Task<OrderClaimSummary> ClaimReplacingOtherAsync(
        OrderActor actor,
        Guid orderId,
        ClaimOrderRequest request,
        CancellationToken cancellationToken = default)
    {
        Demand(actor, OrderPermissionCodes.Recover);
        ValidateActorRequest(actor, orderId, request.WorkSessionId, request.UserId);
        return orders.ClaimAsync(
            actor,
            orderId,
            request.WorkSessionId,
            OrderRules.LeaseMinutes(request.LeaseMinutes),
            releaseOtherClaims: true,
            cancellationToken);
    }

    public Task ReleaseClaimAsync(
        OrderActor actor,
        Guid orderId,
        ReleaseOrderClaimRequest request,
        CancellationToken cancellationToken = default)
    {
        Demand(actor, OrderPermissionCodes.Recover);
        ValidateActorRequest(actor, orderId, request.WorkSessionId, request.UserId);
        if (request.UnissuedCheckoutDocumentId.HasValue && !actor.DeviceId.HasValue)
            throw new OrderForbiddenException("La preparación local debe descartarse en la caja que la inició.");
        return orders.ReleaseClaimAsync(
            actor,
            orderId,
            request.WorkSessionId,
            onlyIfUnused: false,
            cancellationToken, request.ClaimId, request.UnissuedCheckoutDocumentId);
    }

    public Task<ReleasedOccupiedOrder> ReleaseOccupiedOrderAsync(
        OrderActor actor, Guid orderId, ReleaseOccupiedOrderRequest request, CancellationToken ct)
    {
        Demand(actor, OrderPermissionCodes.Read);
        Demand(actor, OrderPermissionCodes.ReleaseRecovery);
        var note = request.Note?.Trim();
        if (orderId == Guid.Empty || request.ClaimId == Guid.Empty || note?.Length > 500)
            throw new OrderValidationException("Selecciona una recuperación y escribe una observación de hasta 500 caracteres.");
        return orders.ReleaseOccupiedOrderAsync(actor, orderId,
            request with { Note = string.IsNullOrEmpty(note) ? null : note }, ct);
    }

    public Task PrepareRecoveredOrderCheckoutAsync(OrderActor actor, Guid orderId,
        PrepareRecoveredOrderCheckoutRequest request, CancellationToken cancellationToken)
    {
        Demand(actor, OrderPermissionCodes.Recover);
        Demand(actor, CommercePermissionCodes.SalesCreate);
        ValidateActorRequest(actor, orderId, request.WorkSessionId, request.UserId);
        if (!actor.DeviceId.HasValue)
            throw new OrderForbiddenException("La preparación local requiere una caja enrolada.");
        if (request.DocumentId == Guid.Empty || request.ClaimId == Guid.Empty)
            throw new OrderValidationException("La recuperación y el documento deben tener una identidad válida.");
        return orders.PrepareRecoveredOrderCheckoutAsync(actor, orderId, request, cancellationToken);
    }

    internal Task ReleaseFailedRecoveryClaimAsync(
        OrderActor actor, Guid orderId, ReleaseOrderClaimRequest request,
        CancellationToken cancellationToken)
    {
        Demand(actor, OrderPermissionCodes.Recover);
        ValidateActorRequest(actor, orderId, request.WorkSessionId, request.UserId);
        return orders.ReleaseClaimAsync(actor, orderId, request.WorkSessionId,
            onlyIfUnused: true, cancellationToken);
    }

    public async Task<OrderEmissionRetry> RetryEmissionAsync(
        OrderActor actor,
        Guid orderId,
        CancellationToken cancellationToken = default)
    {
        Demand(actor, OrderPermissionCodes.Invoice);
        if (orderId == Guid.Empty)
            throw new OrderValidationException("El pedido es obligatorio.");
        var retry = await orders.PrepareEmissionRetryAsync(actor, orderId, cancellationToken);
        await processingSignals.PublishAsync(
            new DocumentProcessingSignal(
                retry.JobId,
                retry.BusinessId,
                retry.DocumentId,
                retry.DocumentType),
            cancellationToken);
        return retry;
    }

    private static void ValidateActorRequest(
        OrderActor actor,
        Guid orderId,
        Guid workSessionId,
        Guid userId)
    {
        if (orderId == Guid.Empty || workSessionId == Guid.Empty ||
            userId == Guid.Empty || userId != actor.UserId)
            throw new OrderValidationException(
                "Pedido, sesión y usuario autenticado son obligatorios.");
        if (actor.WorkSessionId is not null && actor.WorkSessionId != workSessionId)
            throw new OrderForbiddenException(
                "La sesión solicitada no coincide con el dispositivo autenticado.");
    }

    private static void Demand(OrderActor actor, string permission)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (!actor.Permissions.Contains(permission))
            throw new OrderForbiddenException(
                $"No tienes permiso para realizar esta acción.");
    }

    private static void ValidateText(string? value, int maximum)
    {
        if (value?.Length > maximum)
            throw new OrderValidationException(
                $"Uno de los filtros supera {maximum} caracteres.");
    }
}

public sealed class OrderForbiddenException(string message) : Exception(message);
public sealed class OrderValidationException(string message) : Exception(message);
public sealed class OrderConflictException(string message) : Exception(message);
public sealed class OrderNotFoundException(string message) : Exception(message);
