using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Auraly.Application.Sales;
using Auraly.BuildingBlocks.Domain.Payments;
using Auraly.Commerce.Accounting.Contracts;
using Auraly.Commerce.Taxation.Contracts;
using Auraly.Contracts.Returns;
using Auraly.Contracts.Catalog;
using Auraly.Contracts.Orders;
using Auraly.Contracts.Dispatching;
using Auraly.Contracts.Sales;
using Auraly.Infrastructure.Persistence;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed class RestaurantCheckoutTests(ServerSliceFixture fixture, ITestOutputHelper output)
{
    [Fact]
    public async Task Order_series_are_stable_per_site_and_unique_within_the_tenant()
    {
        var tenant = Guid.NewGuid();
        var neighborTenant = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var neighbor = Guid.NewGuid();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var seed = new SqlCommand("""
                INSERT dbo.Tenants(TenantId,Name,Email,IsActive)
                VALUES(@Tenant,N'Series',CONCAT(@Tenant,N'@test.invalid'),0),
                      (@NeighborTenant,N'Series Neighbor',CONCAT(@NeighborTenant,N'@test.invalid'),0);
                INSERT dbo.Businesses(BusinessId,TenantId,Name,Description,Address,Phone,Email,Website,IsActive)
                VALUES(@First,@Tenant,N'Centro',N'',N'',N'',N'',N'',0),
                      (@Second,@Tenant,N'Norte',N'',N'',N'',N'',N'',0),
                      (@Neighbor,@NeighborTenant,N'Centro',N'',N'',N'',N'',N'',0);
                """, connection);
            seed.Parameters.AddWithValue("@Tenant", tenant);
            seed.Parameters.AddWithValue("@NeighborTenant", neighborTenant);
            seed.Parameters.AddWithValue("@First", first);
            seed.Parameters.AddWithValue("@Second", second);
            seed.Parameters.AddWithValue("@Neighbor", neighbor);
            await seed.ExecuteNonQueryAsync();
        }

        async Task<string> AllocateAsync(Guid tenantId, Guid businessId, bool commit = true)
        {
            await using var connection = new SqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            var number = await SqlOperationalDocumentAllocator.AllocateOrderNumberAsync(connection, transaction,
                tenantId, businessId, DateTimeOffset.UtcNow, CancellationToken.None);
            if (commit) await transaction.CommitAsync();
            else await transaction.RollbackAsync();
            return number.FullNumber;
        }

        var startingNumbers = await Task.WhenAll(AllocateAsync(tenant, first), AllocateAsync(tenant, second));
        Assert.Equal(new[] { "PED01-00000001", "PED02-00000001" }, startingNumbers.Order());
        Assert.Equal("PED01-00000001", await AllocateAsync(neighborTenant, neighbor));
        Assert.Equal(51730, (await Assert.ThrowsAsync<SqlException>(() => AllocateAsync(neighborTenant, first))).Number);
        var next = startingNumbers[0][..^8] + "00000002";
        Assert.Equal(next, await AllocateAsync(tenant, first, commit: false));
        Assert.Equal(next, await AllocateAsync(tenant, first));
        Assert.Equal(startingNumbers[1][..^8] + "00000002", await AllocateAsync(tenant, second));
    }

    [Fact]
    public async Task Paid_units_are_protected_while_unpaid_units_remain_editable()
    {
        var waiterId = Guid.NewGuid();
        using var waiter = fixture.CreateUserClient(waiterId, "restaurant.attend");
        using var cashier = fixture.CreateAdminClient("businesses.update", "sales.create");
        await RegisterWaiterAndModeAsync(waiterId, Guid.NewGuid());
        try
        {
            var tableId = Guid.NewGuid();
            using (var created = await cashier.PostAsJsonAsync(
                "/api/commerce/v1/restaurant/tables",
                new CreateRestaurantTableRequest(tableId, fixture.BusinessId,
                    $"P-{tableId:N}"[..12])))
                created.EnsureSuccessStatusCode();
            using var opened = await waiter.PostAsJsonAsync(
                "/api/commerce/v1/restaurant/accounts",
                new OpenRestaurantAccountRequest(Guid.NewGuid(), tableId, fixture.WarehouseId));
            opened.EnsureSuccessStatusCode();
            var account = (await opened.Content.ReadFromJsonAsync<RestaurantAccount>())!;
            var paidId = Guid.NewGuid();
            var unpaidId = Guid.NewGuid();
            using var added = await waiter.PostAsJsonAsync(
                $"/api/commerce/v1/restaurant/accounts/{account.AccountId}/additions",
                new AddRestaurantAccountItemRequest(paidId, fixture.ProductId, 3, account.Version));
            added.EnsureSuccessStatusCode();
            var draft = (await added.Content.ReadFromJsonAsync<RestaurantAccountDraft>())!;
            var unit = draft.Additions.Single().PublicUnitPrice -
                draft.Additions.Single().PromotionDiscountPerUnit;
            using var other = await waiter.PostAsJsonAsync(
                $"/api/commerce/v1/restaurant/accounts/{account.AccountId}/additions",
                new AddRestaurantAccountItemRequest(unpaidId, fixture.ProductId, 1, draft.Account.Version));
            other.EnsureSuccessStatusCode();
            draft = (await other.Content.ReadFromJsonAsync<RestaurantAccountDraft>())!;
            var sessionId = await fixture.OpenWebWorkSessionAsync();
            using var captured = await CaptureAsync(cashier, account.AccountId,
                new CaptureRestaurantCollectionRequest(Guid.NewGuid(), sessionId, draft.Account.Version,
                    [new(paidId, 1)], [new("Cash", unit, null)]), Guid.NewGuid().ToString("N"));
            captured.EnsureSuccessStatusCode();
            var summary = (await captured.Content.ReadFromJsonAsync<RestaurantCollectionSummary>())!;
            var version = summary.AccountVersion;
            foreach (var quantity in new[] { 2m, 1m })
            {
                var change = new ChangeRestaurantAccountQuantityRequest(Guid.NewGuid(), quantity, version);
                using var reduced = await waiter.PutAsJsonAsync(
                    $"/api/commerce/v1/restaurant/accounts/{account.AccountId}/additions/{paidId}/quantity", change);
                reduced.EnsureSuccessStatusCode();
                draft = (await reduced.Content.ReadFromJsonAsync<RestaurantAccountDraft>())!;
                version = draft.Account.Version;
                Assert.Equal(1, draft.Additions.Single(item => item.AdditionId == paidId).CoveredQuantity);
                using var replay = await waiter.PutAsJsonAsync(
                    $"/api/commerce/v1/restaurant/accounts/{account.AccountId}/additions/{paidId}/quantity", change);
                replay.EnsureSuccessStatusCode();
                Assert.Equal(version, (await replay.Content.ReadFromJsonAsync<RestaurantAccountDraft>())!.Account.Version);
            }
            using (var blocked = await waiter.PutAsJsonAsync(
                $"/api/commerce/v1/restaurant/accounts/{account.AccountId}/additions/{paidId}/quantity",
                new ChangeRestaurantAccountQuantityRequest(Guid.NewGuid(), 0, version)))
            {
                Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
                Assert.Contains("Este producto tiene un pago registrado", await blocked.Content.ReadAsStringAsync());
            }
            using var removed = await waiter.PutAsJsonAsync(
                $"/api/commerce/v1/restaurant/accounts/{account.AccountId}/additions/{unpaidId}/quantity",
                new ChangeRestaurantAccountQuantityRequest(Guid.NewGuid(), 0, version));
            removed.EnsureSuccessStatusCode();
            draft = (await removed.Content.ReadFromJsonAsync<RestaurantAccountDraft>())!;
            Assert.Equal(version + 1, draft.Account.Version);
            Assert.Equal("Cancelled", draft.Additions.Single(item => item.AdditionId == unpaidId).Status);
            Assert.Equal("Direct", draft.Additions.Single(item => item.AdditionId == paidId).Status);
            using var reversed = await cashier.PostAsJsonAsync(
                $"/api/commerce/v1/restaurant/accounts/{account.AccountId}/collections/{summary.Collections.Single().CollectionId}/reverse",
                new ReverseRestaurantCollectionRequest(draft.Account.Version));
            reversed.EnsureSuccessStatusCode();
            var released = (await reversed.Content.ReadFromJsonAsync<RestaurantCollectionSummary>())!;
            Assert.Empty(released.CoveredQuantities);
            using var removeReleased = await waiter.PutAsJsonAsync(
                $"/api/commerce/v1/restaurant/accounts/{account.AccountId}/additions/{paidId}/quantity",
                new ChangeRestaurantAccountQuantityRequest(Guid.NewGuid(), 0, released.AccountVersion));
            removeReleased.EnsureSuccessStatusCode();
            Assert.All((await removeReleased.Content.ReadFromJsonAsync<RestaurantAccountDraft>())!.Additions,
                item => Assert.Equal("Cancelled", item.Status));
        }
        finally { await RestoreModeAsync(); }
    }

    [Theory]
    [InlineData("Cash", "Cash")]
    [InlineData("Cash", "DebitCard")]
    [InlineData("Cash", "CreditCard")]
    [InlineData("DebitCard", "Cash")]
    [InlineData("DebitCard", "DebitCard")]
    [InlineData("DebitCard", "CreditCard")]
    [InlineData("CreditCard", "Cash")]
    [InlineData("CreditCard", "DebitCard")]
    [InlineData("CreditCard", "CreditCard")]
    public async Task Consumption_and_tip_methods_are_persisted_separately(string saleMethod, string tipMethod)
    {
        var waiterId = Guid.NewGuid();
        using var waiter = fixture.CreateUserClient(waiterId, "restaurant.attend");
        using var cashier = fixture.CreateAdminClient("businesses.update", "sales.create");
        await RegisterWaiterAndModeAsync(waiterId, Guid.NewGuid());
        try
        {
            var tableId = Guid.NewGuid();
            using (var created = await cashier.PostAsJsonAsync(
                "/api/commerce/v1/restaurant/tables",
                new CreateRestaurantTableRequest(tableId, fixture.BusinessId,
                    $"T-{tableId:N}"[..12])))
                created.EnsureSuccessStatusCode();
            using var opened = await waiter.PostAsJsonAsync(
                "/api/commerce/v1/restaurant/accounts",
                new OpenRestaurantAccountRequest(Guid.NewGuid(), tableId, fixture.WarehouseId));
            opened.EnsureSuccessStatusCode();
            var account = (await opened.Content.ReadFromJsonAsync<RestaurantAccount>())!;
            using var added = await waiter.PostAsJsonAsync(
                $"/api/commerce/v1/restaurant/accounts/{account.AccountId}/additions",
                new AddRestaurantAccountItemRequest(Guid.NewGuid(), fixture.ProductId, 2, account.Version));
            added.EnsureSuccessStatusCode();
            var draft = (await added.Content.ReadFromJsonAsync<RestaurantAccountDraft>())!;
            var line = Assert.Single(draft.Additions);
            var unit = line.PublicUnitPrice - line.PromotionDiscountPerUnit;
            static OnlineSalesPayment Payment(string method, decimal amount, string approval) =>
                new(method, amount, null,
                    CardFranchiseCode: method == "Cash" ? null : "Visa",
                    ApprovalNumber: method == "Cash" ? null : approval,
                    TenderedAmount: method == "Cash" ? amount : null);
            var request = new CaptureRestaurantCollectionRequest(Guid.NewGuid(),
                await fixture.OpenWebWorkSessionAsync(), draft.Account.Version,
                [new(line.AdditionId, 1)], [Payment(saleMethod, unit, "CONSUMO")],
                Payment(tipMethod, 1000, "PROPINA"));
            var key = Guid.NewGuid().ToString("N");
            using var captured = await CaptureAsync(cashier, account.AccountId, request, key);
            Assert.True(captured.IsSuccessStatusCode, await captured.Content.ReadAsStringAsync());
            var result = (await captured.Content.ReadFromJsonAsync<RestaurantCollectionSummary>())!;
            Assert.Equal(unit, result.Collected);
            Assert.Equal(unit, result.Remaining);
            Assert.Equal(1000, result.TipsCollected);
            var collection = Assert.Single(result.Collections);
            Assert.Equal(saleMethod, Assert.Single(collection.Payments).MethodCode);
            Assert.Equal(unit, Assert.Single(collection.Payments).Amount);
            Assert.Equal(tipMethod, collection.TipPayment!.MethodCode);
            Assert.Equal(1000, collection.TipPayment.Amount);
            using var replay = await CaptureAsync(cashier, account.AccountId, request, key);
            replay.EnsureSuccessStatusCode();
            Assert.Single((await replay.Content.ReadFromJsonAsync<RestaurantCollectionSummary>())!.Collections);
        }
        finally { await RestoreModeAsync(); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Two_partial_collections_create_one_invoice_only_after_full_payment(bool mixedPayments, bool nativeForms)
    {
        var waiterId = Guid.NewGuid();
        var partyId = Guid.NewGuid();
        var tableId = Guid.NewGuid();
        var stationId = Guid.NewGuid();
        using var waiter = fixture.CreateUserClient(waiterId, "restaurant.attend");
        using var cashier = fixture.CreateAdminClient(
            "businesses.update", "sales.create", "restaurant.commands.read");
        await RegisterWaiterAndModeAsync(waiterId, partyId);
        try
        {
            using (var created = await cashier.PostAsJsonAsync(
                "/api/commerce/v1/restaurant/tables",
                new CreateRestaurantTableRequest(tableId, fixture.BusinessId,
                    $"F-{tableId:N}"[..12])))
                created.EnsureSuccessStatusCode();
            using (var created = await cashier.PostAsJsonAsync(
                "/api/commerce/v1/restaurant/stations",
                new CreateRestaurantStationRequest(stationId, fixture.BusinessId,
                    $"C-{stationId:N}"[..12], "Cocina", 0, "Preparation", 15)))
                created.EnsureSuccessStatusCode();
            using (var routed = await cashier.PutAsJsonAsync(
                $"/api/commerce/v1/restaurant/product-routes/{fixture.ProductId}",
                new SetRestaurantProductRouteRequest(fixture.BusinessId,
                    stationId, "Producto E2E", null)))
                routed.EnsureSuccessStatusCode();

            RestaurantAccount account;
            using (var opened = await waiter.PostAsJsonAsync(
                "/api/commerce/v1/restaurant/accounts",
                new OpenRestaurantAccountRequest(Guid.NewGuid(), tableId,
                    fixture.WarehouseId)))
            {
                opened.EnsureSuccessStatusCode();
                account = (await opened.Content.ReadFromJsonAsync<RestaurantAccount>())!;
            }
            using (var added = await waiter.PostAsJsonAsync(
                $"/api/commerce/v1/restaurant/accounts/{account.AccountId}/additions",
                new AddRestaurantAccountItemRequest(Guid.NewGuid(),
                    fixture.ProductId, 2, 1)))
                added.EnsureSuccessStatusCode();
            SendRestaurantPendingResult sent;
            using (var response = await waiter.PostAsJsonAsync(
                $"/api/commerce/v1/restaurant/accounts/{account.AccountId}/commands",
                new SendRestaurantPendingRequest(Guid.NewGuid(), 2, CostCenterId: fixture.BusinessId)))
            {
                response.EnsureSuccessStatusCode();
                sent = (await response.Content.ReadFromJsonAsync<
                    SendRestaurantPendingResult>())!;
            }
            var addition = Assert.Single(sent.Draft.Additions);
            var workSessionId = await fixture.OpenWebWorkSessionAsync();
            RestaurantCollectionSummary initial;
            using (var response = await cashier.GetAsync(
                $"/api/commerce/v1/restaurant/accounts/{account.AccountId}/collections"))
            {
                response.EnsureSuccessStatusCode();
                initial = (await response.Content.ReadFromJsonAsync<
                    RestaurantCollectionSummary>())!;
            }
            Assert.Equal(0, initial.Collected);
            var unitAmount = initial.Total / 2;
            static decimal BrowserNumber(decimal value) => decimal.Parse(value.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture), System.Globalization.CultureInfo.InvariantCulture);
            OnlineSalesPayment[] firstPayments = mixedPayments
                ? [new("Cash", BrowserNumber(unitAmount - 0.01m), null),
                   new("DebitCard", 0.01m, null, CardFranchiseCode: "Visa", ApprovalNumber: "FIRST")]
                : [new("Cash", unitAmount, null)];
            OnlineSalesPayment[] secondPayments = mixedPayments
                ? [new("Cash", BrowserNumber(unitAmount - 0.99m), null),
                   new("DebitCard", 0.99m, null, CardFranchiseCode: "Visa", ApprovalNumber: "SECOND")]
                : [new("Cash", unitAmount, null)];
            var forms = new Dictionary<string, PaymentMethodView>();
            if (nativeForms)
            {
                using var admin = fixture.CreateAdminClient(CatalogPermissionCodes.Read, CatalogPermissionCodes.Update,
                    AccountingPermissionCodes.Read, AccountingPermissionCodes.Configure);
                var types = (await admin.GetFromJsonAsync<ReferenceOption[]>("/api/commerce/v1/reference-options/payment-method"))!;
                foreach (var method in mixedPayments ? new[] { "Cash", "DebitCard" } : new[] { "Cash" })
                {
                    var accountView = await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(fixture, admin,
                        method == "Cash" ? "1109" : "1380", "Asset", method == "Cash" ? "Cash" : "CardClearing", "Debit");
                    var create = new SavePaymentMethodRequest(Guid.NewGuid(), $"REST-{Guid.NewGuid():N}", "Forma restaurante",
                        types.Single(type => type.Code == method).Id, accountView.AccountId, true, false, false, false, true, 10);
                    using var saved = await admin.PutAsJsonAsync($"/api/commerce/v1/payment-methods/{create.PaymentMethodId}", create);
                    Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
                    forms[method] = (await saved.Content.ReadFromJsonAsync<PaymentMethodSaveResult>())!.Method;
                }
                OnlineSalesPayment Native(OnlineSalesPayment payment)
                {
                    var form = forms[payment.MethodCode];
                    return payment with { PaymentMethodId = form.PaymentMethodId, PaymentMethodVersion = form.Version,
                        PaymentMethodCode = form.Code, PaymentMethodName = form.Name, AccountId = form.AccountId };
                }
                firstPayments = firstPayments.Select(Native).ToArray();
                secondPayments = secondPayments.Select(Native).ToArray();
            }
            var firstId = Guid.NewGuid();
            var firstRequest = new CaptureRestaurantCollectionRequest(firstId,
                workSessionId, initial.AccountVersion,
                [new RestaurantCollectionAllocationRequest(addition.AdditionId, 1)],
                firstPayments);
            var firstKey = Guid.NewGuid().ToString("N");
            RestaurantCollectionSummary first;
            using (var response = await CaptureAsync(cashier, account.AccountId,
                firstRequest, firstKey))
            {
                response.EnsureSuccessStatusCode();
                first = (await response.Content.ReadFromJsonAsync<
                    RestaurantCollectionSummary>())!;
            }
            Assert.Equal(unitAmount, first.Collected);
            Assert.Equal(unitAmount, first.Remaining);
            if (nativeForms)
            {
                using var catalog = fixture.CreateAdminClient(CatalogPermissionCodes.Read, CatalogPermissionCodes.Update);
                var savedForms = (await catalog.GetFromJsonAsync<PaymentMethodPage>(
                    $"/api/commerce/v1/payment-methods/?paymentMethodId={forms["Cash"].PaymentMethodId}"))!;
                var used = Assert.Single(savedForms.Items);
                var types = (await catalog.GetFromJsonAsync<ReferenceOption[]>("/api/commerce/v1/reference-options/payment-method"))!;
                using var changedType = await catalog.PutAsJsonAsync($"/api/commerce/v1/payment-methods/{used.PaymentMethodId}",
                    new SavePaymentMethodRequest(used.PaymentMethodId,used.Code,used.Name,
                        types.Single(type => type.Code == "DebitCard").Id,used.AccountId,
                        used.UseForSales,used.UseForReceipts,used.UseForSupplierPayments,used.UseForPayroll,
                        used.IsActive,used.SortOrder,used.RowVersion,used.UseForVouchers));
                Assert.Equal(HttpStatusCode.Conflict, changedType.StatusCode);
                Assert.Contains("conserva su tipo de pago", await changedType.Content.ReadAsStringAsync());
            }
            await AssertPaymentCutoverAsync(account.AccountId, blocked: !nativeForms);
            using (var replay = await CaptureAsync(cashier, account.AccountId,
                firstRequest, firstKey))
            {
                replay.EnsureSuccessStatusCode();
                Assert.Equal(first.AccountVersion,
                    (await replay.Content.ReadFromJsonAsync<
                        RestaurantCollectionSummary>())!.AccountVersion);
            }
            using (var tooEarly = await CompleteAsync(cashier, account.AccountId,
                new CompleteRestaurantAccountRequest(workSessionId,
                    new CompleteOnlineSalesDraftRequest(first.AccountVersion,
                        [new OnlineSalesPayment("Cash", unitAmount, null)],
                        DocumentType: PosSaleDocumentTypes.Receipt, CostCenterId: fixture.BusinessId)),
                Guid.NewGuid().ToString("N")))
                Assert.Equal(HttpStatusCode.BadRequest, tooEarly.StatusCode);

            RestaurantCollectionSummary second;
            using (var response = await CaptureAsync(cashier, account.AccountId,
                new CaptureRestaurantCollectionRequest(Guid.NewGuid(),
                    workSessionId, first.AccountVersion,
                    [new RestaurantCollectionAllocationRequest(addition.AdditionId, 1)],
                    secondPayments),
                Guid.NewGuid().ToString("N")))
            {
                response.EnsureSuccessStatusCode();
                second = (await response.Content.ReadFromJsonAsync<
                    RestaurantCollectionSummary>())!;
            }
            Assert.Equal(0, second.Remaining);
            Assert.Equal(2, second.Collections.Count);
            OnlineSalesPayment[] finalPayments = mixedPayments
                ? [new("Cash", BrowserNumber(initial.Total - 1m), null, TenderedAmount: BrowserNumber(initial.Total - 1m)),
                   firstPayments[1], secondPayments[1]]
                : [new("Cash", initial.Total, null, TenderedAmount: initial.Total)];
            if (nativeForms)
                finalPayments[0] = finalPayments[0] with { PaymentMethodId = forms["Cash"].PaymentMethodId,
                    PaymentMethodVersion = forms["Cash"].Version, PaymentMethodCode = forms["Cash"].Code,
                    PaymentMethodName = forms["Cash"].Name, AccountId = forms["Cash"].AccountId };
            var checkout = new CompleteRestaurantAccountRequest(workSessionId,
                new CompleteOnlineSalesDraftRequest(second.AccountVersion,
                    finalPayments,
                    DocumentType: PosSaleDocumentTypes.Receipt, CostCenterId: fixture.BusinessId));
            if (mixedPayments)
            {
                var changedPayments = finalPayments.ToArray();
                changedPayments[1] = changedPayments[1] with { ApprovalNumber = "CHANGED" };
                using var changed = await CompleteAsync(cashier, account.AccountId,
                    checkout with { Checkout = checkout.Checkout with { Payments = changedPayments } },
                    Guid.NewGuid().ToString("N"));
                Assert.Equal(HttpStatusCode.BadRequest, changed.StatusCode);
                Assert.Contains("Los medios de pago cambiaron", await changed.Content.ReadAsStringAsync());
            }
            CompleteOnlineOrderSaleResponse invoice;
            using (var response = await CompleteAsync(cashier, account.AccountId,
                checkout, Guid.NewGuid().ToString("N")))
            {
                response.EnsureSuccessStatusCode();
                invoice = (await response.Content.ReadFromJsonAsync<
                    CompleteOnlineOrderSaleResponse>())!;
            }
            await using var connection = new SqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand("""
                SELECT COUNT(*) FROM dbo.SalesDocuments
                WHERE DocumentId=@DocumentId AND TableId=@TableId;
                """, connection);
            command.Parameters.AddWithValue("@DocumentId", invoice.Receipt.DocumentId);
            command.Parameters.AddWithValue("@TableId", tableId);
            Assert.Equal(1, (int)(await command.ExecuteScalarAsync())!);
            await AssertPaymentCutoverAsync(account.AccountId, blocked: false);
            if (nativeForms)
            {
                await WaitForProcessedAsync(invoice.Receipt.DocumentId);
                command.CommandText = "SELECT PaymentMethodId,ApprovalNumber FROM dbo.SalesPayments WHERE DocumentId=@DocumentId ORDER BY PaymentNumber";
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(forms["Cash"].PaymentMethodId, reader.GetGuid(0));
                if (mixedPayments)
                {
                    Assert.True(await reader.ReadAsync()); Assert.Equal(forms["DebitCard"].PaymentMethodId, reader.GetGuid(0));
                    Assert.Equal("FIRST", reader.GetString(1));
                    Assert.True(await reader.ReadAsync()); Assert.Equal(forms["DebitCard"].PaymentMethodId, reader.GetGuid(0));
                    Assert.Equal("SECOND", reader.GetString(1));
                }
                Assert.False(await reader.ReadAsync());
            }
        }
        finally { await RestoreModeAsync(); }
    }

    [Theory]
    [InlineData(PosSaleDocumentTypes.Receipt)]
    [InlineData(PosSaleDocumentTypes.Invoice)]
    public async Task Sent_table_is_invoiced_once_with_its_table_and_waiter_author(
        string documentType)
    {
        var waiterId = Guid.NewGuid();
        var partyId = Guid.NewGuid();
        var tableId = Guid.NewGuid();
        var stationId = Guid.NewGuid();
        var costCenterId=Guid.NewGuid();
        using var waiter = fixture.CreateUserClient(waiterId, "restaurant.attend");
        using var cashier = fixture.CreateAdminClient(
            "businesses.update", "sales.create", "restaurant.commands.read");
        await RegisterWaiterAndModeAsync(waiterId, partyId);
        try
        {
            await using(var setup=new SqlConnection(fixture.ConnectionString))
            {
                await setup.OpenAsync();
                await using var center=new SqlCommand("""
                    INSERT dbo.AccountingCostCenters(CostCenterId,TenantId,Code,Name,IsActive,CreatedAt)
                    VALUES(@Center,@Tenant,@Code,N'Caja restaurante',1,SYSUTCDATETIME());
                    """,setup);
                center.Parameters.AddWithValue("@Center",costCenterId);center.Parameters.AddWithValue("@Tenant",fixture.TenantId);
                center.Parameters.AddWithValue("@Code","REST-"+costCenterId.ToString("N")[..12]);await center.ExecuteNonQueryAsync();
            }
            using (var created = await cashier.PostAsJsonAsync(
                "/api/commerce/v1/restaurant/tables",
                new CreateRestaurantTableRequest(tableId, fixture.BusinessId,
                    $"F-{tableId:N}"[..12])))
                created.EnsureSuccessStatusCode();
            using (var created = await cashier.PostAsJsonAsync(
                "/api/commerce/v1/restaurant/stations",
                new CreateRestaurantStationRequest(stationId, fixture.BusinessId,
                    $"C-{stationId:N}"[..12], "Cocina", 0, "Preparation", 15)))
                created.EnsureSuccessStatusCode();
            using (var routed = await cashier.PutAsJsonAsync(
                $"/api/commerce/v1/restaurant/product-routes/{fixture.ProductId}",
                new SetRestaurantProductRouteRequest(fixture.BusinessId,
                    stationId, "Producto E2E", null)))
                routed.EnsureSuccessStatusCode();

            RestaurantAccount account;
            using (var opened = await waiter.PostAsJsonAsync(
                "/api/commerce/v1/restaurant/accounts",
                new OpenRestaurantAccountRequest(Guid.NewGuid(), tableId,
                    fixture.WarehouseId)))
            {
                opened.EnsureSuccessStatusCode();
                account = (await opened.Content.ReadFromJsonAsync<RestaurantAccount>())!;
            }
            using (var added = await waiter.PostAsJsonAsync(
                $"/api/commerce/v1/restaurant/accounts/{account.AccountId}/additions",
                new AddRestaurantAccountItemRequest(Guid.NewGuid(),
                    fixture.ProductId, 1, 1)))
                added.EnsureSuccessStatusCode();

            var workSessionId = await fixture.OpenWebWorkSessionAsync();
            using (var blocked = await CompleteAsync(cashier, account.AccountId,
                new CompleteRestaurantAccountRequest(workSessionId,
                    new CompleteOnlineSalesDraftRequest(2,
                        [new OnlineSalesPayment("Cash", 10000m, null)],
                        DocumentType: documentType, CostCenterId: fixture.BusinessId)),
                Guid.NewGuid().ToString("N")))
                Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
            using (var pendingPrebill = await cashier.PostAsJsonAsync(
                $"/api/commerce/v1/restaurant/accounts/{account.AccountId}/prebill",
                new PrintRestaurantPrebillRequest(1)))
            {
                pendingPrebill.EnsureSuccessStatusCode();
                var snapshot = (await pendingPrebill.Content.ReadFromJsonAsync<RestaurantPrebill>())!;
                Assert.Equal(2, snapshot.AccountVersion);
                Assert.Single(snapshot.Lines);
            }

            SendRestaurantPendingResult sent;
            using (var send = await waiter.PostAsJsonAsync(
                $"/api/commerce/v1/restaurant/accounts/{account.AccountId}/commands",
                new SendRestaurantPendingRequest(Guid.NewGuid(), 2, CostCenterId: fixture.BusinessId)))
            {
                send.EnsureSuccessStatusCode();
                sent = (await send.Content.ReadFromJsonAsync<SendRestaurantPendingResult>())!;
            }
            // A role/name change after capture must not rewrite the line's historical waiter.
            await using(var changed=new SqlConnection(fixture.ConnectionString))
            {
                await changed.OpenAsync();await using var update=new SqlCommand("""
                    UPDATE parties.Waiters SET IsActive=0 WHERE TenantId=@Tenant AND PartyId=@Party;
                    UPDATE dbo.AppUsers SET FirstName=N'Nombre cambiado' WHERE UserId=@Waiter AND TenantId=@Tenant;
                    """,changed);
                update.Parameters.AddWithValue("@Tenant",fixture.TenantId);update.Parameters.AddWithValue("@Party",partyId);
                update.Parameters.AddWithValue("@Waiter",waiterId);await update.ExecuteNonQueryAsync();
            }
            await SetProductStockModeAsync(false);
            using (var changedMode = await cashier.GetAsync(
                $"/api/commerce/v1/restaurant/accounts/{account.AccountId}/settlement-preview?workSessionId={workSessionId:D}"))
                Assert.Equal(HttpStatusCode.BadRequest, changedMode.StatusCode);
            await SetProductStockModeAsync(true);
            using (var prebill = await cashier.PostAsJsonAsync(
                $"/api/commerce/v1/restaurant/accounts/{account.AccountId}/prebill",
                new PrintRestaurantPrebillRequest(sent.Draft.Account.Version)))
            {
                prebill.EnsureSuccessStatusCode();
                var printed = (await prebill.Content.ReadFromJsonAsync<RestaurantPrebill>())!;
                Assert.Equal(sent.Draft.Account.Version, printed.AccountVersion);
                Assert.Single(printed.Lines);
            }
            using var preview = await cashier.GetAsync(
                $"/api/commerce/v1/restaurant/accounts/{account.AccountId}/settlement-preview?workSessionId={workSessionId:D}");
            preview.EnsureSuccessStatusCode();
            var settlement = (await preview.Content.ReadFromJsonAsync<
                WithholdingCalculationSnapshot>())!;
            var checkout = new CompleteRestaurantAccountRequest(workSessionId,
                new CompleteOnlineSalesDraftRequest(sent.Draft.Account.Version,
                    [new OnlineSalesPayment("Cash", settlement.NetAmount, null)],
                    DocumentType: documentType,CostCenterId:costCenterId));
            var key = Guid.NewGuid().ToString("N");
            CompleteOnlineOrderSaleResponse result;
            using (var completed = await CompleteAsync(cashier, account.AccountId,
                checkout, key))
            {
                completed.EnsureSuccessStatusCode();
                result = (await completed.Content.ReadFromJsonAsync<
                    CompleteOnlineOrderSaleResponse>())!;
            }
            Assert.False(result.IsReplay);
            using (var replay = await CompleteAsync(cashier, account.AccountId,
                checkout, key))
            {
                replay.EnsureSuccessStatusCode();
                var again = (await replay.Content.ReadFromJsonAsync<
                    CompleteOnlineOrderSaleResponse>())!;
                Assert.True(again.IsReplay);
                Assert.Equal(result.Receipt.DocumentId, again.Receipt.DocumentId);
            }
            await using var connection = new SqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using var query = new SqlCommand("""
                SELECT document.TableId,document.SoldByUserId,
                       line.AddedByUserId,line.AddedAt,
                       account.Status,account.ReleasedAt,
                       (SELECT COUNT(*) FROM dbo.SalesDocuments d
                        WHERE d.DocumentId=@DocumentId),fact.WaiterPartyId,fact.WaiterName,projected.BilledByUserId,projected.TableId,projected.TableName,document.TableNameSnapshot,
                       document.CostCenterId,
                       (SELECT COUNT(DISTINCT line.CostCenterId) FROM dbo.AccountingEntries entry JOIN dbo.AccountingEntryLines line ON line.EntryId=entry.EntryId WHERE entry.SourceDocumentId=document.DocumentId),
                       (SELECT MIN(CONVERT(nvarchar(36),line.CostCenterId)) FROM dbo.AccountingEntries entry JOIN dbo.AccountingEntryLines line ON line.EntryId=entry.EntryId WHERE entry.SourceDocumentId=document.DocumentId)
                FROM dbo.SalesDocuments document
                JOIN reporting.SalesReportDocuments projected ON projected.DocumentId=document.DocumentId
                JOIN reporting.SalesReportLineFacts fact ON fact.SourceDocumentId=document.DocumentId AND fact.SourceLineNumber=1
                JOIN dbo.SalesDocumentLines line
                  ON line.DocumentId=document.DocumentId
                JOIN sales.RestaurantAccounts account
                  ON account.AccountId=@AccountId
                WHERE document.DocumentId=@DocumentId;
                """, connection);
            query.Parameters.AddWithValue("@DocumentId", result.Receipt.DocumentId);
            query.Parameters.AddWithValue("@AccountId", account.AccountId);
            await using var reader = await query.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(costCenterId,reader.GetGuid(13));
            Assert.Equal(1,reader.GetInt32(14));
            Assert.Equal(costCenterId,Guid.Parse(reader.GetString(15)));
            Assert.Equal(tableId, reader.GetGuid(0));
            Assert.Equal(fixture.UserId, reader.GetGuid(1));
            Assert.Equal(waiterId, reader.GetGuid(2));
            Assert.Equal(partyId,reader.GetGuid(7));
            Assert.Equal(sent.Draft.Additions.Single().AddedByName,reader.GetString(8));
            Assert.Equal(fixture.UserId,reader.GetGuid(9));
            Assert.Equal(tableId,reader.GetGuid(10));
            Assert.False(string.IsNullOrWhiteSpace(reader.GetString(11)));
            Assert.Equal(reader.GetString(12),reader.GetString(11));
            Assert.False(reader.IsDBNull(3));
            Assert.Equal("Released", reader.GetString(4));
            Assert.False(reader.IsDBNull(5));
            Assert.Equal(1, reader.GetInt32(6));
            await using(var restored=new SqlConnection(fixture.ConnectionString))
            {
                await restored.OpenAsync();await using var update=new SqlCommand("UPDATE parties.Waiters SET IsActive=1 WHERE TenantId=@Tenant AND PartyId=@Party;",restored);
                update.Parameters.AddWithValue("@Tenant",fixture.TenantId);update.Parameters.AddWithValue("@Party",partyId);await update.ExecuteNonQueryAsync();
            }
            using (var reopened = await waiter.PostAsJsonAsync(
                "/api/commerce/v1/restaurant/accounts",
                new OpenRestaurantAccountRequest(Guid.NewGuid(), tableId,
                    fixture.WarehouseId)))
                reopened.EnsureSuccessStatusCode();
        }
        finally
        {
            await SetProductStockModeAsync(true);
            await RestoreModeAsync();
        }
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(false,true)]
    [InlineData(true,false)]
    [InlineData(true,true)]
    public async Task Restaurant_composition_consumes_only_own_or_component_stock_once(bool isCombo,bool ownStock)
    {
        var waiterId = Guid.NewGuid();
        var partyId = Guid.NewGuid();
        var tableId = Guid.NewGuid();
        var stationId = Guid.NewGuid();
        var finishedId = Guid.NewGuid();
        var ingredientId = Guid.NewGuid();
        using var waiter = fixture.CreateUserClient(waiterId, "restaurant.attend");
        using var cashier = fixture.CreateAdminClient(
            "businesses.update", "sales.create", "restaurant.commands.read");
        await RegisterWaiterAndModeAsync(waiterId, partyId);
        try
        {
            using (var accounting = fixture.CreateAdminClient(
                       AccountingPermissionCodes.Read,
                       AccountingPermissionCodes.Configure,
                       AccountingPermissionCodes.Activate))
            {
                using var defaults = await accounting.PutAsync(
                    "/api/commerce/v1/accounting/defaults", null);
                defaults.EnsureSuccessStatusCode();
                if (!await AccountingReadyAsync())
                {
                    using var activate = await accounting.PostAsJsonAsync(
                        "/api/commerce/v1/accounting/activate",
                        new ActivateAccountingRequest(
                            new DateOnly(2026, 1, 1), "COP", "ZeroDeclared"));
                    activate.EnsureSuccessStatusCode();
                }
            }
            await SeedRecipeAsync(finishedId, ingredientId, isCombo, ownStock);
            using (var created = await cashier.PostAsJsonAsync(
                "/api/commerce/v1/restaurant/tables",
                new CreateRestaurantTableRequest(tableId, fixture.BusinessId,
                    $"R-{tableId:N}"[..12])))
                created.EnsureSuccessStatusCode();
            using (var created = await cashier.PostAsJsonAsync(
                "/api/commerce/v1/restaurant/stations",
                new CreateRestaurantStationRequest(stationId, fixture.BusinessId,
                    $"R-{stationId:N}"[..12], "Cocina", 0, "Preparation", 15)))
                created.EnsureSuccessStatusCode();
            using (var routed = await cashier.PutAsJsonAsync(
                $"/api/commerce/v1/restaurant/product-routes/{finishedId}",
                new SetRestaurantProductRouteRequest(fixture.BusinessId,
                    stationId, "Plato con receta", null)))
                routed.EnsureSuccessStatusCode();
            RestaurantAccount account;
            using (var opened = await waiter.PostAsJsonAsync(
                "/api/commerce/v1/restaurant/accounts",
                new OpenRestaurantAccountRequest(Guid.NewGuid(), tableId,
                    fixture.WarehouseId)))
            {
                opened.EnsureSuccessStatusCode();
                account = (await opened.Content.ReadFromJsonAsync<RestaurantAccount>())!;
            }
            using (var added = await waiter.PostAsJsonAsync(
                $"/api/commerce/v1/restaurant/accounts/{account.AccountId}/additions",
                new AddRestaurantAccountItemRequest(Guid.NewGuid(), finishedId, 1, 1)))
                added.EnsureSuccessStatusCode();
            SendRestaurantPendingResult sent;
            using (var send = await waiter.PostAsJsonAsync(
                $"/api/commerce/v1/restaurant/accounts/{account.AccountId}/commands",
                new SendRestaurantPendingRequest(Guid.NewGuid(), 2, CostCenterId: fixture.BusinessId)))
            {
                send.EnsureSuccessStatusCode();
                sent = (await send.Content.ReadFromJsonAsync<SendRestaurantPendingResult>())!;
            }
            var workSessionId = await fixture.OpenWebWorkSessionAsync();
            using var preview = await cashier.GetAsync(
                $"/api/commerce/v1/restaurant/accounts/{account.AccountId}/settlement-preview?workSessionId={workSessionId:D}");
            preview.EnsureSuccessStatusCode();
            var settlement = (await preview.Content.ReadFromJsonAsync<
                WithholdingCalculationSnapshot>())!;
            var completionKey=Guid.NewGuid().ToString("N");
            var completionRequest=new CompleteRestaurantAccountRequest(workSessionId,
                new CompleteOnlineSalesDraftRequest(sent.Draft.Account.Version,
                    [new OnlineSalesPayment("Cash", settlement.NetAmount, null)],
                    DocumentType: PosSaleDocumentTypes.Receipt, CostCenterId: fixture.BusinessId));
            using var completed = await CompleteAsync(cashier, account.AccountId,completionRequest,completionKey);
            completed.EnsureSuccessStatusCode();
            var result = (await completed.Content.ReadFromJsonAsync<
                CompleteOnlineOrderSaleResponse>())!;
            await WaitForProcessedAsync(result.Receipt.DocumentId);
            using(var replay=await CompleteAsync(cashier,account.AccountId,completionRequest,completionKey))
            {
                replay.EnsureSuccessStatusCode();
                var repeated=(await replay.Content.ReadFromJsonAsync<CompleteOnlineOrderSaleResponse>())!;
                Assert.Equal(result.Receipt.DocumentId,repeated.Receipt.DocumentId);
            }
            await using var connection = new SqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand("""
                SELECT balance.QuantityOnHand,
                       (SELECT COUNT(*) FROM dbo.InventoryMovements movement
                        WHERE movement.DocumentId=@DocumentId
                          AND movement.ProductId=@IngredientId),
                       (SELECT RecognizedCostAmount
                        FROM sales.RestaurantCheckoutLines
                        WHERE DocumentId=@DocumentId AND LineNumber=1)
                FROM dbo.InventoryBalances balance
                WHERE balance.BusinessId=@BusinessId
                  AND balance.WarehouseId=@WarehouseId
                  AND balance.ProductId=@IngredientId;
                """, connection);
            command.Parameters.AddWithValue("@DocumentId", result.Receipt.DocumentId);
            command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            command.Parameters.AddWithValue("@WarehouseId", fixture.WarehouseId);
            command.Parameters.AddWithValue("@IngredientId", ingredientId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(ownStock ? 100m : 98m, reader.GetDecimal(0));
            Assert.Equal(ownStock ? 0 : 1, reader.GetInt32(1));
            Assert.Equal(ownStock ? 3000m : 1000m, reader.GetDecimal(2));
            await reader.DisposeAsync();

            await using(var stock=connection.CreateCommand())
            {
                stock.CommandText="""
                  SELECT COUNT(*) FROM dbo.InventoryMovements WHERE DocumentId=@Document;
                  SELECT ProductId FROM dbo.InventoryMovements WHERE DocumentId=@Document;
                  """;
                stock.Parameters.AddWithValue("@Document",result.Receipt.DocumentId);
                await using var movement=await stock.ExecuteReaderAsync();Assert.True(await movement.ReadAsync());
                Assert.Equal(1,movement.GetInt32(0));Assert.True(await movement.NextResultAsync());Assert.True(await movement.ReadAsync());
                Assert.Equal(ownStock ? finishedId : ingredientId,movement.GetGuid(0));
            }
            using var returns = fixture.CreateAdminClient(
                SalesReturnPermissionCodes.Create, SalesReturnPermissionCodes.Read);
            var returnable = await returns.GetFromJsonAsync<ReturnableSale>(
                $"/api/commerce/v1/sales-returns/sales/{result.Receipt.DocumentId:D}?businessId={fixture.BusinessId:D}");
            Assert.True(returnable!.IsRestaurant);
            var returnId = Guid.NewGuid();
            var cancellation = new ConfirmSalesReturnRequest(returnId,
                fixture.BusinessId, fixture.WarehouseId,
                result.Receipt.DocumentId, DateTimeOffset.UtcNow,
                ReturnEconomicResolutions.Refund, "Cash",
                "Plato preparado y descartado",
                [new ConfirmSalesReturnLineRequest(1, 1,
                    ReturnInventoryDispositions.NotReturned)],
                workSessionId, ReasonCode:
                    SalesReturnReasonCodes.RestaurantPreparedCancellation);
            using (var message = new HttpRequestMessage(HttpMethod.Post,
                "/api/commerce/v1/sales-returns/confirm")
            { Content = JsonContent.Create(cancellation) })
            {
                message.Headers.Add("Idempotency-Key", returnId.ToString("D"));
                using var response = await returns.SendAsync(message);
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            }
            await WaitForReturnProcessedAsync(returnId);
            await using var verifyReturn = new SqlCommand("""
                SELECT (SELECT COUNT(*) FROM dbo.InventoryMovements
                        WHERE DocumentId=@ReturnId),
                       (SELECT QuantityOnHand FROM dbo.InventoryBalances
                        WHERE BusinessId=@BusinessId AND WarehouseId=@WarehouseId
                          AND ProductId=@IngredientId),
                       (SELECT COUNT(*) FROM dbo.SalesReturnLines
                        WHERE ReturnId=@ReturnId AND
                          InventoryDisposition=N'NotReturned');
                """, connection);
            verifyReturn.Parameters.AddWithValue("@ReturnId", returnId);
            verifyReturn.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            verifyReturn.Parameters.AddWithValue("@WarehouseId", fixture.WarehouseId);
            verifyReturn.Parameters.AddWithValue("@IngredientId", ingredientId);
            await using var returned = await verifyReturn.ExecuteReaderAsync();
            Assert.True(await returned.ReadAsync());
            Assert.Equal(0, returned.GetInt32(0));
            Assert.Equal(ownStock ? 100m : 98m, returned.GetDecimal(1));
            Assert.Equal(1, returned.GetInt32(2));
            await returned.DisposeAsync();

            await using var accountingLines = new SqlCommand("""
                SELECT SUM(CASE WHEN damage.Matches=1
                         THEN line.Debit ELSE 0 END),
                       SUM(CASE WHEN cost.Matches=1
                         THEN line.Credit ELSE 0 END)
                FROM dbo.AccountingEntries entry
                JOIN dbo.AccountingEntryLines line ON line.EntryId=entry.EntryId
                OUTER APPLY (SELECT TOP (1) 1 Matches
                    FROM dbo.AccountingAccountMappings mapping
                    WHERE mapping.TenantId=entry.TenantId
                      AND (mapping.BusinessId IS NULL OR mapping.BusinessId=entry.BusinessId)
                      AND mapping.AccountId=line.AccountId
                      AND mapping.Category=N'DamagedInventoryExpense') damage
                OUTER APPLY (SELECT TOP (1) 1 Matches
                    FROM dbo.AccountingAccountMappings mapping
                    WHERE mapping.TenantId=entry.TenantId
                      AND (mapping.BusinessId IS NULL OR mapping.BusinessId=entry.BusinessId)
                      AND mapping.AccountId=line.AccountId
                      AND mapping.Category=N'CostOfGoodsSold') cost
                WHERE entry.SourceDocumentId=@ReturnId;
                """, connection);
            accountingLines.Parameters.AddWithValue("@ReturnId", returnId);
            await using var posting = await accountingLines.ExecuteReaderAsync();
            Assert.True(await posting.ReadAsync());
            Assert.Equal(ownStock ? 3000m : 1000m, posting.GetDecimal(0));
            Assert.Equal(ownStock ? 3000m : 1000m, posting.GetDecimal(1));
            await posting.DisposeAsync();

            var directSale = fixture.CreateValidRequest(9_990 + (isCombo ? 2 : 0) + (ownStock ? 1 : 0));
            using (var upload = fixture.CreateUploadMessage(directSale))
            using (var accepted = await fixture.CreateClient().SendAsync(upload))
                Assert.True(accepted.IsSuccessStatusCode, await accepted.Content.ReadAsStringAsync());
            await WaitForProcessedAsync(directSale.DocumentId);
            var invalidRestaurantReturn = cancellation with
            {
                ReturnId = Guid.NewGuid(),
                OriginalDocumentId = directSale.DocumentId
            };
            using (var message = new HttpRequestMessage(HttpMethod.Post,
                "/api/commerce/v1/sales-returns/confirm")
            { Content = JsonContent.Create(invalidRestaurantReturn) })
            {
                message.Headers.Add("Idempotency-Key",
                    invalidRestaurantReturn.ReturnId.ToString("D"));
                using var rejected = await returns.SendAsync(message);
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            }
        }
        finally { await RestoreModeAsync(); }
    }

    private async Task SeedRecipeAsync(Guid finishedId, Guid ingredientId, bool isCombo, bool ownStock)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            DECLARE @TaxProfileId uniqueidentifier=NEWID();
            INSERT dbo.TaxProfiles(TaxProfileId,TenantId,Code,Name,Rate,
                IsActive,CreatedAt)
            VALUES(@TaxProfileId,@TenantId,@TaxCode,N'IVA receta',19,1,
                SYSUTCDATETIME());
            INSERT dbo.Products(ProductId,TenantId,ProductCode,BaseUnitCode,
                TaxProfileId,Name,Currency,ManageStock,IsIngredient,IsActive,CreatedAt)
            SELECT @FinishedId,TenantId,@FinishedCode,N'EA',
                   @TaxProfileId,N'Plato de receta',Currency,0,0,1,SYSUTCDATETIME()
            FROM dbo.Products WHERE ProductId=@SourceId;
            INSERT dbo.Products(ProductId,TenantId,ProductCode,BaseUnitCode,
                TaxProfileId,Name,Currency,ManageStock,IsIngredient,IsActive,CreatedAt)
            SELECT @IngredientId,TenantId,@IngredientCode,N'EA',
                   @TaxProfileId,N'Ingrediente receta',Currency,1,1,1,SYSUTCDATETIME()
            FROM dbo.Products WHERE ProductId=@SourceId;
            INSERT dbo.ProductPrices(ProductPriceId,BusinessId,ProductId,Amount,
                PreparedAmount,CurrencyCode,ValidFrom,IsActive,CreatedAt)
            VALUES(NEWID(),@BusinessId,@FinishedId,10000,10000,N'COP',
                DATEADD(day,-1,SYSDATETIMEOFFSET()),1,SYSDATETIMEOFFSET());
            DECLARE @VersionId uniqueidentifier=NEWID();
            INSERT catalog.ProductCompositionVersions(ProductRecipeVersionId,TenantId,
                ProductId,[Version],IsEnabled,PublishedAt,PublishedByUserId)
            VALUES(@VersionId,@TenantId,@FinishedId,1,1,
                SYSDATETIMEOFFSET(),@UserId);
            INSERT catalog.ProductCompositionComponents(ProductRecipeVersionId,
                LineNumber,TenantId,IngredientProductId,QuantityPerUnit,
                BaseUnitCodeSnapshot)
            SELECT @VersionId,1,@TenantId,@IngredientId,2,p.BaseUnitCode
            FROM dbo.Products p WHERE p.ProductId=@IngredientId;
            UPDATE dbo.Products SET ManageStock=@OwnStock,HasIngredients=IIF(@IsCombo=0,1,0),IsCombo=@IsCombo WHERE ProductId=@FinishedId;
            UPDATE dbo.Products SET IsIngredient=IIF(@IsCombo=1,0,1) WHERE ProductId=@IngredientId;
            IF @IsCombo=1 UPDATE dbo.TaxProfiles SET Rate=0 WHERE TaxProfileId=@TaxProfileId;
            UPDATE catalog.ProductCompositionVersions SET CompositionKind=IIF(@IsCombo=1,N'Combo',N'Ingredients') WHERE ProductId=@FinishedId;
            IF @OwnStock=1
              INSERT dbo.InventoryBalances(BusinessId,WarehouseId,ProductId,QuantityOnHand,AverageUnitCost,InventoryValue,LastProcessingSequence,UpdatedAt)
              VALUES(@BusinessId,@WarehouseId,@FinishedId,10,3000,30000,COALESCE((SELECT LastCompletedSequence FROM dbo.BusinessProcessingCursors WHERE BusinessId=@BusinessId),0),SYSDATETIMEOFFSET());
            INSERT dbo.InventoryBalances(BusinessId,WarehouseId,ProductId,
                QuantityOnHand,AverageUnitCost,InventoryValue,
                LastProcessingSequence,UpdatedAt)
            VALUES(@BusinessId,@WarehouseId,@IngredientId,
                100,500,50000,
                COALESCE((SELECT LastCompletedSequence FROM dbo.BusinessProcessingCursors
                          WHERE BusinessId=@BusinessId),0),SYSDATETIMEOFFSET());
            """, connection);
        command.Parameters.AddWithValue("@IsCombo",isCombo);
        command.Parameters.AddWithValue("@OwnStock",ownStock);
        command.Parameters.AddWithValue("@FinishedId", finishedId);
        command.Parameters.AddWithValue("@FinishedCode", $"FIN-{finishedId:N}"[..32]);
        command.Parameters.AddWithValue("@IngredientId", ingredientId);
        command.Parameters.AddWithValue("@IngredientCode", $"ING-{ingredientId:N}"[..32]);
        command.Parameters.AddWithValue("@SourceId", fixture.ProductId);
        command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        command.Parameters.AddWithValue("@TaxCode", $"IVA-{finishedId:N}"[..32]);
        command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        command.Parameters.AddWithValue("@WarehouseId", fixture.WarehouseId);
        command.Parameters.AddWithValue("@UserId", fixture.UserId);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Published_digital_menu_exposes_only_its_public_categories_and_products()
    {
        var waiterId = Guid.NewGuid();
        var partyId = Guid.NewGuid();
        var categoryId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var excludedProductId = Guid.NewGuid();
        var productImage = $"products/{productId:N}/plato.png";
        var expectedImage = $"https://media.auraly.test/tenant/{fixture.TenantId:D}/{productImage}";
        await RegisterWaiterAndModeAsync(waiterId, partyId);
        try
        {
            await SeedMenuProductAsync(categoryId, productId, excludedProductId, productImage);
            using var admin = fixture.CreateAdminClient("businesses.update", "sales.create");
            using var visitor = fixture.CreateClient();
            using var coverUpload = new MultipartFormDataContent();
            coverUpload.Add(new ByteArrayContent(Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jmrwAAAAASUVORK5CYII=")),
                "file", "portada.png");
            using (var deniedCover = await visitor.PostAsync("/api/commerce/v1/restaurant/digital-menu/cover", coverUpload))
                Assert.Equal(HttpStatusCode.Unauthorized, deniedCover.StatusCode);
            using var uploadedCover = await admin.PostAsync("/api/commerce/v1/restaurant/digital-menu/cover", coverUpload);
            Assert.True(uploadedCover.IsSuccessStatusCode, await uploadedCover.Content.ReadAsStringAsync());
            using var coverBody = await uploadedCover.Content.ReadFromJsonAsync<JsonDocument>();
            var cover = coverBody!.RootElement.GetProperty("coverMediaRef").GetString();
            Assert.StartsWith("restaurant-menu-cover/", cover);
            using (var denied = await visitor.GetAsync(
                "/api/commerce/v1/restaurant/digital-menu/preview"))
                Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            using (var preview = await admin.GetAsync(
                "/api/commerce/v1/restaurant/digital-menu/preview"))
            {
                preview.EnsureSuccessStatusCode();
                var draft = (await preview.Content.ReadFromJsonAsync<
                    RestaurantDigitalMenuView>())!;
                Assert.Empty(draft.Categories);
                using var previewProducts = await admin.GetAsync(
                    $"/api/commerce/v1/restaurant/digital-menu/preview/products?categoryId={categoryId:D}");
                previewProducts.EnsureSuccessStatusCode();
                var page = (await previewProducts.Content.ReadFromJsonAsync<
                    RestaurantDigitalMenuProductPage>())!;
                Assert.Empty(page.Items);
            }
            using (var hidden = await admin.PutAsJsonAsync(
                "/api/commerce/v1/restaurant/digital-menu",
                new SaveRestaurantDigitalMenuRequest("Carta de prueba",
                    "Comida recién hecha", false, null,
                    [new(productId, "Descripción elegida para clientes")], CoverMediaRef: cover)))
            {
                hidden.EnsureSuccessStatusCode();
                var config = (await hidden.Content.ReadFromJsonAsync<
                    RestaurantDigitalMenuConfiguration>())!;
                Assert.Single(config.Products);
                Assert.Equal(productId, config.Products[0].ProductId);
                using var draftProducts = await admin.GetAsync(
                    $"/api/commerce/v1/restaurant/digital-menu/preview/products?categoryId={categoryId:D}");
                draftProducts.EnsureSuccessStatusCode();
                var draft = (await draftProducts.Content.ReadFromJsonAsync<RestaurantDigitalMenuProductPage>())!;
                Assert.Equal(expectedImage, Assert.Single(draft.Items).ImageUrl);
                using var unpublished = await visitor.GetAsync(
                    $"/api/public/v1/restaurant-menus/{config.PublicCode}");
                Assert.Equal(HttpStatusCode.NotFound, unpublished.StatusCode);

                using var published = await admin.PutAsJsonAsync(
                    "/api/commerce/v1/restaurant/digital-menu",
                    new SaveRestaurantDigitalMenuRequest("Carta de prueba",
                        "Comida recién hecha", true, config.RowVersion));
                published.EnsureSuccessStatusCode();
                config = (await published.Content.ReadFromJsonAsync<
                    RestaurantDigitalMenuConfiguration>())!;
                using var view = await visitor.GetAsync(
                    $"/api/public/v1/restaurant-menus/{config.PublicCode}");
                view.EnsureSuccessStatusCode();
                var menu = (await view.Content.ReadFromJsonAsync<
                    RestaurantDigitalMenuView>())!;
                Assert.Equal("Carta de prueba", menu.Title);
                Assert.EndsWith(cover!, menu.CoverUrl);
                Assert.Contains(menu.Categories,
                    category => category.CategoryId == categoryId &&
                        category.ProductCount == 1);
                using var products = await visitor.GetAsync(
                    $"/api/public/v1/restaurant-menus/{config.PublicCode}/products?categoryId={categoryId:D}");
                products.EnsureSuccessStatusCode();
                var page = (await products.Content.ReadFromJsonAsync<
                    RestaurantDigitalMenuProductPage>())!;
                var publishedProduct = Assert.Single(page.Items);
                Assert.Equal(productId, publishedProduct.ProductId);
                Assert.Equal(20000m, publishedProduct.Price);
                Assert.Equal(expectedImage, publishedProduct.ImageUrl);
                Assert.Equal("Descripción elegida para clientes",
                    publishedProduct.Description);
                Assert.DoesNotContain(page.Items,
                    product => product.ProductId == excludedProductId);
                var compactCode = WebEncoders.Base64UrlEncode(Convert.FromHexString(config.PublicCode));
                using var compactQr = await visitor.GetAsync(
                    $"/api/public/v1/restaurant-menus/{config.PublicCode}/qr?url={Uri.EscapeDataString($"https://example.com/m/{compactCode}")}");
                compactQr.EnsureSuccessStatusCode();
                Assert.Contains("<svg", await compactQr.Content.ReadAsStringAsync());
                using var ordersQr = await visitor.GetAsync(
                    $"/api/public/v1/restaurant-menus/{config.PublicCode}/qr?url={Uri.EscapeDataString($"https://example.com/p/{compactCode}")}");
                Assert.Equal(HttpStatusCode.BadRequest, ordersQr.StatusCode);
                config = await VerifySharedMenuSitesAsync(admin, visitor, config, categoryId, productId);
                await VerifyPublicOrderCaptureAsync(admin, visitor, config, categoryId, productId, excludedProductId);
                await VerifyAllMenuCategoriesAsync(admin, visitor, productId);
            }
        }
        finally { await RestoreModeAsync(); }
    }

    private async Task VerifyAllMenuCategoriesAsync(HttpClient admin, HttpClient visitor, Guid sourceProductId)
    {
        var meals = Guid.NewGuid();
        var drinks = Guid.NewGuid();
        var ids = Enumerable.Range(0, 26).Select(_ => Guid.NewGuid()).ToArray();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var seed = new SqlCommand("""
                    DECLARE @TaxId uniqueidentifier=(SELECT TaxProfileId FROM dbo.Products WHERE ProductId=@Source);
                    INSERT dbo.ProductCategories(ProductCategoryId,TenantId,Name,DisplayOrder,IsActive,IsBrowsable)
                    VALUES(@Meals,@TenantId,N'Platos carta paginada',10,1,1),
                          (@Drinks,@TenantId,N'Bebidas carta paginada',20,1,1);
                    INSERT dbo.Products(ProductId,TenantId,ProductCode,BaseUnitCode,TaxProfileId,ProductCategoryId,
                        Name,Currency,ManageStock,IsIngredient,IsActive,CreatedAt)
                    SELECT TRY_CONVERT(uniqueidentifier,value),@TenantId,LEFT(CONCAT(N'MENU-',value),32),N'EA',@TaxId,
                        CASE WHEN CONVERT(int,[key])<24 THEN @Meals ELSE @Drinks END,
                        CASE WHEN [key]=N'25' THEN N'Limonada de hierbabuena' ELSE CONCAT(N'Producto paginado ',[key]) END,
                        N'COP',0,0,1,SYSUTCDATETIME()
                    FROM OPENJSON(@Ids);
                    INSERT dbo.ProductPrices(ProductPriceId,BusinessId,ProductId,Amount,PreparedAmount,
                        CurrencyCode,ValidFrom,IsActive,CreatedAt)
                    SELECT NEWID(),@BusinessId,TRY_CONVERT(uniqueidentifier,value),8000,8000,
                        N'COP',DATEADD(day,-1,SYSDATETIMEOFFSET()),1,SYSDATETIMEOFFSET()
                    FROM OPENJSON(@Ids);
                    """, connection);
            seed.Parameters.AddWithValue("@Source", sourceProductId);
            seed.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            seed.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            seed.Parameters.AddWithValue("@Meals", meals);
            seed.Parameters.AddWithValue("@Drinks", drinks);
            seed.Parameters.AddWithValue("@Ids", JsonSerializer.Serialize(ids));
            await seed.ExecuteNonQueryAsync();
        }

        const string settings = "/api/commerce/v1/restaurant/digital-menu";
        var current = (await admin.GetFromJsonAsync<RestaurantDigitalMenuConfiguration>(settings))!;
        using var saved = await admin.PutAsJsonAsync(settings,
            new SaveRestaurantDigitalMenuRequest("Carta paginada", null, true, current.RowVersion,
                ids.Select(id => new RestaurantDigitalMenuSelectedProductInput(id, null)).ToArray()));
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        var config = (await saved.Content.ReadFromJsonAsync<RestaurantDigitalMenuConfiguration>())!;
        var url = $"/api/public/v1/restaurant-menus/{config.PublicCode}/products";
        var first = (await visitor.GetFromJsonAsync<RestaurantDigitalMenuProductPage>($"{url}?page=1"))!;
        Assert.Equal(ids.Take(24), first.Items.Select(product => product.ProductId));
        Assert.True(first.HasMore);
        var next = (await visitor.GetFromJsonAsync<RestaurantDigitalMenuProductPage>($"{url}?page=2"))!;
        Assert.Equal(ids.Skip(24), next.Items.Select(product => product.ProductId));
        Assert.False(next.HasMore);
        var category = (await visitor.GetFromJsonAsync<RestaurantDigitalMenuProductPage>(
            $"{url}?categoryId={drinks:D}"))!;
        Assert.Equal(ids.Skip(24), category.Items.Select(product => product.ProductId));
        var found = (await visitor.GetFromJsonAsync<RestaurantDigitalMenuProductPage>($"{url}?search=LIMÓNADA"))!;
        Assert.Equal(ids[^1], Assert.Single(found.Items).ProductId);
        Assert.False(found.HasMore);
        var preview = (await admin.GetFromJsonAsync<RestaurantDigitalMenuProductPage>($"{settings}/preview/products?page=2"))!;
        Assert.Equal(ids.Skip(24), preview.Items.Select(product => product.ProductId));
    }

    private async Task<RestaurantDigitalMenuConfiguration> VerifySharedMenuSitesAsync(HttpClient admin,
        HttpClient visitor, RestaurantDigitalMenuConfiguration config, Guid categoryId, Guid productId)
    {
        const string configurationPath = "/api/commerce/v1/restaurant/digital-menu";
        var first = fixture.BusinessId;
        var other = Guid.NewGuid();
        var occupied = Guid.NewGuid();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var seed = new SqlCommand("""
            INSERT dbo.Businesses (BusinessId,TenantId,Name,Description,Address,Phone,Email,Website,PointOfSaleMode)
            VALUES(@Other,@Tenant,N'Norte',N'Prueba',N'Avenida 19 # 90-10',N'3000000010',N'norte@example.test',N'',N'RestaurantBar'),
                  (@Occupied,@Tenant,N'Occidente',N'Prueba',N'Calle 12 # 15-20',N'3000000011',N'occidente@example.test',N'',N'RestaurantBar');
            INSERT dbo.RolePermissions(RolePermissionId,RoleId,PermissionId,AssignedAt)
            SELECT NEWID(),@Role,permission.PermissionId,SYSUTCDATETIME()
            FROM dbo.Permissions permission WHERE permission.Resource=N'businesses.update'
               AND NOT EXISTS (SELECT 1 FROM dbo.RolePermissions assigned
                 WHERE assigned.RoleId=@Role AND assigned.PermissionId=permission.PermissionId);
            INSERT dbo.UserRoles(UserRoleId,UserId,RoleId,BusinessId,AssignedAt)
            VALUES(NEWID(),@User,@Role,@Other,SYSUTCDATETIME()),(NEWID(),@User,@Role,@Occupied,SYSUTCDATETIME());
            INSERT dbo.ProductPrices(ProductPriceId,BusinessId,ProductId,Amount,CurrencyCode,ValidFrom,IsActive,CreatedAt)
            VALUES(NEWID(),@Other,@Product,23500,N'COP',DATEADD(day,-1,SYSDATETIMEOFFSET()),1,SYSDATETIMEOFFSET());
            INSERT sales.RestaurantDigitalMenus(BusinessId,TenantId,PublicCode,Title,IsPublished,CreatedAt,UpdatedAt)
            VALUES(@Occupied,@Tenant,LOWER(CONVERT(varchar(32),CRYPT_GEN_RANDOM(16),2)),N'Otra carta',1,SYSDATETIMEOFFSET(),SYSDATETIMEOFFSET());
            """, connection);
        seed.Parameters.AddWithValue("@Tenant", fixture.TenantId);
        seed.Parameters.AddWithValue("@Other", other);
        seed.Parameters.AddWithValue("@Occupied", occupied);
        seed.Parameters.AddWithValue("@User", fixture.UserId);
        seed.Parameters.AddWithValue("@Role", fixture.RoleId);
        seed.Parameters.AddWithValue("@Product", productId);
        await seed.ExecuteNonQueryAsync();

        var request = new SaveRestaurantDigitalMenuRequest(config.Title, config.Introduction, true, config.RowVersion,
            SiteBusinessIds: [first, occupied]);
        using var conflict = await admin.PutAsJsonAsync(configurationPath, request);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        using var saved = await admin.PutAsJsonAsync(configurationPath, request with { SiteBusinessIds = [first, other] });
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        var shared = (await saved.Content.ReadFromJsonAsync<RestaurantDigitalMenuConfiguration>())!;
        Assert.Contains(other, shared.SiteBusinessIds!);
        var directory = (await visitor.GetFromJsonAsync<RestaurantDigitalMenuView>(
            $"/api/public/v1/restaurant-menus/{config.PublicCode}?includeSites=true"))!;
        Assert.Equal(2, directory.Sites!.Count);
        var north = Assert.Single(directory.Sites, site => site.Name == "Norte");
        Assert.Equal("Avenida 19 # 90-10", north.Address);
        var menu = (await visitor.GetFromJsonAsync<RestaurantDigitalMenuView>(
            $"/api/public/v1/restaurant-menus/{north.PublicCode}"))!;
        Assert.Equal(config.Title, menu.Title);
        Assert.Null(menu.Sites);
        var products = (await visitor.GetFromJsonAsync<RestaurantDigitalMenuProductPage>(
            $"/api/public/v1/restaurant-menus/{north.PublicCode}/products?categoryId={categoryId:D}"))!;
        var product = Assert.Single(products.Items);
        Assert.Equal(productId, product.ProductId);
        Assert.Equal(23500m, product.Price);

        using var detached = await admin.PutAsJsonAsync(configurationPath, request with
        {
            RowVersion = shared.RowVersion, SiteBusinessIds = [first]
        });
        Assert.True(detached.IsSuccessStatusCode, await detached.Content.ReadAsStringAsync());
        using var noLongerPublic = await visitor.GetAsync($"/api/public/v1/restaurant-menus/{north.PublicCode}");
        Assert.Equal(HttpStatusCode.NotFound, noLongerPublic.StatusCode);
        return (await detached.Content.ReadFromJsonAsync<RestaurantDigitalMenuConfiguration>())!;
    }

    private async Task VerifyPublicOrderCaptureAsync(HttpClient admin, HttpClient visitor,
        RestaurantDigitalMenuConfiguration config, Guid configCategoryId, Guid productId, Guid excludedProductId)
    {
        const string number = "+573005551940";
        const string configurationPath = "/api/commerce/v1/restaurant/digital-menu";
        var path = $"/api/public/v1/restaurant-menus/{config.PublicCode}/orders";
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var setup = new SqlCommand("""
            DECLARE @PreviousNegative bit;
            SELECT @PreviousNegative=AllowNegativeStockSales FROM dbo.Warehouses WHERE WarehouseId=@WarehouseId;
            UPDATE dbo.Warehouses SET AllowNegativeStockSales=0 WHERE WarehouseId=@WarehouseId;
            IF NOT EXISTS(SELECT 1 FROM dbo.Warehouses WHERE BusinessId=@BusinessId AND Code=N'PED')
                INSERT dbo.Warehouses(WarehouseId,BusinessId,Code,Name,AllowNegativeStockSales,IsSystem,UseForSales,IsActive,CreatedAt)
                VALUES(NEWID(),@BusinessId,N'PED',N'Pedidos',0,1,0,1,SYSDATETIMEOFFSET());
            UPDATE dbo.Products SET ManageStock=1,AllowsFractionalSale=1 WHERE ProductId IN(@ProductId,@ExtraProductId);
            UPDATE dbo.ProductPrices SET Amount=22000.01,PreparedAmount=22000.01
            WHERE BusinessId=@BusinessId AND ProductId=@ExtraProductId;
            INSERT dbo.InventoryBalances(BusinessId,WarehouseId,ProductId,QuantityOnHand,AverageUnitCost,
                InventoryValue,LastProcessingSequence,UpdatedAt)
            VALUES(@BusinessId,@WarehouseId,@ProductId,2,8000,16000,0,SYSDATETIMEOFFSET()),
                  (@BusinessId,@WarehouseId,@ExtraProductId,1,3000,3000,0,SYSDATETIMEOFFSET());
            UPDATE dbo.Businesses SET OrderSalesWarehouseId=@WarehouseId,RestaurantOrdersWhatsAppNumber=@Number
            OUTPUT deleted.OrderSalesWarehouseId,deleted.RestaurantOrdersWhatsAppNumber,@PreviousNegative WHERE BusinessId=@BusinessId;
            """, connection);
        setup.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        setup.Parameters.AddWithValue("@WarehouseId", fixture.WarehouseId);
        setup.Parameters.AddWithValue("@ProductId", productId);
        setup.Parameters.AddWithValue("@ExtraProductId", excludedProductId);
        setup.Parameters.AddWithValue("@Number", number);
        object previousWarehouse;
        object previousNumber;
        bool previousNegative;
        await using (var reader = await setup.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            previousWarehouse = reader.GetValue(0);
            previousNumber = reader.GetValue(1);
            previousNegative = reader.GetBoolean(2);
        }

        try
        {
            var request = new PublicRestaurantQuoteRequest(RestaurantOrderMode.Pickup, [new(productId, 2, "Sin cebolla")]);
            using var blockedQuote = await visitor.PostAsJsonAsync($"{path}/quote", request);
            Assert.Equal(HttpStatusCode.Conflict, blockedQuote.StatusCode);
            using var enabled = await admin.PutAsJsonAsync(configurationPath, new SaveRestaurantDigitalMenuRequest(
                config.Title, config.Introduction, true, config.RowVersion, AcceptPickupOrders: true));
            enabled.EnsureSuccessStatusCode();
            config = (await enabled.Content.ReadFromJsonAsync<RestaurantDigitalMenuConfiguration>())!;
            Assert.True(config.AcceptPickupOrders);
            Assert.False(config.AcceptDeliveryOrders);

            using var excluded = await visitor.PostAsJsonAsync($"{path}/quote", request with
            {
                Lines = [new(excludedProductId, 1, null)]
            });
            Assert.Equal(HttpStatusCode.Conflict, excluded.StatusCode);
            using var otherMode = await visitor.PostAsJsonAsync($"{path}/quote",
                request with { Mode = RestaurantOrderMode.Delivery });
            Assert.Equal(HttpStatusCode.Conflict, otherMode.StatusCode);

            var stationId = Guid.NewGuid();
            using (var station = await admin.PostAsJsonAsync("/api/commerce/v1/restaurant/stations",
                new CreateRestaurantStationRequest(stationId, fixture.BusinessId,
                    $"K-{stationId:N}"[..12], "Cocina del menú", 0, "Preparation", 15)))
                station.EnsureSuccessStatusCode();
            using (var route = await admin.PutAsJsonAsync($"/api/commerce/v1/restaurant/product-routes/{productId:D}",
                new SetRestaurantProductRouteRequest(fixture.BusinessId, stationId, null, null)))
                route.EnsureSuccessStatusCode();
            var groupId = Guid.NewGuid();
            using (var publishMixed = await admin.PutAsJsonAsync(configurationPath, new SaveRestaurantDigitalMenuRequest(
                config.Title, config.Introduction, true, config.RowVersion,
                [new(productId, null, [new(groupId, "Acompañante", 1, 1, [excludedProductId])])],
                AcceptDeliveryOrders: true)))
            {
                publishMixed.EnsureSuccessStatusCode();
                config = (await publishMixed.Content.ReadFromJsonAsync<RestaurantDigitalMenuConfiguration>())!;
            }
            Assert.Equal(productId, Assert.Single(config.Products).ProductId);
            Assert.Equal(excludedProductId, Assert.Single(config.OptionProducts!).ProductId);
            var configuredMenu = (await admin.GetFromJsonAsync<RestaurantDigitalMenuConfiguration>(configurationPath))!;
            Assert.Equal(excludedProductId, Assert.Single(configuredMenu.OptionProducts!).ProductId);
            const string address = "Carrera 4 # 12-31, apartamento 2";
            request = request with { Mode = RestaurantOrderMode.Delivery };
            using var incomplete = await visitor.PostAsJsonAsync($"{path}/quote", request);
            Assert.Equal(HttpStatusCode.Conflict, incomplete.StatusCode);
            request = request with { Lines = [new(productId, 1.375m, "Sin cebolla", [new(groupId, excludedProductId)])] };
            var menuProducts = await visitor.GetFromJsonAsync<RestaurantDigitalMenuProductPage>(
                $"/api/public/v1/restaurant-menus/{config.PublicCode}/products?categoryId={configCategoryId:D}");
            var publicProduct = Assert.Single(menuProducts!.Items, item => item.ProductId == productId);
            Assert.True(publicProduct.AllowsFractionalSale);
            var choice = Assert.Single(Assert.Single(publicProduct.OptionGroups!).Options);
            Assert.Equal(excludedProductId, choice.ProductId);
            Assert.Equal(22000.01m, choice.ReferencePrice);
            Assert.Equal("COP", choice.CurrencyCode);

            var sameOption = new PublicRestaurantOptionSelection(groupId, excludedProductId, 1);
            PublicRestaurantOrderLine[] WithOptions(params PublicRestaurantOptionSelection[] options) =>
                [request.Lines[0] with { Options = options }];
            using var invalidQuantity = await visitor.PostAsJsonAsync($"{path}/quote", request with
            {
                Lines = WithOptions(sameOption with { Quantity = 0 })
            });
            Assert.Equal(HttpStatusCode.BadRequest, invalidQuantity.StatusCode);
            using var duplicateOption = await visitor.PostAsJsonAsync($"{path}/quote", request with
            {
                Lines = WithOptions(sameOption, sameOption with { Quantity = 2 })
            });
            Assert.Equal(HttpStatusCode.BadRequest, duplicateOption.StatusCode);

            using var quotation = await visitor.PostAsJsonAsync($"{path}/quote", request);
            quotation.EnsureSuccessStatusCode();
            var quote = (await quotation.Content.ReadFromJsonAsync<PublicRestaurantQuote>())!;
            Assert.Equal(57750.01m, quote.Total);
            var quotedAddOn = Assert.Single(quote.Lines, item => item.ProductId == excludedProductId);
            Assert.Equal(1, quotedAddOn.ParentLine);
            Assert.Equal(1.375m,quotedAddOn.Quantity);
            Assert.Equal(22000.01m,quotedAddOn.UnitPrice);
            Assert.Equal(30250.01m,quotedAddOn.LineTotal);
            var draft = new PublicRestaurantOrderRequest(request.Mode, request.Lines, Guid.NewGuid(),
                new string('0', 64), "Cliente de prueba", "3005551941", address);
            using var stale = await visitor.PostAsJsonAsync(path, draft);
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            Assert.Equal(quote.Version, (await stale.Content.ReadFromJsonAsync<PublicRestaurantQuote>())!.Version);

            draft = draft with { QuoteVersion = quote.Version };
            using var captured = await visitor.PostAsJsonAsync(path, draft);
            Assert.True(captured.IsSuccessStatusCode, await captured.Content.ReadAsStringAsync());
            var receipt = (await captured.Content.ReadFromJsonAsync<PublicRestaurantOrderReceipt>())!;
            Assert.Matches("^PED[0-9]{2,8}-[0-9]{8}$", receipt.OrderNumber);
            Assert.DoesNotContain("PED00-", receipt.OrderNumber);
            Assert.Equal(number, receipt.WhatsAppNumber);
            Assert.Equal(fixture.BusinessId, receipt.BusinessId);
            Assert.Equal(fixture.TenantId, receipt.TenantId);
            Assert.Equal(57750.01m, receipt.Total);
            var orderPath = $"/api/commerce/v1/orders/{receipt.OrderId:D}";
            using var unauthenticatedOrder = await visitor.GetAsync(orderPath);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthenticatedOrder.StatusCode);
            using var staff = fixture.CreateAdminClient("orders.read", "orders.review", "orders.recover", "orders.update", "orders.cancel", "sales.create");
            var pending = (await staff.GetFromJsonAsync<OrderDetail>(orderPath))!;
            Assert.False(pending.CanInvoice);
            Assert.Equal("PendingRestaurantAcceptance", pending.Status);
            OrderPage? list;
            using (var orderListReads = new InventoryBalanceProcessingTests.CommandCounter(connection.Database,
                commandFilter: command => command.CommandText.Contains("WITH Page AS", StringComparison.Ordinal) ||
                    command.CommandText.Contains("o.DeliveryAddressSnapshot", StringComparison.Ordinal)))
            {
                list = await staff.GetFromJsonAsync<OrderPage>(
                    $"/api/commerce/v1/orders?orderNumber={receipt.OrderNumber}&status=PendingRestaurantAcceptance&page=1&pageSize=20");
                Assert.Equal(1, orderListReads.Count);
            }
            var listedOrder = Assert.Single(list!.Items);
            Assert.Equal(pending.AcceptanceVersion, listedOrder.AcceptanceVersion);
            Assert.Equal("Delivery", listedOrder.RestaurantOrderMode);
            Assert.Equal(draft.Name, listedOrder.CustomerName);
            Assert.Equal(draft.Phone, listedOrder.CustomerPhone);
            Assert.Equal(address, listedOrder.DeliveryAddress);
            Assert.Equal("PendingRestaurantAcceptance", (await ListActiveAsync(receipt.OrderNumber))!.Status);
            Assert.Equal(fixture.WarehouseId, pending.WarehouseId);
            Assert.Null(pending.CustomerId);
            Assert.Equal("Delivery", pending.RestaurantOrderMode);
            Assert.Equal(address, pending.DeliveryAddress);
            var line = Assert.Single(pending.Lines, line => line.ProductId == productId);
            Assert.Equal("Sin cebolla", line.PreparationNote);
            Assert.Equal(0, line.ReservedQuantity);

            var twoExtras = WithOptions(sameOption with { Quantity = 2 });
            using var secondQuoteResponse = await visitor.PostAsJsonAsync($"{path}/quote", request with { Lines = twoExtras });
            secondQuoteResponse.EnsureSuccessStatusCode();
            var secondQuote = (await secondQuoteResponse.Content.ReadFromJsonAsync<PublicRestaurantQuote>())!;
            var secondQuotedExtra = Assert.Single(secondQuote.Lines, item => item.ProductId == excludedProductId);
            Assert.Equal(2.750m, secondQuotedExtra.Quantity);
            Assert.Equal(60500.03m, secondQuotedExtra.LineTotal);
            Assert.Equal(88000.03m, secondQuote.Total);
            using var secondCapture = await visitor.PostAsJsonAsync(path, draft with
            {
                Lines = twoExtras, QuoteVersion = secondQuote.Version, IdempotencyKey = Guid.NewGuid()
            });
            Assert.True(secondCapture.IsSuccessStatusCode, await secondCapture.Content.ReadAsStringAsync());
            var nextReceipt = (await secondCapture.Content.ReadFromJsonAsync<PublicRestaurantOrderReceipt>())!;
            Assert.Equal(receipt.OrderNumber.Split('-')[0], nextReceipt.OrderNumber.Split('-')[0]);
            Assert.Equal(int.Parse(receipt.OrderNumber[^8..]) + 1, int.Parse(nextReceipt.OrderNumber[^8..]));
            Assert.Equal(secondQuote.Total, nextReceipt.Total);
            await VerifyConcurrentPublicCapturesAsync();

            using var pause = await admin.PutAsJsonAsync(configurationPath, new SaveRestaurantDigitalMenuRequest(
                config.Title, config.Introduction, false, config.RowVersion));
            pause.EnsureSuccessStatusCode();
            using var replay = await visitor.PostAsJsonAsync(path, draft with { Lines = WithOptions(sameOption) });
            replay.EnsureSuccessStatusCode();
            Assert.Equal(receipt, await replay.Content.ReadFromJsonAsync<PublicRestaurantOrderReceipt>());
            using var mismatch = await visitor.PostAsJsonAsync(path, draft with { Name = "Otro cliente" });
            Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);

            using var readOnly = fixture.CreateAdminClient("orders.read");
            var quantityPath = $"{orderPath}/restaurant-quantities";
            var edit = new UpdateRestaurantOrderQuantitiesRequest(pending.AcceptanceVersion!, [new(line.OrderItemId, 0.875m)]);
            using var deniedEdit = await readOnly.PutAsJsonAsync(quantityPath, edit);
            Assert.Equal(HttpStatusCode.Forbidden, deniedEdit.StatusCode);
            var startedEdit = Stopwatch.GetTimestamp();
            OrderDetail updatedPending;
            using (var editCommands = new InventoryBalanceProcessingTests.CommandCounter(connection.Database,
                commandFilter: command => command.Parameters.Contains("@OrderId") &&
                    Equals(command.Parameters["@OrderId"].Value, receipt.OrderId)))
            using (var savedEdit = await staff.PutAsJsonAsync(quantityPath, edit))
            {
                Assert.True(savedEdit.IsSuccessStatusCode, await savedEdit.Content.ReadAsStringAsync());
                Assert.Equal(4, editCommands.Count);
                updatedPending = (await savedEdit.Content.ReadFromJsonAsync<OrderDetail>())!;
            }
            output.WriteLine("Edición local de cantidades de un pedido: {0:F0} ms.",
                Stopwatch.GetElapsedTime(startedEdit).TotalMilliseconds);
            Assert.Equal("PendingRestaurantAcceptance", updatedPending.Status);
            Assert.Equal(47750.01m, updatedPending.Total);
            Assert.Equal(0.875m, Assert.Single(updatedPending.Lines, item => item.OrderItemId == line.OrderItemId).Quantity);
            Assert.All(updatedPending.Lines, item => Assert.Equal(0m, item.ReservedQuantity));
            using var staleEdit = await staff.PutAsJsonAsync(quantityPath, edit);
            Assert.Equal(HttpStatusCode.Conflict, staleEdit.StatusCode);
            using var restoredEdit = await staff.PutAsJsonAsync(quantityPath,
                new UpdateRestaurantOrderQuantitiesRequest(updatedPending.AcceptanceVersion!, [new(line.OrderItemId, 1.375m)]));
            Assert.True(restoredEdit.IsSuccessStatusCode, await restoredEdit.Content.ReadAsStringAsync());
            var restoredPending = (await restoredEdit.Content.ReadFromJsonAsync<OrderDetail>())!;
            Assert.Equal(receipt.Total, restoredPending.Total);
            var acceptance = new AcceptRestaurantOrderRequest(restoredPending.AcceptanceVersion!);
            var stationConfigurationPath = $"/api/commerce/v1/restaurant/stations/{stationId:D}/command-configuration";
            var stationConfiguration = (await admin.GetFromJsonAsync<RestaurantCommandConfiguration>(stationConfigurationPath))!;
            using (var updatedStation = await admin.PutAsJsonAsync(stationConfigurationPath,
                new UpdateRestaurantCommandConfigurationRequest("Cocina del menú", "Both", fixture.DeviceId,
                    "COCINA-MENU", stationConfiguration.RowVersion)))
                updatedStation.EnsureSuccessStatusCode();
            using var blocked = await readOnly.PostAsJsonAsync($"{orderPath}/accept-restaurant", acceptance);
            Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
            using var shortage = await staff.PostAsJsonAsync($"{orderPath}/accept-restaurant", acceptance);
            Assert.True(shortage.IsSuccessStatusCode, await shortage.Content.ReadAsStringAsync());
            var review = (await shortage.Content.ReadFromJsonAsync<RestaurantOrderAcceptance>())!;
            Assert.Equal("InReview", review.Status);
            Assert.False(review.CanInvoice);
            Assert.Equal(1.375m, Assert.Single(review.Reservations, reserved => reserved.OrderItemId == line.OrderItemId).ReservedQuantity);
            var firstExtra = Assert.Single(restoredPending.Lines, item => item.ProductId == excludedProductId);
            Assert.Equal(new RestaurantOrderStockIssue(firstExtra.OrderItemId, 1.375m, 1m, 0.375m, true),
                Assert.Single(review.StockReview!));
            Assert.Equal(review.StockReview, (await staff.GetFromJsonAsync<OrderDetail>(orderPath))!.StockReview);
            Assert.Equal("InReview", (await ListActiveAsync(receipt.OrderNumber))!.Status);
            using var kitchen = fixture.CreateAdminClient("restaurant.commands.read", "restaurant.commands.manage");
            var commandPath = $"/api/commerce/v1/restaurant/command-cards?stationId={stationId:D}";
            Assert.Empty((await kitchen.GetFromJsonAsync<RestaurantCommandBoardPage>(commandPath))!.Items);

            await using var balance = new SqlCommand("""
                SELECT balance.QuantityOnHand FROM dbo.InventoryBalances balance
                WHERE balance.BusinessId=@BusinessId AND balance.WarehouseId=@WarehouseId AND balance.ProductId=@ProductId;
                """, connection);
            balance.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            balance.Parameters.AddWithValue("@WarehouseId", fixture.WarehouseId);
            balance.Parameters.AddWithValue("@ProductId", productId);
            Assert.Equal(0.625m, Assert.IsType<decimal>(await balance.ExecuteScalarAsync()));
            using var adjusted = await staff.PutAsJsonAsync(quantityPath,
                new UpdateRestaurantOrderQuantitiesRequest(review.AcceptanceVersion!, [new(line.OrderItemId, 0.875m)]));
            Assert.True(adjusted.IsSuccessStatusCode, await adjusted.Content.ReadAsStringAsync());
            var adjustedReview = (await adjusted.Content.ReadFromJsonAsync<OrderDetail>())!;
            Assert.Equal("InReview", adjustedReview.Status);
            Assert.Equal(0.875m, Assert.Single(adjustedReview.Lines, item => item.OrderItemId == line.OrderItemId).ReservedQuantity);
            Assert.Equal(1.125m, Assert.IsType<decimal>(await balance.ExecuteScalarAsync()));
            Assert.Equal(firstExtra.OrderItemId, Assert.Single(adjustedReview.StockReview!).OrderItemId);
            using var increase = await staff.PutAsJsonAsync(quantityPath,
                new UpdateRestaurantOrderQuantitiesRequest(adjustedReview.AcceptanceVersion!, [new(line.OrderItemId, 1.375m)]));
            Assert.True(increase.IsSuccessStatusCode, await increase.Content.ReadAsStringAsync());
            var readyToCheck = (await increase.Content.ReadFromJsonAsync<OrderDetail>())!;
            Assert.Equal("InReview", readyToCheck.Status);
            Assert.Equal(1.125m, Assert.IsType<decimal>(await balance.ExecuteScalarAsync()));
            Assert.Empty((await kitchen.GetFromJsonAsync<RestaurantCommandBoardPage>(commandPath))!.Items);

            await using (var allowNegative = new SqlCommand("UPDATE dbo.Warehouses SET AllowNegativeStockSales=1 WHERE WarehouseId=@WarehouseId;", connection))
            {
                allowNegative.Parameters.AddWithValue("@WarehouseId", fixture.WarehouseId);
                await allowNegative.ExecuteNonQueryAsync();
            }
            using var replayReview = await staff.PostAsJsonAsync($"{orderPath}/accept-restaurant", acceptance);
            Assert.Equal("InReview", (await replayReview.Content.ReadFromJsonAsync<RestaurantOrderAcceptance>())!.Status);
            RestaurantOrderAcceptance result;
            var acceptanceStart = Stopwatch.GetTimestamp();
            using (var acceptanceReads = new InventoryBalanceProcessingTests.CommandCounter(connection.Database,
                commandFilter: command => command.CommandText.Contains("orders.Source=3", StringComparison.Ordinal) ||
                    command.CommandText.Contains("JSON_VALUE(item.RawPayloadJson,'$.ReservedQuantity')", StringComparison.Ordinal) ||
                    command.CommandText.Contains("dbo.DocumentSeries", StringComparison.Ordinal) ||
                    command.CommandText == "dbo.DocumentProcessingPayloadGet"))
            using (var accepted = await staff.PostAsJsonAsync($"{orderPath}/accept-restaurant", new AcceptRestaurantOrderRequest(readyToCheck.AcceptanceVersion!)))
            {
                Assert.True(accepted.IsSuccessStatusCode, await accepted.Content.ReadAsStringAsync());
                Assert.Equal(2, acceptanceReads.Count);
                result = (await accepted.Content.ReadFromJsonAsync<RestaurantOrderAcceptance>())!;
            }
            output.WriteLine("Aceptación local de un pedido con adicional: {0:F0} ms.",
                Stopwatch.GetElapsedTime(acceptanceStart).TotalMilliseconds);
            Assert.Equal("RestaurantPreparing", result.Status);
            Assert.NotNull(result.QuantityEditVersion);
            using (var sentLine = await staff.PutAsJsonAsync(quantityPath,
                new UpdateRestaurantOrderQuantitiesRequest(result.QuantityEditVersion!, [new(line.OrderItemId, 0.875m)])))
                Assert.Equal(HttpStatusCode.Conflict, sentLine.StatusCode);
            using (var directExtra = await staff.PutAsJsonAsync(quantityPath,
                new UpdateRestaurantOrderQuantitiesRequest(result.QuantityEditVersion!, [new(firstExtra.OrderItemId, 0.875m)])))
            {
                Assert.True(directExtra.IsSuccessStatusCode, await directExtra.Content.ReadAsStringAsync());
                var reduced = (await directExtra.Content.ReadFromJsonAsync<OrderDetail>())!;
                Assert.Equal("RestaurantPreparing", reduced.Status);
                Assert.Equal(0.875m, Assert.Single(reduced.Lines, item => item.OrderItemId == firstExtra.OrderItemId).ReservedQuantity);
                Assert.NotEqual(result.QuantityEditVersion, reduced.QuantityEditVersion);
                using var staleAcceptedEdit = await staff.PutAsJsonAsync(quantityPath,
                    new UpdateRestaurantOrderQuantitiesRequest(result.QuantityEditVersion!, [new(firstExtra.OrderItemId, 1.375m)]));
                Assert.Equal(HttpStatusCode.Conflict, staleAcceptedEdit.StatusCode);
                using var restored = await staff.PutAsJsonAsync(quantityPath,
                    new UpdateRestaurantOrderQuantitiesRequest(reduced.QuantityEditVersion!, [new(firstExtra.OrderItemId, 1.375m)]));
                Assert.True(restored.IsSuccessStatusCode, await restored.Content.ReadAsStringAsync());
                Assert.Equal(1.375m, Assert.Single((await restored.Content.ReadFromJsonAsync<OrderDetail>())!.Lines,
                    item => item.OrderItemId == firstExtra.OrderItemId).ReservedQuantity);
            }
            using (var device = fixture.CreateClient())
            using (var claimRequest = new HttpRequestMessage(HttpMethod.Post, "/api/pos/v1/restaurant/print-jobs/claim"))
            {
                claimRequest.Headers.Add("X-Auraly-Device-Id", fixture.DeviceId.ToString("D"));
                claimRequest.Headers.Add("X-Auraly-Device-Secret", ServerSliceFixture.DeviceSecret);
                using var claimed = await device.SendAsync(claimRequest);
                claimed.EnsureSuccessStatusCode();
                using var jobs = JsonDocument.Parse(await claimed.Content.ReadAsStringAsync());
                var printed = Assert.Single(jobs.RootElement.EnumerateArray()
                    .Where(job => job.GetProperty("profileKey").GetString() == "COCINA-MENU"));
                var printedCard = printed.GetProperty("card").Deserialize<RestaurantCommandCardView>(
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                Assert.Equal("Delivery", printedCard.RestaurantOrderMode);
                Assert.Equal(receipt.OrderNumber, printedCard.TableCode);
                Assert.Equal(draft.Name, printedCard.OrderCustomerName);
                Assert.Equal(draft.Phone, printedCard.OrderCustomerPhone);
                Assert.Equal(address, printedCard.OrderDeliveryAddress);
                using var ack = new HttpRequestMessage(HttpMethod.Post, $"/api/pos/v1/restaurant/print-jobs/{printedCard.CardId:D}/ack")
                {
                    Content = JsonContent.Create(new { LeaseToken = printed.GetProperty("leaseToken").GetGuid(), State = "Submitted" })
                };
                ack.Headers.Add("X-Auraly-Device-Id", fixture.DeviceId.ToString("D"));
                ack.Headers.Add("X-Auraly-Device-Secret", ServerSliceFixture.DeviceSecret);
                using var acknowledged = await device.SendAsync(ack);
                Assert.Equal(HttpStatusCode.NoContent, acknowledged.StatusCode);
            }
            Assert.True(result.CanInvoice);
            Assert.Equal("RestaurantPreparing", (await ListActiveAsync(receipt.OrderNumber))!.Status);
            Assert.Null(await ListActiveAsync(receipt.OrderNumber, "Available,RestaurantReadyForDelivery"));
            Assert.Equal("RestaurantPreparing", (await ListActiveAsync(receipt.OrderNumber, "Available,RestaurantPreparing"))!.Status);
            Assert.All(result.Reservations,reserved=>Assert.Equal(1.375m,reserved.ReservedQuantity));
            using var repeated = await staff.PostAsJsonAsync($"{orderPath}/accept-restaurant", acceptance);
            repeated.EnsureSuccessStatusCode();
            Assert.Equal(result.Reservations, (await repeated.Content.ReadFromJsonAsync<RestaurantOrderAcceptance>())!.Reservations);

            RestaurantCommandBoardPage? board;
            using (var boardReads = new InventoryBalanceProcessingTests.CommandCounter(connection.Database,
                commandFilter: command => command.CommandText.Contains("ORDER BY card.ReceivedAt,card.CardId,line.AddedAt", StringComparison.Ordinal) ||
                    command.CommandText.Contains("orderRow.DeliveryAddressSnapshot", StringComparison.Ordinal)))
            {
                board = await kitchen.GetFromJsonAsync<RestaurantCommandBoardPage>(commandPath);
                Assert.Equal(1, boardReads.Count);
            }
            var card = Assert.Single(board!.Items);
            Assert.Equal("Pending", card.State);
            Assert.Equal("Delivery", card.RestaurantOrderMode);
            Assert.Equal(receipt.OrderNumber, card.TableCode);
            Assert.Equal(draft.Name, card.OrderCustomerName);
            Assert.Equal(draft.Phone, card.OrderCustomerPhone);
            Assert.Equal(address, card.OrderDeliveryAddress);
            using (var blockedBoard = await readOnly.GetAsync(commandPath))
                Assert.Equal(HttpStatusCode.Forbidden, blockedBoard.StatusCode);
            var preparation = Assert.Single(card.Lines);
            Assert.Equal(line.OrderItemId, preparation.AdditionId);
            Assert.Equal("Sin cebolla", preparation.PreparationNote);

            Assert.Equal(0.625m, Assert.IsType<decimal>(await balance.ExecuteScalarAsync()));

            var sessionId = await fixture.OpenWebWorkSessionAsync();
            var recoverBeforeAccept = await RecoverAsync(nextReceipt.OrderId, await OpenDraftAsync());
            Assert.Equal(HttpStatusCode.Conflict, recoverBeforeAccept.StatusCode);
            recoverBeforeAccept.Dispose();
            var empty = await OpenDraftAsync();
            using (var recovery = await RecoverAsync(receipt.OrderId, empty))
                Assert.True(recovery.IsSuccessStatusCode, await recovery.Content.ReadAsStringAsync());
            var payable = await OpenDraftAsync();
            Assert.Equal(receipt.OrderId, payable.SourceOrderId);
            Assert.All(payable.Lines, lineItem => Assert.Equal(1.375m,lineItem.Quantity));
            using var invoice = new HttpRequestMessage(HttpMethod.Post, $"/api/commerce/v1/pos/drafts/{payable.DraftId:D}/complete")
            {
                Content = JsonContent.Create(new CompleteOnlineSalesDraftRequest(payable.Version,
                    [new OnlineSalesPayment("Cash",payable.PayableAmount,null,
                        RoundingAdjustment:PosPaymentRoundingPolicy.Adjustment(payable.PayableAmount))],
                    DocumentType:PosSaleDocumentTypes.Receipt, CostCenterId: fixture.BusinessId))
            };
            invoice.Headers.Add("Idempotency-Key", $"invoice-menu-{receipt.OrderId:N}");
            using var invoiceResponse = await staff.SendAsync(invoice);
            Assert.True(invoiceResponse.IsSuccessStatusCode, await invoiceResponse.Content.ReadAsStringAsync());
            var sale = (await invoiceResponse.Content.ReadFromJsonAsync<CompleteOnlineSalesDraftResponse>())!.Receipt;
            Assert.Equal(57750.01m,payable.PayableAmount);
            Assert.Equal(49.99m,sale.PayableRoundingAmount);
            Assert.Equal(57800m,sale.PayableAmount);
            await WaitForProcessedAsync(sale.DocumentId);
            await using (var invoiceInventory = new SqlCommand("""
                SELECT orders.ReleaseTransferId,
                       SUM(CASE WHEN movement.MovementType=N'Sale' AND movement.WarehouseId=orders.WarehouseId THEN 1 ELSE 0 END),
                       SUM(CASE WHEN movement.MovementType=N'TransferOut' AND movement.WarehouseId=orders.OrdersWarehouseId THEN 1 ELSE 0 END),
                       SUM(CASE WHEN movement.MovementType=N'TransferIn' AND movement.WarehouseId=orders.WarehouseId THEN 1 ELSE 0 END)
                FROM dbo.Orders orders
                JOIN dbo.InventoryMovements movement ON movement.BusinessId=orders.BusinessId
                 AND movement.DocumentId=@DocumentId
                WHERE orders.OrderId=@OrderId AND orders.BusinessId=@BusinessId
                GROUP BY orders.ReleaseTransferId;
                """, connection))
            {
                invoiceInventory.Parameters.AddWithValue("@DocumentId", sale.DocumentId);
                invoiceInventory.Parameters.AddWithValue("@OrderId", receipt.OrderId);
                invoiceInventory.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
                await using var movements = await invoiceInventory.ExecuteReaderAsync();
                Assert.True(await movements.ReadAsync());
                Assert.True(movements.IsDBNull(0));
                Assert.Equal(2, movements.GetInt32(1));
                Assert.Equal(2, movements.GetInt32(2));
                Assert.Equal(2, movements.GetInt32(3));
            }
            Assert.Null(await ListActiveAsync(receipt.OrderNumber));

            using var dispatch = fixture.CreateAdminClient(DispatchPermissionCodes.Create, DispatchPermissionCodes.AttachDocuments,
                DispatchPermissionCodes.Read, DispatchPermissionCodes.ReadAll);
            var candidates = await dispatch.GetFromJsonAsync<DispatchCandidatePage>(
                $"/api/commerce/v1/dispatches/candidates?search={Uri.EscapeDataString(sale.DocumentNumber)}&page=1&pageSize=20");
            Assert.Equal(address, Assert.Single(candidates!.Items).DeliveryAddress);
            var carrier = await fixture.SeedDispatchCarrierAsync();
            using var createdDispatch = await dispatch.PostAsJsonAsync("/api/commerce/v1/dispatches",
                new CreateDispatchRequest(fixture.BusinessId, DateOnly.FromDateTime(DateTime.UtcNow), "Operador de prueba",
                    null, carrier, null, [sale.DocumentId]));
            Assert.True(createdDispatch.IsSuccessStatusCode, await createdDispatch.Content.ReadAsStringAsync());
            var dispatchId = (await createdDispatch.Content.ReadFromJsonAsync<DispatchMutationResult>())!.DispatchId;
            await using (var verifyDispatch = new SqlCommand("""
                SELECT CustomerNameSnapshot,DeliveryAddressSnapshot,DeliveryPhoneSnapshot
                FROM dbo.DispatchSourceDocuments WHERE DispatchId=@DispatchId;
                """, connection))
            {
                verifyDispatch.Parameters.AddWithValue("@DispatchId", dispatchId);
                await using var reader = await verifyDispatch.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("Cliente de prueba", reader.GetString(0));
                Assert.Equal(address, reader.GetString(1));
                Assert.Equal("3005551941", reader.GetString(2));
            }

            var otherStationId = Guid.NewGuid();
            using (var station = await admin.PostAsJsonAsync("/api/commerce/v1/restaurant/stations",
                new CreateRestaurantStationRequest(otherStationId, fixture.BusinessId,
                    $"K-{otherStationId:N}"[..12], "Acompañamientos", 1, "Preparation", 15)))
                station.EnsureSuccessStatusCode();
            using (var route = await admin.PutAsJsonAsync($"/api/commerce/v1/restaurant/product-routes/{excludedProductId:D}",
                new SetRestaurantProductRouteRequest(fixture.BusinessId, otherStationId, null, null)))
                route.EnsureSuccessStatusCode();
            var nextOrderPath = $"/api/commerce/v1/orders/{nextReceipt.OrderId:D}";
            var nextPending = (await staff.GetFromJsonAsync<OrderDetail>(nextOrderPath))!;
            var storedExtra = Assert.Single(nextPending.Lines, item => item.ProductId == excludedProductId);
            Assert.Equal(2.750m, storedExtra.Quantity);
            using var nextAccepted = await staff.PostAsJsonAsync($"{nextOrderPath}/accept-restaurant",
                new AcceptRestaurantOrderRequest(nextPending.AcceptanceVersion!));
            Assert.True(nextAccepted.IsSuccessStatusCode, await nextAccepted.Content.ReadAsStringAsync());
            var secondAcceptance = (await nextAccepted.Content.ReadFromJsonAsync<RestaurantOrderAcceptance>())!;
            Assert.Equal(2.750m, Assert.Single(secondAcceptance.Reservations, item => item.OrderItemId == storedExtra.OrderItemId).ReservedQuantity);
            var firstStation = (await kitchen.GetFromJsonAsync<RestaurantCommandBoardPage>(commandPath))!;
            var firstCard = Assert.Single(firstStation.Items, item => item.TableCode == nextReceipt.OrderNumber);
            await MarkReadyAsync(firstCard);
            Assert.Equal("RestaurantPreparing", (await staff.GetFromJsonAsync<OrderDetail>(nextOrderPath))!.Status);
            var otherStation = (await kitchen.GetFromJsonAsync<RestaurantCommandBoardPage>(
                $"/api/commerce/v1/restaurant/command-cards?stationId={otherStationId:D}"))!;
            var extrasCard = Assert.Single(otherStation.Items);
            Assert.Equal(2.750m, Assert.Single(extrasCard.Lines).Quantity);
            await MarkReadyAsync(extrasCard);
            var ready = (await staff.GetFromJsonAsync<OrderDetail>(nextOrderPath))!;
            Assert.Equal("RestaurantReadyForDelivery", ready.Status);
            Assert.True(ready.CanInvoice);
            Assert.Equal("RestaurantReadyForDelivery", (await ListActiveAsync(nextReceipt.OrderNumber))!.Status);

            Assert.Equal(-0.750m, Assert.IsType<decimal>(await balance.ExecuteScalarAsync()));
            using (var recovery = await RecoverAsync(nextReceipt.OrderId, await OpenDraftAsync()))
                Assert.True(recovery.IsSuccessStatusCode, await recovery.Content.ReadAsStringAsync());
            var editable = await OpenDraftAsync();
            var originalMain = Assert.Single(ready.Lines, item => item.ProductId == productId);
            var recoveredMain = Assert.Single(editable.Lines, item => item.ProductId == productId);
            Assert.Equal(originalMain.OrderItemId, recoveredMain.SourceOrderItemId);
            Assert.Equal(storedExtra.OrderItemId,
                Assert.Single(editable.Lines, item => item.ProductId == excludedProductId).SourceOrderItemId);
            var savedOrderPath = $"/api/commerce/v1/seller-orders/{nextReceipt.OrderId:D}";
            var save = new Auraly.Api.SellerOrdersApi.UpdateSellerOrderRequest(null, null, "Recoger con cuidado",
                $"resave-menu-{nextReceipt.OrderId:N}",
                [new(productId, 0.875m, recoveredMain.PublicUnitPrice, PriceSource: recoveredMain.PriceSource,
                    DocumentUnitCost: recoveredMain.DocumentUnitCost, Description: recoveredMain.Description,
                    SourceOrderItemId: recoveredMain.SourceOrderItemId)],
                WorkSessionId: sessionId, OrderRecoveryClaimId: editable.OrderRecoveryClaimId);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var saved = await staff.PutAsJsonAsync(savedOrderPath, save);
                Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
                var updated = (await saved.Content.ReadFromJsonAsync<Auraly.Api.SellerOrdersApi.SellerOrderResult>())!;
                Assert.Equal(nextReceipt.OrderId, updated.OrderId);
                Assert.Equal(nextReceipt.OrderNumber, updated.OrderNumber);
            }
            var savedDetail = (await staff.GetFromJsonAsync<OrderDetail>(nextOrderPath))!;
            Assert.Equal(ready.CustomerName, savedDetail.CustomerName);
            Assert.Equal(ready.CustomerPhone, savedDetail.CustomerPhone);
            Assert.Equal(ready.DeliveryAddress, savedDetail.DeliveryAddress);
            Assert.Null(savedDetail.Claim);
            Assert.Equal("RestaurantReadyForDelivery", savedDetail.Status);
            var savedLine = Assert.Single(savedDetail.Lines);
            Assert.Equal(originalMain.OrderItemId, savedLine.OrderItemId);
            Assert.Equal(0.875m, savedLine.Quantity);
            Assert.Equal(-0.250m, Assert.IsType<decimal>(await balance.ExecuteScalarAsync()));
            await using (var previousCommands = new SqlCommand("""
                SELECT COUNT(*) FROM sales.RestaurantCommandLines commandLine
                WHERE commandLine.OrderId=@OrderId AND commandLine.OrderItemId IN(@Main,@Extra);
                """, connection))
            {
                previousCommands.Parameters.AddWithValue("@OrderId", nextReceipt.OrderId);
                previousCommands.Parameters.AddWithValue("@Main", originalMain.OrderItemId);
                previousCommands.Parameters.AddWithValue("@Extra", storedExtra.OrderItemId);
                Assert.Equal(2, (int)(await previousCommands.ExecuteScalarAsync())!);
            }
            using (var clear = new HttpRequestMessage(HttpMethod.Post,
                $"/api/commerce/v1/pos/drafts/{editable.DraftId:D}/complete-order")
                { Content = JsonContent.Create(new CompleteOnlineSalesOrderDraftRequest(nextReceipt.OrderId, editable.Version)) })
            {
                clear.Headers.Add("Idempotency-Key", $"complete-resave-menu-{nextReceipt.OrderId:N}");
                using var cleared = await staff.SendAsync(clear);
                Assert.True(cleared.IsSuccessStatusCode, await cleared.Content.ReadAsStringAsync());
                var nextDraft = (await cleared.Content.ReadFromJsonAsync<OnlineSalesDraft>())!;
                Assert.NotEqual(editable.DraftId, nextDraft.DraftId);
                Assert.Null(nextDraft.SourceOrderId);
                Assert.Empty(nextDraft.Lines);
            }
            for (var attempt=0;attempt<2;attempt++)
            {
                using var cancel=new HttpRequestMessage(HttpMethod.Post,$"{nextOrderPath}/cancel")
                { Content=JsonContent.Create(new {reason="El cliente canceló el pedido"}) };
                cancel.Headers.Add("Idempotency-Key",$"cancel-menu-{nextReceipt.OrderId:N}");
                using var response=await staff.SendAsync(cancel);
                Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
            }
            Assert.Equal(-0.250m, Assert.IsType<decimal>(await balance.ExecuteScalarAsync()));
            Assert.Null(await ListActiveAsync(nextReceipt.OrderNumber));
            using var supervisor = fixture.CreateAdminClient("restaurant.cancellations.approve");
            foreach (var pendingCard in new[] { firstCard, extrasCard })
            {
                var pendingBoard = (await kitchen.GetFromJsonAsync<RestaurantCommandBoardPage>(
                    $"/api/commerce/v1/restaurant/command-cards?stationId={pendingCard.StationId:D}"))!;
                var requested = Assert.Single(Assert.Single(pendingBoard.Items, item => item.CardId == pendingCard.CardId).Lines);
                Assert.Equal("Requested", requested.CancellationStatus);
                var cancellation = $"/api/commerce/v1/restaurant/cancellations/{requested.CancellationId:D}";
                using var rejected = await supervisor.PutAsJsonAsync($"{cancellation}/resolution",
                    new ResolveRestaurantCancellation(false, requested.CancellationRowVersion!));
                Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
                using var confirmed = await kitchen.PutAsJsonAsync($"{cancellation}/confirmation",
                    new ConfirmRestaurantCancellation("NotPrepared", requested.CancellationRowVersion!));
                Assert.True(confirmed.IsSuccessStatusCode, await confirmed.Content.ReadAsStringAsync());
                var confirmation = (await confirmed.Content.ReadFromJsonAsync<RestaurantCancellation>())!;
                Assert.Equal(nextReceipt.OrderId, confirmation.OrderId);
                Assert.Equal(requested.AdditionId, confirmation.OrderItemId);
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    using var approved = await supervisor.PutAsJsonAsync($"{cancellation}/resolution",
                        new ResolveRestaurantCancellation(true, confirmation.RowVersion));
                    Assert.True(approved.IsSuccessStatusCode, await approved.Content.ReadAsStringAsync());
                    Assert.Equal("Approved", (await approved.Content.ReadFromJsonAsync<RestaurantCancellation>())!.Status);
                }
            }
            Assert.Equal(0.625m, Assert.IsType<decimal>(await balance.ExecuteScalarAsync()));
            var cancelled=(await kitchen.GetFromJsonAsync<RestaurantCommandBoardPage>($"{commandPath}&state=Cancelled"))!;
            Assert.Single(cancelled.Items,item=>item.TableCode==nextReceipt.OrderNumber);
            await VerifyCompositionCancellationsAsync();

            async Task VerifyCompositionCancellationsAsync()
            {
                var scenarios = new[]
                {
                    (Product: Guid.NewGuid(), Component: Guid.NewGuid(), OwnStock: true, Combo: false),
                    (Product: Guid.NewGuid(), Component: Guid.NewGuid(), OwnStock: false, Combo: false),
                    (Product: Guid.NewGuid(), Component: Guid.NewGuid(), OwnStock: false, Combo: true)
                };
                var directProduct = Guid.NewGuid();
                await SeedRecipeAsync(directProduct, Guid.NewGuid(), isCombo: false, ownStock: true);
                await using (var category = new SqlCommand("UPDATE dbo.Products SET ProductCategoryId=@CategoryId WHERE ProductId=@ProductId;", connection))
                {
                    category.Parameters.AddWithValue("@CategoryId", configCategoryId);
                    category.Parameters.AddWithValue("@ProductId", directProduct);
                    await category.ExecuteNonQueryAsync();
                }
                var visualStation = Guid.NewGuid();
                using (var created = await admin.PostAsJsonAsync("/api/commerce/v1/restaurant/stations",
                    new CreateRestaurantStationRequest(visualStation, fixture.BusinessId,
                        $"K-{visualStation:N}"[..12], "Recetas", 2, "Preparation", 15)))
                    created.EnsureSuccessStatusCode();
                foreach (var item in scenarios)
                {
                    await SeedRecipeAsync(item.Product, item.Component, item.Combo, item.OwnStock);
                    await using var product = new SqlCommand("""
                        UPDATE dbo.Products SET AllowsFractionalSale=1,ProductCategoryId=@CategoryId WHERE ProductId=@ProductId;
                        """, connection);
                    product.Parameters.AddWithValue("@CategoryId", configCategoryId);
                    product.Parameters.AddWithValue("@ProductId", item.Product);
                    await product.ExecuteNonQueryAsync();
                    using var route = await admin.PutAsJsonAsync($"/api/commerce/v1/restaurant/product-routes/{item.Product:D}",
                        new SetRestaurantProductRouteRequest(fixture.BusinessId, visualStation, null, null));
                    route.EnsureSuccessStatusCode();
                }
                var currentMenu = (await admin.GetFromJsonAsync<RestaurantDigitalMenuConfiguration>(configurationPath))!;
                using var publish = await admin.PutAsJsonAsync(configurationPath, new SaveRestaurantDigitalMenuRequest(
                    currentMenu.Title, currentMenu.Introduction, true, currentMenu.RowVersion,
                    scenarios.Select(item => new RestaurantDigitalMenuSelectedProductInput(item.Product, null))
                        .Append(new(directProduct, null)).ToArray(), AcceptPickupOrders: true));
                Assert.True(publish.IsSuccessStatusCode, await publish.Content.ReadAsStringAsync());

                foreach (var item in scenarios)
                {
                    const decimal quantity = 1.375m;
                    var request = new PublicRestaurantQuoteRequest(RestaurantOrderMode.Pickup, [new(item.Product, quantity, null)]);
                    var mixed = !item.OwnStock && !item.Combo;
                    if (mixed) request = request with { Lines = [.. request.Lines, new(directProduct, 1m, null)] };
                    using var quoted = await visitor.PostAsJsonAsync($"{path}/quote", request);
                    Assert.True(quoted.IsSuccessStatusCode, await quoted.Content.ReadAsStringAsync());
                    var currentQuote = (await quoted.Content.ReadFromJsonAsync<PublicRestaurantQuote>())!;
                    using var captured = await visitor.PostAsJsonAsync(path, new PublicRestaurantOrderRequest(request.Mode, request.Lines,
                        Guid.NewGuid(), currentQuote.Version, "Cliente receta", "3005551941", null));
                    Assert.True(captured.IsSuccessStatusCode, await captured.Content.ReadAsStringAsync());
                    var scenarioOrder = (await captured.Content.ReadFromJsonAsync<PublicRestaurantOrderReceipt>())!;
                    var detailPath = $"/api/commerce/v1/orders/{scenarioOrder.OrderId:D}";
                    var detail = (await staff.GetFromJsonAsync<OrderDetail>(detailPath))!;
                    using var accepted = await staff.PostAsJsonAsync($"{detailPath}/accept-restaurant",
                        new AcceptRestaurantOrderRequest(detail.AcceptanceVersion!));
                    Assert.True(accepted.IsSuccessStatusCode, await accepted.Content.ReadAsStringAsync());
                    var main = Assert.Single(detail.Lines, line => line.ProductId == item.Product);
                    Assert.Equal(quantity,
                        Assert.Single((await accepted.Content.ReadFromJsonAsync<RestaurantOrderAcceptance>())!.Reservations,
                            reservation => reservation.OrderItemId == main.OrderItemId).ReservedQuantity);
                    Assert.Equal(item.OwnStock ? (8.625m, 1.375m) : (0m, 0m), await StockAsync(item.Product));
                    Assert.Equal(item.OwnStock ? (100m, 0m) : (97.25m, 2.75m), await StockAsync(item.Component));
                    if (mixed) Assert.Equal((9m, 1m), await StockAsync(directProduct));

                    if (item.Combo)
                    {
                        await using (var changedRecipe = new SqlCommand("""
                            DECLARE @NewVersion uniqueidentifier=NEWID();
                            INSERT catalog.ProductCompositionVersions(ProductRecipeVersionId,TenantId,ProductId,Version,
                                IsEnabled,PublishedAt,PublishedByUserId,CompositionKind)
                            SELECT @NewVersion,TenantId,ProductId,2,1,SYSDATETIMEOFFSET(),PublishedByUserId,CompositionKind
                            FROM catalog.ProductCompositionVersions WHERE ProductId=@ProductId AND Version=1;
                            INSERT catalog.ProductCompositionComponents(ProductRecipeVersionId,LineNumber,TenantId,
                                IngredientProductId,QuantityPerUnit,BaseUnitCodeSnapshot)
                            SELECT @NewVersion,1,TenantId,IngredientProductId,3,BaseUnitCodeSnapshot
                            FROM catalog.ProductCompositionComponents WHERE IngredientProductId=@Component;
                            """, connection))
                        {
                            changedRecipe.Parameters.AddWithValue("@ProductId", item.Product);
                            changedRecipe.Parameters.AddWithValue("@Component", item.Component);
                            await changedRecipe.ExecuteNonQueryAsync();
                        }
                        using var batchClient = fixture.CreateAdminClient("orders.read", "orders.invoice", "orders.recover", "sales.create");
                        using var batch = new HttpRequestMessage(HttpMethod.Post, "/api/commerce/v1/orders/invoice")
                        {
                            Content = JsonContent.Create(new InvoiceOrdersRequest(sessionId, fixture.WarehouseId, fixture.UserId,
                                [scenarioOrder.OrderId], "Cash", null, DocumentType: PosSaleDocumentTypes.Receipt))
                        };
                        batch.Headers.Add("Idempotency-Key", $"invoice-recipe-{scenarioOrder.OrderId:N}");
                        using var invoiced = await batchClient.SendAsync(batch);
                        Assert.True(invoiced.IsSuccessStatusCode, await invoiced.Content.ReadAsStringAsync());
                        var batchResult = Assert.Single((await invoiced.Content.ReadFromJsonAsync<InvoiceOrdersResponse>())!.Results);
                        Assert.True(batchResult.DocumentId.HasValue, batchResult.Error);
                        await WaitForProcessedAsync(batchResult.DocumentId!.Value);
                        Assert.Equal((97.25m, 0m), await StockAsync(item.Component));
                        await using var ledger = new SqlCommand("""
                            SELECT orders.ReleaseTransferId,movement.WarehouseId,orders.OrdersWarehouseId,movement.MovementType
                            FROM dbo.Orders orders
                            JOIN dbo.InventoryMovements movement ON movement.BusinessId=orders.BusinessId
                             AND movement.DocumentId=@DocumentId
                            WHERE orders.OrderId=@OrderId AND movement.ProductId=@Component;
                            """, connection);
                        ledger.Parameters.AddWithValue("@DocumentId", batchResult.DocumentId.Value);
                        ledger.Parameters.AddWithValue("@OrderId", scenarioOrder.OrderId);
                        ledger.Parameters.AddWithValue("@Component", item.Component);
                        await using var movements = await ledger.ExecuteReaderAsync();
                        Assert.True(await movements.ReadAsync());
                        Assert.True(movements.IsDBNull(0));
                        Assert.Equal(movements.GetGuid(2), movements.GetGuid(1));
                        Assert.Equal("Sale", movements.GetString(3));
                        Assert.False(await movements.ReadAsync());
                        continue;
                    }

                    using var cancellation = new HttpRequestMessage(HttpMethod.Post, $"{detailPath}/cancel")
                    { Content = JsonContent.Create(new { reason = "Anulación de prueba de receta" }) };
                    cancellation.Headers.Add("Idempotency-Key", $"cancel-recipe-{scenarioOrder.OrderId:N}");
                    using var cancelled = await staff.SendAsync(cancellation);
                    Assert.True(cancelled.IsSuccessStatusCode, await cancelled.Content.ReadAsStringAsync());
                    Assert.Equal(item.OwnStock ? (100m, 0m) : (97.25m, 2.75m), await StockAsync(item.Component));
                    if (mixed) Assert.Equal((10m, 0m), await StockAsync(directProduct));
                    var board = (await kitchen.GetFromJsonAsync<RestaurantCommandBoardPage>(
                        $"/api/commerce/v1/restaurant/command-cards?stationId={visualStation:D}"))!;
                    var correction = Assert.Single(Assert.Single(board.Items, row => row.TableCode == scenarioOrder.OrderNumber).Lines);
                    Assert.Equal("Requested", correction.CancellationStatus);
                    var correctionPath = $"/api/commerce/v1/restaurant/cancellations/{correction.CancellationId:D}";
                    var expected = Assert.Single((await kitchen.GetFromJsonAsync<RestaurantCancellationComponentOption[]>($"{correctionPath}/components"))!);
                    Assert.Equal(item.OwnStock ? item.Product : item.Component, expected.ProductId);
                    Assert.Equal(item.OwnStock ? 1.375m : 2.75m, expected.ExpectedQuantity);
                    var preparation = item.OwnStock ? "Prepared" : "Partial";
                    using var confirmed = await kitchen.PutAsJsonAsync($"{correctionPath}/confirmation",
                        new ConfirmRestaurantCancellation(preparation, correction.CancellationRowVersion!,
                            preparation == "Partial" ? [new(item.Component, 0.375m)] : null));
                    Assert.True(confirmed.IsSuccessStatusCode, await confirmed.Content.ReadAsStringAsync());
                    var confirmation = (await confirmed.Content.ReadFromJsonAsync<RestaurantCancellation>())!;
                    using var forbidden = await kitchen.PutAsJsonAsync($"{correctionPath}/resolution", new ResolveRestaurantCancellation(true, confirmation.RowVersion));
                    Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
                    using var approved = await supervisor.PutAsJsonAsync($"{correctionPath}/resolution", new ResolveRestaurantCancellation(true, confirmation.RowVersion));
                    Assert.True(approved.IsSuccessStatusCode, await approved.Content.ReadAsStringAsync());
                    Assert.Equal(item.OwnStock ? (8.625m, 0m) : (0m, 0m), await StockAsync(item.Product));
                    var expectedOrigin = item.OwnStock ? 100m : 99.625m;
                    Assert.Equal((expectedOrigin, 0m), await StockAsync(item.Component));
                }

                async Task<(decimal Source, decimal Reserved)> StockAsync(Guid productId)
                {
                    await using var stock = new SqlCommand("""
                        SELECT COALESCE(SUM(CASE WHEN warehouse.WarehouseId=@Source THEN balance.QuantityOnHand ELSE 0 END),0),
                               COALESCE(SUM(CASE WHEN warehouse.Code=N'PED' THEN balance.QuantityOnHand ELSE 0 END),0)
                        FROM dbo.InventoryBalances balance
                        JOIN dbo.Warehouses warehouse ON warehouse.WarehouseId=balance.WarehouseId AND warehouse.BusinessId=balance.BusinessId
                        WHERE balance.ProductId=@ProductId AND balance.BusinessId=@BusinessId;
                        """, connection);
                    stock.Parameters.AddWithValue("@ProductId", productId);
                    stock.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
                    stock.Parameters.AddWithValue("@Source", fixture.WarehouseId);
                    await using var amounts = await stock.ExecuteReaderAsync();
                    Assert.True(await amounts.ReadAsync());
                    return (amounts.GetDecimal(0), amounts.GetDecimal(1));
                }
            }

            async Task<OrderListItem?> ListActiveAsync(string number,
                string statuses = "Available,PendingRestaurantAcceptance,InReview,RestaurantPreparing,RestaurantReadyForDelivery")
            {
                var active = (await staff.GetFromJsonAsync<OrderPage>(
                    $"/api/commerce/v1/orders?orderNumber={number}&statuses={Uri.EscapeDataString(statuses)}&page=1&pageSize=20"))!;
                return active.Items.SingleOrDefault();
            }

            async Task VerifyConcurrentPublicCapturesAsync()
            {
                var submissions = Enumerable.Range(0, 20).Select(_ => draft with
                {
                    Lines = twoExtras, QuoteVersion = secondQuote.Version, IdempotencyKey = Guid.NewGuid()
                }).ToArray();
                try
                {
                    var sqlFailures = new System.Collections.Concurrent.ConcurrentQueue<string>();
                    using var observe = new InventoryBalanceProcessingTests.CommandCounter(connection.Database,
                        onCommandError: (failed, error) => sqlFailures.Enqueue(error is SqlException sqlError
                            ? $"SQL {sqlError.Number} en {failed.CommandType}: {sqlError.Message}" : error.Message));
                    var started = Stopwatch.GetTimestamp();
                    var capturedOrders = await Task.WhenAll(submissions.Append(submissions[0]).Select(async submission =>
                    {
                        using var response = await visitor.PostAsJsonAsync(path, submission);
                        Assert.True(response.IsSuccessStatusCode, $"{await response.Content.ReadAsStringAsync()}\n{string.Join("\n", sqlFailures)}");
                        return (await response.Content.ReadFromJsonAsync<PublicRestaurantOrderReceipt>())!;
                    }));
                    Assert.Equal(capturedOrders[0], capturedOrders[^1]);
                    Assert.All(capturedOrders, order => Assert.StartsWith(nextReceipt.OrderNumber[..^8], order.OrderNumber));
                    Assert.Equal(Enumerable.Range(int.Parse(nextReceipt.OrderNumber[^8..]) + 1, 20),
                        capturedOrders[..^1].Select(order => int.Parse(order.OrderNumber[^8..])).Order());
                    output.WriteLine("Veinte pedidos del enlace y un reintento: {0:F0} ms.",
                        Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                }
                finally
                {
                    await using var cleanup = new SqlCommand("""
                        DECLARE @Orders TABLE(OrderId uniqueidentifier PRIMARY KEY);
                        INSERT @Orders SELECT orders.OrderId FROM dbo.Orders orders
                        JOIN OPENJSON(@Keys) keys ON keys.value=orders.IdempotencyKey
                        WHERE orders.BusinessId=@BusinessId AND orders.Source=3;
                        DELETE item FROM dbo.OrderItems item JOIN @Orders captured ON captured.OrderId=item.OrderId;
                        DELETE orders FROM dbo.Orders orders JOIN @Orders captured ON captured.OrderId=orders.OrderId;
                        """, connection);
                    cleanup.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
                    cleanup.Parameters.AddWithValue("@Keys", JsonSerializer.Serialize(
                        submissions.Select(submission => $"restaurant-menu:{submission.IdempotencyKey:N}")));
                    await cleanup.ExecuteNonQueryAsync();
                }
            }

            async Task<OnlineSalesDraft> OpenDraftAsync()
            {
                using var opened=await staff.PostAsJsonAsync("/api/commerce/v1/pos/drafts/active",
                    new OpenOnlineSalesDraftRequest(new(fixture.BusinessId,fixture.WarehouseId,sessionId)));
                Assert.True(opened.IsSuccessStatusCode,await opened.Content.ReadAsStringAsync());
                return (await opened.Content.ReadFromJsonAsync<OnlineSalesDraft>())!;
            }

            async Task<HttpResponseMessage> RecoverAsync(Guid orderId,OnlineSalesDraft activeDraft)
            {
                using var recoverRequest = new HttpRequestMessage(HttpMethod.Post,$"/api/commerce/v1/orders/{orderId:D}/recover")
                { Content=JsonContent.Create(new RecoverOrderIntoSaleRequest(sessionId,fixture.UserId,activeDraft.DraftId,activeDraft.Version)) };
                recoverRequest.Headers.Add("Idempotency-Key",$"recover-menu-{Guid.NewGuid():N}");
                return await staff.SendAsync(recoverRequest);
            }

            async Task MarkReadyAsync(RestaurantCommandCardView current)
            {
                var statePath = $"/api/commerce/v1/restaurant/command-cards/{current.CardId:D}/state";
                using var started = await kitchen.PutAsJsonAsync(statePath,
                    new ChangeRestaurantCommandStateRequest("Preparing", current.RowVersion));
                Assert.True(started.IsSuccessStatusCode, await started.Content.ReadAsStringAsync());
                var page = (await kitchen.GetFromJsonAsync<RestaurantCommandBoardPage>(
                    $"/api/commerce/v1/restaurant/command-cards?stationId={current.StationId:D}"))!;
                var inPreparation = Assert.Single(page.Items, item => item.CardId == current.CardId);
                using var marked = await kitchen.PutAsJsonAsync(statePath,
                    new ChangeRestaurantCommandStateRequest("Ready", inPreparation.RowVersion));
                Assert.True(marked.IsSuccessStatusCode, await marked.Content.ReadAsStringAsync());
            }
        }
        finally
        {
            await using var restore = new SqlCommand("""
                UPDATE dbo.Businesses SET OrderSalesWarehouseId=@WarehouseId,RestaurantOrdersWhatsAppNumber=@Number
                WHERE BusinessId=@BusinessId;
                UPDATE dbo.Warehouses SET AllowNegativeStockSales=@PreviousNegative WHERE WarehouseId=@SellingWarehouseId;
                """, connection);
            restore.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            restore.Parameters.Add("@WarehouseId", System.Data.SqlDbType.UniqueIdentifier).Value = previousWarehouse;
            restore.Parameters.Add("@Number", System.Data.SqlDbType.VarChar, 16).Value = previousNumber;
            restore.Parameters.AddWithValue("@PreviousNegative", previousNegative);
            restore.Parameters.AddWithValue("@SellingWarehouseId", fixture.WarehouseId);
            await restore.ExecuteNonQueryAsync();
        }
    }

    private async Task SeedMenuProductAsync(Guid categoryId, Guid productId,
        Guid excludedProductId, string productImage)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            DECLARE @TaxProfileId uniqueidentifier=NEWID();
            INSERT dbo.TaxProfiles(TaxProfileId,TenantId,Code,Name,Rate,
                IsActive,CreatedAt)
            VALUES(@TaxProfileId,@TenantId,@TaxCode,N'IVA menú',19,1,
                SYSUTCDATETIME());
            INSERT dbo.ProductCategories(ProductCategoryId,TenantId,Name,
                DisplayOrder,IsActive,IsBrowsable)
            VALUES(@CategoryId,@TenantId,N'Especiales',1,1,1);
            INSERT dbo.Products(ProductId,TenantId,ProductCode,BaseUnitCode,
                TaxProfileId,ProductCategoryId,Name,Description,Currency,
                ManageStock,IsIngredient,IsActive,CreatedAt)
            VALUES(@ProductId,@TenantId,@ProductCode,N'EA',@TaxProfileId,
                @CategoryId,N'Plato del día',N'Preparado al momento',N'COP',
                0,0,1,SYSUTCDATETIME());
            INSERT dbo.ProductPrices(ProductPriceId,BusinessId,ProductId,
                Amount,PreparedAmount,CurrencyCode,ValidFrom,IsActive,CreatedAt)
            VALUES(NEWID(),@BusinessId,@ProductId,20000,20000,N'COP',
                DATEADD(day,-1,SYSDATETIMEOFFSET()),1,SYSDATETIMEOFFSET());
            INSERT dbo.ProductImages(TenantId,ProductId,MediaUrl,IsPrimary)
            VALUES(@TenantId,@ProductId,@ProductImage,1);
            INSERT dbo.Products(ProductId,TenantId,ProductCode,BaseUnitCode,
                TaxProfileId,ProductCategoryId,Name,Description,Currency,
                ManageStock,IsIngredient,IsActive,CreatedAt)
            VALUES(@ExcludedProductId,@TenantId,@ExcludedCode,N'EA',@TaxProfileId,
                @CategoryId,N'Plato privado',N'No publicar',N'COP',
                0,0,1,SYSUTCDATETIME());
            INSERT dbo.ProductPrices(ProductPriceId,BusinessId,ProductId,
                Amount,PreparedAmount,CurrencyCode,ValidFrom,IsActive,CreatedAt)
            VALUES(NEWID(),@BusinessId,@ExcludedProductId,22000,22000,N'COP',
                DATEADD(day,-1,SYSDATETIMEOFFSET()),1,SYSDATETIMEOFFSET());
            """, connection);
        command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        command.Parameters.AddWithValue("@CategoryId", categoryId);
        command.Parameters.AddWithValue("@ProductId", productId);
        command.Parameters.AddWithValue("@ProductImage", productImage);
        command.Parameters.AddWithValue("@ExcludedProductId", excludedProductId);
        command.Parameters.AddWithValue("@TaxCode", $"IVA-{productId:N}"[..32]);
        command.Parameters.AddWithValue("@ProductCode", $"MENU-{productId:N}"[..32]);
        command.Parameters.AddWithValue("@ExcludedCode", $"MENU-{excludedProductId:N}"[..32]);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<bool> AccountingReadyAsync()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT Status FROM dbo.AccountingTenantSettings
            WHERE TenantId=@TenantId;
            """, connection);
        command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        return await command.ExecuteScalarAsync() as string == "Ready";
    }

    private async Task WaitForProcessedAsync(Guid documentId)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            await using var connection = new SqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand("""
                SELECT ProcessingStatus FROM dbo.SalesDocuments
                WHERE DocumentId=@DocumentId;
                """, connection);
            command.Parameters.AddWithValue("@DocumentId", documentId);
            var status = (string?)await command.ExecuteScalarAsync();
            if (status == "Completed") return;
            if (status == "Blocked")
                throw new InvalidOperationException("La venta con receta fue rechazada al procesar.");
            await Task.Delay(100);
        }
        await using var diagnostic = new SqlConnection(fixture.ConnectionString);
        await diagnostic.OpenAsync();
        await using var issue = new SqlCommand("""
            SELECT TOP(1) CONCAT(DocumentType,N' / ',Status,N' / ',COALESCE(LastError,N'sin error'))
            FROM dbo.DocumentProcessingJobs WHERE Status<>N'Completed' ORDER BY ProcessingSequence;
            """, diagnostic);
        throw new TimeoutException("La venta con receta no terminó de procesar. Primera operación pendiente: " +
            await issue.ExecuteScalarAsync());
    }

    private async Task WaitForReturnProcessedAsync(Guid returnId)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            await using var connection = new SqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand(
                "SELECT Status FROM dbo.SalesReturns WHERE ReturnId=@ReturnId;",
                connection);
            command.Parameters.AddWithValue("@ReturnId", returnId);
            if (await command.ExecuteScalarAsync() as string == "Processed") return;
            await Task.Delay(100);
        }
        throw new TimeoutException("La devolución gastronómica no terminó de procesar.");
    }

    private static Task<HttpResponseMessage> CompleteAsync(HttpClient client,
        Guid accountId, CompleteRestaurantAccountRequest request,
        string key)
    {
        var message = new HttpRequestMessage(HttpMethod.Post,
            $"/api/commerce/v1/restaurant/accounts/{accountId:D}/complete")
        {
            Content = JsonContent.Create(request)
        };
        message.Headers.Add("Idempotency-Key", key);
        return client.SendAsync(message);
    }

    private static Task<HttpResponseMessage> CaptureAsync(HttpClient client,
        Guid accountId, CaptureRestaurantCollectionRequest request, string key)
    {
        var message = new HttpRequestMessage(HttpMethod.Post,
            $"/api/commerce/v1/restaurant/accounts/{accountId:D}/collections")
        { Content = JsonContent.Create(request) };
        message.Headers.Add("Idempotency-Key", key);
        return client.SendAsync(message);
    }

    private async Task RegisterWaiterAndModeAsync(Guid waiterId, Guid partyId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            UPDATE dbo.Businesses SET RestaurantRequireWaiterCredential=0,PointOfSaleMode=N'RestaurantBar'
            WHERE BusinessId=@BusinessId AND TenantId=@TenantId;
            EXEC dbo.AccountingDefaultsProvision @TenantId=@TenantId,
                @BusinessId=@BusinessId,@Now=@Now;
            INSERT dbo.Parties(PartyId,TenantId,PartyType,DisplayName,
                FirstName,LastName,CompletionStatus,IsActive,CreatedAt)
            VALUES(@PartyId,@TenantId,N'NaturalPerson',N'Mesero factura',
                   N'Mesero',N'Factura',N'Incomplete',1,SYSDATETIMEOFFSET());
            INSERT parties.Waiters(WaiterId,TenantId,PartyId,Code,IsActive,CreatedAt)
            VALUES(NEWID(),@TenantId,@PartyId,@Code,1,SYSDATETIMEOFFSET());
            UPDATE dbo.AppUsers SET PartyId=@PartyId
            WHERE UserId=@WaiterId AND TenantId=@TenantId;
            DELETE FROM sales.RestaurantProductRoutes
            WHERE BusinessId=@BusinessId AND TenantId=@TenantId
              AND ProductId=@ProductId;
            """, connection);
        command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        command.Parameters.AddWithValue("@WaiterId", waiterId);
        command.Parameters.AddWithValue("@PartyId", partyId);
        command.Parameters.AddWithValue("@Code", $"W-{partyId:N}"[..12]);
        command.Parameters.AddWithValue("@ProductId", fixture.ProductId);
        command.Parameters.AddWithValue("@Now", DateTimeOffset.UtcNow);
        await command.ExecuteNonQueryAsync();
    }

    private async Task SetProductStockModeAsync(bool manageStock)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            UPDATE dbo.Products SET ManageStock=@ManageStock
            WHERE TenantId=@TenantId AND ProductId=@ProductId;
            """, connection);
        command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        command.Parameters.AddWithValue("@ProductId", fixture.ProductId);
        command.Parameters.AddWithValue("@ManageStock", manageStock);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private async Task AssertPaymentCutoverAsync(Guid accountId, bool blocked)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        Assert.StartsWith("AuralyServerSlice_", connection.Database);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        try
        {
            // Other scenarios deliberately leave open legacy tables in this
            // shared fixture. Isolate this global preflight without changing
            // their durable evidence: this setup is always rolled back.
            await using (var isolate = new SqlCommand(
                "UPDATE sales.RestaurantAccountCollections SET PaymentsJson=N'[]' WHERE AccountId<>@Account;",connection,transaction))
            {
                isolate.Parameters.AddWithValue("@Account",accountId);
                await isolate.ExecuteNonQueryAsync();
            }
            if (blocked)
            {
                var error = await Assert.ThrowsAsync<SqlException>(() => fixture.ApplyMigrationAsync(
                    "20261116_PreflightRestaurantNativePayments.sql",connection,transaction));
                Assert.Equal(51982,error.Number);
            }
            else await fixture.ApplyMigrationAsync("20261116_PreflightRestaurantNativePayments.sql",connection,transaction);
        }
        finally { await transaction.RollbackAsync(); }
    }

    private async Task RestoreModeAsync()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            UPDATE dbo.Businesses SET PointOfSaleMode=N'DirectSale'
            WHERE BusinessId=@BusinessId AND TenantId=@TenantId;
            """, connection);
        command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        await command.ExecuteNonQueryAsync();
    }
}
