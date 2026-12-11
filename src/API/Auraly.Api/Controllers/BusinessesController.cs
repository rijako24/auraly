using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Auraly.Platform.Application.Common.DTOs;
using Auraly.Platform.Application.Identity.DTOs;
using Auraly.Platform.Application.Identity.Interfaces;
using Auraly.Platform.Domain.Repositories;
using Auraly.Api.Authorization;
using Auraly.Api.Extensions;

namespace Auraly.Api.Controllers;

[ApiController]
[Route("api/v1/businesses")]
[Authorize]
public class BusinessesController : ControllerBase
{
    private readonly IBusinessAdminService _businessService;

    private readonly IExecutionAccessResolver _access;

    public BusinessesController(IBusinessAdminService businessService, IExecutionAccessResolver access)
    {
        _businessService = businessService;
        _access = access;
    }

    [HttpGet]
    [PermissionAuthorize("businesses.read")]
    public async Task<ActionResult<PagedResponse<BusinessDto>>> GetAll(
        [FromQuery] PagedRequest request, CancellationToken ct)
    {
        return Ok(await _businessService.GetPagedByTenantAsync(
            User.GetTenantId(), request, ct));
    }

    [HttpGet("{businessId:guid}")]
    [PermissionAuthorize("businesses.read")]
    public async Task<ActionResult<BusinessDto>> GetById(Guid businessId, CancellationToken ct)
    {
        return Ok(await _businessService.GetByIdAsync(
            User.GetTenantId(), false, businessId, ct));
    }

    [HttpGet("{businessId:guid}/order-sales-warehouses")]
    [PermissionAuthorize("businesses.read")]
    public async Task<ActionResult<PagedResponse<BusinessOrderWarehouse>>> GetOrderSalesWarehouses(
        Guid businessId, [FromQuery] int page = 1, [FromQuery] string? search = null,
        CancellationToken ct = default)
    {
        if (!await HasBusinessPermissionAsync(businessId, "businesses.read", ct))
            return Forbid();
        return Ok(await _businessService.GetOrderSalesWarehousesAsync(
            User.GetTenantId(), businessId, page, search, ct));
    }

    [HttpGet("{businessId:guid}/price-channel-impact")]
    [PermissionAuthorize("businesses.read")]
    public async Task<ActionResult<BusinessPriceChannelImpact>> PriceChannelImpact(Guid businessId,
        [FromQuery] bool shared, [FromQuery] bool active, CancellationToken ct)
    {
        if (!await HasBusinessPermissionAsync(businessId, active ? "businesses.update" : "businesses.delete", ct))
            return Forbid();
        return Ok(await _businessService.GetPriceChannelImpactAsync(User.GetTenantId(), businessId, shared, active, ct));
    }

    [HttpPost]
    [PermissionAuthorize("businesses.create")]
    public async Task<ActionResult<BusinessDto>> Create(
        [FromBody] CreateBusinessRequest request, CancellationToken ct)
    {
        var result = await _businessService.CreateAsync(User.GetTenantId(), request, ct);
        return CreatedAtAction(nameof(GetById), new { businessId = result.BusinessId }, result);
    }

    [HttpPut("{businessId:guid}")]
    [PermissionAuthorize("businesses.update")]
    public async Task<ActionResult<BusinessDto>> Update(
        Guid businessId, [FromBody] UpdateBusinessRequest request, CancellationToken ct)
    {
        var changesOrderSettings = request.RestaurantOrdersWhatsAppNumber is not null ||
            request.OrderSalesWarehouseId is not null || request.ClearOrderSalesWarehouse;
        if ((changesOrderSettings || request.SharesProductPrices.HasValue) && !await HasBusinessPermissionAsync(businessId, "businesses.update", ct))
            return Forbid();
        return Ok(await _businessService.UpdateAsync(
            User.GetTenantId(), false, businessId, request, ct));
    }

    [HttpDelete("{businessId:guid}")]
    [PermissionAuthorize("businesses.delete")]
    public async Task<IActionResult> Deactivate(Guid businessId, CancellationToken ct, [FromQuery] string? priceChannelConfirmation = null)
    {
        if (!await HasBusinessPermissionAsync(businessId, "businesses.delete", ct)) return Forbid();
        await _businessService.DeactivateAsync(User.GetTenantId(), false, businessId, ct, priceChannelConfirmation);
        return NoContent();
    }

    private Task<bool> HasBusinessPermissionAsync(Guid businessId, string permission, CancellationToken ct) =>
        Guid.TryParse(User.FindFirst("business_id")?.Value, out var selected) && selected == businessId
            ? Task.FromResult(User.HasPermission(permission))
            : _access.HasPermissionForBusinessesAsync(User.GetUserId(), User.GetTenantId(), [businessId], permission, ct);
}
