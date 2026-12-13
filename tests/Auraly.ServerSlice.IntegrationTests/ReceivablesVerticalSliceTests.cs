using System.Data;
using System.Net;
using System.Net.Http.Json;
using Auraly.Commerce.Accounting.Contracts;
using Auraly.Commerce.Accounting.Application;
using Auraly.Contracts.Authorization;
using Auraly.Contracts.Parties;
using Auraly.Contracts.Receivables;
using Auraly.Contracts.Sales;
using Auraly.Contracts.Returns;
using Auraly.Contracts.WorkSessions;
using Auraly.Commerce.Accounting.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
[Trait("EngineCertification", "Accounting")]
public sealed partial class ReceivablesVerticalSliceTests(ServerSliceFixture fixture)
{
    [Fact]
    public async Task Customer_collection_cannot_reserve_a_party_only_obligation()
    {
        var (customerId, userId, _) = await ConfigureAsync();
        using var client = fixture.CreateUserClient(userId, ReceivablesPermissionCodes.ManageCredit,
            ReceivablesPermissionCodes.RegisterPayment);
        var id = Guid.NewGuid();
        var date = new DateTimeOffset(2026, 8, 1, 9, 0, 0, TimeSpan.FromHours(-5));
        using (var imported = await client.PostAsJsonAsync("/api/commerce/v1/receivables/preexisting/import",
            new ImportPreexistingReceivablesRequest(fixture.BusinessId,
                [new(id, customerId, null, null, $"PARTY-{id:N}", date, date.AddDays(30), 1000m,
                    await AccountIdByCodeAsync("413595"), null)], CostCenterId: fixture.BusinessId)))
            Assert.True(imported.IsSuccessStatusCode, await imported.Content.ReadAsStringAsync());
        var originalPartySiteId = await ScalarAsync<Guid>(
            "SELECT PartySiteId FROM dbo.Receivables WHERE ReceivableId=@Id", id);

        // Represents an employee/other-party position, which has no customer role.
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await ExecuteAsync(connection, null, """
                UPDATE dbo.Receivables SET CustomerId=NULL,PartySiteId=NULL,PartyId=@PartyId
                WHERE ReceivableId=@Id;
                """, new("@Id", id), new("@PartyId", fixture.SupplierPartyId));
        }
        try
        {
            var payment = new ConfirmCustomerPaymentRequest(Guid.NewGuid(), fixture.BusinessId, customerId,
                null, date.AddDays(1), "COP", null, [new(id, 100m)], [new("Cash", 100m, 100m)], CostCenterId: fixture.BusinessId);
            using var rejected = await SendAsync(client, "/api/commerce/v1/receivable-payments/confirm", payment,
                payment.PaymentId.ToString("N"));
            Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
            Assert.Contains("no corresponde al cliente", await rejected.Content.ReadAsStringAsync());
            Assert.Equal(1000m, await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Receivables WHERE ReceivableId=@Id", id));
            foreach (var table in new[] { "CustomerPayments", "CustomerPaymentTenders", "CustomerPaymentApplications" })
                Assert.Equal(0, await CountAsync(table, "PaymentId", payment.PaymentId));
            foreach (var table in new[] { "AccountingSourceDocuments", "AccountingPostingJobs", "AccountingEntries", "ReceivableTransactions" })
                Assert.Equal(0, await CountAsync(table, "SourceDocumentId", payment.PaymentId));
        }
        finally
        {
            await using var connection = new SqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await ExecuteAsync(connection, null, """
                UPDATE dbo.Receivables SET CustomerId=@CustomerId,PartySiteId=@PartySiteId,PartyId=NULL
                WHERE ReceivableId=@Id;
                """, new("@Id", id), new("@CustomerId", customerId),
                new("@PartySiteId", originalPartySiteId));
        }
    }

    [Fact]
    public async Task Direct_adjustment_and_assisted_collection_share_the_same_available_balance()
    {
        var (customerId, userId, _) = await ConfigureAsync();
        using var client = fixture.CreateUserClient(userId, ReceivablesPermissionCodes.Read,
            ReceivablesPermissionCodes.ManageCredit, ReceivablesPermissionCodes.RegisterPayment,
            AccountingPermissionCodes.Read, AccountingPermissionCodes.Retry);
        var id = Guid.NewGuid();
        var accountId = await AccountIdByCodeAsync("413595");
        var date = new DateTimeOffset(2026, 8, 1, 9, 0, 0, TimeSpan.FromHours(-5));
        using (var imported = await client.PostAsJsonAsync("/api/commerce/v1/receivables/preexisting/import",
            new ImportPreexistingReceivablesRequest(fixture.BusinessId,
                [new(id, customerId, null, null, $"RES-{id:N}", date, date.AddDays(30), 1000m, accountId, null)], CostCenterId: fixture.BusinessId)))
            Assert.True(imported.IsSuccessStatusCode, await imported.Content.ReadAsStringAsync());

        using var scope = fixture.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IAccountingStore>();
        var user = new AccountingUserIdentity(userId, fixture.TenantId, fixture.BusinessId,
            new HashSet<string> { AccountingPermissionCodes.Read, AccountingPermissionCodes.ManualSend });
        var adjustment = new ConfirmAccountAdjustmentRequest(Guid.NewGuid(), fixture.BusinessId,
            "Receivable", id, "Decrease", 700m, accountId, fixture.BusinessId, date.AddDays(1), "ACCOUNT_ADJUSTMENT", "Reserva del ajuste");
        await store.ConfirmAccountAdjustmentAsync(user, adjustment, CancellationToken.None);
        await Assert.ThrowsAsync<AccountingConflictException>(() => store.ConfirmAccountAdjustmentAsync(user,
            adjustment with { AdjustmentId = Guid.NewGuid() }, CancellationToken.None));

        var payment = new ConfirmCustomerPaymentRequest(Guid.NewGuid(), fixture.BusinessId, customerId,
            null, date.AddDays(1), "COP", "Abono asistido", [new(id, 700m)], [new("Cash", 700m, 700m)], CostCenterId: fixture.BusinessId);
        using (var rejected = await SendAsync(client, "/api/commerce/v1/receivable-payments/confirm", payment, payment.PaymentId.ToString("N")))
            Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Equal(0, await CountAsync("CustomerPayments", "PaymentId", payment.PaymentId));
        var partial = payment with { PaymentId = Guid.NewGuid(), Allocations = [new(id, 300m)], Payments = [new("Cash", 300m, 300m)] };
        using (var accepted = await SendAsync(client, "/api/commerce/v1/receivable-payments/confirm", partial, partial.PaymentId.ToString("N")))
            Assert.True(accepted.IsSuccessStatusCode, await accepted.Content.ReadAsStringAsync());
        Assert.Equal(700m, await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Receivables WHERE ReceivableId=@Id", id));
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var posted = await client.PostAsync($"/api/commerce/v1/accounting/postings/{adjustment.AdjustmentId}/retry", null);
            Assert.True(posted.IsSuccessStatusCode, await posted.Content.ReadAsStringAsync());
        }
        Assert.Equal(0m, await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Receivables WHERE ReceivableId=@Id", id));
        Assert.Equal(1, await CountAsync("ReceivableTransactions", "SourceDocumentId", adjustment.AdjustmentId));
        Assert.Equal(1, await CountAsync("AccountingEntries", "SourceDocumentId", adjustment.AdjustmentId));
    }

    [Fact]
    public async Task Adjustments_reopen_a_paid_balance_and_preserve_settlement_status_without_repeating_effects()
    {
        var (customerId, userId, _) = await ConfigureAsync();
        using var client = fixture.CreateUserClient(userId, ReceivablesPermissionCodes.Read,
            ReceivablesPermissionCodes.ManageCredit, ReceivablesPermissionCodes.RegisterPayment,
            AccountingPermissionCodes.Read, AccountingPermissionCodes.ManualCreate, AccountingPermissionCodes.ManualSend);
        var id = Guid.NewGuid();
        var accountId = await AccountIdByCodeAsync("413595");
        var date = new DateTimeOffset(2026, 8, 1, 9, 0, 0, TimeSpan.FromHours(-5));
        using (var imported = await client.PostAsJsonAsync("/api/commerce/v1/receivables/preexisting/import",
            new ImportPreexistingReceivablesRequest(fixture.BusinessId,
                [new(id, customerId, null, null, $"STATUS-{id:N}", date, date.AddDays(30), 1000m, accountId, null)], CostCenterId: fixture.BusinessId)))
            Assert.True(imported.IsSuccessStatusCode, await imported.Content.ReadAsStringAsync());

        async Task AssertBalanceAsync(decimal amount, string status)
        {
            Assert.Equal(amount, await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Receivables WHERE ReceivableId=@Id", id));
            Assert.Equal(status, await ScalarAsync<string>("SELECT Status FROM dbo.Receivables WHERE ReceivableId=@Id", id));
        }

        async Task AdjustAsync(string direction, decimal amount, decimal expected, string status)
        {
            var adjustment = new ConfirmAccountAdjustmentRequest(Guid.NewGuid(), fixture.BusinessId,
                "Receivable", id, direction, amount, accountId, fixture.BusinessId, date.AddDays(1), "ACCOUNT_ADJUSTMENT", "Ajuste de saldo trazable");
            using var writes = new InventoryBalanceProcessingTests.CommandCounter(
                new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog,
                commandFilter: command => command.CommandText.Contains("JOIN @PortfolioChanges change", StringComparison.Ordinal));
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var response = await client.PostAsJsonAsync("/api/commerce/v1/accounting/manual/account-adjustments", adjustment);
                Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            }
            Assert.Equal(1, writes.Count);
            Assert.Equal(1, await CountAsync("ReceivableTransactions", "SourceDocumentId", adjustment.AdjustmentId));
            Assert.Equal(1, await CountAsync("AccountingEntries", "SourceDocumentId", adjustment.AdjustmentId));
            await AssertBalanceAsync(expected, status);
        }

        await AdjustAsync("Increase", 500m, 1500m, "Open");
        var payment = new ConfirmCustomerPaymentRequest(Guid.NewGuid(), fixture.BusinessId, customerId,
            null, date.AddDays(1), "COP", "Abono a saldo ajustado", [new(id, 100m)], [new("Cash", 100m, 100m)], CostCenterId: fixture.BusinessId);
        using (var response = await SendAsync(client, "/api/commerce/v1/receivable-payments/confirm", payment, payment.PaymentId.ToString("N")))
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        await AssertBalanceAsync(1400m, "PartiallyPaid");
        await AdjustAsync("Decrease", 1400m, 0m, "Paid");
        await AdjustAsync("Increase", 100m, 100m, "PartiallyPaid");
        await AdjustAsync("Increase", 900m, 1000m, "Open");

        var invalid = new ConfirmAccountAdjustmentRequest(Guid.NewGuid(), fixture.BusinessId, "Receivable", id,
            "Decrease", 1001m, accountId, fixture.BusinessId, date.AddDays(1), "ACCOUNT_ADJUSTMENT", "No puede exceder el saldo");
        using (var response = await client.PostAsJsonAsync("/api/commerce/v1/accounting/manual/account-adjustments", invalid))
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(0, await CountAsync("ReceivableTransactions", "SourceDocumentId", invalid.AdjustmentId));
        await AssertBalanceAsync(1000m, "Open");
    }

    [Fact]
    public async Task Report_ages_outstanding_by_local_due_day_before_pagination()
    {
        var (customerId, userId, _) = await ConfigureAsync();
        using var client = fixture.CreateUserClient(userId,
            ReceivablesPermissionCodes.Read, ReceivablesPermissionCodes.ManageCredit);
        var cutoff = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(-5)).DateTime);
        var counterpart = await AccountIdByCodeAsync("413595");
        var dueDays = new[] { 0, 1, 30, 31, 60, 61, 90, 91 };
        var entries = dueDays.Select(days =>
        {
            var due = cutoff.AddDays(-days);
            var issued = due.AddDays(-1);
            var id = Guid.NewGuid();
            return new PreexistingReceivableItemRequest(id, null, ServerSliceFixture.UniqueNit(customerId), null,
                $"AGE-{days}-{id:N}", new DateTimeOffset(issued.ToDateTime(new TimeOnly(9, 0)), TimeSpan.FromHours(-5)),
                new DateTimeOffset(due.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(-5)),
                1_000m, counterpart, null);
        }).ToArray();
        using (var commands = new InventoryBalanceProcessingTests.CommandCounter(
                   new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog))
        using (var response = await client.PostAsJsonAsync("/api/commerce/v1/receivables/preexisting/import",
                   new ImportPreexistingReceivablesRequest(fixture.BusinessId, entries, CostCenterId: fixture.BusinessId)))
            Assert.True(response.StatusCode == HttpStatusCode.Accepted,
                $"{await response.Content.ReadAsStringAsync()}\nÚltimo comando SQL: {commands.LastCommandText}");

