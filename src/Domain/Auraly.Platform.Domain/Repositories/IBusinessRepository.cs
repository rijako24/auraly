using Auraly.Platform.Domain.Entities;

namespace Auraly.Platform.Domain.Repositories;

public interface IBusinessRepository
{
    Task<Business?> GetByIdAsync(Guid businessId);
    Task<Business?> GetByNameAsync(string name, CancellationToken ct = default);
    Task<Business?> GetByIdWithConfigurationAsync(Guid businessId);
    Task<IReadOnlyList<Business>> GetByTenantIdAsync(Guid tenantId, CancellationToken ct = default);
    Task<(IReadOnlyList<Business> Items, int TotalCount)> GetPagedAsync(int page, int pageSize, string? search = null, CancellationToken ct = default);
    Task<(IReadOnlyList<Business> Items, int TotalCount)> GetPagedByTenantIdAsync(
        Guid tenantId, int page, int pageSize, string? search = null, CancellationToken ct = default);
    Task<IReadOnlyList<PriceChannelSiteChange>> GetPriceChannelChangesAsync(Guid tenantId, Guid businessId,
        bool shared, bool active, CancellationToken ct);
    Task<Business> CreateAsync(Business business);
    Task<Business> UpdateAsync(Business business);
    Task<int> CountActiveForTenantAsync(Guid tenantId, IReadOnlyCollection<Guid>? ids, CancellationToken ct);
    Task<bool> IsActiveOrderCenterAsync(Guid tenantId, Guid centerId, CancellationToken ct);
    Task<BusinessOrderWarehouse?> FindOrderSalesWarehouseAsync(Guid businessId, Guid warehouseId, CancellationToken ct);
    Task<(IReadOnlyList<BusinessOrderWarehouse> Items, int TotalCount)> GetOrderSalesWarehousesAsync(
        Guid businessId, string search, int skip, int take, CancellationToken ct);
}

public sealed record BusinessOrderWarehouse(Guid WarehouseId, string Code, string Name, bool AllowsNegativeStockSales);


public sealed record PriceChannelSiteChange(Guid Id, string Name, bool AppliesAfter, bool LosesLastSite);
