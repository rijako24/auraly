using System.Net;
using System.Net.Http.Json;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Auraly.Application.DocumentProcessing;
using Auraly.Contracts.DocumentProcessing;
using Auraly.Contracts.Inventory;
using Auraly.Contracts.Purchasing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
[Trait("EngineCertification", "Operational")]
public sealed partial class InventoryOperationsVerticalSliceTests(ServerSliceFixture fixture)
{
    [Fact]
    public async Task Inventory_reason_api_cannot_list_or_modify_cash_reasons()
    {
        using var client = fixture.CreateAdminClient(InventoryPermissionCodes.Read, InventoryPermissionCodes.ManageReasons);
        const string url = "/api/commerce/v1/inventory/reasons";
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT TOP (1) FinancialConceptId FROM reference.FinancialConcepts c
            JOIN dbo.Businesses b ON b.TenantId=c.TenantId WHERE b.BusinessId=@Business AND c.UseForCashMovements=1
            ORDER BY FinancialConceptId;
            """, connection);
        command.Parameters.AddWithValue("@Business", fixture.BusinessId);
        var id = Assert.IsType<Guid>(await command.ExecuteScalarAsync());
        var rows = await client.GetFromJsonAsync<InventoryReasonItem[]>(url + "?includeInactive=true");
        Assert.DoesNotContain(rows!, item => item.OperationType is "CashIn" or "CashOut");
        var request = new SaveInventoryReasonRequest(InventoryDocumentTypes.Adjustment, "Control de permisos",
            true, 10);
        using var update = await client.PutAsJsonAsync($"{url}/{id}", request);
        Assert.Equal(HttpStatusCode.BadRequest, update.StatusCode);
        using var create = await client.PostAsJsonAsync(url, request with { OperationType = "CashOut" });
        Assert.Equal(HttpStatusCode.BadRequest, create.StatusCode);
        Assert.Equal(id, await command.ExecuteScalarAsync());
        using var valid = await client.PostAsJsonAsync(url, request);
        valid.EnsureSuccessStatusCode();
        Assert.Equal("InventoryDifferences", (await valid.Content.ReadFromJsonAsync<InventoryReasonItem>())!.CounterpartAccountingCategory);
    }

    [Fact]
    public async Task One_and_twenty_transfer_lines_keep_round_trips_bounded_for_dispatch_and_partial_receipt()
    {
        using var client = fixture.CreateAdminClient(InventoryPermissionCodes.Adjust, InventoryPermissionCodes.Read,
            InventoryPermissionCodes.DispatchTransfer, InventoryPermissionCodes.ReceiveTransfer);
        var database = new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog;
        const string requestActivity = "Microsoft.AspNetCore.Hosting.HttpRequestIn";
        var dispatchCommands = new List<int>();
        var receiptCommands = new List<int>();
        var adjustmentCommands = new List<int>();
        foreach (var count in new[] { 1, 20 })
        {
            var products = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
            var destination = Guid.NewGuid();
            await SeedAsync(products[0], Guid.NewGuid(), Guid.NewGuid(), destination);
            if (products.Length > 1)
            {
                await using var connection = new SqlConnection(fixture.ConnectionString);
                await connection.OpenAsync();
                await using var seed = new SqlCommand("""
                    INSERT dbo.Products(ProductId,TenantId,ProductCode,Reference,BaseUnitCode,TaxProfileId,
                      Source,Sku,Name,Currency,ManageStock,IsActive,CreatedAt)
                    SELECT input.ProductId,original.TenantId,CONCAT(N'BT-',input.ProductId),NULL,N'EA',original.TaxProfileId,
                      0,CONCAT(N'BT-',input.ProductId),N'Producto del lote de traslado',N'COP',1,1,SYSUTCDATETIME()
                    FROM OPENJSON(@Products) WITH(ProductId uniqueidentifier '$') input
                    CROSS JOIN dbo.Products original WHERE original.ProductId=@Original;
                    INSERT dbo.InventoryBalances(BusinessId,WarehouseId,ProductId,QuantityOnHand,AverageUnitCost,
                      InventoryValue,LastProcessingSequence,UpdatedAt)
                    SELECT warehouse.BusinessId,warehouse.WarehouseId,input.ProductId,0,0,0,0,SYSUTCDATETIME()
                    FROM OPENJSON(@Products) WITH(ProductId uniqueidentifier '$') input
                    CROSS JOIN dbo.Warehouses warehouse WHERE warehouse.BusinessId=@BusinessId;
                    """, connection);
                seed.Parameters.AddWithValue("@Original", products[0]);
                seed.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
                seed.Parameters.Add("@Products", System.Data.SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(products.Skip(1));
                await seed.ExecuteNonQueryAsync();
            }
            using (var counter = new InventoryBalanceProcessingTests.CommandCounter(database,
                commandFilter: _ => Activity.Current?.DisplayName == requestActivity))
            using (var ledger = InventoryLedgerCounter(database))
            {
                await ConfirmAdjustmentAsync(client, new(Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId,
                    DateTimeOffset.UtcNow, "INITIAL_BALANCE", fixture.BusinessId, null,
                    products.Select((id, index) => new InventoryAdjustmentLineRequest(index + 1, id, 10m, 5m)).ToArray()));
                adjustmentCommands.Add(counter.Count);
                Assert.Equal(2, ledger.Count);
            }
            var transferId = Guid.NewGuid();
            var request = new DispatchWarehouseTransferRequest(transferId, fixture.BusinessId,
                fixture.WarehouseId, destination, DateTimeOffset.UtcNow, "WAREHOUSE_TRANSFER", null,
                products.Select((id, index) => new WarehouseTransferLineRequest(index + 1, id, 3m)).ToArray());
            using (var counter = new InventoryBalanceProcessingTests.CommandCounter(database,
                commandFilter: _ => Activity.Current?.DisplayName == requestActivity))
            using (var ledger = InventoryLedgerCounter(database))
            {
                await SendAsync(client, "/api/commerce/v1/warehouse-transfers/dispatch", request, transferId.ToString("D"));
                dispatchCommands.Add(counter.Count);
                Assert.Equal(2, ledger.Count);
            }
            Assert.Equal(2 * count, await CountAsync("InventoryMovements", transferId));
            var detail = (await client.GetFromJsonAsync<WarehouseTransferDetail>(
                $"/api/commerce/v1/warehouse-transfers/{transferId}"))!;
            var receiptId = Guid.NewGuid();
            var receipt = new ReceiveWarehouseTransferRequest(receiptId, fixture.BusinessId, DateTimeOffset.UtcNow,
                null, null, detail.RowVersion,
                products.Select((id, index) => new WarehouseTransferReceiptLineRequest(index + 1, id, 2m)).ToArray(), CostCenterId: fixture.BusinessId);
            using (var counter = new InventoryBalanceProcessingTests.CommandCounter(database,
                commandFilter: _ => Activity.Current?.DisplayName == requestActivity))
            using (var ledger = InventoryLedgerCounter(database))
            {
                await SendAsync(client, $"/api/commerce/v1/warehouse-transfers/{transferId}/receipts", receipt, receiptId.ToString("D"));
                receiptCommands.Add(counter.Count);
                Assert.Equal(2, ledger.Count);
            }
            foreach (var document in new[] { transferId, receiptId })
            {
                var elapsed = await ScalarAsync<long>(
                    "SELECT DATEDIFF_BIG(microsecond,StartedAt,CompletedAt) FROM dbo.DocumentProcessingJobs WHERE DocumentId=@Id", document);
                Assert.InRange(elapsed, 0L, 2_000_000L);
                Console.WriteLine($"Traslado {count} partidas, motor {document}: {elapsed / 1000m:F1} ms.");
            }
            Assert.Equal(2 * count, await CountAsync("InventoryMovements", receiptId));
            Assert.Equal("PartiallyReceived", await ScalarAsync<string>(
                "SELECT Status FROM dbo.InventoryOperations WHERE InventoryOperationId=@Id", transferId));
            await AssertTransferBalancesAsync(transferId, 7m, 2m, 1m);
            Assert.True((await SendAsync(client, "/api/commerce/v1/warehouse-transfers/dispatch", request, transferId.ToString("D"))).IdempotentReplay);
            Assert.True((await SendAsync(client, $"/api/commerce/v1/warehouse-transfers/{transferId}/receipts", receipt, receiptId.ToString("D"))).IdempotentReplay);
            Assert.Equal(2 * count, await CountAsync("InventoryMovements", transferId));
            Assert.Equal(2 * count, await CountAsync("InventoryMovements", receiptId));
        }
        Console.WriteLine($"Traslado 1/20: despacho {dispatchCommands[0]}/{dispatchCommands[1]} SQL; recepción {receiptCommands[0]}/{receiptCommands[1]} SQL.");
        Console.WriteLine($"Entrada inicial 1/20: {adjustmentCommands[0]}/{adjustmentCommands[1]} SQL.");
        Assert.True(adjustmentCommands[0] > 0 && adjustmentCommands[1] <= adjustmentCommands[0] + 1,
            $"Entrada inicial 1/20: {adjustmentCommands[0]}/{adjustmentCommands[1]} SQL.");
        Assert.True(dispatchCommands[0] > 0 && dispatchCommands[1] <= dispatchCommands[0] + 1,
            $"Despacho 1/20: {dispatchCommands[0]}/{dispatchCommands[1]} SQL.");
        Assert.True(receiptCommands[0] > 0 && receiptCommands[1] <= receiptCommands[0] + 1,
            $"Recepción 1/20: {receiptCommands[0]}/{receiptCommands[1]} SQL.");
    }

    [Fact]
    public async Task Incomplete_dispatch_results_roll_back_both_warehouses_and_retry_the_same_transfer_once()
    {
        var products = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var destination = Guid.NewGuid();
        await SeedAsync(products[0], products[1], products[2], destination);
        using var client = fixture.CreateAdminClient(InventoryPermissionCodes.Adjust, InventoryPermissionCodes.DispatchTransfer);
        await ConfirmAdjustmentAsync(client, new(Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId,
            DateTimeOffset.UtcNow, "INITIAL_BALANCE", fixture.BusinessId, null,
            products.Select((id, index) => new InventoryAdjustmentLineRequest(index + 1, id, 10m, 5m)).ToArray()));
        var transferId = Guid.NewGuid();
        var request = new DispatchWarehouseTransferRequest(transferId, fixture.BusinessId, fixture.WarehouseId,
            destination, DateTimeOffset.UtcNow, "WAREHOUSE_TRANSFER", null,
            products.Select((id, index) => new WarehouseTransferLineRequest(index + 1, id, 3m)).ToArray());
        fixture.PauseDocumentProcessing();
        try
        {
            await SendAsync(client, "/api/commerce/v1/warehouse-transfers/dispatch", request, transferId.ToString("D"));
            var signal = Assert.Single(fixture.DrainDocumentSignals());
            Assert.Equal(transferId, signal.DocumentId);
            using var scope = fixture.CreateScope();
            var worker = scope.ServiceProvider.GetRequiredService<DocumentProcessingWorker>();
            using (var fault = new InventoryBalanceProcessingTests.CommandCounter(
                new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog,
                commandFilter: command => command.CommandText.Contains("SET DispatchUnitCost=input.Cost", StringComparison.Ordinal),
                beforeExecute: command =>
                {
                    var lines = JsonNode.Parse((string)command.Parameters["@Lines"].Value)!.AsArray();
                    Assert.Equal(3, lines.Count);
                    lines[^1]!["LineNumber"] = 0;
                    command.Parameters["@Lines"].Value = lines.ToJsonString();
                }))
            {
                var error = await Assert.ThrowsAsync<SqlException>(() => worker.ProcessOneAsync(signal));
                Assert.Contains(error.Errors.Cast<SqlError>(), item => item.Number == 51606);
                Assert.Equal(1, fault.Count);
            }
            await AssertTransferBalancesAsync(transferId, 10m, 0m, 0m);
            Assert.Equal(0, await CountAsync("InventoryMovements", transferId));
            Assert.Equal(0, await CountAsync("ServerOutboxMessages", transferId));
            Assert.Equal(0, await ScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.InventoryOperationLines WHERE InventoryOperationId=@Id AND DispatchUnitCost IS NOT NULL", transferId));
            Assert.Equal("DispatchPending", await ScalarAsync<string>(
                "SELECT Status FROM dbo.InventoryOperations WHERE InventoryOperationId=@Id", transferId));
            Assert.Equal("RetryScheduled", await JobStatusAsync(transferId));
            var availableAt = await ScalarAsync<DateTimeOffset>(
                "SELECT AvailableAt FROM dbo.DocumentProcessingJobs WHERE DocumentId=@Id", transferId);
            await ServerSliceFixture.WaitUntilAvailableAsync(availableAt);
            Assert.Equal(DocumentProcessingResult.Processed, await worker.ProcessOneAsync(signal));
            Assert.Equal(DocumentProcessingResult.AlreadyProcessed, await worker.ProcessOneAsync(signal));
            await AssertTransferBalancesAsync(transferId, 7m, 0m, 3m);
            Assert.Equal(6, await CountAsync("InventoryMovements", transferId));
            Assert.Equal(1, await CountAsync("ServerOutboxMessages", transferId));
        }
        finally
        {
            fixture.ResumeDocumentProcessing();
            fixture.DrainDocumentSignals();
        }
    }

    private static InventoryBalanceProcessingTests.CommandCounter InventoryLedgerCounter(string database) =>
        new(database, commandFilter: command => command.CommandText.Contains("DECLARE @Targets TABLE", StringComparison.Ordinal) ||
            command.CommandText.Contains("INSERT dbo.InventoryMovements(", StringComparison.Ordinal));

    private async Task AssertTransferBalancesAsync(Guid transferId, decimal sourceQuantity,
        decimal destinationQuantity, decimal transitQuantity)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT COUNT(*) FROM dbo.InventoryOperationLines line
            JOIN dbo.InventoryOperations operation ON operation.InventoryOperationId=line.InventoryOperationId
            LEFT JOIN dbo.InventoryBalances source ON source.BusinessId=operation.BusinessId
              AND source.WarehouseId=operation.WarehouseId AND source.ProductId=line.ProductId
            LEFT JOIN dbo.InventoryBalances destination ON destination.BusinessId=operation.BusinessId
              AND destination.WarehouseId=operation.DestinationWarehouseId AND destination.ProductId=line.ProductId
            LEFT JOIN dbo.InventoryBalances transit ON transit.BusinessId=operation.BusinessId
              AND transit.WarehouseId=operation.TransitWarehouseId AND transit.ProductId=line.ProductId
            WHERE operation.InventoryOperationId=@Id AND (source.ProductId IS NULL OR destination.ProductId IS NULL
              OR transit.ProductId IS NULL OR source.QuantityOnHand<>@Source OR destination.QuantityOnHand<>@Destination
              OR transit.QuantityOnHand<>@Transit OR source.AverageUnitCost<>5 OR source.InventoryValue<>@Source*5
              OR destination.AverageUnitCost<>5 OR destination.InventoryValue<>@Destination*5
              OR transit.AverageUnitCost<>5 OR transit.InventoryValue<>@Transit*5);
            """, connection);
        command.Parameters.AddWithValue("@Id", transferId);
        command.Parameters.AddWithValue("@Source", sourceQuantity);
        command.Parameters.AddWithValue("@Destination", destinationQuantity);
        command.Parameters.AddWithValue("@Transit", transitQuantity);
        Assert.Equal(0, (int)(await command.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Count_adjustment_transfer_and_conversion_preserve_order_quantity_value_and_idempotency()
    {
        var source = Guid.NewGuid();
        var outputOne = Guid.NewGuid();
        var outputTwo = Guid.NewGuid();
        var destination = Guid.NewGuid();
        await SeedAsync(source, outputOne, outputTwo, destination);
        using var client = fixture.CreateAdminClient(
            InventoryPermissionCodes.Count,
            InventoryPermissionCodes.Adjust,
            InventoryPermissionCodes.DispatchTransfer,
            InventoryPermissionCodes.ReceiveTransfer,
            InventoryPermissionCodes.ResolveTransferDifference,
            InventoryPermissionCodes.Convert,
            InventoryPermissionCodes.Read);
        var occurred = new DateTimeOffset(2026, 8, 1, 9, 0, 0, TimeSpan.FromHours(-5));

        await ConfirmAdjustmentAsync(client, new(Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId,
            occurred, "INITIAL_BALANCE", fixture.BusinessId, "Saldo inicial",
            [new(1, source, 20m, 5m)]));
        Assert.Equal((20m, 5m, 100m), await BalanceAsync(fixture.WarehouseId, source));

        var countId = Guid.NewGuid();
        using (var response = await client.PostAsJsonAsync("/api/commerce/v1/stock-counts/start",
                   new StartStockCountRequest(countId, fixture.BusinessId, fixture.WarehouseId,
                       occurred.AddMinutes(1), "PHYSICAL_COUNT", "Conteo ciego", [new StartStockCountLineRequest(source, 19m)], CostCenterId: fixture.BusinessId)))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var draft = await response.Content.ReadFromJsonAsync<StockCountDraft>();
            Assert.NotNull(draft);
            Assert.Equal(20m, Assert.Single(draft.Lines).SystemQuantityAtBase);
            Assert.Equal(19m, Assert.Single(draft.Lines).PreCountQuantity);
        }

        await ConfirmAdjustmentAsync(client, new(Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId,
            occurred.AddMinutes(2), "FOUND_SURPLUS", fixture.BusinessId, null,
            [new(1, source, 5m, 5m)]));
        Assert.Equal(25m, (await BalanceAsync(fixture.WarehouseId, source)).Quantity);

        using (var message = new HttpRequestMessage(HttpMethod.Post, $"/api/commerce/v1/stock-counts/{countId:D}/confirm")
        {
            Content = JsonContent.Create(new ConfirmStockCountRequest(fixture.BusinessId, [new(1, source, 18m)]))
        })
        {
            message.Headers.Add("Idempotency-Key", $"count-{countId:N}");
            using var response = await client.SendAsync(message);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }
        Assert.Equal(23m, (await BalanceAsync(fixture.WarehouseId, source)).Quantity);
        Assert.Equal(-2m, await ScalarAsync<decimal>("SELECT QuantityChange FROM dbo.InventoryMovements WHERE DocumentId=@Id AND MovementType=N'StockCountAdjustment'", countId));

        var transferId = Guid.NewGuid();
        var transfer = new DispatchWarehouseTransferRequest(transferId, fixture.BusinessId,
            fixture.WarehouseId, destination, occurred.AddMinutes(3), "WAREHOUSE_TRANSFER", null,
            [new(1, source, 3m)]);
        var transferKey = $"transfer-{transferId:N}";
        var firstTransfer = await SendAsync<DispatchWarehouseTransferRequest>(client,
            "/api/commerce/v1/warehouse-transfers/dispatch", transfer, transferKey);
        Assert.False(firstTransfer.IdempotentReplay);
        var replay = await SendAsync<DispatchWarehouseTransferRequest>(client,
            "/api/commerce/v1/warehouse-transfers/dispatch", transfer, transferKey);
        Assert.True(replay.IdempotentReplay);
        Assert.Equal(20m, (await BalanceAsync(fixture.WarehouseId, source)).Quantity);
        Assert.Equal((0m, 5m, 0m), await BalanceAsync(destination, source));
        var transit = await ScalarAsync<Guid>("SELECT WarehouseId FROM dbo.Warehouses WHERE BusinessId=(SELECT BusinessId FROM dbo.InventoryOperations WHERE InventoryOperationId=@Id) AND Code=N'TRA'", transferId);
        Assert.Equal((3m, 5m, 15m), await BalanceAsync(transit, source));
        Assert.Equal(2, await CountAsync("InventoryMovements", transferId));

        var pending = await client.GetFromJsonAsync<WarehouseTransferPendingPage>($"/api/commerce/v1/warehouse-transfers/pending?destinationWarehouseId={destination:D}&page=1&pageSize=20");
        var pendingTransfer = Assert.Single(pending!.Items.Where(item => item.TransferId == transferId));
        Assert.Equal(3m, pendingTransfer.DispatchedQuantity);
        Assert.Equal(0m, pendingTransfer.ReceivedQuantity);
        var transferDetail = await client.GetFromJsonAsync<WarehouseTransferDetail>($"/api/commerce/v1/warehouse-transfers/{transferId:D}");
        Assert.NotNull(transferDetail);
        var receiptId = Guid.NewGuid();
        await SendAsync(client, $"/api/commerce/v1/warehouse-transfers/{transferId:D}/receipts",
            new ReceiveWarehouseTransferRequest(receiptId, fixture.BusinessId, occurred.AddMinutes(4),
                "TRANSFER_SHORTAGE", "Se verificó la pérdida de una unidad en tránsito", transferDetail.RowVersion,
                [new(1, source, 2m)], CostCenterId: fixture.BusinessId), $"receipt-{receiptId:N}");
        Assert.Equal((2m, 5m, 10m), await BalanceAsync(destination, source));
        Assert.Equal((0m, 5m, 0m), await BalanceAsync(transit, source));
        Assert.Equal((3m, 2m), await TransferQuantitiesAsync(transferId, 1));
        Assert.Equal("Received", await ScalarAsync<string>("SELECT Status FROM dbo.InventoryOperations WHERE InventoryOperationId=@Id", transferId));
        Assert.Equal(1m, await ScalarAsync<decimal>(
            "SELECT LostQuantity FROM dbo.InventoryOperationLines WHERE InventoryOperationId=@Id AND LineNumber=1", transferId));
        Assert.Equal("Posted", await ScalarAsync<string>(
            "SELECT Status FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id AND SourceDocumentType=N'WarehouseTransferReceipt'", receiptId));
        Assert.Equal(5m, await ScalarAsync<decimal>(
            "SELECT SUM(line.Debit) FROM dbo.AccountingEntries entry INNER JOIN dbo.AccountingEntryLines line ON line.EntryId=entry.EntryId INNER JOIN dbo.AccountingAccounts account ON account.AccountId=line.AccountId WHERE entry.SourceDocumentId=@Id AND account.Code=N'52959503'", receiptId));

        var conversionId = Guid.NewGuid();
        await SendAsync<ConfirmProductConversionRequest>(client,
            "/api/commerce/v1/product-conversions/confirm",
            new(conversionId, fixture.BusinessId, fixture.WarehouseId, occurred.AddMinutes(4),
                "SPLIT", "PRESENTATION_CHANGE", fixture.BusinessId, "Conversión E2E",
                [new(1,"INPUT",source,4m,null), new(2,"OUTPUT",outputOne,2m,60m), new(3,"OUTPUT",outputTwo,1m,40m)]),
            $"conversion-{conversionId:N}");
        Assert.Equal((16m, 5m, 80m), await BalanceAsync(fixture.WarehouseId, source));
        Assert.Equal((2m, 6m, 12m), await BalanceAsync(fixture.WarehouseId, outputOne));
        Assert.Equal((1m, 8m, 8m), await BalanceAsync(fixture.WarehouseId, outputTwo));
        Assert.Equal(3, await CountAsync("InventoryMovements", conversionId));
        Assert.Equal(0m, await ScalarAsync<decimal>("SELECT TotalValueChange FROM dbo.InventoryOperations WHERE InventoryOperationId=@Id", conversionId));
        Assert.Equal(0m, await ScalarAsync<decimal>("SELECT SUM(ValueChange) FROM dbo.InventoryMovements WHERE DocumentId=@Id", conversionId));
        Assert.Equal(1, await CountAsync("ServerOutboxMessages", conversionId));
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id AND SourceDocumentType=N'ProductConversion'",
            conversionId));
        Assert.Equal("Completed", await JobStatusAsync(conversionId));

