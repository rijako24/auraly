using Auraly.BuildingBlocks.Application.Synchronization;
using Auraly.Contracts.Catalog;
using Auraly.Platform.Application.Common.DTOs;
using Auraly.Platform.Application.Common.Exceptions;
using Auraly.Platform.Application.Common.Interfaces;
using Auraly.Platform.Application.Identity.DTOs;
using Auraly.Platform.Application.Identity.Interfaces;
using Auraly.Platform.Application.Identity.Services;
using Auraly.Platform.Domain.Entities;
using Auraly.Platform.Domain.Enums;
using Auraly.Platform.Domain.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Auraly.Platform.Tests.Identity;

public sealed class BusinessPointOfSaleModeTests
{
    private readonly Mock<IUnitOfWork> _work = new();
    private readonly Mock<IBusinessRepository> _businesses = new();
    private readonly Mock<IReferenceOptionStore> _options = new(MockBehavior.Strict);
    private readonly Mock<IBusinessDefaultsProvisioner> _defaults = new();
    private readonly Mock<IPosPricingSynchronizationWriter> _pricingSynchronization = new();
    private readonly Mock<IPosSynchronizationOutboxDispatcher> _synchronization = new();
    private readonly Business _business = new()
    {
        BusinessId = Guid.NewGuid(), TenantId = Guid.NewGuid(), Name = "Sede",
        PointOfSaleMode = PointOfSaleModes.RestaurantBar
    };
    private BusinessAdminService Service => new(
        _work.Object, _defaults.Object, Mock.Of<ICorrelationIdProvider>(),
        NullLogger<BusinessAdminService>.Instance, _options.Object, TimeProvider.System,
        _pricingSynchronization.Object, _synchronization.Object);

    public BusinessPointOfSaleModeTests()
    {
        _work.SetupGet(work => work.Businesses).Returns(_businesses.Object);
        _work.Setup(work => work.ExecuteInTransactionAsync(It.IsAny<Func<Task>>(), It.IsAny<CancellationToken>()))
            .Returns((Func<Task> action, CancellationToken _) => action());
        _businesses.Setup(repo => repo.GetByIdAsync(_business.BusinessId)).ReturnsAsync(_business);
    }

