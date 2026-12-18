using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Auraly.Commerce.Accounting.Contracts;
using Microsoft.Data.SqlClient;

namespace Auraly.ServerSlice.IntegrationTests;

public sealed partial class AccountingVoucherDraftTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Manual_opening_correction_replaces_only_untouched_positions(bool payable, bool adjusted)
    {
        using var client = fixture.CreateAdminClient(AccountingPermissionCodes.Read,
            AccountingPermissionCodes.Configure, AccountingPermissionCodes.Activate,
            AccountingPermissionCodes.ManualCreate, AccountingPermissionCodes.ManualSend,
            AccountingPermissionCodes.CorrectJournalVoucher);
        const string accounting = "/api/commerce/v1/accounting";
        using var defaults = await client.PutAsJsonAsync(accounting + "/defaults", new { });
        Assert.True(defaults.IsSuccessStatusCode, await defaults.Content.ReadAsStringAsync());
        using var activation = await client.PostAsJsonAsync(accounting + "/activate",
            new ActivateAccountingRequest(new(2026, 1, 1), "COP", "ZeroDeclared"));
        Assert.True(activation.IsSuccessStatusCode, await activation.Content.ReadAsStringAsync());
        var kind = payable ? "Payable" : "Receivable";
        var amountAccount = await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(
            fixture, client, payable ? "2298" : "1398", payable ? "Liability" : "Asset", kind,
            payable ? "Credit" : "Debit");
        var counterpart = await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(
            fixture, client, payable ? "5198" : "4198", payable ? "Expense" : "Revenue", "General", payable ? "Debit" : "Credit");
        var date = new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.FromHours(-5));
        var documentId = Guid.NewGuid();
        var partyId = fixture.SupplierPartyId;
        var documentPath = $"{accounting}/manual/drafts/{documentId:D}";
        var draft = new SaveVoucherDraftRequest(documentId, AccountingManualDocumentTypes.ManualVoucher,
            date, "MANUAL_VOUCHER", "Obligación de prueba", "OB-1",
            [new(amountAccount.AccountId, partyId, fixture.BusinessId, "Obligación", payable ? 0 : 100, payable ? 100 : 0,
                 LineId: Guid.NewGuid(), DueDate: date.AddDays(30)),
             new(counterpart.AccountId, partyId, fixture.BusinessId, "Contrapartida", payable ? 100 : 0, payable ? 0 : 100,
                 LineId: Guid.NewGuid())], null, null, MainPartyId: partyId, PayloadVersion: 4, VoucherTypeCode: "Accounting");
        using var savedResponse = await client.PutAsJsonAsync(documentPath, draft);
        Assert.True(savedResponse.IsSuccessStatusCode, await savedResponse.Content.ReadAsStringAsync());
        var saved = (await savedResponse.Content.ReadFromJsonAsync<VoucherDraftView>())!;
        using var sentResponse = await client.PostAsJsonAsync(documentPath + "/send", new SendVoucherDraftRequest(saved.RowVersion));
        Assert.True(sentResponse.IsSuccessStatusCode, await sentResponse.Content.ReadAsStringAsync());
        var sent = (await sentResponse.Content.ReadFromJsonAsync<VoucherDraftView>())!;
        Assert.Equal("Posted", sent.Status);
        var original = Assert.Single(sent.FinancialEffects!.Positions);
        if (adjusted)
        {
            using var adjustment = await client.PostAsJsonAsync(accounting + "/manual/account-adjustments",
                new ConfirmAccountAdjustmentRequest(Guid.NewGuid(), fixture.BusinessId, kind, original.PositionId, "Decrease",
                    10m, counterpart.AccountId, fixture.BusinessId, date, "MANUAL_VOUCHER", "Ajuste previo"));
            Assert.True(adjustment.IsSuccessStatusCode, await adjustment.Content.ReadAsStringAsync());
        }

        var correctionId = Guid.NewGuid();
        var correctionPath = $"{accounting}/manual/vouchers/{documentId:D}/correction";
        var request = new CorrectJournalVoucherRequest(correctionId, date.AddDays(1), "Corregir obligación",
            "Obligación corregida", [new(amountAccount.AccountId, partyId, fixture.BusinessId, "Obligación corregida",
                payable ? 0 : 85, payable ? 85 : 0, null, Guid.NewGuid(), date.AddDays(40), "OB-2", original.PartySiteId),
            new(counterpart.AccountId, partyId, fixture.BusinessId, "Contrapartida corregida",
                payable ? 85 : 0, payable ? 0 : 85, null, Guid.NewGuid())]);
        using var accepted = await client.PostAsJsonAsync(correctionPath, request);
        if (adjusted)
            Assert.Equal(HttpStatusCode.Conflict, accepted.StatusCode);
        else
        {
            Assert.True(accepted.IsSuccessStatusCode, await accepted.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
            using var replay = await client.PostAsJsonAsync(correctionPath, request);
            Assert.True(replay.IsSuccessStatusCode, await replay.Content.ReadAsStringAsync());
            Assert.True((await replay.Content.ReadFromJsonAsync<AccountingManualDocumentAcceptance>())!.IsDuplicate);
            var reopened = (await client.GetFromJsonAsync<VoucherDraftView>(documentPath))!;
            Assert.Equal(correctionId, reopened.ReversalDocumentId);
            Assert.Equal("Posted", reopened.ReversalStatus);
        }

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand($"""
            SELECT SourceDocumentId,OutstandingAmount,Status FROM dbo.[{(payable ? "Payables" : "Receivables")}]
            WHERE BusinessId=@BusinessId AND SourceDocumentId IN(@Original,@Correction);
            """, connection);
        command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        command.Parameters.AddWithValue("@Original", documentId);
        command.Parameters.AddWithValue("@Correction", correctionId);
        var positions = new Dictionary<Guid, (decimal Outstanding, string Status)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) positions.Add(reader.GetGuid(0), (reader.GetDecimal(1), reader.GetString(2)));
        Assert.Equal(adjusted ? (90m, "PartiallyPaid") : (0m, "Cancelled"), positions[documentId]);
        Assert.Equal(adjusted ? 1 : 2, positions.Count);
        if (!adjusted) Assert.Equal((85m, "Open"), positions[correctionId]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Plain_journal_posts_one_linked_correction_or_cancellation(bool correction)
    {
        using var client = fixture.CreateAdminClient(AccountingPermissionCodes.Read,
            AccountingPermissionCodes.Configure, AccountingPermissionCodes.Activate,
            AccountingPermissionCodes.ManualCreate, AccountingPermissionCodes.ManualSend,
            AccountingPermissionCodes.CorrectJournalVoucher);
        using (var defaults = await client.PutAsJsonAsync("/api/commerce/v1/accounting/defaults", new { }))
            Assert.True(defaults.IsSuccessStatusCode, await defaults.Content.ReadAsStringAsync());
        using (var activation = await client.PostAsJsonAsync("/api/commerce/v1/accounting/activate",
            new ActivateAccountingRequest(new(2026, 1, 1), "COP", "ZeroDeclared")))
            Assert.True(activation.IsSuccessStatusCode, await activation.Content.ReadAsStringAsync());
        var debit = await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(
            fixture, client, "5198", "Expense", "General", "Debit");
        var credit = await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(
            fixture, client, "2398", "Liability", "General", "Credit");
        var occurredAt = new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.FromHours(-5));
        var documentId = Guid.NewGuid();
        var draft = new SaveVoucherDraftRequest(documentId, AccountingManualDocumentTypes.ManualVoucher,
            occurredAt, "MANUAL_VOUCHER", "Asiento de prueba", null,
            [new(debit.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "Gasto", 100m, 0m, LineId: Guid.NewGuid(), BaseAmount: 23m),
             new(credit.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "Contrapartida", 0m, 100m, LineId: Guid.NewGuid())],
            null, null, MainPartyId: fixture.SupplierPartyId, PayloadVersion: 4,
            VoucherTypeCode: "Accounting");
        var path = $"/api/commerce/v1/accounting/manual/drafts/{documentId:D}";
        using var savedResponse = await client.PutAsJsonAsync(path, draft);
        Assert.True(savedResponse.IsSuccessStatusCode, await savedResponse.Content.ReadAsStringAsync());
        var saved = (await savedResponse.Content.ReadFromJsonAsync<VoucherDraftView>())!;
        using var sentResponse = await client.PostAsJsonAsync(path + "/send", new SendVoucherDraftRequest(saved.RowVersion));
        Assert.True(sentResponse.IsSuccessStatusCode, await sentResponse.Content.ReadAsStringAsync());
        var sent = (await sentResponse.Content.ReadFromJsonAsync<VoucherDraftView>())!;
        Assert.Equal("Posted", sent.Status);

        var forged = new ConfirmManualAccountingVoucherRequest(Guid.NewGuid(), fixture.BusinessId,
            occurredAt.AddDays(1), "MANUAL_VOUCHER", "Anulación adulterada",
            [new(debit.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "Gasto", 0m, 101m),
             new(credit.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "Contrapartida", 101m, 0m)],
            fixture.SupplierPartyId, ReversesDocumentId: documentId);
        using (var denied = await client.PostAsJsonAsync("/api/commerce/v1/accounting/manual/vouchers", forged))
            Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);

        var cancellation = new CancelManualAccountingVoucherRequest(Guid.NewGuid(), occurredAt.AddDays(1));
        var replacement = new CorrectJournalVoucherRequest(cancellation.CancellationId, cancellation.OccurredAt,
            "Corregir el importe digitado", "Asiento corregido",
            [new(debit.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "Gasto", 85m, 0m, null),
             new(credit.AccountId, fixture.SupplierPartyId, fixture.BusinessId, "Contrapartida", 0m, 85m, null)]);
        var pathSuffix = correction ? "correction" : "cancel";
        var correctionPath = $"/api/commerce/v1/accounting/manual/vouchers/{documentId:D}/{pathSuffix}";
        Task<HttpResponseMessage> SendChangeAsync(Guid id) => correction
            ? client.PostAsJsonAsync(correctionPath, replacement with { CorrectionId = id })
            : client.PostAsJsonAsync(correctionPath, cancellation with { CancellationId = id });
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        if (correction)
        {
            using var noPermission = fixture.CreateAdminClient(AccountingPermissionCodes.Read, AccountingPermissionCodes.ManualSend);
            using var forbidden = await noPermission.PostAsJsonAsync(correctionPath, replacement);
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            var unbalanced = replacement with { Lines = [replacement.Lines[0] with { Debit = 84m }, replacement.Lines[1]] };
            using var rejected = await client.PostAsJsonAsync(correctionPath, unbalanced);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);

            await using var period = new SqlCommand("""
                UPDATE period SET Status=@Status FROM dbo.AccountingPeriods period
                JOIN dbo.AccountingEntries entry ON entry.TenantId=period.TenantId AND entry.PeriodId=period.PeriodId
                WHERE entry.EntryId=@EntryId AND period.TenantId=@TenantId;
                """, connection);
            period.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            period.Parameters.AddWithValue("@EntryId", sent.Row.EntryId!.Value);
            var status = period.Parameters.Add("@Status", System.Data.SqlDbType.NVarChar, 16);
            status.Value = "Closed";
            Assert.Equal(1, await period.ExecuteNonQueryAsync());
            try
            {
                using var blocked = await SendChangeAsync(cancellation.CancellationId);
                Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
                var problem = await blocked.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Contains("período del comprobante original", problem.GetProperty("detail").GetString());
            }
            finally
            {
                status.Value = "Open";
                Assert.Equal(1, await period.ExecuteNonQueryAsync());
            }
        }
        var simultaneous = await Task.WhenAll(SendChangeAsync(cancellation.CancellationId), SendChangeAsync(cancellation.CancellationId));
        using var first = simultaneous[0];
        using var concurrent = simultaneous[1];
        Assert.True(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.True(concurrent.IsSuccessStatusCode, await concurrent.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Accepted, concurrent.StatusCode);
        var firstResult = (await first.Content.ReadFromJsonAsync<AccountingManualDocumentAcceptance>())!;
        var concurrentResult = (await concurrent.Content.ReadFromJsonAsync<AccountingManualDocumentAcceptance>())!;
        Assert.Equal(firstResult.DocumentId, concurrentResult.DocumentId);
        Assert.NotEqual(firstResult.IsDuplicate, concurrentResult.IsDuplicate);
        using var replay = await SendChangeAsync(cancellation.CancellationId);
        Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
        using var duplicate = await SendChangeAsync(Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        var reopened = (await client.GetFromJsonAsync<VoucherDraftView>(path))!;
        Assert.Equal(cancellation.CancellationId, reopened.ReversalDocumentId);
        Assert.Equal("Posted", reopened.ReversalStatus);
        Assert.Equal(correction ? replacement.Reason : null, reopened.ReversalCorrectionReason);
        var listed = (await client.GetFromJsonAsync<AccountingDocumentPage>(
            "/api/commerce/v1/accounting/documents?from=2026-10-26&to=2026-10-28&page=1&pageSize=25"))!;
        var originalRow = Assert.Single(listed.Items.Where(item => item.SourceDocumentId == documentId));
        Assert.Equal(cancellation.CancellationId, originalRow.ReversalDocumentId);
        Assert.Equal("Posted", originalRow.ReversalStatus);
        Assert.Equal(correction, originalRow.ReversalIsCorrection);

        await using var command = new SqlCommand("""
            SELECT COUNT(*) FROM dbo.AccountingSourceDocuments
            WHERE TenantId=@TenantId AND BusinessId=@BusinessId AND ReversesDocumentId=@OriginalId;
            SELECT original.Debit,original.Credit,reversed.Debit,reversed.Credit,original.BaseAmount,reversed.BaseAmount
            FROM dbo.AccountingEntries source
            JOIN dbo.AccountingEntries cancellation ON cancellation.SourceDocumentId=@CancellationId
              AND cancellation.TenantId=source.TenantId AND cancellation.BusinessId=source.BusinessId
            JOIN dbo.AccountingEntryLines original ON original.EntryId=source.EntryId
            JOIN dbo.AccountingEntryLines reversed ON reversed.EntryId=cancellation.EntryId
              AND reversed.LineNumber=original.LineNumber
            WHERE source.SourceDocumentId=@OriginalId AND source.TenantId=@TenantId
              AND source.BusinessId=@BusinessId ORDER BY original.LineNumber;
            SELECT SUM(CASE WHEN line.AccountId=@ExpenseAccount THEN line.Debit-line.Credit ELSE 0 END),
                   COUNT(*)
            FROM dbo.AccountingEntries entry
            JOIN dbo.AccountingEntryLines line ON line.EntryId=entry.EntryId
            WHERE entry.SourceDocumentId IN (@OriginalId,@CancellationId)
              AND entry.TenantId=@TenantId AND entry.BusinessId=@BusinessId;
            """, connection);
        command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        command.Parameters.AddWithValue("@OriginalId", documentId);
        command.Parameters.AddWithValue("@CancellationId", cancellation.CancellationId);
        command.Parameters.AddWithValue("@ExpenseAccount", debit.AccountId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1, reader.GetInt32(0));
        Assert.True(await reader.NextResultAsync());
        var lines = 0;
        while (await reader.ReadAsync())
        {
            lines++;
            Assert.Equal(reader.GetDecimal(0), reader.GetDecimal(3));
            Assert.Equal(reader.GetDecimal(1), reader.GetDecimal(2));
            if (correction)
                Assert.Equal(reader.IsDBNull(4) ? null : -reader.GetDecimal(4), reader.IsDBNull(5) ? (decimal?)null : reader.GetDecimal(5));
        }
        Assert.Equal(2, lines);
        Assert.True(await reader.NextResultAsync());
        Assert.True(await reader.ReadAsync());
        Assert.Equal(correction ? 85m : 0m, reader.GetDecimal(0));
        Assert.Equal(correction ? 6 : 4, reader.GetInt32(1));
    }
}
