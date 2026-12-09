using System.Text.Json.Serialization;

namespace Auraly.Contracts.Sales;

public sealed record RestaurantDigitalMenuConfiguration(
    string PublicCode, string Title, string? Introduction,
    bool IsPublished, string RowVersion,
    IReadOnlyList<RestaurantDigitalMenuSelectedProduct> Products,
    bool AcceptPickupOrders = false, bool AcceptDeliveryOrders = false,
    string? CoverMediaRef = null, Guid? ContentBusinessId = null,
    IReadOnlyList<Guid>? SiteBusinessIds = null,
    IReadOnlyList<PublicRestaurantMenuOption>? OptionProducts = null);

public sealed record RestaurantDigitalMenuSelectedProduct(
    Guid ProductId, string ProductName, string ProductCode,
    string? PublicDescription, IReadOnlyList<RestaurantMenuOptionGroup>? OptionGroups = null);

public sealed record RestaurantDigitalMenuSelectedProductInput(
    Guid ProductId, string? PublicDescription, IReadOnlyList<RestaurantMenuOptionGroup>? OptionGroups = null);

public sealed record RestaurantMenuOptionGroup(
    Guid GroupId, string Name, int Minimum, int Maximum, IReadOnlyList<Guid> ProductIds);

public sealed record PublicRestaurantMenuOption(Guid ProductId, string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? ReferencePrice = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CurrencyCode = null);

public sealed record PublicRestaurantMenuOptionGroup(
    Guid GroupId, string Name, int Minimum, int Maximum, IReadOnlyList<PublicRestaurantMenuOption> Options);

public sealed record SaveRestaurantDigitalMenuRequest(
    string Title, string? Introduction, bool IsPublished,
    string? RowVersion,
    IReadOnlyList<RestaurantDigitalMenuSelectedProductInput>? Products = null,
    bool? AcceptPickupOrders = null, bool? AcceptDeliveryOrders = null,
    string? CoverMediaRef = null, bool ClearCover = false,
    IReadOnlyList<Guid>? SiteBusinessIds = null);

public sealed record RestaurantDigitalMenuCategory(
    Guid CategoryId, string Name, int ProductCount);

public sealed record RestaurantDigitalMenuSite(string PublicCode, string Name, string? Address);

public sealed record RestaurantDigitalMenuView(
    string Title, string? Introduction,
    IReadOnlyList<RestaurantDigitalMenuCategory> Categories,
    bool AcceptPickupOrders = false, bool AcceptDeliveryOrders = false,
    string? CoverUrl = null, string? LogoUrl = null,
    IReadOnlyList<RestaurantDigitalMenuSite>? Sites = null);

public sealed record RestaurantDigitalMenuProduct(
    Guid ProductId, string Name, string? Description,
    decimal Price, string CurrencyCode, string? ImageUrl, bool CanOrder = false,
    IReadOnlyList<PublicRestaurantMenuOptionGroup>? OptionGroups = null,
    bool AllowsFractionalSale = false);

public sealed record RestaurantDigitalMenuProductPage(
    IReadOnlyList<RestaurantDigitalMenuProduct> Items,
    bool HasMore);

public enum RestaurantOrderMode
{
    Pickup = 1,
    Delivery = 2
}

public sealed record PublicRestaurantOptionSelection(Guid GroupId, Guid ProductId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Quantity = null);

public sealed record PublicRestaurantOrderLine(Guid ProductId, decimal Quantity, string? Note,
    IReadOnlyList<PublicRestaurantOptionSelection>? Options = null);

public sealed record PublicRestaurantQuoteRequest(
    RestaurantOrderMode Mode, IReadOnlyList<PublicRestaurantOrderLine> Lines);

public sealed record PublicRestaurantOrderRequest(
    RestaurantOrderMode Mode, IReadOnlyList<PublicRestaurantOrderLine> Lines,
    Guid IdempotencyKey, string QuoteVersion, string Name, string Phone, string? Address);

public sealed record PublicRestaurantQuoteLine(
    Guid ProductId, string Name, decimal Quantity, decimal UnitPrice, decimal LineTotal, string? Note,
    int? ParentLine = null);

public sealed record PublicRestaurantQuote(
    string Version, string Currency, decimal Total, IReadOnlyList<PublicRestaurantQuoteLine> Lines);

public sealed record PublicRestaurantOrderReceipt(
    Guid OrderId, Guid TenantId, Guid BusinessId, string OrderNumber, string WhatsAppNumber,
    string Currency, decimal Total);

public sealed record PublicRestaurantOrderResult(
    PublicRestaurantOrderReceipt? Receipt, PublicRestaurantQuote? UpdatedQuote);