    [Fact]
    public async Task Omitted_mode_preserves_restaurant_and_does_not_read_the_catalog_or_reload_the_business()
    {
        var result = await Service.UpdateAsync(_business.TenantId, false, _business.BusinessId,
            new("Nombre actualizado", null, null, null, null, null, null), default);

        Assert.Equal(PointOfSaleModes.RestaurantBar, result.PointOfSaleMode);
        Assert.Equal("Nombre actualizado", result.Name);
        _businesses.Verify(repo => repo.GetByIdAsync(_business.BusinessId), Times.Once);
        _work.Verify(work => work.SaveChangesAsync(default), Times.Once);
        _defaults.Verify(value => value.ProvisionRestaurantReasonsAsync(
            _business.TenantId, _business.BusinessId, default), Times.Never);
        _options.VerifyNoOtherCalls();
        _pricingSynchronization.VerifyNoOtherCalls();
        _synchronization.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Waiter_policy_is_saved_without_reloading_the_business_or_reading_mode_options()
    {
        var result = await Service.UpdateAsync(_business.TenantId, false, _business.BusinessId,
            new(null, null, null, null, null, null, null,
                RestaurantRequireWaiterCredential: false), default);

        Assert.False(result.RestaurantRequireWaiterCredential);
        Assert.False(result.RestaurantRestrictTableToWaiter);
        _businesses.Verify(repo => repo.GetByIdAsync(_business.BusinessId), Times.Once);
        _work.Verify(work => work.SaveChangesAsync(default), Times.Once);
        _options.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7.5)]
    [InlineData(10)]
    public async Task Restaurant_tip_setting_is_saved_for_the_sede(decimal percent)
    {
        var result = await Service.UpdateAsync(_business.TenantId, false, _business.BusinessId,
            new(null, null, null, null, null, null, null,
                RestaurantSuggestedTipPercent: percent), default);

        Assert.Equal(percent, result.RestaurantSuggestedTipPercent);
        _work.Verify(work => work.SaveChangesAsync(default), Times.Once);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(10.01)]
    [InlineData(1.234)]
    public async Task Suggested_tip_outside_valid_range_is_rejected(decimal percent)
    {
        await Assert.ThrowsAsync<DomainValidationException>(() => Service.UpdateAsync(
            _business.TenantId, false, _business.BusinessId,
            new(null, null, null, null, null, null, null,
                RestaurantSuggestedTipPercent: percent), default));
        _work.Verify(work => work.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Restaurant_order_number_is_returned_by_the_existing_write_without_extra_reads()
    {
        const string number = "+573000000001";
        var result = await Service.UpdateAsync(_business.TenantId, false, _business.BusinessId,
            new(null, null, null, null, null, null, null,
                RestaurantOrdersWhatsAppNumber: number), default);

        Assert.Equal(number, result.RestaurantOrdersWhatsAppNumber);
        _businesses.Verify(repo => repo.GetByIdAsync(_business.BusinessId), Times.Once);
        _work.Verify(work => work.SaveChangesAsync(default), Times.Once);
        _options.VerifyNoOtherCalls();
        _pricingSynchronization.VerifyNoOtherCalls();
        _synchronization.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("573000000001")]
    [InlineData("+073000000001")]
    [InlineData("+573000000001 ext 12")]
    [InlineData("+5730000000000000")]
    public async Task Invalid_order_number_is_rejected_before_mutating_the_business(string number)
    {
        await Assert.ThrowsAsync<DomainValidationException>(() => Service.UpdateAsync(
            _business.TenantId, false, _business.BusinessId,
            new("Nombre no guardado", null, null, null, null, null, null,
                RestaurantOrdersWhatsAppNumber: number), default));

        Assert.Equal("Sede", _business.Name);
        _work.Verify(work => work.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Exclusive_waiter_policy_cannot_disable_credential()
    {
        await Assert.ThrowsAsync<DomainValidationException>(() => Service.UpdateAsync(
            _business.TenantId, false, _business.BusinessId,
            new(null, null, null, null, null, null, null,
                RestaurantRequireWaiterCredential: false,
                RestaurantRestrictTableToWaiter: true), default));

        _work.Verify(work => work.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(PointOfSaleModes.DirectSale)]
    [InlineData(PointOfSaleModes.Store)]
    public async Task Mode_change_validates_once_and_returns_the_saved_value_without_refetching(string mode)
    {
        SetActiveModes(mode);
        var result = await Service.UpdateAsync(_business.TenantId, false, _business.BusinessId,
            ChangeMode(mode), default);

        Assert.Equal(mode, result.PointOfSaleMode);
        _options.Verify(store => store.ListAsync(PointOfSaleModes.CatalogCode, default), Times.Once);
        _businesses.Verify(repo => repo.GetByIdAsync(_business.BusinessId), Times.Once);
        _work.Verify(work => work.SaveChangesAsync(default), Times.Once);
        _defaults.Verify(value => value.ProvisionRestaurantReasonsAsync(
            _business.TenantId, _business.BusinessId, default), Times.Never);
        _pricingSynchronization.Verify(value => value.EnqueueBusinessesAsync(
            It.Is<IReadOnlyCollection<Guid>>(ids => ids.Count == 1 && ids.Contains(_business.BusinessId)), default), Times.Once);
        _synchronization.Verify(value => value.DispatchPendingAsync(
            _business.TenantId, _business.BusinessId, default), Times.Once);
    }

    [Theory]
    [InlineData("")]
    [InlineData("directsale")]
    [InlineData("Restaurant")]
    [InlineData("RestaurantBar ")]
    public async Task Unknown_modes_are_rejected_before_any_catalog_read_or_write(string mode)
    {
        await Assert.ThrowsAsync<DomainValidationException>(() => Service.UpdateAsync(
            _business.TenantId, false, _business.BusinessId, ChangeMode(mode), default));
        _options.VerifyNoOtherCalls();
        _work.Verify(work => work.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Inactive_mode_cannot_be_selected_and_rejection_does_not_change_other_fields()
    {
        SetActiveModes();
        await Assert.ThrowsAsync<DomainValidationException>(() => Service.UpdateAsync(
            _business.TenantId, false, _business.BusinessId,
            ChangeMode(PointOfSaleModes.DirectSale) with { Name = "No guardar" }, default));
        Assert.Equal("Sede", _business.Name);
        Assert.Equal(PointOfSaleModes.RestaurantBar, _business.PointOfSaleMode);
        _work.Verify(work => work.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Another_tenant_cannot_read_or_change_the_mode()
    {
        await Assert.ThrowsAsync<NotFoundException>(() => Service.UpdateAsync(
            Guid.NewGuid(), false, _business.BusinessId, ChangeMode(PointOfSaleModes.DirectSale), default));
        _options.VerifyNoOtherCalls();
        _work.Verify(work => work.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(100)]
    public async Task Paged_business_reads_do_not_query_modes_per_item(int size)
    {
        var items = Enumerable.Range(0, size).Select(_ => new Business
        {
            BusinessId = Guid.NewGuid(), TenantId = _business.TenantId
        }).ToList();
        _businesses.Setup(repo => repo.GetPagedByTenantIdAsync(_business.TenantId, 2, size, null, default))
            .ReturnsAsync((items, size * 3));
        await Service.GetPagedByTenantAsync(_business.TenantId, new PagedRequest { Page = 2, PageSize = size }, default);
        _businesses.Verify(repo => repo.GetPagedByTenantIdAsync(_business.TenantId, 2, size, null, default), Times.Once);
        _options.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Legacy_create_defaults_to_direct_sale_and_provisions_the_same_warehouses()
    {
        SetActiveModes(PointOfSaleModes.DirectSale);
        var tenants = new Mock<ITenantRepository>();
        tenants.Setup(repo => repo.GetByIdForCapacityUpdateAsync(_business.TenantId, default))
            .ReturnsAsync(new Tenant { TenantId = _business.TenantId });
        _work.SetupGet(work => work.Tenants).Returns(tenants.Object);
        _work.Setup(work => work.ExecuteInTransactionAsync(It.IsAny<Func<Task>>(), default))
            .Returns((Func<Task> action, CancellationToken _) => action());
        var sourceId = Guid.NewGuid();

        var result = await Service.CreateAsync(_business.TenantId,
            new("Nueva sede", null, null, null, null, null, PriceSourceBusinessId: sourceId), default);

        Assert.Equal(PointOfSaleModes.DirectSale, result.PointOfSaleMode);
        _defaults.Verify(provisioner => provisioner.ProvisionWarehousesAsync(
            _business.TenantId, result.BusinessId, sourceId, It.IsAny<string>(), default), Times.Once);
        _businesses.Verify(repo => repo.CreateAsync(It.Is<Business>(business =>
            business.PointOfSaleMode == PointOfSaleModes.DirectSale)), Times.Once);
    }

    [Fact]
    public async Task Restaurant_create_can_choose_selection_without_credential()
    {
        SetActiveModes(PointOfSaleModes.RestaurantBar);
        var tenants = new Mock<ITenantRepository>();
        tenants.Setup(repo => repo.GetByIdForCapacityUpdateAsync(_business.TenantId, default))
            .ReturnsAsync(new Tenant { TenantId = _business.TenantId });
        _work.SetupGet(work => work.Tenants).Returns(tenants.Object);
        _work.Setup(work => work.ExecuteInTransactionAsync(It.IsAny<Func<Task>>(), default))
            .Returns((Func<Task> action, CancellationToken _) => action());

        var result = await Service.CreateAsync(_business.TenantId,
            new("Restaurante", null, null, null, null, null,
                PointOfSaleMode: PointOfSaleModes.RestaurantBar,
                RestaurantRequireWaiterCredential: false), default);

        Assert.False(result.RestaurantRequireWaiterCredential);
        Assert.False(result.RestaurantRestrictTableToWaiter);
        _businesses.Verify(repo => repo.CreateAsync(It.Is<Business>(business =>
            business.PointOfSaleMode == PointOfSaleModes.RestaurantBar &&
            !business.RestaurantRequireWaiterCredential)), Times.Once);
        _defaults.Verify(value => value.ProvisionWarehousesAsync(
            _business.TenantId, result.BusinessId, It.IsAny<Guid>(), It.IsAny<string>(), default), Times.Once);
        _defaults.Verify(value => value.ProvisionRestaurantReasonsAsync(
            _business.TenantId, result.BusinessId, default), Times.Never);
    }

    [Theory]
    [InlineData("America/New_York", "America/New_York")]
    [InlineData(" SA Pacific Standard Time ", "America/Bogota")]
    [InlineData("UTC", "Etc/UTC")]
    public async Task Time_zone_is_validated_and_returned_in_browser_format_without_extra_reads(string configured, string expected)
    {
        var result = await Service.UpdateAsync(_business.TenantId, false, _business.BusinessId,
            new(null, null, null, null, null, null, configured), default);

        Assert.Equal(expected, result.TimeZone);
        Assert.Equal(expected, _business.TimeZone);
        _businesses.Verify(repo => repo.GetByIdAsync(_business.BusinessId), Times.Once);
        _work.Verify(work => work.SaveChangesAsync(default), Times.Once);
        _options.VerifyNoOtherCalls();
        _pricingSynchronization.VerifyNoOtherCalls();
        _synchronization.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("America/Invalid")]
    public async Task Invalid_time_zone_cannot_change_any_business_field(string configured)
    {
        await Assert.ThrowsAsync<DomainValidationException>(() => Service.UpdateAsync(
            _business.TenantId, false, _business.BusinessId,
            new("No guardar", null, null, null, null, null, configured), default));

        Assert.Equal("Sede", _business.Name);
        Assert.Equal("America/Bogota", _business.TimeZone);
        _work.Verify(work => work.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    private void SetActiveModes(params string[] codes) => _options
        .Setup(store => store.ListAsync(PointOfSaleModes.CatalogCode, default))
        .ReturnsAsync(codes.Select(code => new ReferenceOption(Guid.NewGuid(), code, code, null, 0)).ToList());

    private static UpdateBusinessRequest ChangeMode(string code) =>
        new(null, null, null, null, null, null, null, PointOfSaleMode: code);
}