        using var detailResponse = await client.GetAsync($"/api/commerce/v1/inventory/operations/{conversionId:D}");
        var detailBody = await detailResponse.Content.ReadAsStringAsync();
        Assert.True(detailResponse.IsSuccessStatusCode, detailBody);
        var detail = await detailResponse.Content.ReadFromJsonAsync<InventoryOperationDetail>();
        Assert.NotNull(detail);
        Assert.Equal(source, detail.ConversionFamilyRootProductId);
        Assert.Equal(4m, detail.ConversionInputEquivalent);
        Assert.Equal(4m, detail.ConversionOutputEquivalent);
        Assert.Equal(0m, detail.ConversionLossQuantity);
        Assert.All(detail.Lines, line => Assert.NotNull(line.ConversionFactor));

        var candidates = await client.GetFromJsonAsync<ProductConversionProductPage>($"/api/commerce/v1/inventory/conversion-products?warehouseId={fixture.WarehouseId:D}&familyRootProductId={source:D}&page=1&pageSize=2");
        Assert.NotNull(candidates);
        Assert.Equal(3, candidates.TotalCount);
        Assert.Equal(2, candidates.Items.Count);
        Assert.Equal(2, candidates.TotalPages);
        var childByDisplayedCode = await client.GetFromJsonAsync<ProductConversionProductPage>(
            $"/api/commerce/v1/inventory/conversion-products?warehouseId={fixture.WarehouseId:D}&search=O-{outputOne:N}&page=1&pageSize=10");
        Assert.Equal(outputOne, Assert.Single(childByDisplayedCode!.Items).ProductId);
        var rootByBarcode = await client.GetFromJsonAsync<ProductConversionProductPage>(
            $"/api/commerce/v1/inventory/conversion-products?warehouseId={fixture.WarehouseId:D}&search=BAR-{source:N}&page=1&pageSize=10");
        Assert.Equal(source, Assert.Single(rootByBarcode!.Items).ProductId);

