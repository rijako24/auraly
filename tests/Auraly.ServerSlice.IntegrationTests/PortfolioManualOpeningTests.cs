using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Auraly.Commerce.Accounting.Contracts;
using Auraly.Contracts.Payables;
using Microsoft.Data.SqlClient;

namespace Auraly.ServerSlice.IntegrationTests;

public sealed partial class PayablesVerticalSliceTests
{
    [Theory]
    [InlineData("General", false, 0)]
    [InlineData("Payable", false, 1)]
    [InlineData("General", true, 1)]
    [InlineData("Payable", true, 1)]
    public async Task Manual_transport_voucher_opens_only_supplier_debt(string function, bool automatic, int expected)
    {
        await ConfigureSeriesAndAccountingAsync(Guid.NewGuid());
        using var client = fixture.CreateAdminClient(AccountingPermissionCodes.Read, AccountingPermissionCodes.Configure,
            AccountingPermissionCodes.ManualCreate, AccountingPermissionCodes.ManualSend, PayablesPermissionCodes.Read, PayablesPermissionCodes.RegisterPayment);
        var expense = await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(fixture, client, "5135", "Expense", "General", "Debit");
        var tax = await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(fixture, client, "2408", "Liability", "General", "Debit");
        var creditor = await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(fixture, client, "2335", "Liability", function, "Credit");
        if (automatic)
        {
            var pathAccount = $"/api/commerce/v1/accounting/accounts/{creditor.AccountId}";
            using var mark = await client.PutAsJsonAsync(pathAccount,
                new UpdateAccountingAccountRequest(creditor.Name, true, creditor.RowVersion!, new("Payable", "Credit", null, null, null)));
            Assert.True(mark.IsSuccessStatusCode, await mark.Content.ReadAsStringAsync());
            creditor = (await mark.Content.ReadFromJsonAsync<AccountingAccountView>())!;
            Assert.Equal("Payable", creditor.Semantics?.FinancialFunction);
            using var invalid = await client.PutAsJsonAsync($"/api/commerce/v1/accounting/accounts/{expense.AccountId}",
                new UpdateAccountingAccountRequest(expense.Name, true, expense.RowVersion!, new("Payable", "Credit", null, null, null)));
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        var at = new DateTimeOffset(2026, 8, 10, 10, 0, 0, TimeSpan.FromHours(-5));
        var id = Guid.NewGuid();
        var capture = new SaveVoucherDraftRequest(id, AccountingManualDocumentTypes.ManualVoucher, at,
            "MANUAL_VOUCHER", "Transporte", automatic ? null : $"TRANS-{id:N}",
            [new(expense.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "", 4_582_000m, 0m, LineId: Guid.NewGuid()),
             new(tax.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "", 5_000m, 0m, LineId: Guid.NewGuid()),
             new(creditor.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "", 0m, 4_587_000m,
                LineId: Guid.NewGuid(), DueDate: !automatic && expected == 1 ? at.AddDays(30) : null)], null, null,
            MainPartyId: fixture.SupplierPartyId, PayloadVersion: 4, VoucherTypeCode: "Accounting");
        var path = $"/api/commerce/v1/accounting/manual/drafts/{id}";
        using var draft = await client.PutAsJsonAsync(path, capture);
        Assert.True(draft.IsSuccessStatusCode, await draft.Content.ReadAsStringAsync());
        var saved = (await draft.Content.ReadFromJsonAsync<VoucherDraftView>())!;
        using var sent = await client.PostAsJsonAsync(path + "/send", new SendVoucherDraftRequest(saved.RowVersion));
        Assert.True(sent.IsSuccessStatusCode, await sent.Content.ReadAsStringAsync());
        var posted = (await client.GetFromJsonAsync<VoucherDraftView>(path))!;
        Assert.Equal("Posted", posted.Status);
        Assert.Equal(expected, posted.FinancialEffects!.Positions.Count);
        if (automatic)
        {
            using var replay = await client.PostAsJsonAsync(path + "/send", new SendVoucherDraftRequest(saved.RowVersion));
            Assert.True(replay.IsSuccessStatusCode, await replay.Content.ReadAsStringAsync());
            // The first posting can lock the nature and change the account's row version.
            var account = (await client.GetFromJsonAsync<AccountingAccountOptionPage>(
                $"/api/commerce/v1/accounting/account-options?accountId={creditor.AccountId}&page=1&pageSize=1"))!.Items.Single();
            Assert.Equal("Payable", account.Semantics?.FinancialFunction);
            using var unmark = await client.PutAsJsonAsync($"/api/commerce/v1/accounting/accounts/{account.AccountId}",
                new UpdateAccountingAccountRequest(account.Name, account.RequiresParty, account.RowVersion!, new("General", "Credit", null, null, null)));
            Assert.Equal(HttpStatusCode.Conflict, unmark.StatusCode);
            var positionId = Assert.Single(posted.FinancialEffects.Positions).PositionId;
            var choices = await client.GetFromJsonAsync<AccountingOpenPositionPage>(
                $"/api/commerce/v1/accounting/open-positions?subledgerKind=Payable&subledgerId={positionId}&page=1&pageSize=10");
            var choice = Assert.Single(choices!.Items);
            Assert.Equal("Transporte", choice.Observation);
            Assert.Equal(account.AccountId, choice.AccountId);
            Assert.Equal(fixture.BusinessId, choice.CostCenterId);
            Assert.Null(choice.OpeningLinkIssue);
            var supplierDebts = await client.GetFromJsonAsync<PayablePage>(
                $"/api/commerce/v1/payables?payableId={positionId}&page=1&pageSize=10");
            Assert.Equal("Transporte", Assert.Single(supplierDebts!.Items).Observation);
            Assert.Equal(1, await ScalarAsync<int>("""
                SELECT COUNT(*) FROM dbo.Payables p
                JOIN dbo.Suppliers s ON p.SupplierId=s.SupplierId
                JOIN dbo.AccountingEntries e ON p.OpeningEntryId=e.EntryId
                JOIN dbo.AccountingEntryLines l ON l.EntryId=e.EntryId AND l.LineNumber=p.OpeningEntryLineNumber
                WHERE p.SourceDocumentId=@Id AND p.DocumentNumber=e.EntryNumber AND l.PartyId=s.PartyId
                  AND p.DueDate=DATEADD(day,s.DefaultPaymentDueDays,e.OccurredAt)
                """, id));
        }
        Assert.Equal(expected, await ScalarAsync<int>("""
            SELECT COUNT(*) FROM dbo.Payables p
            JOIN dbo.AccountingEntryLines l ON l.EntryId=p.OpeningEntryId AND l.LineNumber=p.OpeningEntryLineNumber
            WHERE p.SourceDocumentId=@Id AND l.Credit=4587000 AND p.OutstandingAmount=l.Credit
            """, id));
        if (automatic)
        {
            var positionId = posted.FinancialEffects.Positions.Single().PositionId;
            var payment = new ConfirmSupplierPaymentRequest(Guid.NewGuid(), fixture.BusinessId, fixture.SupplierId,
                at.AddDays(1), "COP", "Pago posterior a desmarcar la cuenta",
                [new SupplierPaymentAllocationRequest(positionId, 100m)],
                [new(SupplierPaymentMethods.Cash, 100m, 100m)], CostCenterId: fixture.BusinessId);
            using var response = await SendAsync(client, "/api/commerce/v1/payable-payments/confirm", payment, payment.PaymentId.ToString("N"));
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            Assert.Equal(4_586_900m, await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Payables WHERE PayableId=@Id", positionId));
        }
    }

    [Fact]
    public async Task A_draft_reviews_the_new_function_before_it_can_open_a_supplier_balance()
    {
        await ConfigureSeriesAndAccountingAsync(Guid.NewGuid());
        using var client = fixture.CreateAdminClient(AccountingPermissionCodes.Read, AccountingPermissionCodes.Configure,
            AccountingPermissionCodes.ManualCreate, AccountingPermissionCodes.ManualSend, PayablesPermissionCodes.Read);
        var expense = await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(fixture, client,
            "5135", "Expense", "General", "Debit");
        var supplierAccount = await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(fixture, client,
            "2335", "Liability", "General", "Credit");
        var documentId = Guid.NewGuid();
        var path = $"/api/commerce/v1/accounting/manual/drafts/{documentId}";
        var request = new SaveVoucherDraftRequest(documentId, AccountingManualDocumentTypes.ManualVoucher,
            new DateTimeOffset(2026, 8, 10, 10, 0, 0, TimeSpan.FromHours(-5)), "MANUAL_VOUCHER", "Borrador por revisar", null,
            [new(expense.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "", 6000m, 0, LineId: Guid.NewGuid()),
             new(supplierAccount.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "", 0, 6000m, LineId: Guid.NewGuid())],
            null, null, MainPartyId: fixture.SupplierPartyId, PayloadVersion: 4, VoucherTypeCode: "Accounting");
        using var saved = await client.PutAsJsonAsync(path, request);
        saved.EnsureSuccessStatusCode();
        var draft = (await saved.Content.ReadFromJsonAsync<VoucherDraftView>())!;
        using var configured = await client.PutAsJsonAsync($"/api/commerce/v1/accounting/accounts/{supplierAccount.AccountId}",
            new UpdateAccountingAccountRequest(supplierAccount.Name, true, supplierAccount.RowVersion!,
                new("Payable", "Credit", null, null, null)));
        configured.EnsureSuccessStatusCode();

        var needsReview = (await client.GetFromJsonAsync<VoucherDraftView>(path))!;
        Assert.False(needsReview.CanSend);
        Assert.Contains("Cambió la función", needsReview.Lines[1].ValidationError);
        using var refused = await client.PostAsJsonAsync(path + "/send", new SendVoucherDraftRequest(draft.RowVersion));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Payables WHERE SourceDocumentId=@Id", documentId));

        using var reviewed = await client.PutAsJsonAsync(path, request with { RowVersion = draft.RowVersion });
        reviewed.EnsureSuccessStatusCode();
        var ready = (await reviewed.Content.ReadFromJsonAsync<VoucherDraftView>())!;
        Assert.True(ready.CanSend);
        using var sent = await client.PostAsJsonAsync(path + "/send", new SendVoucherDraftRequest(ready.RowVersion));
        Assert.True(sent.IsSuccessStatusCode, await sent.Content.ReadAsStringAsync());
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Payables WHERE SourceDocumentId=@Id", documentId));
    }

    [Fact]
    public async Task Manual_transport_voucher_uses_only_the_selected_auxiliary_not_its_sibling_or_parent()
    {
        await ConfigureSeriesAndAccountingAsync(Guid.NewGuid());
        using var client = fixture.CreateAdminClient(AccountingPermissionCodes.Read, AccountingPermissionCodes.Configure,
            AccountingPermissionCodes.ManualCreate, AccountingPermissionCodes.ManualSend, PayablesPermissionCodes.Read);
        var sibling = await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(fixture, client, "2335", "Liability", "General", "Credit");
        var expense = await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(fixture, client, "5135", "Expense", "General", "Debit");
        var prefix = sibling.Code[..^2];
        const string accounts = "/api/commerce/v1/accounting/accounts";
        var create = new CreateAccountingAccountRequest(Guid.NewGuid(), fixture.TenantId, prefix + "02", "Transporte", "Liability",
            true, true, new("Payable", "Credit", null, null, null));
        using var summary = await client.PostAsJsonAsync(accounts, create with { AccountId = Guid.NewGuid(), Code = "239812", AllowsPosting = false });
        Assert.Equal(HttpStatusCode.BadRequest, summary.StatusCode);
        using var add = await client.PostAsJsonAsync(accounts, create);
        Assert.True(add.IsSuccessStatusCode, await add.Content.ReadAsStringAsync());
        Assert.Equal("Payable", (await add.Content.ReadFromJsonAsync<AccountingAccountView>())!.Semantics?.FinancialFunction);
        var id = Guid.NewGuid();
        var capture = new SaveVoucherDraftRequest(id, AccountingManualDocumentTypes.ManualVoucher,
            new DateTimeOffset(2026, 8, 10, 10, 0, 0, TimeSpan.FromHours(-5)), "MANUAL_VOUCHER", "Dos auxiliares", null,
            [new(expense.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "", 5000m, 0m, LineId: Guid.NewGuid()),
             new(sibling.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "", 0m, 1000m, LineId: Guid.NewGuid()),
             new(create.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "", 0m, 4000m, LineId: Guid.NewGuid())],
            null, null, MainPartyId: fixture.SupplierPartyId, PayloadVersion: 4, VoucherTypeCode: "Accounting");
        var path = $"/api/commerce/v1/accounting/manual/drafts/{id}";
        using var draft = await client.PutAsJsonAsync(path, capture);
        Assert.True(draft.IsSuccessStatusCode, await draft.Content.ReadAsStringAsync());
        var saved = (await draft.Content.ReadFromJsonAsync<VoucherDraftView>())!;
        Assert.Equal("General", saved.Lines[1].AccountFunction);
        Assert.Equal("Payable", saved.Lines[2].AccountFunction);
        using var send = await client.PostAsJsonAsync(path + "/send", new SendVoucherDraftRequest(saved.RowVersion));
        Assert.True(send.IsSuccessStatusCode, await send.Content.ReadAsStringAsync());
        var posted = (await client.GetFromJsonAsync<VoucherDraftView>(path))!;
        Assert.Equal("Posted", posted.Status);
        var position = Assert.Single(posted.FinancialEffects!.Positions);
        Assert.Equal(create.AccountId, position.AccountId);
        Assert.Equal(4000m, position.Amount);
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Payables WHERE SourceDocumentId=@Id", id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manual_payable_openings_bind_each_source_line_and_reuse_native_payment_application(bool differentAccounts)
    {
        await ConfigureSeriesAndAccountingAsync(Guid.NewGuid());
        using var client = fixture.CreateAdminClient(AccountingPermissionCodes.Read, AccountingPermissionCodes.Configure,
            AccountingPermissionCodes.ManualCreate, AccountingPermissionCodes.ManualSend, AccountingPermissionCodes.Retry,
            PayablesPermissionCodes.Read, PayablesPermissionCodes.RegisterPayment);
        var expense = await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(fixture, client, "5198", "Expense", "General", "Debit");
        var first = await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(fixture, client, "2298", "Liability", "Payable", "Credit");
        var second = differentAccounts ? await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(fixture, client, "2297", "Liability", "Payable", "Credit") : first;
        var at = new DateTimeOffset(2026, 8, 10, 10, 0, 0, TimeSpan.FromHours(-5));
        var id = Guid.NewGuid();
        var capture = new SaveVoucherDraftRequest(id, AccountingManualDocumentTypes.ManualVoucher, at,
            "MANUAL_VOUCHER", "Dos obligaciones del mismo proveedor", $"AP-{id:N}",
            [new(expense.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "Gasto reconocido", 3_000m, 0m, LineId: Guid.NewGuid()),
                new(first.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "Primera obligación", 0m, 1_000m,
                    "FACTURA-UNO", Guid.NewGuid(), DueDate: at.AddDays(-15)),
                new(second.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "Segunda obligación", 0m, 2_000m,
                    "FACTURA-DOS", Guid.NewGuid(), DueDate: at.AddDays(30))], null, null,
            MainPartyId: fixture.SupplierPartyId, PayloadVersion: 4, VoucherTypeCode: "Accounting");
        var path = $"/api/commerce/v1/accounting/manual/drafts/{id}";
        var invalid = capture with { Lines = capture.Lines.Select((line, index) => index == 1 ? line with { DueDate = null } : line).ToArray() };
        VoucherDraftView saved;
        using (var response = await client.PutAsJsonAsync(path, invalid))
        {
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            saved = (await response.Content.ReadFromJsonAsync<VoucherDraftView>())!;
        }
        using (var response = await client.PostAsJsonAsync(path + "/send", new SendVoucherDraftRequest(saved.RowVersion)))
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("vencimiento", await response.Content.ReadAsStringAsync());
        }
        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AccountingSourceDocuments WHERE SourceDocumentId=@Id", id));
        using (var response = await client.PutAsJsonAsync(path, capture with { RowVersion = saved.RowVersion }))
        {
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            saved = (await response.Content.ReadFromJsonAsync<VoucherDraftView>())!;
        }
        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Payables WHERE SourceDocumentId=@Id", id));

        // Fail after the shared opening batch, during its journal binding. The
        // source stays accepted, but neither debt nor opening GL may survive.
        using (var fault = new InventoryBalanceProcessingTests.CommandCounter(
            new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog,
            commandFilter: command => command.CommandText.Contains("DECLARE @OpeningLines TABLE", StringComparison.Ordinal),
            beforeExecute: command =>
            {
                var journal = JsonNode.Parse((string)command.Parameters["@Lines"].Value)!.AsArray();
                var line = journal.Single(item => item!["SourceLineId"]!.GetValue<Guid>() == capture.Lines[2].LineId);
                line!["SourceLineId"] = Guid.NewGuid();
                command.Parameters["@Lines"].Value = journal.ToJsonString();
            }))
        using (var response = await client.PostAsJsonAsync(path + "/send", new SendVoucherDraftRequest(saved.RowVersion)))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.Equal(1, fault.Count);
        }
        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Payables WHERE SourceDocumentId=@Id", id));
        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.PayableTransactions WHERE SourceDocumentId=@Id", id));
        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AccountingEntries WHERE SourceDocumentId=@Id", id));
        var accepted = (await client.GetFromJsonAsync<VoucherDraftView>(path))!;
        Assert.Equal(2, accepted.FinancialEffects!.Positions.Count);
        Assert.Empty(accepted.FinancialEffects.Payments);
        using (var response = await client.PostAsJsonAsync(path + "/send", new SendVoucherDraftRequest(saved.RowVersion)))
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Payables WHERE SourceDocumentId=@Id", id));
        using (var writes = new InventoryBalanceProcessingTests.CommandCounter(
            new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog,
            commandFilter: command => command.CommandText.Contains("INSERT dbo.Payables", StringComparison.Ordinal)))
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var response = await client.PostAsync($"/api/commerce/v1/accounting/postings/{id}/retry", null);
                Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            }
            Assert.Equal(1, writes.Count);
        }
        var posted = (await client.GetFromJsonAsync<VoucherDraftView>(path))!;
        Assert.Equal("Posted", posted.Status);
        Assert.Equal(accepted.FinancialEffects.Positions.Select(item => item.PositionId), posted.FinancialEffects!.Positions.Select(item => item.PositionId));
        Assert.Equal(2, await ScalarAsync<int>("""
            SELECT COUNT(*) FROM dbo.Payables p
            JOIN dbo.Suppliers supplier ON supplier.SupplierId=p.SupplierId
            JOIN dbo.AccountingEntryLines line ON line.EntryId=p.OpeningEntryId AND line.LineNumber=p.OpeningEntryLineNumber
            JOIN dbo.AccountingEntries entry ON entry.EntryId=line.EntryId AND entry.SourceDocumentId=p.SourceDocumentId
            WHERE p.SourceDocumentId=@Id AND p.SourceLineId=line.SourceLineId AND p.OriginalAmount=line.Credit
              AND line.PartyId=supplier.PartyId AND line.Debit=0
            """, id));
        Assert.Equal(2, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.PayableTransactions WHERE SourceDocumentId=@Id AND TransactionType=N'Opening'", id));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id", id));
        foreach (var effect in posted.FinancialEffects.Positions)
        {
            Assert.Equal(capture.Lines.Single(line => line.LineId == effect.SourceLineId).DueDate, effect.DueDate);
            var page = await client.GetFromJsonAsync<AccountingOpenPositionPage>(
                $"/api/commerce/v1/accounting/open-positions?subledgerKind=Payable&subledgerId={effect.PositionId}&page=1&pageSize=10");
            var position = Assert.Single(page!.Items);
            Assert.Null(position.OpeningLinkIssue);
            Assert.Equal(effect.AccountId, position.AccountId);
            Assert.Equal(fixture.BusinessId, position.CostCenterId);
            Assert.Equal(effect.Amount, position.AvailableAmount);
        }
        var payment = new ConfirmSupplierPaymentRequest(Guid.NewGuid(), fixture.BusinessId, fixture.SupplierId,
            at.AddDays(1), "COP", "Pago asistido de obligaciones manuales",
            posted.FinancialEffects.Positions.Select(item => new SupplierPaymentAllocationRequest(item.PositionId, 100m)).ToArray(),
            [new(SupplierPaymentMethods.Cash, 200m, 200m)], CostCenterId: fixture.BusinessId);
        using (var writes = PortfolioOriginalAccountScenario.CountApplicationWrites(fixture))
        using (var response = await SendAsync(client, "/api/commerce/v1/payable-payments/confirm", payment, payment.PaymentId.ToString("N")))
        {
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            Assert.Equal(1, writes.Count);
        }
        foreach (var opening in posted.FinancialEffects.Positions)
            Assert.Equal(opening.Amount - 100m, await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Payables WHERE PayableId=@Id", opening.PositionId));
        await PortfolioOriginalAccountScenario.AssertOriginalLinesAsync(fixture, false, payment.PaymentId, differentAccounts ? 2 : 1);

    }
}
