namespace Auraly.Platform.Application.Identity.DTOs;

public record UpdateBusinessRequest(
    string? Name,
    string? Description,
    string? Address,
    string? Phone,
    string? Email,
    string? Website,
    string? TimeZone,
    bool? SharesProductPrices = null,
    string? PointOfSaleMode = null,
    bool? RestaurantRequireWaiterCredential = null,
    bool? RestaurantRestrictTableToWaiter = null,
    decimal? RestaurantSuggestedTipPercent = null,
    string? RestaurantOrdersWhatsAppNumber = null,
    Guid? OrderSalesWarehouseId = null,
    bool ClearOrderSalesWarehouse = false,
    string? PriceChannelConfirmation = null,
    Guid? OrderCostCenterId = null);

public sealed record BusinessPriceChannelImpact(string? Confirmation,
    IReadOnlyList<Auraly.Platform.Domain.Repositories.PriceChannelSiteChange> Channels);
