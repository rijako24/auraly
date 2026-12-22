using System.Net;
using System.Net.Http.Json;
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Collections.Concurrent;
using Auraly.Application.DocumentProcessing;
using Auraly.Contracts.DocumentProcessing;
using Auraly.Contracts.Returns;
using Auraly.Contracts.Sales;
using Auraly.Contracts.WorkSessions;
using Auraly.Commerce.Accounting.Contracts;
using Auraly.Fiscal.Core;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Auraly.Application.Returns;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
[Trait("EngineCertification", "Operational")]
public sealed class SalesReturnProcessingTests(ServerSliceFixture fixture)
{
    [Fact]
    public async Task One_and_twenty_return_lines_share_one_inventory_batch_without_multiplying_SQL_trips()
    {
        var database = new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog;
        using var user = fixture.CreateAdminClient(SalesReturnPermissionCodes.Create);
        var sessionId = await fixture.OpenWebWorkSessionAsync();
        var commands = new List<int>();
        var commandShapes = new List<ConcurrentDictionary<string,int>>();
        foreach (var lineCount in new[] { 1, 20 })
        {
            var original = SplitSale(9_513 + lineCount, lineCount);
            var soldQuantity = original.Lines.Sum(line => line.Quantity);
            using (var pos = fixture.CreateClient())
            using (var upload = fixture.CreateUploadMessage(original))
            using (var response = await pos.SendAsync(upload))
                Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            Assert.Equal("Completed", await JobStatusAsync(original.DocumentId));
            var afterSale = await QuantityAsync();
            var request = new ConfirmSalesReturnRequest(Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId,
                original.DocumentId, DateTimeOffset.UtcNow, ReturnEconomicResolutions.Refund,
                SalesReturnRefundMethods.Cash, "Devolución por lote con costo histórico",
                original.Lines.Select(item => new ConfirmSalesReturnLineRequest(item.LineNumber,
                    item.Quantity / 2m, ReturnInventoryDispositions.Sellable)).ToArray(), sessionId, ReasonCode: "Other");
            // Compare warmed execution-access contexts. The ten-second access
            // cache can expire while preparing the next sale; that independent
            // resolution is bounded here instead of changing the flow's gate.
            using(var accessCommands=new InventoryBalanceProcessingTests.CommandCounter(database,
                commandFilter:command=>command.CommandType==System.Data.CommandType.StoredProcedure &&
                    command.CommandText=="dbo.ExecutionAccessResolve"))
            using(var access=await user.GetAsync("/api/v1/execution-context/access"))
            {
                access.EnsureSuccessStatusCode();
                Assert.InRange(accessCommands.Count,0,1);
            }
            var shapes=new ConcurrentDictionary<string,int>(StringComparer.Ordinal);
            commandShapes.Add(shapes);
            using (var counter = new InventoryBalanceProcessingTests.CommandCounter(database,
                beforeExecute:command=>shapes.AddOrUpdate(command.CommandText,1,(_,count)=>count+1)))
            using (var message = Message(request, request.ReturnId.ToString("D")))
            using (var response = await user.SendAsync(message))
            {
                Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
                commands.Add(counter.Count);
            }
            Assert.Equal("Completed", await JobStatusAsync(request.ReturnId));
            Assert.Equal(afterSale + soldQuantity / 2m, await QuantityAsync());
            Assert.Equal(await ScalarAsync<decimal>(
                "SELECT TOP(1) CAST(QuantityAfter*AverageUnitCostAfter AS decimal(19,4)) FROM dbo.InventoryMovements WHERE DocumentId=@Id ORDER BY LineNumber DESC",
                request.ReturnId), await InventoryValueAsync());
            Assert.Equal(lineCount, await CountAsync("InventoryMovements", "DocumentId", request.ReturnId));
            Assert.Equal(lineCount, await ScalarAsync<int>("""
                SELECT COUNT(DISTINCT movement.InventoryMovementId)
                FROM dbo.InventoryMovements movement JOIN inventory.MovementOrigins origin
                  ON origin.InventoryMovementId=movement.InventoryMovementId
                JOIN dbo.InventoryMovements original ON original.InventoryMovementId=origin.ReferencedMovementId
                JOIN dbo.SalesReturns returned ON returned.ReturnId=movement.DocumentId
                  AND returned.OriginalDocumentId=original.DocumentId
                WHERE movement.DocumentId=@Id AND original.MovementType=N'Sale';
                """, request.ReturnId));
            Assert.Equal(5_950m, await ScalarAsync<decimal>(
                "SELECT Amount FROM dbo.SalesReturnSettlements WHERE ReturnId=@Id", request.ReturnId));
            Assert.Equal(1, await CountAsync("SalesReturnSettlements", "ReturnId", request.ReturnId));
            Assert.Equal(1, await ScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.SalesReturnFiscalSnapshots WHERE DocumentId=@Id", request.ReturnId));
            Assert.Equal(lineCount, await ScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.InventoryMovements WHERE DocumentId=@Id AND ValuationMode=N'WeightedAverageReceipt' AND PoolInventoryValueAfter-PoolInventoryValueBefore=ValueChange",
                request.ReturnId));
            var elapsed = await ScalarAsync<long>(
                "SELECT DATEDIFF_BIG(microsecond,StartedAt,CompletedAt) FROM dbo.DocumentProcessingJobs WHERE DocumentId=@Id AND DocumentType=N'SalesReturn'",
                request.ReturnId);
            Console.WriteLine($"Motor de devolución, {lineCount} partidas: {elapsed / 1000m:F1} ms.");
            Assert.InRange(elapsed, 0L, 2_000_000L);
            Assert.Equal(-soldQuantity / 2m, await ScalarAsync<decimal>(
                "SELECT SUM(Quantity) FROM reporting.SalesReportLineFacts WHERE SourceDocumentId=@Id AND SourceDocumentType=N'SalesReturn'",
                request.ReturnId));
            Assert.Equal(-5_950m, await ScalarAsync<decimal>(
                "SELECT SUM(TotalAmount) FROM reporting.SalesReportLineFacts WHERE SourceDocumentId=@Id AND SourceDocumentType=N'SalesReturn'",
                request.ReturnId));
            Assert.Equal(0, await ScalarAsync<int>("""
                SELECT COUNT(*) FROM reporting.SalesReportLineFacts fact
                JOIN dbo.SalesReturnLines line ON line.ReturnId=fact.SourceDocumentId
                  AND line.LineNumber=fact.SourceLineNumber
                WHERE fact.SourceDocumentId=@Id AND fact.SourceDocumentType=N'SalesReturn'
                  AND (fact.OriginalLineNumber<>line.OriginalLineNumber OR fact.ProductId<>line.ProductId
                    OR fact.Quantity<>-line.Quantity OR fact.TotalAmount<>-line.LineTotal
                    OR fact.RecognizedCostAmount<>-ROUND(line.Quantity*line.RecognizedUnitCost,4)
                    OR fact.ReturnDisposition<>line.InventoryDisposition OR fact.ReturnReasonCode<>N'Other');
                """, request.ReturnId));
            using (var counter = new InventoryBalanceProcessingTests.CommandCounter(database,
                commandFilter: command => command.CommandText.Contains("INSERT dbo.InventoryMovements", StringComparison.Ordinal)))
            using (var message = Message(request, request.ReturnId.ToString("D")))
            using (var response = await user.SendAsync(message))
            {
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
                Assert.True((await response.Content.ReadFromJsonAsync<SalesReturnAcceptance>())!.IdempotentReplay);
                Assert.Equal(0, counter.Count);
            }
            Assert.Equal(afterSale + soldQuantity / 2m, await QuantityAsync());
            Assert.Equal(lineCount, await ScalarAsync<int>(
                "SELECT COUNT(*) FROM reporting.SalesReportLineFacts WHERE SourceDocumentId=@Id AND SourceDocumentType=N'SalesReturn'",
                request.ReturnId));
        }
        Console.WriteLine($"Devolución de venta de una/veinte partidas: {commands[0]}/{commands[1]} comandos SQL.");
        var extra=commandShapes[1].Where(shape=>shape.Value>commandShapes[0].GetValueOrDefault(shape.Key))
            .Select(shape=>$"+{shape.Value-commandShapes[0].GetValueOrDefault(shape.Key)}: {shape.Key.Split('\n')[0].Trim()}");
        Assert.True(commands[0] > 0 && commands[1] <= commands[0],
            $"Una partida: {commands[0]} SQL; veinte: {commands[1]} SQL. Consultas adicionales: {string.Join("; ",extra)}");
    }

