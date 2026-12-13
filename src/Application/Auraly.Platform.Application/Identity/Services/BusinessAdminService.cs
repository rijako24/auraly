using Auraly.BuildingBlocks.Application.Synchronization;
using Microsoft.Extensions.Logging;
using Auraly.Platform.Application.Common.DTOs;
using Auraly.Platform.Application.Common.Exceptions;
using Auraly.Platform.Application.Common.Interfaces;
using Auraly.Platform.Application.Identity.DTOs;
using Auraly.Platform.Application.Identity.Interfaces;
using Auraly.Platform.Application.Time;
using Auraly.Platform.Domain.Entities;
using Auraly.Platform.Domain.Repositories;
using Auraly.Platform.Domain.Enums;
using Auraly.Contracts.Catalog;

namespace Auraly.Platform.Application.Identity.Services;

public class BusinessAdminService : IBusinessAdminService
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly IBusinessDefaultsProvisioner _defaultsProvisioner;
    private readonly ICorrelationIdProvider _correlationIdProvider;
    private readonly ILogger<BusinessAdminService> _logger;
    private readonly IReferenceOptionStore _referenceOptions;
    private readonly TimeProvider _clock;
    private readonly IPosPricingSynchronizationWriter _pricingSynchronization;
    private readonly IPosSynchronizationOutboxDispatcher _synchronization;

    public BusinessAdminService(
        IUnitOfWork unitOfWork,
        IBusinessDefaultsProvisioner defaultsProvisioner,
        ICorrelationIdProvider correlationIdProvider,
        ILogger<BusinessAdminService> logger,
        IReferenceOptionStore referenceOptions,
        TimeProvider clock,
        IPosPricingSynchronizationWriter pricingSynchronization,
        IPosSynchronizationOutboxDispatcher synchronization)
    {
        _unitOfWork = unitOfWork;
        _defaultsProvisioner = defaultsProvisioner;
        _correlationIdProvider = correlationIdProvider;
        _logger = logger;
        _referenceOptions = referenceOptions;
        _clock = clock;
        _pricingSynchronization = pricingSynchronization;
        _synchronization = synchronization;
    }

    public async Task<BusinessDto> GetByIdAsync(
        Guid tenantId,
        bool canAccessAllTenants,
        Guid businessId,
        CancellationToken ct)
    {
        var business = await GetBusinessForScopeAsync(tenantId, canAccessAllTenants, businessId);
        return MapToDto(business);
    }

    public async Task<IReadOnlyList<BusinessDto>> GetByTenantAsync(Guid tenantId, CancellationToken ct)
    {
        var businesses = await _unitOfWork.Businesses.GetByTenantIdAsync(tenantId, ct);
        return businesses.Select(MapToDto).ToList();
    }

    public async Task<PagedResponse<BusinessOrderWarehouse>> GetOrderSalesWarehousesAsync(Guid tenantId, Guid businessId,
        int page, string? search, CancellationToken ct)
    {
        const int pageSize = 20;
        var term = search?.Trim() ?? string.Empty;
        if (page is < 1 or > 1000 || term.Length > 160)
            throw new DomainValidationException(nameof(page), "La búsqueda de bodegas no es válida.");
        await GetBusinessForScopeAsync(tenantId, false, businessId);
        var (items, total) = await _unitOfWork.Businesses.GetOrderSalesWarehousesAsync(
            businessId, term, (page - 1) * pageSize, pageSize, ct);
        return new(items, total, page, pageSize);
    }

    public async Task<PagedResponse<BusinessDto>> GetPagedByTenantAsync(
        Guid tenantId, PagedRequest request, CancellationToken ct)
    {
        var (items, totalCount) = await _unitOfWork.Businesses.GetPagedByTenantIdAsync(
            tenantId, request.Page, request.PageSize, request.Search, ct);
        return new PagedResponse<BusinessDto>(
            items.Select(MapToDto).ToList(), totalCount, request.Page, request.PageSize);
    }

    public async Task<PagedResponse<BusinessDto>> GetPagedAsync(PagedRequest request, CancellationToken ct)
    {
        var (items, totalCount) = await _unitOfWork.Businesses.GetPagedAsync(
            request.Page, request.PageSize, request.Search, ct);
        return new PagedResponse<BusinessDto>(
            items.Select(MapToDto).ToList(), totalCount, request.Page, request.PageSize);
    }

    public async Task<BusinessDto> CreateAsync(Guid tenantId, CreateBusinessRequest request, CancellationToken ct)
    {
        var mode = request.PointOfSaleMode ?? PointOfSaleModes.DirectSale;
        await ValidatePointOfSaleModeAsync(mode, ct);
        var restaurantOrdersWhatsApp = ValidateRestaurantOrdersWhatsApp(request.RestaurantOrdersWhatsAppNumber, mode);
        ValidateRestaurantWaiterPolicy(request.RestaurantRequireWaiterCredential,
            request.RestaurantRestrictTableToWaiter);
        ValidateSuggestedTip(request.RestaurantSuggestedTipPercent);
        if (mode != PointOfSaleModes.RestaurantBar && request.RestaurantSuggestedTipPercent != 0)
            throw new DomainValidationException(nameof(CreateBusinessRequest.RestaurantSuggestedTipPercent),
                "La propina sugerida solo aplica a sedes de restaurante y bar.");
        var business = new Business
        {
            BusinessId = Guid.NewGuid(),
            TenantId = tenantId,
            Name = request.Name,
            Description = request.Description ?? string.Empty,
            Address = request.Address ?? string.Empty,
            Phone = request.Phone ?? string.Empty,
            RestaurantOrdersWhatsAppNumber = restaurantOrdersWhatsApp,
            Email = request.Email ?? string.Empty,
            Website = request.Website ?? string.Empty,
            TimeZone = NormalizeTimeZone(request.TimeZone),
            SharesProductPrices = request.SharesProductPrices,
            PointOfSaleMode = mode,
            RestaurantRequireWaiterCredential = request.RestaurantRequireWaiterCredential,
            RestaurantRestrictTableToWaiter = request.RestaurantRestrictTableToWaiter,
            RestaurantSuggestedTipPercent = mode == PointOfSaleModes.RestaurantBar
                ? request.RestaurantSuggestedTipPercent : 0,
            IsActive = true,
            CreatedAt = _clock.GetUtcNow().UtcDateTime
        };

        await _unitOfWork.ExecuteInTransactionAsync(async () =>
        {
            var tenant = await _unitOfWork.Tenants.GetByIdForCapacityUpdateAsync(tenantId, ct)
                ?? throw new NotFoundException(nameof(Tenant), tenantId);
            var activeBusinesses = await _unitOfWork.Businesses.CountActiveForTenantAsync(tenantId, null, ct);
            if (activeBusinesses >= tenant.MaximumBusinesses)
                throw new ConflictException($"La empresa alcanzó su límite de {tenant.MaximumBusinesses} sedes activas.");
            await _unitOfWork.Businesses.CreateAsync(business);
            await _unitOfWork.SaveChangesAsync(ct);
            await _defaultsProvisioner.ProvisionWarehousesAsync(
                tenantId,
                business.BusinessId,
                request.PriceSourceBusinessId,
                tenant.InventoryCostBasis,
                ct);
        }, ct);

        _logger.LogInformation("Business '{Name}' created for tenant {TenantId} [CorrelationId: {CorrelationId}]",
            business.Name, tenantId, _correlationIdProvider.CorrelationId);

        return MapToDto(business);
    }

    public async Task<BusinessDto> UpdateAsync(
        Guid tenantId,
        bool canAccessAllTenants,
        Guid businessId,
        UpdateBusinessRequest request,
        CancellationToken ct)
    {
        var business = await GetBusinessForScopeAsync(tenantId, canAccessAllTenants, businessId);
        var mode = request.PointOfSaleMode ?? business.PointOfSaleMode;
        var modeChanged = mode != business.PointOfSaleMode;
        var pricePolicyChanged = request.SharesProductPrices.HasValue && request.SharesProductPrices != business.SharesProductPrices;
        if (modeChanged)
            await ValidatePointOfSaleModeAsync(mode, ct);
        ValidateRestaurantWaiterPolicy(
            request.RestaurantRequireWaiterCredential ?? business.RestaurantRequireWaiterCredential,
            request.RestaurantRestrictTableToWaiter ?? business.RestaurantRestrictTableToWaiter);
        if (request.RestaurantSuggestedTipPercent is { } suggestedTip)
        {
            ValidateSuggestedTip(suggestedTip);
            if (mode != PointOfSaleModes.RestaurantBar && suggestedTip != 0)
                throw new DomainValidationException(nameof(UpdateBusinessRequest.RestaurantSuggestedTipPercent),
                    "La propina sugerida solo aplica a sedes de restaurante y bar.");
        }

        var restaurantOrdersWhatsApp = request.RestaurantOrdersWhatsAppNumber is null
            ? business.RestaurantOrdersWhatsAppNumber
            : ValidateRestaurantOrdersWhatsApp(request.RestaurantOrdersWhatsAppNumber, mode);
        BusinessOrderWarehouse? assignedWarehouse = null;
        if (request.OrderSalesWarehouseId is { } warehouseId)
        {
            if (request.ClearOrderSalesWarehouse)
                throw new DomainValidationException(nameof(UpdateBusinessRequest.OrderSalesWarehouseId),
                    "Selecciona o quita la bodega de pedidos en una sola acción.");
            assignedWarehouse = await _unitOfWork.Businesses.FindOrderSalesWarehouseAsync(businessId, warehouseId, ct)
                ?? throw new DomainValidationException(nameof(UpdateBusinessRequest.OrderSalesWarehouseId),
                    "Selecciona una bodega de venta activa de esta sede.");
        }
        var timeZone = request.TimeZone is null ? business.TimeZone : NormalizeTimeZone(request.TimeZone);
        if (request.Name is not null) business.Name = request.Name;
        if (request.Description is not null) business.Description = request.Description;
        if (request.Address is not null) business.Address = request.Address;
        if (request.Phone is not null) business.Phone = request.Phone;
        business.RestaurantOrdersWhatsAppNumber = restaurantOrdersWhatsApp;
        if (request.ClearOrderSalesWarehouse)
            business.OrderSalesWarehouseId = null;
        else if (request.OrderSalesWarehouseId is not null)
            business.OrderSalesWarehouseId = request.OrderSalesWarehouseId;
        if (request.ClearOrderSalesWarehouse && request.OrderCostCenterId is not null)
            throw new DomainValidationException(nameof(UpdateBusinessRequest.OrderCostCenterId),
                "Selecciona la bodega de pedidos antes de asignar el centro de costo.");
        business.OrderCostCenterId = request.ClearOrderSalesWarehouse ? null
            : request.OrderCostCenterId ?? business.OrderCostCenterId;
        if (business.OrderSalesWarehouseId.HasValue != business.OrderCostCenterId.HasValue)
            throw new DomainValidationException(nameof(UpdateBusinessRequest.OrderCostCenterId),
                "Configura juntos la bodega y el centro de costo de pedidos.");
        if (request.Email is not null) business.Email = request.Email;
        if (request.Website is not null) business.Website = request.Website;
        if (request.TimeZone is not null) business.TimeZone = timeZone;
        if (request.SharesProductPrices is not null) business.SharesProductPrices = request.SharesProductPrices.Value;
        if (request.PointOfSaleMode is not null) business.PointOfSaleMode = request.PointOfSaleMode;
        if (request.RestaurantRequireWaiterCredential is not null)
            business.RestaurantRequireWaiterCredential = request.RestaurantRequireWaiterCredential.Value;
        if (request.RestaurantRestrictTableToWaiter is not null)
            business.RestaurantRestrictTableToWaiter = request.RestaurantRestrictTableToWaiter.Value;
        if (request.RestaurantSuggestedTipPercent is not null)
            business.RestaurantSuggestedTipPercent = request.RestaurantSuggestedTipPercent.Value;
        if (business.PointOfSaleMode != PointOfSaleModes.RestaurantBar)
            business.RestaurantSuggestedTipPercent = 0;

        business.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        await _unitOfWork.ExecuteInTransactionAsync(async () =>
        {
            if (request.OrderCostCenterId is { } selectedCenter &&
                !await _unitOfWork.Businesses.IsActiveOrderCenterAsync(business.TenantId, selectedCenter, ct))
                throw new DomainValidationException(nameof(UpdateBusinessRequest.OrderCostCenterId),
                    "Selecciona un centro de costo activo de esta empresa para los pedidos.");
            if (pricePolicyChanged)
                await ValidatePriceChannelChangeAsync(business, business.IsActive, request.PriceChannelConfirmation, ct);
            await _unitOfWork.Businesses.UpdateAsync(business);
            await _unitOfWork.SaveChangesAsync(ct);
            if (modeChanged || pricePolicyChanged)
                await _pricingSynchronization.EnqueueBusinessesAsync([businessId], ct);
            if (request.PointOfSaleMode == PointOfSaleModes.RestaurantBar)
                await _defaultsProvisioner.ProvisionRestaurantReasonsAsync(business.TenantId, businessId, ct);
        }, ct);

        if (modeChanged || pricePolicyChanged)
            await _synchronization.DispatchPendingAsync(business.TenantId, businessId, CancellationToken.None);
        return MapToDto(business) with { OrderSalesWarehouse = assignedWarehouse };
    }

    public async Task DeactivateAsync(
        Guid tenantId,
        bool canAccessAllTenants,
        Guid businessId,
        CancellationToken ct,
        string? priceChannelConfirmation = null)
    {
        var business = await GetBusinessForScopeAsync(tenantId, canAccessAllTenants, businessId);
        if (!business.IsActive) return;
        business.IsActive = false;
        business.UpdatedAt = _clock.GetUtcNow().UtcDateTime;
        await _unitOfWork.ExecuteInTransactionAsync(async () =>
        {
            await ValidatePriceChannelChangeAsync(business, false, priceChannelConfirmation, ct);
            await _unitOfWork.Businesses.UpdateAsync(business);
            await _unitOfWork.SaveChangesAsync(ct);
            await _pricingSynchronization.EnqueueBusinessesAsync([businessId], ct);
        }, ct);
        await _synchronization.DispatchPendingAsync(business.TenantId, businessId, CancellationToken.None);
    }

    public async Task<BusinessPriceChannelImpact> GetPriceChannelImpactAsync(Guid tenantId, Guid businessId,
        bool shared, bool active, CancellationToken ct)
    {
        await GetBusinessForScopeAsync(tenantId, false, businessId);
        return await ReadPriceChannelImpactAsync(tenantId, businessId, shared, active, ct);
    }

    private async Task<BusinessPriceChannelImpact> ReadPriceChannelImpactAsync(Guid tenantId, Guid businessId,
        bool shared, bool active, CancellationToken ct)
    {
        var rows = await _unitOfWork.Businesses.GetPriceChannelChangesAsync(tenantId, businessId, shared, active, ct);
        if (rows.Count == 0) return new(null, rows);
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { tenantId, businessId, shared, active, rows });
        return new(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), rows);
    }

    private async Task ValidatePriceChannelChangeAsync(Business business, bool active, string? confirmation, CancellationToken ct)
    {
        var impact = await ReadPriceChannelImpactAsync(business.TenantId, business.BusinessId, business.SharesProductPrices, active, ct);
        if (impact.Channels.Any(channel => channel.LosesLastSite))
            throw new ConflictException("Reasigna primero los canales por cantidad que quedarían sin sede.");
        if (!string.Equals(impact.Confirmation, confirmation, StringComparison.Ordinal))
            throw new ConflictException("Revisa y confirma los canales afectados por el cambio de sede.");
    }

    private async Task<Business> GetBusinessForScopeAsync(
        Guid tenantId,
        bool canAccessAllTenants,
        Guid businessId)
    {
        var business = await _unitOfWork.Businesses.GetByIdAsync(businessId)
            ?? throw new NotFoundException(nameof(Business), businessId);

        if (!canAccessAllTenants && business.TenantId != tenantId)
            throw new NotFoundException(nameof(Business), businessId);

        return business;
    }

    private static string NormalizeTimeZone(string? timeZone)
    {
        // Omission preserves the existing creation contract; an explicit empty/invalid value is rejected.
        try
        {
            return BusinessTimeZoneResolver.NormalizeConfiguredId(timeZone ?? BusinessClock.DefaultTimeZoneId);
        }
        catch (ArgumentException)
        {
            throw new DomainValidationException(nameof(CreateBusinessRequest.TimeZone),
                "Selecciona una zona horaria válida, por ejemplo America/Bogota.");
        }
    }

    private static void ValidateRestaurantWaiterPolicy(bool requireCredential, bool restrictTable)
    {
        if (restrictTable && !requireCredential)
            throw new DomainValidationException(nameof(UpdateBusinessRequest.RestaurantRequireWaiterCredential),
                "Para restringir una mesa a su mesero responsable debes pedir la clave al seleccionar mesero.");
    }

    private static string? ValidateRestaurantOrdersWhatsApp(string? input, string mode)
    {
        var number = input?.Trim();
        if (string.IsNullOrEmpty(number))
            return null;
        if (mode != PointOfSaleModes.RestaurantBar)
            throw new DomainValidationException(nameof(UpdateBusinessRequest.RestaurantOrdersWhatsAppNumber),
                "El WhatsApp de pedidos solo aplica a sedes de restaurante y bar.");
        if (number.Length is < 8 or > 16 || number[0] != '+' ||
            number[1] is < '1' or > '9' || !number.Skip(2).All(char.IsAsciiDigit))
            throw new DomainValidationException(nameof(UpdateBusinessRequest.RestaurantOrdersWhatsAppNumber),
                "Escribe el WhatsApp de pedidos con +, el código de país y el número, sin espacios ni guiones.");
        return number;
    }

    private static void ValidateSuggestedTip(decimal percent)
    {
        if (percent < 0 || percent > 10 || decimal.Round(percent, 2) != percent)
            throw new DomainValidationException(nameof(UpdateBusinessRequest.RestaurantSuggestedTipPercent),
                "La propina sugerida debe estar entre 0 % y 10 %, con máximo dos decimales.");
    }

    private async Task ValidatePointOfSaleModeAsync(string mode, CancellationToken ct)
    {
        if (!PointOfSaleModes.IsSupported(mode) ||
            !(await _referenceOptions.ListAsync(PointOfSaleModes.CatalogCode, ct))
                .Any(option => option.Code == mode))
            throw new DomainValidationException(nameof(CreateBusinessRequest.PointOfSaleMode),
                "Selecciona un modo de punto de venta vigente.");
    }

    private static BusinessDto MapToDto(Business b) => new(
        b.BusinessId, b.TenantId, b.Name, b.Description, b.Address,
        b.Phone, b.Email, b.Website, BusinessTimeZoneResolver.NormalizeConfiguredId(b.TimeZone), b.SharesProductPrices, b.IsActive, b.CreatedAt,
        b.PointOfSaleMode, b.RestaurantRequireWaiterCredential,
        b.RestaurantRestrictTableToWaiter, b.RestaurantSuggestedTipPercent, b.RestaurantOrdersWhatsAppNumber,
        b.OrderSalesWarehouseId, OrderCostCenterId: b.OrderCostCenterId);
}
