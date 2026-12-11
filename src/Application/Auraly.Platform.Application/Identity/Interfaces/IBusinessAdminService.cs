using Auraly.Platform.Application.Common.DTOs;
using Auraly.Platform.Application.Identity.DTOs;
using Auraly.Platform.Domain.Repositories;

namespace Auraly.Platform.Application.Identity.Interfaces;

public interface IBusinessAdminService
{
    Task<BusinessDto> GetByIdAsync(Guid tenantId, bool canAccessAllTenants, Guid businessId, CancellationToken ct = default);
    Task<PagedResponse<BusinessOrderWarehouse>> GetOrderSalesWarehousesAsync(Guid tenantId, Guid businessId,
        int page, string? search, CancellationToken ct);
    Task<IReadOnlyList<BusinessDto>> GetByTenantAsync(Guid tenantId, CancellationToken ct = default);
    Task<PagedResponse<BusinessDto>> GetPagedByTenantAsync(Guid tenantId, PagedRequest request, CancellationToken ct = default);
    Task<PagedResponse<BusinessDto>> GetPagedAsync(PagedRequest request, CancellationToken ct = default);
    Task<BusinessDto> CreateAsync(Guid tenantId, CreateBusinessRequest request, CancellationToken ct = default);
    Task<BusinessDto> UpdateAsync(Guid tenantId, bool canAccessAllTenants, Guid businessId, UpdateBusinessRequest request, CancellationToken ct = default);
    Task<BusinessPriceChannelImpact> GetPriceChannelImpactAsync(Guid tenantId, Guid businessId, bool shared, bool active, CancellationToken ct);
    Task DeactivateAsync(Guid tenantId, bool canAccessAllTenants, Guid businessId, CancellationToken ct = default, string? priceChannelConfirmation = null);
}