        var reverseId = Guid.NewGuid();
        await SendAsync<ConfirmProductConversionRequest>(client,
            "/api/commerce/v1/product-conversions/confirm",
            new(reverseId, fixture.BusinessId, fixture.WarehouseId, occurred.AddMinutes(5),
                "MERGE", "PRESENTATION_CHANGE", fixture.BusinessId, "Conversión inversa entre vinculados",
                [new(1,"INPUT",outputOne,2m,null), new(2,"INPUT",outputTwo,1m,null), new(3,"OUTPUT",source,4m,null)]),
            $"conversion-reverse-{reverseId:N}");
        Assert.Equal((20m, 5m, 100m), await BalanceAsync(fixture.WarehouseId, source));
        Assert.Equal((0m, 6m, 0m), await BalanceAsync(fixture.WarehouseId, outputOne));
        Assert.Equal((0m, 8m, 0m), await BalanceAsync(fixture.WarehouseId, outputTwo));
    }

    [Theory]
    [InlineData(10, 8, 7)]
    [InlineData(-10, 20, 20)]
    public async Task Direct_count_application_is_idempotent_and_uses_the_final_optional_recount(
        int priorBalance, int initialCount, int finalCount)
    {
        var product = Guid.NewGuid();
        await SeedAsync(product, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using var client = fixture.CreateAdminClient(
            InventoryPermissionCodes.Count,
            InventoryPermissionCodes.Adjust,
            InventoryPermissionCodes.Read);
        var occurred = new DateTimeOffset(2026, 8, 26, 9, 0, 0, TimeSpan.FromHours(-5));
        await ConfirmAdjustmentAsync(client, new(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId, occurred,
            "INITIAL_BALANCE", fixture.BusinessId, null, [new(1, product, 10m, 5m)]));

        if (priorBalance != 10)
            await ConfirmAdjustmentAsync(client, new(
                Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId, occurred,
                "FOUND_SURPLUS", fixture.BusinessId, null, [new(1, product, priorBalance - 10m, null)]));
        Assert.Equal(priorBalance, (await BalanceAsync(fixture.WarehouseId, product)).Quantity);

        var documentId = Guid.NewGuid();
        var request = new ApplyStockCountRequest(
            documentId, fixture.BusinessId, fixture.WarehouseId, occurred.AddMinutes(1),
            "PHYSICAL_COUNT", "Aplicación directa desde la grilla",
            [new(product, initialCount, finalCount)], CostCenterId: fixture.BusinessId);
        var key = $"direct-count-{documentId:N}";
        var accepted = await SendAsync(client, "/api/commerce/v1/stock-counts/apply", request, key);
        var replay = await SendAsync(client, "/api/commerce/v1/stock-counts/apply", request, key);

        Assert.False(accepted.IdempotentReplay);
        Assert.True(replay.IdempotentReplay);
        Assert.Equal(finalCount, (await BalanceAsync(fixture.WarehouseId, product)).Quantity);
        Assert.Equal(finalCount - priorBalance, await ScalarAsync<decimal>(
            "SELECT QuantityChange FROM dbo.InventoryMovements WHERE DocumentId=@Id AND MovementType=N'StockCountAdjustment'", documentId));
        Assert.Equal(1, await CountAsync("InventoryMovements", documentId));
    }

    [Fact]
    public async Task Physical_count_draft_can_expand_while_counting_and_locks_its_scope_after_recount_starts()
    {
        var first = Guid.NewGuid();
        var added = Guid.NewGuid();
        var rejectedAfterRecount = Guid.NewGuid();
        await SeedAsync(first, added, rejectedAfterRecount, Guid.NewGuid());
        using var client = fixture.CreateAdminClient(
            InventoryPermissionCodes.Read,
            InventoryPermissionCodes.Adjust,
            InventoryPermissionCodes.Count,
            InventoryPermissionCodes.ManagePhysicalCounts,
            InventoryPermissionCodes.CapturePhysicalCounts);
        await ConfirmAdjustmentAsync(client, new(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId, DateTimeOffset.UtcNow,
            "INITIAL_BALANCE", fixture.BusinessId, null, [new(1, first, 5m, 2m), new(2, added, 3m, 2m)]));
        var countId = Guid.NewGuid();
        InventoryPhysicalCountDraft draft;
        using (var response = await client.PostAsJsonAsync(
                   "/api/commerce/v1/inventory/physical-counts",
                   new CreateInventoryPhysicalCountRequest(countId, fixture.BusinessId, fixture.WarehouseId,
                       "Partial", "PHYSICAL_COUNT", null, "Conteo ampliable", [first])))
        {
            Assert.True(response.StatusCode == HttpStatusCode.Created,
                $"Expected Created but received {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            draft = Assert.Single(Assert.IsType<InventoryPhysicalCountDetail>(
                await response.Content.ReadFromJsonAsync<InventoryPhysicalCountDetail>()).Drafts);
        }

        InventoryPhysicalCountDetail expanded;
        using (var response = await client.PutAsJsonAsync(
                   $"/api/commerce/v1/inventory/physical-counts/{countId:D}/drafts/{draft.DraftId:D}",
                   new SaveInventoryPhysicalCountDraftRequest(fixture.BusinessId, draft.Version, draft.Name,
                       [new(first, 4m, null, null), new(added, 2m, null, null)], false, "Count")))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            expanded = Assert.IsType<InventoryPhysicalCountDetail>(
                await response.Content.ReadFromJsonAsync<InventoryPhysicalCountDetail>());
        }
        var expandedDraft = Assert.Single(expanded.Drafts);
        Assert.Equal(2, expandedDraft.Lines.Count);
        Assert.Contains(expandedDraft.Lines, line => line.ProductId == added && line.InitialQuantity == 2m);

        InventoryPhysicalCountDetail recounting;
        using (var response = await client.PutAsJsonAsync(
                   $"/api/commerce/v1/inventory/physical-counts/{countId:D}/drafts/{draft.DraftId:D}",
                   new SaveInventoryPhysicalCountDraftRequest(fixture.BusinessId, expandedDraft.Version, draft.Name,
                       [new(first, 4m, 4m, null), new(added, 2m, 2m, null)], true, "Recount")))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            recounting = Assert.IsType<InventoryPhysicalCountDetail>(
                await response.Content.ReadFromJsonAsync<InventoryPhysicalCountDetail>());
        }
        var recountDraft = Assert.Single(recounting.Drafts);
        Assert.Equal("Recount", recountDraft.CaptureStage);

        InventoryPhysicalCountDetail afterRemoval;
        using (var response = await client.PutAsJsonAsync(
                   $"/api/commerce/v1/inventory/physical-counts/{countId:D}/drafts/{draft.DraftId:D}",
                   new SaveInventoryPhysicalCountDraftRequest(fixture.BusinessId, recountDraft.Version, draft.Name,
                       [new(first, 4m, 4m, null), new(added, null, null, null)], false, "Recount")))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            afterRemoval = Assert.IsType<InventoryPhysicalCountDetail>(
                await response.Content.ReadFromJsonAsync<InventoryPhysicalCountDetail>());
        }
        var removalDraft = Assert.Single(afterRemoval.Drafts);
        Assert.Null(Assert.Single(removalDraft.Lines, line => line.ProductId == added).InitialQuantity);
        Assert.Equal("Recount", removalDraft.CaptureStage);

        using var rejected = await client.PutAsJsonAsync(
            $"/api/commerce/v1/inventory/physical-counts/{countId:D}/drafts/{draft.DraftId:D}",
            new SaveInventoryPhysicalCountDraftRequest(fixture.BusinessId, removalDraft.Version, draft.Name,
                [new(first, 4m, 4m, null), new(added, null, null, null), new(rejectedAfterRecount, 1m, null, null)],
                true, "Count"));
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        await ClosePhysicalCountForTestAsync(countId);
    }

    [Fact]
    public async Task Physical_count_draft_saves_three_hundred_lines_in_one_bounded_operation()
    {
        var first = Guid.NewGuid();
        await SeedAsync(first, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var productIds = Enumerable.Range(0, 315).Select(_ => Guid.NewGuid()).ToArray();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var seed = new SqlCommand("""
                INSERT dbo.Products(ProductId,TenantId,ProductCode,BaseUnitCode,TaxProfileId,
                  Source,Sku,Name,Currency,ManageStock,IsActive,CreatedAt)
                SELECT requested.ProductId,@TenantId,
                  N'BULK-'+CONVERT(nvarchar(36),requested.ProductId),N'EA',source.TaxProfileId,
                  0,CONVERT(nvarchar(36),requested.ProductId),N'Producto de conteo masivo',N'COP',1,1,SYSUTCDATETIME()
                FROM OPENJSON(@Products) WITH(ProductId uniqueidentifier '$') requested
                CROSS JOIN dbo.Products source
                WHERE source.ProductId=@First;
                """, connection);
            seed.Parameters.AddWithValue("@Products", JsonSerializer.Serialize(productIds));
            seed.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            seed.Parameters.AddWithValue("@First", first);
            Assert.Equal(productIds.Length, await seed.ExecuteNonQueryAsync());
        }
        using var client = fixture.CreateAdminClient(InventoryPermissionCodes.Read,
            InventoryPermissionCodes.Adjust,
            InventoryPermissionCodes.ManagePhysicalCounts,
            InventoryPermissionCodes.CapturePhysicalCounts);
        await ConfirmAdjustmentAsync(client, new ConfirmInventoryAdjustmentRequest(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId, DateTimeOffset.UtcNow,
            "INITIAL_BALANCE", fixture.BusinessId, null, [new(1, first, 1m, 1m)]));
        var countId = Guid.NewGuid();
        using var created = await client.PostAsJsonAsync("/api/commerce/v1/inventory/physical-counts",
            new CreateInventoryPhysicalCountRequest(countId, fixture.BusinessId, fixture.WarehouseId,
                "Partial", "PHYSICAL_COUNT", null, "Conteo masivo", productIds));
        Assert.True(created.StatusCode == HttpStatusCode.Created,
            $"Expected Created but received {created.StatusCode}: {await created.Content.ReadAsStringAsync()}");
        var draft = Assert.Single((await created.Content.ReadFromJsonAsync<InventoryPhysicalCountDetail>())!.Drafts);
        var started = Stopwatch.StartNew();
        using var saved = await client.PutAsJsonAsync(
            $"/api/commerce/v1/inventory/physical-counts/{countId:D}/drafts/{draft.DraftId:D}",
            new SaveInventoryPhysicalCountDraftRequest(fixture.BusinessId, draft.Version, draft.Name,
                productIds.Select(id => new InventoryPhysicalCountDraftLineInput(id, 1m, null, null)).ToArray(),
                false, "Count"));
        started.Stop();
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var detail = await saved.Content.ReadFromJsonAsync<InventoryPhysicalCountDetail>();
        Assert.Equal(productIds.Length, Assert.Single(detail!.Drafts).Lines.Count);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(30),
            $"Guardar 315 partidas tardó {started.Elapsed.TotalSeconds:F2} s.");
        await ClosePhysicalCountForTestAsync(countId);
    }

    [Fact]
    public async Task Inventory_confirmations_accept_within_one_second_without_moving_inventory_inline()
    {
        var source = Guid.NewGuid();
        var output = Guid.NewGuid();
        var third = Guid.NewGuid();
        var destination = Guid.NewGuid();
        await SeedAsync(source, output, third, destination);
        using var client = fixture.CreateAdminClient(
            InventoryPermissionCodes.Read,
            InventoryPermissionCodes.Count,
            InventoryPermissionCodes.Adjust,
            InventoryPermissionCodes.DispatchTransfer,
            InventoryPermissionCodes.Damage,
            InventoryPermissionCodes.Convert);
        await ConfirmAdjustmentAsync(client, new(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId, DateTimeOffset.UtcNow,
            "INITIAL_BALANCE", fixture.BusinessId, null, [new(1, source, 20m, 5m)]));

        var initialBalance = await BalanceAsync(fixture.WarehouseId, source);
        var adjustmentId = Guid.NewGuid();
        var transferId = Guid.NewGuid();
        var damageId = Guid.NewGuid();
        var conversionId = Guid.NewGuid();
        var countId = Guid.NewGuid();
        var occurredAt = DateTimeOffset.UtcNow;
        fixture.PauseDocumentProcessing();
        try
        {
            await SendWithinBudgetAsync(client, "/api/commerce/v1/inventory-adjustments/confirm",
                new ConfirmInventoryAdjustmentRequest(adjustmentId, fixture.BusinessId, fixture.WarehouseId,
                    occurredAt, "FOUND_SURPLUS", fixture.BusinessId, null, [new(1, source, 1m, 5m)]),
                $"budget-adjustment-{adjustmentId:N}");
            await SendWithinBudgetAsync(client, "/api/commerce/v1/warehouse-transfers/dispatch",
                new DispatchWarehouseTransferRequest(transferId, fixture.BusinessId, fixture.WarehouseId,
                    destination, occurredAt, "WAREHOUSE_TRANSFER", null, [new(1, source, 1m)]),
                $"budget-transfer-{transferId:N}");
            await SendWithinBudgetAsync(client, "/api/commerce/v1/inventory-damages/confirm",
                new ConfirmInventoryDamageRequest(damageId, fixture.BusinessId, fixture.WarehouseId,
                    occurredAt, "DAMAGE", fixture.BusinessId, null, [new(1, source, 1m)]),
                $"budget-damage-{damageId:N}");
            await SendWithinBudgetAsync(client, "/api/commerce/v1/product-conversions/confirm",
                new ConfirmProductConversionRequest(conversionId, fixture.BusinessId, fixture.WarehouseId,
                    occurredAt, "SPLIT", "PRESENTATION_CHANGE", fixture.BusinessId, null,
                    [new(1, "INPUT", source, 1m, null), new(2, "OUTPUT", output, 1m, null)]),
                $"budget-conversion-{conversionId:N}");
            await SendWithinBudgetAsync(client, "/api/commerce/v1/stock-counts/apply",
                new ApplyStockCountRequest(countId, fixture.BusinessId, fixture.WarehouseId,
                    occurredAt, "PHYSICAL_COUNT", null, [new(source, 20m, 19m)], CostCenterId: fixture.BusinessId),
                $"budget-count-{countId:N}");

            Assert.Equal(initialBalance, await BalanceAsync(fixture.WarehouseId, source));
            foreach (var documentId in new[] { adjustmentId, transferId, damageId, conversionId, countId })
            {
                Assert.Equal(0, await CountAsync("InventoryMovements", documentId));
                Assert.Equal("Pending", await JobStatusAsync(documentId));
            }
        }
        finally
        {
            var signals = fixture.DrainDocumentSignals();
            fixture.ResumeDocumentProcessing();
            foreach (var signal in signals)
                await fixture.DocumentSignals.PublishAsync(signal);
        }
    }

    [Fact]
    public async Task Physical_count_draft_discard_is_atomic_versioned_and_repeated_discard_succeeds()
    {
        var product = Guid.NewGuid();
        await SeedAsync(product, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using var client = fixture.CreateAdminClient(
            InventoryPermissionCodes.Read,
            InventoryPermissionCodes.Adjust,
            InventoryPermissionCodes.ManagePhysicalCounts,
            InventoryPermissionCodes.CapturePhysicalCounts);
        await ConfirmAdjustmentAsync(client, new(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId, DateTimeOffset.UtcNow,
            "INITIAL_BALANCE", fixture.BusinessId, null, [new(1, product, 1m, 1m)]));
        var countId = Guid.NewGuid();
        InventoryPhysicalCountDraft draft;
        using (var create = await client.PostAsJsonAsync(
                   "/api/commerce/v1/inventory/physical-counts",
                   new CreateInventoryPhysicalCountRequest(countId, fixture.BusinessId, fixture.WarehouseId,
                       "Partial", "PHYSICAL_COUNT", null, "Conteo para descartar", [product])))
        {
            Assert.True(create.StatusCode == HttpStatusCode.Created,
                $"Expected Created but received {create.StatusCode}: {await create.Content.ReadAsStringAsync()}");
            draft = Assert.Single(Assert.IsType<InventoryPhysicalCountDetail>(
                await create.Content.ReadFromJsonAsync<InventoryPhysicalCountDetail>()).Drafts);
        }

        using (var stale = await client.PostAsJsonAsync(
                   $"/api/commerce/v1/inventory/physical-counts/{countId:D}/drafts/{draft.DraftId:D}/discard",
                   new DiscardInventoryPhysicalCountDraftRequest(fixture.BusinessId, draft.Version + 1)))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        using (var discard = await client.PostAsJsonAsync(
                   $"/api/commerce/v1/inventory/physical-counts/{countId:D}/drafts/{draft.DraftId:D}/discard",
                   new DiscardInventoryPhysicalCountDraftRequest(fixture.BusinessId, draft.Version)))
            Assert.Equal(HttpStatusCode.NoContent, discard.StatusCode);

        var discarded = Assert.IsType<InventoryPhysicalCountDetail>(
            await client.GetFromJsonAsync<InventoryPhysicalCountDetail>(
                $"/api/commerce/v1/inventory/physical-counts/{countId:D}"));
        Assert.Empty(discarded.Drafts);
        Assert.Equal("Cancelled", discarded.Status);

        using var replay = await client.PostAsJsonAsync(
            $"/api/commerce/v1/inventory/physical-counts/{countId:D}/drafts/{draft.DraftId:D}/discard",
            new DiscardInventoryPhysicalCountDraftRequest(fixture.BusinessId, draft.Version));
        Assert.Equal(HttpStatusCode.NoContent, replay.StatusCode);
    }

    [Fact]
    public async Task Active_physical_counts_can_capture_the_same_product_independently()
    {
        var product = Guid.NewGuid();
        await SeedAsync(product, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using var client = fixture.CreateAdminClient(
            InventoryPermissionCodes.Read,
            InventoryPermissionCodes.Adjust,
            InventoryPermissionCodes.ManagePhysicalCounts,
            InventoryPermissionCodes.CapturePhysicalCounts);
        await ConfirmAdjustmentAsync(client, new(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId, DateTimeOffset.UtcNow,
            "INITIAL_BALANCE", fixture.BusinessId, null, [new(1, product, 1m, 1m)]));
        var firstCountId = Guid.NewGuid();
        var secondCountId = Guid.NewGuid();

        try
        {
            var first = await client.PostAsJsonAsync(
                "/api/commerce/v1/inventory/physical-counts",
                new CreateInventoryPhysicalCountRequest(firstCountId, fixture.BusinessId, fixture.WarehouseId,
                    "Partial", "PHYSICAL_COUNT", null, "Conteo simultáneo A", [product]));
            Assert.True(first.StatusCode == HttpStatusCode.Created,
                $"Expected first count to be created but received {first.StatusCode}: {await first.Content.ReadAsStringAsync()}");

            var second = await client.PostAsJsonAsync(
                "/api/commerce/v1/inventory/physical-counts",
                new CreateInventoryPhysicalCountRequest(secondCountId, fixture.BusinessId, fixture.WarehouseId,
                    "Partial", "PHYSICAL_COUNT", null, "Conteo simultáneo B", [product]));
            Assert.True(second.StatusCode == HttpStatusCode.Created,
                $"Expected the same product in a second active count but received {second.StatusCode}: {await second.Content.ReadAsStringAsync()}");

            var firstDetail = Assert.IsType<InventoryPhysicalCountDetail>(
                await first.Content.ReadFromJsonAsync<InventoryPhysicalCountDetail>());
            var secondDetail = Assert.IsType<InventoryPhysicalCountDetail>(
                await second.Content.ReadFromJsonAsync<InventoryPhysicalCountDetail>());
            Assert.Equal(product, Assert.Single(Assert.Single(firstDetail.Drafts).Lines).ProductId);
            Assert.Equal(product, Assert.Single(Assert.Single(secondDetail.Drafts).Lines).ProductId);
        }
        finally
        {
            await ClosePhysicalCountForTestAsync(firstCountId);
            await ClosePhysicalCountForTestAsync(secondCountId);
        }
    }

    [Fact]
    public async Task General_reconciliation_includes_inventory_products_created_after_the_count_started_as_uncounted()
    {
        var counted = Guid.NewGuid();
        var originalUncounted = Guid.NewGuid();
        var third = Guid.NewGuid();
        var addedAfterStart = Guid.NewGuid();
        await SeedAsync(counted, originalUncounted, third, Guid.NewGuid());
        using var client = fixture.CreateAdminClient(
            InventoryPermissionCodes.Read,
            InventoryPermissionCodes.Adjust,
            InventoryPermissionCodes.Count,
            InventoryPermissionCodes.ManagePhysicalCounts,
            InventoryPermissionCodes.CapturePhysicalCounts);
        await ConfirmAdjustmentAsync(client, new(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId, DateTimeOffset.UtcNow,
            "INITIAL_BALANCE", fixture.BusinessId, null,
            [new(1, counted, 5m, 2m), new(2, originalUncounted, 4m, 2m), new(3, third, 2m, 2m)]));
        var countId = Guid.NewGuid();
        InventoryPhysicalCountDraft draft;
        using (var response = await client.PostAsJsonAsync(
                   "/api/commerce/v1/inventory/physical-counts",
                   new CreateInventoryPhysicalCountRequest(countId, fixture.BusinessId, fixture.WarehouseId,
                       "General", "PHYSICAL_COUNT", null, "Conteo general", [])))
        {
            Assert.True(response.StatusCode == HttpStatusCode.Created,
                $"Expected Created but received {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            draft = Assert.Single(Assert.IsType<InventoryPhysicalCountDetail>(
                await response.Content.ReadFromJsonAsync<InventoryPhysicalCountDetail>()).Drafts);
        }
        using (var response = await client.PutAsJsonAsync(
                   $"/api/commerce/v1/inventory/physical-counts/{countId:D}/drafts/{draft.DraftId:D}",
                   new SaveInventoryPhysicalCountDraftRequest(fixture.BusinessId, draft.Version, draft.Name,
                       draft.Lines.Select(line => new InventoryPhysicalCountDraftLineInput(
                           line.ProductId, line.ProductId == counted ? 3m : null, null,
                           line.ProductId == counted ? null : "No contado")).ToArray(), true)))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await SeedAdditionalInventoryProductAsync(addedAfterStart);
        InventoryReconciliationDetail reconciliation;
        using (var response = await client.PostAsJsonAsync(
                   $"/api/commerce/v1/inventory/physical-counts/{countId:D}/reconciliations",
                   new PrepareInventoryReconciliationRequest(fixture.BusinessId, [new(draft.DraftId, 2)])))
        {
            Assert.True(response.StatusCode == HttpStatusCode.Created,
                $"Expected Created but received {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            reconciliation = Assert.IsType<InventoryReconciliationDetail>(
                await response.Content.ReadFromJsonAsync<InventoryReconciliationDetail>());
        }
        Assert.Equal("Uncounted", Assert.Single(reconciliation.Products,
            product => product.ProductId == originalUncounted).Status);
        var addedProduct = Assert.Single(reconciliation.Products,
            product => product.ProductId == addedAfterStart);
        Assert.Equal("Uncounted", addedProduct.Status);
        Assert.Equal(0m, addedProduct.ProposedQuantity);
        await ClosePhysicalCountForTestAsync(countId);
    }

    [Fact]
    public async Task Physical_count_reconciliation_sums_selected_drafts_and_preserves_movements_after_capture()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await SeedAsync(first, second, Guid.NewGuid(), Guid.NewGuid());
        using var client = fixture.CreateAdminClient(
            InventoryPermissionCodes.Read,
            InventoryPermissionCodes.Adjust,
            InventoryPermissionCodes.Count,
            InventoryPermissionCodes.ManagePhysicalCounts,
            InventoryPermissionCodes.CapturePhysicalCounts);
        var occurred = new DateTimeOffset(2026, 8, 20, 9, 0, 0, TimeSpan.FromHours(-5));

        await ConfirmAdjustmentAsync(client, new(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId, occurred,
            "INITIAL_BALANCE", fixture.BusinessId, "Base para inventario físico",
            [new(1, first, 10m, 5m), new(2, second, 20m, 5m)]));

        var countId = Guid.NewGuid();
        var firstDraftName = $"Equipo A {countId:N}";
        var secondDraftName = $"Equipo B {countId:N}";
        Guid firstDraft;
        using (var create = await client.PostAsJsonAsync(
                   "/api/commerce/v1/inventory/physical-counts",
                   new CreateInventoryPhysicalCountRequest(
                       countId, fixture.BusinessId, fixture.WarehouseId, "Partial", "PHYSICAL_COUNT", null,
                       firstDraftName, [first, second])))
        {
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
            var detail = await create.Content.ReadFromJsonAsync<InventoryPhysicalCountDetail>();
            firstDraft = Assert.Single(Assert.IsType<InventoryPhysicalCountDetail>(detail).Drafts).DraftId;
        }

        var secondCountId = Guid.NewGuid();
        Guid secondDraft;
        using (var createDraft = await client.PostAsJsonAsync(
                   "/api/commerce/v1/inventory/physical-counts",
                   new CreateInventoryPhysicalCountRequest(secondCountId, fixture.BusinessId, fixture.WarehouseId,
                       "Partial", "PHYSICAL_COUNT", null, secondDraftName, [first])))
        {
            Assert.Equal(HttpStatusCode.Created, createDraft.StatusCode);
            secondDraft = Assert.Single(Assert.IsType<InventoryPhysicalCountDetail>(
                await createDraft.Content.ReadFromJsonAsync<InventoryPhysicalCountDetail>()).Drafts).DraftId;
        }

        using (var response = await client.PutAsJsonAsync(
                   $"/api/commerce/v1/inventory/physical-counts/{countId:D}/drafts/{firstDraft:D}",
                   new SaveInventoryPhysicalCountDraftRequest(fixture.BusinessId, 1, firstDraftName,
                       [new(first, 10m, 9m, null), new(second, 20m, 22m, null)], true)))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        using (var response = await client.PutAsJsonAsync(
                   $"/api/commerce/v1/inventory/physical-counts/{secondCountId:D}/drafts/{secondDraft:D}",
                   new SaveInventoryPhysicalCountDraftRequest(fixture.BusinessId, 1, secondDraftName,
                       [new(first, 2m, 2m, null)], true, "Recount")))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var updated = Assert.IsType<InventoryPhysicalCountDetail>(
                await response.Content.ReadFromJsonAsync<InventoryPhysicalCountDetail>());
            Assert.Equal("Recount", Assert.Single(updated.Drafts, draft => draft.DraftId == secondDraft).CaptureStage);
        }

        var filteredDrafts = await client.GetFromJsonAsync<InventoryPhysicalCountDraftPage>(
            $"/api/commerce/v1/inventory/physical-count-drafts?search={Uri.EscapeDataString(secondDraftName)}&page=1&pageSize=1&from=2020-01-01T00:00:00Z&to=2030-01-01T00:00:00Z");
        Assert.NotNull(filteredDrafts);
        Assert.Equal(1, filteredDrafts.TotalCount);
        Assert.Equal(secondDraftName, Assert.Single(filteredDrafts.Items).Name);
        Assert.True(Assert.Single(filteredDrafts.Items).CanReconcile);

        await ExecuteAsync("UPDATE dbo.InventoryPhysicalCountLists SET Status=N'PreCounted' WHERE InventoryPhysicalCountListId=@Id", secondDraft);
        var legacyDraft = await client.GetFromJsonAsync<InventoryPhysicalCountDraftPage>(
            $"/api/commerce/v1/inventory/physical-count-drafts?search={Uri.EscapeDataString(secondDraftName)}&page=1&pageSize=1");
        Assert.Equal("Ready", Assert.Single(legacyDraft!.Items).Status);
        Assert.False(Assert.Single(legacyDraft.Items).CanReconcile);
        await ExecuteAsync("UPDATE dbo.InventoryPhysicalCountLists SET Status=N'Ready' WHERE InventoryPhysicalCountListId=@Id", secondDraft);

        await ExecuteAsync("UPDATE dbo.InventoryPhysicalCounts SET Status=N'Review' WHERE InventoryPhysicalCountId=@Id", secondCountId);
        var reviewDraft = await client.GetFromJsonAsync<InventoryPhysicalCountDraftPage>(
            $"/api/commerce/v1/inventory/physical-count-drafts?search={Uri.EscapeDataString(secondDraftName)}&page=1&pageSize=1");
        Assert.False(Assert.Single(reviewDraft!.Items).CanReconcile);
        await ExecuteAsync("UPDATE dbo.InventoryPhysicalCounts SET Status=N'Open' WHERE InventoryPhysicalCountId=@Id", secondCountId);

        InventoryReconciliationDetail reconciliation;
        using (var prepare = await client.PostAsJsonAsync(
                   $"/api/commerce/v1/inventory/physical-counts/{countId:D}/reconciliations",
                   new PrepareInventoryReconciliationRequest(fixture.BusinessId,
                       [new(firstDraft, 1), new(secondDraft, 1)])))
        {
            Assert.True(prepare.StatusCode == HttpStatusCode.Created,
                $"Expected Created but received {prepare.StatusCode}: {await prepare.Content.ReadAsStringAsync()}");
            reconciliation = Assert.IsType<InventoryReconciliationDetail>(
                await prepare.Content.ReadFromJsonAsync<InventoryReconciliationDetail>());
        }
        Assert.Equal(11m, Assert.Single(reconciliation.Products, product => product.ProductId == first).ProposedQuantity);
        Assert.Equal(22m, Assert.Single(reconciliation.Products, product => product.ProductId == second).ProposedQuantity);
        Assert.All(reconciliation.Products.Where(product => product.Status == "Uncounted"),
            product => Assert.Equal(0m, product.ProposedQuantity));

        var previousReconciliationId = reconciliation.ReconciliationId;
        using (var reselect = await client.PostAsJsonAsync(
                   $"/api/commerce/v1/inventory/physical-counts/{countId:D}/reconciliations",
                   new PrepareInventoryReconciliationRequest(fixture.BusinessId,
                       [new(firstDraft, 1), new(secondDraft, 1)])))
        {
            Assert.Equal(HttpStatusCode.Created, reselect.StatusCode);
            reconciliation = Assert.IsType<InventoryReconciliationDetail>(
                await reselect.Content.ReadFromJsonAsync<InventoryReconciliationDetail>());
        }
        Assert.NotEqual(previousReconciliationId, reconciliation.ReconciliationId);
        Assert.Equal(2, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.InventoryPhysicalCountReconciliations WHERE InventoryPhysicalCountId=@Id", countId));
        var selectedDrafts = await client.GetFromJsonAsync<InventoryPhysicalCountDraftPage>(
            $"/api/commerce/v1/inventory/physical-count-drafts?search={Uri.EscapeDataString(secondDraftName)}&page=1&pageSize=1&from=2020-01-01T00:00:00Z&to=2030-01-01T00:00:00Z");
        Assert.Equal(0, selectedDrafts?.TotalCount);

        await ExecuteAsync("UPDATE dbo.InventoryPhysicalCountLists SET Status=N'InProgress' WHERE InventoryPhysicalCountListId=@Id", firstDraft);
        try
        {
            using var staleApply = await client.PostAsJsonAsync(
                $"/api/commerce/v1/inventory/physical-counts/{countId:D}/reconciliations/{reconciliation.ReconciliationId:D}/apply",
                new ApplyInventoryReconciliationRequest(fixture.BusinessId, "Counted", CostCenterId: fixture.BusinessId));
            Assert.Equal(HttpStatusCode.Conflict, staleApply.StatusCode);
        }
        finally
        {
            await ExecuteAsync("UPDATE dbo.InventoryPhysicalCountLists SET Status=N'Ready' WHERE InventoryPhysicalCountListId=@Id", firstDraft);
        }
        var stillReady = await client.GetFromJsonAsync<InventoryReconciliationDetail>(
            $"/api/commerce/v1/inventory/physical-counts/{countId:D}/reconciliation");
        Assert.Null(stillReady?.CountedDocumentId);

        await ConfirmAdjustmentAsync(client, new(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId, occurred.AddMinutes(5),
            "FOUND_SURPLUS", fixture.BusinessId, "Movimiento posterior al conteo",
            [new(1, first, 3m, 5m)]));

        Guid finalOperationId = Guid.Empty;
        fixture.PauseDocumentProcessing();
        try
        {
            using (var apply = await client.PostAsJsonAsync(
                       $"/api/commerce/v1/inventory/physical-counts/{countId:D}/reconciliations/{reconciliation.ReconciliationId:D}/apply",
                       new ApplyInventoryReconciliationRequest(fixture.BusinessId, "Counted", CostCenterId: fixture.BusinessId)))
            {
                Assert.True(apply.StatusCode == HttpStatusCode.Accepted,
                    $"Expected Accepted but received {apply.StatusCode}: {await apply.Content.ReadAsStringAsync()}");
            }
            var applying = await client.GetFromJsonAsync<InventoryReconciliationDetail>(
                $"/api/commerce/v1/inventory/physical-counts/{countId:D}/reconciliation");
            finalOperationId = Assert.IsType<Guid>(Assert.IsType<InventoryReconciliationDetail>(applying).CountedDocumentId);

            using (var reselect = await client.PostAsJsonAsync(
                       $"/api/commerce/v1/inventory/physical-counts/{countId:D}/reconciliations",
                       new PrepareInventoryReconciliationRequest(fixture.BusinessId,
                           [new(firstDraft, 1), new(secondDraft, 1)])))
                Assert.Equal(HttpStatusCode.Conflict, reselect.StatusCode);

            Assert.Equal(0, await CountAsync("InventoryMovements", finalOperationId));
            Assert.Equal(13m, (await BalanceAsync(fixture.WarehouseId, first)).Quantity);
            Assert.Equal(20m, (await BalanceAsync(fixture.WarehouseId, second)).Quantity);

            var signal = Assert.Single(fixture.DrainDocumentSignals());
            Assert.Equal(finalOperationId, signal.DocumentId);
            Assert.Equal(InventoryDocumentTypes.StockCount, signal.DocumentType);
            fixture.ResumeDocumentProcessing();
            await fixture.DocumentSignals.PublishAsync(signal);

            var completed = await client.GetFromJsonAsync<InventoryPhysicalCountDetail>(
                $"/api/commerce/v1/inventory/physical-counts/{countId:D}");
            Assert.NotNull(completed);
            Assert.Equal("Reconciling", completed.Status);
        }
        finally
        {
            fixture.ResumeDocumentProcessing();
            fixture.DrainDocumentSignals();
        }

        Assert.Equal(14m, (await BalanceAsync(fixture.WarehouseId, first)).Quantity);
        Assert.Equal(22m, (await BalanceAsync(fixture.WarehouseId, second)).Quantity);
        Assert.Equal(2, await CountAsync("InventoryMovements", finalOperationId));
        using (var reselect = await client.PostAsJsonAsync(
                   $"/api/commerce/v1/inventory/physical-counts/{countId:D}/reconciliations",
                   new PrepareInventoryReconciliationRequest(fixture.BusinessId,
                       [new(firstDraft, 1), new(secondDraft, 1)])))
            Assert.Equal(HttpStatusCode.Conflict, reselect.StatusCode);
        using (var reuseFromOtherCount = await client.PostAsJsonAsync(
                   $"/api/commerce/v1/inventory/physical-counts/{secondCountId:D}/reconciliations",
                   new PrepareInventoryReconciliationRequest(fixture.BusinessId, [new(secondDraft, 1)])))
            Assert.Equal(HttpStatusCode.Conflict, reuseFromOtherCount.StatusCode);
        using (var discardAppliedDraft = await client.PostAsJsonAsync(
                   $"/api/commerce/v1/inventory/physical-counts/{secondCountId:D}/drafts/{secondDraft:D}/discard",
                   new DiscardInventoryPhysicalCountDraftRequest(fixture.BusinessId, 2)))
            Assert.Equal(HttpStatusCode.Conflict, discardAppliedDraft.StatusCode);
        var appliedReconciliation = await client.GetFromJsonAsync<InventoryReconciliationDetail>(
            $"/api/commerce/v1/inventory/physical-counts/{countId:D}/reconciliation");
        Assert.Equal(reconciliation.ReconciliationId, appliedReconciliation?.ReconciliationId);
        Assert.Equal("Applied", appliedReconciliation?.CountedApplicationStatus);
        Assert.Equal(finalOperationId, appliedReconciliation?.CountedDocumentId);
        var countOperations = await client.GetFromJsonAsync<InventoryOperationPage>(
            $"/api/commerce/v1/inventory/operations?documentType=StockCount&search={Uri.EscapeDataString(appliedReconciliation!.CountedDocumentNumber!)}&page=1&pageSize=20");
        Assert.Contains(countOperations!.Items, operation => operation.DocumentId == finalOperationId);
        var countOperationDetail = await client.GetFromJsonAsync<InventoryOperationDetail>(
            $"/api/commerce/v1/inventory/operations/{finalOperationId:D}");
        Assert.Equal(finalOperationId, countOperationDetail?.DocumentId);
        Assert.Equal(2, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.InventoryPhysicalCountReconciliations WHERE InventoryPhysicalCountId=@Id", countId));
        Assert.Equal(2, await CountAsync("InventoryMovements", finalOperationId));
        await ClosePhysicalCountForTestAsync(countId);
        await ClosePhysicalCountForTestAsync(secondCountId);
    }

    [Fact]
    public async Task Reconciliation_saves_all_uncounted_products_and_applies_negative_balance_at_zero()
    {
        var countedProduct = Guid.NewGuid();
        var uncountedProduct = Guid.NewGuid();
        await SeedAsync(countedProduct, uncountedProduct, Guid.NewGuid(), Guid.NewGuid());
        using var client = fixture.CreateAdminClient(
            InventoryPermissionCodes.Read,
            InventoryPermissionCodes.Adjust,
            InventoryPermissionCodes.Count,
            InventoryPermissionCodes.ManagePhysicalCounts,
            InventoryPermissionCodes.CapturePhysicalCounts);
        await ConfirmAdjustmentAsync(client, new(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId, DateTimeOffset.UtcNow,
            "INITIAL_BALANCE", fixture.BusinessId, null,
            [new(1, countedProduct, 5m, 2m), new(2, uncountedProduct, 6m, 2m)]));
        await ExecuteAsync("UPDATE dbo.InventoryBalances SET QuantityOnHand=-2,InventoryValue=-4,OriginContextId=NULL,OriginSnapshotSequence=NULL WHERE ProductId=@Id", uncountedProduct);

        var countId = Guid.NewGuid();
        InventoryPhysicalCountDetail created;
        using (var response = await client.PostAsJsonAsync(
                   "/api/commerce/v1/inventory/physical-counts",
                   new CreateInventoryPhysicalCountRequest(countId, fixture.BusinessId,
                       fixture.WarehouseId, "Partial", "PHYSICAL_COUNT", null,
                       "Conteo parcial", [countedProduct, uncountedProduct])))
        {
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            created = Assert.IsType<InventoryPhysicalCountDetail>(
                await response.Content.ReadFromJsonAsync<InventoryPhysicalCountDetail>());
        }
        var sourceDraft = Assert.Single(created.Drafts);
        using (var response = await client.PutAsJsonAsync(
                   $"/api/commerce/v1/inventory/physical-counts/{countId:D}/drafts/{sourceDraft.DraftId:D}",
                   new SaveInventoryPhysicalCountDraftRequest(fixture.BusinessId, 1,
                       sourceDraft.Name,
                       [new(countedProduct, 4m, null, null), new(uncountedProduct, null, null, "Pendiente")], true)))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        InventoryReconciliationDetail reconciliation;
        using (var response = await client.PostAsJsonAsync(
                   $"/api/commerce/v1/inventory/physical-counts/{countId:D}/reconciliations",
                   new PrepareInventoryReconciliationRequest(fixture.BusinessId,
                       [new(sourceDraft.DraftId, 2)])))
        {
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            reconciliation = Assert.IsType<InventoryReconciliationDetail>(
                await response.Content.ReadFromJsonAsync<InventoryReconciliationDetail>());
        }
        var uncounted = reconciliation.Products.Where(product => product.Status == "Uncounted").ToArray();
        Assert.Contains(uncounted, product => product.ProductId == uncountedProduct);
        Assert.Contains(uncounted, product => product.ProductId == fixture.ProductId);
        Assert.All(uncounted, product => Assert.Equal(0m, product.ProposedQuantity));

        var pendingDraftId = Guid.NewGuid();
        using (var response = await client.PostAsJsonAsync(
                   $"/api/commerce/v1/inventory/physical-counts/{countId:D}/reconciliations/{reconciliation.ReconciliationId:D}/drafts",
                   new SaveInventoryReconciliationDraftRequest(fixture.BusinessId,
                       "Uncounted", pendingDraftId, "Pendientes de la conciliación")))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var detail = Assert.IsType<InventoryPhysicalCountDetail>(
                await response.Content.ReadFromJsonAsync<InventoryPhysicalCountDetail>());
            var pendingDraft = Assert.Single(detail.Drafts, draft => draft.DraftId == pendingDraftId);
            Assert.Equal(uncounted.Length, pendingDraft.Lines.Count);
            Assert.Contains(pendingDraft.Lines, line => line.ProductId == uncountedProduct);
            Assert.Contains(pendingDraft.Lines, line => line.ProductId == fixture.ProductId);
            Assert.All(pendingDraft.Lines, line => Assert.Null(line.InitialQuantity));
        }

        using (var response = await client.PostAsJsonAsync(
                   $"/api/commerce/v1/inventory/physical-counts/{countId:D}/reconciliations/{reconciliation.ReconciliationId:D}/apply",
                   new ApplyInventoryReconciliationRequest(fixture.BusinessId, "Uncounted", CostCenterId: fixture.BusinessId)))
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        for (var attempt = 0; attempt < 80 && (await BalanceAsync(fixture.WarehouseId, uncountedProduct)).Quantity != 0; attempt++)
            await Task.Delay(25);
        Assert.Equal(0m, (await BalanceAsync(fixture.WarehouseId, uncountedProduct)).Quantity);
        Assert.Equal(5m, (await BalanceAsync(fixture.WarehouseId, countedProduct)).Quantity);
    }

    [Fact]
    public async Task Stock_count_with_two_changed_products_creates_two_kardex_movements()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await SeedAsync(first, second, Guid.NewGuid(), Guid.NewGuid());
        using var client = fixture.CreateAdminClient(
            InventoryPermissionCodes.Count,
            InventoryPermissionCodes.Adjust);
        var occurred = new DateTimeOffset(2026, 8, 13, 9, 0, 0, TimeSpan.FromHours(-5));

        await ConfirmAdjustmentAsync(client, new(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId, occurred,
            "INITIAL_BALANCE", fixture.BusinessId, "Base para conteo de dos líneas",
            [new(1, first, 10m, 5m), new(2, second, 8m, 5m)]));

        var countId = Guid.NewGuid();
        using (var start = await client.PostAsJsonAsync(
            "/api/commerce/v1/stock-counts/start",
            new StartStockCountRequest(
                countId, fixture.BusinessId, fixture.WarehouseId,
                occurred.AddMinutes(1), "PHYSICAL_COUNT", "Conteo de dos líneas",
                [new StartStockCountLineRequest(first, 9m), new StartStockCountLineRequest(second, 7m)], CostCenterId: fixture.BusinessId)))
        {
            Assert.Equal(HttpStatusCode.OK, start.StatusCode);
            var draft = await start.Content.ReadFromJsonAsync<StockCountDraft>();
            Assert.NotNull(draft);
            Assert.Equal(2, draft.Lines.Count);
        }

        using (var request = new HttpRequestMessage(
            HttpMethod.Post, $"/api/commerce/v1/stock-counts/{countId:D}/confirm")
        {
            Content = JsonContent.Create(new ConfirmStockCountRequest(
                fixture.BusinessId,
                [new(1, first, 7m), new(2, second, 12m)]))
        })
        {
            request.Headers.Add("Idempotency-Key", $"count-two-{countId:N}");
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }

        Assert.Equal(7m, (await BalanceAsync(fixture.WarehouseId, first)).Quantity);
        Assert.Equal(12m, (await BalanceAsync(fixture.WarehouseId, second)).Quantity);
        Assert.Equal(2, await CountAsync("InventoryMovements", countId));
        Assert.Equal(-3m, await ScalarAsync<decimal>(
            "SELECT QuantityChange FROM dbo.InventoryMovements WHERE DocumentId=@Id AND ProductId='" + first + "'", countId));
        Assert.Equal(4m, await ScalarAsync<decimal>(
            "SELECT QuantityChange FROM dbo.InventoryMovements WHERE DocumentId=@Id AND ProductId='" + second + "'", countId));
    }
    [Fact]
    public async Task Damage_updates_inventory_once_and_queries_respect_cost_permission()
    {
        var product = Guid.NewGuid();
        await SeedAsync(product, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using var client = fixture.CreateAdminClient(InventoryPermissionCodes.Adjust, InventoryPermissionCodes.Damage, InventoryPermissionCodes.Read, InventoryPermissionCodes.ReadCosts);
        await ConfirmAdjustmentAsync(client, new(Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId, DateTimeOffset.UtcNow, "INITIAL_BALANCE", fixture.BusinessId, null, [new(1, product, 10m, 5m)]));
        var damageId = Guid.NewGuid();
        var request = new ConfirmInventoryDamageRequest(damageId, fixture.BusinessId, fixture.WarehouseId, DateTimeOffset.UtcNow, "DAMAGE", fixture.BusinessId, "Empaque destruido", [new(1, product, 3m)]);
        var key = $"damage-{damageId:N}";
        var accepted = await SendAsync(client, "/api/commerce/v1/inventory-damages/confirm", request, key);
        var replay = await SendAsync(client, "/api/commerce/v1/inventory-damages/confirm", request, key);
        Assert.False(accepted.IdempotentReplay); Assert.True(replay.IdempotentReplay);
        Assert.Equal((7m,5m,35m), await BalanceAsync(fixture.WarehouseId, product));
        var damagedWarehouseId = await ScalarAsync<Guid>(
            "SELECT DestinationWarehouseId FROM dbo.InventoryOperations WHERE InventoryOperationId=@Id", damageId);
        Assert.Equal((3m,0m,0m), await BalanceAsync(damagedWarehouseId, product));
        Assert.Equal(-3m, await ScalarAsync<decimal>("SELECT QuantityChange FROM dbo.InventoryMovements WHERE DocumentId=@Id AND MovementType=N'InventoryDamage'", damageId));
        Assert.Equal(3m, await ScalarAsync<decimal>("SELECT QuantityChange FROM dbo.InventoryMovements WHERE DocumentId=@Id AND MovementType=N'DamageWarehouseIn'", damageId));
        Assert.Equal("DamageWarehouse", await ScalarAsync<string>(
            "SELECT CostPoolScope FROM dbo.InventoryMovements WHERE DocumentId=@Id AND MovementType=N'DamageWarehouseIn'", damageId));
        Assert.Equal(0m, await ScalarAsync<decimal>(
            "SELECT PoolInventoryValueAfter FROM dbo.InventoryMovements WHERE DocumentId=@Id AND MovementType=N'DamageWarehouseIn'", damageId));
        Assert.Equal("WeightedAverageReceipt", await ScalarAsync<string>(
            "SELECT ValuationMode FROM dbo.InventoryMovements WHERE DocumentId=@Id AND MovementType=N'DamageWarehouseIn'", damageId));
        Assert.Equal(2, await CountAsync("InventoryMovements", damageId)); Assert.Equal(1, await CountAsync("ServerOutboxMessages", damageId));
        Assert.Equal("Posted", await ScalarAsync<string>(
            "SELECT Status FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id AND SourceDocumentType=N'Damage'", damageId));
        Assert.Equal("DamagedInventoryExpense", await ScalarAsync<string>(
            "SELECT JSON_VALUE(PayloadJson,'$.counterpartAccountingCategory') FROM dbo.AccountingSourceDocuments WHERE SourceDocumentId=@Id AND SourceDocumentType=N'Damage'", damageId));
        Assert.Equal(15m, await ScalarAsync<decimal>(
            "SELECT SUM(line.Debit) FROM dbo.AccountingEntries entry INNER JOIN dbo.AccountingEntryLines line ON line.EntryId=entry.EntryId INNER JOIN dbo.AccountingAccounts account ON account.AccountId=line.AccountId WHERE entry.SourceDocumentId=@Id AND entry.SourceDocumentType=N'Damage' AND account.Code=N'52959501'", damageId));
        Assert.Equal(15m, await ScalarAsync<decimal>(
            "SELECT SUM(line.Credit) FROM dbo.AccountingEntries entry INNER JOIN dbo.AccountingEntryLines line ON line.EntryId=entry.EntryId INNER JOIN dbo.AccountingAccounts account ON account.AccountId=line.AccountId WHERE entry.SourceDocumentId=@Id AND entry.SourceDocumentType=N'Damage' AND account.Code=N'143505'", damageId));
        var balances = await client.GetFromJsonAsync<InventoryBalancePage>($"/api/commerce/v1/inventory/balances?warehouseId={fixture.WarehouseId:D}&search=Insumo&page=1&pageSize=20");
        var row = Assert.Single(balances!.Items.Where(x => x.ProductId == product)); Assert.Equal(5m,row.AverageUnitCost); Assert.Equal(35m,row.InventoryValue);
        foreach (var search in new[] { $"REF-{product:N}", $"BAR-{product:N}" })
        {
            var result = await client.GetFromJsonAsync<InventoryBalancePage>($"/api/commerce/v1/inventory/balances?warehouseId={fixture.WarehouseId:D}&search={search}&page=1&pageSize=20");
            Assert.Contains(result!.Items, item => item.ProductId == product);
        }
        var products = await client.GetFromJsonAsync<InventoryProductPage>($"/api/commerce/v1/inventory/products?warehouseId={fixture.WarehouseId:D}&search=Insumo&page=1&pageSize=20");
        var productRow = Assert.Single(products!.Items.Where(x => x.ProductId == product)); Assert.Equal(7m, productRow.QuantityOnHand); Assert.Equal(5m, productRow.AverageUnitCost);
        foreach (var search in new[] { $"I-{product:N}", $"REF-{product:N}", $"BAR-{product:N}" })
        {
            var result = await client.GetFromJsonAsync<InventoryProductPage>($"/api/commerce/v1/inventory/products?warehouseId={fixture.WarehouseId:D}&search={search}&page=1&pageSize=20");
            Assert.Contains(result!.Items, item => item.ProductId == product);
        }
        var movements = await client.GetFromJsonAsync<InventoryMovementPage>($"/api/commerce/v1/inventory/movements?productId={product:D}&page=1&pageSize=20");
        Assert.Contains(movements!.Items,x=>x.DocumentId==damageId&&x.MovementType=="InventoryDamage");
        var damageMovement = Assert.Single(movements.Items, item => item.DocumentId == damageId);
        Assert.Equal("Salida por avería", damageMovement.MovementTypeLabel);
        Assert.Equal("Baja de inventario", damageMovement.DocumentTypeLabel);
        var searchedMovements = await client.GetFromJsonAsync<InventoryMovementPage>($"/api/commerce/v1/inventory/movements?search=REF-{product:N}&page=1&pageSize=20");
        Assert.Contains(searchedMovements!.Items, x => x.DocumentId == damageId);
        var movementOptions = await client.GetFromJsonAsync<InventoryMovementFilterOptions>("/api/commerce/v1/inventory/movements/filter-options");
        Assert.Contains("Damage", movementOptions!.DocumentTypes);
        Assert.Contains("InventoryDamage", movementOptions.MovementTypes);
        Assert.Contains(movementOptions.DocumentTypeOptions!, item => item.Code == "Damage" && item.Label == damageMovement.DocumentTypeLabel && item.IsActive);
        Assert.Contains(movementOptions.MovementTypeOptions!, item => item.Code == "InventoryDamage" && item.Label == damageMovement.MovementTypeLabel && item.IsActive);
        var filteredMovements = await client.GetFromJsonAsync<InventoryMovementPage>($"/api/commerce/v1/inventory/movements?productId={product:D}&documentType=Damage&movementType=InventoryDamage&page=1&pageSize=1");
        Assert.Equal(1, filteredMovements!.TotalCount);
        Assert.Equal(damageId, Assert.Single(filteredMovements.Items).DocumentId);
        var searchedOperations = await client.GetFromJsonAsync<InventoryOperationPage>("/api/commerce/v1/inventory/operations?search=Insumo&page=1&pageSize=20");
        Assert.Contains(searchedOperations!.Items, x => x.DocumentId == damageId);
        var filteredOperations = await client.GetFromJsonAsync<InventoryOperationPage>("/api/commerce/v1/inventory/operations?documentType=Damage&reasonCode=DAMAGE&page=1&pageSize=20");
        Assert.Contains(filteredOperations!.Items, x => x.DocumentId == damageId);
        var damageOperation = Assert.Single(filteredOperations.Items, item => item.DocumentId == damageId);
        Assert.Equal(damageMovement.DocumentTypeLabel, damageOperation.DocumentTypeLabel);
        Assert.Equal("Procesado", damageOperation.StatusLabel);
        Assert.False(string.IsNullOrWhiteSpace(damageOperation.ReasonName));
        var detail = await client.GetFromJsonAsync<InventoryOperationDetail>($"/api/commerce/v1/inventory/operations/{damageId:D}");
        Assert.Equal(damageOperation.DocumentTypeLabel, detail!.DocumentTypeLabel);
        Assert.Equal(damageOperation.StatusLabel, detail.StatusLabel);
        await using (var metadata = new SqlConnection(fixture.ConnectionString))
        {
            await metadata.OpenAsync();
            await using var rename = metadata.CreateCommand();
            rename.CommandText = "UPDATE reference.Options SET Label=@Label WHERE CatalogCode=N'inventory-movement-type' AND Code=N'InventoryDamage';";
            rename.Parameters.AddWithValue("@Label", "Avería: etiqueta del catálogo");
            try
            {
                await rename.ExecuteNonQueryAsync();
                using var scope = fixture.CreateScope();
                var store = scope.ServiceProvider.GetRequiredService<Auraly.Application.Inventory.IInventoryQueryStore>();
                var identity = new InventoryUserIdentity(fixture.UserId, fixture.TenantId, fixture.BusinessId, new HashSet<string> { InventoryPermissionCodes.Read });
                using var reads = new InventoryBalanceProcessingTests.CommandCounter(new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog);
                var watch = Stopwatch.StartNew();
                var first = await store.GetMovementsAsync(identity, new(fixture.BusinessId, fixture.WarehouseId, product, null, null, null, null, null, 1, 1), false, default);
                var second = await store.GetMovementsAsync(identity, new(fixture.BusinessId, fixture.WarehouseId, product, null, null, null, null, null, 2, 1), false, default);
                var options = await store.GetMovementFilterOptionsAsync(identity, default);
                watch.Stop();
                Assert.Equal(3, reads.Count);
                Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
                Assert.Equal(first.TotalCount, second.TotalCount);
                Assert.NotEqual(Assert.Single(first.Items).InventoryMovementId, Assert.Single(second.Items).InventoryMovementId);
                Assert.Equal("Avería: etiqueta del catálogo", first.Items[0].MovementTypeLabel);
                Assert.Contains(options.MovementTypeOptions!, item => item.Code == "InventoryDamage" && item.Label == first.Items[0].MovementTypeLabel);
                Assert.Null(first.Items[0].ValueChange);
            }
            finally
            {
                rename.Parameters["@Label"].Value = damageMovement.MovementTypeLabel;
                await rename.ExecuteNonQueryAsync();
            }
        }
        var excludedOperations = await client.GetFromJsonAsync<InventoryOperationPage>("/api/commerce/v1/inventory/operations?documentType=Damage&reasonCode=EXPIRED&page=1&pageSize=20");
        Assert.DoesNotContain(excludedOperations!.Items, x => x.DocumentId == damageId);
        using var restricted = fixture.CreateAdminClient(InventoryPermissionCodes.Read);
        var hidden = await restricted.GetFromJsonAsync<InventoryBalancePage>($"/api/commerce/v1/inventory/balances?warehouseId={fixture.WarehouseId:D}&search=Insumo&page=1&pageSize=20");
        var hiddenRow = Assert.Single(hidden!.Items.Where(x => x.ProductId == product)); Assert.Null(hiddenRow.AverageUnitCost); Assert.Null(hiddenRow.InventoryValue);
        var hiddenProducts = await restricted.GetFromJsonAsync<InventoryProductPage>($"/api/commerce/v1/inventory/products?warehouseId={fixture.WarehouseId:D}&search=Insumo&page=1&pageSize=20");
        Assert.Null(Assert.Single(hiddenProducts!.Items.Where(x => x.ProductId == product)).AverageUnitCost);
    }

    [Fact]
    public async Task Irreversible_damage_consumes_ingredients_without_moving_them_to_damage_warehouse()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await SeedAsync(first, second, Guid.NewGuid(), Guid.NewGuid());
        using var client = fixture.CreateAdminClient(
            InventoryPermissionCodes.Adjust, InventoryPermissionCodes.Damage);
        await ConfirmAdjustmentAsync(client, new(Guid.NewGuid(), fixture.BusinessId,
            fixture.WarehouseId, DateTimeOffset.UtcNow, "INITIAL_BALANCE", fixture.BusinessId,
            null, [new(1, first, 10m, 5m), new(2, second, 10m, 7m)]));
        var documentId = Guid.NewGuid();
        var request = new ConfirmInventoryDamageRequest(documentId,
            fixture.BusinessId, fixture.WarehouseId, DateTimeOffset.UtcNow,
            "DAMAGE", fixture.BusinessId, "Platos preparados descartados",
            [new(1, first, 3m), new(2, second, 2m)], "Irreversible");
        var key = $"irreversible-{documentId:N}";
        var accepted = await SendAsync(client,
            "/api/commerce/v1/inventory-damages/confirm", request, key);
        var replay = await SendAsync(client,
            "/api/commerce/v1/inventory-damages/confirm", request, key);
        Assert.False(accepted.IdempotentReplay);
        Assert.True(replay.IdempotentReplay);
        Assert.Equal((7m, 5m, 35m), await BalanceAsync(fixture.WarehouseId, first));
        Assert.Equal((8m, 7m, 56m), await BalanceAsync(fixture.WarehouseId, second));
        Assert.Equal("Irreversible", await ScalarAsync<string>(
            "SELECT DamageDisposition FROM dbo.InventoryOperations WHERE InventoryOperationId=@Id",
            documentId));
        Assert.Equal(2, await CountAsync("InventoryMovements", documentId));
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.InventoryMovements WHERE DocumentId=@Id AND MovementType=N'DamageWarehouseIn'",
            documentId));
        Assert.Equal(29m, await ScalarAsync<decimal>(
            "SELECT -SUM(ValueChange) FROM dbo.InventoryMovements WHERE DocumentId=@Id",
            documentId));
        Assert.Equal("Posted", await ScalarAsync<string>(
            "SELECT Status FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id AND SourceDocumentType=N'Damage'",
            documentId));
        var snapshot = await ScalarAsync<string>(
            "SELECT (SELECT * FROM dbo.InventoryOperations WHERE InventoryOperationId=@Id FOR JSON PATH)", documentId);
        await using var migrationConnection = new SqlConnection(fixture.ConnectionString);
        await migrationConnection.OpenAsync();
        await fixture.ApplyMigrationAsync("20260903_BackfillLegacyDamageWarehouses.sql", migrationConnection);
        await fixture.ApplyMigrationAsync("20260903_BackfillLegacyDamageWarehouses.sql", migrationConnection);
        Assert.Equal(snapshot, await ScalarAsync<string>(
            "SELECT (SELECT * FROM dbo.InventoryOperations WHERE InventoryOperationId=@Id FOR JSON PATH)", documentId));
        Assert.Equal((7m, 5m, 35m), await BalanceAsync(fixture.WarehouseId, first));
        Assert.Equal((8m, 7m, 56m), await BalanceAsync(fixture.WarehouseId, second));
        Assert.Equal(2, await CountAsync("InventoryMovements", documentId));
    }

    [Fact]
    public async Task Legacy_damage_migration_supports_the_previous_schema_and_replay_does_not_rewrite_the_operation()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        Assert.StartsWith("AuralyServerSlice_", connection.Database);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var id = Guid.NewGuid();
        try
        {
            await using var command = new SqlCommand("""
                ALTER TABLE dbo.InventoryOperations DROP CONSTRAINT CK_InventoryOperations_Destination;
                ALTER TABLE dbo.InventoryOperations DROP COLUMN DamageDisposition;
                INSERT dbo.InventoryOperations(InventoryOperationId,BusinessId,DocumentType,WarehouseId,OccurredAt,
                  ReasonCode,ReasonDescription,Status,CreatedAt)
                VALUES(@Id,@Business,N'Damage',@Warehouse,SYSDATETIMEOFFSET(),N'DAMAGE',N'Avería anterior',N'Draft',SYSDATETIMEOFFSET());
                """, connection, transaction);
            command.Parameters.AddWithValue("@Id", id);
            command.Parameters.AddWithValue("@Business", fixture.BusinessId);
            command.Parameters.AddWithValue("@Warehouse", fixture.WarehouseId);
            await command.ExecuteNonQueryAsync();
            await fixture.ApplyMigrationAsync("20260903_BackfillLegacyDamageWarehouses.sql", connection, transaction);
            command.CommandText = """
                SELECT COUNT(*) FROM dbo.InventoryOperations operation
                JOIN dbo.Warehouses warehouse ON warehouse.WarehouseId=operation.DestinationWarehouseId
                  AND warehouse.BusinessId=operation.BusinessId AND warehouse.Code=N'AVE'
                WHERE operation.InventoryOperationId=@Id;
                """;
            Assert.Equal(1, (int)(await command.ExecuteScalarAsync())!);
            command.CommandText = "SELECT RowVersion FROM dbo.InventoryOperations WHERE InventoryOperationId=@Id";
            var version = (byte[])(await command.ExecuteScalarAsync())!;
            await fixture.ApplyMigrationAsync("20260903_BackfillLegacyDamageWarehouses.sql", connection, transaction);
            Assert.Equal(version, (byte[])(await command.ExecuteScalarAsync())!);
        }
        finally
        {
            if (transaction.Connection is not null) await transaction.RollbackAsync();
        }
    }

    [Fact]
    public async Task Damage_after_negative_sellable_stock_does_not_zero_the_cost_of_a_later_count()
    {
        var product = Guid.NewGuid();
        await SeedAsync(product, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var ordersWarehouse = await SystemWarehouseIdAsync("PED");
        var damageWarehouse = await SystemWarehouseIdAsync("AVE");
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var seed = new SqlCommand("""
                UPDATE dbo.InventoryBalances
                SET QuantityOnHand=CASE WHEN WarehouseId=@SaleWarehouse THEN -4.95 ELSE 8 END,
                    AverageUnitCost=5,
                    InventoryValue=CASE WHEN WarehouseId=@SaleWarehouse THEN -24.75 ELSE 40 END,
                    OriginContextId=NULL,OriginSnapshotSequence=NULL
                WHERE BusinessId=@BusinessId AND ProductId=@ProductId
                  AND WarehouseId IN(@SaleWarehouse,@OrdersWarehouse);
                """, connection);
            seed.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            seed.Parameters.AddWithValue("@ProductId", product);
            seed.Parameters.AddWithValue("@SaleWarehouse", fixture.WarehouseId);
            seed.Parameters.AddWithValue("@OrdersWarehouse", ordersWarehouse);
            Assert.Equal(2, await seed.ExecuteNonQueryAsync());
        }

        using var client = fixture.CreateAdminClient(InventoryPermissionCodes.Damage,
            InventoryPermissionCodes.Count, InventoryPermissionCodes.Read);
        var damageId = Guid.NewGuid();
        await SendAsync(client, "/api/commerce/v1/inventory-damages/confirm",
            new ConfirmInventoryDamageRequest(damageId, fixture.BusinessId,
                fixture.WarehouseId, DateTimeOffset.UtcNow, "DAMAGE", fixture.BusinessId,
                "Avería con saldo negativo", [new(1, product, 5.5m)]),
            $"damage-negative-{damageId:N}");
        Assert.Equal((-10.45m, 5m, -52.25m),
            await BalanceAsync(fixture.WarehouseId, product));
        Assert.Equal((8m, 5m, 40m), await BalanceAsync(ordersWarehouse, product));
        Assert.Equal((5.5m, 0m, 0m), await BalanceAsync(damageWarehouse, product));

        var countId = Guid.NewGuid();
        using (var start = await client.PostAsJsonAsync("/api/commerce/v1/stock-counts/start",
            new StartStockCountRequest(countId, fixture.BusinessId,
                fixture.WarehouseId, DateTimeOffset.UtcNow, "PHYSICAL_COUNT",
                "Conteo después de avería", [new StartStockCountLineRequest(product, 20.5m)], CostCenterId: fixture.BusinessId)))
            Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        using (var request = CreateMessage(
            $"/api/commerce/v1/stock-counts/{countId:D}/confirm",
            new ConfirmStockCountRequest(fixture.BusinessId,
                [new(1, product, 20.5m)]), $"count-after-damage-{countId:N}"))
        using (var response = await client.SendAsync(request))
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        Assert.Equal((20.5m, 5m, 102.5m),
            await BalanceAsync(fixture.WarehouseId, product));
        Assert.Equal((8m, 5m, 40m), await BalanceAsync(ordersWarehouse, product));
        Assert.Equal((5.5m, 0m, 0m), await BalanceAsync(damageWarehouse, product));
    }

    [Fact]
    public async Task Conversion_loss_reduces_inventory_value_and_posts_to_the_configured_account()
    {
        var source = Guid.NewGuid();
        var output = Guid.NewGuid();
        await SeedAsync(source, output, Guid.NewGuid(), Guid.NewGuid());
        await ExecuteAsync(
            "UPDATE dbo.Products SET ConversionMaximumLossPercent=5 WHERE ProductId=@Id",
            source);
        using var client = fixture.CreateAdminClient(
            InventoryPermissionCodes.Adjust, InventoryPermissionCodes.Convert,
            InventoryPermissionCodes.Read, InventoryPermissionCodes.ReadCosts,
            InventoryPermissionCodes.ManageReasons);
        // Reason configuration uses the shared tenant catalog, including the
        // null/default case. Invalid selections remain validation errors and
        // must never be accepted as an unscoped center reference.
        using (var invalidReason = await client.PostAsJsonAsync(
            "/api/commerce/v1/inventory/reasons", new SaveInventoryReasonRequest(
                InventoryDocumentTypes.Conversion, "Merma con categoría inexistente", true, 900,
                "InvalidCategory", true)))
            Assert.Equal(HttpStatusCode.BadRequest, invalidReason.StatusCode);
        using var reasonResponse = await client.PostAsJsonAsync(
            "/api/commerce/v1/inventory/reasons",
            new SaveInventoryReasonRequest(
                InventoryDocumentTypes.Conversion, "Merma configurable de prueba", true, 900,
                "OtherExpense", true));
        reasonResponse.EnsureSuccessStatusCode();
        var configurableReason = await reasonResponse.Content.ReadFromJsonAsync<InventoryReasonItem>()
            ?? throw new InvalidOperationException("The configurable conversion reason is missing.");
        await ConfirmAdjustmentAsync(client, new(Guid.NewGuid(), fixture.BusinessId,
            fixture.WarehouseId, DateTimeOffset.UtcNow, "INITIAL_BALANCE", fixture.BusinessId,
            "Base para probar merma", [new(1, source, 10m, 5m)]));

        var conversionId = Guid.NewGuid();
        await SendAsync<ConfirmProductConversionRequest>(client,
            "/api/commerce/v1/product-conversions/confirm",
            new(conversionId, fixture.BusinessId, fixture.WarehouseId, DateTimeOffset.UtcNow,
                "SPLIT", configurableReason.Code, fixture.BusinessId, "Merma física verificada",
                [new(1, "INPUT", source, 10m, null), new(2, "OUTPUT", output, 9.5m, null)]),
            $"conversion-loss-{conversionId:N}");

        Assert.Equal((0m, 5m, 0m), await BalanceAsync(fixture.WarehouseId, source));
        Assert.Equal((9.5m, 5m, 47.5m), await BalanceAsync(fixture.WarehouseId, output));
        Assert.Equal(-2.5m, await ScalarAsync<decimal>(
            "SELECT TotalValueChange FROM dbo.InventoryOperations WHERE InventoryOperationId=@Id", conversionId));
        Assert.Equal("Posted", await ScalarAsync<string>(
            "SELECT Status FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id AND SourceDocumentType=N'ProductConversion'", conversionId));
        Assert.Equal(2.5m, await ScalarAsync<decimal>(
            "SELECT SUM(line.Debit-line.Credit) FROM dbo.AccountingEntries entry INNER JOIN dbo.AccountingEntryLines line ON line.EntryId=entry.EntryId INNER JOIN dbo.AccountingAccounts account ON account.AccountId=line.AccountId WHERE entry.SourceDocumentId=@Id AND account.Code=N'539595'", conversionId));
        Assert.Equal(-2.5m, await ScalarAsync<decimal>(
            "SELECT SUM(line.Debit-line.Credit) FROM dbo.AccountingEntries entry INNER JOIN dbo.AccountingEntryLines line ON line.EntryId=entry.EntryId INNER JOIN dbo.AccountingAccounts account ON account.AccountId=line.AccountId WHERE entry.SourceDocumentId=@Id AND account.Code=N'143505'", conversionId));
    }

    [Fact]
    public async Task Inventory_endpoints_enforce_permission_and_conversion_rejects_insufficient_stock()
    {
        var source = Guid.NewGuid(); var output = Guid.NewGuid(); var destination = Guid.NewGuid();
        await SeedAsync(source, output, Guid.NewGuid(), destination);
        var request = new ConfirmInventoryAdjustmentRequest(Guid.NewGuid(), fixture.BusinessId,
            fixture.WarehouseId, DateTimeOffset.UtcNow, "INITIAL_BALANCE", fixture.BusinessId, null,
            [new(1, source, 1m, 2m)]);
        using (var deniedClient = fixture.CreateAdminClient())
        using (var deniedMessage = CreateMessage("/api/commerce/v1/inventory-adjustments/confirm", request, Guid.NewGuid().ToString("N")))
        using (var denied = await deniedClient.SendAsync(deniedMessage))
        {
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            using var deniedDetail = await deniedClient.GetAsync($"/api/commerce/v1/inventory/operations/{request.DocumentId:D}");
            Assert.Equal(HttpStatusCode.Forbidden, deniedDetail.StatusCode);
        }

        using var client = fixture.CreateAdminClient(InventoryPermissionCodes.Adjust, InventoryPermissionCodes.Convert);
        await ConfirmAdjustmentAsync(client, request);
        var before = await BalanceAsync(fixture.WarehouseId, source);
        var conversionId = Guid.NewGuid();
        var conversion = new ConfirmProductConversionRequest(
            conversionId, fixture.BusinessId, fixture.WarehouseId, DateTimeOffset.UtcNow,
            "SPLIT", "PRESENTATION_CHANGE", fixture.BusinessId, null,
            [new(1,"INPUT",source,99m,null),new(2,"OUTPUT",output,99m,null)]);
        using (var message = CreateMessage("/api/commerce/v1/product-conversions/confirm", conversion, $"negative-{conversionId:N}"))
        using (var response = await client.SendAsync(message))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(before, await BalanceAsync(fixture.WarehouseId, source));
        Assert.Equal((0m, 0m, 0m), await BalanceAsync(fixture.WarehouseId, output));
        Assert.Equal(0, await CountAsync("InventoryMovements", conversionId));
        Assert.Equal(0, await CountAsync("ServerOutboxMessages", conversionId));
    }

    [Fact]
    public async Task Every_adjustment_uses_the_canonical_average_cost_across_zero_and_negative_stock()
    {
        var product = Guid.NewGuid();
        await SeedAsync(product, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using var client = fixture.CreateAdminClient(InventoryPermissionCodes.Adjust);

        await ConfirmAdjustmentAsync(client, new(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId, DateTimeOffset.UtcNow,
            "INITIAL_BALANCE", fixture.BusinessId, "Costo inicial",
            [new(1, product, 10m, 5m)]));
        Assert.Equal((10m, 5m, 50m), await BalanceAsync(fixture.WarehouseId, product));

        await ConfirmAdjustmentAsync(client, new(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId, DateTimeOffset.UtcNow,
            "INITIAL_BALANCE", fixture.BusinessId, "Agota existencia",
            [new(1, product, -10m, null)]));
        Assert.Equal((0m, 5m, 0m), await BalanceAsync(fixture.WarehouseId, product));

        await ConfirmAdjustmentAsync(client, new(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId, DateTimeOffset.UtcNow,
            "INITIAL_BALANCE", fixture.BusinessId, "Cruza a negativo",
            [new(1, product, -2m, null)]));
        Assert.Equal((-2m, 5m, -10m), await BalanceAsync(fixture.WarehouseId, product));

        await ConfirmAdjustmentAsync(client, new(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId, DateTimeOffset.UtcNow,
            "INITIAL_BALANCE", fixture.BusinessId, "Entrada parcial en negativo",
            [new(1, product, 1m, 7m)]));
        Assert.Equal((-1m, 5m, -5m), await BalanceAsync(fixture.WarehouseId, product));

        await ConfirmAdjustmentAsync(client, new(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId, DateTimeOffset.UtcNow,
            "INITIAL_BALANCE", fixture.BusinessId, "Entrada cruza a positivo",
            [new(1, product, 2m, 9m)]));
        Assert.Equal((1m, 9m, 9m), await BalanceAsync(fixture.WarehouseId, product));
    }

    [Fact]
    public async Task Active_non_sales_warehouses_are_available_to_inventory_and_system_warehouses_are_never_selectable()
    {
        var product = Guid.NewGuid();
        await SeedAsync(product, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var previousAverage = await ScalarAsync<decimal>(
            """
            SELECT COALESCE(
              NULLIF((SELECT MAX(balance.AverageUnitCost)
                      FROM dbo.InventoryBalances balance
                      JOIN dbo.Businesses business ON business.BusinessId=balance.BusinessId
                      JOIN dbo.Businesses ownerBusiness ON ownerBusiness.BusinessId=@BusinessId
                      WHERE balance.ProductId=@Id AND business.TenantId=ownerBusiness.TenantId
                        AND balance.AverageUnitCost>0
                        AND (balance.BusinessId=@BusinessId OR
                          (ownerBusiness.SharesProductPrices=1 AND business.SharesProductPrices=1))
                        AND business.IsActive=1),0),
              (SELECT CostBasisAmount FROM dbo.ProductPrices
               WHERE BusinessId=@BusinessId AND ProductId=@Id AND IsActive=1),0)
            """,
            fixture.ProductId, businessId: fixture.BusinessId);
        using var client = fixture.CreateAdminClient(
            InventoryPermissionCodes.Read,
            InventoryPermissionCodes.Adjust,
            InventoryPermissionCodes.DispatchTransfer,
            InventoryPermissionCodes.ManageWarehouses,
            InventoryPermissionCodes.ManagePhysicalCounts,
            InventoryPermissionCodes.CapturePhysicalCounts,
            PurchasingPermissionCodes.ReadGoodsReceipts);

        using var create = await client.PostAsJsonAsync(
            "/api/commerce/v1/inventory/warehouse-masters",
            new SaveWarehouseRequest("Bodega Tina", false, "WeightedAverageCost", false, true));
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = Assert.IsType<WarehouseMasterItem>(
            await create.Content.ReadFromJsonAsync<WarehouseMasterItem>());
        Assert.False(created.UseForSales);
        Assert.True(created.UseForGoodsReceipts);
        Assert.True(created.IsInventoryVisible);
        Assert.Equal(0, await ScalarAsync<int>(
            """
            SELECT COUNT(*)
            FROM dbo.Warehouses warehouse
            INNER JOIN dbo.Businesses businessValue ON businessValue.BusinessId=warehouse.BusinessId
            INNER JOIN dbo.Products product ON product.TenantId=businessValue.TenantId
            LEFT JOIN dbo.InventoryBalances balance
              ON balance.BusinessId=warehouse.BusinessId
             AND balance.WarehouseId=warehouse.WarehouseId
             AND balance.ProductId=product.ProductId
            WHERE warehouse.WarehouseId=@Id
              AND (balance.ProductId IS NULL OR balance.QuantityOnHand<>0
                   OR balance.AverageUnitCost<0 OR balance.InventoryValue<>0)
            """, created.WarehouseId));
        Assert.Equal(previousAverage, await ScalarAsync<decimal>(
            "SELECT AverageUnitCost FROM dbo.InventoryBalances WHERE WarehouseId=@Id AND ProductId=@ProductId",
            created.WarehouseId, fixture.ProductId));

        var options = Assert.IsAssignableFrom<IReadOnlyList<InventoryWarehouseOption>>(
            await client.GetFromJsonAsync<List<InventoryWarehouseOption>>(
                "/api/commerce/v1/inventory/warehouses"));
        Assert.Contains(options, option => option.WarehouseId == created.WarehouseId);
        Assert.DoesNotContain(options, option => option.Code is "AVE" or "PED" or "TRA");
        var receiptOptions = Assert.IsType<GoodsReceiptWorkspaceOptions>(
            await client.GetFromJsonAsync<GoodsReceiptWorkspaceOptions>(
                "/api/commerce/v1/goods-receipts/options"));
        Assert.Contains(receiptOptions.Warehouses,
            option => option.WarehouseId == created.WarehouseId);
        Assert.DoesNotContain(receiptOptions.Warehouses,
            option => option.Code is "AVE" or "PED" or "TRA");

        await ConfirmAdjustmentAsync(client, new(
            Guid.NewGuid(), fixture.BusinessId, created.WarehouseId, DateTimeOffset.UtcNow,
            "INITIAL_BALANCE", fixture.BusinessId, null, [new(1, product, 2m, 3m)]));
        Assert.Equal((2m,3m,6m), await BalanceAsync(created.WarehouseId, product));

        var systemWarehouseId = await SystemWarehouseIdAsync("AVE");
        var rejectedAdjustment = new ConfirmInventoryAdjustmentRequest(
            Guid.NewGuid(), fixture.BusinessId, systemWarehouseId, DateTimeOffset.UtcNow,
            "INITIAL_BALANCE", fixture.BusinessId, null, [new(1, product, 1m, 1m)]);
        using (var request = CreateMessage(
                   "/api/commerce/v1/inventory-adjustments/confirm", rejectedAdjustment,
                   $"system-warehouse-{Guid.NewGuid():N}"))
        using (var response = await client.SendAsync(request))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        using var count = await client.PostAsJsonAsync(
            "/api/commerce/v1/inventory/physical-counts",
            new CreateInventoryPhysicalCountRequest(Guid.NewGuid(), fixture.BusinessId,
                systemWarehouseId, "Partial", "PHYSICAL_COUNT", null,
                "Conteo inválido de sistema", [product]));
        Assert.Equal(HttpStatusCode.BadRequest, count.StatusCode);
    }

    private async Task SeedAsync(Guid first, Guid second, Guid third, Guid destination)
    {
        const string sql = """
            IF NOT EXISTS(SELECT 1 FROM dbo.Warehouses WHERE BusinessId=@BusinessId AND Code=N'TRA')
              INSERT dbo.Warehouses(WarehouseId,BusinessId,Code,Name,AllowNegativeStockSales,IsSystem,UseForSales,UseForGoodsReceipts,IsInventoryVisible,IsActive,CreatedAt)
              VALUES(NEWID(),@BusinessId,N'TRA',N'Mercancía en tránsito',0,1,0,0,0,1,SYSDATETIMEOFFSET());
            IF NOT EXISTS(SELECT 1 FROM dbo.Warehouses WHERE BusinessId=@BusinessId AND Code=N'PED')
              INSERT dbo.Warehouses(WarehouseId,BusinessId,Code,Name,AllowNegativeStockSales,IsSystem,UseForSales,UseForGoodsReceipts,IsInventoryVisible,IsActive,CreatedAt)
              VALUES(NEWID(),@BusinessId,N'PED',N'Bodega de pedidos',0,1,0,0,0,1,SYSDATETIMEOFFSET());
            IF NOT EXISTS(SELECT 1 FROM dbo.Warehouses WHERE BusinessId=@BusinessId AND Code=N'AVE')
              INSERT dbo.Warehouses(WarehouseId,BusinessId,Code,Name,AllowNegativeStockSales,IsSystem,UseForSales,UseForGoodsReceipts,IsInventoryVisible,IsActive,CreatedAt)
              VALUES(NEWID(),@BusinessId,N'AVE',N'Bodega de averías',0,1,0,0,0,1,SYSDATETIMEOFFSET());
            INSERT dbo.Warehouses(WarehouseId,BusinessId,Code,Name,AllowNegativeStockSales,IsActive,CreatedAt)
            VALUES(@Destination,@BusinessId,@WarehouseCode,N'Bodega destino',0,1,SYSDATETIMEOFFSET());
            INSERT dbo.TaxProfiles(
                TaxProfileId,TenantId,Code,Name,Rate,IsActive,CreatedAt)
            VALUES(@TaxProfileId,@TenantId,@TaxCode,N'IVA de prueba',19,1,SYSDATETIMEOFFSET());
            INSERT dbo.Products(ProductId,TenantId,ProductCode,Reference,BaseUnitCode,TaxProfileId,Source,Sku,Name,Currency,ManageStock,ConversionMaximumLossPercent,IsActive,CreatedAt)
            VALUES(@First,@TenantId,@FirstSku,@FirstReference,N'EA',@TaxProfileId,0,@FirstSku,N'Insumo',N'COP',1,0,1,SYSUTCDATETIME()),
                  (@Second,@TenantId,NULL,NULL,N'EA',@TaxProfileId,0,@SecondSku,N'Salida uno',N'COP',1,NULL,1,SYSUTCDATETIME()),
                  (@Third,@TenantId,NULL,NULL,N'EA',@TaxProfileId,0,@ThirdSku,N'Salida dos',N'COP',1,NULL,1,SYSUTCDATETIME());
            INSERT dbo.InventoryBalances(BusinessId,WarehouseId,ProductId,QuantityOnHand,AverageUnitCost,InventoryValue,LastProcessingSequence,UpdatedAt)
            SELECT @BusinessId,warehouse.WarehouseId,product.ProductId,0,0,0,
                   COALESCE((SELECT LastCompletedSequence FROM dbo.BusinessProcessingCursors WHERE BusinessId=@BusinessId),0),SYSDATETIMEOFFSET()
            FROM dbo.Products product
            INNER JOIN dbo.Warehouses warehouse ON warehouse.BusinessId=@BusinessId
            WHERE product.TenantId=@TenantId AND product.ProductId IN(@First,@Second,@Third)
              AND NOT EXISTS(SELECT 1 FROM dbo.InventoryBalances balance WHERE balance.BusinessId=@BusinessId AND balance.WarehouseId=warehouse.WarehouseId AND balance.ProductId=product.ProductId);
            INSERT dbo.ProductLinks(ProductLinkId,TenantId,ChildProductId,ParentProductId,InventoryFactor,PriceFactor,ConversionFactor,SharesInventory,SharesPrice,AllowsConversion,IsActive,CreatedAt)
            VALUES(NEWID(),@TenantId,@Second,@First,NULL,NULL,1,0,0,1,1,SYSUTCDATETIME()),
                  (NEWID(),@TenantId,@Third,@First,NULL,NULL,2,0,0,1,1,SYSUTCDATETIME());
            INSERT dbo.ProductBarcodes(ProductBarcodeId,TenantId,ProductId,Barcode,IsPrimary,IsActive,CreatedAt)
            VALUES(NEWID(),@TenantId,@First,@FirstBarcode,1,1,SYSUTCDATETIME());
            IF NOT EXISTS(
                SELECT 1 FROM dbo.DocumentSeries
                WHERE BusinessId=@BusinessId AND DocumentType=N'StockCount'
                  AND Prefix=N'CTI' AND SeriesCode=@Series)
            BEGIN
                INSERT dbo.DocumentSeries(DocumentSeriesId,BusinessId,DeviceId,DocumentType,Prefix,SeriesCode,Padding,RangeStart,RangeEnd,IsOfflineCapable,IsActive,CreatedAt)
                VALUES(NEWID(),@BusinessId,NULL,N'StockCount',N'CTI',@Series,8,1,99999999,0,1,SYSDATETIMEOFFSET()),
                      (NEWID(),@BusinessId,NULL,N'InventoryAdjustment',N'AJI',@Series,8,1,99999999,0,1,SYSDATETIMEOFFSET()),
                      (NEWID(),@BusinessId,NULL,N'WarehouseTransfer',N'TRB',@Series,8,1,99999999,0,1,SYSDATETIMEOFFSET()),
                      (NEWID(),@BusinessId,NULL,N'ProductConversion',N'CNV',@Series,8,1,99999999,0,1,SYSDATETIMEOFFSET());
                IF NOT EXISTS(SELECT 1 FROM dbo.DocumentSeries WHERE BusinessId=@BusinessId AND DocumentType=N'Damage' AND IsActive=1)
                  INSERT dbo.DocumentSeries(DocumentSeriesId,BusinessId,DeviceId,DocumentType,Prefix,SeriesCode,Padding,RangeStart,RangeEnd,IsOfflineCapable,IsActive,CreatedAt)
                  VALUES(NEWID(),@BusinessId,NULL,N'Damage',N'AVE',@Series,8,1,99999999,0,1,SYSDATETIMEOFFSET());
            END;
            """;
        await using var connection = new SqlConnection(fixture.ConnectionString); await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@Destination",destination); command.Parameters.AddWithValue("@TenantId",fixture.TenantId); command.Parameters.AddWithValue("@BusinessId",fixture.BusinessId); command.Parameters.AddWithValue("@TaxProfileId",Guid.NewGuid()); command.Parameters.AddWithValue("@TaxCode",$"IVA-{first:N}"[..32]);
        command.Parameters.AddWithValue("@WarehouseCode",$"W-{destination:N}"[..18]); command.Parameters.AddWithValue("@First",first); command.Parameters.AddWithValue("@Second",second); command.Parameters.AddWithValue("@Third",third);
        command.Parameters.AddWithValue("@FirstSku",$"I-{first:N}"); command.Parameters.AddWithValue("@FirstReference",$"REF-{first:N}"); command.Parameters.AddWithValue("@FirstBarcode",$"BAR-{first:N}"); command.Parameters.AddWithValue("@SecondSku",$"O-{second:N}"); command.Parameters.AddWithValue("@ThirdSku",$"O-{third:N}"); command.Parameters.AddWithValue("@Series","00");
        await command.ExecuteNonQueryAsync();
    }

    private async Task SeedAdditionalInventoryProductAsync(Guid productId)
    {
        const string sql = """
            INSERT dbo.Products(ProductId,TenantId,ProductCode,Reference,BaseUnitCode,TaxProfileId,Source,Sku,Name,Currency,ManageStock,IsActive,CreatedAt)
            SELECT @ProductId,@TenantId,@Sku,@Sku,N'EA',MIN(TaxProfileId),0,@Sku,N'Producto agregado después del conteo',N'COP',1,1,SYSUTCDATETIME()
            FROM dbo.TaxProfiles WHERE TenantId=@TenantId;
            INSERT dbo.InventoryBalances(BusinessId,WarehouseId,ProductId,QuantityOnHand,AverageUnitCost,InventoryValue,LastProcessingSequence,UpdatedAt)
            SELECT @BusinessId,warehouse.WarehouseId,@ProductId,0,0,0,
                   COALESCE((SELECT LastCompletedSequence FROM dbo.BusinessProcessingCursors WHERE BusinessId=@BusinessId),0),SYSDATETIMEOFFSET()
            FROM dbo.Warehouses warehouse
            WHERE warehouse.BusinessId=@BusinessId;
            """;
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@ProductId", productId);
        command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        command.Parameters.AddWithValue("@Sku", $"LATE-{productId:N}"[..32]);
        await command.ExecuteNonQueryAsync();
    }

    private async Task ClosePhysicalCountForTestAsync(Guid countId)
    {
        const string sql = """
            UPDATE dbo.InventoryPhysicalCountReconciliations SET Status=N'Superseded'
            WHERE InventoryPhysicalCountId=@CountId AND Status=N'Active';
            UPDATE dbo.InventoryPhysicalCounts SET Status=N'Cancelled',ClosedAt=SYSUTCDATETIME()
            WHERE InventoryPhysicalCountId=@CountId;
            """;
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@CountId", countId);
        await command.ExecuteNonQueryAsync();
    }

    private async Task ConfirmAdjustmentAsync(HttpClient client, ConfirmInventoryAdjustmentRequest request) =>
        _ = await SendAsync<ConfirmInventoryAdjustmentRequest>(client, "/api/commerce/v1/inventory-adjustments/confirm", request, $"adjust-{request.DocumentId:N}");

    private static async Task<InventoryOperationAcceptance> SendAsync<T>(HttpClient client, string url, T request, string key)
    {
        using var message = CreateMessage(url, request, key); using var response = await client.SendAsync(message);
        var responseBody = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Accepted,
            $"Expected Accepted, received {response.StatusCode}: {responseBody}");
        return await response.Content.ReadFromJsonAsync<InventoryOperationAcceptance>() ?? throw new InvalidOperationException("Acceptance missing.");
    }
    private static async Task<InventoryOperationAcceptance> SendWithinBudgetAsync<T>(HttpClient client, string url, T request, string key)
    {
        var stopwatch = Stopwatch.StartNew();
        var acceptance = await SendAsync(client, url, request, key);
        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1),
            $"{url} took {stopwatch.Elapsed.TotalMilliseconds:N0} ms; budget is below 1,000 ms.");
        return acceptance;
    }
    private static HttpRequestMessage CreateMessage<T>(string url,T request,string key){var message=new HttpRequestMessage(HttpMethod.Post,url){Content=JsonContent.Create(request)};message.Headers.Add("Idempotency-Key",key);return message;}
    private async Task<(decimal Quantity,decimal Average,decimal Value)> BalanceAsync(Guid warehouse,Guid product)
    {await using var connection=new SqlConnection(fixture.ConnectionString);await connection.OpenAsync();await using var command=new SqlCommand("SELECT QuantityOnHand,AverageUnitCost,InventoryValue FROM dbo.InventoryBalances WHERE BusinessId=@BusinessId AND WarehouseId=@WarehouseId AND ProductId=@ProductId",connection);command.Parameters.AddWithValue("@BusinessId",fixture.BusinessId);command.Parameters.AddWithValue("@WarehouseId",warehouse);command.Parameters.AddWithValue("@ProductId",product);await using var reader=await command.ExecuteReaderAsync();if(!await reader.ReadAsync())return(0,0,0);return(reader.GetDecimal(0),reader.GetDecimal(1),reader.GetDecimal(2));}
    private async Task<T> ScalarAsync<T>(string sql,Guid id,Guid? productId=null,Guid? businessId=null){await using var connection=new SqlConnection(fixture.ConnectionString);await connection.OpenAsync();await using var command=new SqlCommand(sql,connection);command.Parameters.AddWithValue("@Id",id);if(productId.HasValue)command.Parameters.AddWithValue("@ProductId",productId.Value);if(businessId.HasValue)command.Parameters.AddWithValue("@BusinessId",businessId.Value);return (T)Convert.ChangeType((await command.ExecuteScalarAsync())!,typeof(T));}
    private async Task ExecuteAsync(string sql,Guid id){await using var connection=new SqlConnection(fixture.ConnectionString);await connection.OpenAsync();await using var command=new SqlCommand(sql,connection);command.Parameters.AddWithValue("@Id",id);await command.ExecuteNonQueryAsync();}
    private async Task<Guid> SystemWarehouseIdAsync(string code){await using var connection=new SqlConnection(fixture.ConnectionString);await connection.OpenAsync();await using var command=new SqlCommand("SELECT WarehouseId FROM dbo.Warehouses WHERE BusinessId=@BusinessId AND Code=@Code AND IsSystem=1 AND IsActive=1",connection);command.Parameters.AddWithValue("@BusinessId",fixture.BusinessId);command.Parameters.AddWithValue("@Code",code);return (Guid)(await command.ExecuteScalarAsync() ?? throw new InvalidOperationException($"System warehouse '{code}' is missing."));}
    private async Task<int> CountAsync(string table,Guid id){Assert.Contains(table,new[]{"InventoryMovements","ServerOutboxMessages"});return await ScalarAsync<int>($"SELECT COUNT(*) FROM dbo.[{table}] WHERE DocumentId=@Id",id);}
    private async Task<(decimal Dispatched,decimal Received)> TransferQuantitiesAsync(Guid id,int line)
    {await using var connection=new SqlConnection(fixture.ConnectionString);await connection.OpenAsync();await using var command=new SqlCommand("SELECT DispatchedQuantity,ReceivedQuantity FROM dbo.InventoryOperationLines WHERE InventoryOperationId=@Id AND LineNumber=@Line",connection);command.Parameters.AddWithValue("@Id",id);command.Parameters.AddWithValue("@Line",line);await using var reader=await command.ExecuteReaderAsync();Assert.True(await reader.ReadAsync());return(reader.GetDecimal(0),reader.GetDecimal(1));}
    private Task<string> JobStatusAsync(Guid id)=>ScalarAsync<string>("SELECT Status FROM dbo.DocumentProcessingJobs WHERE DocumentId=@Id",id);
}
