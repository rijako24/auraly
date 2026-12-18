using Auraly.BuildingBlocks.Application.Synchronization;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.Contracts.Catalog;
using Auraly.Domain.Catalog;

namespace Auraly.Application.Catalog;

public interface ICatalogStore
{
    Task<ProductDetail> CreateAsync(CatalogUserIdentity user, Guid productId, SaveProductRequest request, DateTimeOffset now, CancellationToken ct);
    Task<ProductDetail> UpdateAsync(CatalogUserIdentity user, Guid productId, SaveProductRequest request, DateTimeOffset now, CancellationToken ct);
    Task<ProductDetail?> GetAsync(Guid tenantId, Guid businessId, Guid productId, bool includeCosts, CancellationToken ct);
    Task<ProductPage> PageAsync(Guid tenantId, Guid businessId, ProductPageRequest request, bool includeCosts, CancellationToken ct);
    Task<IReadOnlyList<ProductRotationDetail>> ProductRotationAsync(Guid tenantId, Guid businessId, Guid productId, CancellationToken ct);
    Task SetStatusAsync(CatalogUserIdentity user, Guid productId, bool isActive, DateTimeOffset now, CancellationToken ct);
    Task<CatalogSyncSessionResponse> StartSyncAsync(Guid deviceId, Guid tenantId, Guid businessId, Guid warehouseId, DateTimeOffset now, CancellationToken ct);
    Task<CatalogBootstrapPage> BootstrapPageAsync(Guid deviceId, Guid sessionId, string? cursor, int pageSize, CancellationToken ct);
    Task<CatalogDeltaPage> ChangesAsync(Guid deviceId, Guid tenantId, Guid businessId, Guid warehouseId, long cursor, int pageSize, CancellationToken ct);
    Task<InventoryAvailabilityResponse> AvailabilityAsync(
        Guid deviceId, Guid tenantId, Guid businessId,
        InventoryAvailabilityRequest request, CancellationToken ct);
    Task<IReadOnlyList<InventoryAvailabilityResponse>> AvailabilityBatchAsync(
        Guid deviceId, Guid tenantId, Guid businessId,
        InventoryAvailabilityBatchRequest request, CancellationToken ct);
    Task<IReadOnlyList<ProductWarehouseAvailabilityItem>> WarehouseAvailabilityAsync(
        Guid? deviceId, Guid tenantId, Guid businessId, Guid productId,
        bool includeOtherBusinesses, CancellationToken ct);
    Task<PosPricingSnapshot> PricingSnapshotAsync(Guid deviceId, Guid tenantId, Guid businessId, Guid warehouseId, CancellationToken ct);
    Task<long> PricingCursorAsync(Guid deviceId, Guid tenantId, Guid businessId, CancellationToken ct);
    Task<PosSellerBootstrapPage> SellerBootstrapPageAsync(Guid deviceId, Guid tenantId, Guid businessId,
        string? cursor, int pageSize, CancellationToken ct);
    Task<PosSellerDeltaPage> SellerChangesAsync(Guid deviceId, Guid tenantId, Guid businessId,
        long cursor, int pageSize, CancellationToken ct);
    Task<PosCustomerBootstrapPage> CustomerBootstrapPageAsync(
        Guid deviceId, Guid tenantId, Guid businessId, string? cursor, int pageSize, CancellationToken ct);
    Task<PosCustomerDeltaPage> CustomerChangesAsync(
        Guid deviceId, Guid tenantId, Guid businessId, long cursor, int pageSize, CancellationToken ct);
    Task<IReadOnlyList<TaxProfileSummary>> ListTaxProfilesAsync(CatalogUserIdentity user, bool includeInactive, CancellationToken ct);
    Task<TaxProfileSummary> SaveTaxProfileAsync(CatalogUserIdentity user, Guid? taxProfileId, SaveTaxProfileRequest request, DateTimeOffset now, CancellationToken ct);
    Task<ProductTaxConfiguration?> GetProductTaxConfigurationAsync(CatalogUserIdentity user, Guid productId, CancellationToken ct);
    Task<ProductTaxConfiguration> SaveProductTaxConfigurationAsync(CatalogUserIdentity user, Guid productId, SaveProductTaxConfigurationRequest request, DateTimeOffset now, CancellationToken ct);
}