    [Fact]
    public async Task Invalid_last_inventory_fact_rolls_back_the_entire_return_batch_before_fiscal_and_financial_work()
    {
        var original = SplitSale(9_534, 20);
        using (var pos = fixture.CreateClient())
        using (var upload = fixture.CreateUploadMessage(original))
        using (var response = await pos.SendAsync(upload))
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var beforeQuantity = await QuantityAsync();
        var beforeValue = await InventoryValueAsync();
        var session = await fixture.OpenWebWorkSessionAsync();
        var request = new ConfirmSalesReturnRequest(Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId,
            original.DocumentId, DateTimeOffset.UtcNow, ReturnEconomicResolutions.Refund,
            SalesReturnRefundMethods.Cash, "Rollback de veinte partidas",
            original.Lines.Select(line => new ConfirmSalesReturnLineRequest(line.LineNumber,
                line.Quantity / 2m, ReturnInventoryDispositions.Sellable)).ToArray(), session, ReasonCode: "Other");
        fixture.PauseDocumentProcessing();
        try
        {
            using var user = fixture.CreateAdminClient(SalesReturnPermissionCodes.Create);
            using (var message = Message(request, request.ReturnId.ToString("D")))
            using (var response = await user.SendAsync(message))
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var signal = Assert.Single(fixture.DrainDocumentSignals());
            Assert.Equal(request.ReturnId, signal.DocumentId);
            using var scope = fixture.CreateScope();
            var worker = scope.ServiceProvider.GetRequiredService<DocumentProcessingWorker>();
            var database = new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog;
            using (var fault = new InventoryBalanceProcessingTests.CommandCounter(database,
                commandFilter: command => command.CommandText.Contains("INSERT dbo.InventoryMovements(", StringComparison.Ordinal)
                    && command.Parameters["@DocumentId"].Value is Guid id && id == request.ReturnId,
                beforeExecute: command =>
                {
                    var movements = JsonNode.Parse((string)command.Parameters["@Movements"].Value)!.AsArray();
                    Assert.Equal(20, movements.Count);
                    var last = movements[^1]!;
                    last["PoolInventoryValueAfter"] = last["PoolInventoryValueAfter"]!.GetValue<decimal>() + 1m;
                    command.Parameters["@Movements"].Value = movements.ToJsonString();
                }))
            {
                var error = await Assert.ThrowsAsync<SqlException>(() => worker.ProcessOneAsync(signal));
                Assert.Contains(error.Errors.Cast<SqlError>(), item => item.Number == 547);
                Assert.Equal(1, fault.Count);
            }
            Assert.Equal(beforeQuantity, await QuantityAsync());
            Assert.Equal(beforeValue, await InventoryValueAsync());
            Assert.Equal(0, await ScalarAsync<int>("""
                SELECT (SELECT COUNT(*) FROM dbo.InventoryMovements WHERE DocumentId=@Id)
                  +(SELECT COUNT(*) FROM dbo.SalesReturnFiscalSnapshots WHERE DocumentId=@Id)
                  +(SELECT COUNT(*) FROM dbo.SalesReturnSettlements WHERE ReturnId=@Id)
                  +(SELECT COUNT(*) FROM dbo.AccountingSourceDocuments WHERE SourceDocumentId=@Id)
                  +(SELECT COUNT(*) FROM reporting.SalesReportingJobs WHERE SourceDocumentId=@Id);
                """, request.ReturnId));
            Assert.Equal("Accepted", await ScalarAsync<string>(
                "SELECT Status FROM dbo.SalesReturns WHERE ReturnId=@Id", request.ReturnId));
            Assert.Equal("RetryScheduled", await JobStatusAsync(request.ReturnId));
            var availableAt = await ScalarAsync<DateTimeOffset>(
                "SELECT AvailableAt FROM dbo.DocumentProcessingJobs WHERE DocumentId=@Id", request.ReturnId);
            await ServerSliceFixture.WaitUntilAvailableAsync(availableAt);
            Assert.Equal(DocumentProcessingResult.Processed, await worker.ProcessOneAsync(signal));
            Assert.Equal(DocumentProcessingResult.AlreadyProcessed, await worker.ProcessOneAsync(signal));
            Assert.Equal(beforeQuantity + .5m, await QuantityAsync());
            Assert.Equal(20, await CountAsync("InventoryMovements", "DocumentId", request.ReturnId));
            Assert.Equal(1, await CountAsync("SalesReturnSettlements", "ReturnId", request.ReturnId));
            Assert.Equal(5_950m, await ScalarAsync<decimal>(
                "SELECT Amount FROM dbo.SalesReturnSettlements WHERE ReturnId=@Id", request.ReturnId));
        }
        finally
        {
            fixture.ResumeDocumentProcessing();
            fixture.DrainDocumentSignals();
        }
    }

