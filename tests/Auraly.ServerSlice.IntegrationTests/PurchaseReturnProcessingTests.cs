using System.Data;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Auraly.Application.Purchasing;
using Auraly.Contracts.Purchasing;
using Auraly.Application.Payables;
using Auraly.Contracts.Payables;
using Auraly.Domain.Payables;
using Auraly.BuildingBlocks.Domain.Payments;
using Auraly.Commerce.Accounting.Infrastructure;
using Auraly.Commerce.Taxation.Application;
using Auraly.Commerce.Taxation.Contracts;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
[Trait("EngineCertification", "Operational")]
public sealed class PurchaseReturnProcessingTests(ServerSliceFixture fixture, ITestOutputHelper output)
{
    [Fact]
    public async Task Supplier_history_keeps_page_reads_bounded_with_a_thousand_returns()
    {
        var receipt = await CreateReceiptAsync(10m);
        var seed = CreateReturn(receipt.Acceptance.DocumentId, 1m);
        using var writer = CreateReturnClient();
        using (var response = await SendAsync(writer, seed, seed.ReturnId.ToString("N")))
            response.EnsureSuccessStatusCode();

        var prefix = $"QA{Guid.NewGuid():N}";
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var insert = new SqlCommand("""
            WITH copies AS (
              SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n
              FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT dbo.PurchaseReturns(PurchaseReturnId,BusinessId,OriginalGoodsReceiptId,WarehouseId,SupplierId,
              DocumentSeriesId,DocumentNumber,DocumentPrefix,DocumentSeriesCode,DocumentConsecutive,IdempotencyKey,
              PayloadHash,ReturnedAt,ReasonCode,CurrencyCode,NetAmount,TaxAmount,TotalAmount,Status,ConfirmedByUserId,AcceptedAt)
            SELECT NEWID(),r.BusinessId,r.OriginalGoodsReceiptId,r.WarehouseId,r.SupplierId,r.DocumentSeriesId,
              CONCAT(@Prefix,n),r.DocumentPrefix,r.DocumentSeriesCode,n,CONCAT(@Prefix,n),r.PayloadHash,r.ReturnedAt,
              r.ReasonCode,r.CurrencyCode,r.NetAmount,r.TaxAmount,r.TotalAmount,r.Status,r.ConfirmedByUserId,r.AcceptedAt
            FROM dbo.PurchaseReturns r CROSS JOIN copies WHERE r.PurchaseReturnId=@Seed;
            """, connection);
        insert.Parameters.AddWithValue("@Seed", seed.ReturnId);
        insert.Parameters.AddWithValue("@Prefix", prefix);
        Assert.Equal(1000, await insert.ExecuteNonQueryAsync());
        try
        {
            using var scope = fixture.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IPurchaseReturnStore>();
            var user = new PurchasingUserIdentity(fixture.UserId, fixture.TenantId, fixture.BusinessId,
                new HashSet<string> { PurchasingPermissionCodes.ReadPurchaseReturns });
            var query = new SupplierNoteQuery(prefix, fixture.SupplierId, null, null, 1, 25, "returnedAt", "desc");
            _ = await store.ListNotesAsync(user, query, default);
            var database = connection.Database;
            var seen = new HashSet<Guid>();
            for (var page = 1; page <= 2; page++)
            {
                using var activity = new Activity("supplier-return-history-page").SetIdFormat(ActivityIdFormat.W3C).Start();
                using var commands = new InventoryBalanceProcessingTests.CommandCounter(database, activity.TraceId);
                var clock = Stopwatch.StartNew();
                var result = await store.ListNotesAsync(user, query with { Page = page }, default);
                clock.Stop();
                Assert.Equal(1000, result.TotalCount);
                Assert.Equal(25, result.Items.Count);
                Assert.All(result.Items, item => Assert.True(seen.Add(item.ReturnId)));
                Assert.Equal(1, commands.Count);
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"History page {page}: {clock.Elapsed}.");
                output.WriteLine($"Supplier return history page {page}: {clock.Elapsed.TotalMilliseconds:F1} ms, {commands.Count} SQL command.");
            }
        }
        finally
        {
            await using var cleanup = new SqlCommand("DELETE dbo.PurchaseReturns WHERE BusinessId=@Business AND DocumentNumber LIKE @Pattern;", connection);
            cleanup.Parameters.AddWithValue("@Business", fixture.BusinessId);
            cleanup.Parameters.AddWithValue("@Pattern", prefix + "%");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Anticipated_financial_discount_reduces_each_return_settlement_without_creating_a_supplier_credit()
    {
        var receipt = await CreateReceiptAsync(10m, financialDiscount:
            new GoodsReceiptFinancialDiscountRequest(10m, null, true));
        Assert.Equal(54_500m, await ScalarAsync<decimal>(
            "SELECT OutstandingAmount FROM dbo.Payables WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceipt'",
            receipt.Acceptance.DocumentId));
        using var client = CreateReturnClient();
        var first = CreateReturn(receipt.Acceptance.DocumentId, 4m);
        using (var response = await SendAsync(client, first, first.ReturnId.ToString("N")))
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(2_000m, await ScalarAsync<decimal>(
            "SELECT FinancialDiscountAmount FROM dbo.PurchaseReturnLines WHERE PurchaseReturnId=@Id", first.ReturnId));
        Assert.Equal(21_800m, await ScalarAsync<decimal>(
            "SELECT PayableCreditAmount FROM dbo.PurchaseReturnFinancialEffects WHERE PurchaseReturnId=@Id", first.ReturnId));
        Assert.Equal(21_800m, await ScalarAsync<decimal>(
            "SELECT DebitTotal FROM dbo.AccountingEntries WHERE SourceDocumentId=@Id AND SourceDocumentType=N'PurchaseReturn'", first.ReturnId));
        Assert.Equal(32_700m, await ScalarAsync<decimal>(
            "SELECT OutstandingAmount FROM dbo.Payables WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceipt'",
            receipt.Acceptance.DocumentId));
        Assert.Equal(27_000m, await InventoryAsync(receipt.ProductId, "InventoryValue"));
        using (var replay = await SendAsync(client, first, first.ReturnId.ToString("N")))
            Assert.True(replay.IsSuccessStatusCode, await replay.Content.ReadAsStringAsync());
        Assert.Equal(1, await CountAsync("PurchaseReturnFinancialEffects", "PurchaseReturnId", first.ReturnId));

        var second = CreateReturn(receipt.Acceptance.DocumentId, 6m);
        using (var response = await SendAsync(client, second, second.ReturnId.ToString("N")))
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(3_000m, await ScalarAsync<decimal>(
            "SELECT FinancialDiscountAmount FROM dbo.PurchaseReturnLines WHERE PurchaseReturnId=@Id", second.ReturnId));
        Assert.Equal(32_700m, await ScalarAsync<decimal>(
            "SELECT PayableCreditAmount FROM dbo.PurchaseReturnFinancialEffects WHERE PurchaseReturnId=@Id", second.ReturnId));
        Assert.Equal(32_700m, await ScalarAsync<decimal>(
            "SELECT CreditTotal FROM dbo.AccountingEntries WHERE SourceDocumentId=@Id AND SourceDocumentType=N'PurchaseReturn'", second.ReturnId));
        Assert.Equal(0m, await ScalarAsync<decimal>(
            "SELECT OutstandingAmount FROM dbo.Payables WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceipt'",
            receipt.Acceptance.DocumentId));
        Assert.Equal(0m, await InventoryAsync(receipt.ProductId, "InventoryValue"));
        Assert.Equal(0, await CountAsync("SupplierCredits", "SourcePurchaseReturnId", first.ReturnId));
        Assert.Equal(0, await CountAsync("SupplierCredits", "SourcePurchaseReturnId", second.ReturnId));

        var history = $"/api/commerce/v1/purchase-returns/notes?supplierId={fixture.SupplierId:D}" +
            $"&search={Uri.EscapeDataString(receipt.Acceptance.DocumentNumber)}&from=2026-08-02&to=2026-08-02" +
            "&pageSize=1&sortBy=totalAmount&sortDirection=asc";
        using var reader = fixture.CreateAdminClient(PurchasingPermissionCodes.ReadPurchaseReturns);
        var firstPage = await reader.GetFromJsonAsync<SupplierNotePage>(history + "&page=1");
        Assert.NotNull(firstPage);
        Assert.Equal(2, firstPage.TotalCount);
        var summary = Assert.Single(firstPage.Items);
        Assert.Equal(first.ReturnId, summary.ReturnId);
        Assert.Equal(receipt.Acceptance.DocumentNumber, summary.OriginalDocumentNumber);
        Assert.Equal("Processed", summary.Status);
        Assert.Equal("Posted", summary.AccountingStatus);
        var secondPage = await reader.GetFromJsonAsync<SupplierNotePage>(history + "&page=2");
        Assert.Equal(second.ReturnId, Assert.Single(secondPage!.Items).ReturnId);
        var emptyPage = await reader.GetFromJsonAsync<SupplierNotePage>(history + "&page=3");
        Assert.Empty(emptyPage!.Items);
        Assert.Equal(2, emptyPage.TotalCount);
        var mismatchedSupplier = await reader.GetFromJsonAsync<SupplierNotePage>(history.Replace(fixture.SupplierId.ToString("D"), Guid.NewGuid().ToString("D")));
        Assert.Equal(0, mismatchedSupplier!.TotalCount);
        var excludedDate = await reader.GetFromJsonAsync<SupplierNotePage>(history.Replace("from=2026-08-02&to=2026-08-02", "from=2026-08-03"));
        Assert.Equal(0, excludedDate!.TotalCount);
        using var rejectedSort = await reader.GetAsync(history.Replace("sortBy=totalAmount", "sortBy=status"));
        Assert.Equal(HttpStatusCode.BadRequest, rejectedSort.StatusCode);
        var detail = await reader.GetFromJsonAsync<SupplierNoteDetail>($"/api/commerce/v1/purchase-returns/notes/{first.ReturnId:D}");
        Assert.NotNull(detail);
        Assert.Equal(21_800m, detail.PayableCreditAmount);
        var line = Assert.Single(detail.Lines);
        Assert.Equal(4m, line.Quantity);
        Assert.Equal(summary.TotalAmount, line.LineTotal);
        Assert.False(string.IsNullOrWhiteSpace(line.Description));
        using var suppliers = await reader.GetAsync("/api/commerce/v1/parties/role-options?role=Supplier&page=1&pageSize=10");
        Assert.True(suppliers.IsSuccessStatusCode, await suppliers.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Invalid_last_batch_line_rolls_back_acceptance_and_the_same_command_can_then_complete_once()
    {
        var receipt = await CreateReceiptAsync(10m, 20);
        var request = CreateReturn(receipt.Acceptance.DocumentId, 4m) with
        {
            Lines = Enumerable.Range(1, 20).Select(number => new PurchaseReturnLineRequest(number, 4m)).ToArray()
        };
        var database = new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog;
        using var scope = fixture.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IPurchaseReturnStore>();
        var user = new PurchasingUserIdentity(fixture.UserId, fixture.TenantId, fixture.BusinessId,
            new HashSet<string> { PurchasingPermissionCodes.CreatePurchaseReturns, PurchasingPermissionCodes.ConfirmPurchaseReturns });
        using (var fault = new InventoryBalanceProcessingTests.CommandCounter(database,
            commandFilter: command => command.CommandText.Contains("INSERT dbo.PurchaseReturns", StringComparison.Ordinal)
                && command.Parameters["@Id"].Value is Guid id && id == request.ReturnId,
            beforeExecute: command =>
            {
                var lines = System.Text.Json.Nodes.JsonNode.Parse((string)command.Parameters["@Lines"].Value)!.AsArray();
                lines[^1]!["RecognizedUnitCost"] = -1m;
                command.Parameters["@Lines"].Value = lines.ToJsonString();
            }))
        {
            var error = await Assert.ThrowsAsync<SqlException>(() => store.AcceptAsync(user,
                request.ReturnId.ToString("N"), request, default));
            Assert.Equal(547, error.Number);
            Assert.Contains("CK_PurchaseReturnLines_Amounts", error.Message);
            Assert.Equal(1, fault.Count);
        }
        Assert.Equal(0, await CountAsync("PurchaseReturns", "PurchaseReturnId", request.ReturnId));
        Assert.Equal(0, await CountAsync("DocumentProcessingJobs", "DocumentId", request.ReturnId));
        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.PurchaseReturnLines WHERE PurchaseReturnId=@Id", request.ReturnId));
        Assert.Equal(200m, await InventoryAsync(receipt.ProductId, "QuantityOnHand"));
        Assert.Equal(1_190_000m, await ScalarAsync<decimal>(
            "SELECT OutstandingAmount FROM dbo.Payables WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceipt'", receipt.Acceptance.DocumentId));
        using var client = CreateReturnClient();
        using (var accepted = await SendAsync(client, request, request.ReturnId.ToString("N"))) accepted.EnsureSuccessStatusCode();
        using (var replay = await SendAsync(client, request, request.ReturnId.ToString("N"))) replay.EnsureSuccessStatusCode();
        Assert.Equal(120m, await InventoryAsync(receipt.ProductId, "QuantityOnHand"));
        Assert.Equal(20, await CountAsync("InventoryMovements", "DocumentId", request.ReturnId));
        Assert.Equal(1, await CountAsync("PayableTransactions", "SourceDocumentId", request.ReturnId));
    }

    [Fact]
    public async Task One_and_twenty_return_lines_share_one_inventory_batch_and_constant_round_trips()
    {
        static bool IsAuthorization(SqlCommand command) =>
            command.CommandType == CommandType.StoredProcedure && command.CommandText == "dbo.ExecutionAccessResolve";

        var commands = new List<int>();
        foreach (var lineCount in new[] { 1, 20 })
        {
            var receipt = await CreateReceiptAsync(10m, lineCount);
            var request = CreateReturn(receipt.Acceptance.DocumentId, 4m) with
            {
                Lines = Enumerable.Range(1, lineCount).Select(number => new PurchaseReturnLineRequest(number, 4m)).ToArray()
            };
            var database = new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog;
            using var client = CreateReturnClient();
            using (var activity = new Activity("purchase-return-batch-measurement").SetIdFormat(ActivityIdFormat.W3C).Start())
            using (var authorization = new InventoryBalanceProcessingTests.CommandCounter(database, activity.TraceId,
                commandFilter: IsAuthorization))
            using (var count = new InventoryBalanceProcessingTests.CommandCounter(database, activity.TraceId,
                commandFilter: command => !IsAuthorization(command)))
            {
                using var response = await SendAsync(client, request, request.ReturnId.ToString("N"), activity.Id);
                Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
                Assert.InRange(authorization.Count, 0, 1);
                commands.Add(count.Count);
            }
            Assert.Equal(6m * lineCount, await InventoryAsync(receipt.ProductId, "QuantityOnHand"));
            Assert.Equal(30_000m * lineCount, await InventoryAsync(receipt.ProductId, "InventoryValue"));
            Assert.Equal(35_700m * lineCount, await ScalarAsync<decimal>(
                "SELECT OutstandingAmount FROM dbo.Payables WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceipt'",
                receipt.Acceptance.DocumentId));
            Assert.Equal(lineCount, await CountAsync("InventoryMovements", "DocumentId", request.ReturnId));
            Assert.Equal(1, await CountAsync("PayableTransactions", "SourceDocumentId", request.ReturnId));
            Assert.InRange(await ScalarAsync<long>("""
                SELECT DATEDIFF_BIG(microsecond,StartedAt,CompletedAt) FROM dbo.DocumentProcessingJobs
                WHERE DocumentId=@Id AND DocumentType=N'PurchaseReturn';
                """, request.ReturnId), 0L, 2_000_000L);
            using var replayCount = new InventoryBalanceProcessingTests.CommandCounter(database,
                commandFilter: command => command.CommandText.Contains("INSERT dbo.InventoryMovements(", StringComparison.Ordinal));
            using var replay = await SendAsync(client, request, request.ReturnId.ToString("N"));
            replay.EnsureSuccessStatusCode();
            Assert.Equal(0, replayCount.Count);
            Assert.Equal(6m * lineCount, await InventoryAsync(receipt.ProductId, "QuantityOnHand"));
        }
        output.WriteLine("Operación de devolución de una/veinte líneas: {0}/{1} comandos SQL.", commands[0], commands[1]);
        Assert.True(commands[0] > 0, "Se requiere evidencia del camino SQL real.");
        Assert.True(commands[1] <= commands[0], $"Una línea: {commands[0]} SQL; veinte: {commands[1]} SQL.");
    }

    [Fact]
    public async Task Return_with_missing_original_account_keeps_the_debt_unchanged_until_explicit_retry()
    {
        var receipt = await CreateReceiptAsync(10m);
        var payableId = await ScalarAsync<Guid>("SELECT PayableId FROM dbo.Payables WHERE SourceDocumentId=@Id", receipt.Acceptance.DocumentId);
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        Guid entryId; int lineNumber;
        await using (var original = new SqlCommand("SELECT OpeningEntryId,OpeningEntryLineNumber FROM dbo.Payables WHERE PayableId=@Id", connection))
        {
            original.Parameters.AddWithValue("@Id", payableId);
            await using var reader = await original.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync()); entryId = reader.GetGuid(0); lineNumber = reader.GetInt32(1);
        }
        var returned = CreateReturn(receipt.Acceptance.DocumentId, 4m);
        try
        {
            await ExecuteAsync("UPDATE dbo.Payables SET OpeningEntryId=NULL,OpeningEntryLineNumber=NULL WHERE PayableId=@Id", payableId);
            using var client = CreateReturnClient();
            using var response = await SendAsync(client, returned, returned.ReturnId.ToString("N"));
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            Assert.Equal("OriginalPositionAccountMissing", await ScalarAsync<string>(
                "SELECT LastErrorCode FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id", returned.ReturnId));
            Assert.Contains("No se aplicó la devolución", await ScalarAsync<string>(
                "SELECT LastErrorMessage FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id", returned.ReturnId));
            Assert.Equal(59_500m, await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Payables WHERE PayableId=@Id", payableId));
            Assert.Equal(0, await CountAsync("PurchaseReturnFinancialEffects", "PurchaseReturnId", returned.ReturnId));
            Assert.Equal(0, await CountAsync("PayableTransactions", "SourceDocumentId", returned.ReturnId));
            Assert.Equal(0, await CountAsync("SupplierCredits", "SourcePurchaseReturnId", returned.ReturnId));
        }
        finally
        {
            await using var restore = new SqlCommand("UPDATE dbo.Payables SET OpeningEntryId=@EntryId,OpeningEntryLineNumber=@Line WHERE PayableId=@Id", connection);
            restore.Parameters.AddWithValue("@Id", payableId); restore.Parameters.AddWithValue("@EntryId", entryId);
            restore.Parameters.AddWithValue("@Line", lineNumber); await restore.ExecuteNonQueryAsync();
        }
        using var scope = fixture.CreateScope();
        var processor = scope.ServiceProvider.GetRequiredService<SqlAccountingPostingProcessor>();
        await processor.ProcessAsync(returned.ReturnId, "PurchaseReturn", fixture.BusinessId, default);
        await processor.ProcessAsync(returned.ReturnId, "PurchaseReturn", fixture.BusinessId, default);
        Assert.Equal(35_700m, await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Payables WHERE PayableId=@Id", payableId));
        Assert.Equal(1, await CountAsync("PayableTransactions", "SourceDocumentId", returned.ReturnId));
        Assert.Equal(1, await CountAsync("InventoryMovements", "DocumentId", returned.ReturnId));
        await PortfolioOriginalAccountScenario.AssertReturnOriginalLineAsync(fixture, false,
            receipt.Acceptance.DocumentId, returned.ReturnId, 23_800m);
    }

    [Fact]
    public async Task Return_uses_the_original_payable_auxiliary_after_the_mapping_changes()
    {
        var receipt = await CreateReceiptAsync(10m);
        using var client = fixture.CreateAdminClient(PurchasingPermissionCodes.CreatePurchaseReturns,
            PurchasingPermissionCodes.ConfirmPurchaseReturns, Auraly.Commerce.Accounting.Contracts.AccountingPermissionCodes.Configure);
        var alternate = await PortfolioOriginalAccountScenario.RemapAsync(fixture, client, false);
        try
        {
            var returned = CreateReturn(receipt.Acceptance.DocumentId, 4m);
            using var response = await SendAsync(client, returned, returned.ReturnId.ToString("N"));
            Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
            await PortfolioOriginalAccountScenario.AssertReturnOriginalLineAsync(fixture, false,
                receipt.Acceptance.DocumentId, returned.ReturnId, 23_800m);
            using var replay = await SendAsync(client, returned, returned.ReturnId.ToString("N"));
            replay.EnsureSuccessStatusCode();
            await PortfolioOriginalAccountScenario.AssertReturnOriginalLineAsync(fixture, false,
                receipt.Acceptance.DocumentId, returned.ReturnId, 23_800m);
        }
        finally { await PortfolioOriginalAccountScenario.RestoreAsync(fixture, alternate); }
    }

    [Theory]
    [InlineData(0, false, 59_500, 23_800, 19_500, 4_300)]
    [InlineData(10, false, 59_500, 23_800, 19_500, 4_300)]
    [InlineData(10, true, 54_500, 21_800, 14_500, 7_300)]
    public async Task Return_preserves_an_accepted_payment_reservation_and_credits_only_the_available_debt(
        int discountPercent, bool anticipateInCost, int originalPayable, int returnedSettlement,
        int expectedPayableCredit, int expectedSupplierCredit)
    {
        var receipt = await CreateReceiptAsync(10m, financialDiscount: discountPercent == 0 ? null :
            new GoodsReceiptFinancialDiscountRequest(discountPercent, null, anticipateInCost));
        var payableId = await ScalarAsync<Guid>("SELECT PayableId FROM dbo.Payables WHERE SourceDocumentId=@Id", receipt.Acceptance.DocumentId);
        Assert.Equal(originalPayable, await ScalarAsync<decimal>(
            "SELECT OutstandingAmount FROM dbo.Payables WHERE PayableId=@Id", payableId));
        await ExecuteAsync("""
            IF NOT EXISTS(SELECT 1 FROM dbo.DocumentSeries WHERE BusinessId=@Id AND DocumentType=N'PayablePayment' AND IsActive=1)
              INSERT dbo.DocumentSeries(DocumentSeriesId,BusinessId,DeviceId,DocumentType,Prefix,SeriesCode,Padding,
                RangeStart,RangeEnd,IsOfflineCapable,IsActive,CreatedAt)
              VALUES(NEWID(),@Id,NULL,N'PayablePayment',N'PGP',N'00',8,1,99999999,0,1,SYSDATETIMEOFFSET());
            """, fixture.BusinessId);
        using var scope = fixture.CreateScope();
        var paymentId = Guid.NewGuid();
        var user = new PayablesUserIdentity(fixture.UserId, fixture.TenantId, fixture.BusinessId,
            new HashSet<string> { PayablesPermissionCodes.RegisterPayment });
        var payment = new ConfirmSupplierPaymentRequest(paymentId, fixture.BusinessId, fixture.SupplierId,
            new(2026, 8, 2, 10, 0, 0, TimeSpan.FromHours(-5)), "COP", "Abono aceptado antes de la devolución",
            [new(payableId, 40_000m)], [new("Cash", 40_000m, 40_000m)], CostCenterId: fixture.BusinessId);
        // Exercise the real native acceptance owner without dispatching posting yet.
        var accepted = await scope.ServiceProvider.GetRequiredService<IPayablesStore>().AcceptPaymentAsync(user,
            paymentId.ToString("N"), payment, PayableSettlement.Create([new(payableId, 40_000m)]),
            PaymentTenderBreakdown.Create([new("Cash", 40_000m, 40_000m)], 40_000m, 1, PortfolioPaymentMethods.Supported), default);
        Assert.Equal("Accepted", accepted.Status);
        Assert.Equal(originalPayable, await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Payables WHERE PayableId=@Id", payableId));

        var returned = CreateReturn(receipt.Acceptance.DocumentId, 4m);
        using var client = CreateReturnClient();
        using (var response = await SendAsync(client, returned, returned.ReturnId.ToString("N")))
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(expectedPayableCredit, await ScalarAsync<decimal>(
            "SELECT PayableCreditAmount FROM dbo.PurchaseReturnFinancialEffects WHERE PurchaseReturnId=@Id", returned.ReturnId));
        Assert.Equal(expectedSupplierCredit, await ScalarAsync<decimal>(
            "SELECT SupplierCreditAmount FROM dbo.PurchaseReturnFinancialEffects WHERE PurchaseReturnId=@Id", returned.ReturnId));
        Assert.Equal(returnedSettlement, await ScalarAsync<decimal>(
            "SELECT PayableCreditAmount+SupplierCreditAmount FROM dbo.PurchaseReturnFinancialEffects WHERE PurchaseReturnId=@Id", returned.ReturnId));
        Assert.Equal(40_000m, await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Payables WHERE PayableId=@Id", payableId));
        await scope.ServiceProvider.GetRequiredService<SqlAccountingPostingProcessor>().ProcessAsync(paymentId, "PayablePayment", fixture.BusinessId, default);
        Assert.Equal(0m, await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Payables WHERE PayableId=@Id", payableId));
        Assert.Equal("Processed", await ScalarAsync<string>("SELECT Status FROM dbo.SupplierPayments WHERE PaymentId=@Id", paymentId));
        Assert.Equal(expectedSupplierCredit, await ScalarAsync<decimal>("SELECT AvailableAmount FROM dbo.SupplierCredits WHERE SourcePurchaseReturnId=@Id", returned.ReturnId));
        using (var replay = await SendAsync(client, returned, returned.ReturnId.ToString("N"))) replay.EnsureSuccessStatusCode();
        await scope.ServiceProvider.GetRequiredService<SqlAccountingPostingProcessor>().ProcessAsync(paymentId, "PayablePayment", fixture.BusinessId, default);
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.PayableTransactions WHERE SourceDocumentId=@Id AND TransactionType=N'Payment'", paymentId));
        await PortfolioOriginalAccountScenario.AssertSupplierCreditOpeningAsync(fixture, returned.ReturnId, "PurchaseReturn");
    }

    [Fact]
    public async Task Supplier_discount_has_no_receipt_inventory_or_invoice_and_opens_one_credit()
    {
        _ = await CreateReceiptAsync(5m);
        var site = await ScalarAsync<Guid>("SELECT TOP(1) PartySiteId FROM dbo.PartySites WHERE PartyId=@Id AND IsActive=1 ORDER BY IsPrimary DESC,PartySiteId",fixture.SupplierPartyId);
        await ExecuteAsync("""
            INSERT dbo.AccountingAccountMappings
              (MappingId,TenantId,BusinessId,Category,AccountId,EffectiveFrom,CreatedAt)
            SELECT NEWID(),business.TenantId,business.BusinessId,N'SupplierCommercialDiscount',
              auxiliary.AccountId,'20000101',SYSDATETIMEOFFSET()
            FROM dbo.Businesses business
            CROSS APPLY (
              SELECT TOP(1) AccountId FROM dbo.AccountingAccounts
              WHERE TenantId=business.TenantId AND AccountType=N'Expense' AND IsActive=1
                AND AllowsPosting=1 AND ISNULL(FinancialFunction,N'General')=N'General'
              ORDER BY Code
            ) auxiliary
            WHERE business.BusinessId=@Id;
            """, fixture.BusinessId);
        var note = CreateReturn(Guid.NewGuid(), 1m) with { OriginalGoodsReceiptId = null, Lines = [],
            Discount = new(fixture.SupplierId,site,null,fixture.BusinessId,55_000m) };
        using var client = CreateReturnClient();
        foreach (var invalid in new[] {
            note with { Lines = [new(1, 1m)] }, note with { OriginalGoodsReceiptId = Guid.NewGuid() },
            note with { Discount = note.Discount with { CostCenterId = Guid.NewGuid() } },
            note with { Discount = note.Discount with { Amount = -1m } } })
        {
            using var rejected = await SendAsync(client,invalid,Guid.NewGuid().ToString("N"));
            Assert.Equal(HttpStatusCode.BadRequest,rejected.StatusCode);
        }
        for (var attempt=0; attempt<2; attempt++)
        {
            using var response = await SendAsync(client,note,note.ReturnId.ToString("N"));
            var detail = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.Accepted, detail);
        }
        Assert.Equal(0,await CountAsync("InventoryMovements","DocumentId",note.ReturnId));
        Assert.Equal(0,await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.PayableTransactions WHERE SourceDocumentId=@Id",note.ReturnId));
        Assert.Equal(55_000m,await ScalarAsync<decimal>("SELECT SUM(AvailableAmount) FROM dbo.SupplierCredits WHERE SourcePurchaseReturnId=@Id",note.ReturnId));
        Assert.Equal(55_000m,await ScalarAsync<decimal>("""
            SELECT SUM(line.Credit) FROM dbo.AccountingEntries entry
            JOIN dbo.AccountingEntryLines line ON line.EntryId=entry.EntryId
            JOIN dbo.PurchaseReturns r ON r.PurchaseReturnId=entry.SourceDocumentId
                AND r.DiscountAccountId IS NULL AND line.CostCenterId=r.DiscountCostCenterId
            JOIN dbo.AccountingAccountMappings mapping ON mapping.BusinessId=r.BusinessId
              AND mapping.Category=N'SupplierCommercialDiscount' AND line.AccountId=mapping.AccountId
            WHERE entry.SourceDocumentId=@Id AND r.OriginalGoodsReceiptId IS NULL AND r.WarehouseId IS NULL
            """,note.ReturnId));
        Assert.Equal(-55_000m,await ScalarAsync<decimal>("SELECT TotalAmount FROM reporting.PurchaseReportDocuments WHERE SourceDocumentId=@Id",note.ReturnId));
        var corrected = note with { ReturnId = Guid.NewGuid(), ReplacesReturnId = note.ReturnId,
            Discount = note.Discount with { Amount = 27_000m } };
        using var result = await SendAsync(client, corrected, corrected.ReturnId.ToString("N"));
        Assert.True(result.StatusCode == HttpStatusCode.Accepted, await result.Content.ReadAsStringAsync());
        Assert.Equal(0m, await ScalarAsync<decimal>("SELECT AvailableAmount FROM dbo.SupplierCredits WHERE SourcePurchaseReturnId=@Id",note.ReturnId));
        Assert.Equal(27_000m, await ScalarAsync<decimal>("SELECT AvailableAmount FROM dbo.SupplierCredits WHERE SourcePurchaseReturnId=@Id",corrected.ReturnId));
        Assert.Equal(0,await CountAsync("InventoryMovements","DocumentId",corrected.ReturnId));
        var listed = await client.GetFromJsonAsync<SupplierNotePage>("/api/commerce/v1/purchase-returns/notes?page=1&pageSize=1");
        Assert.NotNull(listed);
        Assert.Single(listed.Items);
        var details = await client.GetFromJsonAsync<SupplierNoteDetail>($"/api/commerce/v1/purchase-returns/notes/{corrected.ReturnId}");
        Assert.Equal(27_000m,details?.Discount?.Amount);
        Assert.Null(details?.Discount?.AccountId);
        Assert.Equal(27_000m, details?.SupplierCreditAmount);
        Assert.Empty(details!.Lines);
        Assert.Equal(82_000m,await ScalarAsync<decimal>("SELECT DebitTotal FROM dbo.AccountingEntries WHERE SourceDocumentId=@Id",corrected.ReturnId));
        Assert.Equal(0,await ScalarAsync<int>("SELECT COUNT(*) FROM reporting.PurchaseReportDocuments WHERE SourceDocumentId=@Id",note.ReturnId));

        var blocked = corrected with { ReturnId = Guid.NewGuid(), ReplacesReturnId = corrected.ReturnId,
            Discount = corrected.Discount! with { Amount = 13_000m } };
        var periodId = await ScalarAsync<Guid>(
            "SELECT PeriodId FROM dbo.AccountingEntries WHERE SourceDocumentId=@Id", corrected.ReturnId);
        await ExecuteAsync("UPDATE dbo.AccountingPeriods SET Status=N'Closed' WHERE PeriodId=@Id", periodId);
        try
        {
            using var closed = await SendAsync(client, blocked, blocked.ReturnId.ToString("N"));
            Assert.Equal(HttpStatusCode.Conflict, closed.StatusCode);
            Assert.Contains("períodos", await closed.Content.ReadAsStringAsync());
        }
        finally
        {
            await ExecuteAsync("UPDATE dbo.AccountingPeriods SET Status=N'Open' WHERE PeriodId=@Id", periodId);
        }

        await ExecuteAsync("""
            UPDATE dbo.SupplierCredits SET AvailableAmount=26000, Status=N'PartiallyApplied'
            WHERE SourcePurchaseReturnId=@Id;
            """, corrected.ReturnId);
        try
        {
            using var used = await SendAsync(client, blocked, blocked.ReturnId.ToString("N"));
            Assert.Equal(HttpStatusCode.Conflict, used.StatusCode);
            Assert.Contains("saldo a favor", await used.Content.ReadAsStringAsync());
            Assert.Equal(0, await CountAsync("PurchaseReturns", "PurchaseReturnId", blocked.ReturnId));
            Assert.Equal(26_000m, await ScalarAsync<decimal>(
                "SELECT AvailableAmount FROM dbo.SupplierCredits WHERE SourcePurchaseReturnId=@Id", corrected.ReturnId));
        }
        finally
        {
            await ExecuteAsync("""
                UPDATE dbo.SupplierCredits SET AvailableAmount=OriginalAmount, Status=N'Open'
                WHERE SourcePurchaseReturnId=@Id;
                """, corrected.ReturnId);
        }
    }

    [Fact]
    public async Task Unlinked_goods_use_ledger_cost_and_only_open_the_agreed_supplier_credit()
    {
        var receipt = await CreateReceiptAsync(5m);
        var site = await ScalarAsync<Guid>("SELECT TOP(1) PartySiteId FROM dbo.PartySites WHERE PartyId=@Id AND IsActive=1 ORDER BY IsPrimary DESC,PartySiteId", fixture.SupplierPartyId);
        using var client = CreateReturnClient();
        var options = await client.GetFromJsonAsync<PurchaseReturnFormOptions>("/api/commerce/v1/purchase-returns/options");
        Assert.NotNull(options?.Account);
        Assert.Contains(options!.Warehouses, warehouse => warehouse.WarehouseId == fixture.WarehouseId);
        var unlinked = new PurchaseReturnUnlinked(fixture.SupplierId, site, fixture.WarehouseId, fixture.BusinessId,
            [new(receipt.ProductId, 2m, 4_000m)]);
        var creditAccount = Guid.NewGuid();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var setup = new SqlCommand("""
                INSERT dbo.AccountingAccounts
                  (AccountId,TenantId,Code,Name,AccountType,AllowsPosting,RequiresParty,IsActive,CreatedAt,FinancialFunction,BalanceSide)
                VALUES(@Id,@Tenant,@Code,N'Saldo a favor elegido en la nota',N'Asset',1,1,1,SYSDATETIMEOFFSET(),N'SupplierAdvance',N'Debit');
                """, connection);
            setup.Parameters.AddWithValue("@Id",creditAccount);
            setup.Parameters.AddWithValue("@Tenant",fixture.TenantId);
            setup.Parameters.AddWithValue("@Code",$"1389{Random.Shared.Next(100000,999999)}");
            await setup.ExecuteNonQueryAsync();
        }
        var command = CreateReturn(receipt.Acceptance.DocumentId, 1m) with
        {
            OriginalGoodsReceiptId = null, Lines = [], Unlinked = unlinked, SupplierCreditAccountId = creditAccount
        };
        var invalidAccount = command with { ReturnId = Guid.NewGuid(), SupplierCreditAccountId = Guid.NewGuid() };
        using (var rejected = await SendAsync(client, invalidAccount, invalidAccount.ReturnId.ToString("N")))
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var excess = command with { ReturnId = Guid.NewGuid(), Unlinked = unlinked with { Lines = [new(receipt.ProductId, 6m, 4_000m)] } };
        using (var rejected = await SendAsync(client, excess, excess.ReturnId.ToString("N")))
            Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var response = await SendAsync(client, command, command.ReturnId.ToString("N"));
            Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        }
        Assert.Equal(3m, await InventoryAsync(receipt.ProductId, "QuantityOnHand"));
        Assert.Equal(8_000m, await ScalarAsync<decimal>("SELECT AvailableAmount FROM dbo.SupplierCredits WHERE SourcePurchaseReturnId=@Id", command.ReturnId));
        Assert.Equal(creditAccount,await ScalarAsync<Guid>("""
            SELECT opening.AccountId FROM dbo.SupplierCredits credit
            JOIN dbo.AccountingEntryLines opening ON opening.EntryId=credit.OpeningEntryId AND opening.LineNumber=credit.OpeningEntryLineNumber
            WHERE credit.SourcePurchaseReturnId=@Id;
            """,command.ReturnId));
        Assert.Equal(10_000m, await ScalarAsync<decimal>("SELECT DebitTotal FROM dbo.AccountingEntries WHERE SourceDocumentId=@Id", command.ReturnId));
        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.PayableTransactions WHERE SourceDocumentId=@Id", command.ReturnId));
        Assert.Equal(1, await CountAsync("InventoryMovements", "DocumentId", command.ReturnId));

        var corrected = command with { ReturnId = Guid.NewGuid(), ReplacesReturnId = command.ReturnId,
            Unlinked = unlinked with { Lines = [new(receipt.ProductId, 4m, 6_000m)] } };
        using (var response = await SendAsync(client, corrected, corrected.ReturnId.ToString("N")))
            Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        Assert.Equal(1m, await InventoryAsync(receipt.ProductId, "QuantityOnHand"));
        Assert.Equal(0m, await ScalarAsync<decimal>("SELECT AvailableAmount FROM dbo.SupplierCredits WHERE SourcePurchaseReturnId=@Id", command.ReturnId));
        var detail = await client.GetFromJsonAsync<SupplierNoteDetail>($"/api/commerce/v1/purchase-returns/notes/{corrected.ReturnId}");
        Assert.Equal(24_000m, detail?.SupplierCreditAmount);
        Assert.Equal(creditAccount, detail?.SupplierCreditAccount?.AccountId);
        Assert.Equal(4m, Assert.Single(detail!.Unlinked!.Lines).Quantity);
    }

    [Fact]
    public async Task Discount_note_uses_the_existing_payable_and_opens_only_the_excess_as_supplier_credit()
    {
        var receipt = await CreateReceiptAsync(2m);
        var payable = await ScalarAsync<Guid>("SELECT PayableId FROM dbo.Payables WHERE SourceDocumentId=@Id", receipt.Acceptance.DocumentId);
        var site = await ScalarAsync<Guid>("SELECT PartySiteId FROM dbo.Payables WHERE PayableId=@Id", payable);
        var account = await ScalarAsync<Guid>("SELECT TOP(1) AccountId FROM dbo.AccountingAccounts WHERE TenantId=@Id AND AccountType=N'Expense' AND IsActive=1 AND AllowsPosting=1 AND FinancialFunction=N'General' ORDER BY Code", fixture.TenantId);
        var request = CreateReturn(receipt.Acceptance.DocumentId,1m) with
        {
            OriginalGoodsReceiptId = null, Lines = [],
            Discount = new(fixture.SupplierId,site,account,fixture.BusinessId,13_000m,payable)
        };
        using var client = CreateReturnClient();
        using var response = await SendAsync(client,request,request.ReturnId.ToString("N"));
        Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
        var detail = await client.GetFromJsonAsync<SupplierNoteDetail>($"/api/commerce/v1/purchase-returns/notes/{request.ReturnId}");
        Assert.Equal(11_900m,detail?.PayableCreditAmount);
        Assert.Equal(1_100m,detail?.SupplierCreditAmount);
        Assert.Equal(payable,detail?.Discount?.PayableId);
        Assert.Equal(0m,await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Payables WHERE PayableId=@Id",payable));
        Assert.Equal(0,await CountAsync("InventoryMovements","DocumentId",request.ReturnId));
    }

    [Fact]
    public async Task Linked_returns_reverse_the_frozen_withholding_in_proportion_to_each_partial_return()
    {
        var account = await ScalarAsync<Guid>("SELECT AccountId FROM dbo.AccountingAccounts WHERE TenantId=@Id AND Code=N'236805'",fixture.TenantId);
        using var settings = fixture.CreateAdminClient(TaxationPermissionCodes.ManageWithholdingRules, TaxationPermissionCodes.ViewWithholdingRules);
        using var saved = await settings.PostAsJsonAsync("/api/commerce/v1/taxation/withholding-rules",
            new SaveWithholdingRuleRequest(fixture.BusinessId, "DEV-" + Guid.NewGuid().ToString("N")[..12],
                "ReteICA de prueba", WithholdingKinds.IndustryCommerce, "11001", 2m, 0m, true, account, null));
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        var rule = (await saved.Content.ReadFromJsonAsync<WithholdingRuleView>())!;
        var receipt = await CreateReceiptAsync(5m, withholding: new(rule.RuleId, rule.Version, Guid.NewGuid(),
            25_000m, 500m, "Retención de la compra original"));
        using var client = CreateReturnClient();
        var origin = await client.GetFromJsonAsync<ReturnableGoodsReceipt>(
            $"/api/commerce/v1/purchase-returns/receipts/{receipt.Acceptance.DocumentId:D}");
        Assert.True(origin!.HasSettlementAdjustments);
        foreach (var item in new[] {(Units: 2m, Tax: 200m), (Units: 3m, Tax: 300m)})
        {
            var returned = CreateReturn(receipt.Acceptance.DocumentId,item.Units);
            using var response = await SendAsync(client,returned,returned.ReturnId.ToString("N"));
            Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
            var note = await client.GetFromJsonAsync<SupplierNoteDetail>($"/api/commerce/v1/purchase-returns/notes/{returned.ReturnId}");
            Assert.Equal(item.Tax,note?.WithholdingAmount);
            Assert.Equal(item.Units*5_950m-item.Tax,note?.PayableCreditAmount);
            Assert.Equal(item.Tax,await ScalarAsync<decimal>("""
                SELECT SUM(line.Debit) FROM dbo.AccountingEntries entry
                JOIN dbo.AccountingEntryLines line ON line.EntryId=entry.EntryId
                JOIN dbo.AccountingAccounts account ON account.AccountId=line.AccountId AND account.Code=N'236805'
                WHERE entry.SourceDocumentId=@Id AND entry.SourceDocumentType=N'PurchaseReturn';
                """,returned.ReturnId));
        }
    }

    [Fact]
    public async Task Correcting_a_purchase_return_restores_then_replaces_once_and_protects_capacity()
    {
        var receipt = await CreateReceiptAsync(10m);
        var id = receipt.Acceptance.DocumentId;
        var before = await InventoryAsync(receipt.ProductId,"QuantityOnHand");
        var beforeValue = await InventoryAsync(receipt.ProductId,"InventoryValue");
        using var client = CreateReturnClient();
        Guid? previous = null;
        foreach (var quantity in new[] {4m,2m,8m})
        {
            var request = CreateReturn(id,quantity) with { ReplacesReturnId = previous };
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var response = await SendAsync(client,request,request.ReturnId.ToString("N"));
                Assert.True(response.StatusCode==HttpStatusCode.Accepted,await response.Content.ReadAsStringAsync());
            }
            Assert.Equal(before-quantity,await InventoryAsync(receipt.ProductId,"QuantityOnHand"));
            Assert.Equal(beforeValue-quantity*5000m,await InventoryAsync(receipt.ProductId,"InventoryValue"));
            Assert.Equal((10m-quantity)*5950m,await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Payables WHERE SourceDocumentId=@Id",id));
            Assert.Equal(1,await CountAsync("AccountingEntries","SourceDocumentId",request.ReturnId));
            if (previous.HasValue)
            {
                using var stale = await SendAsync(client,request with { ReturnId=Guid.NewGuid() },Guid.NewGuid().ToString("N"));
                Assert.Equal(HttpStatusCode.Conflict,stale.StatusCode);
            }
            previous = request.ReturnId;
        }
        using var excess = await SendAsync(client,CreateReturn(id,11m) with { ReplacesReturnId = previous },Guid.NewGuid().ToString("N"));
        Assert.Equal(HttpStatusCode.Conflict,excess.StatusCode);
        Assert.Equal(before-8m,await InventoryAsync(receipt.ProductId,"QuantityOnHand"));
    }

    [Fact]
    public async Task Return_flows_once_through_inventory_payable_accounting_job_and_outbox()
    {
        var receipt=await CreateReceiptAsync(10m);
        var beforeQuantity=await InventoryAsync(receipt.ProductId,"QuantityOnHand");
        var beforeValue=await InventoryAsync(receipt.ProductId,"InventoryValue");
        var request=CreateReturn(receipt.Acceptance.DocumentId,4m);
        using var client=CreateReturnClient();
        using(var response=await SendAsync(client,request,$"return-{request.ReturnId:N}"))
        {
            Assert.Equal(HttpStatusCode.Accepted,response.StatusCode);
            var accepted=await response.Content.ReadFromJsonAsync<PurchaseReturnAcceptance>();
            Assert.NotNull(accepted);Assert.StartsWith("DCP00-",accepted.DocumentNumber);
            Assert.False(accepted.IdempotentReplay);
        }
        Assert.Equal("Processed",await ScalarAsync<string>(
            "SELECT Status FROM dbo.PurchaseReturns WHERE PurchaseReturnId=@Id",request.ReturnId));
        Assert.Equal(beforeQuantity-4m,await InventoryAsync(receipt.ProductId,"QuantityOnHand"));
        Assert.Equal(beforeValue-20_000m,await InventoryAsync(receipt.ProductId,"InventoryValue"));
        Assert.Equal(35_700m,await ScalarAsync<decimal>("""
            SELECT OutstandingAmount FROM dbo.Payables
            WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceipt'
            """,receipt.Acceptance.DocumentId));
        Assert.Equal(23_800m,await ScalarAsync<decimal>("""
            SELECT Amount FROM dbo.PayableTransactions
            WHERE SourceDocumentId=@Id AND TransactionType=N'Credit'
            """,request.ReturnId));
        await AssertReturnReportAsync(receipt.Acceptance.DocumentId, 23_800m, 0m);
        Assert.Equal(0,await CountAsync("SupplierCredits","SourcePurchaseReturnId",request.ReturnId));
        Assert.Equal(1,await CountAsync("InventoryMovements","DocumentId",request.ReturnId));
        Assert.Equal(1,await CountAsync("PurchaseReturnFinancialEffects","PurchaseReturnId",request.ReturnId));
        Assert.Equal(1,await CountAsync("AccountingPostingJobs","SourceDocumentId",request.ReturnId));
        Assert.Equal(1,await CountAsync("ServerOutboxMessages","DocumentId",request.ReturnId));
        Assert.Equal(1,await ScalarAsync<int>(
            "SELECT COUNT(*) FROM reporting.SalesReportingJobs WHERE SourceDocumentId=@Id AND SourceDocumentType=N'PurchaseReturn'",
            request.ReturnId));
        Assert.Equal(1,await ScalarAsync<int>(
            "SELECT COUNT(*) FROM reporting.PurchaseReportDocuments WHERE SourceDocumentId=@Id AND SourceDocumentType=N'PurchaseReturn'",
            request.ReturnId));

        using(var replayResponse=await SendAsync(client,request,$"return-{request.ReturnId:N}"))
        {
            Assert.Equal(HttpStatusCode.Accepted,replayResponse.StatusCode);
            var replay=await replayResponse.Content.ReadFromJsonAsync<PurchaseReturnAcceptance>();
            Assert.NotNull(replay);Assert.True(replay.IdempotentReplay);
        }
        Assert.Equal(1,await CountAsync("InventoryMovements","DocumentId",request.ReturnId));
        Assert.Equal(1,await CountAsync("PayableTransactions","SourceDocumentId",request.ReturnId));
        Assert.Equal(1,await CountAsync("ServerOutboxMessages","DocumentId",request.ReturnId));

        using var list=await client.GetAsync($"/api/commerce/v1/purchase-returns/receipts?page=1&pageSize=25&search={Uri.EscapeDataString(receipt.Acceptance.DocumentNumber)}");
        Assert.Equal(HttpStatusCode.OK,list.StatusCode);
        var page=await list.Content.ReadFromJsonAsync<ReturnableGoodsReceiptPage>();
        Assert.NotNull(page);Assert.Equal(1,page.TotalCount);
        Assert.Equal(receipt.Acceptance.DocumentId,Assert.Single(page.Items).GoodsReceiptId);
        using var detail=await client.GetAsync(
            $"/api/commerce/v1/purchase-returns/receipts/{receipt.Acceptance.DocumentId:D}");
        Assert.Equal(HttpStatusCode.OK,detail.StatusCode);
        var original=await detail.Content.ReadFromJsonAsync<ReturnableGoodsReceipt>();
        Assert.NotNull(original);Assert.Equal(6m,original.Lines.Single().AvailableQuantity);
        Assert.False(original.HasSettlementAdjustments);
        Assert.Equal(35_700m, original.AvailablePayable);
    }

    [Fact]
    public async Task Purchase_correction_rejects_quantity_below_returns_and_a_decrease_exceeding_the_unpaid_balance()
    {
        var receipt = await CreateReceiptAsync(10m);
        using var returns = CreateReturnClient();
        var returned = CreateReturn(receipt.Acceptance.DocumentId, 4m);
        using var acceptedReturn = await SendAsync(returns, returned, returned.ReturnId.ToString("N"));
        Assert.True(acceptedReturn.IsSuccessStatusCode, await acceptedReturn.Content.ReadAsStringAsync());
        using var client = fixture.CreateAdminClient(PurchasingPermissionCodes.ReadGoodsReceipts,
            PurchasingPermissionCodes.CreateGoodsReceipts, PurchasingPermissionCodes.ConfirmGoodsReceipts);
        var receiptId = receipt.Acceptance.DocumentId;
        var detail = (await client.GetFromJsonAsync<GoodsReceiptDetail>($"/api/commerce/v1/goods-receipts/{receiptId:D}"))!;
        var stock = await InventoryAsync(receipt.ProductId, "QuantityOnHand");
        var draftId = Guid.NewGuid();
        string? draftToken = null;

        async Task RejectCorrectionAsync(decimal quantity, string expectedReason)
        {
            GoodsReceiptLineRequest line = new(1, receipt.ProductId, "Producto devolución", quantity,
                6_000m, quantity*1_000m, "01", 19m, PurchasingTaxTreatments.DeductibleInputVat);
            var draftRequest = new SaveGoodsReceiptDraftRequest(draftId, fixture.BusinessId, detail.WarehouseId,
                detail.SupplierId, detail.SupplierInvoiceNumber, detail.SupplierInvoiceDate, detail.ReceivedAt,
                true, detail.DueDate, "COP", detail.Notes, [line], draftToken, detail.PurchaseEvidenceType, null,
                detail.ExchangeRate, detail.ExchangeRateDate, detail.ExchangeRateSource, PartySiteId: detail.PartySiteId,
                CostEditOfReceiptId: receiptId, BaseCostRevisionNumber: 0, CostCenterId: fixture.BusinessId);
            using var saved = await client.PutAsJsonAsync($"/api/commerce/v1/goods-receipts/drafts/{draftId:D}", draftRequest);
            Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
            var draft = (await saved.Content.ReadFromJsonAsync<GoodsReceiptDraft>())!;
            draftToken = draft.ConcurrencyToken;
            var editId = Guid.NewGuid();
            var edit = new ConfirmGoodsReceiptRequest(editId, fixture.BusinessId, detail.WarehouseId,
                detail.SupplierId, detail.SupplierInvoiceNumber, detail.SupplierInvoiceDate, detail.ReceivedAt,
                true, detail.DueDate, "COP", detail.Notes, [line], DraftConcurrencyToken: draft.ConcurrencyToken,
                PurchaseEvidenceType: detail.PurchaseEvidenceType, ExchangeRate: detail.ExchangeRate,
                ExchangeRateDate: detail.ExchangeRateDate, ExchangeRateSource: detail.ExchangeRateSource,
                PartySiteId: detail.PartySiteId, CostEditOfReceiptId: receiptId, CostEditDraftId: draftId,
                BaseCostRevisionNumber: 0, CostCenterId: fixture.BusinessId);
            using var command = new HttpRequestMessage(HttpMethod.Post, "/api/commerce/v1/goods-receipts/confirm")
            { Content = JsonContent.Create(edit) };
            command.Headers.Add("Idempotency-Key", editId.ToString("N"));
            using var rejected = await client.SendAsync(command);
            Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
            Assert.Contains(expectedReason, await rejected.Content.ReadAsStringAsync());
            Assert.Equal(0, await CountAsync("DocumentProcessingJobs","DocumentId",editId));
            Assert.Equal(0, await CountAsync("InventoryMovements","DocumentId",editId));
        }

        await RejectCorrectionAsync(3m, "inferior a lo devuelto");
        await ExecuteAsync("""
            UPDATE dbo.Payables SET OutstandingAmount=0,Status=N'Paid'
            WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceipt';
            """, receiptId);
        await RejectCorrectionAsync(6m, "pagos y cruces");
        Assert.Equal(stock, await InventoryAsync(receipt.ProductId, "QuantityOnHand"));
        Assert.Equal(0m, await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Payables WHERE SourceDocumentId=@Id", receiptId));
    }

    private async Task AssertReturnReportAsync(Guid receiptId, decimal returned, decimal credit)
    {
        using var client = fixture.CreateAdminClient(PayablesPermissionCodes.Read);
        var number = await ScalarAsync<string>("SELECT DocumentNumber FROM dbo.Payables WHERE SourceDocumentId=@Id", receiptId);
        var cutoff = new DateOnly(2027, 1, 31);
        var url = $"/api/commerce/v1/payables/report?page=1&pageSize=20&cutoff={cutoff:yyyy-MM-dd}&supplierId={fixture.SupplierId:D}&search={Uri.EscapeDataString(number)}";
        var report = await client.GetFromJsonAsync<PayablesReportPage>(url + "&consolidated=false");
        var item = Assert.Single(report!.Items, row => row.DocumentNumber == number);
        Assert.Equal(returned, item.ReturnedAmount);
        Assert.Equal(credit, item.ReturnCreditAmount);
        Assert.Equal(returned - credit, item.OtherImpact);
        Assert.Equal(returned - credit, item.ReturnAppliedAmount);
        Assert.Equal(Math.Max(0, cutoff.DayNumber - DateOnly.FromDateTime(item.DueDate!.Value.Date).DayNumber), item.DaysPastDue);
        var summary = await client.GetFromJsonAsync<PayablesReportPage>(url + "&consolidated=true");
        Assert.Equal(returned, summary!.Items.Sum(row => row.ReturnedAmount));
        Assert.Equal(returned - credit, summary.Items.Sum(row => row.ReturnAppliedAmount));
    }

    [Fact]
    public async Task Paid_receipt_creates_supplier_credit_and_excess_is_rejected()
    {
        var receipt=await CreateReceiptAsync(5m);
        await ExecuteAsync("""
            UPDATE dbo.Payables SET OutstandingAmount=0,Status=N'Paid'
            WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceipt';
            """,receipt.Acceptance.DocumentId);
        var request=CreateReturn(receipt.Acceptance.DocumentId,2m);
        using var client=CreateReturnClient();
        using(var response=await SendAsync(client,request,$"credit-{request.ReturnId:N}"))
            Assert.Equal(HttpStatusCode.Accepted,response.StatusCode);
        Assert.Equal(11_900m,await ScalarAsync<decimal>(
            "SELECT AvailableAmount FROM dbo.SupplierCredits WHERE SourcePurchaseReturnId=@Id",
            request.ReturnId));
        await PortfolioOriginalAccountScenario.AssertSupplierCreditOpeningAsync(fixture, request.ReturnId, "PurchaseReturn");
        using (var replay = await SendAsync(client, request, $"credit-{request.ReturnId:N}"))
            Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
        await PortfolioOriginalAccountScenario.AssertSupplierCreditOpeningAsync(fixture, request.ReturnId, "PurchaseReturn");
        Assert.Equal(await ScalarAsync<Guid>(
                "SELECT PartySiteId FROM dbo.Payables WHERE SourceDocumentId=@Id", receipt.Acceptance.DocumentId),
            await ScalarAsync<Guid>(
                "SELECT PartySiteId FROM dbo.SupplierCredits WHERE SourcePurchaseReturnId=@Id", request.ReturnId));
        Assert.Equal(0m,await ScalarAsync<decimal>(
            "SELECT PayableCreditAmount FROM dbo.PurchaseReturnFinancialEffects WHERE PurchaseReturnId=@Id",
            request.ReturnId));
        Assert.Equal(11_900m,await ScalarAsync<decimal>(
            "SELECT SupplierCreditAmount FROM dbo.PurchaseReturnFinancialEffects WHERE PurchaseReturnId=@Id",
            request.ReturnId));

        await AssertReturnReportAsync(receipt.Acceptance.DocumentId, 11_900m, 11_900m);
        var excess=CreateReturn(receipt.Acceptance.DocumentId,4m);
        using var rejected=await SendAsync(client,excess,$"excess-{excess.ReturnId:N}");
        Assert.Equal(HttpStatusCode.Conflict,rejected.StatusCode);
        Assert.Equal(0,await CountAsync("PurchaseReturns","PurchaseReturnId",excess.ReturnId));
        Assert.Equal(0,await CountAsync("DocumentProcessingJobs","DocumentId",excess.ReturnId));
    }

    [Fact]
    public async Task Return_requires_backend_permissions_and_authenticated_business()
    {
        var receipt=await CreateReceiptAsync(2m);
        var request=CreateReturn(receipt.Acceptance.DocumentId,1m);
        using var denied=fixture.CreateAdminClient(PurchasingPermissionCodes.ReadPurchaseReturns);
        using(var response=await SendAsync(denied,request,$"denied-{request.ReturnId:N}"))
            Assert.Equal(HttpStatusCode.Forbidden,response.StatusCode);
        using var allowed=CreateReturnClient();
        var wrong=request with { ReturnId=Guid.NewGuid(),BusinessId=Guid.NewGuid() };
        using var scoped=await SendAsync(allowed,wrong,$"scope-{wrong.ReturnId:N}");
        Assert.Equal(HttpStatusCode.Forbidden,scoped.StatusCode);
    }

    private HttpClient CreateReturnClient()=>fixture.CreateAdminClient(
        PurchasingPermissionCodes.ReadPurchaseReturns,
        PurchasingPermissionCodes.CreatePurchaseReturns,
        PurchasingPermissionCodes.ConfirmPurchaseReturns);

    private async Task<ReceiptContext> CreateReceiptAsync(decimal quantity, int lineCount = 1,
        GoodsReceiptFinancialDiscountRequest? financialDiscount = null, WithholdingAdjustmentRequest? withholding = null)
    {
        var productId=Guid.NewGuid();await CreateProductAsync(productId);
        var now=new DateTimeOffset(2026,8,1,10,0,0,TimeSpan.FromHours(-5));
        var request=new ConfirmGoodsReceiptRequest(Guid.NewGuid(),fixture.BusinessId,
            fixture.WarehouseId,fixture.SupplierId,$"FC-{Guid.NewGuid():N}",now.AddDays(-1),
            now,true,now.AddDays(30),"COP","Entrada para devolución",
            Enumerable.Range(1, lineCount).Select(number => new GoodsReceiptLineRequest(number,productId,"Producto devolución",quantity,
                6_000m,quantity*1_000m,"01",19m,
                PurchasingTaxTreatments.DeductibleInputVat)).ToArray(), CostCenterId: fixture.BusinessId) with
        { FinancialDiscount = financialDiscount };
        using var client=fixture.CreateAdminClient(
            PurchasingPermissionCodes.CreateGoodsReceipts,
            PurchasingPermissionCodes.ConfirmGoodsReceipts,
            TaxationPermissionCodes.ManageWithholdingRules);
        if (withholding is not null)
        {
            using var preview = await client.PostAsJsonAsync("/api/commerce/v1/goods-receipts/withholding-preview",
                new PreviewGoodsReceiptWithholdingRequest(fixture.BusinessId,fixture.SupplierId,request.SupplierInvoiceDate!.Value,
                    request.Lines,PurchaseEvidenceType:PurchaseEvidenceTypes.SupplierElectronicInvoice,WithholdingAdjustments:[withholding]));
            Assert.True(preview.IsSuccessStatusCode,await preview.Content.ReadAsStringAsync());
            var calculation = (await preview.Content.ReadFromJsonAsync<WithholdingCalculationSnapshot>())!;
            request = request with { PurchaseEvidenceType = PurchaseEvidenceTypes.SupplierElectronicInvoice,
                WithholdingAdjustments = [withholding], WithholdingReviewHash = calculation.ReviewHash };
        }
        using var message=new HttpRequestMessage(HttpMethod.Post,
            "/api/commerce/v1/goods-receipts/confirm") { Content=JsonContent.Create(request) };
        message.Headers.Add("Idempotency-Key",$"receipt-return-{request.DocumentId:N}");
        using var response=await client.SendAsync(message);response.EnsureSuccessStatusCode();
        var acceptance=await response.Content.ReadFromJsonAsync<GoodsReceiptAcceptance>()
            ?? throw new InvalidOperationException("The goods receipt acceptance is empty.");
        return new ReceiptContext(acceptance,productId);
    }

    private async Task CreateProductAsync(Guid productId)
    {
        await using var connection=new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();await using var command=connection.CreateCommand();
        command.CommandText="""
            INSERT dbo.Products
              (ProductId,TenantId,Source,Sku,Name,Currency,
               ManageStock,IsActive,CreatedAt)
            VALUES(@ProductId,@TenantId,0,@Sku,N'Producto devolución',
               N'COP',1,1,SYSDATETIMEOFFSET());
            INSERT dbo.ProductPrices
              (ProductPriceId,BusinessId,ProductId,Amount,CurrencyCode,
               ValidFrom,TargetMarginPercent,RoundingIncrement,RoundingMode,
               IsActive,CreatedAt)
            VALUES(NEWID(),@BusinessId,@ProductId,10000,N'COP','2026-01-01',
               20,1,N'Nearest',1,SYSDATETIMEOFFSET());
            INSERT dbo.SupplierProducts
              (SupplierProductId,TenantId,ProductId,SupplierId,SupplierProductCode,
               IsPrimary,IsActive,CreatedAt)
            VALUES(NEWID(),@TenantId,@ProductId,@SupplierId,@Sku,1,1,
               SYSDATETIMEOFFSET());
            """;
        command.Parameters.AddWithValue("@ProductId",productId);
        command.Parameters.AddWithValue("@TenantId",fixture.TenantId);
        command.Parameters.AddWithValue("@BusinessId",fixture.BusinessId);
        command.Parameters.AddWithValue("@SupplierId",fixture.SupplierId);
        command.Parameters.AddWithValue("@Sku",$"RET-{productId:N}");
        await command.ExecuteNonQueryAsync();
    }

    private ConfirmPurchaseReturnRequest CreateReturn(Guid receiptId,decimal quantity)=>new(
        Guid.NewGuid(),fixture.BusinessId,receiptId,
        new DateTimeOffset(2026,8,2,9,0,0,TimeSpan.FromHours(-5)),
        "QualityIssue","Devolución verificada",[new PurchaseReturnLineRequest(1,quantity)]);

    private static Task<HttpResponseMessage> SendAsync(HttpClient client,
        ConfirmPurchaseReturnRequest request,string key,string? traceParent = null)
    {
        var message=new HttpRequestMessage(HttpMethod.Post,
            "/api/commerce/v1/purchase-returns/confirm") { Content=JsonContent.Create(request) };
        message.Headers.Add("Idempotency-Key",key);
        if (traceParent is not null) message.Headers.Add("traceparent", traceParent);
        return client.SendAsync(message);
    }

    private async Task<decimal> InventoryAsync(Guid productId,string column)
    {
        Assert.Contains(column,new[]{"QuantityOnHand","InventoryValue"});
        return await ScalarAsync<decimal>(
            $"SELECT [{column}] FROM dbo.InventoryBalances WHERE BusinessId=@BusinessId AND WarehouseId=@WarehouseId AND ProductId=@ProductId",
            productId);
    }

    private async Task<T> ScalarAsync<T>(string sql,Guid id)
    {
        await using var connection=new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();await using var command=connection.CreateCommand();
        command.CommandText=sql;command.Parameters.AddWithValue("@Id",id);
        command.Parameters.AddWithValue("@BusinessId",fixture.BusinessId);
        command.Parameters.AddWithValue("@WarehouseId",fixture.WarehouseId);
        command.Parameters.AddWithValue("@ProductId",id);
        return (T)Convert.ChangeType(await command.ExecuteScalarAsync()
            ?? throw new InvalidOperationException("Expected scalar missing."),typeof(T));
    }

    private async Task<int> CountAsync(string table,string column,Guid id)
    {
        var allowed=new Dictionary<string,string>(StringComparer.Ordinal)
        {
            ["SupplierCredits"]="SourcePurchaseReturnId",
            ["InventoryMovements"]="DocumentId",
            ["PurchaseReturnFinancialEffects"]="PurchaseReturnId",
            ["AccountingPostingJobs"]="SourceDocumentId",
            ["AccountingEntries"]="SourceDocumentId",
            ["ServerOutboxMessages"]="DocumentId",
            ["PayableTransactions"]="SourceDocumentId",
            ["PurchaseReturns"]="PurchaseReturnId",
            ["DocumentProcessingJobs"]="DocumentId"
        };
        Assert.True(allowed.TryGetValue(table,out var expected));Assert.Equal(expected,column);
        await using var connection=new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();await using var command=connection.CreateCommand();
        command.CommandText=$"SELECT COUNT(*) FROM dbo.[{table}] WHERE [{column}]=@Id";
        command.Parameters.AddWithValue("@Id",id);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task ExecuteAsync(string sql,Guid id)
    {
        await using var connection=new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();await using var command=connection.CreateCommand();
        command.CommandText=sql;command.Parameters.AddWithValue("@Id",id);
        await command.ExecuteNonQueryAsync();
    }

    private sealed record ReceiptContext(GoodsReceiptAcceptance Acceptance,Guid ProductId);
}