public sealed class CatalogService(
    ICatalogStore store,
    IAuralyIdGenerator ids,
    TimeProvider timeProvider,
    IPosSynchronizationOutboxDispatcher synchronization)
{
    private const string InventoryReadPermission = "inventory.read";
    private const string PosInventoryAvailabilityReadPermission = "pos.inventory.availability.read";
    private const string BusinessesReadPermission = "businesses.read";
    public async Task<ProductDetail> CreateAsync(
        CatalogUserIdentity user,
        SaveProductRequest request,
        CancellationToken ct)
    {
        Require(user, CatalogPermissionCodes.Create);
        request = NormalizeRelatedData(request);
        RequireCapabilities(user, request);
        ValidateScope(user, request);
        Validate(request);
        var product = await store.CreateAsync(
            user, ids.NewId(), request, timeProvider.GetUtcNow(), ct);
        await synchronization.DispatchTenantPendingAsync(
            user.TenantId, CancellationToken.None);
        return product;
    }

    public async Task<ProductDetail> UpdateAsync(
        CatalogUserIdentity user,
        Guid productId,
        SaveProductRequest request,
        CancellationToken ct)
    {
        Require(user, CatalogPermissionCodes.Update);
        request = NormalizeRelatedData(request);
        RequireCapabilities(user, request);
        ValidateScope(user, request);
        Validate(request);
        var product = await store.UpdateAsync(
            user, productId, request, timeProvider.GetUtcNow(), ct);
        await synchronization.DispatchTenantPendingAsync(
            user.TenantId, CancellationToken.None);
        return product;
    }

    public Task DeactivateAsync(
        CatalogUserIdentity user, Guid productId, CancellationToken ct) =>
        SetStatusAsync(user, productId, false, ct);

    public async Task SetStatusAsync(
        CatalogUserIdentity user, Guid productId, bool isActive, CancellationToken ct)
    {
        Require(user, isActive ? CatalogPermissionCodes.Update : CatalogPermissionCodes.Deactivate);
        await store.SetStatusAsync(user, productId, isActive, timeProvider.GetUtcNow(), ct);
        await synchronization.DispatchTenantPendingAsync(
            user.TenantId, CancellationToken.None);
    }

    public Task<ProductDetail?> GetAsync(CatalogUserIdentity user, Guid productId, CancellationToken ct)
    {
        Require(user, CatalogPermissionCodes.Read);
        return store.GetAsync(user.TenantId, user.BusinessId, productId, user.Permissions.Contains(CatalogPermissionCodes.ReadCosts), ct);
    }

    public Task<IReadOnlyList<ProductRotationDetail>> ProductRotationAsync(
        CatalogUserIdentity user, Guid productId, CancellationToken ct)
    {
        Require(user, CatalogPermissionCodes.Read);
        if (productId == Guid.Empty) throw new CatalogValidationException("Se requiere un producto válido.");
        return store.ProductRotationAsync(user.TenantId, user.BusinessId, productId, ct);
    }

    public Task<IReadOnlyList<ProductWarehouseAvailabilityItem>> WarehouseAvailabilityAsync(
        CatalogUserIdentity user, Guid productId, CancellationToken ct)
        => WarehouseAvailabilityAsync(user, productId, InventoryReadPermission, ct);

    public Task<IReadOnlyList<ProductWarehouseAvailabilityItem>> PosWarehouseAvailabilityAsync(
        CatalogUserIdentity user, Guid productId, CancellationToken ct)
        => WarehouseAvailabilityAsync(user, productId, PosInventoryAvailabilityReadPermission, ct);

    private Task<IReadOnlyList<ProductWarehouseAvailabilityItem>> WarehouseAvailabilityAsync(
        CatalogUserIdentity user, Guid productId, string requiredPermission, CancellationToken ct)
    {
        Require(user, requiredPermission);
        if (productId == Guid.Empty)
            throw new CatalogValidationException("Se requiere un producto válido.");
        return store.WarehouseAvailabilityAsync(
            null, user.TenantId, user.BusinessId, productId,
            user.Permissions.Contains(BusinessesReadPermission), ct);
    }

    public Task<ProductPage> PageAsync(CatalogUserIdentity user, ProductPageRequest request, CancellationToken ct)
    {
        Require(user, CatalogPermissionCodes.Read);
        if (request.PageSize is < 1 or > 200) throw new CatalogValidationException("La cantidad de registros por página debe estar entre 1 y 200.");
        if (request.MinimumPrice < 0 || request.MaximumPrice < 0 || request.MinimumPrice > request.MaximumPrice)
            throw new CatalogValidationException("El rango de precios no es válido.");
        return store.PageAsync(user.TenantId, user.BusinessId, request, user.Permissions.Contains(CatalogPermissionCodes.ReadCosts), ct);
    }


    public Task<IReadOnlyList<TaxProfileSummary>> ListTaxProfilesAsync(
        CatalogUserIdentity user, bool includeInactive, CancellationToken ct)
    {
        // Manual fiscal capture consumes the same active tax catalogue. It does
        // not grant access to product data, inactive profiles or configuration.
        if (includeInactive || !user.Permissions.Contains("accounting.manual.create"))
            Require(user, CatalogPermissionCodes.Read);
        return store.ListTaxProfilesAsync(user, includeInactive, ct);
    }

    public Task<TaxProfileSummary> SaveTaxProfileAsync(
        CatalogUserIdentity user, Guid? taxProfileId, SaveTaxProfileRequest request, CancellationToken ct)
    {
        Require(user, CatalogPermissionCodes.Update);
        if (request.BusinessId != user.BusinessId)
            throw new CatalogForbiddenException("El perfil tributario no pertenece al alcance autorizado del usuario.");
        var code = request.Code?.Trim() ?? string.Empty;
        var name = request.Name?.Trim() ?? string.Empty;
        if (code.Length is < 1 or > 32 || name.Length is < 1 or > 120 || request.Rate is < 0 or > 100)
            throw new CatalogValidationException("Revisa el código, el nombre y la tarifa de IVA.");
        return store.SaveTaxProfileAsync(user, taxProfileId, request with { Code = code, Name = name },
            timeProvider.GetUtcNow(), ct);
    }

    public Task<ProductTaxConfiguration?> GetProductTaxConfigurationAsync(
        CatalogUserIdentity user, Guid productId, CancellationToken ct)
    {
        Require(user, CatalogPermissionCodes.Read);
        return store.GetProductTaxConfigurationAsync(user, productId, ct);
    }

    public Task<ProductTaxConfiguration> SaveProductTaxConfigurationAsync(
        CatalogUserIdentity user, Guid productId, SaveProductTaxConfigurationRequest request,
        CancellationToken ct)
    {
        Require(user, CatalogPermissionCodes.Update);
        if (request.SalesTaxProfileId == Guid.Empty || request.PurchaseTaxProfileId == Guid.Empty
            || !PurchasingTaxTreatmentIsSupported(request.PurchaseTaxTreatment))
            throw new CatalogValidationException("La configuración de IVA del producto no es válida.");
        return store.SaveProductTaxConfigurationAsync(
            user, productId, request, timeProvider.GetUtcNow(), ct);
    }
    private static void ValidateScope(CatalogUserIdentity user, SaveProductRequest request)
    {
        if (request.BusinessId != user.BusinessId)
            throw new CatalogForbiddenException("El producto no pertenece al alcance autorizado del usuario.");
    }

    private static void RequireCapabilities(CatalogUserIdentity user, SaveProductRequest request)
    {
        if (request.Prices.Count > 0) Require(user, CatalogPermissionCodes.ManagePrices);
        if (request.Suppliers.Count > 0 || request.Prices.Any(price => price.CostBasisAmount is not null))
            Require(user, CatalogPermissionCodes.ManageCosts);
    }


    private static bool PurchasingTaxTreatmentIsSupported(string value) =>
        value is "DeductibleInputVat" or "CapitalizedCost" or "NotApplicable";
    private static SaveProductRequest NormalizeRelatedData(SaveProductRequest request) => request with
    {
        ManageInventory = request.IsGenericProduct ? false : request.ManageInventory,
        IsWeighable = request.IsGenericProduct ? false : request.IsWeighable,
        Scale = request.IsGenericProduct ? null : request.Scale,
        PurchaseTaxProfileId = request.IsGenericProduct ? null : request.PurchaseTaxProfileId,
        PurchaseTaxTreatment = request.IsGenericProduct ? "NotApplicable" : request.PurchaseTaxTreatment,
        Suppliers = request.IsGenericProduct ? [] : request.Suppliers,
        PurchasePackage = NormalizePurchasePackage(request.PurchasePackage, request.IsGenericProduct),
        Prices = request.IsGenericProduct
            ? [new ProductPriceInput(0m, request.Prices.FirstOrDefault()?.CurrencyCode ?? "COP", 0m, 0m, 0m)]
            : request.Prices,
        Link = request.IsGenericProduct ? null : request.Link,
        LinkedProducts = request.IsGenericProduct ? [] : request.LinkedProducts,
        ConversionMaximumLossPercent = request.IsGenericProduct ? null : request.ConversionMaximumLossPercent,
        Aliases = request.Aliases is null ? null : request.Aliases
            .Select(value => new ProductAliasInput(value.Alias.Trim(), ProductAliasNormalizer.Normalize(value.Alias)))
            .Where(value => value.NormalizedAlias!.Length > 0)
            .DistinctBy(value => value.NormalizedAlias, StringComparer.Ordinal)
            .ToArray()
    };
    internal static ProductPurchasePackage? NormalizePurchasePackage(ProductPurchasePackage? package, bool isGenericProduct)
    {
        if (isGenericProduct) return new(null, null);
        if (package is null) return null;
        if (package.Code is null && package.UnitsPerPackage is null) return package;
        var code = package.Code?.Trim();
        if (string.IsNullOrEmpty(code) || code.Length > 64 || package.UnitsPerPackage is not { } units ||
            units <= 0 || units >= 10_000_000_000_000m || decimal.Round(units, 6) != units)
            throw new CatalogValidationException("Selecciona un empaque y un contenido positivo con hasta seis decimales.");
        return units == 1 ? new(null, null) : new(code, units);
    }

    private static void Require(CatalogUserIdentity user, string permission)
    {
        if (!user.Permissions.Contains(permission)) throw new CatalogForbiddenException($"No tienes permiso para realizar esta acción.");
    }

    private static void Validate(SaveProductRequest request)
    {
        if (request.RecipeIngredients is not null)
        {
            if ((request.IsIngredient == true && !request.ManageInventory) || request.IsGenericProduct ||
                request.RecipeExpectedVersion is null or < 0 || request.CompositionKind is not (null or "Ingredients" or "Combo"))
                throw new CatalogValidationException("La composición o su versión no son válidas.");
            ProductRecipeService.ValidateComponents(request.RecipeIngredients);
        }
        if (string.IsNullOrWhiteSpace(request.Name) ||
            string.IsNullOrWhiteSpace(request.BaseUnitCode) || request.TaxProfileId == Guid.Empty ||
            (!request.IsGenericProduct && (!request.PurchaseTaxProfileId.HasValue || request.PurchaseTaxProfileId.Value == Guid.Empty)))
            throw new CatalogValidationException("Los productos ordinarios requieren nombre, unidad base, IVA de venta e IVA de compra.");
        if (!PurchasingTaxTreatmentIsSupported(request.PurchaseTaxTreatment))
            throw new CatalogValidationException("El tratamiento de IVA de la compra no es válido.");
        if (request.Scale is not null && !request.IsWeighable)
            throw new CatalogValidationException("La configuración de balanza requiere un producto vendido por peso.");
        if (request.UnitGrossWeightKg is <= 0)
            throw new CatalogValidationException("El peso del producto debe ser mayor que cero si se indica.");
        if (request.Prices.Count != 1 || (!request.IsGenericProduct && request.Prices.Any(price =>
            price.Amount < 0 || (price.Amount == 0 && price.PreparedAmount is not > 0))))
            throw new CatalogValidationException(
                "Cada producto vendible requiere un único precio base mayor que cero en su sede.");
        if (!request.IsGenericProduct && request.Prices.Any(price =>
                price.CostBasisAmount is null or <= 0 ||
                price.TargetMarginPercent is null or < 0 or >= 100))
            throw new CatalogValidationException(
                "El producto requiere un costo mayor que cero y un margen entre 0 % y menos de 100 %.");
        if (!request.IsGenericProduct && request.Prices.Any(price =>
                (price.PreparedAmount ?? price.Amount) <= 0 ||
                price.RoundingIncrement <= 0 ||
                price.InputMode is not ("Margin" or "SalePrice") ||
                price.RoundingMode is not ("Nearest" or "Up" or "Down")))
            throw new CatalogValidationException("La configuración del precio preparado del producto no es válida.");
        if ((request.Images ?? []).Count(image => image.IsPrimary) > 1
            || (request.Images ?? []).Any(image => image.ProductImageId == Guid.Empty
                || string.IsNullOrWhiteSpace(image.MediaReference)
                || image.MediaReference.Length > 1500
                || image.AltText?.Length > 300
                || image.DisplayOrder < 0))
            throw new CatalogValidationException("La configuración de imagen del producto no es válida.");
        if (!request.IsGenericProduct && (request.Suppliers.Count == 0 || request.Suppliers.Count(supplier => supplier.IsPrimary) != 1))
            throw new CatalogValidationException("Cada producto requiere un único proveedor principal.");
        if (request.Suppliers.Any(supplier => supplier.SupplierId == Guid.Empty || supplier.BaseUnitCost <= 0))
            throw new CatalogValidationException("Cada proveedor del producto requiere una identificación y un costo mayor que cero.");
        if (request.Suppliers.GroupBy(supplier => supplier.Identification.Trim(), StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
            throw new CatalogValidationException("Un proveedor no puede repetirse en el mismo producto.");
        if (request.Suppliers.GroupBy(supplier => supplier.SupplierId).Any(group => group.Count() > 1))
            throw new CatalogValidationException("Un proveedor no puede repetirse en el mismo producto.");
        if (request.Barcodes.Any(barcode => string.IsNullOrWhiteSpace(barcode.Value)))
            throw new CatalogValidationException("Los códigos de barras no pueden estar vacíos.");
        if (request.Scale is { ValueStart: < 0 } or { ValueLength: <= 0 } or { DecimalPlaces: < 0 or > 6 })
            throw new CatalogValidationException("Las posiciones del código de barras de balanza no son válidas.");
        if (request.IsWeighable && !request.AllowsFractionalSale)
            throw new CatalogValidationException("Un producto pesable debe permitir cantidades decimales.");
        if (request.IsGenericProduct && request.ManageInventory)
            throw new CatalogValidationException("Un producto genérico no puede controlar inventario.");
        if (request.Link is { SharesInventory: true } && request.ManageInventory)
            throw new CatalogValidationException("Un producto que comparte el inventario del principal no puede controlar un inventario independiente.");
        if (request.Link is { SharesInventory: true, InventoryFactor: null or <= 0 })
            throw new CatalogValidationException("El factor de inventario vinculado debe ser mayor que cero.");
        if (request.Link is { SharesPrice: true, PriceFactor: null or <= 0 })
            throw new CatalogValidationException("El factor de costo vinculado debe ser mayor que cero.");
        if (request.Link is { AllowsConversion: true } link &&
            (link.SharesInventory || !request.ManageInventory || link.ConversionFactor is null or <= 0))
            throw new CatalogValidationException("Un producto vinculado convertible debe controlar inventario propio y tener un factor de conversión mayor que cero.");
        if (request.Link is { AllowsConversion: false, ConversionFactor: not null })
            throw new CatalogValidationException("Para indicar el factor debes habilitar la conversión.");

    }
}

public sealed class CatalogForbiddenException(string message) : Exception(message);
public sealed class CatalogValidationException(string message) : Exception(message);
public sealed class CatalogConflictException(string message) : Exception(message);