    private PosSaleUploadRequest SplitSale(long consecutive, int count)
    {
        var source = WithUblSnapshot(fixture.CreateValidRequest(consecutive));
        var line = source.Lines[0];
        return source with
        {
            Lines = Enumerable.Range(1, count).Select(number => line with
            {
                LineNumber = number, Quantity = line.Quantity / count,
                DiscountAmount = line.DiscountAmount / count, UntaxedAmount = line.UntaxedAmount / count,
                TaxAmount = line.TaxAmount / count, LineTotal = line.LineTotal / count
            }).ToArray(),
            UblSnapshot = source.UblSnapshot! with
            {
                Lines = Enumerable.Range(1, count).Select(number =>
                    source.UblSnapshot.Lines[0] with { LineNumber = number }).ToArray()
            }
        };
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task Two_partial_returns_reverse_the_exact_rounded_sale_total(int direction)
    {
        var rounding = .4m * direction;
        var source = fixture.CreateValidRequest(direction > 0 ? 9_511 : 9_512);
        var fiscal = source.FiscalSnapshot!;
        var payable = fiscal.PayableAmount + rounding;
        var cufe = CufeCalculator.Calculate(new CufeInput(
            fiscal.FiscalNumber, fiscal.IssuedAt, fiscal.UntaxedAmount, payable,
            ServerSliceFixture.SupplierTaxId, fiscal.CustomerIdentification,
            new FiscalTechnicalKey(ServerSliceFixture.TechnicalKeyValue,
                ServerSliceFixture.TechnicalKeyVersion), FiscalEnvironment.Test,
            [new FiscalTaxAmount("01", fiscal.TaxAmount)]),
            ServerSliceFixture.QrValidationUrl);
        var original = WithUblSnapshot(source with
        {
            CommercialSnapshot = source.CommercialSnapshot with
            {
                PayableAmount = payable, PayableRoundingAmount = rounding
            },
            FiscalSnapshot = fiscal with
            {
                PayableAmount = payable, PayableRoundingAmount = rounding,
                Cufe = cufe.Cufe, QrPayload = cufe.QrPayload
            },
            Payments = [new PosSalePaymentContract(1, "Cash", payable, null)]
        });
        using (var upload = fixture.CreateUploadMessage(original))
        using (var response = await fixture.CreateClient().SendAsync(upload))
            Assert.True(response.IsSuccessStatusCode,
                await response.Content.ReadAsStringAsync());
        Assert.Equal("Completed", await JobStatusAsync(original.DocumentId));

        using var user = fixture.CreateAdminClient(SalesReturnPermissionCodes.Create,
            SalesReturnPermissionCodes.Read);
        var sessionId = await fixture.OpenWebWorkSessionAsync();
        var refunded = 0m;
        var returnIds = new List<Guid>();
        for (var index = 0; index < 2; index++)
        {
            var request = new ConfirmSalesReturnRequest(
                Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId,
                original.DocumentId, DateTimeOffset.UtcNow,
                ReturnEconomicResolutions.Refund, SalesReturnRefundMethods.Cash,
                "Devolución del importe cobrado con redondeo",
                [new ConfirmSalesReturnLineRequest(1, .5m,
                    ReturnInventoryDispositions.Sellable)],
                sessionId, null, "Other");
            using var message = Message(request, request.ReturnId.ToString("D"));
            var started = Stopwatch.GetTimestamp();
            using var response = await user.SendAsync(message);
            Console.WriteLine($"Devolución aceptada en {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms");
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var accepted = await response.Content.ReadFromJsonAsync<SalesReturnAcceptance>();
            Assert.NotNull(accepted);
            Assert.Equal(5_950m + rounding / 2m, accepted.TotalAmount);
            Assert.Equal("Completed", await JobStatusAsync(request.ReturnId));
            refunded += accepted.TotalAmount;
            returnIds.Add(request.ReturnId);
            var detail = await user.GetFromJsonAsync<SalesReturnDetail>(
                $"/api/commerce/v1/sales-returns/{request.ReturnId:D}?businessId={fixture.BusinessId:D}");
            Assert.NotNull(detail?.Receipt);
            Assert.Equal(accepted.TotalAmount, detail.Receipt.PayableAmount);
            Assert.Equal(rounding / 2m, detail.Receipt.PayableRoundingAmount);
            Assert.Equal(original.DocumentNumber.FullNumber, detail.Receipt.SalesReturnPrintDetails!.OriginalDocumentNumber);
            foreach (var format in new[] { "Receipt", "HalfLetter" })
            {
                using var rendered = await user.PostAsJsonAsync("/api/commerce/v1/pos/drafts/sales/receipts/render",
                    new SalesReceiptsRenderRequest([detail.Receipt], format, AutoPrint: false));
                Assert.True(rendered.IsSuccessStatusCode, await rendered.Content.ReadAsStringAsync());
            }
            Assert.Equal(accepted.TotalAmount, await ScalarAsync<decimal>(
                "SELECT Amount FROM dbo.SalesReturnSettlements WHERE ReturnId=@Id",
                request.ReturnId));
        }
        Assert.Equal(payable, refunded);
        var historyUrl = $"/api/commerce/v1/sales-returns?businessId={fixture.BusinessId:D}&pageSize=1&search={Uri.EscapeDataString(original.DocumentNumber.FullNumber)}";
        var history = await user.GetFromJsonAsync<SalesReturnPage>(historyUrl + "&page=1");
        Assert.NotNull(history);
        Assert.Equal(2, history.TotalCount);
        Assert.Single(history.Items);
        var secondPage = await user.GetFromJsonAsync<SalesReturnPage>(historyUrl + "&page=2");
        Assert.Single(secondPage!.Items);
        Assert.NotEqual(history.Items[0].ReturnId, secondPage.Items[0].ReturnId);
        var emptyPage = await user.GetFromJsonAsync<SalesReturnPage>(historyUrl + "&page=99");
        Assert.Empty(emptyPage!.Items);
        Assert.Equal(2, emptyPage.TotalCount);
        var otherCustomer = await user.GetFromJsonAsync<SalesReturnPage>(historyUrl + $"&page=1&customerId={Guid.NewGuid():D}");
        Assert.Equal(0, otherCustomer!.TotalCount);
        using var otherBusiness = await user.GetAsync($"/api/commerce/v1/sales-returns/{returnIds[0]:D}?businessId={Guid.NewGuid():D}");
        Assert.Equal(HttpStatusCode.Forbidden, otherBusiness.StatusCode);
        using var creatorOnly = fixture.CreateAdminClient(SalesReturnPermissionCodes.Create);
        using var forbidden = await creatorOnly.GetAsync(historyUrl + "&page=1");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(2, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.SalesReturns WHERE OriginalDocumentId=@Id", original.DocumentId));
        Assert.Equal(payable, await ScalarAsync<decimal>("SELECT SUM(Amount) FROM dbo.SalesReturnSettlements WHERE OriginalDocumentId=@Id", original.DocumentId));
        using var read = await user.GetAsync(
            $"/api/commerce/v1/sales-returns/sales/{original.DocumentId:D}?businessId={fixture.BusinessId:D}");
        read.EnsureSuccessStatusCode();
        var sale = await read.Content.ReadFromJsonAsync<ReturnableSale>();
        Assert.NotNull(sale);
        Assert.Equal(0m, sale.UnroundedOutstanding);
        Assert.Equal(0m, sale.RemainingRounding);
        if (direction > 0) await MeasureHistoryAsync(returnIds[0], original.DocumentId, original.DocumentNumber.FullNumber);
    }

    private async Task MeasureHistoryAsync(Guid seedReturnId, Guid originalId, string originalNumber)
    {
        // Query-only fixture in the disposable database, with no operational jobs or settlement effects.
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var seed = new SqlCommand("""
            WITH Numbers AS (SELECT 1 n UNION ALL SELECT n+1 FROM Numbers WHERE n<998)
            INSERT dbo.SalesReturns(ReturnId,BusinessId,WarehouseId,OriginalDocumentId,DocumentSeriesId,
              DocumentNumber,DocumentPrefix,DocumentSeriesCode,DocumentConsecutive,IdempotencyKey,PayloadHash,
              ReturnedAt,EconomicResolution,RefundMethodCode,CorrectionCode,ReasonCode,ReasonDescription,
              CustomerId,CustomerIdentification,UntaxedAmount,TaxAmount,TotalAmount,Status,FiscalStatus,CreatedByUserId,AcceptedAt)
            SELECT NEWID(),r.BusinessId,r.WarehouseId,r.OriginalDocumentId,r.DocumentSeriesId,
              CONCAT(N'PERF-',n),N'PERF',r.DocumentSeriesCode,n,CONCAT(N'PERF-',@Id,N'-',n),r.PayloadHash,
              r.ReturnedAt,r.EconomicResolution,r.RefundMethodCode,r.CorrectionCode,r.ReasonCode,r.ReasonDescription,
              r.CustomerId,r.CustomerIdentification,r.UntaxedAmount,r.TaxAmount,r.TotalAmount,r.Status,r.FiscalStatus,r.CreatedByUserId,r.AcceptedAt
            FROM Numbers CROSS JOIN dbo.SalesReturns r WHERE r.ReturnId=@Id OPTION(MAXRECURSION 1000);
            """, connection);
        seed.Parameters.AddWithValue("@Id", seedReturnId);
        await seed.ExecuteNonQueryAsync();
        try
        {
            using var scope = fixture.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<SalesReturnQueryService>();
            var actor = new SalesReturnUserIdentity(fixture.UserId, fixture.TenantId, fixture.BusinessId,
                new HashSet<string> { SalesReturnPermissionCodes.Read });
            var query = new SalesReturnQuery(1,25,originalNumber,null,null,null);
            await service.ListReturnsAsync(actor,query); // Warm up JIT and the query plan outside the measurement.
            var database = new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog;
            using var historyActivity = new Activity("sales-return-history").SetIdFormat(ActivityIdFormat.W3C)
                .SetParentId(ActivityTraceId.CreateRandom(),ActivitySpanId.CreateRandom(),ActivityTraceFlags.Recorded).Start();
            using (var counter = new InventoryBalanceProcessingTests.CommandCounter(database,historyActivity.TraceId))
            {
                // Reproduce an unrelated request to the same database. The
                // query budget belongs to this operation, not that request.
                using(var unrelated = new Activity("unrelated-database-request").SetIdFormat(ActivityIdFormat.W3C)
                    .SetParentId(ActivityTraceId.CreateRandom(),ActivitySpanId.CreateRandom(),ActivityTraceFlags.Recorded).Start())
                await using(var noise = new SqlCommand("SELECT 1",connection))
                    await noise.ExecuteScalarAsync();
                var started = Stopwatch.GetTimestamp();
                var page = await service.ListReturnsAsync(actor,query);
                var elapsed = Stopwatch.GetElapsedTime(started);
                Assert.Equal(1000,page.TotalCount);
                Assert.Equal(25,page.Items.Count);
                Assert.Equal(1,counter.Count);
                Console.WriteLine($"Historial 1000 devoluciones / página 25: {elapsed.TotalMilliseconds:F1} ms, {counter.Count} comando SQL.");
                Assert.True(elapsed < TimeSpan.FromSeconds(2), $"Historial: {elapsed.TotalMilliseconds:F1} ms");
            }
            using (var counter = new InventoryBalanceProcessingTests.CommandCounter(database,historyActivity.TraceId))
            {
                Assert.NotNull((await service.GetReturnAsync(actor,seedReturnId))?.Receipt);
                Assert.Equal(2,counter.Count);
            }
        }
        finally
        {
            await using var cleanup = new SqlCommand("DELETE dbo.SalesReturns WHERE OriginalDocumentId=@Id AND DocumentPrefix=N'PERF'",connection);
            cleanup.Parameters.AddWithValue("@Id",originalId);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Enrolled_pos_rejects_a_refund_without_the_active_work_session()
    {
        var request = new ConfirmSalesReturnRequest(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId, Guid.NewGuid(),
            DateTimeOffset.UtcNow, ReturnEconomicResolutions.Refund,
            SalesReturnRefundMethods.Cash, "Devolución sin sesión",
            [new ConfirmSalesReturnLineRequest(
                1, 1m, ReturnInventoryDispositions.Sellable)],
            WorkSessionId: null, ReasonCode: "Other");
        using var client = fixture.CreateClient();
        using var message = new HttpRequestMessage(
            HttpMethod.Post, "/api/pos/v1/sales-returns/confirm")
        {
            Content = JsonContent.Create(request)
        };
        message.Headers.Add("X-Auraly-Device-Id", fixture.DeviceId.ToString("D"));
        message.Headers.Add("X-Auraly-Device-Secret", ServerSliceFixture.DeviceSecret);
        message.Headers.Add("X-Auraly-User-Id", fixture.UserId.ToString("D"));
        message.Headers.Add("Idempotency-Key", request.ReturnId.ToString("D"));

        using var response = await client.SendAsync(message);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("no identificó el usuario o el negocio",
            await response.Content.ReadAsStringAsync(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Return_session_cannot_cross_between_a_prepared_device_and_web()
    {
        var original = WithUblSnapshot(fixture.CreateValidRequest(9_510));
        using (var pos = fixture.CreateClient())
        using (var upload = fixture.CreateUploadMessage(original))
        using (var response = await pos.SendAsync(upload))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Completed", await JobStatusAsync(original.DocumentId));

        var request = new ConfirmSalesReturnRequest(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId,
            original.DocumentId, DateTimeOffset.UtcNow,
            ReturnEconomicResolutions.Refund, SalesReturnRefundMethods.Cash,
            "Validar la sesión del equipo",
            [new ConfirmSalesReturnLineRequest(1, .1m, ReturnInventoryDispositions.Sellable)],
            fixture.WorkSessionId, null, "Other");
        using (var wrongDevice = fixture.CreateClient())
        using (var message = new HttpRequestMessage(HttpMethod.Post,
                   "/api/pos/v1/sales-returns/confirm") { Content = JsonContent.Create(request) })
        {
            message.Headers.Add("X-Auraly-Device-Id", fixture.DeniedDeviceId.ToString("D"));
            message.Headers.Add("X-Auraly-Device-Secret", ServerSliceFixture.DeniedDeviceSecret);
            message.Headers.Add("X-Auraly-User-Id", fixture.UserId.ToString("D"));
            message.Headers.Add("Idempotency-Key", request.ReturnId.ToString("D"));
            using var response = await wrongDevice.SendAsync(message);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        using (var web = fixture.CreateAdminClient(SalesReturnPermissionCodes.Create))
        using (var message = Message(request, request.ReturnId.ToString("D")))
        using (var response = await web.SendAsync(message))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var unauthorizedUserId = Guid.NewGuid();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var insert = new SqlCommand("""
                INSERT dbo.AppUsers(UserId,TenantId,Username,NormalizedUsername,
                  Email,NormalizedEmail,FirstName,LastName,IsActive,CreatedAt)
                VALUES(@UserId,@TenantId,@Username,UPPER(@Username),
                  @Email,UPPER(@Email),N'Operador',N'Sin permiso',1,SYSUTCDATETIME());
                """, connection);
            insert.Parameters.AddWithValue("@UserId", unauthorizedUserId);
            insert.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            insert.Parameters.AddWithValue("@Username", $"return-{unauthorizedUserId:N}");
            insert.Parameters.AddWithValue("@Email", $"return-{unauthorizedUserId:N}@test.local");
            await insert.ExecuteNonQueryAsync();
        }
        using (var device = fixture.CreateClient())
        using (var message = new HttpRequestMessage(HttpMethod.Post,
                   "/api/pos/v1/sales-returns/confirm") { Content = JsonContent.Create(request) })
        {
            message.Headers.Add("X-Auraly-Device-Id", fixture.DeviceId.ToString("D"));
            message.Headers.Add("X-Auraly-Device-Secret", ServerSliceFixture.DeviceSecret);
            message.Headers.Add("X-Auraly-User-Id", unauthorizedUserId.ToString("D"));
            message.Headers.Add("Idempotency-Key", request.ReturnId.ToString("D"));
            using var response = await device.SendAsync(message);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.SalesReturns WHERE ReturnId=@Id", request.ReturnId));
    }

    [Fact]
    public async Task Closure_subtracts_each_refund_from_its_payment_method()
    {
        const long consecutive = 9_505;
        var bankAccountId = await EnsureTransferBankAccountAsync();
        var original = WithUblSnapshot(fixture.CreateValidRequest(consecutive) with
        {
            Payments =
            [
                new PosSalePaymentContract(1, "Cash", 4_000m, null),
                new PosSalePaymentContract(2, "CreditCard", 4_000m,
                    "SALE-9505", "Visa", "APPROVAL-9505"),
                new PosSalePaymentContract(3, "Transfer", 3_900m, "TRANSFER-9505",
                    BankAccountId: bankAccountId)
            ]
        });
        using (var pos = fixture.CreateClient())
        using (var upload = fixture.CreateUploadMessage(original))
        using (var uploadResponse = await pos.SendAsync(upload))
            Assert.Equal(HttpStatusCode.OK, uploadResponse.StatusCode);
        var originalJob = await JobEvidenceAsync(original.DocumentId);
        Assert.True(originalJob.Status == "Completed", originalJob.LastError ?? originalJob.Status);

        using var user = fixture.CreateAdminClient(
            SalesReturnPermissionCodes.Create,
            SalesReturnPermissionCodes.Confirm,
            WorkSessionPermissionCodes.Read,
            WorkSessionPermissionCodes.Close);
        var webSessionId = await fixture.OpenWebWorkSessionAsync();
        foreach (var (refundMethod, closureMethod) in new[]
        {
            (SalesReturnRefundMethods.Cash, "Cash"),
            (SalesReturnRefundMethods.CreditCard, "Card"),
            (SalesReturnRefundMethods.Transfer, "Transfer")
        })
        {
            var before = await user.GetFromJsonAsync<WorkSessionClosurePreviewView>(
                $"/api/commerce/v1/work-sessions/{webSessionId:D}/closure-preview");
            Assert.NotNull(before);
            var beforeMethod = Assert.Single(before.PaymentTotals,
                value => value.PaymentMethodCode == closureMethod);
            var request = new ConfirmSalesReturnRequest(
                Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId,
                original.DocumentId, DateTimeOffset.UtcNow,
                ReturnEconomicResolutions.Refund, refundMethod,
                "Regresión de cierre por medio de pago",
                [new ConfirmSalesReturnLineRequest(
                    1, .2m, ReturnInventoryDispositions.Sellable)],
                webSessionId,
                refundMethod == SalesReturnRefundMethods.CreditCard ? 2 : null,
                "Other",
                BankAccountId: refundMethod == SalesReturnRefundMethods.Transfer
                    ? bankAccountId
                    : null,
                SettlementReference: refundMethod == SalesReturnRefundMethods.Transfer
                    ? "REFUND-TRANSFER-9505"
                    : null);
            using var message = Message(request, $"closure-refund-{request.ReturnId:N}");
            using var response = await user.SendAsync(message);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var acceptance = await response.Content.ReadFromJsonAsync<SalesReturnAcceptance>();
            Assert.NotNull(acceptance);
            Assert.Equal(2_380m, acceptance.TotalAmount);
            Assert.Equal(refundMethod, acceptance.RefundMethodCode);
            Assert.Equal(webSessionId, acceptance.WorkSessionId);

            var after = await user.GetFromJsonAsync<WorkSessionClosurePreviewView>(
                $"/api/commerce/v1/work-sessions/{webSessionId:D}/closure-preview");
            Assert.NotNull(after);
            var afterMethod = Assert.Single(after.PaymentTotals,
                value => value.PaymentMethodCode == closureMethod);
            Assert.Equal(beforeMethod.RefundAmount + 2_380m, afterMethod.RefundAmount);
            Assert.Equal(beforeMethod.NetAmount - 2_380m, afterMethod.NetAmount);
            Assert.Equal(before.TotalRefunds + 2_380m, after.TotalRefunds);
            Assert.Equal(before.NetAmount - 2_380m, after.NetAmount);
        }
    }

    [Fact]
    public async Task Card_sale_can_be_refunded_in_cash_without_linking_the_original_payment()
    {
        var original = WithUblSnapshot(fixture.CreateValidRequest(9_502) with
        {
            Payments = [new PosSalePaymentContract(
                1, "CreditCard", 11_900m, "SALE-CARD", "Visa", "SALE-APPROVAL")]
        });
        using (var pos = fixture.CreateClient())
        using (var upload = fixture.CreateUploadMessage(original))
        using (var uploadResponse = await pos.SendAsync(upload))
            Assert.Equal(HttpStatusCode.OK, uploadResponse.StatusCode);
        Assert.Equal("Completed", await JobStatusAsync(original.DocumentId));

        var webSessionId = await fixture.OpenWebWorkSessionAsync();
        var request = new ConfirmSalesReturnRequest(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId,
            original.DocumentId,
            new DateTimeOffset(2026, 8, 1, 10, 0, 0, TimeSpan.FromHours(-5)),
            ReturnEconomicResolutions.Refund, SalesReturnRefundMethods.Cash,
            "Cambio de medio para el reintegro",
            [new ConfirmSalesReturnLineRequest(
                1, .25m, ReturnInventoryDispositions.Sellable)],
            webSessionId, null, "Other");
        using var user = fixture.CreateAdminClient(
            SalesReturnPermissionCodes.Create, SalesReturnPermissionCodes.Confirm);
        using var message = Message(request, $"sales-return-cash-{request.ReturnId:N}");
        using var response = await user.SendAsync(message);
        Assert.True(response.StatusCode == HttpStatusCode.Accepted,
            await response.Content.ReadAsStringAsync());
        Assert.Equal("Completed", await JobStatusAsync(request.ReturnId));

        Assert.Equal("Cash", await ScalarAsync<string>(
            "SELECT RefundMethodCode FROM dbo.SalesReturns WHERE ReturnId=@Id", request.ReturnId));
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.SalesReturns WHERE ReturnId=@Id AND OriginalPaymentNumber IS NOT NULL",
            request.ReturnId));
        Assert.Equal(-2_975m, await ScalarAsync<decimal>(
            "SELECT Amount FROM dbo.WorkSessionMovements WHERE SourceKey=CONCAT(N'sales-return:',REPLACE(CONVERT(nvarchar(36),@Id),N'-',N''))",
            request.ReturnId));
        Assert.Equal(8_925m, await ScalarAsync<decimal>("""
            SELECT refundable.AvailableAmount FROM dbo.SalesDocuments sale
            JOIN dbo.Businesses business ON business.BusinessId=sale.BusinessId
            CROSS APPLY accounting.SaleRefundAvailability(business.TenantId,sale.BusinessId,sale.DocumentId) refundable
            WHERE sale.DocumentId=@Id;
            """, original.DocumentId));
    }

    [Fact]
    public async Task Administrative_refund_uses_the_current_users_open_work_session()
    {
        var original = WithUblSnapshot(fixture.CreateValidRequest(9_504));
        using (var pos = fixture.CreateClient())
        using (var upload = fixture.CreateUploadMessage(original))
        using (var uploadResponse = await pos.SendAsync(upload))
            Assert.Equal(HttpStatusCode.OK, uploadResponse.StatusCode);
        Assert.Equal("Completed", await JobStatusAsync(original.DocumentId));

        var webSessionId = await fixture.OpenWebWorkSessionAsync();
        var request = new ConfirmSalesReturnRequest(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId,
            original.DocumentId,
            new DateTimeOffset(2026, 8, 1, 10, 10, 0, TimeSpan.FromHours(-5)),
            ReturnEconomicResolutions.Refund, SalesReturnRefundMethods.Cash,
            "Reintegro administrativo fuera del punto de venta",
            [new ConfirmSalesReturnLineRequest(
                1, .25m, ReturnInventoryDispositions.Sellable)],
            null, null, "Other");
        using var user = fixture.CreateAdminClient(SalesReturnPermissionCodes.Create);
        using (var saleResponse = await user.GetAsync(
                   $"/api/commerce/v1/sales-returns/sales/{original.DocumentId:D}?businessId={fixture.BusinessId:D}"))
            Assert.Equal(HttpStatusCode.OK, saleResponse.StatusCode);
        using var message = Message(
            request, $"sales-return-admin-cash-{request.ReturnId:N}");
        using var response = await user.SendAsync(message);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var acceptance = await response.Content.ReadFromJsonAsync<SalesReturnAcceptance>();
        Assert.NotNull(acceptance);
        Assert.Equal(webSessionId, acceptance.WorkSessionId);
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.WorkSessions WHERE WorkSessionId=@Id AND Status=N'Open'",
            webSessionId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.SalesReturns WHERE ReturnId=@Id",
            request.ReturnId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.WorkSessionMovements WHERE SourceKey=CONCAT(N'sales-return:',REPLACE(CONVERT(nvarchar(36),@Id),N'-',N''))",
            request.ReturnId));
    }

    [Fact]
    public async Task Card_refund_reverses_original_payment_and_copies_its_evidence()
    {
        var original = WithUblSnapshot(fixture.CreateValidRequest(9_503) with
        {
            Payments = [new PosSalePaymentContract(
                1, "CreditCard", 11_900m, "SALE-CARD", "Visa", "SALE-APPROVAL-503")]
        });
        using (var pos = fixture.CreateClient())
        using (var upload = fixture.CreateUploadMessage(original))
        using (var uploadResponse = await pos.SendAsync(upload))
            Assert.Equal(HttpStatusCode.OK, uploadResponse.StatusCode);
        Assert.Equal("Completed", await JobStatusAsync(original.DocumentId));

        var webSessionId = await fixture.OpenWebWorkSessionAsync();
        var request = new ConfirmSalesReturnRequest(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId,
            original.DocumentId,
            new DateTimeOffset(2026, 8, 1, 10, 15, 0, TimeSpan.FromHours(-5)),
            ReturnEconomicResolutions.Refund, SalesReturnRefundMethods.CreditCard,
            "Reversión del pago original con tarjeta",
            [new ConfirmSalesReturnLineRequest(
                1, .25m, ReturnInventoryDispositions.Sellable)],
            webSessionId, 1, "Other", null, SalesReturnScopes.Partial);
        using var user = fixture.CreateAdminClient(
            SalesReturnPermissionCodes.Create, SalesReturnPermissionCodes.Confirm);
        using var message = Message(request, $"sales-return-card-{request.ReturnId:N}");
        using var response = await user.SendAsync(message);
        Assert.True(response.StatusCode == HttpStatusCode.Accepted,
            await response.Content.ReadAsStringAsync());
        Assert.Equal("Completed", await JobStatusAsync(request.ReturnId));

        Assert.Equal("Visa|SALE-APPROVAL-503", await ScalarAsync<string>(
            "SELECT CONCAT(CardFranchiseCode,N'|',ApprovalNumber) FROM dbo.SalesReturns WHERE ReturnId=@Id",
            request.ReturnId));
        Assert.Equal("Visa|SALE-APPROVAL-503", await ScalarAsync<string>(
            "SELECT CONCAT(CardFranchiseCode,N'|',ApprovalNumber) FROM dbo.SalesReturnSettlements WHERE ReturnId=@Id",
            request.ReturnId));
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.WorkSessionMovements WHERE SourceKey=CONCAT(N'sales-return:',REPLACE(CONVERT(nvarchar(36),@Id),N'-',N''))",
            request.ReturnId));
    }

    [Fact]
    public async Task Value_note_preserves_stock_and_leaves_only_the_remaining_value_for_a_physical_return()
    {
        var sale = WithUblSnapshot(fixture.CreateValidRequest(9_507));
        using (var pos = fixture.CreateClient())
        using (var upload = fixture.CreateUploadMessage(sale))
        using (var response = await pos.SendAsync(upload))
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var stockAfterSale = await QuantityAsync();
        var session = await fixture.OpenWebWorkSessionAsync();
        using var admin = fixture.CreateAdminClient(SalesReturnPermissionCodes.Read,
            SalesReturnPermissionCodes.Create, SalesReturnPermissionCodes.Confirm);
        var note = new ConfirmSalesReturnRequest(Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId,
            sale.DocumentId, new DateTimeOffset(2026, 8, 2, 15, 0, 0, TimeSpan.Zero),
            ReturnEconomicResolutions.Refund, SalesReturnRefundMethods.Cash, "Descuento comercial",
            [], session, null, "Other", ValueAdjustmentAmount: 2_380m, ExpectedReceivableOutstanding: 0m);

        using (var invalid = Message(note with { ValueAdjustmentAmount = 12_000m }, "value-note-over-limit"))
        using (var rejected = await admin.SendAsync(invalid))
            Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var message = Message(note, "value-note-with-idempotency");
            using var response = await admin.SendAsync(message);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            Assert.Equal(attempt == 1, (await response.Content.ReadFromJsonAsync<SalesReturnAcceptance>())!.IdempotentReplay);
        }
        Assert.Equal("Completed", await JobStatusAsync(note.ReturnId));
        Assert.Equal(stockAfterSale, await QuantityAsync());
        Assert.Equal(0, await CountAsync("InventoryMovements", "DocumentId", note.ReturnId));
        Assert.Equal(2_000m, await ScalarAsync<decimal>(
            "SELECT UntaxedAmount FROM dbo.SalesReturns WHERE ReturnId=@Id", note.ReturnId));
        Assert.Equal(380m, await ScalarAsync<decimal>(
            "SELECT TaxAmount FROM dbo.SalesReturns WHERE ReturnId=@Id", note.ReturnId));
        Assert.Equal(0m, await ScalarAsync<decimal>(
            "SELECT Quantity FROM reporting.SalesReportLineFacts WHERE SourceDocumentId=@Id", note.ReturnId));
        var history = await admin.GetFromJsonAsync<SalesReturnDetail>($"/api/commerce/v1/sales-returns/{note.ReturnId:D}");
        Assert.Equal(SalesReturnCorrectionCodes.ValueAdjustment, history!.CorrectionCode);
        Assert.Equal(2_380m, history.NetSettlementAmount);
        var detail = await admin.GetFromJsonAsync<ReturnableSale>($"/api/commerce/v1/sales-returns/sales/{sale.DocumentId:D}");
        Assert.Equal(fixture.BusinessId, detail!.ActiveCostCenterId);
        Assert.Equal(1m, Assert.Single(detail.Lines).AvailableQuantity);
        Assert.Equal(2_380m, Assert.Single(detail.Lines).ReturnedLineTotal);
        Assert.True(Assert.Single(detail.Lines).HasValueAdjustment);

        var returned = note with { ReturnId = Guid.NewGuid(), ValueAdjustmentAmount = null,
            Lines = [new(1, 1m, ReturnInventoryDispositions.Sellable)] };
        using var returnMessage = Message(returned, "products-after-value-note");
        using var returnResponse = await admin.SendAsync(returnMessage);
        Assert.True(returnResponse.IsSuccessStatusCode, await returnResponse.Content.ReadAsStringAsync());
        Assert.Equal("Completed", await JobStatusAsync(returned.ReturnId));
        Assert.Equal(stockAfterSale + 1m, await QuantityAsync());
        Assert.Equal(9_520m, await ScalarAsync<decimal>(
            "SELECT Amount FROM dbo.SalesReturnSettlements WHERE ReturnId=@Id", returned.ReturnId));
    }

    [Fact]
    public async Task Return_flows_once_through_api_motor_inventory_and_refund()
    {
        var original = WithUblSnapshot(fixture.CreateValidRequest(9_501));
        using (var pos = fixture.CreateClient())
        using (var upload = fixture.CreateUploadMessage(original))
        using (var response = await pos.SendAsync(upload))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Completed", await JobStatusAsync(original.DocumentId));
        var afterSale = await QuantityAsync();
        var webSessionId = await fixture.OpenWebWorkSessionAsync();

        var request = new ConfirmSalesReturnRequest(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId,
            original.DocumentId,
            new DateTimeOffset(2026, 8, 1, 9, 30, 0, TimeSpan.FromHours(-5)),
            ReturnEconomicResolutions.Refund, "Cash", "Cliente devuelve parcialmente",
            [new ConfirmSalesReturnLineRequest(
                1, .5m, ReturnInventoryDispositions.Sellable)],
            webSessionId, null, "Other");
        const string idempotencyKey = "sales-return-e2e-001";
        using var user = fixture.CreateAdminClient(
            SalesReturnPermissionCodes.Read, SalesReturnPermissionCodes.Create,
            SalesReturnPermissionCodes.Confirm);
        using (var message = Message(request, idempotencyKey))
        using (var response = await user.SendAsync(message))
        {
            Assert.True(response.StatusCode == HttpStatusCode.Accepted,
                await response.Content.ReadAsStringAsync());
            var accepted = await response.Content.ReadFromJsonAsync<SalesReturnAcceptance>();
            Assert.NotNull(accepted);
            Assert.StartsWith("DVT00-", accepted.DocumentNumber);
            Assert.False(accepted.IdempotentReplay);
        }

        Assert.Equal("Completed", await JobStatusAsync(request.ReturnId));
        Assert.Equal("Processed", await ScalarAsync<string>(
            "SELECT Status FROM dbo.SalesReturns WHERE ReturnId=@Id", request.ReturnId));
        Assert.Equal(request.OriginalDocumentId, await ScalarAsync<Guid>(
            "SELECT OriginalDocumentId FROM dbo.SalesReturns WHERE ReturnId=@Id",
            request.ReturnId));
        Assert.Equal(afterSale + .5m, await QuantityAsync());
        Assert.Equal(await MovementInventoryValueAfterAsync(request.ReturnId),
            await InventoryValueAsync());
        Assert.Equal(5_000m, await ScalarAsync<decimal>(
            "SELECT SUM(UntaxedAmount) FROM dbo.SalesReturnLines WHERE ReturnId=@Id", request.ReturnId));
        Assert.Equal(950m, await ScalarAsync<decimal>(
            "SELECT SUM(TaxAmount) FROM dbo.SalesReturnLines WHERE ReturnId=@Id", request.ReturnId));

        Assert.Equal(5_950m, await ScalarAsync<decimal>(
            "SELECT Amount FROM dbo.SalesReturnSettlements WHERE ReturnId=@Id", request.ReturnId));
        Assert.Equal(1, await CountAsync("InventoryMovements", "DocumentId", request.ReturnId));
        Assert.Equal(1, await CountAsync("SalesReturnSettlements", "ReturnId", request.ReturnId));
        Assert.Equal(1, await CountAsync("ServerOutboxMessages", "DocumentId", request.ReturnId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM reporting.SalesReportingJobs WHERE SourceDocumentId=@Id AND SourceDocumentType=N'SalesReturn'",
            request.ReturnId));
        Assert.Equal(.5m, await ScalarAsync<decimal>(
            "SELECT -Quantity FROM reporting.SalesReportLineFacts WHERE OriginalSaleDocumentId=@Id AND OriginalLineNumber=1 AND SourceDocumentType=N'SalesReturn'",
            request.OriginalDocumentId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.WorkSessionMovements WHERE SourceKey=CONCAT(N'sales-return:',REPLACE(CONVERT(nvarchar(36),@Id),N'-',N''))",
            request.ReturnId));
        Assert.Equal(-5_950m, await ScalarAsync<decimal>(
            "SELECT Amount FROM dbo.WorkSessionMovements WHERE SourceKey=CONCAT(N'sales-return:',REPLACE(CONVERT(nvarchar(36),@Id),N'-',N''))",
            request.ReturnId));

        using (var listResponse = await user.GetAsync(
                   "/api/commerce/v1/sales-returns?page=1&pageSize=20&search=DVT00"))
        {
            listResponse.EnsureSuccessStatusCode();
            var page = await listResponse.Content.ReadFromJsonAsync<SalesReturnPage>();
            Assert.NotNull(page);
            Assert.Contains(page.Items, item => item.ReturnId == request.ReturnId);
        }
        using (var detailResponse = await user.GetAsync(
                   $"/api/commerce/v1/sales-returns/{request.ReturnId:D}"))
        {
            detailResponse.EnsureSuccessStatusCode();
            var detail = await detailResponse.Content.ReadFromJsonAsync<SalesReturnDetail>();
            Assert.NotNull(detail);
            Assert.Equal("Other", detail.ReasonCode);
            Assert.Single(detail.Lines);
        }

        using (var salesResponse = await user.GetAsync(
                   $"/api/commerce/v1/sales-returns/sales?businessId={fixture.BusinessId:D}&page=1&pageSize=20&search={Uri.EscapeDataString(original.DocumentNumber.FullNumber)}&withAvailableQuantity=true"))
        {
            Assert.True(salesResponse.IsSuccessStatusCode,
                await salesResponse.Content.ReadAsStringAsync());
            var page = await salesResponse.Content.ReadFromJsonAsync<ReturnableSalePage>();
            Assert.NotNull(page);
            Assert.Contains(page.Items, item => item.DocumentId == original.DocumentId);
        }
        var saleDetailDatabase = new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog;
        using (var detailCommands = new InventoryBalanceProcessingTests.CommandCounter(saleDetailDatabase,
                   commandFilter: command =>
                       command.CommandText.Contains("accounting.ReturnSourceCostCenter", StringComparison.Ordinal) ||
                       command.CommandText.Contains("p.EffectiveCardFranchiseCode,p.EffectiveApprovalNumber", StringComparison.Ordinal) ||
                       command.CommandText.Contains("FROM dbo.SalesDocumentLines l", StringComparison.Ordinal) ||
                       command.CommandText.Contains("SELECT charge.AppliedChargeId,charge.Code,charge.Name", StringComparison.Ordinal)))
        using (var saleResponse = await user.GetAsync(
                   $"/api/commerce/v1/sales-returns/sales/{original.DocumentId:D}?businessId={fixture.BusinessId:D}"))
        {
            saleResponse.EnsureSuccessStatusCode();
            var sale = await saleResponse.Content.ReadFromJsonAsync<ReturnableSale>();
            Assert.NotNull(sale);
            Assert.Equal(.5m, Assert.Single(sale.Lines).AvailableQuantity);
            Assert.Equal(11_900m, Assert.Single(sale.Payments).AvailableAmount);
            Assert.Equal(1, detailCommands.Count);
        }


        using (var replayMessage = Message(request, idempotencyKey))
        using (var replayResponse = await user.SendAsync(replayMessage))
        {
            Assert.Equal(HttpStatusCode.Accepted, replayResponse.StatusCode);
            var replay = await replayResponse.Content.ReadFromJsonAsync<SalesReturnAcceptance>();
            Assert.NotNull(replay);
            Assert.True(replay.IdempotentReplay);
        }
        Assert.Equal(afterSale + .5m, await QuantityAsync());
        Assert.Equal(1, await CountAsync("InventoryMovements", "DocumentId", request.ReturnId));

        var firstConcurrent = request with { ReturnId = Guid.NewGuid() };
        var secondConcurrent = request with { ReturnId = Guid.NewGuid() };
        using var firstConcurrentMessage = Message(
            firstConcurrent, $"concurrent-{firstConcurrent.ReturnId:N}");
        using var secondConcurrentMessage = Message(
            secondConcurrent, $"concurrent-{secondConcurrent.ReturnId:N}");
        var concurrentResponses = await Task.WhenAll(
            user.SendAsync(firstConcurrentMessage),
            user.SendAsync(secondConcurrentMessage));
        try
        {
            Assert.Single(concurrentResponses.Where(
                response => response.StatusCode == HttpStatusCode.Accepted));
            Assert.Single(concurrentResponses.Where(
                response => response.StatusCode == HttpStatusCode.Conflict));
        }
        finally
        {
            foreach (var response in concurrentResponses) response.Dispose();
        }
        Assert.Equal(2, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.SalesReturnLines WHERE OriginalDocumentId=@Id",
            original.DocumentId));


        var excessive = request with
        {
            ReturnId = Guid.NewGuid(),
            Lines = [new ConfirmSalesReturnLineRequest(
                1, .6m, ReturnInventoryDispositions.Sellable)]
        };
        using var excessiveMessage = Message(excessive, $"excess-{Guid.NewGuid():N}");
        using var excessiveResponse = await user.SendAsync(excessiveMessage);
        Assert.Equal(HttpStatusCode.Conflict, excessiveResponse.StatusCode);
    }