        var (secondCustomer,_,_) = await ConfigureAsync();
        var future = new PreexistingReceivableItemRequest(Guid.NewGuid(), null, ServerSliceFixture.UniqueNit(secondCustomer), null,
            $"AGE-future-{secondCustomer:N}",new DateTimeOffset(cutoff.AddDays(-5).ToDateTime(new TimeOnly(23,30)),TimeSpan.FromHours(-5)),
            new DateTimeOffset(cutoff.AddDays(3).ToDateTime(TimeOnly.MinValue),TimeSpan.FromHours(-5)),1_000m,counterpart,null);
        using (var response = await client.PostAsJsonAsync("/api/commerce/v1/receivables/preexisting/import",
                   new ImportPreexistingReceivablesRequest(fixture.BusinessId,[future], CostCenterId: fixture.BusinessId)))
            Assert.True(response.StatusCode == HttpStatusCode.Accepted,await response.Content.ReadAsStringAsync());

        var report = await client.GetFromJsonAsync<ReceivablesReportPage>(
            $"/api/commerce/v1/receivables/report?page=1&pageSize=3&consolidated=false&cutoff={cutoff:yyyy-MM-dd}&customerId={customerId:D}");
        Assert.NotNull(report);
        Assert.Equal(8, report.TotalCount);
        Assert.Equal(1_000m, report.TotalNotDue);
        Assert.Equal(2_000m, report.TotalOverdue1To30);
        Assert.Equal(2_000m, report.TotalOverdue31To60);
        Assert.Equal(2_000m, report.TotalOverdue61To90);
        Assert.Equal(1_000m, report.TotalOverdueOver90);
        Assert.Equal(7_000m, report.TotalOverdue);
        Assert.Equal(3, report.Items.Count);
        Assert.All(report.Items, item =>
        {
            Assert.Equal("Dirección principal",item.Address);
            Assert.False(string.IsNullOrWhiteSpace(item.City));
            Assert.Equal("Cliente crédito E2E",item.LegalName);
            Assert.Equal(1,item.TermDays);
            Assert.Equal(item.AgeDays - 1,item.DaysPastDue);
            Assert.Equal(8,item.GroupTotals!.InvoiceCount);
            Assert.Equal(8_000m,item.GroupTotals.OutstandingAmount);
        });

