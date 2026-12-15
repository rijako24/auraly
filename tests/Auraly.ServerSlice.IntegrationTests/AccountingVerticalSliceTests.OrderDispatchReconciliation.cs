using System.Net;
using System.Net.Http.Json;
using Auraly.Api;
using Auraly.Application.Dispatching;
using Auraly.Application.WorkSessions;
using Auraly.Commerce.Accounting.Contracts;
using Auraly.Commerce.Accounting.Infrastructure;
using Auraly.Contracts.Authorization;
using Auraly.Contracts.Catalog;
using Auraly.Contracts.Dispatching;
using Auraly.Contracts.Expenses;
using Auraly.Contracts.Purchasing;
using Auraly.Commerce.Taxation.Contracts;
using Auraly.Contracts.Orders;
using Auraly.Contracts.Sales;
using Auraly.Contracts.WorkSessions;
using Auraly.Infrastructure.Dispatching;
using Auraly.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Auraly.ServerSlice.IntegrationTests;

public sealed partial class AccountingVerticalSliceTests
{
    [Theory]
    [InlineData("Cash", "Transfer", true)]
    [InlineData("Cash", "Transfer", false, false, true)]
    [InlineData("Cash", "Transfer", false, false, true, true)]
    [InlineData("Cash", "Transfer", false, false, false, false, true)]
    [InlineData("DebitCard", "CreditCard", false)]
    [InlineData("CreditCard", "Cash", false)]
    [InlineData("Transfer", "DebitCard", false)]
    [InlineData("Transfer", "Cash", false, true)]
    public async Task Order_invoiced_as_home_delivery_credit_changes_money_and_reporting_only_after_dispatch_reconciliation(
        string driverMethod, string finalMethod, bool useQueue, bool partialReturn = false, bool correctedFromInvoices = false,
        bool capturedBeforeCorrection = false, bool fullRoute = false)
    {
        const decimal invoiceTotal = 10000m;
        var returnTotal = partialReturn ? 2000m : 0m;
        var collected = invoiceTotal - returnTotal;
        using var admin = fixture.CreateAdminClient(AccountingPermissionCodes.Read, AccountingPermissionCodes.Configure,
            AccountingPermissionCodes.Activate, CatalogPermissionCodes.Read, CatalogPermissionCodes.Update,
            DispatchPermissionCodes.Create, DispatchPermissionCodes.Read,
            DispatchPermissionCodes.Release, DispatchPermissionCodes.Settle,
            CommercePermissionCodes.SalesCorrectPaymentMethods, ExpensePermissionCodes.Read, ExpensePermissionCodes.Create,
            ExpensePermissionCodes.Configure, TaxationPermissionCodes.ManageWithholdingRules);
        using (var defaults = await admin.PutAsync("/api/commerce/v1/accounting/defaults", null)) defaults.EnsureSuccessStatusCode();
        using (var active = await admin.PostAsJsonAsync("/api/commerce/v1/accounting/activate", new ActivateAccountingRequest(new(2026, 1, 1), "COP", "ZeroDeclared"))) active.EnsureSuccessStatusCode();
        var creditAccount = await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(fixture, admin,
            "1397", "Asset", "Receivable", "Debit");
        var types = (await admin.GetFromJsonAsync<ReferenceOption[]>("/api/commerce/v1/reference-options/payment-method"))!;
        var definition = new SavePaymentMethodRequest(Guid.NewGuid(), $"DOM-{Guid.NewGuid():N}", "Cartera domicilio",
            types.Single(item => item.Code == "Credit").Id, creditAccount.AccountId, true, false, false, false, true, 10);
        using var saved = await admin.PutAsJsonAsync($"/api/commerce/v1/payment-methods/{definition.PaymentMethodId}", definition);
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        var creditForm = (await saved.Content.ReadFromJsonAsync<PaymentMethodSaveResult>())!.Method;
        var initialForm = await CreateClosureFormAsync(admin, driverMethod);
        var finalForm = await CreateClosureFormAsync(admin, finalMethod);
        var franchise = (await admin.GetFromJsonAsync<ReferenceOption[]>("/api/commerce/v1/reference-options/card-franchise"))!.First().Code;
        var (customer, site) = await CreateCustomerAsync();
        var cashierId = fullRoute ? await fixture.CreateWorkSessionUserAsync("dispatch-orders") : Guid.NewGuid();
        var billingSession = Guid.NewGuid();
        var firstOrder = Guid.NewGuid(); var secondOrder = Guid.NewGuid();
        if (!fullRoute) await fixture.SeedConfirmedOrdersForInvoiceAsync(cashierId, billingSession, firstOrder, secondOrder);
        using var cashier = fixture.CreateUserClient(cashierId, CommercePermissionCodes.SalesCreate,
            OrderPermissionCodes.Create, OrderPermissionCodes.Read, OrderPermissionCodes.Recover, OrderPermissionCodes.Invoice);
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            if (fullRoute)
            {
                await fixture.EnsureOrdersWarehouseAsync();
                var product = await CreateManagedProductWithInitialCostAsync(5000m);
                await using var stock = new SqlCommand("""
                    DECLARE @Tax uniqueidentifier=NEWID();
                    INSERT dbo.TaxProfiles(TaxProfileId,TenantId,Code,Name,Rate,IsActive,CreatedAt)
                    VALUES(@Tax,@Tenant,@Code,N'Prueba despacho',0,1,SYSDATETIMEOFFSET());
                    UPDATE dbo.Products SET ProductCode=@Code,BaseUnitCode=N'EA',TaxProfileId=@Tax,AllowsFractionalSale=1
                    WHERE ProductId=@Product AND TenantId=@Tenant;
                    INSERT dbo.InventoryBalances(BusinessId,WarehouseId,ProductId,QuantityOnHand,AverageUnitCost,
                        InventoryValue,LastProcessingSequence,UpdatedAt)
                    VALUES(@Business,@Warehouse,@Product,10,5000,50000,0,SYSDATETIMEOFFSET());
                    """, connection);
                stock.Parameters.AddWithValue("@Tenant", fixture.TenantId);
                stock.Parameters.AddWithValue("@Code", $"D-{product:N}"[..18]);
                stock.Parameters.AddWithValue("@Business", fixture.BusinessId);
                stock.Parameters.AddWithValue("@Warehouse", fixture.WarehouseId);
                stock.Parameters.AddWithValue("@Product", product);
                await stock.ExecuteNonQueryAsync();
                billingSession = (await fixture.OpenWorkSessionAsync(cashier)).WorkSessionId;
                async Task<Guid> TakeOrderAsync(decimal quantity)
                {
                    var request = new SellerOrdersApi.CreateSellerOrderRequest(fixture.BusinessId, fixture.WarehouseId,
                        customer, site, null, null, false, "Entrega en ruta", Guid.NewGuid().ToString("N"),
                        [new(product, quantity, 10000m)], UseConfiguredOrderWarehouse:true);
                    using var response = await cashier.PostAsJsonAsync("/api/commerce/v1/seller-orders",request);
                    Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
                    var order = (await response.Content.ReadFromJsonAsync<SellerOrdersApi.SellerOrderResult>())!;
                    Assert.Equal("Confirmed",order.Status);
                    return order.OrderId;
                }
                firstOrder = await TakeOrderAsync(1);
                secondOrder = await TakeOrderAsync(2);
            }
            else
            {
                await using var bind = new SqlCommand("""
                UPDATE dbo.Orders SET CustomerId=@Customer,PartySiteId=@Site WHERE OrderId IN(@First,@Second) AND BusinessId=@Business;
                UPDATE dbo.WorkSessions SET CostCenterId=@Business WHERE WorkSessionId=@Session AND BusinessId=@Business;
                """, connection);
                bind.Parameters.AddWithValue("@Session", billingSession);
                bind.Parameters.AddWithValue("@Customer", customer); bind.Parameters.AddWithValue("@Site", site);
                bind.Parameters.AddWithValue("@First", firstOrder); bind.Parameters.AddWithValue("@Second", secondOrder);
                bind.Parameters.AddWithValue("@Business", fixture.BusinessId); Assert.Equal(3, await bind.ExecuteNonQueryAsync());
            }
            await fixture.EnsurePortfolioPaymentSeriesAsync(connection, "ReceivablePayment", "RCC");
        }
        var invoiceCommand = new InvoiceOrdersRequest(billingSession, fixture.WarehouseId, cashierId, [firstOrder, secondOrder],
            "Credit", null, DocumentType: PosSaleDocumentTypes.Receipt, PaymentMethodId: creditForm.PaymentMethodId,
            PaymentMethodVersion: creditForm.Version, PaymentFormCode: creditForm.Code, PaymentFormName: creditForm.Name, AccountId: creditForm.AccountId);
        var invoiceKey = Guid.NewGuid().ToString("N");
        using var invoiceMessage = new HttpRequestMessage(HttpMethod.Post, "/api/commerce/v1/orders/invoice") { Content = JsonContent.Create(invoiceCommand) };
        invoiceMessage.Headers.Add("Idempotency-Key", invoiceKey);
        using var invoiced = await cashier.SendAsync(invoiceMessage);
        Assert.True(invoiced.IsSuccessStatusCode, await invoiced.Content.ReadAsStringAsync());
        var batch = (await invoiced.Content.ReadFromJsonAsync<InvoiceOrdersResponse>())!;
        Assert.Equal(2, batch.CompletedCount); Assert.Equal(0, batch.FailedCount);
        var sale = Assert.Single(batch.Results, item => item.OrderId == firstOrder).DocumentId!.Value;
        var otherSale = Assert.Single(batch.Results, item => item.OrderId == secondOrder).DocumentId!.Value;
        await AssertBalancedAsync(sale); await AssertBalancedAsync(otherSale);
        Assert.Equal(invoiceTotal, await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Receivables WHERE SourceDocumentId=@Id", sale));
        Assert.Equal(creditForm.PaymentMethodId, await ScalarAsync<Guid>("SELECT CreditPaymentMethodId FROM dbo.SalesDocuments WHERE DocumentId=@Id", sale));
        using var scope = fixture.CreateScope();
        var reporting = scope.ServiceProvider.GetRequiredService<Auraly.Infrastructure.Persistence.SqlSalesReportingProcessor>();
        await reporting.ProcessAsync(sale, "SalesReceipt", fixture.BusinessId, 1, default);
        var before = await BeforeApprovalAsync();
        var originalSession = await ScalarAsync<string>("SELECT (SELECT * FROM dbo.WorkSessionMovements WHERE WorkSessionId=@Id ORDER BY WorkSessionMovementId FOR JSON PATH,INCLUDE_NULL_VALUES)", billingSession);
        var driverId = Guid.NewGuid(); var carrier = await fixture.SeedDispatchCarrierAsync(driverId);
        var dispatch = await PostAsync<DispatchMutationResult>("/api/commerce/v1/dispatches",
            new CreateDispatchRequest(fixture.BusinessId, new(2026, 11, 26), "Transportador asignado", "QA-123", carrier, null, fullRoute ? [sale,otherSale] : [sale]));
        Assert.Equal(DispatchStatuses.Prepared,dispatch.Status);
        var detail = (await admin.GetFromJsonAsync<DispatchDetail>($"/api/commerce/v1/dispatches/{dispatch.DispatchId}"))!;
        var documentBeforeCollection = Assert.Single(detail.Documents, item=>item.SourceDocumentId==sale);
        Assert.False(documentBeforeCollection.HasRecordedPayment);
        Assert.Equal(new[] { "Cartera domicilio" }, documentBeforeCollection.PaymentForms);
        dispatch = await PostAsync<DispatchMutationResult>($"/api/commerce/v1/dispatches/{dispatch.DispatchId}/release",
            new DispatchTransitionRequest(dispatch.RowVersion,Guid.NewGuid().ToString("N")));
        using var driver = fixture.CreateUserClient(driverId, DispatchPermissionCodes.ExecuteDeliveries);
        var execution = (await driver.GetFromJsonAsync<DispatchExecutionDetail>($"/api/commerce/v1/dispatches/{dispatch.DispatchId}/execution"))!;
        Assert.True(execution.IsAssignedDriver);
        using (var creatorExecution = await admin.GetAsync($"/api/commerce/v1/dispatches/{dispatch.DispatchId}/execution"))
            Assert.Equal(HttpStatusCode.NotFound, creatorExecution.StatusCode);
        var administrativeReview = (await admin.GetFromJsonAsync<DispatchExecutionDetail>(
            $"/api/commerce/v1/dispatches/{dispatch.DispatchId}/execution?review=true"))!;
        Assert.False(administrativeReview.IsAssignedDriver);
        if (fullRoute)
        {
            await VerifyTwoOrderRouteAsync(admin, driver, execution, sale, otherSale, initialForm, finalForm, franchise);
            return;
        }
        var source = Assert.Single(execution.Documents);
        DispatchDeliveryReturnInput[] returns = [];
        if (partialReturn)
        {
            var reason = (await driver.GetFromJsonAsync<DispatchReasonOption[]>(
                "/api/commerce/v1/dispatches/delivery-reasons?type=DeliveryReturn"))!.First();
            var soldLine = Assert.Single(source.Lines);
            returns = [new(soldLine.OriginalLineNumber, soldLine.Quantity / 5, "Sellable", reason.Code, reason.Name)];
        }
        var card = driverMethod is "DebitCard" or "CreditCard";
        var deliveryCommand = new RecordDispatchDeliveryRequest(source.DispatchSourceDocumentId, "Delivered", null, null, null, null,
            DateTimeOffset.UtcNow, Guid.NewGuid().ToString("N"), [new("CreditAdvance", driverMethod, invoiceTotal,
                driverMethod == "Transfer" ? "TRF-DRIVER" : null, null, initialForm.PaymentMethodId, initialForm.Version,
                card ? franchise : null, card ? "APR-DRIVER" : null),
                new("CreditDocument", null, 0, null, "https://qa.invalid/factura-firmada.png")], []);
        var registerUrl = $"/api/commerce/v1/dispatches/{dispatch.DispatchId}/delivery-results";
        using (var unauthorized = await driver.PutAsJsonAsync(registerUrl + "?review=true", deliveryCommand))
            Assert.Equal(HttpStatusCode.Forbidden, unauthorized.StatusCode);
        if (correctedFromInvoices)
        {
            if (capturedBeforeCorrection)
            {
                using var provisional = await driver.PutAsJsonAsync(registerUrl, deliveryCommand with { IdempotencyKey = Guid.NewGuid().ToString("N") });
                Assert.True(provisional.IsSuccessStatusCode, await provisional.Content.ReadAsStringAsync());
            }
            // The desk and driver both loaded the delivery before the cashier corrected the receipt in Facturas.
            var identity = new WorkSessionIdentity(cashierId, fixture.TenantId,
                new HashSet<string> { WorkSessionPermissionCodes.Read, WorkSessionPermissionCodes.Close }, fixture.BusinessId);
            var sessions = scope.ServiceProvider.GetRequiredService<WorkSessionService>();
            var billingClosure = await sessions.CloseAsync(identity, billingSession, Guid.NewGuid().ToString("N"),
                new CloseWorkSessionRequest(0, null, fixture.UserId, [new("Cash", 0), new("Transfer", 0), new("Card", 0)]));
            using var reviewer = fixture.CreateUserClient(cashierId, CommercePermissionCodes.SalesCorrectPaymentMethods);
            var path = $"/api/commerce/v1/work-sessions/sales/{sale}/payment-correction";
            var context = (await reviewer.GetFromJsonAsync<SalePaymentCorrectionContext>(path))!;
            var item = Assert.Single(context.Items);
            Assert.Equal("CreditSale", item.MovementType);
            var correction = new CorrectSalePaymentRequest(Guid.NewGuid(), new WorkSessionPaymentCorrection(
                item.VerificationKey, "Transfer", invoiceTotal, "Pago confirmado en Facturas", "Transfer", null, null,
                "TRF-FACTURAS", finalForm.PaymentMethodId, finalForm.Version));
            using var result = await reviewer.PostAsJsonAsync(path, correction);
            Assert.True(result.IsSuccessStatusCode, await result.Content.ReadAsStringAsync());
            var processor = scope.ServiceProvider.GetRequiredService<SqlAccountingPostingProcessor>();
            await processor.ProcessAsync(correction.CorrectionId, WorkSessionAccountingDocumentTypes.ClosureReconciliation, fixture.BusinessId, default);
            Assert.Equal("Posted", await ScalarAsync<string>(
                "SELECT CONCAT(Status,COALESCE(' '+LastErrorCode,''),COALESCE(' '+LastErrorMessage,'')) FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id",
                correction.CorrectionId));
            Assert.Equal(0m, await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Receivables WHERE SourceDocumentId=@Id", sale));
            Assert.Equal(0, await ScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.WorkSessionClosureReconciliations WHERE WorkSessionClosureId=@Id",
                billingClosure.WorkSessionClosureId));
            using var staleDriver = await driver.PutAsJsonAsync(registerUrl, deliveryCommand);
            Assert.Equal(HttpStatusCode.BadRequest, staleDriver.StatusCode);
            using var staleDesk = await admin.PutAsJsonAsync(registerUrl + "?review=true&delivery=true", deliveryCommand with {
                IdempotencyKey = Guid.NewGuid().ToString("N"), ReplacePayment = true
            });
            Assert.Equal(HttpStatusCode.BadRequest, staleDesk.StatusCode);
            var updated = (await driver.GetFromJsonAsync<DispatchExecutionDetail>(
                $"/api/commerce/v1/dispatches/{dispatch.DispatchId}/execution?sourceId={source.DispatchSourceDocumentId}"))!;
            Assert.Equal(0m, Assert.Single(updated.Documents).CreditCollectibleAmount);
            Assert.True(Assert.Single(updated.Documents).CreditPaidOutsideDispatch);
            Assert.Equal(new[] { finalForm.Name }, Assert.Single(updated.Documents).IssuedPaymentForms);
            var current = (await admin.GetFromJsonAsync<DispatchDetail>($"/api/commerce/v1/dispatches/{dispatch.DispatchId}"))!;
            Assert.Equal(new[] { finalForm.Name }, Assert.Single(current.Documents).PaymentForms);
            using var kept = await driver.PutAsJsonAsync(registerUrl, deliveryCommand with {
                IdempotencyKey = Guid.NewGuid().ToString("N"), Payments = [deliveryCommand.Payments.Last(), new("KeepCurrent", null, 0, null, null)]
            });
            Assert.True(kept.IsSuccessStatusCode, await kept.Content.ReadAsStringAsync());
            var declaration = await PostAsync<DispatchExecutionDetail>($"/api/commerce/v1/dispatches/{dispatch.DispatchId}/close-route",
                new CloseDispatchRouteRequest(0, null, Guid.NewGuid().ToString("N"), 0, 0));
            Assert.Equal(0m, declaration.Settlement!.ExpectedCash);
            var accept = new SettleDispatchRequest(0, null, Guid.NewGuid().ToString("N"));
            await PostAsync<DispatchExecutionDetail>($"/api/commerce/v1/dispatches/{dispatch.DispatchId}/settle", accept);
            using var settlementWorker = ActivatorUtilities.CreateInstance<DispatchSettlementHostedService>(fixture.Services);
            await settlementWorker.StartAsync(default);
            try
            {
                var limit = DateTimeOffset.UtcNow.AddSeconds(30);
                while (await ScalarAsync<string>("SELECT Status FROM dbo.Dispatches WHERE DispatchId=@Id", dispatch.DispatchId) != "Closed" && DateTimeOffset.UtcNow < limit)
                    await Task.Delay(100);
                Assert.Equal("Closed", await ScalarAsync<string>("SELECT Status FROM dbo.Dispatches WHERE DispatchId=@Id", dispatch.DispatchId));
                await PostAsync<DispatchExecutionDetail>($"/api/commerce/v1/dispatches/{dispatch.DispatchId}/settle", accept);
                Assert.Equal(0m, await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Receivables WHERE SourceDocumentId=@Id", sale));
                Assert.Equal(0m, await ScalarAsync<decimal>("SELECT COALESCE(SUM(Debit-Credit),0) FROM dbo.AccountingEntryLines WHERE AccountId=@Id", initialForm.AccountId));
                Assert.Equal(invoiceTotal, await ScalarAsync<decimal>("SELECT COALESCE(SUM(Debit-Credit),0) FROM dbo.AccountingEntryLines WHERE AccountId=@Id", finalForm.AccountId));
                Assert.Equal(1, await CountAsync("AccountingEntries", "SourceDocumentId", correction.CorrectionId));
            }
            finally { await settlementWorker.StopAsync(default); }
            return;
        }
        var administrativeCapture = partialReturn || driverMethod is "Cash" or "Transfer";
        if (administrativeCapture && !partialReturn)
        {
            using (var withoutDelivery = await admin.PutAsJsonAsync(registerUrl + "?review=true", deliveryCommand))
                Assert.Equal(HttpStatusCode.Conflict, withoutDelivery.StatusCode);
            using var recorded = await driver.PutAsJsonAsync(registerUrl, deliveryCommand with {
                IdempotencyKey = Guid.NewGuid().ToString("N"), Payments = [deliveryCommand.Payments.Last()], Notes = "Entregado en ruta"
            });
            Assert.True(recorded.IsSuccessStatusCode, await recorded.Content.ReadAsStringAsync());
        }
        var capture = administrativeCapture ? admin : driver;
        var captureUrl = partialReturn ? registerUrl + "?review=true&delivery=true" :
            capture == admin ? registerUrl + "?review=true" : registerUrl;
        using (var delivered = await capture.PutAsJsonAsync(captureUrl, deliveryCommand))
        { Assert.True(delivered.IsSuccessStatusCode, await delivered.Content.ReadAsStringAsync()); execution = (await delivered.Content.ReadFromJsonAsync<DispatchExecutionDetail>())!; }
        using (var overwrite = await admin.PutAsJsonAsync(registerUrl + "?review=true", deliveryCommand with { IdempotencyKey = Guid.NewGuid().ToString("N") }))
            Assert.Equal(HttpStatusCode.Conflict, overwrite.StatusCode);
        if (driverMethod == "Cash")
        {
            using var staleDelivery = await driver.PutAsJsonAsync(registerUrl, deliveryCommand with {
                IdempotencyKey = Guid.NewGuid().ToString("N"), Payments = [deliveryCommand.Payments.Last()]
            });
            Assert.Equal(HttpStatusCode.Conflict, staleDelivery.StatusCode);
        }
        Assert.Equal(before, await BeforeApprovalAsync());
        using var readOnly = fixture.CreateUserClient(fixture.UserId, DispatchPermissionCodes.Read);
        using (var deniedClose = await readOnly.PostAsJsonAsync($"/api/commerce/v1/dispatches/{dispatch.DispatchId}/close-route",
            new CloseDispatchRouteRequest(0, null, Guid.NewGuid().ToString("N"), 0, 0)))
            Assert.Equal(HttpStatusCode.Forbidden, deniedClose.StatusCode);
        if (!partialReturn)
        {
            var closer = driverMethod == "Transfer" ? admin : driver;
            using var closed = await closer.PostAsJsonAsync($"/api/commerce/v1/dispatches/{dispatch.DispatchId}/close-route",
                new CloseDispatchRouteRequest(driverMethod == "Cash" ? collected : 0, null, Guid.NewGuid().ToString("N"),
                    card ? collected : 0, driverMethod == "Transfer" ? collected : 0));
            Assert.True(closed.IsSuccessStatusCode, await closed.Content.ReadAsStringAsync());
            execution = (await closed.Content.ReadFromJsonAsync<DispatchExecutionDetail>())!;
        }
        if (!partialReturn)
        {
            Assert.Equal("PendingReview", execution.Settlement!.Status);
            foreach (var suffix in new[] { "?review=true", "?review=true&delivery=true" })
            {
                using var late = await admin.PutAsJsonAsync(registerUrl + suffix, deliveryCommand with {
                    IdempotencyKey = Guid.NewGuid().ToString("N"), ReplacePayment = true
                });
                Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
            }
        }
        Assert.Equal(before, await BeforeApprovalAsync());
        var payment = Assert.Single(Assert.Single(execution.Documents).Payments, item => item.ApplicationType == "CreditAdvance");
        var finalCard = finalMethod is "DebitCard" or "CreditCard";
        var change = new CorrectDispatchPaymentRequest(finalForm.PaymentMethodId, finalForm.Version, finalMethod,
            finalMethod == "Transfer" ? "TRF-ADMIN" : null, finalCard ? franchise : null, finalCard ? "APR-ADMIN" : null);
        using (var denied = await driver.PutAsJsonAsync($"/api/commerce/v1/dispatches/{dispatch.DispatchId}/payments/{payment.PaymentId}/correction", change)) Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var corrected = await admin.PutAsJsonAsync($"/api/commerce/v1/dispatches/{dispatch.DispatchId}/payments/{payment.PaymentId}/correction", change))
        { Assert.True(corrected.IsSuccessStatusCode, await corrected.Content.ReadAsStringAsync()); payment = (await corrected.Content.ReadFromJsonAsync<DispatchPaymentReviewResult>())!.Payment; }
        Assert.Null(payment.CorrectionReason);
        Assert.NotNull(payment.CorrectedAt);
        Assert.Equal(driverMethod, payment.OriginalPaymentMethod);
        Assert.Equal(invoiceTotal, payment.Amount);
        if (partialReturn)
        {
            using var registeredReturn = await admin.PutAsJsonAsync(captureUrl, deliveryCommand with
            {
                DeliveryStatus = "PartiallyDelivered", Reason = "Devolución de mercancía",
                ExpectedPaymentCorrectionAt = payment.CorrectedAt, IdempotencyKey = Guid.NewGuid().ToString("N"),
                Returns = returns,
                Payments = [new("CreditAdvance", finalMethod, collected, null, null, finalForm.PaymentMethodId, finalForm.Version),
                    deliveryCommand.Payments.Last()],
            });
            Assert.True(registeredReturn.IsSuccessStatusCode, await registeredReturn.Content.ReadAsStringAsync());
            var adjusted = Assert.Single((await registeredReturn.Content.ReadFromJsonAsync<DispatchExecutionDetail>())!.Documents);
            Assert.Equal(returnTotal, adjusted.ReturnTotal);
            var netPayment = Assert.Single(adjusted.Payments, item => item.ApplicationType == "CreditAdvance");
            Assert.Equal(payment.PaymentId,netPayment.PaymentId);
            Assert.Equal(payment.CorrectedAt,netPayment.CorrectedAt);
            Assert.Equal(collected,netPayment.Amount);
            using var closed = await driver.PostAsJsonAsync($"/api/commerce/v1/dispatches/{dispatch.DispatchId}/close-route",
                new CloseDispatchRouteRequest(collected, null, Guid.NewGuid().ToString("N"), 0, 0));
            Assert.True(closed.IsSuccessStatusCode,await closed.Content.ReadAsStringAsync());
            var declaration = (await closed.Content.ReadFromJsonAsync<DispatchExecutionDetail>())!.Settlement!;
            Assert.Equal(collected,declaration.ExpectedCash);
            Assert.Equal(0m,declaration.BalanceDifference);
        }
        var declaredId = await ScalarAsync<Guid>("SELECT DispatchSettlementId FROM dispatch.Closures WHERE DispatchId=@Id", dispatch.DispatchId);
        var documentAfterCorrection = Assert.Single((await admin.GetFromJsonAsync<DispatchDetail>(
            $"/api/commerce/v1/dispatches/{dispatch.DispatchId}?includeLines=false"))!.Documents);
        Assert.True(documentAfterCorrection.HasRecordedPayment);
        Assert.Equal(new[] { finalForm.Name }, documentAfterCorrection.PaymentForms);
        Assert.Equal(0, await CountAsync("AccountingPostingJobs","SourceDocumentId",declaredId));
        Assert.Equal(before, await BeforeApprovalAsync());
        if (finalMethod != "Cash")
        {
            using var verified = await admin.PutAsJsonAsync($"/api/commerce/v1/dispatches/{dispatch.DispatchId}/payments/{payment.PaymentId}/verification", new VerifyDispatchPaymentRequest(true, payment.CorrectedAt));
            Assert.True(verified.IsSuccessStatusCode, await verified.Content.ReadAsStringAsync());
        }
        Assert.Equal(before, await BeforeApprovalAsync());
        var approval = new SettleDispatchRequest(finalMethod == "Cash" ? collected : 0, null, Guid.NewGuid().ToString("N"), CostCenterId: fixture.BusinessId);
        DispatchSettlementHostedService? worker = null;
        if (useQueue)
            await CompleteThroughQueueAsync();
        else
        {
            await PostAsync<DispatchExecutionDetail>($"/api/commerce/v1/dispatches/{dispatch.DispatchId}/settle", approval);
            worker = ActivatorUtilities.CreateInstance<DispatchSettlementHostedService>(fixture.Services);
            await worker.StartAsync(default);
        }
        try
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
            while (await ScalarAsync<string>("SELECT Status FROM dbo.Dispatches WHERE DispatchId=@Id", dispatch.DispatchId) != "Closed" && DateTimeOffset.UtcNow < deadline) await Task.Delay(100);
            Assert.Equal("Closed", await ScalarAsync<string>("SELECT Status FROM dbo.Dispatches WHERE DispatchId=@Id", dispatch.DispatchId));
            using (var locked = await admin.PutAsJsonAsync($"/api/commerce/v1/dispatches/{dispatch.DispatchId}/payments/{payment.PaymentId}/correction",
                change with { ExpectedCorrectedAt = payment.CorrectedAt }))
                Assert.Equal(HttpStatusCode.Conflict, locked.StatusCode);
            Assert.Equal(0m, await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Receivables WHERE SourceDocumentId=@Id", sale));
            Assert.Equal(20000m, await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Receivables WHERE SourceDocumentId=@Id", otherSale));
            var settlement = await ScalarAsync<Guid>("SELECT DispatchSettlementId FROM dispatch.Closures WHERE DispatchId=@Id", dispatch.DispatchId);
            Assert.Equal("CommercialEffectsApplied", await ScalarAsync<string>("SELECT Status FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id", settlement));
            var customerPayment = await ScalarAsync<Guid>("SELECT application.PaymentId FROM dbo.CustomerPaymentApplications application JOIN dbo.Receivables debt ON debt.ReceivableId=application.ReceivableId WHERE debt.SourceDocumentId=@Id", sale);
            Assert.Equal("Posted", await ScalarAsync<string>("SELECT Status FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id", customerPayment));
            Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM reporting.SalesReportingJobs WHERE SourceDocumentId=@Id", settlement));
            await reporting.ProcessAsync(settlement, DispatchAccountingDocumentTypes.CashDifference, fixture.BusinessId, 1, default);
            await PostAsync<DispatchExecutionDetail>($"/api/commerce/v1/dispatches/{dispatch.DispatchId}/settle", approval);
            await reporting.ProcessAsync(settlement, DispatchAccountingDocumentTypes.CashDifference, fixture.BusinessId, 1, default);
            Assert.Equal(collected, await ScalarAsync<decimal>("SELECT CollectedAmount FROM reporting.SalesReportDocuments WHERE DocumentId=@Id", sale));
            // The sales projection retains the original document and the
            // applied return as separate facts. Portfolio is already zero.
            Assert.Equal(returnTotal, await ScalarAsync<decimal>("SELECT CreditAmount FROM reporting.SalesReportDocuments WHERE DocumentId=@Id", sale));
            Assert.Equal(finalMethod, await ScalarAsync<string>("SELECT MethodCode FROM reporting.SalesReportPaymentFacts WHERE SourceDocumentId=@Id AND MovementType=N'Payment'", sale));
            Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.CustomerPaymentApplications application JOIN dbo.Receivables debt ON debt.ReceivableId=application.ReceivableId WHERE debt.SourceDocumentId=@Id", sale));
            Assert.Equal(collected, await ScalarAsync<decimal>("SELECT COALESCE(SUM(Debit-Credit),0) FROM dbo.AccountingEntryLines WHERE AccountId=@Id", finalForm.AccountId));
            Assert.Equal(20000m, await ScalarAsync<decimal>("SELECT COALESCE(SUM(Debit-Credit),0) FROM dbo.AccountingEntryLines WHERE AccountId=@Id", creditAccount.AccountId));
            Assert.Equal(invoiceTotal, await ScalarAsync<decimal>("SELECT PayableAmount FROM dbo.SalesDocuments WHERE DocumentId=@Id", sale));
            Assert.Equal(1, await CountAsync("AccountingEntries", "SourceDocumentId", sale));
            Assert.Equal(1, await CountAsync("AccountingEntries", "SourceDocumentId", customerPayment));
            Assert.Equal(returnTotal, await ScalarAsync<decimal>("SELECT COALESCE(SUM(TotalAmount),0) FROM dbo.SalesReturns WHERE OriginalDocumentId=@Id", sale));
            Assert.Equal(partialReturn ? 1 : 0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.SalesReturns WHERE OriginalDocumentId=@Id", sale));
            if (partialReturn)
            {
                var returnId = await ScalarAsync<Guid>("SELECT ReturnId FROM dbo.SalesReturns WHERE OriginalDocumentId=@Id", sale);
                await AssertBalancedAsync(returnId);
                Assert.Equal(1, await CountAsync("AccountingEntries", "SourceDocumentId", returnId));
                Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.InventoryMovements WHERE DocumentId=@Id AND DocumentType=N'SalesReturn'", returnId));
                await reporting.ProcessAsync(returnId, "SalesReturn", fixture.BusinessId, 1, default);
                Assert.Equal(-returnTotal, await ScalarAsync<decimal>("SELECT Amount FROM reporting.SalesReportPaymentFacts WHERE SourceDocumentId=@Id AND MovementType=N'CreditApplication'", returnId));
                Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM reporting.SalesReportPaymentFacts WHERE SourceDocumentId=@Id AND MovementType=N'Refund'", returnId));
            }
            Assert.Equal(originalSession, await ScalarAsync<string>("SELECT (SELECT * FROM dbo.WorkSessionMovements WHERE WorkSessionId=@Id ORDER BY WorkSessionMovementId FOR JSON PATH,INCLUDE_NULL_VALUES)", billingSession));
            // The native receivable payment owns the journal. With no cash
            // difference the dispatch completion must not create another one.
            await AssertBalancedAsync(customerPayment);
            Assert.Equal(0, await CountAsync("AccountingEntries", "SourceDocumentId", settlement));
        }
        finally
        {
            if (worker is not null) { await worker.StopAsync(default); worker.Dispose(); }
        }

        async Task CompleteThroughQueueAsync()
        {
            var provider = scope.ServiceProvider;
            var deliveries = new DispatchDeliveryService(new SqlDispatchDeliveryStore(
                provider.GetRequiredService<DispatchingSqlConnectionFactory>(), queueSettlement: true));
            var actor = new DispatchActorIdentity(fixture.UserId, fixture.TenantId, fixture.BusinessId,
                new HashSet<string> { DispatchPermissionCodes.Settle, DispatchPermissionCodes.ReadAll }, true);
            var accepted = await deliveries.SettleAsync(actor, dispatch.DispatchId, approval, default);
            Assert.Equal("Processing", accepted.Settlement!.Status);
            Assert.Equal(before, await BeforeApprovalAsync());

            var messages = new CapturedDispatchSignals();
            var activation = new SqlDispatchSettlementActivation(provider.GetRequiredService<SqlServerConnectionFactory>(),
                messages, NullLogger<SqlDispatchSettlementActivation>.Instance);
            var preparation = provider.GetRequiredService<DispatchSettlementPreparation>();

            await activation.PublishAcceptedAsync(fixture.BusinessId, dispatch.DispatchId, approval.IdempotencyKey, default);
            var initial = Assert.Single(messages.Items);
            Assert.True(await preparation.ProcessAsync(initial, default));
            Assert.False(await preparation.ProcessAsync(initial, default));
            Assert.Equal(before, await BeforeApprovalAsync());
            await activation.PublishReadyAsync(initial.BusinessId, initial.OperationId, default);
            Assert.Equal(2, messages.Items.Count);

            var finance = provider.GetRequiredService<TestAccountingProcessingSignalPublisher>();
            finance.Pause();
            try
            {
                Assert.False(await preparation.ProcessAsync(messages.Items[1], default));
                Assert.Equal(before, await BeforeApprovalAsync());
                Assert.Equal("Accepted", await ScalarAsync<string>("""
                    SELECT payment.Status FROM dbo.CustomerPayments payment
                    JOIN dbo.CustomerPaymentApplications application ON application.PaymentId=payment.PaymentId
                    JOIN dbo.Receivables debt ON debt.ReceivableId=application.ReceivableId
                    WHERE debt.SourceDocumentId=@Id;
                    """, sale));
                await activation.RecoverAsync(default);
                Assert.Equal(2, messages.Items.Count);
            }
            finally { finance.Resume(); }
            var child = Assert.Single(finance.Drain());
            var posting = provider.GetRequiredService<SqlAccountingPostingProcessor>();
            var readyOperation = await posting.ProcessAsync(child.DocumentId, child.DocumentType, child.BusinessId, default);
            Assert.Equal(initial.OperationId, readyOperation);
            Assert.Null(await posting.ProcessAsync(child.DocumentId, child.DocumentType, child.BusinessId, default));
            await activation.PublishReadyAsync(child.BusinessId, readyOperation!.Value, default);
            Assert.Equal(3, messages.Items.Count);
            Assert.False(await preparation.ProcessAsync(messages.Items[2], default));
            Assert.False(await preparation.ProcessAsync(messages.Items[2], default));
        }

        async Task<T> PostAsync<T>(string path, object body)
        {
            using var response = await admin.PostAsJsonAsync(path, body);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<T>())!;
        }
        Task<string> BeforeApprovalAsync() => ScalarAsync<string>("""
            SELECT (SELECT
              (SELECT OutstandingAmount FROM dbo.Receivables WHERE SourceDocumentId=@Id) Debt,
              (SELECT COUNT(*) FROM dbo.SalesReturns WHERE OriginalDocumentId=@Id) Returns,
              (SELECT COUNT(*) FROM dbo.CustomerPaymentApplications a JOIN dbo.Receivables d ON d.ReceivableId=a.ReceivableId
                JOIN dbo.CustomerPayments payment ON payment.PaymentId=a.PaymentId AND payment.Status=N'Processed'
                WHERE d.SourceDocumentId=@Id) Applications,
              (SELECT COUNT(*) FROM dbo.AccountingEntries e JOIN dbo.AccountingEntryLines l ON l.EntryId=e.EntryId WHERE l.AccountId=(SELECT CreditAccountId FROM dbo.SalesDocuments WHERE DocumentId=@Id)) Entries,
              JSON_QUERY((SELECT * FROM reporting.SalesReportDocuments WHERE DocumentId=@Id FOR JSON PATH,INCLUDE_NULL_VALUES)) Report,
              JSON_QUERY((SELECT * FROM reporting.SalesReportPaymentFacts WHERE SourceDocumentId=@Id ORDER BY PaymentNumber FOR JSON PATH,INCLUDE_NULL_VALUES)) Payments
              FOR JSON PATH,WITHOUT_ARRAY_WRAPPER);
            """, sale);
    }

    private async Task VerifyTwoOrderRouteAsync(HttpClient admin, HttpClient driver, DispatchExecutionDetail route,
        Guid first, Guid second, PaymentMethodView cash, PaymentMethodView transfer, string franchise)
    {
        var id = route.DispatchId;
        var url = $"/api/commerce/v1/dispatches/{id}";
        var now = DateTimeOffset.UtcNow;
        var card = await CreateClosureFormAsync(admin, "DebitCard");
        var firstDoc = Assert.Single(route.Documents, d => d.SourceDocumentId == first);
        var secondDoc = Assert.Single(route.Documents, d => d.SourceDocumentId == second);
        var reason = (await driver.GetFromJsonAsync<DispatchReasonOption[]>("/api/commerce/v1/dispatches/delivery-reasons?type=DeliveryReturn"))!.First();
        var line = Assert.Single(firstDoc.Lines);
        var signed = new DispatchDeliveryPaymentInput("CreditDocument", null, 0, null, "https://qa.invalid/firma.png");
        using var partial = await driver.PutAsJsonAsync(url + "/delivery-results", new RecordDispatchDeliveryRequest(
            firstDoc.DispatchSourceDocumentId, "PartiallyDelivered", "Devolución parcial", null, null, null, now, Guid.NewGuid().ToString("N"),
            [new("CreditAdvance", "Cash", 8000, null, null, cash.PaymentMethodId, cash.Version), signed],
            [new(line.OriginalLineNumber, line.Quantity / 5, "Sellable", reason.Code, reason.Name)]));
        Assert.True(partial.IsSuccessStatusCode, await partial.Content.ReadAsStringAsync());
        using var delivered = await admin.PutAsJsonAsync(url + "/delivery-results?review=true&delivery=true", new RecordDispatchDeliveryRequest(
            secondDoc.DispatchSourceDocumentId, "Delivered", null, null, null, null, now, Guid.NewGuid().ToString("N"),
            [new("CreditAdvance", "DebitCard", 20000, null, null, card.PaymentMethodId, card.Version, franchise, "APR-2"), signed], [], ReplacePayment:true));
        Assert.True(delivered.IsSuccessStatusCode, await delivered.Content.ReadAsStringAsync());

        using var profile = await admin.PutAsJsonAsync($"/api/commerce/v1/taxation/counterparty-profiles/{fixture.SupplierId}",
            new SaveCounterpartyTaxProfileRequest(fixture.BusinessId, fixture.SupplierId, false, [], "11001"));
        Assert.True(profile.IsSuccessStatusCode, await profile.Content.ReadAsStringAsync());
        var account = await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(fixture, admin, "5292", "Expense", "General", "Debit");
        var concept = new SaveExpenseConceptRequest(Guid.NewGuid(), fixture.BusinessId, "Peaje de ruta", account.AccountId, null, true);
        using var configured = await admin.PutAsJsonAsync($"/api/commerce/v1/expenses/concepts/{concept.ConceptId}", concept);
        Assert.True(configured.IsSuccessStatusCode, await configured.Content.ReadAsStringAsync());
        using var report = await driver.PostAsJsonAsync(url + "/expenses", new DispatchExpenseInput(concept.Name, 1000, "Peaje", null,
            Guid.NewGuid().ToString("N"), now, concept.ConceptId, fixture.BusinessId));
        Assert.True(report.IsSuccessStatusCode, await report.Content.ReadAsStringAsync());
        var expense = Assert.Single((await report.Content.ReadFromJsonAsync<DispatchExecutionDetail>())!.Expenses);
        Assert.Equal("Pending", expense.ApprovalStatus);
        using var close = await driver.PostAsJsonAsync(url + "/close-route", new CloseDispatchRouteRequest(7000, null, Guid.NewGuid().ToString("N"), 0, 20000));
        Assert.True(close.IsSuccessStatusCode, await close.Content.ReadAsStringAsync());
        // Keep the receivable and the closure locked until the review finishes.
        // The response must read committed versions, even on a serializable pooled session.
        DispatchExecutionDetail closed;
        await using (var writer = new SqlConnection(fixture.ConnectionString))
        {
            await writer.OpenAsync();
            await using var transaction = (SqlTransaction)await writer.BeginTransactionAsync();
            await using var hold = new SqlCommand("""
                SET NOCOUNT ON;
                UPDATE dbo.Receivables SET OutstandingAmount=OutstandingAmount-1 WHERE SourceDocumentId=@Sale;
                IF @@ROWCOUNT<>1 THROW 51000, 'Expected one receivable.', 1;
                UPDATE dbo.WorkSessionClosures SET DispatchReviewNotes=N'Revisión sin confirmar'
                WHERE WorkSessionClosureId=(SELECT DispatchSettlementId FROM dispatch.Closures WHERE DispatchId=@Id);
                IF @@ROWCOUNT<>1 THROW 51000, 'Expected one closure.', 1;
                """, writer, transaction);
            hold.Parameters.AddWithValue("@Sale", first);
            hold.Parameters.AddWithValue("@Id", id);
            await hold.ExecuteNonQueryAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            closed = (await admin.GetFromJsonAsync<DispatchExecutionDetail>(url + "/execution?review=true", timeout.Token))!;
            Assert.Equal(7000m, closed.Settlement!.DeclaredCash);
            Assert.Null(closed.Settlement.ReviewNotes);
            await transaction.RollbackAsync();
        }
        Assert.Equal("PendingReview", closed.Settlement!.Status);
        Assert.Equal(2000, closed.Settlement.ReturnTotal);
        var settle = new SettleDispatchRequest(7000, null, Guid.NewGuid().ToString("N"));
        using var premature = await admin.PostAsJsonAsync(url + "/settle", settle);
        Assert.Equal(HttpStatusCode.Conflict, premature.StatusCode);
        var recorded = Assert.Single(closed.Documents.Single(d => d.SourceDocumentId == second).Payments, p => p.ApplicationType == "CreditAdvance");
        using var correction = await admin.PutAsJsonAsync($"{url}/payments/{recorded.PaymentId}/correction",
            new CorrectDispatchPaymentRequest(transfer.PaymentMethodId, transfer.Version, "Transfer", "TRF-2", null, null));
        Assert.True(correction.IsSuccessStatusCode, await correction.Content.ReadAsStringAsync());
        var corrected = (await correction.Content.ReadFromJsonAsync<DispatchPaymentReviewResult>())!;
        Assert.Equal(20000, corrected.TransferTotal);
        Assert.Equal(0, corrected.CardTotal);
        using var verification = await admin.PutAsJsonAsync($"{url}/payments/{recorded.PaymentId}/verification",
            new VerifyDispatchPaymentRequest(true, corrected.Payment.CorrectedAt));
        Assert.True(verification.IsSuccessStatusCode, await verification.Content.ReadAsStringAsync());

        var expenseCash = await CreateClosureFormAsync(admin, "Cash");
        var enable = new SavePaymentMethodRequest(expenseCash.PaymentMethodId, expenseCash.Code, expenseCash.Name, expenseCash.PaymentTypeId,
            expenseCash.AccountId, true, true, true, false, true, 10, expenseCash.RowVersion);
        using var supplierForm = await admin.PutAsJsonAsync($"/api/commerce/v1/payment-methods/{expenseCash.PaymentMethodId}", enable);
        Assert.True(supplierForm.IsSuccessStatusCode, await supplierForm.Content.ReadAsStringAsync());
        expenseCash = (await supplierForm.Content.ReadFromJsonAsync<PaymentMethodSaveResult>())!.Method;
        var request = new ConfirmExpenseRequest(Guid.NewGuid(), fixture.BusinessId, fixture.SupplierId, null, fixture.BusinessId, null, now, now, "COP",
            "Peaje de ruta", 0, 0, null, null, PurchaseEvidenceTypes.InternalReceiptVoucher,
            Lines: [new(null, concept.ConceptId, fixture.BusinessId, "Peaje", 1000, null, "CapitalizedCost", null)],
            DispatchExpenseId: expense.ExpenseId, DispatchId: id, DispatchCashPaymentMethodId: expenseCash.PaymentMethodId,
            DispatchCashPaymentMethodVersion: expenseCash.Version);
        using var previewResponse = await admin.PostAsJsonAsync("/api/commerce/v1/expenses/preview", request);
        Assert.True(previewResponse.IsSuccessStatusCode, await previewResponse.Content.ReadAsStringAsync());
        var preview = (await previewResponse.Content.ReadFromJsonAsync<ExpensePreview>())!;
        Assert.True(preview.CanConfirm, string.Join(";", preview.Diagnostics));
        using var approval = new HttpRequestMessage(HttpMethod.Post, "/api/commerce/v1/expenses/confirm")
            {Content = JsonContent.Create(request with {CalculationHash = preview.CalculationHash})};
        approval.Headers.Add("Idempotency-Key", request.ExpenseId.ToString("N"));
        using var receipt = await admin.SendAsync(approval);
        Assert.True(receipt.IsSuccessStatusCode, await receipt.Content.ReadAsStringAsync());
        Assert.Equal(7000, (await receipt.Content.ReadFromJsonAsync<ExpenseAcceptance>())!.DispatchApproval!.ExpectedCash);
        Assert.Equal(0, await CountAsync("AccountingEntries", "SourceDocumentId", request.ExpenseId));
        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.SalesReturns WHERE OriginalDocumentId = @Id", first));
        Assert.Equal(10000, await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Receivables WHERE SourceDocumentId = @Id", first));
        Assert.Equal(20000, await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Receivables WHERE SourceDocumentId = @Id", second));
        Assert.Equal(7m, await InventoryBalanceFieldAsync(line.ProductId, "QuantityOnHand"));
        using var worker = ActivatorUtilities.CreateInstance<DispatchSettlementHostedService>(fixture.Services);
        await worker.StartAsync(default);
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var response = await admin.PostAsJsonAsync(url + "/settle", settle);
                Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            }
            var deadline = DateTimeOffset.UtcNow.AddSeconds(45);
            while (await ScalarAsync<string>("SELECT Status FROM dbo.Dispatches WHERE DispatchId = @Id", id) != "Closed" && DateTimeOffset.UtcNow < deadline)
                await Task.Delay(150);
            Assert.Equal("Closed", await ScalarAsync<string>("SELECT Status FROM dbo.Dispatches WHERE DispatchId = @Id", id));
            Assert.Equal(0, await ScalarAsync<decimal>("SELECT SUM(r.OutstandingAmount) FROM dbo.Receivables r JOIN dbo.DispatchSourceDocuments d ON d.SourceDocumentId = r.SourceDocumentId WHERE d.DispatchId = @Id", id));
            Assert.Equal(2, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.CustomerPaymentApplications a JOIN dbo.Receivables r ON r.ReceivableId = a.ReceivableId JOIN dbo.DispatchSourceDocuments d ON d.SourceDocumentId = r.SourceDocumentId WHERE d.DispatchId = @Id", id));
            Assert.Equal(7.2m, await InventoryBalanceFieldAsync(line.ProductId, "QuantityOnHand"));
            Assert.Equal(2000, await ScalarAsync<decimal>("SELECT SUM(TotalAmount) FROM dbo.SalesReturns WHERE OriginalDocumentId = @Id", first));
            Assert.Equal(1, await CountAsync("AccountingEntries", "SourceDocumentId", request.ExpenseId));
            Task<decimal> Balance(Guid accountId) => ScalarAsync<decimal>("SELECT COALESCE(SUM(Debit-Credit), 0) FROM dbo.AccountingEntryLines WHERE AccountId = @Id", accountId);
            Assert.Equal(8000, await Balance(cash.AccountId));
            Assert.Equal(-1000, await Balance(expenseCash.AccountId));
            Assert.Equal(20000, await Balance(transfer.AccountId));
            Assert.Equal(0, await Balance(card.AccountId));
        }
        finally { await worker.StopAsync(default); }
    }

    private sealed class CapturedDispatchSignals : IDispatchSettlementSignalPublisher
    {
        public List<DispatchSettlementSignal> Items { get; } = [];
        public bool FailNextPublication { get; set; }

        public Task PublishAsync(DispatchSettlementSignal signal, CancellationToken cancellationToken)
        {
            if (FailNextPublication)
            {
                FailNextPublication = false;
                throw new TimeoutException("No se pudo contactar la cola.");
            }
            Items.Add(signal);
            return Task.CompletedTask;
        }
    }
}
