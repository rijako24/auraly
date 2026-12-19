using System.Net.Http.Json;
using Auraly.Contracts.Catalog;
using Auraly.Contracts.Sales;

namespace Auraly.Pos.Edge.Infrastructure;

public sealed record PosDeviceCredentials(Guid DeviceId, string Secret);
public sealed record PosOperationalScope(Guid BusinessId, Guid WarehouseId);

public interface IPosSynchronizationEventSink
{
    void Record(string level, string category, string title, string? detail = null);
    void ProductReceived(PosCatalogItem product, PosCatalogItem? previous, bool bootstrap);
    void CustomerReceived(PosCustomerPricing customer, PosCustomerPricing? previous);
    void ChannelTierReceived(
        PosPriceChannelTier tier,
        PosPriceChannelTier? previous,
        string? productName);
}

public interface IPosWarehousePolicySink
{
    Task ApplyAsync(bool allowsNegativeStock, CancellationToken cancellationToken = default);
}

public interface IPosSynchronizationProgressSink
{
    void Publish();
}

public sealed class PosCatalogSynchronizer(
    HttpClient httpClient,
    PosCatalogStore store,
    PosDeviceCredentials credentials,
    PosOperationalScope scope,
    IPosSynchronizationEventSink? events = null,
    IPosWarehousePolicySink? warehousePolicy = null,
    IPosSynchronizationProgressSink? progress = null) : IPosInventoryAvailabilityClient
{
    private readonly SemaphoreSlim synchronizationGate = new(1, 1);
    private static readonly string[] OperationalReferenceCatalogs =
        ["payment-method", "card-franchise", "sales-document-type", "cash-denomination"];

    public async Task SynchronizeAsync(CancellationToken cancellationToken = default)
    {
        await synchronizationGate.WaitAsync(cancellationToken);
        try { await SynchronizeCatalogCoreAsync(cancellationToken); }
        finally { synchronizationGate.Release(); }
    }

    private async Task SynchronizeCatalogCoreAsync(CancellationToken cancellationToken)
    {
        await store.InitializeAsync(cancellationToken);
        var status = await store.StatusAsync(cancellationToken);
        var initialSynchronization = status.Status is "Empty" or "Invalid" or "Bootstrapping";
        if (status.Status is "Empty" or "Invalid")
        {
            var session = await SendAsync<CatalogSyncSessionResponse>(
                HttpMethod.Post,
                $"api/pos/v1/catalog/sync-sessions?{ScopeQuery}",
                content: null,
                cancellationToken);
            await store.BeginBootstrapAsync(session, cancellationToken);
            progress?.Publish();
            status = await store.StatusAsync(cancellationToken);
        }

        if (status.Status == "Bootstrapping")
        {
            if (status.SessionId is null)
                throw new InvalidOperationException("The durable bootstrap state has no server session.");
            var cursor = status.NextPageCursor;
            while (status.ProcessedProducts < status.TotalProducts)
            {
                var path = $"api/pos/v1/catalog/sync-sessions/{status.SessionId:D}/pages?{ScopeQuery}&pageSize=1000";
                if (!string.IsNullOrWhiteSpace(cursor))
                    path += $"&cursor={Uri.EscapeDataString(cursor)}";
                CatalogBootstrapPage page;
                try
                {
                    page = await SendAsync<CatalogBootstrapPage>(
                        HttpMethod.Get, path, content: null, cancellationToken);
                }
                catch (HttpRequestException exception) when (
                    exception.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.Gone)
                {
                    await store.InvalidateBootstrapAsync(cancellationToken);
                    throw new InvalidDataException(
                        "La sesión de preparación venció. Pulsa Reintentar para iniciar una descarga nueva.", exception);
                }
                await store.ApplyBootstrapPageAsync(page, cancellationToken);
                progress?.Publish();
                if (!page.HasMore)
                {
                    break;
                }
                cursor = page.NextCursor;
                status = await store.StatusAsync(cancellationToken);
            }
        }

        if (initialSynchronization)
        {
            await SynchronizeConfigurationCoreAsync(cancellationToken, initialSynchronization: true);
            await SynchronizeCustomersCoreAsync(cancellationToken);
            await SynchronizeSellersCoreAsync(cancellationToken);
            await store.PromoteBootstrapAsync(cancellationToken);
            progress?.Publish();
        }

        while (true)
        {
            status = await store.StatusAsync(cancellationToken);
            var page = await SendAsync<CatalogDeltaPage>(
                HttpMethod.Get,
                $"api/pos/v1/catalog/changes?{ScopeQuery}&cursor={status.Cursor}&pageSize=1000",
                content: null,
                cancellationToken);
            var previousProducts = events is null ? null : await store.GetByProductIdsAsync(
                page.Changes.Select(change => change.Product.ProductId).ToArray(), cancellationToken);
            await store.ApplyChangesAsync(page, cancellationToken);
            if (events is not null && previousProducts is not null)
                foreach (var change in page.Changes)
                    events.ProductReceived(change.Product,
                        previousProducts.GetValueOrDefault(change.Product.ProductId), bootstrap: false);
            progress?.Publish();
            if (!page.HasMore) break;
        }
    }

    public async Task SynchronizeCustomersAsync(CancellationToken cancellationToken = default)
    {
        await synchronizationGate.WaitAsync(cancellationToken);
        try
        {
            await store.InitializeAsync(cancellationToken);
            await SynchronizeCustomersCoreAsync(cancellationToken);
        }
        finally { synchronizationGate.Release(); }
    }

    private async Task SynchronizeCustomersCoreAsync(CancellationToken cancellationToken)
    {
        var cursor = await store.CustomerCursorAsync(cancellationToken);
        if (cursor is null)
        {
            var bootstrap = await store.CustomerBootstrapStatusAsync(cancellationToken);
            if (!bootstrap.Active)
            {
                await store.BeginCustomerBootstrapAsync(cancellationToken);
                bootstrap = (true, null);
            }
            var next = bootstrap.NextCursor;
            while (true)
            {
                var path = $"api/pos/v1/customers/bootstrap?{ScopeQuery}&pageSize=1000";
                if (!string.IsNullOrWhiteSpace(next))
                    path += $"&cursor={Uri.EscapeDataString(next)}";
                var page = await SendAsync<PosCustomerBootstrapPage>(
                    HttpMethod.Get, path, null, cancellationToken);
                await store.ApplyCustomerBootstrapPageAsync(page, cancellationToken);
                progress?.Publish();
                if (!page.HasMore) break;
                next = page.NextCursor;
            }
            cursor = await store.CustomerCursorAsync(cancellationToken) ?? 0;
        }

        while (true)
        {
            var page = await SendAsync<PosCustomerDeltaPage>(
                HttpMethod.Get,
                $"api/pos/v1/customers/changes?{ScopeQuery}&cursor={cursor.Value}&pageSize=1000",
                null,
                cancellationToken);
            var previousCustomers = events is null ? null : await store.GetCustomersByIdsAsync(
                page.Changes.Where(change => change.Customer is not null)
                    .Select(change => change.CustomerId).Distinct().ToArray(), cancellationToken);
            await store.ApplyCustomerChangesAsync(page, cancellationToken);
            if (events is not null && previousCustomers is not null)
                foreach (var change in page.Changes)
                {
                    var previous = previousCustomers.GetValueOrDefault(change.CustomerId);
                    if (change.Customer is { } customer && !CustomerEquals(previous, customer))
                        events.CustomerReceived(customer, previous);
                }
            progress?.Publish();
            cursor = page.ToCursor;
            if (!page.HasMore) break;
        }
    }

    public async Task SynchronizeSellersAsync(CancellationToken cancellationToken = default)
    {
        await synchronizationGate.WaitAsync(cancellationToken);
        try
        {
            await store.InitializeAsync(cancellationToken);
            await SynchronizeSellersCoreAsync(cancellationToken);
        }
        finally { synchronizationGate.Release(); }
    }

    private async Task SynchronizeSellersCoreAsync(CancellationToken ct)
    {
        var state = await store.SellerSynchronizationStateAsync(ct);
        if (state.Cursor is null)
        {
            if (!state.Bootstrapping) await store.BeginSellerBootstrapAsync(ct);
            var next = state.Next;
            while (true)
            {
                var path = $"api/pos/v1/sellers/bootstrap?{ScopeQuery}&pageSize=1000";
                if (next is not null) path += $"&cursor={Uri.EscapeDataString(next)}";
                var page = await SendAsync<PosSellerBootstrapPage>(HttpMethod.Get, path, null, ct);
                await store.ApplySellerBootstrapPageAsync(page, ct);
                progress?.Publish();
                if (!page.HasMore) break;
                next = page.NextCursor;
            }
            state = await store.SellerSynchronizationStateAsync(ct);
        }
        var cursor = state.Cursor ?? throw new InvalidDataException("No se completó la descarga de vendedores.");
        while (true)
        {
            var page = await SendAsync<PosSellerDeltaPage>(HttpMethod.Get,
                $"api/pos/v1/sellers/changes?{ScopeQuery}&cursor={cursor}&pageSize=1000", null, ct);
            await store.ApplySellerChangesAsync(page, ct);
            progress?.Publish();
            cursor = page.ToCursor;
            if (!page.HasMore) break;
        }
    }

    public async Task SynchronizeConfigurationAsync(CancellationToken cancellationToken = default)
    {
        await synchronizationGate.WaitAsync(cancellationToken);
        try
        {
            await store.InitializeAsync(cancellationToken);
            await SynchronizeConfigurationCoreAsync(cancellationToken, initialSynchronization: false);
        }
        finally { synchronizationGate.Release(); }
    }

    private async Task SynchronizeConfigurationCoreAsync(
        CancellationToken cancellationToken,
        bool initialSynchronization)
    {
        if (!initialSynchronization)
        {
            var localCursor = await store.ConfigurationCursorAsync(cancellationToken);
            var remote = await SendAsync<PosCursorResponse>(
                HttpMethod.Get, $"api/pos/v1/pricing/cursor?{ScopeQuery}", null, cancellationToken);
            if (localCursor is not null && localCursor.Value >= remote.Cursor) return;
        }
        var previousPricing = events is null || initialSynchronization
            ? null
            : await store.ReadPricingSnapshotAsync(cancellationToken);
        var pricing = await SendAsync<PosPricingSnapshot>(
            HttpMethod.Get,
            $"api/pos/v1/pricing/snapshot?{ScopeQuery}",
            content: null,
            cancellationToken);
        if (previousPricing is not null)
        {
            var previousCustomers = previousPricing.Customers.ToDictionary(item => item.CustomerId);
            foreach (var customer in pricing.Customers)
            {
                previousCustomers.TryGetValue(customer.CustomerId, out var previous);
                if (!CustomerEquals(previous, customer))
                    events!.CustomerReceived(customer, previous);
            }

            var previousTiers = previousPricing.PriceChannelTiers.ToDictionary(TierKey);
            var changedTiers = pricing.PriceChannelTiers
                .Select(tier => (Current: tier, Previous: previousTiers.GetValueOrDefault(TierKey(tier))))
                .Where(change => change.Previous != change.Current).ToArray();
            var products = await store.GetByProductIdsAsync(
                changedTiers.Select(change => change.Current.ProductId).ToArray(), cancellationToken);
            foreach (var change in changedTiers)
            {
                events!.ChannelTierReceived(change.Current, change.Previous,
                    products.GetValueOrDefault(change.Current.ProductId)?.Name);
            }
        }
        // A failed later download must not acknowledge the configuration cursor.
        // The final atomic charge promotion commits the cursor only after every
        // component was received successfully.
        await store.ApplyPricingSnapshotAsync(pricing with { ConfigurationCursor = null }, cancellationToken);
        progress?.Publish();
        if (pricing.WarehouseAllowsNegativeStock is { } allowsNegativeStock
            && warehousePolicy is not null)
            await warehousePolicy.ApplyAsync(allowsNegativeStock, cancellationToken);
        foreach (var catalogCode in OperationalReferenceCatalogs)
        {
            var options = await SendAsync<IReadOnlyList<ReferenceOption>>(
                HttpMethod.Get,
                $"api/commerce/v1/reference-options/{Uri.EscapeDataString(catalogCode)}",
                content: null,
                cancellationToken);
            await store.ApplyReferenceOptionsAsync(catalogCode, options, cancellationToken);
            progress?.Publish();
        }
        var settlementConfiguration = await SendAsync<PosAccountingSettlementConfiguration>(
            HttpMethod.Get,
            "api/pos/v1/accounting/settlement-configuration",
            content: null,
            cancellationToken);
        await store.ApplySettlementConfigurationAsync(settlementConfiguration, cancellationToken);
        progress?.Publish();
        var configurationCursor = pricing.ConfigurationCursor
            ?? throw new InvalidDataException("El servidor no entregó el cursor de configuración.");
        var pageNumber = 1;
        InvoiceChargePage chargePage;
        do
        {
            chargePage = await SendAsync<InvoiceChargePage>(HttpMethod.Get,
                $"api/pos/v1/invoice-charges?businessId={scope.BusinessId:D}&page={pageNumber}&throughCursor={configurationCursor}",
                null, cancellationToken);
            if (chargePage.Page != pageNumber)
                throw new InvalidDataException("La página de cargos no corresponde a la solicitada.");
            await store.StageInvoiceChargePageAsync(scope.BusinessId, configurationCursor, chargePage, cancellationToken);
            pageNumber++;
        } while (pageNumber <= chargePage.TotalPages);
        await store.PromoteInvoiceChargesAsync(scope.BusinessId, configurationCursor, chargePage.TotalCount, cancellationToken);
        progress?.Publish();
    }

    public async Task<InventoryAvailabilityResponse> CheckAvailabilityAsync(
        InventoryAvailabilityRequest request,
        CancellationToken cancellationToken = default) =>
        await SendAsync<InventoryAvailabilityResponse>(
            HttpMethod.Post,
            $"api/pos/v1/inventory/availability?businessId={scope.BusinessId:D}",
            JsonContent.Create(request),
            cancellationToken);

    public async Task<IReadOnlyList<InventoryAvailabilityResponse>> CheckAvailabilityBatchAsync(
        InventoryAvailabilityBatchRequest request,
        CancellationToken cancellationToken = default) =>
        await SendAsync<IReadOnlyList<InventoryAvailabilityResponse>>(
            HttpMethod.Post,
            $"api/pos/v1/inventory/availability-batch?businessId={scope.BusinessId:D}",
            JsonContent.Create(request),
            cancellationToken);

    private string ScopeQuery =>
        $"businessId={scope.BusinessId:D}&warehouseId={scope.WarehouseId:D}";

    private static (Guid PriceChannelId, Guid ProductId, decimal MinimumQuantity) TierKey(
        PosPriceChannelTier item) =>
        (item.PriceChannelId, item.ProductId, item.MinimumQuantity);

    private static bool CustomerEquals(
        PosCustomerPricing? previous,
        PosCustomerPricing current) =>
        previous is not null &&
        previous.CustomerId == current.CustomerId &&
        previous.Identification == current.Identification &&
        previous.Name == current.Name &&
        previous.PriceChannelId == current.PriceChannelId &&
        previous.IsActive == current.IsActive &&
        previous.RequiresElectronicInvoice == current.RequiresElectronicInvoice &&
        previous.AppliesWithholding == current.AppliesWithholding &&
        previous.TaxJurisdictionCode == current.TaxJurisdictionCode &&
        (previous.WithholdingPreferencesJson ?? "[]") == (current.WithholdingPreferencesJson ?? "[]") &&
        previous.IsCreditEnabled == current.IsCreditEnabled &&
        previous.CreditLimit == current.CreditLimit &&
        previous.AvailableCredit == current.AvailableCredit &&
        previous.DefaultDueDays == current.DefaultDueDays &&
        previous.PriceChannelValidFrom == current.PriceChannelValidFrom &&
        previous.PriceChannelValidUntil == current.PriceChannelValidUntil &&
        (previous.Sites ?? []).SequenceEqual(current.Sites ?? []) &&
        (previous.TaxResponsibilities ?? []).SequenceEqual(
            current.TaxResponsibilities ?? [], StringComparer.Ordinal);

    private async Task<T> SendAsync<T>(
        HttpMethod method,
        string path,
        HttpContent? content,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Add("X-Auraly-Device-Id", credentials.DeviceId.ToString("D"));
        request.Headers.Add("X-Auraly-Device-Secret", credentials.Secret);
        using var response = await httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var detail = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new HttpRequestException(
                $"Auraly Server rejected catalog synchronization with " +
                $"{(int)response.StatusCode}: {detail}",
                null,
                response.StatusCode);
        }
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: cancellationToken)
            ?? throw new InvalidDataException("The Auraly server returned an empty catalog response.");
    }

    private sealed record PosCursorResponse(long Cursor);
}