        var baseUrl = $"/api/commerce/v1/receivables/report?page=1&pageSize=1&consolidated=false&includeApplications=false&cutoff={cutoff:yyyy-MM-dd}&customerId={customerId:D}";
        var range = $"&minimumAgeDays=31&maximumAgeDays=32&minimumDaysPastDue=30&maximumDaysPastDue=31&issuedFrom={cutoff.AddDays(-32):yyyy-MM-dd}&issuedTo={cutoff.AddDays(-31):yyyy-MM-dd}";
        var filtered = (await client.GetFromJsonAsync<ReceivablesReportPage>(baseUrl + range))!;
        Assert.Equal(2,filtered.TotalCount);
        Assert.Equal(2_000m,filtered.TotalOutstanding);
        var first = Assert.Single(filtered.Items);
        Assert.Equal(2,first.GroupTotals!.InvoiceCount);
        Assert.Equal(2_000m,first.GroupTotals.OutstandingAmount);
        Assert.InRange(first.DaysPastDue!.Value,30,31);
        var second = (await client.GetFromJsonAsync<ReceivablesReportPage>((baseUrl + range).Replace("page=1&", "page=2&")))!;
        Assert.NotEqual(first.ReceivableId,Assert.Single(second.Items).ReceivableId);
        Assert.Equal(filtered.TotalOutstanding,second.TotalOutstanding);
        var exact = (await client.GetFromJsonAsync<ReceivablesReportPage>(baseUrl + $"&documentNumber={entries[0].DocumentNumber}"))!;
        Assert.Equal(entries[0].ReceivableId,Assert.Single(exact.Items).ReceivableId);
        Assert.Equal(1,exact.TotalCount);
        var withoutCustomer = (await client.GetFromJsonAsync<ReceivablesReportPage>(
            baseUrl.Replace($"&customerId={customerId:D}", "").Replace("pageSize=1&","pageSize=100&") + "&search=AGE-"))!;
        Assert.Equal(9,withoutCustomer.TotalCount);
        Assert.Equal(9_000m,withoutCustomer.TotalOutstanding);
        Assert.Equal(2,withoutCustomer.Items.Select(item=>item.CustomerId).Distinct().Count());
        var futureRow = Assert.Single(withoutCustomer.Items,item=>item.CustomerId == secondCustomer);
        Assert.Equal(8,futureRow.TermDays); Assert.Equal(5,futureRow.AgeDays); Assert.Equal(-3,futureRow.DaysPastDue);
        Assert.Equal(1_000m,futureRow.NotDueAmount);
        var futureFilter = (await client.GetFromJsonAsync<ReceivablesReportPage>(
            baseUrl.Replace($"&customerId={customerId:D}", "") + $"&minimumDaysPastDue=-3&maximumDaysPastDue=-3&search=AGE-&issuedFrom={cutoff.AddDays(-5):yyyy-MM-dd}&issuedTo={cutoff.AddDays(-5):yyyy-MM-dd}"))!;
        Assert.Equal(future.ReceivableId,Assert.Single(futureFilter.Items).ReceivableId);
        var oldest = (await client.GetFromJsonAsync<ReceivablesReportPage>(baseUrl + "&sortBy=daysPastDue&sortDirection=desc"))!;
        Assert.Equal(91,Assert.Single(oldest.Items).DaysPastDue);
        foreach (var invalid in new[] { "&minimumAgeDays=-1", "&minimumAgeDays=10&maximumAgeDays=1",
            "&minimumDaysPastDue=5&maximumDaysPastDue=-1", "&maximumDaysPastDue=2147483647",
            $"&issuedFrom={cutoff.AddDays(1):yyyy-MM-dd}" })
        {
            using var response = await client.GetAsync(baseUrl + invalid);
            Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);
        }
    }

    [Fact]
    public async Task Preexisting_portfolio_is_created_without_a_sale_and_posts_through_accounting()
    {
        var (customerId,userId,partySiteId)=await ConfigureAsync();
        using var client=fixture.CreateUserClient(userId,
            ReceivablesPermissionCodes.Read,ReceivablesPermissionCodes.ManageCredit);
        var receivableId=Guid.NewGuid();
        var counterpart=await AccountIdByCodeAsync("413595");
        var request=new ImportPreexistingReceivablesRequest(fixture.BusinessId,
            [new PreexistingReceivableItemRequest(receivableId,null,ServerSliceFixture.UniqueNit(customerId),null,
                $"OPEN-{receivableId:N}",new DateTimeOffset(2026,8,1,9,0,0,TimeSpan.FromHours(-5)),
                new DateTimeOffset(2026,9,1,9,0,0,TimeSpan.FromHours(-5)),125_000m,counterpart,
                "Saldo inicial del cliente")], CostCenterId: fixture.BusinessId);

        using var response=await client.PostAsJsonAsync(
            "/api/commerce/v1/receivables/preexisting/import",request);
        Assert.True(response.StatusCode==HttpStatusCode.Accepted,
            await response.Content.ReadAsStringAsync());
        var accepted=await response.Content.ReadFromJsonAsync<ImportPreexistingReceivablesAcceptance>();
        Assert.Equal(receivableId,Assert.Single(accepted!.ReceivableIds));
        Assert.Equal(125_000m,await ScalarAsync<decimal>(
            "SELECT OutstandingAmount FROM dbo.Receivables WHERE ReceivableId=@Id",receivableId));
        Assert.Equal(customerId,await NullableGuidAsync(
            "SELECT CustomerId FROM dbo.Receivables WHERE ReceivableId=@Id",receivableId));
        Assert.Equal(partySiteId,await NullableGuidAsync(
            "SELECT PartySiteId FROM dbo.Receivables WHERE ReceivableId=@Id",receivableId));
        Assert.Equal(ReceivablesDocumentTypes.PreexistingReceivable,await ScalarAsync<string>(
            "SELECT SourceDocumentType FROM dbo.Receivables WHERE ReceivableId=@Id",receivableId));
        Assert.Equal(0,await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.SalesDocuments WHERE DocumentId=@Id",receivableId));
        Assert.Equal(1,await CountAsync("AccountingEntries","SourceDocumentId",receivableId));

        var cutoff = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd");
        var report = await client.GetFromJsonAsync<ReceivablesReportPage>(
            $"/api/commerce/v1/receivables/report?page=1&pageSize=20&consolidated=false&cutoff={cutoff}&customerId={customerId:D}&partySiteId={partySiteId:D}");
        var reported = Assert.Single(report!.Items, item => item.ReceivableId == receivableId);
        Assert.Equal(125_000m, reported.OutstandingAmount);
        Assert.Equal(reported.OutstandingAmount, reported.NotDueAmount + reported.Overdue1To30Amount +
            reported.Overdue31To60Amount + reported.Overdue61To90Amount + reported.OverdueOver90Amount);
        Assert.Equal(report.TotalOutstanding, report.TotalNotDue + report.TotalOverdue1To30 +
            report.TotalOverdue31To60 + report.TotalOverdue61To90 + report.TotalOverdueOver90);
        Assert.Equal(report.TotalOverdue, report.TotalOverdue1To30 + report.TotalOverdue31To60 +
            report.TotalOverdue61To90 + report.TotalOverdueOver90);
        Assert.Empty(reported.Applications!);
        var registeredAfterIssue = await client.GetFromJsonAsync<ReceivablesReportPage>(
            $"/api/commerce/v1/receivables/report?page=1&pageSize=20&consolidated=false&cutoff={cutoff}&customerId={customerId:D}&from=2026-09-30&to={cutoff}");
        Assert.Contains(registeredAfterIssue!.Items, item => item.ReceivableId == receivableId);
        var consolidatedReport = await client.GetFromJsonAsync<ReceivablesReportPage>(
            $"/api/commerce/v1/receivables/report?page=1&pageSize=20&consolidated=true&cutoff={cutoff}&customerId={customerId:D}&partySiteId={partySiteId:D}");
        Assert.Contains(consolidatedReport!.Items, item => item.CustomerId == customerId &&
            item.PartySiteId == partySiteId && item.OutstandingAmount >= 125_000m);
        Assert.All(consolidatedReport.Items, item => Assert.Equal(item.OutstandingAmount,
            item.NotDueAmount + item.Overdue1To30Amount + item.Overdue31To60Amount +
            item.Overdue61To90Amount + item.OverdueOver90Amount));

        using var replay=await client.PostAsJsonAsync(
            "/api/commerce/v1/receivables/preexisting/import",request);
        Assert.Equal(HttpStatusCode.Accepted,replay.StatusCode);
        Assert.Equal(1,await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.Receivables WHERE ReceivableId=@Id",receivableId));
        Assert.Equal(1,await CountAsync("AccountingEntries","SourceDocumentId",receivableId));

        var changed=request with { Items=[Assert.Single(request.Items) with { Amount=126_000m }] };
        using var changedResponse=await client.PostAsJsonAsync(
            "/api/commerce/v1/receivables/preexisting/import",changed);
        Assert.Equal(HttpStatusCode.Conflict,changedResponse.StatusCode);

        var validId=Guid.NewGuid();
        var invalidId=Guid.NewGuid();
        var batch=new ImportPreexistingReceivablesRequest(fixture.BusinessId,
            [new PreexistingReceivableItemRequest(validId,null,ServerSliceFixture.UniqueNit(customerId),null,
                $"OPEN-{validId:N}",new DateTimeOffset(2026,8,1,9,0,0,TimeSpan.FromHours(-5)),
                new DateTimeOffset(2026,9,1,9,0,0,TimeSpan.FromHours(-5)),25_000m,counterpart,null),
             new PreexistingReceivableItemRequest(invalidId,null,"CLIENTE-INEXISTENTE",null,
                $"OPEN-{invalidId:N}",new DateTimeOffset(2026,8,1,9,0,0,TimeSpan.FromHours(-5)),
                new DateTimeOffset(2026,9,1,9,0,0,TimeSpan.FromHours(-5)),30_000m,counterpart,null)], CostCenterId: fixture.BusinessId);
        using var rejected=await client.PostAsJsonAsync(
            "/api/commerce/v1/receivables/preexisting/import",batch);
        Assert.Equal(HttpStatusCode.BadRequest,rejected.StatusCode);
        Assert.Equal(0,await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.Receivables WHERE ReceivableId=@Id",validId));

        var duplicateNumber=$"DUP-{Guid.NewGuid():N}";
        var duplicateBatch=new ImportPreexistingReceivablesRequest(fixture.BusinessId,
            [new PreexistingReceivableItemRequest(Guid.NewGuid(),null,ServerSliceFixture.UniqueNit(customerId),null,
                duplicateNumber,new DateTimeOffset(2026,8,1,9,0,0,TimeSpan.FromHours(-5)),
                new DateTimeOffset(2026,9,1,9,0,0,TimeSpan.FromHours(-5)),10_000m,counterpart,null),
             new PreexistingReceivableItemRequest(Guid.NewGuid(),null,ServerSliceFixture.UniqueNit(customerId),null,
                duplicateNumber,new DateTimeOffset(2026,8,1,9,0,0,TimeSpan.FromHours(-5)),
                new DateTimeOffset(2026,9,1,9,0,0,TimeSpan.FromHours(-5)),20_000m,counterpart,null)], CostCenterId: fixture.BusinessId);
        using var duplicate=await client.PostAsJsonAsync(
            "/api/commerce/v1/receivables/preexisting/import",duplicateBatch);
        Assert.Equal(HttpStatusCode.BadRequest,duplicate.StatusCode);
    }

    [Fact]
    public async Task Credit_receivables_keep_the_selected_site_and_share_the_customer_balance()
    {
        var (customerId, userId, northSiteId, centerSiteId) = await ConfigureWithSitesAsync();
        using var client = fixture.CreateUserClient(userId,
            CommercePermissionCodes.SalesCreate,
            ReceivablesPermissionCodes.Read,
            ReceivablesPermissionCodes.ManageCredit);
        using (var profile = await client.PutAsJsonAsync(
                   $"/api/commerce/v1/customers/{customerId:D}/credit",
                   new UpdateCustomerCreditProfileRequest(
                       fixture.BusinessId, 500_000m, 30, true)))
            profile.EnsureSuccessStatusCode();

        var workSession = await fixture.OpenWorkSessionAsync(client);
        var context = new OnlineSalesDraftContext(
            fixture.BusinessId, fixture.WarehouseId, workSession.WorkSessionId);
        using (var search = await client.PostAsJsonAsync(
                   "/api/commerce/v1/pos/drafts/customers/search",
                   new SearchOnlineSalesRequest(context, $"Norte {northSiteId:N}")))
        {
            search.EnsureSuccessStatusCode();
            var page = await search.Content.ReadFromJsonAsync<OnlineSalesCustomerPage>();
            var item = Assert.Single(page!.Items);
            Assert.Equal(northSiteId, item.PartySiteId);
            Assert.Equal("Sede Norte", item.PartySiteName);
        }

        decimal expectedOutstanding = 0;
        foreach (var siteId in new[] { northSiteId, centerSiteId })
        {
            var draft = await CaptureAsync(client,
                await OpenDraftAsync(client, workSession.WorkSessionId));
            var selection = await SelectCustomerAsync(client, draft, customerId, siteId);
            var sale = await CompleteAsync(client, selection.Draft,
                new CompleteOnlineSalesDraftRequest(
                    selection.Draft.Version, [],
                    new OnlineSalesCreditTerms(selection.Draft.PayableAmount),
                    DocumentType: PosSaleDocumentTypes.Receipt, CostCenterId: fixture.BusinessId),
                $"site-credit-{siteId:N}-{Guid.NewGuid():N}");
            expectedOutstanding += selection.Draft.PayableAmount;
            Assert.Equal(siteId, await NullableGuidAsync(
                "SELECT PartySiteId FROM dbo.Receivables WHERE SourceDocumentId=@Id",
                sale.Receipt.DocumentId));
            Assert.Equal(siteId, await NullableGuidAsync(
                "SELECT CustomerPartySiteId FROM dbo.SalesDocuments WHERE DocumentId=@Id",
                sale.Receipt.DocumentId));
        }

        using var listResponse = await client.GetAsync(
            "/api/commerce/v1/receivables?page=1&pageSize=20&search=Sede%20Norte");
        listResponse.EnsureSuccessStatusCode();
        var receivables = await listResponse.Content.ReadFromJsonAsync<ReceivablePage>();
        var north = Assert.Single(receivables!.Items);
        Assert.Equal(northSiteId, north.PartySiteId);
        Assert.Equal("Sede Norte", north.PartySiteName);
        Assert.Equal(2, await ScalarAsync<int>("""
            SELECT COUNT(*) FROM dbo.Receivables
            WHERE CustomerId=@Id AND PartySiteId IS NOT NULL
              AND Status IN(N'Open',N'PartiallyPaid')
            """, customerId));
        var bySite = await client.GetFromJsonAsync<CustomerPortfolioPage>(
            $"/api/commerce/v1/receivables/customers?page=1&pageSize=20&customerId={customerId:D}");
        var siteRows = bySite!.Items.Where(item => item.CustomerId == customerId).ToArray();
        Assert.Equal(2, siteRows.Length);
        Assert.All(siteRows, item => Assert.Equal(1, item.InvoiceCount));
        Assert.Equal(2, bySite.TotalInvoiceCount);
        Assert.Equal(new[] { "Sede Centro", "Sede Norte" }, siteRows.Select(item => item.PartySiteName).ToArray());
        Assert.Contains(siteRows, item => item.PartySiteId == northSiteId);
        Assert.Contains(siteRows, item => item.PartySiteId == centerSiteId);
        Assert.Equal(expectedOutstanding, siteRows.Sum(item => item.OutstandingAmount));
        var reportCutoff = DateOnly.FromDateTime(DateTime.UtcNow);
        var reportFirst = await client.GetFromJsonAsync<ReceivablesReportPage>(
            $"/api/commerce/v1/receivables/report?page=1&pageSize=1&consolidated=true&cutoff={reportCutoff:yyyy-MM-dd}&customerId={customerId:D}&sortBy=name&sortDirection=asc");
        var reportSecond = await client.GetFromJsonAsync<ReceivablesReportPage>(
            $"/api/commerce/v1/receivables/report?page=2&pageSize=1&consolidated=true&cutoff={reportCutoff:yyyy-MM-dd}&customerId={customerId:D}&sortBy=name&sortDirection=asc");
        Assert.Equal(2, reportFirst!.TotalCount);
        Assert.Equal(2, reportFirst.TotalPages);
        Assert.NotEqual(Assert.Single(reportFirst.Items).PartySiteId, Assert.Single(reportSecond!.Items).PartySiteId);
        Assert.Equal(expectedOutstanding, reportFirst.TotalOutstanding);
        var searchedReport = await client.GetFromJsonAsync<ReceivablesReportPage>(
            $"/api/commerce/v1/receivables/report?page=1&pageSize=20&consolidated=false&cutoff={reportCutoff:yyyy-MM-dd}&customerId={customerId:D}&search=Sede%20Norte");
        Assert.All(searchedReport!.Items, item => Assert.Equal(northSiteId, item.PartySiteId));
        Assert.Equal(1, searchedReport.TotalCount);
        var printedDetail = await client.GetStringAsync(
            $"/api/commerce/v1/receivables/report/print?consolidated=false&cutoff={reportCutoff:yyyy-MM-dd}&customerId={customerId:D}&search=Sede%20Norte");
        Assert.Contains("class=\"party-head\"", printedDetail);
        Assert.Contains("Abonos aplicados", printedDetail);
        Assert.Contains("Sede Norte", printedDetail);
        Assert.DoesNotContain("Sede Centro", printedDetail);
        using (var badSort = await client.GetAsync(
                   $"/api/commerce/v1/receivables/report?page=1&pageSize=20&consolidated=true&cutoff={reportCutoff:yyyy-MM-dd}&sortBy=sql"))
            Assert.Equal(HttpStatusCode.BadRequest, badSort.StatusCode);
        var ascending = await client.GetFromJsonAsync<ReceivablePage>(
            $"/api/commerce/v1/receivables?page=1&pageSize=2&customerId={customerId:D}&sortBy=documentNumber&sortDirection=asc");
        var descending = await client.GetFromJsonAsync<ReceivablePage>(
            $"/api/commerce/v1/receivables?page=1&pageSize=2&customerId={customerId:D}&sortBy=documentNumber&sortDirection=desc");
        Assert.Equal(ascending!.Items.Select(item => item.ReceivableId).Reverse(),
            descending!.Items.Select(item => item.ReceivableId));
        using (var invalidSort = await client.GetAsync(
                   "/api/commerce/v1/receivables?page=1&pageSize=2&sortBy=sql"))
            Assert.Equal(HttpStatusCode.BadRequest, invalidSort.StatusCode);
        var siteOptions = await client.GetFromJsonAsync<PartySiteRoleOptionPage>(
            $"/api/commerce/v1/portfolio/parties/site-options?page=1&pageSize=20&role=Customer&search={ServerSliceFixture.UniqueNit(customerId)}");
        Assert.Equal(3, siteOptions!.Items.Count(item => item.RoleId == customerId));
        var northOnly = await client.GetFromJsonAsync<CustomerPortfolioPage>(
            $"/api/commerce/v1/receivables/customers?page=1&pageSize=20&customerId={customerId:D}&partySiteId={northSiteId:D}");
        Assert.Equal(northSiteId, Assert.Single(northOnly!.Items).PartySiteId);
        var northInvoices = await client.GetFromJsonAsync<ReceivablePage>(
            $"/api/commerce/v1/receivables?page=1&pageSize=20&customerId={customerId:D}&partySiteId={northSiteId:D}");
        Assert.All(northInvoices!.Items, item => Assert.Equal(northSiteId, item.PartySiteId));
        using var profileResponse = await client.GetAsync(
            $"/api/commerce/v1/customers/{customerId:D}/credit");
        profileResponse.EnsureSuccessStatusCode();
        var consolidated = await profileResponse.Content.ReadFromJsonAsync<CustomerCreditProfile>();
        Assert.Equal(expectedOutstanding, consolidated!.OutstandingAmount);
        Assert.Equal(500_000m - expectedOutstanding, consolidated.AvailableCredit);
    }

    [Fact]
    public async Task Customer_site_search_matches_full_name_without_accents()
    {
        var (customerId, userId, _, _) = await ConfigureWithSitesAsync();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, null, """
            UPDATE party SET DisplayName=N'Adrián Jiménez',LegalName=N'Adrián Jiménez',
              FirstName=N'Adrián',LastName=N'Jiménez'
            FROM dbo.Parties party JOIN dbo.Customers customer ON customer.PartyId=party.PartyId
            WHERE customer.CustomerId=@CustomerId;
            """, new SqlParameter("@CustomerId", customerId));
        using var client = fixture.CreateUserClient(userId, ReceivablesPermissionCodes.Read);
        foreach (var search in new[] { "Adrian J", "Adrian Jimenez" })
        {
            var options = await client.GetFromJsonAsync<PartySiteRoleOptionPage>(
                $"/api/commerce/v1/portfolio/parties/site-options?role=Customer&page=1&pageSize=10&search={Uri.EscapeDataString(search)}");
            Assert.Equal(3, options!.Items.Count(item => item.RoleId == customerId));
        }
    }

    [Fact]
    public async Task Commercial_receipt_credit_and_collection_work_without_accounting_and_are_not_posted_retroactively()
    {
        var (customerId, userId, partySiteId) = await ConfigureAsync();
        using var client = fixture.CreateUserClient(userId,
            CommercePermissionCodes.SalesCreate,
            ReceivablesPermissionCodes.Read,
            ReceivablesPermissionCodes.ManageCredit,
            ReceivablesPermissionCodes.RegisterPayment,
            SalesReturnPermissionCodes.Read,
            SalesReturnPermissionCodes.Create,
            SalesReturnPermissionCodes.Confirm);
        client.Timeout = TimeSpan.FromSeconds(60);
        using (var profile = await client.PutAsJsonAsync(
                   $"/api/commerce/v1/customers/{customerId:D}/credit",
                   new UpdateCustomerCreditProfileRequest(
                       fixture.BusinessId, 500_000m, 30, true)))
            profile.EnsureSuccessStatusCode();

        var originalAccounting = await DisableAccountingAsync();
        var accountingRestored = false;
        try
        {
            var workSession = await fixture.OpenWorkSessionAsync(client);
            var cashDraft = await CaptureAsync(client,
                await OpenDraftAsync(client, workSession.WorkSessionId));
            var cashSale = await CompleteAsync(client, cashDraft,
                new CompleteOnlineSalesDraftRequest(
                    cashDraft.Version,
                    [new OnlineSalesPayment("Cash", cashDraft.PayableAmount, null)],
                    DocumentType: PosSaleDocumentTypes.Receipt, CostCenterId: fixture.BusinessId),
                $"commercial-cash-control-{Guid.NewGuid():N}");
            await AssertCommercialOnlyProcessingAsync(cashSale.Receipt.DocumentId);
            Assert.Equal(1, await ScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.WorkSessionMovements WHERE DocumentId=@Id AND MovementType=N'SalePayment'",
                cashSale.Receipt.DocumentId));
            Assert.Equal("Completed", await ScalarAsync<string>(
                "SELECT Status FROM dbo.DocumentProcessingJobs WHERE DocumentId=@Id",
                cashSale.Receipt.DocumentId));

            var draft = await CaptureAsync(client,
                await OpenDraftAsync(client, workSession.WorkSessionId));
            var selection = await SelectCustomerAsync(client, draft, customerId, partySiteId);
            var sale = await CompleteAsync(client, selection.Draft,
                new CompleteOnlineSalesDraftRequest(
                    selection.Draft.Version, [],
                    new OnlineSalesCreditTerms(selection.Draft.PayableAmount),
                    DocumentType: PosSaleDocumentTypes.Receipt, CostCenterId: fixture.BusinessId),
                $"commercial-credit-{Guid.NewGuid():N}");

            Assert.Equal(PosSaleDocumentTypes.Receipt, sale.Receipt.DocumentType);
            var receivable = await ReadReceivableAsync(sale.Receipt.DocumentId);
            Assert.Equal(sale.Receipt.PayableAmount, receivable.OutstandingAmount);
            Assert.Equal(PosSaleDocumentTypes.Receipt, await ScalarAsync<string>(
                "SELECT SourceDocumentType FROM dbo.Receivables WHERE SourceDocumentId=@Id",
                sale.Receipt.DocumentId));
            await AssertCommercialOnlyProcessingAsync(sale.Receipt.DocumentId);

            var configuration = (await client.GetFromJsonAsync<PosAccountingSettlementConfiguration>(
                "/api/commerce/v1/accounting/settlement-configuration"))!;
            Assert.False(configuration.IsAccountingEnabled);
            Assert.NotNull(configuration.PaymentMethods);
            var cash = Assert.Single(configuration.PaymentMethods.Forms.Where(method =>
                method.Code == "Cash" && method.UseForReceipts));
            var partialAmount = decimal.Round(receivable.OriginalAmount * .4m, 4);
            var payment = new ConfirmCustomerPaymentRequest(
                Guid.NewGuid(), fixture.BusinessId, customerId,
                workSession.WorkSessionId, DateTimeOffset.UtcNow, "COP", "Abono sin contabilidad",
                [new CustomerPaymentAllocationRequest(
                    receivable.ReceivableId, partialAmount)],
                [new CustomerPaymentTenderRequest(cash.MethodCode,partialAmount,partialAmount,
                    PaymentMethodId:cash.PaymentMethodId,PaymentMethodVersion:cash.Version)], CostCenterId: fixture.BusinessId);
            var paymentKey = $"commercial-payment-{payment.PaymentId:N}";
            using (var response = await SendAsync(client,
                       "/api/commerce/v1/receivable-payments/confirm", payment, paymentKey))
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

            Assert.Equal(receivable.OriginalAmount - partialAmount,
                await ScalarAsync<decimal>(
                    "SELECT OutstandingAmount FROM dbo.Receivables WHERE ReceivableId=@Id",
                    receivable.ReceivableId));
            Assert.Equal("Processed", await ScalarAsync<string>(
                "SELECT Status FROM dbo.CustomerPayments WHERE PaymentId=@Id",
                payment.PaymentId));
            await AssertCommercialOnlyProcessingAsync(payment.PaymentId);

            using (var viewer = fixture.CreateUserClient(userId, AccountingPermissionCodes.Read))
            {
                var receipts = (await viewer.GetFromJsonAsync<AccountingDocumentPage>(
                    $"/api/commerce/v1/accounting/documents?from={payment.PaidAt.AddDays(-1):yyyy-MM-dd}&to={payment.PaidAt.AddDays(1):yyyy-MM-dd}&voucherTypeCode=CashReceipt&search={payment.PaymentId}"))!;
                var receipt = Assert.Single(receipts.Items);
                Assert.Equal(payment.PaymentId, receipt.SourceDocumentId);
                Assert.Equal("CashReceipt", receipt.VoucherTypeCode);
                Assert.Equal(AccountingPostingStatuses.CommercialEffectsApplied, receipt.Status);
                Assert.Null(receipt.EntryId);
                Assert.False(receipt.HasManualDraft);
            }

            using (var replay = await SendAsync(client,
                       "/api/commerce/v1/receivable-payments/confirm", payment, paymentKey))
            {
                Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
                Assert.True((await replay.Content.ReadFromJsonAsync<CustomerPaymentAcceptance>())!
                    .IdempotentReplay);
            }
            Assert.Equal(1, await CountAsync(
                "ReceivableTransactions", "SourceDocumentId", payment.PaymentId));
            var paymentHistory = await client.GetFromJsonAsync<CustomerPaymentHistoryPage>(
                $"/api/commerce/v1/customers/{customerId:D}/payments?page=1&pageSize=5");
            Assert.NotNull(paymentHistory);
            Assert.Equal(5, paymentHistory.PageSize);
            Assert.Contains(paymentHistory.Items, item => item.PaymentId == payment.PaymentId
                && item.AppliedDocumentCount == 1
                && item.Applications.Count == 1
                && item.Applications[0].ReceivableId == receivable.ReceivableId
                && item.Applications[0].Amount == partialAmount);

            var returnRequest = new ConfirmSalesReturnRequest(
                Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId,
                sale.Receipt.DocumentId, DateTimeOffset.UtcNow,
                ReturnEconomicResolutions.CustomerCredit, null,
                "Devolucion comercial sin contabilidad",
                [new ConfirmSalesReturnLineRequest(
                    1, .2m, ReturnInventoryDispositions.Sellable)],
                null, null, "CustomerChangedMind");
            using (var response = await SendAsync(client,
                       "/api/commerce/v1/sales-returns/confirm", returnRequest,
                       $"commercial-return-{returnRequest.ReturnId:N}"))
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var returnApplication = await ScalarAsync<decimal>(
                "SELECT Amount FROM dbo.SalesReturnReceivableApplications WHERE ReturnId=@Id",
                returnRequest.ReturnId);
            Assert.Equal(receivable.OriginalAmount - partialAmount - returnApplication,
                await ScalarAsync<decimal>(
                    "SELECT OutstandingAmount FROM dbo.Receivables WHERE ReceivableId=@Id",
                    receivable.ReceivableId));
            await AssertCommercialOnlyProcessingAsync(returnRequest.ReturnId);

            await RestoreAccountingAsync(originalAccounting);
            accountingRestored = true;
            await ReprocessAsync(sale.Receipt.DocumentId, PosSaleDocumentTypes.Receipt);
            await ReprocessAsync(payment.PaymentId, ReceivablesDocumentTypes.Payment);
            await ReprocessAsync(returnRequest.ReturnId, SalesReturnDocumentTypes.SalesReturn);
            await AssertCommercialOnlyProcessingAsync(sale.Receipt.DocumentId);
            await AssertCommercialOnlyProcessingAsync(payment.PaymentId);
            await AssertCommercialOnlyProcessingAsync(returnRequest.ReturnId);

            var accountedDraft = await CaptureAsync(client,
                await OpenDraftAsync(client, workSession.WorkSessionId));
            var accountedSelection = await SelectCustomerAsync(
                client, accountedDraft, customerId, partySiteId);
            var accountedSale = await CompleteAsync(client, accountedSelection.Draft,
                new CompleteOnlineSalesDraftRequest(
                    accountedSelection.Draft.Version, [],
                    new OnlineSalesCreditTerms(accountedSelection.Draft.PayableAmount),
                    DocumentType: PosSaleDocumentTypes.Receipt, CostCenterId: fixture.BusinessId),
                $"accounted-commercial-credit-{Guid.NewGuid():N}");
            Assert.Equal("Posted", await ScalarAsync<string>(
                "SELECT Status FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id",
                accountedSale.Receipt.DocumentId));
            Assert.True(await ScalarAsync<bool>(
                "SELECT AccountingEntryRequired FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id",
                accountedSale.Receipt.DocumentId));
            Assert.Equal(1, await CountAsync(
                "AccountingEntries", "SourceDocumentId", accountedSale.Receipt.DocumentId));
            Assert.Equal(PosSaleDocumentTypes.Receipt, await ScalarAsync<string>(
                "SELECT SourceDocumentType FROM dbo.Receivables WHERE SourceDocumentId=@Id",
                accountedSale.Receipt.DocumentId));
        }
        finally
        {
            if (!accountingRestored) await RestoreAccountingAsync(originalAccounting);
        }
    }

    [Fact]
    public async Task Credit_sale_is_rejected_when_customer_credit_is_not_enabled()
    {
        var (customerId, userId, partySiteId) = await ConfigureAsync();
        using var client = fixture.CreateUserClient(userId,
            CommercePermissionCodes.SalesCreate);
        var workSession = await fixture.OpenWorkSessionAsync(client);
        var draft = await CaptureAsync(client, await OpenDraftAsync(client, workSession.WorkSessionId));
        var selection = await SelectCustomerAsync(client, draft, customerId, partySiteId);
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/complete")
        {
            Content = JsonContent.Create(new CompleteOnlineSalesDraftRequest(
                selection.Draft.Version, [],
                new OnlineSalesCreditTerms(selection.Draft.PayableAmount), CostCenterId: fixture.BusinessId))
        };
        request.Headers.Add("Idempotency-Key", $"disabled-credit-{Guid.NewGuid():N}");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("no tiene habilitada la venta a crédito",
            await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.SalesDocuments WHERE CustomerId=@Id", customerId));
    }

    [Fact]
    public async Task Credit_due_date_is_derived_from_the_server_customer_terms()
    {
        var (customerId, userId, partySiteId) = await ConfigureAsync();
        using var client = fixture.CreateUserClient(userId,
            CommercePermissionCodes.SalesCreate,
            ReceivablesPermissionCodes.ManageCredit);
        using (var profile = await client.PutAsJsonAsync(
                   $"/api/commerce/v1/customers/{customerId:D}/credit",
                   new UpdateCustomerCreditProfileRequest(
                       fixture.BusinessId, 500_000m, 30, true)))
            profile.EnsureSuccessStatusCode();

        var workSession = await fixture.OpenWorkSessionAsync(client);
        var draft = await CaptureAsync(client,
            await OpenDraftAsync(client, workSession.WorkSessionId));
        var selection = await SelectCustomerAsync(client, draft, customerId, partySiteId);
        var startedAt = DateTimeOffset.UtcNow;
        var sale = await CompleteAsync(client, selection.Draft,
            new CompleteOnlineSalesDraftRequest(
                selection.Draft.Version,
                [],
                new OnlineSalesCreditTerms(selection.Draft.PayableAmount),
                DocumentType: PosSaleDocumentTypes.Receipt, CostCenterId: fixture.BusinessId),
            $"credit-due-date-{Guid.NewGuid():N}");

        var receivable = await ReadReceivableAsync(sale.Receipt.DocumentId);
        Assert.Equal(customerId, receivable.CustomerId);
        Assert.InRange(
            receivable.DueDate,
            startedAt.AddDays(30),
            DateTimeOffset.UtcNow.AddDays(30));
    }

    [Fact]
    public async Task Enrolled_device_credit_validation_uses_the_current_server_balance()
    {
        var (customerId, userId, _) = await ConfigureAsync();
        using (var user = fixture.CreateUserClient(
                   userId,
                   ReceivablesPermissionCodes.ManageCredit))
        using (var profile = await user.PutAsJsonAsync(
                   $"/api/commerce/v1/customers/{customerId:D}/credit",
                   new UpdateCustomerCreditProfileRequest(
                       fixture.BusinessId, 500_000m, 30, true)))
            profile.EnsureSuccessStatusCode();

        using var device = fixture.CreateClient();
        var partySiteId = await ScalarAsync<Guid>("""
            SELECT TOP(1) site.PartySiteId
            FROM dbo.Customers customer
            JOIN dbo.PartySites site ON site.PartyId=customer.PartyId AND site.IsActive=1
            WHERE customer.CustomerId=@Id
            ORDER BY site.IsPrimary DESC,site.PartySiteId
            """, customerId);
        device.DefaultRequestHeaders.Add(
            "X-Auraly-Device-Id", fixture.DeviceId.ToString("D"));
        device.DefaultRequestHeaders.Add(
            "X-Auraly-Device-Secret", ServerSliceFixture.DeviceSecret);
        var startedAt = DateTimeOffset.UtcNow;
        using (var allowed = await device.PostAsJsonAsync(
                   "/api/pos/v1/sales/credit-validation",
                   new PosCreditValidationRequest(
                       fixture.BusinessId, customerId, 100_000m,
                       FiscalEnvironment: 2, PartySiteId: partySiteId)))
        {
            allowed.EnsureSuccessStatusCode();
            var result = await allowed.Content.ReadFromJsonAsync<PosCreditValidationResult>();
            Assert.NotNull(result);
            Assert.True(result.IsAllowed);
            Assert.Equal(500_000m, result.AvailableCredit);
            Assert.NotNull(result.FiscalMaterial);
            Assert.Equal(
                ServerSliceFixture.SupplierTaxId,
                result.FiscalMaterial.Supplier.Identification);
            Assert.Equal(customerId, result.CustomerId);
            Assert.NotNull(result.DueDate);
            Assert.InRange(
                result.DueDate.Value,
                startedAt.AddDays(30),
                DateTimeOffset.UtcNow.AddDays(30));
        }

        using var rejected = await device.PostAsJsonAsync(
            "/api/pos/v1/sales/credit-validation",
            new PosCreditValidationRequest(
                fixture.BusinessId, customerId, 600_000m,
                PartySiteId: partySiteId));
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Contains(
            "supera el cupo disponible",
            await rejected.Content.ReadAsStringAsync(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Credit_sale_and_customer_payment_are_scoped_idempotent_and_accounted_once()
    {
        var (customerId, userId, partySiteId) = await ConfigureAsync();
        using var client = fixture.CreateUserClient(userId,
            CommercePermissionCodes.SalesCreate,
            ReceivablesPermissionCodes.Read,
            ReceivablesPermissionCodes.ManageCredit,
            ReceivablesPermissionCodes.RegisterPayment);
        client.Timeout = TimeSpan.FromSeconds(60);

        using (var response = await client.PutAsJsonAsync(
                   $"/api/commerce/v1/customers/{customerId:D}/credit",
                   new UpdateCustomerCreditProfileRequest(
                       fixture.BusinessId, 500_000m, 30, true)))
        {
            response.EnsureSuccessStatusCode();
            var profile = await response.Content.ReadFromJsonAsync<CustomerCreditProfile>();
            Assert.NotNull(profile);
            Assert.Equal(500_000m, profile.AvailableCredit);
        }

        var workSession = await fixture.OpenWorkSessionAsync(client);
        var draft = await OpenDraftAsync(client, workSession.WorkSessionId);
        draft = await CaptureAsync(client, draft);
        var selection = await SelectCustomerAsync(client, draft, customerId, partySiteId);
        Assert.NotNull(selection.Customer);
        Assert.True(selection.Customer.IsCreditEnabled);
        Assert.Equal(500_000m, selection.Customer.AvailableCredit);
        var checkoutKey = $"receivable-sale-{Guid.NewGuid():N}";
        var checkout = await CompleteAsync(client, selection.Draft,
            new CompleteOnlineSalesDraftRequest(
                selection.Draft.Version,
                [],
                new OnlineSalesCreditTerms(selection.Draft.PayableAmount), CostCenterId: fixture.BusinessId),
            checkoutKey);

        var receivable = await ReadReceivableAsync(checkout.Receipt.DocumentId);
        Assert.Equal(customerId, receivable.CustomerId);
        Assert.Equal(checkout.Receipt.PayableAmount, receivable.OriginalAmount);
        Assert.Equal(checkout.Receipt.PayableAmount, receivable.OutstandingAmount);
        Assert.Equal("Open", receivable.Status);
        Assert.Equal(0, await CountAsync(
            "SalesPayments", "DocumentId", checkout.Receipt.DocumentId));
        Assert.Equal(1, await CountAsync(
            "ReceivableTransactions", "SourceDocumentId", checkout.Receipt.DocumentId));
        Assert.Equal(1, await CountAsync(
            "AccountingEntries", "SourceDocumentId", checkout.Receipt.DocumentId));
        Assert.Equal(checkout.Receipt.PayableAmount,
            await AccountAmountAsync(checkout.Receipt.DocumentId, "130505", true));

        using (var response = await client.GetAsync(
                   $"/api/commerce/v1/receivables/{receivable.ReceivableId:D}"))
        {
            response.EnsureSuccessStatusCode();
            var detail = await response.Content.ReadFromJsonAsync<ReceivableDetail>();
            Assert.NotNull(detail);
            Assert.Equal(checkout.Receipt.DocumentNumber, detail.DocumentNumber);
            Assert.Equal("Opening", Assert.Single(detail.Transactions).Type);
        }

        var partialAmount = decimal.Round(receivable.OriginalAmount * 0.4m, 4);
        var payment = new ConfirmCustomerPaymentRequest(
            Guid.NewGuid(), fixture.BusinessId, customerId,
            workSession.WorkSessionId, DateTimeOffset.UtcNow, "COP", "Abono E2E",
            [new CustomerPaymentAllocationRequest(receivable.ReceivableId, partialAmount)],
            [new CustomerPaymentTenderRequest(CustomerPaymentMethods.Cash,partialAmount,partialAmount)], CostCenterId: fixture.BusinessId);
        var paymentKey = $"receivable-payment-{payment.PaymentId:N}";
        await fixture.AssertPaymentAcceptanceRollbackAsync("Receivable", payment.PaymentId,
            () => SendAsync(client, "/api/commerce/v1/receivable-payments/confirm", payment, paymentKey));
        Assert.Equal(receivable.OriginalAmount, await ScalarAsync<decimal>(
            "SELECT OutstandingAmount FROM dbo.Receivables WHERE ReceivableId=@Id", receivable.ReceivableId));
        CustomerPaymentAcceptance acceptance;
        using (var response = await SendAsync(client,
                   "/api/commerce/v1/receivable-payments/confirm", payment, paymentKey))
        {
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            acceptance = await response.Content.ReadFromJsonAsync<CustomerPaymentAcceptance>()
                ?? throw new InvalidOperationException("Empty payment acceptance.");
            Assert.StartsWith("RCC", acceptance.DocumentNumber);
            Assert.False(acceptance.IdempotentReplay);
        }

        Assert.Equal("Processed", await ScalarAsync<string>(
            "SELECT Status FROM dbo.CustomerPayments WHERE PaymentId=@Id", payment.PaymentId));
        var history = await client.GetFromJsonAsync<CustomerPaymentHistoryPage>(
            $"/api/commerce/v1/receivable-payments?page=1&pageSize=5&customerId={customerId:D}&search={Uri.EscapeDataString(acceptance.DocumentNumber)}");
        var historyApplication = Assert.Single(Assert.Single(history!.Items,
            item => item.PaymentId == payment.PaymentId).Applications);
        Assert.Equal(receivable.ReceivableId, historyApplication.ReceivableId);
        Assert.Equal(checkout.Receipt.DocumentNumber, historyApplication.InternalDocumentNumber);
        Assert.Equal(partialAmount, historyApplication.Amount);
        await fixture.AssertPaymentReplayRequiresItsSourceAsync(payment.PaymentId,
            () => SendAsync(client, "/api/commerce/v1/receivable-payments/confirm", payment, paymentKey));
        using (var scope = fixture.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<Auraly.Application.Receivables.ReceivablesService>();
            var wrongTenant = new ReceivablesUserIdentity(userId, Guid.NewGuid(), fixture.BusinessId,
                new HashSet<string> { ReceivablesPermissionCodes.RegisterPayment });
            await fixture.AssertPaymentDoesNotWriteNumberingAsync("ReceivablePayment", async () =>
                await Assert.ThrowsAsync<Auraly.Application.Receivables.ReceivablesValidationException>(
                    () => service.ConfirmPaymentAsync(wrongTenant, paymentKey, payment)));
        }
        Assert.Equal(receivable.OriginalAmount - partialAmount, await ScalarAsync<decimal>(
            "SELECT OutstandingAmount FROM dbo.Receivables WHERE ReceivableId=@Id",
            receivable.ReceivableId));
        Assert.Equal("PartiallyPaid", await ScalarAsync<string>(
            "SELECT Status FROM dbo.Receivables WHERE ReceivableId=@Id",
            receivable.ReceivableId));
        Assert.Equal(1, await CountAsync(
            "CustomerPaymentApplications", "PaymentId", payment.PaymentId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.CustomerPaymentTenders WHERE PaymentId=@Id AND MethodCode=N'Cash'",
            payment.PaymentId));
        Assert.Equal(1, await CountAsync(
            "ReceivableTransactions", "SourceDocumentId", payment.PaymentId));
        Assert.Equal(1, await CountAsync(
            "AccountingEntries", "SourceDocumentId", payment.PaymentId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.WorkSessionMovements WHERE DocumentId=@Id AND MovementType=N'ReceivablePayment'",
            payment.PaymentId));
        Assert.Equal(partialAmount,
            await AccountAmountAsync(payment.PaymentId, "110505", true));
        Assert.Equal(partialAmount,
            await AccountAmountAsync(payment.PaymentId, "130505", false));

        var historicalCutoff = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-2));
        var lateLocalIssue = new DateTimeOffset(historicalCutoff.Year, historicalCutoff.Month,
            historicalCutoff.Day, 23, 30, 0, TimeSpan.FromHours(-5));
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await ExecuteAsync(connection, null, """
                UPDATE dbo.Receivables SET CreatedAt=@Before WHERE ReceivableId=@Id;
                UPDATE dbo.ReceivableTransactions SET CreatedAt=@Before,OccurredAt=@Late
                  WHERE ReceivableId=@Id AND TransactionType=N'Opening';
                UPDATE source SET OccurredAt=@Late
                FROM dbo.AccountingSourceDocuments source
                JOIN dbo.Receivables receivable ON receivable.SourceDocumentId=source.SourceDocumentId
                  AND receivable.SourceDocumentType=source.SourceDocumentType
                WHERE receivable.ReceivableId=@Id;
                """, new SqlParameter("@Before", historicalCutoff.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc)),
                new SqlParameter("@Late", lateLocalIssue),
                new SqlParameter("@Id", receivable.ReceivableId));
        }
        var historical = await client.GetFromJsonAsync<ReceivablesReportPage>(
            $"/api/commerce/v1/receivables/report?page=1&pageSize=20&consolidated=false&cutoff={historicalCutoff:yyyy-MM-dd}&customerId={customerId:D}");
        var historicalInvoice = Assert.Single(historical!.Items, item => item.ReceivableId == receivable.ReceivableId);
        Assert.Equal(receivable.OriginalAmount, historicalInvoice.OutstandingAmount);
        Assert.Empty(historicalInvoice.Applications!);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var current = await client.GetFromJsonAsync<ReceivablesReportPage>(
            $"/api/commerce/v1/receivables/report?page=1&pageSize=20&consolidated=false&cutoff={today:yyyy-MM-dd}&customerId={customerId:D}");
        var currentInvoice = Assert.Single(current!.Items, item => item.ReceivableId == receivable.ReceivableId);
        Assert.Equal(partialAmount, currentInvoice.PaidAmount);
        Assert.Equal(receivable.OriginalAmount - partialAmount, currentInvoice.OutstandingAmount);
        Assert.Equal(partialAmount, Assert.Single(currentInvoice.Applications!).Amount);
        var printedReport = await client.GetStringAsync(
            $"/api/commerce/v1/receivables/report/print?consolidated=false&cutoff={today:yyyy-MM-dd}&customerId={customerId:D}");
        Assert.Contains(checkout.Receipt.DocumentNumber, printedReport);
        Assert.Contains(acceptance.DocumentNumber, printedReport);
        Assert.Contains("Edades de cartera", printedReport);
        var compact = await client.GetFromJsonAsync<ReceivablesReportPage>(
            $"/api/commerce/v1/receivables/report?page=1&pageSize=20&consolidated=false&includeApplications=false&cutoff={today:yyyy-MM-dd}&customerId={customerId:D}");
        var compactInvoice = Assert.Single(compact!.Items, item => item.ReceivableId == receivable.ReceivableId);
        Assert.Equal(current.TotalPaid, compact.TotalPaid);
        Assert.Equal(current.TotalOutstanding, compact.TotalOutstanding);
        Assert.Equal(currentInvoice.PaidAmount, compactInvoice.PaidAmount);
        Assert.Empty(compactInvoice.Applications!);
        var compactPrint = await client.GetStringAsync(
            $"/api/commerce/v1/receivables/report/print?consolidated=false&includeApplications=false&cutoff={today:yyyy-MM-dd}&customerId={customerId:D}");
        Assert.Contains(checkout.Receipt.DocumentNumber, compactPrint);
        Assert.DoesNotContain(acceptance.DocumentNumber, compactPrint);
        Assert.DoesNotContain("Abonos aplicados", compactPrint);
        Assert.Contains("portfolio-v3", compactPrint);
        Assert.Contains("Plazo (días)",compactPrint);
        var legacyPrint = await client.GetStringAsync(
            $"/api/commerce/v1/receivables/report/print?consolidated=false&includeApplications=false&cutoff={today:yyyy-MM-dd}&customerId={customerId:D}&templateVersion=2");
        Assert.Contains("portfolio-v2",legacyPrint);
        Assert.DoesNotContain("Plazo (días)",legacyPrint);
        // Exercise the identities returned by the canonical checkout itself,
        // without changing its fiscal read model or immutable snapshot.
        var fiscalNumber = Assert.IsType<string>(checkout.Receipt.FiscalNumber);
        Assert.NotEqual(checkout.Receipt.DocumentNumber, fiscalNumber);
        var identityPath = $"/api/commerce/v1/receivables/report?page=1&pageSize=50&consolidated=false&includeApplications=false&cutoff={today:yyyy-MM-dd}&customerId={customerId:D}&templateVersion=4";
        foreach (var number in new[] { fiscalNumber, checkout.Receipt.DocumentNumber })
        {
            using var identifiedResponse = await client.GetAsync(
                identityPath + "&documentNumber=" + Uri.EscapeDataString(number));
            Assert.True(identifiedResponse.IsSuccessStatusCode, await identifiedResponse.Content.ReadAsStringAsync());
            var identified = (await identifiedResponse.Content.ReadFromJsonAsync<ReceivablesReportPage>())!;
            var invoice = Assert.Single(identified.Items, item => item.ReceivableId == receivable.ReceivableId);
            Assert.Equal(fiscalNumber, invoice.DocumentNumber);
            Assert.Equal(checkout.Receipt.DocumentNumber, invoice.InternalDocumentNumber);
            Assert.Equal(compactInvoice.OutstandingAmount, invoice.OutstandingAmount);
        }
        var identifiedSearch = (await client.GetFromJsonAsync<ReceivablesReportPage>(
            identityPath + "&search=" + fiscalNumber))!;
        Assert.Equal(fiscalNumber, Assert.Single(identifiedSearch.Items,
            item => item.ReceivableId == receivable.ReceivableId).DocumentNumber);
        var fiscalPrint = await client.GetStringAsync(identityPath.Replace("/report?", "/report/print?", StringComparison.Ordinal));
        Assert.Contains(fiscalNumber, fiscalPrint);
        Assert.Contains(checkout.Receipt.DocumentNumber, fiscalPrint);
        if (!string.IsNullOrWhiteSpace(checkout.Receipt.Cufe))
            Assert.DoesNotContain(checkout.Receipt.Cufe, fiscalPrint);
        var legacyIdentity = (await client.GetFromJsonAsync<ReceivablesReportPage>(
            identityPath.Replace("templateVersion=4", "templateVersion=3", StringComparison.Ordinal)))!;
        Assert.Equal(checkout.Receipt.DocumentNumber, Assert.Single(legacyIdentity.Items,
            item => item.ReceivableId == receivable.ReceivableId).DocumentNumber);
        using (var exportResponse = await client.GetAsync(
                   $"/api/commerce/v1/receivables/report/export?page=1&pageSize=100&consolidated=false&includeApplications=false&cutoff={today:yyyy-MM-dd}&customerId={customerId:D}"))
        {
            Assert.True(exportResponse.IsSuccessStatusCode, await exportResponse.Content.ReadAsStringAsync());
            Assert.True(exportResponse.Headers.CacheControl?.NoStore);
            var exported = (await exportResponse.Content.ReadFromJsonAsync<ReceivablesReportPage>())!;
            Assert.Equal(compact.TotalOutstanding, exported.TotalOutstanding);
            Assert.Equal(compact.TotalPaid, exported.TotalPaid);
            Assert.Empty(Assert.Single(exported.Items, item => item.ReceivableId == receivable.ReceivableId).Applications!);
        }

        using (var response = await SendAsync(client,
                   "/api/commerce/v1/receivable-payments/confirm", payment, paymentKey))
        {
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var replay = await response.Content.ReadFromJsonAsync<CustomerPaymentAcceptance>();
            Assert.NotNull(replay);
            Assert.True(replay.IdempotentReplay);
            Assert.Equal(acceptance.AccountingJobId, replay.AccountingJobId);
        }
        Assert.Equal(1, await CountAsync(
            "ReceivableTransactions", "SourceDocumentId", payment.PaymentId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.CustomerPaymentTenders WHERE PaymentId=@Id",
            payment.PaymentId));

        var remaining = receivable.OriginalAmount - partialAmount;
        var concurrentAmount = decimal.Round(remaining * 0.75m, 4);
        var first = payment with
        {
            PaymentId = Guid.NewGuid(),
            Allocations = [new(receivable.ReceivableId, concurrentAmount)],
            Payments = [new CustomerPaymentTenderRequest(
                CustomerPaymentMethods.Cash,concurrentAmount,concurrentAmount)]
        };
        var second = first with { PaymentId = Guid.NewGuid() };
        var responses = await Task.WhenAll(
            SendAsync(client, "/api/commerce/v1/receivable-payments/confirm", first,
                $"concurrent-{first.PaymentId:N}"),
            SendAsync(client, "/api/commerce/v1/receivable-payments/confirm", second,
                $"concurrent-{second.PaymentId:N}"));
        try
        {
            var outcomes = await Task.WhenAll(responses.Select(async response =>
                $"{(int)response.StatusCode} {response.StatusCode}: {await response.Content.ReadAsStringAsync()}"));
            var detail = string.Join(Environment.NewLine, outcomes);
            Assert.True(responses.Count(x => x.StatusCode == HttpStatusCode.Accepted) == 1,
                detail);
            Assert.True(responses.Count(x => x.StatusCode == HttpStatusCode.Conflict) == 1,
                detail);
        }
        finally
        {
            foreach (var response in responses) response.Dispose();
        }
        Assert.Equal(remaining - concurrentAmount, await ScalarAsync<decimal>(
            "SELECT OutstandingAmount FROM dbo.Receivables WHERE ReceivableId=@Id",
            receivable.ReceivableId));

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            await EnsureAccountAsync(connection, transaction, "111020", "Bancos", "Asset", false);
            await ExecuteAsync(connection, transaction, """
                IF NOT EXISTS(SELECT 1 FROM accounting.BankAccounts
                  WHERE TenantId=@TenantId AND IsActive=1)
                INSERT accounting.BankAccounts(BankAccountId,TenantId,AccountingAccountId,
                  AccountTypeOptionId,BankName,AccountNumber,DisplayName,CurrencyCode,
                  IsPrimary,IsActive,CreatedByUserId,CreatedAt,UpdatedByUserId,UpdatedAt)
                SELECT NEWID(),@TenantId,account.AccountId,optionValue.OptionId,
                  N'Banco pruebas',N'0001',N'Cuenta principal',N'COP',1,1,
                  @UserId,SYSDATETIMEOFFSET(),@UserId,SYSDATETIMEOFFSET()
                FROM dbo.AccountingAccounts account
                CROSS JOIN reference.Options optionValue
                WHERE account.TenantId=@TenantId AND account.Code=N'111020'
                  AND optionValue.CatalogCode=N'bank-account-type'
                  AND optionValue.Code=N'Checking' AND optionValue.IsActive=1;
                UPDATE account SET BankAccountId=bank.BankAccountId,FinancialFunction=N'Bank',BalanceSide=N'Debit'
                FROM dbo.AccountingAccounts account JOIN accounting.BankAccounts bank
                  ON bank.AccountingAccountId=account.AccountId AND bank.TenantId=account.TenantId
                WHERE account.TenantId=@TenantId AND account.Code=N'111020';
                """, new("@TenantId", fixture.TenantId), new("@UserId", userId));
            await transaction.CommitAsync();
        }
        var configuration = await client.GetFromJsonAsync<PosAccountingSettlementConfiguration>(
            "/api/commerce/v1/pos/settlement-configuration");
        var bank = Assert.Single(configuration!.BankAccounts.Where(item => item.IsPrimary));
        var transferAmount = remaining - concurrentAmount;
        var transfer = payment with
        {
            PaymentId = Guid.NewGuid(),
            Allocations = [new(receivable.ReceivableId, transferAmount)],
            Payments = [new CustomerPaymentTenderRequest(CustomerPaymentMethods.Transfer,
                transferAmount, BankAccountId: bank.BankAccountId, Reference: "TRX-CARTERA")]
        };
        using (var response = await SendAsync(client,
                   "/api/commerce/v1/receivable-payments/confirm", transfer,
                   $"transfer-{transfer.PaymentId:N}"))
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.CustomerPaymentTenders WHERE PaymentId=@Id AND MethodCode=N'Transfer'",
            transfer.PaymentId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.WorkSessionMovements WHERE DocumentId=@Id AND PaymentMethodCode=N'Transfer'",
            transfer.PaymentId));
        Assert.Equal(1, await CountAsync("AccountingEntries", "SourceDocumentId", transfer.PaymentId));
        Assert.Equal(0m, await ScalarAsync<decimal>(
            "SELECT OutstandingAmount FROM dbo.Receivables WHERE ReceivableId=@Id",
            receivable.ReceivableId));
    }

    [Fact]
    public async Task Customer_credit_return_is_capped_at_outstanding_and_creates_no_excess_credit()
    {
        var (customerId, userId, partySiteId) = await ConfigureAsync();
        using var client = fixture.CreateUserClient(userId,
            CommercePermissionCodes.SalesCreate,
            ReceivablesPermissionCodes.Read,
            ReceivablesPermissionCodes.ManageCredit,
            SalesReturnPermissionCodes.Read,
            ReceivablesPermissionCodes.RegisterPayment,
            SalesReturnPermissionCodes.Create,
            SalesReturnPermissionCodes.Confirm);
        using (var profile = await client.PutAsJsonAsync(
                   $"/api/commerce/v1/customers/{customerId:D}/credit",
                   new UpdateCustomerCreditProfileRequest(
                       fixture.BusinessId, 500_000m, 30, true)))
            profile.EnsureSuccessStatusCode();

        var workSession = await fixture.OpenWorkSessionAsync(client);
        var draft = await CaptureAsync(client,
            await OpenDraftAsync(client, workSession.WorkSessionId));
        var selection = await SelectCustomerAsync(client, draft, customerId, partySiteId);
        var checkout = await CompleteAsync(client, selection.Draft,
            new CompleteOnlineSalesDraftRequest(
                selection.Draft.Version, [],
                new OnlineSalesCreditTerms(selection.Draft.PayableAmount),
                DocumentType: PosSaleDocumentTypes.Receipt, CostCenterId: fixture.BusinessId),
            $"return-credit-sale-{Guid.NewGuid():N}");
        var receivable = await ReadReceivableAsync(checkout.Receipt.DocumentId);
        using (var response = await client.GetAsync(
                   $"/api/commerce/v1/sales-returns/sales/{checkout.Receipt.DocumentId:D}"))
        {
            response.EnsureSuccessStatusCode();
            var returnable = await response.Content.ReadFromJsonAsync<ReturnableSale>()
                ?? throw new InvalidOperationException("Empty returnable sale response.");
            Assert.Equal(receivable.OutstandingAmount, returnable.ReceivableOutstanding);
        }

        var paidBeforeReturn = decimal.Round(receivable.OriginalAmount * .25m, 4);
        var payment = new ConfirmCustomerPaymentRequest(
            Guid.NewGuid(), fixture.BusinessId, customerId, workSession.WorkSessionId,
            DateTimeOffset.UtcNow, "COP", "Abono anterior a devolucion",
            [new CustomerPaymentAllocationRequest(receivable.ReceivableId, paidBeforeReturn)],
            [new CustomerPaymentTenderRequest(CustomerPaymentMethods.Cash,paidBeforeReturn,paidBeforeReturn)], CostCenterId: fixture.BusinessId);
        using (var response = await SendAsync(client,
                   "/api/commerce/v1/receivable-payments/confirm", payment,
                   $"pre-return-payment-{payment.PaymentId:N}"))
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);


        var request = new ConfirmSalesReturnRequest(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId,
            checkout.Receipt.DocumentId, DateTimeOffset.UtcNow,
            ReturnEconomicResolutions.CustomerCredit, null,
            "Devolucion parcial aplicada a cartera",
            [new ConfirmSalesReturnLineRequest(
                1, .75m, ReturnInventoryDispositions.Sellable)],
            null, null, "CustomerChangedMind");
        using (var response = await SendAsync(client,
                   "/api/commerce/v1/sales-returns/confirm", request,
                   $"receivable-return-{request.ReturnId:N}"))
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        var applied = await ScalarAsync<decimal>(
            "SELECT Amount FROM dbo.SalesReturnReceivableApplications WHERE ReturnId=@Id",
            request.ReturnId);
        Assert.Equal(receivable.OriginalAmount - paidBeforeReturn, applied);
        Assert.Equal(0m, await ScalarAsync<decimal>(
            "SELECT OutstandingAmount FROM dbo.Receivables WHERE ReceivableId=@Id",
            receivable.ReceivableId));
        Assert.Equal("Paid", await ScalarAsync<string>(
            "SELECT Status FROM dbo.Receivables WHERE ReceivableId=@Id", receivable.ReceivableId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.ReceivableTransactions WHERE TransactionType=N'Reversal' AND SourceDocumentId=@Id",
            request.ReturnId));
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.CustomerCredits WHERE SourceReturnId=@Id",
            request.ReturnId));
        var returnReportCutoff = DateOnly.FromDateTime(DateTime.UtcNow);
        var returnReport = await client.GetFromJsonAsync<ReceivablesReportPage>(
            $"/api/commerce/v1/receivables/report?page=1&pageSize=20&consolidated=false&cutoff={returnReportCutoff:yyyy-MM-dd}&customerId={customerId:D}");
        Assert.Equal(applied, Assert.Single(returnReport!.Items,
            item => item.ReceivableId == receivable.ReceivableId).OtherImpact);
        using (var portfolioResponse=await client.GetAsync(
                   $"/api/commerce/v1/receivables/customers?page=1&pageSize=20&search={ServerSliceFixture.UniqueNit(customerId)}"))
        {
            portfolioResponse.EnsureSuccessStatusCode();
            var portfolio=await portfolioResponse.Content.ReadFromJsonAsync<CustomerPortfolioPage>();
            Assert.Equal(paidBeforeReturn,Assert.Single(portfolio!.Items,
                item=>item.CustomerId==customerId).PaidAmount);
            Assert.Equal(portfolio.Items.Sum(item => item.OriginalAmount), portfolio.TotalOriginal);
            Assert.Equal(portfolio.Items.Sum(item => item.PaidAmount), portfolio.TotalPaid);
        }

        var paymentDate=DateOnly.FromDateTime(payment.PaidAt.UtcDateTime).ToString("yyyy-MM-dd");
        var createdDate=DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd");
        var customerFilter=$"customerId={customerId:D}&status=Paid&from={createdDate}&to={createdDate}";
        var customers=await client.GetFromJsonAsync<CustomerPortfolioPage>(
            $"/api/commerce/v1/receivables/customers?page=1&pageSize=20&{customerFilter}&sortBy=paidAmount&sortDirection=desc");
        Assert.Equal(0, Assert.Single(customers!.Items, item => item.CustomerId == customerId).InvoiceCount);
        Assert.Equal(0, customers.TotalInvoiceCount);
        var invoices=await client.GetFromJsonAsync<ReceivablePage>(
            $"/api/commerce/v1/receivables?page=1&pageSize=20&{customerFilter}");
        Assert.Contains(invoices!.Items,item=>item.ReceivableId==receivable.ReceivableId);
        Assert.Equal(invoices.Items.Sum(item=>item.OriginalAmount),invoices.TotalOriginal);
        Assert.Equal(invoices.Items.Sum(item=>item.PaidAmount),invoices.TotalPaid);
        Assert.True(invoices.TotalPaid>0);
        var payments=await client.GetFromJsonAsync<CustomerPaymentHistoryPage>(
            $"/api/commerce/v1/receivable-payments?page=1&pageSize=20&customerId={customerId:D}&status=Paid&from={paymentDate}&to={paymentDate}&sortBy=totalAmount&sortDirection=asc");
        Assert.Contains(payments!.Items,item=>item.PaymentId==payment.PaymentId);
        Assert.Equal(payments.Items.Sum(item => item.TotalAmount), payments.TotalAmount);

        var fullyPaidRequest = request with
        {
            ReturnId = Guid.NewGuid(),
            Lines = [new ConfirmSalesReturnLineRequest(
                1, .25m, ReturnInventoryDispositions.Sellable)]
        };
        using var fullyPaidResponse = await SendAsync(client,
            "/api/commerce/v1/sales-returns/confirm", fullyPaidRequest,
            $"receivable-return-paid-{fullyPaidRequest.ReturnId:N}");
        Assert.Equal(HttpStatusCode.BadRequest, fullyPaidResponse.StatusCode);
    }


    [Fact]
    public async Task Receivables_endpoints_enforce_permissions_and_business_scope()
    {
        using var denied = fixture.CreateAdminClient();
        using var list = await denied.GetAsync(
            "/api/commerce/v1/receivables?page=1&pageSize=20");
        Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
        using var deniedReport = await denied.GetAsync(
            "/api/commerce/v1/receivables/report?page=1&pageSize=20&consolidated=true&cutoff=2026-10-07");
        Assert.Equal(HttpStatusCode.Forbidden, deniedReport.StatusCode);
        using var deniedPrint = await denied.GetAsync(
            "/api/commerce/v1/receivables/report/print?consolidated=true&cutoff=2026-10-07");
        Assert.Equal(HttpStatusCode.Forbidden, deniedPrint.StatusCode);
        using var deniedExport = await denied.GetAsync(
            "/api/commerce/v1/receivables/report/export?page=1&pageSize=100&consolidated=true&cutoff=2026-10-07");
        Assert.Equal(HttpStatusCode.Forbidden, deniedExport.StatusCode);

        using var scoped = fixture.CreateAdminClient(
            ReceivablesPermissionCodes.RegisterPayment);
        var payment = new ConfirmCustomerPaymentRequest(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null,
            DateTimeOffset.UtcNow, "COP", null, [new(Guid.NewGuid(), 1m)],
            [new CustomerPaymentTenderRequest(CustomerPaymentMethods.Cash,1m,1m)], CostCenterId: fixture.BusinessId);
        using var response = await SendAsync(scoped,
            "/api/commerce/v1/receivable-payments/confirm", payment,
            $"wrong-business-{payment.PaymentId:N}");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private async Task<(Guid CustomerId, Guid UserId, Guid PartySiteId)> ConfigureAsync()
    {
        var partyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var partySiteId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable);
        try
        {
            await ExecuteAsync(connection, transaction, """
                INSERT dbo.AppUsers(
                  UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,
                  FirstName,LastName,IsActive,CreatedAt)
                VALUES(@UserId,@TenantId,@Username,UPPER(@Username),@Email,
                  UPPER(@Email),N'Cajero',N'Cartera',1,SYSDATETIMEOFFSET());

                INSERT dbo.Parties(
                  PartyId,TenantId,PartyType,IdentificationCountryId,
                  IdentificationTypeCode,Identification,
                  NormalizedIdentification,DisplayName,LegalName,CompletionStatus,
                  IsActive,CreatedBy,CreatedAt)
                VALUES(@PartyId,@TenantId,N'Organization',
                  (SELECT TOP (1) CountryId FROM dbo.Countries WHERE Code=N'CO'),
                  N'31',@Identification,@Identification,
                  N'Cliente crédito E2E',N'Cliente crédito E2E',N'Complete',1,
                  @UserId,SYSDATETIMEOFFSET());
                INSERT dbo.Customers(
                  CustomerId,PartyId,TenantId,IsActive,CreatedBy,CreatedAt)
                VALUES(@CustomerId,@PartyId,@TenantId,1,@UserId,SYSDATETIMEOFFSET());
                DECLARE @CountryId uniqueidentifier,@DivisionId uniqueidentifier,@CityId uniqueidentifier;
                SELECT TOP(1) @CountryId=country.CountryId,
                              @DivisionId=division.AdministrativeDivisionId,
                              @CityId=city.CityId
                FROM dbo.Countries country
                JOIN dbo.AdministrativeDivisions division ON division.CountryId=country.CountryId
                JOIN dbo.Cities city ON city.AdministrativeDivisionId=division.AdministrativeDivisionId
                WHERE country.IsActive=1 AND division.IsActive=1 AND city.IsActive=1;
                INSERT dbo.PartySites(
                  PartySiteId,PartyId,Code,Name,CountryId,AdministrativeDivisionId,CityId,
                  AddressLine,IsPrimary,IsActive,CreatedBy,CreatedAt)
                VALUES(@PartySiteId,@PartyId,N'PRINCIPAL',N'Sede principal',@CountryId,
                  @DivisionId,@CityId,N'Dirección principal',1,1,@UserId,SYSDATETIMEOFFSET());
                IF NOT EXISTS(SELECT 1 FROM dbo.DocumentSeries
                    WHERE BusinessId=@BusinessId AND DocumentType=N'ReceivablePayment' AND IsActive=1)
                  INSERT dbo.DocumentSeries(
                    DocumentSeriesId,BusinessId,DeviceId,DocumentType,Prefix,SeriesCode,
                    Padding,RangeStart,RangeEnd,IsOfflineCapable,IsActive,CreatedAt)
                  VALUES(NEWID(),@BusinessId,NULL,N'ReceivablePayment',N'RCC',N'00',
                    8,1,99999999,0,1,SYSDATETIMEOFFSET());
                """,
                new("@PartyId", partyId),
                new("@CustomerId", customerId),
                new("@PartySiteId", partySiteId),
                new("@TenantId", fixture.TenantId),
                new("@BusinessId", fixture.BusinessId),
                new("@UserId", userId),
                new("@Identification", ServerSliceFixture.UniqueNit(customerId)),
                new("@Username", $"receivables-{userId:N}"),
                new("@Email", $"receivables-{userId:N}@test.local"));

            await EnsureAccountAsync(connection, transaction, "110505", "Caja general", "Asset", false);
            await EnsureAccountAsync(connection, transaction, "130505", "Clientes", "Asset", true);
            await EnsureAccountAsync(connection, transaction, "143505", "Inventarios", "Asset", false);
            await EnsureAccountAsync(connection, transaction, "240805", "IVA generado", "Liability", false);
            await EnsureAccountAsync(connection, transaction, "413595", "Ingresos", "Revenue", false);
            await EnsureAccountAsync(connection, transaction, "613595", "Costo de ventas", "Expense", false);
            await EnsureMappingAsync(connection, transaction, AccountingCategories.Cash, "110505");
            await EnsureMappingAsync(connection, transaction, AccountingCategories.AccountsReceivable, "130505");
            await EnsureMappingAsync(connection, transaction, AccountingCategories.Inventory, "143505");
            await EnsureMappingAsync(connection, transaction, AccountingCategories.OutputVat, "240805");
            await EnsureMappingAsync(connection, transaction, AccountingCategories.SalesRevenue, "413595");
            await EnsureMappingAsync(connection, transaction, AccountingCategories.CostOfGoodsSold, "613595");
            await ExecuteAsync(connection, transaction, """
                IF NOT EXISTS(SELECT 1 FROM dbo.AccountingPeriods
                    WHERE TenantId=@TenantId AND Status=N'Open'
                      AND StartsOn<='2026-08-03' AND EndsOn>='2026-08-03')
                  INSERT dbo.AccountingPeriods(
                    PeriodId,TenantId,Name,StartsOn,EndsOn,Status,CreatedAt)
                  VALUES(NEWID(),@TenantId,N'Periodo Receivables 2026',
                    '2026-01-01','2026-12-31',N'Open',SYSDATETIMEOFFSET());
                """, new SqlParameter("@TenantId", fixture.TenantId));
            await transaction.CommitAsync();
            return (customerId, userId, partySiteId);
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    private async Task<(Guid CustomerId, Guid UserId, Guid NorthSiteId, Guid CenterSiteId)>
        ConfigureWithSitesAsync()
    {
        var (customerId, userId, _) = await ConfigureAsync();
        var northSiteId = Guid.NewGuid();
        var centerSiteId = Guid.NewGuid();
        var unusedSiteId = Guid.NewGuid();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, null, """
            DECLARE @PartyId uniqueidentifier=(SELECT PartyId FROM dbo.Customers WHERE CustomerId=@CustomerId);
            DELETE dbo.PartySites WHERE PartyId=@PartyId;
            UPDATE dbo.Parties
            SET DisplayName=N'Cliente crédito '+REPLACE(CONVERT(nvarchar(36),@NorthSiteId),N'-',N''),
                LegalName=N'Cliente crédito '+REPLACE(CONVERT(nvarchar(36),@NorthSiteId),N'-',N'')
            WHERE PartyId=@PartyId;
            DECLARE @CountryId uniqueidentifier,@DivisionId uniqueidentifier,@CityId uniqueidentifier;
            SELECT TOP(1) @CountryId=country.CountryId,
                          @DivisionId=division.AdministrativeDivisionId,
                          @CityId=city.CityId
            FROM dbo.Countries country
            JOIN dbo.AdministrativeDivisions division ON division.CountryId=country.CountryId
            JOIN dbo.Cities city ON city.AdministrativeDivisionId=division.AdministrativeDivisionId
            WHERE country.IsActive=1 AND division.IsActive=1 AND city.IsActive=1;
            INSERT dbo.PartySites(
              PartySiteId,PartyId,Code,Name,CountryId,AdministrativeDivisionId,CityId,
              AddressLine,Phone,IsPrimary,IsActive,CreatedBy,CreatedAt)
            VALUES
              (@NorthSiteId,@PartyId,N'NORTE',N'Sede Norte',@CountryId,@DivisionId,@CityId,
               N'Carrera 10 Norte',N'3001001001',1,1,@UserId,SYSDATETIMEOFFSET()),
              (@CenterSiteId,@PartyId,N'CENTRO',N'Sede Centro',@CountryId,@DivisionId,@CityId,
               N'Calle 20 Centro',N'3002002002',0,1,@UserId,SYSDATETIMEOFFSET()),
              (@UnusedSiteId,@PartyId,N'SUR',N'Sede sin cartera',@CountryId,@DivisionId,@CityId,
               N'Calle 30 Sur',N'3003003003',0,1,@UserId,SYSDATETIMEOFFSET());
            """,
            new("@CustomerId", customerId), new("@NorthSiteId", northSiteId),
            new("@CenterSiteId", centerSiteId), new("@UnusedSiteId", unusedSiteId),
            new("@UserId", userId));
        return (customerId, userId, northSiteId, centerSiteId);
    }

    private async Task<OnlineSalesDraft> OpenDraftAsync(
        HttpClient client, Guid workSessionId)
    {
        using var response = await client.PostAsJsonAsync(
            "/api/commerce/v1/pos/drafts/active",
            new OpenOnlineSalesDraftRequest(new(
                fixture.BusinessId, fixture.WarehouseId, workSessionId)));
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<OnlineSalesDraft>()
            ?? throw new InvalidOperationException("Empty draft response.");
    }

    private async Task<OnlineSalesDraft> CaptureAsync(
        HttpClient client, OnlineSalesDraft draft)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/items")
        {
            Content = JsonContent.Create(new AddOnlineSalesDraftItemRequest("P-E2E", 1m, draft.Version))
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<OnlineSalesDraft>()
            ?? throw new InvalidOperationException("Empty capture response.");
    }

    private static async Task<OnlineSalesCustomerSelection> SelectCustomerAsync(
        HttpClient client, OnlineSalesDraft draft, Guid customerId,
        Guid? partySiteId = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put,
            $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/customer")
        {
            Content = JsonContent.Create(new SelectOnlineSalesDraftCustomerRequest(
                customerId, draft.Version, partySiteId))
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<OnlineSalesCustomerSelection>()
            ?? throw new InvalidOperationException("Empty customer selection response.");
    }

    private static async Task<CompleteOnlineSalesDraftResponse> CompleteAsync(
        HttpClient client, OnlineSalesDraft draft,
        CompleteOnlineSalesDraftRequest command, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/complete")
        {
            Content = JsonContent.Create(command)
        };
        request.Headers.Add("Idempotency-Key", key);
        using var response = await client.SendAsync(request);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<CompleteOnlineSalesDraftResponse>()
            ?? throw new InvalidOperationException("Empty checkout response.");
    }

    private async Task<ReceivableEvidence> ReadReceivableAsync(Guid documentId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT r.ReceivableId,r.CustomerId,r.OriginalAmount,
                   r.OutstandingAmount,r.Status,r.DueDate,d.CreditAmount,
                   d.ProcessingStatus,j.Status,j.LastError
            FROM dbo.SalesDocuments d
            LEFT JOIN dbo.DocumentProcessingJobs j
              ON j.DocumentId=d.DocumentId AND j.DocumentType=d.DocumentType
            LEFT JOIN dbo.Receivables r ON r.SourceDocumentId=d.DocumentId
            WHERE d.DocumentId=@Id;
            """, connection);
        command.Parameters.AddWithValue("@Id", documentId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        if (reader.IsDBNull(0))
            throw new InvalidOperationException(
                $"Receivable missing. Credit={reader.GetDecimal(6)}; document={reader.GetString(7)}; job={(reader.IsDBNull(8) ? "none" : reader.GetString(8))}; error={(reader.IsDBNull(9) ? "none" : reader.GetString(9))}");
        return new(reader.GetGuid(0), reader.GetGuid(1), reader.GetDecimal(2),
            reader.GetDecimal(3), reader.GetString(4), reader.GetFieldValue<DateTimeOffset>(5));
    }

    private async Task EnsureAccountAsync(SqlConnection connection,
        SqlTransaction transaction, string code, string name, string type,
        bool requiresParty)
    {
        await ExecuteAsync(connection, transaction, """
            IF NOT EXISTS(SELECT 1 FROM dbo.AccountingAccounts
                WHERE TenantId=@TenantId AND Code=@Code)
              INSERT dbo.AccountingAccounts(
                AccountId,TenantId,Code,Name,AccountType,AllowsPosting,
                RequiresParty,IsActive,CreatedAt)
              VALUES(NEWID(),@TenantId,@Code,@Name,@Type,1,
                @RequiresParty,1,SYSDATETIMEOFFSET());
            """,
            new("@TenantId", fixture.TenantId), new("@Code", code),
            new("@Name", name), new("@Type", type),
            new("@RequiresParty", requiresParty));
    }

    private async Task AssertCommercialOnlyProcessingAsync(Guid documentId)
    {
        Assert.Equal(AccountingPostingStatuses.CommercialEffectsApplied,
            await ScalarAsync<string>(
                "SELECT Status FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id",
                documentId));
        Assert.False(await ScalarAsync<bool>(
            "SELECT AccountingEntryRequired FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id",
            documentId));
        Assert.Equal(0, await CountAsync(
            "AccountingEntries", "SourceDocumentId", documentId));
    }

    private async Task ReprocessAsync(Guid documentId, string documentType)
    {
        await using var scope = fixture.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<SqlAccountingPostingProcessor>()
            .ProcessAsync(documentId, documentType, fixture.BusinessId,
                CancellationToken.None);
    }

    private async Task<AccountingSettingsState> DisableAccountingAsync()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var read = new SqlCommand("""
            SELECT Status,FunctionalCurrencyCode,EffectiveFrom,OpeningBalanceMode,
              ActivationRequestedAt,ActivationRequestedByUserId,ActivatedAt,ActivatedByUserId
            FROM dbo.AccountingTenantSettings WITH(UPDLOCK,HOLDLOCK)
            WHERE TenantId=@TenantId;
            """, connection, (SqlTransaction)transaction))
        {
            read.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            await using var reader = await read.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            var state = new AccountingSettingsState(
                reader.GetString(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : DateOnly.FromDateTime(reader.GetDateTime(2)),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4),
                reader.IsDBNull(5) ? null : reader.GetGuid(5),
                reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
                reader.IsDBNull(7) ? null : reader.GetGuid(7));
            await reader.DisposeAsync();

            await using var command = new SqlCommand("""
                UPDATE dbo.AccountingTenantSettings
                SET Status=N'Disabled',EffectiveFrom=NULL,OpeningBalanceMode=NULL,
                    ActivationRequestedAt=NULL,ActivationRequestedByUserId=NULL,
                    ActivatedAt=NULL,ActivatedByUserId=NULL,UpdatedAt=SYSDATETIMEOFFSET()
                WHERE TenantId=@TenantId;
                """, connection, (SqlTransaction)transaction);
            command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
            await transaction.CommitAsync();
            return state;
        }
    }

    private async Task RestoreAccountingAsync(AccountingSettingsState state)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE dbo.AccountingTenantSettings
            SET Status=@Status,FunctionalCurrencyCode=@Currency,
                EffectiveFrom=@EffectiveFrom,OpeningBalanceMode=@OpeningMode,
                ActivationRequestedAt=@RequestedAt,
                ActivationRequestedByUserId=@RequestedBy,
                ActivatedAt=@ActivatedAt,ActivatedByUserId=@ActivatedBy,
                UpdatedAt=SYSDATETIMEOFFSET()
            WHERE TenantId=@TenantId;
            """;
        command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        command.Parameters.AddWithValue("@Status", state.Status);
        command.Parameters.AddWithValue("@Currency", state.FunctionalCurrencyCode);
        command.Parameters.AddWithValue("@EffectiveFrom",
            state.EffectiveFrom?.ToDateTime(TimeOnly.MinValue) ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@OpeningMode", state.OpeningBalanceMode ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@RequestedAt", state.ActivationRequestedAt ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@RequestedBy", state.ActivationRequestedByUserId ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@ActivatedAt", state.ActivatedAt ?? (object)DBNull.Value);
        command.Parameters.AddWithValue("@ActivatedBy", state.ActivatedByUserId ?? (object)DBNull.Value);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private sealed record AccountingSettingsState(
        string Status,
        string FunctionalCurrencyCode,
        DateOnly? EffectiveFrom,
        string? OpeningBalanceMode,
        DateTimeOffset? ActivationRequestedAt,
        Guid? ActivationRequestedByUserId,
        DateTimeOffset? ActivatedAt,
        Guid? ActivatedByUserId);

    private async Task EnsureMappingAsync(SqlConnection connection,
        SqlTransaction transaction, string category, string code)
    {
        await ExecuteAsync(connection, transaction, """
            IF NOT EXISTS(SELECT 1 FROM dbo.AccountingAccountMappings
                WHERE TenantId=@TenantId AND BusinessId IS NULL
                  AND Category=@Category AND EffectiveFrom='2026-01-01')
              INSERT dbo.AccountingAccountMappings(
                MappingId,TenantId,BusinessId,Category,AccountId,
                EffectiveFrom,CreatedAt)
              SELECT NEWID(),@TenantId,NULL,@Category,AccountId,
                '2026-01-01',SYSDATETIMEOFFSET()
              FROM dbo.AccountingAccounts
              WHERE TenantId=@TenantId AND Code=@Code;
            """, new("@TenantId", fixture.TenantId),
            new("@Category", category), new("@Code", code));
    }

    private static async Task ExecuteAsync(SqlConnection connection,
        SqlTransaction? transaction, string sql, params SqlParameter[] parameters)
    {
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<HttpResponseMessage> SendAsync<T>(
        HttpClient client, string url, T body, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request);
    }

    private async Task<T> ScalarAsync<T>(string sql, Guid id)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@Id", id);
        return (T)Convert.ChangeType((await command.ExecuteScalarAsync())!, typeof(T));
    }

    private async Task<Guid> AccountIdByCodeAsync(string code)
    {
        await using var connection=new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command=new SqlCommand(
            "SELECT AccountId FROM dbo.AccountingAccounts WHERE TenantId=@TenantId AND Code=@Code",connection);
        command.Parameters.AddWithValue("@TenantId",fixture.TenantId);
        command.Parameters.AddWithValue("@Code",code);
        return (Guid)(await command.ExecuteScalarAsync() ?? throw new InvalidOperationException("Missing test account."));
    }

    private async Task<Guid?> NullableGuidAsync(string sql, Guid id)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@Id", id);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? null : (Guid)value;
    }

    private Task<int> CountAsync(string table, string column, Guid id)
    {
        Assert.Contains($"{table}:{column}", new[]
        {
            "SalesPayments:DocumentId",
            "ReceivableTransactions:SourceDocumentId",
            "AccountingEntries:SourceDocumentId",
            "AccountingSourceDocuments:SourceDocumentId",
            "AccountingPostingJobs:SourceDocumentId",
            "CustomerPaymentApplications:PaymentId",
            "CustomerPaymentTenders:PaymentId",
            "CustomerPayments:PaymentId",
            "ServerOutboxMessages:DocumentId"
        });
        return ScalarAsync<int>(
            $"SELECT COUNT(*) FROM dbo.[{table}] WHERE [{column}]=@Id", id);
    }

    private async Task<decimal> AccountAmountAsync(
        Guid documentId, string code, bool debit)
    {
        Assert.Contains(code, new[] { "110505", "130505" });
        var column = debit ? "Debit" : "Credit";
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand($"""
            SELECT COALESCE(SUM(l.[{column}]),0)
            FROM dbo.AccountingEntries e
            INNER JOIN dbo.AccountingEntryLines l ON l.EntryId=e.EntryId
            INNER JOIN dbo.AccountingAccounts a ON a.AccountId=l.AccountId
            WHERE e.SourceDocumentId=@Id AND a.Code=@Code;
            """, connection);
        command.Parameters.AddWithValue("@Id", documentId);
        command.Parameters.AddWithValue("@Code", code);
        return Convert.ToDecimal(await command.ExecuteScalarAsync());
    }

    private sealed record ReceivableEvidence(
        Guid ReceivableId, Guid CustomerId, decimal OriginalAmount,
        decimal OutstandingAmount, string Status, DateTimeOffset DueDate);
}
