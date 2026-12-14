using Auraly.Platform.Domain.Enums;

namespace Auraly.Platform.Application.Identity.DTOs;

public record ProductDto(
    Guid ProductId,
    Guid BusinessId,
    Guid? IntegrationConnectionId,
    string? ExternalProductId,
    ProductSource Source,
    string? Sku,
    string Name,
    string? Description,
    string? CategoryName,
    decimal UnitPrice,
    string Currency,
    bool ManageStock,
    decimal? StockQuantity,
    bool IsActive,
    DateTime CreatedAt,
    DateTime? UpdatedAt,
    DateTime? LastSyncedAt,
    string? ProductCode = null,
    string? AreaName = null,
    string? Reference = null,
    bool IsIngredient = false, bool HasIngredients = false, bool IsCombo = false,
    string? ImageUrl = null);

public record UpdateProductStatusRequest(bool IsActive);
public record UpdateProductRequest(
    string Name,
    string? Reference,
    string? Description,
    string? CategoryName);

public sealed record ProductListFilters(
    Guid? AreaId = null,
    Guid? LineId = null,
    Guid? GroupId = null,
    Guid? SubgroupId = null,
    Guid? SupplierId = null,
    Guid? BrandId = null,
    bool? ManagesInventory = null,
    bool? AllowsFractionalSale = null,
    bool? IsWeighable = null,
    bool? IsIngredient = null, bool? HasIngredients = null, bool? IsCombo = null);

public sealed record ProductCategoryAdminDto(
    Guid ProductCategoryId,
    Guid? ParentProductCategoryId,
    string Name,
    int DisplayOrder,
    bool IsActive,
    bool IsBrowsable,
    int Depth,
    string Path);

public sealed record CreateProductCategoryRequest(
    Guid? ParentProductCategoryId,
    string Name,
    int DisplayOrder,
    bool IsBrowsable = true,
    bool IsActive = true);

public sealed record UpdateProductCategoryRequest(
    Guid? ParentProductCategoryId,
    string Name,
    int DisplayOrder,
    bool IsActive,
    bool IsBrowsable);
