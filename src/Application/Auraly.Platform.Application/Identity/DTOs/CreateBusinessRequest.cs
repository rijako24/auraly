namespace Auraly.Platform.Application.Identity.DTOs;

public record CreateBusinessRequest(
    string Name,
    string? Description,
    string? Address,
    string? Phone,
    string? Email,
    string? Website,
    string? TimeZone = null,
    bool SharesProductPrices = false,
    Guid PriceSourceBusinessId = default,
    string? PointOfSaleMode = null,
    bool RestaurantRequireWaiterCredential = true,
    bool RestaurantRestrictTableToWaiter = false,
    decimal RestaurantSuggestedTipPercent = 0,
    string? RestaurantOrdersWhatsAppNumber = null);