    [Fact]
    public async Task Return_requires_backend_permissions_and_authenticated_business()
    {
        using var denied = fixture.CreateAdminClient(SalesReturnPermissionCodes.Confirm);
        var request = new ConfirmSalesReturnRequest(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId, Guid.NewGuid(),
            DateTimeOffset.UtcNow, ReturnEconomicResolutions.Refund, "Cash", "Prueba",
            [new ConfirmSalesReturnLineRequest(1, 1m, ReturnInventoryDispositions.Sellable)],
            ReasonCode: "Other");
        using (var deniedMessage = Message(request, $"denied-{Guid.NewGuid():N}"))
        using (var deniedResponse = await denied.SendAsync(deniedMessage))
            Assert.Equal(HttpStatusCode.Forbidden, deniedResponse.StatusCode);
        using (var deniedRead = await denied.GetAsync(
                   "/api/commerce/v1/sales-returns?page=1&pageSize=20"))
            Assert.Equal(HttpStatusCode.Forbidden, deniedRead.StatusCode);

        using var allowed = fixture.CreateAdminClient(SalesReturnPermissionCodes.Create);
        using var wrongScope = Message(
            request with { BusinessId = Guid.NewGuid() }, $"scope-{Guid.NewGuid():N}");
        using var wrongScopeResponse = await allowed.SendAsync(wrongScope);
        Assert.Equal(HttpStatusCode.Forbidden, wrongScopeResponse.StatusCode);
    }

