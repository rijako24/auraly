using System.Text.Json.Serialization;
using Auraly.Contracts.Authorization;

namespace Auraly.Contracts.Orders;

public static class OrderPermissionCodes
{
    public const string Read = CommercePermissionCodes.OrdersRead;
    public const string Create = "orders.create";
    public const string Update = "orders.update";
    public const string Review = "orders.review";
    public const string Recover = "orders.recover";
    public const string ReleaseRecovery = CommercePermissionCodes.OrdersReleaseRecovery;
    public const string Invoice = "orders.invoice";
    public const string Cancel = "orders.cancel";
    public const string OverridePricing = "orders.override-pricing";
}

public sealed record OrderPageRequest(
    int Page = 1,
    int PageSize = 50,
    string? OrderNumber = null,
    string? Customer = null,
    string? Product = null,
    string? Status = null,
    int? Source = null,
    DateTimeOffset? CreatedFrom = null,
    DateTimeOffset? CreatedTo = null,
    bool? HasPendingBalance = null,
    bool IncludeClaimedByOthers = true,
    Guid? WarehouseId = null,
    Guid? RouteId = null,
    bool OnlyCreatedByActor = false,
    Guid? SellerId = null,
    Guid? CustomerId = null,
    Guid? CreatedByUserId = null,
    string? Statuses = null);

public sealed record OrderClaimSummary(
    Guid ClaimId,
    Guid WorkSessionId,
    Guid? DeviceId,
    Guid UserId,
    DateTimeOffset ExpiresAt,
    bool IsOwnedByCurrentActor,
    bool GuardedCheckout = false);

public sealed record ReleaseOccupiedOrderRequest(Guid ClaimId, string? Note = null);

public sealed record ReleasedOccupiedOrder(Guid OrderId, Guid ClaimId);

public sealed record PrepareRecoveredOrderCheckoutRequest(Guid WorkSessionId, Guid UserId,
    Guid? ClaimId, Guid DocumentId);

public sealed class OrderRecoveryLostException()
    : Exception("El pedido cambió o fue liberado. Vuelve a recuperarlo para continuar.")
{
    public const string Code = "OrderRecoveryLost";
}

public sealed record OrderListItem(
    Guid OrderId,
    string OrderNumber,
    string Status,
    int Source,
    string? CustomerName,
    string? CustomerIdentification,
    string? CustomerPhone,
    string Currency,
    decimal Total,
    int LineCount,
    DateTimeOffset CreatedAt,
    bool CanInvoice,
    Guid? InvoiceDocumentId,
    OrderClaimSummary? Claim,
    Guid? CustomerId = null,
    Guid? PartySiteId = null,
    string? PartySiteName = null,
    Guid? CreatedByUserId = null,
    string? CreatedByName = null,
    Guid? WarehouseId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AcceptanceVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RestaurantOrderMode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DeliveryAddress = null);

public sealed record OrderPage(
    IReadOnlyList<OrderListItem> Items,
    int Page,
    int PageSize,
    int TotalCount,
    bool HasMore);

public sealed record OrderLine(
    Guid OrderItemId,
    Guid? ProductId,
    string? ProductCode,
    string? Sku,
    string ProductName,
    string UnitCode,
    decimal Quantity,
    decimal UnitPrice,
    decimal DiscountAmount,
    decimal LineTotal,
    decimal DocumentUnitCost,
    decimal QuantityOnHand = 0m,
    bool ManageStock = false,
    string PriceSource = "Captured",
    decimal ReservedQuantity = 0m,
    decimal TaxAmount = 0m,
    string TaxCode = "01",
    decimal TaxRate = 0m,
    bool IsGenericProductSnapshot = false,
    string? PreparationNote = null);

public sealed record OrderDetail(
    Guid OrderId,
    Guid BusinessId,
    string OrderNumber,
    string Status,
    int Source,
    Guid? CustomerId,
    string? CustomerName,
    string? CustomerIdentification,
    string? CustomerPhone,
    string? CustomerEmail,
    string? DeliveryAddress,
    string? Notes,
    string Currency,
    decimal Subtotal,
    decimal DiscountTotal,
    decimal Total,
    Guid? PaymentTransactionId,
    string? PaymentStatus,
    DateTimeOffset CreatedAt,
    bool CanInvoice,
    Guid? InvoiceDocumentId,
    OrderClaimSummary? Claim,
    IReadOnlyList<OrderLine> Lines,
    Guid? WarehouseId = null,
    Guid? PartySiteId = null,
    bool CustomerRequiresElectronicInvoice = false,
    [property: JsonIgnore] byte[]? SnapshotVersion = null, Guid? SellerId = null, string? SellerName = null,
    string? RestaurantOrderMode = null,
    IReadOnlyList<RestaurantOrderStockIssue>? StockReview = null)
{
    public string? AcceptanceVersion { get; init; } =
        RestaurantOrderMode is not null && (Status is "PendingRestaurantAcceptance" or "InReview") && SnapshotVersion is not null
            ? Convert.ToBase64String(SnapshotVersion) : null;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? QuantityEditVersion { get; init; }
}

public sealed record AcceptRestaurantOrderRequest(string ExpectedVersion);

public sealed record RestaurantOrderQuantity(Guid OrderItemId, decimal Quantity);

public sealed record UpdateRestaurantOrderQuantitiesRequest(
    string ExpectedVersion, IReadOnlyList<RestaurantOrderQuantity> Lines);

public sealed record RestaurantOrderAcceptance(
    Guid OrderId, string Status, bool CanInvoice, IReadOnlyList<RestaurantOrderReservation> Reservations,
    string? AcceptanceVersion = null, IReadOnlyList<RestaurantOrderStockIssue>? StockReview = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? QuantityEditVersion = null);

public sealed record RestaurantOrderReservation(Guid OrderItemId, decimal ReservedQuantity);

public sealed record RestaurantOrderStockIssue(Guid OrderItemId, decimal PendingQuantity,
    decimal AvailableQuantity, decimal MissingQuantity, bool ProductAvailable);

public sealed record OrderPrintBatchRequest(IReadOnlyCollection<Guid> OrderIds);

public sealed record OrderPrintRenderRequest(IReadOnlyCollection<Guid> OrderIds,
    string Format, int PaperWidthMillimeters = 80, string? CompanyName = null,
    string? CompanyLogoSource = null, string? BusinessName = null);

public sealed record OrderPrintLine(
    string? ProductCode,
    string ProductName,
    decimal Quantity,
    decimal UnitPrice,
    decimal DiscountAmount,
    decimal LineTotal);

public sealed record OrderPrintDocument(
    Guid OrderId,
    Guid BusinessId,
    string OrderNumber,
    DateTimeOffset CreatedAt,
    string? CustomerName,
    string? CustomerIdentification,
    string Currency,
    decimal Total,
    IReadOnlyList<OrderPrintLine> Lines,
    string? CustomerPhone = null,
    string? DeliveryAddress = null);

public sealed record ClaimOrderRequest(
    Guid WorkSessionId,
    Guid UserId,
    int LeaseMinutes = 10,
    bool GuardedCheckout = false);

public sealed record ReleaseOrderClaimRequest(
    Guid WorkSessionId,
    Guid UserId,
    Guid? ClaimId = null,
    Guid? UnissuedCheckoutDocumentId = null);

public sealed record CancelOrderRequest(
    string Reason,
    Guid? WorkSessionId = null);

public sealed record CancelOrderResponse(
    Guid OrderId,
    string OrderNumber,
    string Status,
    bool IsReplay);
