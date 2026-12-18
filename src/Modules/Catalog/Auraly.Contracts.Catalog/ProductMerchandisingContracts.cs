namespace Auraly.Contracts.Catalog;

public sealed record ProductVariantOption(Guid Id, string Code, string Name, bool IsActive, int SortOrder);
public sealed record SaveProductVariantOption(string Code, string Name, bool IsActive = true, int SortOrder = 0);
public sealed record ProductVariantInput(Guid? ProductColorId = null, Guid? ProductSizeId = null);

public sealed record ProductBrandSummary(Guid ProductBrandId, string Name, bool IsActive);
public sealed record SaveProductBrandRequest(string Name, bool IsActive = true);

public sealed record ProductUnitSummary(
    Guid ProductUnitId,
    string Code,
    string Name,
    string Symbol,
    bool AllowsFractionalQuantity,
    int DecimalPlaces,
    bool IsActive);

public sealed record SaveProductUnitRequest(
    string Code,
    string Name,
    string Symbol,
    bool AllowsFractionalQuantity,
    int DecimalPlaces,
    bool IsActive = true);

public sealed record ProductLinkInput(
    Guid ParentProductId,
    bool SharesInventory,
    decimal? InventoryFactor,
    bool SharesPrice,
    decimal? PriceFactor,
    bool AllowsConversion = false,
    decimal? ConversionFactor = null);

public sealed record ProductLinkDetail(
    Guid ParentProductId,
    string ParentProductCode,
    string ParentProductName,
    bool SharesInventory,
    decimal? InventoryFactor,
    bool SharesPrice,
    decimal? PriceFactor,
    bool AllowsConversion = false,
    decimal? ConversionFactor = null);

public sealed record LinkedProductInput(
    Guid ChildProductId,
    bool SharesInventory,
    decimal? InventoryFactor,
    bool SharesPrice,
    decimal? PriceFactor,
    bool AllowsConversion = false,
    decimal? ConversionFactor = null);

public sealed record LinkedProductDetail(
    Guid ChildProductId,
    string ChildProductCode,
    string ChildProductName,
    bool SharesInventory,
    decimal? InventoryFactor,
    bool SharesPrice,
    decimal? PriceFactor,
    bool AllowsConversion = false,
    decimal? ConversionFactor = null);

public sealed record ProductMerchandisingConfiguration(
    Guid ProductId,
    Guid? ProductCategoryId,
    Guid? ProductBrandId,
    string BaseUnitCode,
    bool ManageInventory,
    bool AllowsFractionalSale,
    bool IsWeighable,
    ScaleConfigurationInput? Scale,
    IReadOnlyCollection<ProductBarcodeInput> Barcodes,
    ProductLinkDetail? Link,
    IReadOnlyCollection<LinkedProductDetail> LinkedProducts,
    decimal? ConversionMaximumLossPercent = null,
    decimal? UnitGrossWeightKg = null,
    bool IsGenericProduct = false,
    Guid? ProductColorId = null, string? ProductColorName = null,
    Guid? ProductSizeId = null, string? ProductSizeName = null,
    ProductPurchasePackage? PurchasePackage = null);

public sealed record SaveProductMerchandisingRequest(
    Guid? ProductCategoryId,
    Guid? ProductBrandId,
    string BaseUnitCode,
    bool ManageInventory,
    bool AllowsFractionalSale,
    bool IsWeighable,
    ScaleConfigurationInput? Scale,
    IReadOnlyCollection<ProductBarcodeInput> Barcodes,
    ProductLinkInput? Link,
    IReadOnlyCollection<LinkedProductInput> LinkedProducts,
    decimal? ConversionMaximumLossPercent = null,
    decimal? UnitGrossWeightKg = null,
    bool IsGenericProduct = false,
    ProductVariantInput? Variant = null,
    ProductPurchasePackage? PurchasePackage = null);