    private static HttpRequestMessage Message(
        ConfirmSalesReturnRequest request, string idempotencyKey)
    {
        var message = new HttpRequestMessage(
            HttpMethod.Post, "/api/commerce/v1/sales-returns/confirm")
        {
            Content = JsonContent.Create(request)
        };
        message.Headers.Add("Idempotency-Key", idempotencyKey);
        return message;
    }

    private PosSaleUploadRequest WithUblSnapshot(PosSaleUploadRequest request)
        => fixture.WithHistoricalSaleUblSnapshot(request);

    private async Task<decimal> QuantityAsync()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT QuantityOnHand FROM dbo.InventoryBalances
            WHERE BusinessId=@BusinessId AND WarehouseId=@WarehouseId AND ProductId=@ProductId;
            """;
        command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        command.Parameters.AddWithValue("@WarehouseId", fixture.WarehouseId);
        command.Parameters.AddWithValue("@ProductId", fixture.ProductId);
        return Convert.ToDecimal(await command.ExecuteScalarAsync());
    }

    private async Task<string> JobStatusAsync(Guid documentId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT Status FROM dbo.DocumentProcessingJobs WHERE DocumentId=@Id";
        command.Parameters.AddWithValue("@Id", documentId);
        return Convert.ToString(await command.ExecuteScalarAsync())!;
    }

    private async Task<(string Status, string? LastError)> JobEvidenceAsync(Guid documentId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT Status,LastError FROM dbo.DocumentProcessingJobs WHERE DocumentId=@Id";
        command.Parameters.AddWithValue("@Id", documentId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    private async Task<Guid> EnsureTransferBankAccountAsync()
    {
        using var accounting = fixture.CreateAdminClient(
            AccountingPermissionCodes.Read,
            AccountingPermissionCodes.Configure);
        var existing = await accounting.GetFromJsonAsync<BankAccountView[]>(
            "/api/commerce/v1/accounting/bank-accounts?includeInactive=false") ?? [];
        var available = existing.FirstOrDefault(account => account.IsActive);
        if (available is not null)
            return available.BankAccountId;

        var accounts = await accounting.GetFromJsonAsync<AccountingAccountView[]>(
            "/api/commerce/v1/accounting/accounts") ?? [];
        var postingAccount = Assert.Single(accounts, account => account.Code == "111005");
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var option = new SqlCommand("""
            SELECT TOP(1) OptionId FROM reference.Options
            WHERE CatalogCode=N'bank-account-type' AND Code=N'Checking' AND IsActive=1;
            """, connection);
        var optionId = (Guid)(await option.ExecuteScalarAsync()
            ?? throw new InvalidOperationException("The bank-account-type seed is missing."));
        var bankAccountId = Guid.NewGuid();
        using var response = await accounting.PutAsJsonAsync(
            $"/api/commerce/v1/accounting/bank-accounts/{bankAccountId:D}",
            new SaveBankAccountRequest(bankAccountId, postingAccount.AccountId, optionId,
                "Banco de prueba", $"{bankAccountId:N}"[..12],
                "Cuenta de devoluciones", true, true, null));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return bankAccountId;
    }

    private async Task<decimal> InventoryValueAsync()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT InventoryValue FROM dbo.InventoryBalances
            WHERE BusinessId=@BusinessId AND WarehouseId=@WarehouseId AND ProductId=@ProductId;
            """;
        command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        command.Parameters.AddWithValue("@WarehouseId", fixture.WarehouseId);
        command.Parameters.AddWithValue("@ProductId", fixture.ProductId);
        return Convert.ToDecimal(await command.ExecuteScalarAsync());
    }

    private async Task<decimal> MovementInventoryValueAfterAsync(Guid documentId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT CAST(QuantityAfter*AverageUnitCostAfter AS DECIMAL(19,4))
            FROM dbo.InventoryMovements
            WHERE DocumentId=@Id AND LineNumber=1;
            """;
        command.Parameters.AddWithValue("@Id", documentId);
        return Convert.ToDecimal(await command.ExecuteScalarAsync());
    }

    private async Task<T> ScalarAsync<T>(string sql, Guid id)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@Id", id);
        var value = await command.ExecuteScalarAsync()
            ?? throw new InvalidOperationException("Expected SQL value was not returned.");
        return (T)Convert.ChangeType(value, typeof(T));
    }

    private async Task<int> CountAsync(string table, string column, Guid id)
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "InventoryMovements:DocumentId",
            "SalesReturnSettlements:ReturnId",
            "ServerOutboxMessages:DocumentId"
        };
        Assert.Contains($"{table}:{column}", allowed);
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM dbo.[{table}] WHERE [{column}]=@Id";
        command.Parameters.AddWithValue("@Id", id);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }
}
