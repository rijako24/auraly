using System.Net;
using System.Net.Http.Json;
using Auraly.Application.DocumentProcessing;
using Auraly.Application.Returns;
using Auraly.Commerce.Accounting.Contracts;
using Auraly.Contracts.Catalog;
using Auraly.Contracts.Receivables;
using Auraly.Contracts.Returns;
using Auraly.Contracts.Sales;
using Auraly.Contracts.WorkSessions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Auraly.ServerSlice.IntegrationTests;

public sealed partial class AccountingVerticalSliceTests
{
    [Fact]
    public async Task Partially_collected_return_applies_the_debt_and_only_refunds_the_amount_previously_paid()
    {
        using var admin = fixture.CreateAdminClient(AccountingPermissionCodes.Read, AccountingPermissionCodes.Configure,
            AccountingPermissionCodes.Activate, ReceivablesPermissionCodes.RegisterPayment, CatalogPermissionCodes.Update,
            SalesReturnPermissionCodes.Read, SalesReturnPermissionCodes.Create, SalesReturnPermissionCodes.Confirm,
            WorkSessionPermissionCodes.Read, WorkSessionPermissionCodes.Close, ReceivablesPermissionCodes.Read);
        using (var defaults = await admin.PutAsync("/api/commerce/v1/accounting/defaults", null))
            defaults.EnsureSuccessStatusCode();
        using (var activate = await admin.PostAsJsonAsync("/api/commerce/v1/accounting/activate",
            new ActivateAccountingRequest(new(2026, 1, 1), "COP", "ZeroDeclared")))
            activate.EnsureSuccessStatusCode();
        var cash = await CreateClosureFormAsync(admin, "Cash");
        await using (var numbering = new SqlConnection(fixture.ConnectionString))
        {
            await numbering.OpenAsync();
            await fixture.EnsurePortfolioPaymentSeriesAsync(numbering, "ReceivablePayment", "RCC");
        }
        var (customer, site) = await CreateCustomerAsync();
        var sale = WithUblSnapshot(fixture.CreateUniqueValidRequest() with
        {
            CustomerId = customer, CustomerPartySiteId = site, Payments = [],
            Credit = new(customer, 11_900m, new DateTimeOffset(2026, 8, 31, 0, 0, 0, TimeSpan.FromHours(-5)), PartySiteId: site)
        });
        sale = sale with { UblSnapshot = sale.UblSnapshot! with { PaymentFormCode = "2", DueDate = new(2026, 8, 31) } };
        using (var pos = fixture.CreateClient())
        using (var upload = fixture.CreateUploadMessage(sale))
        using (var response = await pos.SendAsync(upload))
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        await AssertBalancedAsync(sale.DocumentId);
        var debt = await ScalarAsync<Guid>("SELECT ReceivableId FROM dbo.Receivables WHERE SourceDocumentId=@Id", sale.DocumentId);
        var paymentId = Guid.NewGuid();
        using (var payment = new HttpRequestMessage(HttpMethod.Post, "/api/commerce/v1/receivable-payments/confirm")
        {
            Content = JsonContent.Create(new ConfirmCustomerPaymentRequest(paymentId, fixture.BusinessId, customer,
                null, new DateTimeOffset(2026, 8, 3, 15, 0, 0, TimeSpan.Zero), "COP", null, [new(debt, 4_000m)],
                [new("Cash", 4_000m, PaymentMethodId: cash.PaymentMethodId, PaymentMethodVersion: cash.Version)],
                CostCenterId: fixture.BusinessId))
        })
        {
            payment.Headers.Add("Idempotency-Key", paymentId.ToString("N"));
            using var paymentResponse = await admin.SendAsync(payment);
            Assert.True(paymentResponse.IsSuccessStatusCode, await paymentResponse.Content.ReadAsStringAsync());
        }
        var session = await fixture.OpenWebWorkSessionAsync();
        var closurePath = $"/api/commerce/v1/work-sessions/{session:D}/closure-preview";
        var beforeClosure = await admin.GetFromJsonAsync<WorkSessionClosurePreviewView>(closurePath);
        var reason = await ScalarAsync<string>("SELECT TOP(1) Code FROM dbo.BusinessReasons WHERE BusinessId=@Id AND ReasonType=N'SalesReturn' AND IsActive=1 ORDER BY DisplayOrder,Code", fixture.BusinessId);
        var request = new ConfirmSalesReturnRequest(Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId, sale.DocumentId,
            new DateTimeOffset(2026, 8, 4, 15, 0, 0, TimeSpan.Zero), ReturnEconomicResolutions.Refund,
            SalesReturnRefundMethods.Cash, "Devolución completa con abono previo",
            [new(1, 1m, ReturnInventoryDispositions.Sellable)], session, null, reason,
            ExpectedReceivableOutstanding: 7_900m);
        foreach (var candidate in new[] { request with { ExpectedReceivableOutstanding = 11_900m }, request, request })
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, "/api/commerce/v1/sales-returns/confirm")
                { Content = JsonContent.Create(candidate) };
            message.Headers.Add("Idempotency-Key", request.ReturnId.ToString("N"));
            using var response = await admin.SendAsync(message);
            if (candidate.ExpectedReceivableOutstanding != request.ExpectedReceivableOutstanding)
            {
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                Assert.Contains("saldo de cartera cambió", await response.Content.ReadAsStringAsync());
                continue;
            }
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            Assert.Equal(7_900m, (await response.Content.ReadFromJsonAsync<SalesReturnAcceptance>())!.ReceivableReversalAmount);
        }
        await AssertBalancedAsync(request.ReturnId);
        Assert.Equal(0m, await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Receivables WHERE ReceivableId=@Id", debt));
        Assert.Equal(4_000m, await ScalarAsync<decimal>(
            "SELECT Amount FROM dbo.SalesReturnSettlements WHERE ReturnId=@Id AND MethodCode=N'Cash'", request.ReturnId));
        Assert.Equal(-4_000m, await ScalarAsync<decimal>(
            "SELECT Amount FROM dbo.WorkSessionMovements WHERE SourceKey=CONCAT(N'sales-return:',REPLACE(CONVERT(nvarchar(36),@Id),N'-',N''))",
            request.ReturnId));
        Assert.Equal(1, await CountAsync("SalesReturnReceivableApplications","ReturnId",request.ReturnId));
        Assert.Equal(1, await CountAsync("AccountingEntries","SourceDocumentId",request.ReturnId));
        Assert.Equal(1, await CountAsync("InventoryMovements","DocumentId",request.ReturnId));
        Assert.Equal(0, await CountAsync("CustomerCredits","SourceReturnId",request.ReturnId));
        var afterClosure = await admin.GetFromJsonAsync<WorkSessionClosurePreviewView>(closurePath);
        Assert.Equal(beforeClosure!.TotalRefunds + 4_000m, afterClosure!.TotalRefunds);
        Assert.Equal(beforeClosure.NetAmount - 4_000m, afterClosure.NetAmount);
        Assert.Equal(-7_900m, await ScalarAsync<decimal>(
            "SELECT Amount FROM reporting.SalesReportPaymentFacts WHERE SourceDocumentId=@Id AND MovementType=N'CreditApplication'", request.ReturnId));
        Assert.Equal(-4_000m, await ScalarAsync<decimal>(
            "SELECT Amount FROM reporting.SalesReportPaymentFacts WHERE SourceDocumentId=@Id AND MovementType=N'Refund'", request.ReturnId));
        foreach (var consolidated in new[] { false, true })
        {
            var report = await admin.GetFromJsonAsync<ReceivablesReportPage>(
                $"/api/commerce/v1/receivables/report?page=1&pageSize=10&cutoff=2027-01-31&consolidated={consolidated}&customerId={customer:D}");
            var item = Assert.Single(report!.Items);
            Assert.Equal(7_900m, item.ReturnAppliedAmount);
            Assert.Equal(7_900m, item.OtherImpact);
            Assert.Equal(4_000m, item.PaidAmount);
            Assert.Equal(0m, item.OutstandingAmount);
        }
    }

    [Fact]
    public async Task Accepted_return_reserves_its_receivable_until_the_same_financial_effect_applies_once()
    {
        using var admin=fixture.CreateAdminClient(AccountingPermissionCodes.Read,AccountingPermissionCodes.Configure,
            AccountingPermissionCodes.Activate,ReceivablesPermissionCodes.RegisterPayment,CatalogPermissionCodes.Update);
        using(var defaults=await admin.PutAsync("/api/commerce/v1/accounting/defaults",null))defaults.EnsureSuccessStatusCode();
        using(var activate=await admin.PostAsJsonAsync("/api/commerce/v1/accounting/activate",
            new ActivateAccountingRequest(new(2026,1,1),"COP","ZeroDeclared")))activate.EnsureSuccessStatusCode();
        var cash=await CreateClosureFormAsync(admin,"Cash");
        await using(var numbering=new SqlConnection(fixture.ConnectionString))
        {
            await numbering.OpenAsync();
            await fixture.EnsurePortfolioPaymentSeriesAsync(numbering,"ReceivablePayment","RCC");
        }
        var(customer,site)=await CreateCustomerAsync();
        var sale=WithUblSnapshot(fixture.CreateUniqueValidRequest() with{CustomerId=customer,CustomerPartySiteId=site,Payments=[],
            Credit=new PosSaleCreditContract(customer,11900,new DateTimeOffset(2026,8,31,0,0,0,TimeSpan.FromHours(-5)),PartySiteId:site)});
        sale=sale with{UblSnapshot=sale.UblSnapshot! with{PaymentFormCode="2",DueDate=new(2026,8,31)}};
        using(var pos=fixture.CreateClient())using(var upload=fixture.CreateUploadMessage(sale))using(var response=await pos.SendAsync(upload))
            Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
        await AssertBalancedAsync(sale.DocumentId);
        var receivable=await ScalarAsync<Guid>("SELECT ReceivableId FROM dbo.Receivables WHERE SourceDocumentId=@Id",sale.DocumentId);
        var reason=await ScalarAsync<string>("SELECT TOP(1) Code FROM dbo.BusinessReasons WHERE BusinessId=@Id AND ReasonType=N'SalesReturn' AND IsActive=1 ORDER BY DisplayOrder,Code",fixture.BusinessId);
        using (var returns = fixture.CreateAdminClient(SalesReturnPermissionCodes.Create, SalesReturnPermissionCodes.Confirm))
        {
            var workSession = await fixture.OpenWebWorkSessionAsync();
            var unpaidRefund = new ConfirmSalesReturnRequest(Guid.NewGuid(),fixture.BusinessId,fixture.WarehouseId,sale.DocumentId,
                new DateTimeOffset(2026,8,2,10,0,0,TimeSpan.FromHours(-5)),ReturnEconomicResolutions.Refund,
                SalesReturnRefundMethods.Cash,"Validación de venta sin recaudo",[new(1,.25m,ReturnInventoryDispositions.Sellable)],workSession,null,reason);
            using var attempt = new HttpRequestMessage(HttpMethod.Post,"/api/commerce/v1/sales-returns/confirm")
            { Content = JsonContent.Create(unpaidRefund) };
            attempt.Headers.Add("Idempotency-Key",unpaidRefund.ReturnId.ToString("N"));
            using var rejected = await returns.SendAsync(attempt);
            Assert.Equal(HttpStatusCode.Conflict,rejected.StatusCode);
            Assert.Contains("efectivamente cobrado",await rejected.Content.ReadAsStringAsync());
        }
        using var scope=fixture.CreateScope();
        var accepted=await scope.ServiceProvider.GetRequiredService<ISalesReturnStore>().AcceptAsync(
            new(fixture.UserId,fixture.TenantId,fixture.BusinessId,new HashSet<string>{SalesReturnPermissionCodes.Create}),
            Guid.NewGuid().ToString("N"),new(Guid.NewGuid(),fixture.BusinessId,fixture.WarehouseId,sale.DocumentId,
                new DateTimeOffset(2026,11,18,12,0,0,TimeSpan.Zero),ReturnEconomicResolutions.CustomerCredit,null,
                "Devolución reservada",[new(1,.5m,ReturnInventoryDispositions.Sellable)],ReasonCode:reason),default);
        try
        {
            Assert.Equal(5950m,await ScalarAsync<decimal>("SELECT balance.AvailableAmount FROM dbo.Receivables debt CROSS APPLY accounting.ObligationAvailability(debt.BusinessId,N'Receivable',debt.ReceivableId,debt.OutstandingAmount,NULL) balance WHERE debt.ReceivableId=@Id",receivable));
            await using (var connection = new SqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
                await using var command = new SqlCommand("""
                    INSERT dbo.DocumentWithholdingSnapshots
                      (DocumentId,DocumentType,BusinessId,GrossAmount,WithholdingTotal,NetAmount,RecognizedAt)
                    VALUES (@ReturnId,N'SalesReturn',@BusinessId,5950,125,5825,SYSDATETIMEOFFSET());
                    SELECT balance.AvailableAmount
                    FROM dbo.Receivables debt
                    CROSS APPLY accounting.ObligationAvailability(debt.BusinessId,N'Receivable',
                      debt.ReceivableId,debt.OutstandingAmount,NULL) balance
                    WHERE debt.ReceivableId=@ReceivableId;
                    """, connection, transaction);
                command.Parameters.AddWithValue("@ReturnId", accepted.ReturnId);
                command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
                command.Parameters.AddWithValue("@ReceivableId", receivable);
                Assert.Equal(6075m, (decimal)(await command.ExecuteScalarAsync())!);
                await transaction.RollbackAsync();
            }
            Assert.Equal(11900m,await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Receivables WHERE ReceivableId=@Id",receivable));
            var attemptedPayment=Guid.NewGuid();
            using var request=new HttpRequestMessage(HttpMethod.Post,"/api/commerce/v1/receivable-payments/confirm"){
                Content=JsonContent.Create(new ConfirmCustomerPaymentRequest(attemptedPayment,fixture.BusinessId,customer,null,
                    new DateTimeOffset(2026,11,18,12,0,0,TimeSpan.Zero),"COP",null,[new(receivable,11900)],
                    [new("Cash",11900,PaymentMethodId:cash.PaymentMethodId,PaymentMethodVersion:cash.Version)], CostCenterId: fixture.BusinessId))};
            request.Headers.Add("Idempotency-Key",Guid.NewGuid().ToString("N"));
            using var response=await admin.SendAsync(request);
            Assert.True(response.StatusCode==HttpStatusCode.Conflict,await response.Content.ReadAsStringAsync());
            Assert.Equal(0,await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.CustomerPayments WHERE PaymentId=@Id",attemptedPayment));
        }
        finally
        {
            await scope.ServiceProvider.GetRequiredService<DocumentProcessingWorker>().ProcessOneAsync(
                new(accepted.MovementId,fixture.BusinessId,accepted.ReturnId,SalesReturnDocumentTypes.SalesReturn),default);
        }
        await AssertBalancedAsync(accepted.ReturnId);
        await scope.ServiceProvider.GetRequiredService<DocumentProcessingWorker>().ProcessOneAsync(
            new(accepted.MovementId,fixture.BusinessId,accepted.ReturnId,SalesReturnDocumentTypes.SalesReturn),default);
        Assert.Equal(5950m,await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Receivables WHERE ReceivableId=@Id",receivable));
        Assert.Equal(5950m,await ScalarAsync<decimal>("SELECT balance.AvailableAmount FROM dbo.Receivables debt CROSS APPLY accounting.ObligationAvailability(debt.BusinessId,N'Receivable',debt.ReceivableId,debt.OutstandingAmount,NULL) balance WHERE debt.ReceivableId=@Id",receivable));
        Assert.Equal(0,await CountAsync("CustomerCredits","SourceReturnId",accepted.ReturnId));
        Assert.Equal(1,await CountAsync("SalesReturnReceivableApplications","ReturnId",accepted.ReturnId));
        Assert.Equal(1,await CountAsync("AccountingEntries","SourceDocumentId",accepted.ReturnId));
        Assert.Equal(1,await CountAsync("InventoryMovements","DocumentId",accepted.ReturnId));
    }
}
