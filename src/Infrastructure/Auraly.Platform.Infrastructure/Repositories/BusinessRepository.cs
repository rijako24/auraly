using Microsoft.EntityFrameworkCore;
using Auraly.Platform.Domain.Entities;
using Auraly.Platform.Domain.Repositories;
using Auraly.Platform.Infrastructure.Data;
using Auraly.Platform.Infrastructure.Extensions;

namespace Auraly.Platform.Infrastructure.Repositories;

public class BusinessRepository : IBusinessRepository
{
    private readonly ApplicationDbContext _context;

    public BusinessRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<Business?> GetByIdAsync(Guid businessId)
    {
        return await _context.Businesses
            .FirstOrDefaultAsync(b => b.BusinessId == businessId);
    }

    public async Task<Business?> GetByNameAsync(string name, CancellationToken ct = default)
    {
        var normalized = name.Trim().ToLower();
        return await _context.Businesses
            .FirstOrDefaultAsync(b => b.Name.ToLower() == normalized, ct);
    }

    public async Task<IReadOnlyList<Business>> GetByTenantIdAsync(Guid tenantId, CancellationToken ct = default)
    {
        return await _context.Businesses
            .Where(b => b.TenantId == tenantId)
            .OrderBy(b => b.Name)
            .ToListAsync(ct);
    }

    public async Task<(IReadOnlyList<Business> Items, int TotalCount)> GetPagedAsync(
        int page, int pageSize, string? search, CancellationToken ct = default)
    {
        var query = _context.Businesses.AsQueryable();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim().ToLower();
            query = query.Where(b =>
                b.Name.ToLower().Contains(s) ||
                b.Email.ToLower().Contains(s));
        }

        return await query.OrderBy(b => b.Name).ToPagedListAsync(page, pageSize, ct);
    }
    public async Task<(IReadOnlyList<Business> Items, int TotalCount)> GetPagedByTenantIdAsync(
        Guid tenantId, int page, int pageSize, string? search, CancellationToken ct)
    {
        var query = _context.Businesses
            .Where(b => b.TenantId == tenantId);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim().ToLower();
            query = query.Where(b =>
                b.Name.ToLower().Contains(s) ||
                b.Email.ToLower().Contains(s));
        }

        return await query.OrderBy(b => b.Name).ToPagedListAsync(page, pageSize, ct);
    }

    public async Task<Business?> GetByIdWithConfigurationAsync(Guid businessId)
    {
        return await _context.Businesses
            .Include(b => b.WhatsAppNumbers)
            .FirstOrDefaultAsync(b => b.BusinessId == businessId);
    }

    public async Task<IReadOnlyList<PriceChannelSiteChange>> GetPriceChannelChangesAsync(
        Guid tenantId, Guid businessId, bool shared, bool active, CancellationToken ct)
    {
        // Range locks live through the enclosing write transaction. A preview holds them only for this query.
        return await _context.Database.SqlQuery<PriceChannelSiteChange>($"""
            WITH BeforeChange AS (
                SELECT PriceChannelId FROM dbo.EffectivePriceChannelBusinesses WITH(HOLDLOCK)
                WHERE TenantId={tenantId} AND BusinessId={businessId}
            ), AfterChange AS (
                SELECT PriceChannelId FROM dbo.PriceChannelsForSitePolicy({tenantId},{businessId},{shared},{active})
            )
            SELECT channel.PriceChannelId Id, channel.Name,
                CONVERT(bit,IIF(next.PriceChannelId IS NULL,0,1)) AppliesAfter,
                CONVERT(bit,CASE WHEN next.PriceChannelId IS NULL AND channel.Strategy=N'TieredProductPrice'
                    AND NOT EXISTS(SELECT 1 FROM dbo.EffectivePriceChannelBusinesses other WITH(HOLDLOCK)
                        WHERE other.PriceChannelId=channel.PriceChannelId AND other.BusinessId<>{businessId})
                    THEN 1 ELSE 0 END) LosesLastSite
            FROM BeforeChange previous FULL JOIN AfterChange next ON next.PriceChannelId=previous.PriceChannelId
            JOIN dbo.PriceChannels channel WITH(HOLDLOCK) ON channel.PriceChannelId=COALESCE(previous.PriceChannelId,next.PriceChannelId)
            WHERE channel.IsActive=1 AND (previous.PriceChannelId IS NULL OR next.PriceChannelId IS NULL)
            ORDER BY channel.Name,channel.PriceChannelId
            """).ToListAsync(ct);
    }

    public Task<Business> CreateAsync(Business business)
    {
        _context.Businesses.Add(business);
        return Task.FromResult(business);
    }

    public Task<Business> UpdateAsync(Business business)
    {
        // Business administration loads the entity before applying the supplied fields.
        // Keep EF's per-property tracking so a partial edit doesn't overwrite concurrent edits.
        if (_context.Entry(business).State == EntityState.Detached)
            _context.Businesses.Update(business);
        return Task.FromResult(business);
    }

    private IQueryable<Data.ReadModels.InventoryWarehouseScopeRow> OrderSalesWarehouses(Guid businessId) =>
        _context.InventoryWarehouseScopes.AsNoTracking().Where(warehouse =>
            warehouse.BusinessId == businessId && warehouse.IsActive && warehouse.UseForSales && !warehouse.IsSystem);

    public Task<int> CountActiveForTenantAsync(Guid tenantId, IReadOnlyCollection<Guid>? ids, CancellationToken ct)
    {
        var active = _context.Businesses.Where(business => business.TenantId == tenantId && business.IsActive);
        if (ids is not null) active = active.Where(business => ids.Contains(business.BusinessId));
        return active.CountAsync(ct);
    }

    public Task<bool> IsActiveOrderCenterAsync(Guid tenantId, Guid centerId, CancellationToken ct) =>
        _context.Database.SqlQuery<bool>($"""
            SELECT CONVERT(bit, CASE WHEN EXISTS(
              SELECT 1 FROM dbo.AccountingCostCenters WITH(HOLDLOCK)
              WHERE TenantId={tenantId} AND CostCenterId={centerId} AND IsActive=1)
              THEN 1 ELSE 0 END) AS [Value]
            """).SingleAsync(ct);

    public Task<BusinessOrderWarehouse?> FindOrderSalesWarehouseAsync(Guid businessId, Guid warehouseId, CancellationToken ct) =>
        ProjectOrderSalesWarehouses(OrderSalesWarehouses(businessId).Where(warehouse => warehouse.WarehouseId == warehouseId))
            .SingleOrDefaultAsync(ct);

    public async Task<(IReadOnlyList<BusinessOrderWarehouse> Items, int TotalCount)> GetOrderSalesWarehousesAsync(
        Guid businessId, string search, int skip, int take, CancellationToken ct)
    {
        var query = OrderSalesWarehouses(businessId);
        if (search.Length > 0)
            query = query.Where(warehouse => warehouse.Name.Contains(search) || warehouse.Code.Contains(search));

        var count = await query.CountAsync(ct);
        var items = await ProjectOrderSalesWarehouses(query.OrderBy(warehouse => warehouse.Code)
            .ThenBy(warehouse => warehouse.WarehouseId)
            .Skip(skip).Take(take))
            .ToListAsync(ct);
        return (items, count);
    }

    private static IQueryable<BusinessOrderWarehouse> ProjectOrderSalesWarehouses(
        IQueryable<Data.ReadModels.InventoryWarehouseScopeRow> query) =>
        query.Select(warehouse => new BusinessOrderWarehouse(warehouse.WarehouseId, warehouse.Code, warehouse.Name,
            warehouse.AllowNegativeStockSales));
}


