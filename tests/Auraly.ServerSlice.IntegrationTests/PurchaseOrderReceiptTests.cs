using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Auraly.Contracts.Purchasing;
using Auraly.Contracts.Inventory;
using Microsoft.Data.SqlClient;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed class PurchaseOrderReceiptTests(ServerSliceFixture fixture)
{
    [Fact]
    public async Task Amend_order_preserves_number_and_refuses_drafts_stale_receipts_and_confirmed_receipts()
    {
        using var client = CreateClient(PurchasingPermissionCodes.EditConfirmedPurchaseOrders);
        using var withoutEditPermission = CreateClient();
        var order = await ConfirmOrderAsync(client, 10m);
        var orderPath = $"/api/commerce/v1/purchase-orders/{order.PurchaseOrderId:D}";
        var original = (await client.GetFromJsonAsync<PurchaseOrderDetail>(orderPath))!;
        var originalSource = (await client.GetFromJsonAsync<PurchaseOrderReceiptSource>($"{orderPath}/receipt-source"))!;
        var amendment = CreateOrderRequest(12m) with
        {
            PurchaseOrderId = order.PurchaseOrderId,
            Lines = [CreateOrderRequest(12m).Lines.Single() with { LineId = original.Lines.Single().LineId }],
            DraftConcurrencyToken = original.ConcurrencyToken,
            AmendmentReason = "Cantidad acordada con proveedor"
        };
        var key = $"amend-{Guid.NewGuid():N}";
        async Task<HttpResponseMessage> SendAmendment(HttpClient sender, ConfirmPurchaseOrderRequest request, string requestKey)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, "/api/commerce/v1/purchase-orders/confirm")
                { Content = JsonContent.Create(request) };
            message.Headers.Add("Idempotency-Key", requestKey);
            return await sender.SendAsync(message);
        }

        using var denied = await SendAmendment(withoutEditPermission, amendment, key);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var draftId = Guid.NewGuid();
        var draftPath = $"/api/commerce/v1/goods-receipts/drafts/{draftId:D}";
        var line = originalSource.Lines.Single();
        using var draftResponse = await client.PutAsJsonAsync(draftPath, new SaveGoodsReceiptDraftRequest(
            draftId, fixture.BusinessId, originalSource.WarehouseId, originalSource.SupplierId, null,
            originalSource.OrderedAt, originalSource.OrderedAt, false, null, "COP", null,
            [new GoodsReceiptLineRequest(1, line.ProductId, line.Description, 1m, line.UnitCost,
                0m, line.TaxCode, line.TaxRate, line.TaxTreatment, PurchaseOrderLineId: line.LineId)],
            null, PurchaseOrderId: order.PurchaseOrderId, CostCenterId: fixture.BusinessId));
        Assert.True(draftResponse.IsSuccessStatusCode, await draftResponse.Content.ReadAsStringAsync());
        var savedDraft = (await draftResponse.Content.ReadFromJsonAsync<GoodsReceiptDraft>())!;
        using var blocked = await SendAmendment(client, amendment, key);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        using var remove = await client.DeleteAsync($"{draftPath}?concurrencyToken={Uri.EscapeDataString(savedDraft.ConcurrencyToken)}");
        remove.EnsureSuccessStatusCode();

        using var updated = await SendAmendment(client, amendment, key);
        Assert.True(updated.IsSuccessStatusCode, await updated.Content.ReadAsStringAsync());
        var after = (await client.GetFromJsonAsync<PurchaseOrderDetail>(orderPath))!;
        Assert.Equal(order.DocumentNumber, after.DocumentNumber);
        Assert.Equal(12m, Assert.Single(after.Lines).OrderedQuantity);
        Assert.Equal(1, after.AmendmentNumber);
        using var replay = await SendAmendment(client, amendment, key);
        Assert.True((await replay.Content.ReadFromJsonAsync<PurchaseOrderConfirmation>())!.IdempotentReplay);
        using var stale = await SendAmendment(client, amendment, $"amend-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        using var staleReceipt = await client.SendAsync(CreateReceiptMessage(originalSource, 1m, null));
        Assert.Equal(HttpStatusCode.BadRequest, staleReceipt.StatusCode);
        var currentSource = (await client.GetFromJsonAsync<PurchaseOrderReceiptSource>($"{orderPath}/receipt-source"))!;
        await ConfirmReceiptAsync(client, currentSource, 1m);
        using var received = await SendAmendment(client,
            amendment with { DraftConcurrencyToken = after.ConcurrencyToken }, $"amend-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.Conflict, received.StatusCode);
    }

    [Fact]
    public async Task Purchase_order_suggestion_is_scoped_and_returns_the_requested_horizon()
    {
        using var client = CreateClient();
        var request = new PurchaseOrderSuggestionRequest(
            fixture.BusinessId, fixture.WarehouseId, fixture.SupplierId,
            [fixture.ProductId], 14);
        using var response = await client.PostAsJsonAsync(
            "/api/commerce/v1/purchase-orders/suggestions", request);
        response.EnsureSuccessStatusCode();
        var suggestion = Assert.Single(await response.Content
            .ReadFromJsonAsync<PurchaseOrderSuggestion[]>() ?? []);
        Assert.Equal(fixture.ProductId, suggestion.ProductId);
        Assert.Equal(14, suggestion.TargetCoverageDays);
        Assert.True(suggestion.UnitsPerPresentation > 0);

        using var denied = await client.PostAsJsonAsync(
            "/api/commerce/v1/purchase-orders/suggestions",
            request with { BusinessId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task Purchase_order_suggestion_and_receipt_recovery_expose_the_base_unit_from_the_product_catalog()
    {
        using var client = CreateClient();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        var unitId = Guid.NewGuid();
        var unitCode = $"KG{unitId:N}"[..12];
        var receiptDraftId = Guid.NewGuid();
        await using var setup = new SqlCommand("""
            INSERT dbo.ProductUnits(ProductUnitId,TenantId,Code,Name,Symbol,AllowsFractionalQuantity,DecimalPlaces,CreatedAt)
            VALUES(@UnitId,@TenantId,@UnitCode,N'Kilogramo',N'kg',1,6,SYSUTCDATETIME());
            UPDATE dbo.Products SET BaseUnitCode=@UnitCode
            OUTPUT deleted.BaseUnitCode WHERE ProductId=@ProductId AND TenantId=@TenantId;
            """, connection);
        setup.Parameters.AddWithValue("@UnitId", unitId);
        setup.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        setup.Parameters.AddWithValue("@UnitCode", unitCode);
        setup.Parameters.AddWithValue("@ProductId", fixture.ProductId);
        var previousUnit = await setup.ExecuteScalarAsync();
        try
        {
            using var response = await client.PostAsJsonAsync("/api/commerce/v1/purchase-orders/suggestions",
                new PurchaseOrderSuggestionRequest(fixture.BusinessId, fixture.WarehouseId, fixture.SupplierId,
                    [fixture.ProductId]));
            response.EnsureSuccessStatusCode();
            var suggestion = Assert.Single(await response.Content.ReadFromJsonAsync<PurchaseOrderSuggestion[]>() ?? []);
            Assert.Equal("Kilogramo", suggestion.BaseUnitName);
            Assert.Equal(suggestion.SuggestedPresentationQuantity * suggestion.UnitsPerPresentation, suggestion.SuggestedQuantity);

            var order = await ConfirmOrderAsync(client, 10m);
            var source = await client.GetFromJsonAsync<PurchaseOrderReceiptSource>(
                $"/api/commerce/v1/purchase-orders/{order.PurchaseOrderId:D}/receipt-source");
            Assert.NotNull(source);
            var orderLine = Assert.Single(source.Lines);
            Assert.Equal(unitCode, orderLine.BaseUnitCode);

            var receiptDraftPath = $"/api/commerce/v1/goods-receipts/drafts/{receiptDraftId:D}";
            var receiptLine = new GoodsReceiptLineRequest(1, orderLine.ProductId, orderLine.Description,
                5m, orderLine.UnitCost, 0m, orderLine.TaxCode, orderLine.TaxRate, orderLine.TaxTreatment,
                "Caja", 1m, 5m, PurchaseOrderLineId: orderLine.LineId);
            using var draftResponse = await client.PutAsJsonAsync(receiptDraftPath,
                new SaveGoodsReceiptDraftRequest(receiptDraftId, fixture.BusinessId, source.WarehouseId,
                    source.SupplierId, null, source.OrderedAt, source.OrderedAt, false, null, "COP", null, [receiptLine], null,
                    PurchaseOrderId: source.PurchaseOrderId, CostCenterId: fixture.BusinessId));
            Assert.True(draftResponse.IsSuccessStatusCode, await draftResponse.Content.ReadAsStringAsync());
            var recoveredDraft = await client.GetFromJsonAsync<GoodsReceiptDraft>(receiptDraftPath);
            Assert.NotNull(recoveredDraft);
            var recoveredLine = Assert.Single(recoveredDraft.Lines);
            Assert.Equal(unitCode, recoveredLine.BaseUnitCode);
            Assert.Equal("Caja", recoveredLine.PresentationName);
            Assert.Equal(5m, recoveredLine.UnitsPerPresentation);
        }
        finally
        {
            await using var restore = new SqlCommand("""
                DELETE dbo.GoodsReceiptDrafts WHERE GoodsReceiptDraftId=@DraftId;
                UPDATE dbo.Products SET BaseUnitCode=@PreviousUnit WHERE ProductId=@ProductId;
                DELETE dbo.ProductUnits WHERE ProductUnitId=@UnitId;
                """, connection);
            restore.Parameters.AddWithValue("@DraftId", receiptDraftId);
            restore.Parameters.AddWithValue("@PreviousUnit", previousUnit ?? DBNull.Value);
            restore.Parameters.AddWithValue("@ProductId", fixture.ProductId);
            restore.Parameters.AddWithValue("@UnitId", unitId);
            await restore.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Restaurant_weekday_suggestion_reads_recipes_and_stock_without_changing_receiving()
    {
        // The shared fixture may already have rotation on the recent Friday.
        var warehouseId = Guid.NewGuid();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var daysUntilFriday = ((int)DayOfWeek.Friday - (int)today.DayOfWeek + 7) % 7;
        var plannedFriday = today.AddDays(daysUntilFriday == 0 ? 7 : daysUntilFriday);
        var secondFriday = plannedFriday.AddDays(-7);
        // Only completed days belong to the planner's history. On Friday the
        // previous planned Friday is today and must not be seeded as history.
        if (secondFriday >= today) secondFriday = secondFriday.AddDays(-7);
        var firstFriday = secondFriday.AddDays(-7);
        using var client = CreateClient(InventoryPermissionCodes.Read, InventoryPermissionCodes.Produce);
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        string? previousMode;
        await using (var current = new SqlCommand(
            "SELECT PointOfSaleMode FROM dbo.Businesses WHERE BusinessId=@BusinessId", connection))
        {
            current.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            previousMode = (string?)await current.ExecuteScalarAsync();
        }
        try
        {
            await using (var change = new SqlCommand(
                "UPDATE dbo.Businesses SET PointOfSaleMode=N'RestaurantBar' WHERE BusinessId=@BusinessId", connection))
            {
                change.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
                await change.ExecuteNonQueryAsync();
            }
            await using (var warehouse = new SqlCommand("""
                INSERT dbo.Warehouses
                  (WarehouseId,BusinessId,Code,Name,AllowNegativeStockSales,IsActive,CreatedAt)
                VALUES(@WarehouseId,@BusinessId,@Code,N'Bodega sugerido restaurante',1,1,SYSDATETIMEOFFSET());
                """, connection))
            {
                warehouse.Parameters.AddWithValue("@WarehouseId", warehouseId);
                warehouse.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
                warehouse.Parameters.AddWithValue("@Code", $"T{warehouseId.ToString("N")[..8]}");
                await warehouse.ExecuteNonQueryAsync();
            }
            await using (var projected = new SqlCommand("""
                INSERT reporting.ProductDailyRotationSnapshots
                  (BusinessId,WarehouseId,ProductId,BusinessLocalDate,NetQuantity,
                   ProjectionVersion,CalculatedAt)
                VALUES(@BusinessId,@WarehouseId,@ProductId,@FirstFriday,10,3,SYSDATETIMEOFFSET()),
                      (@BusinessId,@WarehouseId,@ProductId,@SecondFriday,30,3,SYSDATETIMEOFFSET());
                INSERT reporting.SalesReportDailyDimensionTotals
                  (BusinessId,BusinessLocalDate,DimensionType,DimensionKey,
                   DimensionLabel,CurrencyCode,DocumentCount,Quantity,GrossSales,
                   Discounts,Returns,NetUntaxedSales,NetTax,NetTotalSales,
                   NetRecognizedCost,GrossProfit,ProjectionVersion,UpdatedAt)
                VALUES(@BusinessId,@FirstFriday,N'Warehouse',CONVERT(nvarchar(80),@WarehouseId),
                       N'Bodega',N'COP',1,10,0,0,0,0,0,0,0,0,3,SYSDATETIMEOFFSET()),
                      (@BusinessId,@SecondFriday,N'Warehouse',CONVERT(nvarchar(80),@WarehouseId),
                       N'Bodega',N'COP',1,30,0,0,0,0,0,0,0,0,3,SYSDATETIMEOFFSET());
                """, connection))
            {
                projected.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
                projected.Parameters.AddWithValue("@WarehouseId", warehouseId);
                projected.Parameters.AddWithValue("@ProductId", fixture.ProductId);
                projected.Parameters.AddWithValue("@FirstFriday", firstFriday.ToDateTime(TimeOnly.MinValue));
                projected.Parameters.AddWithValue("@SecondFriday", secondFriday.ToDateTime(TimeOnly.MinValue));
                await projected.ExecuteNonQueryAsync();
            }
            var request = new PurchaseOrderSuggestionRequest(
                fixture.BusinessId, warehouseId, fixture.SupplierId,
                [fixture.ProductId], 7, true, plannedFriday);
            using var response = await client.PostAsJsonAsync(
                "/api/commerce/v1/purchase-orders/suggestions", request);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, body);
            var suggestion = Assert.Single(await response.Content
                .ReadFromJsonAsync<PurchaseOrderSuggestion[]>() ?? []);
            Assert.True(suggestion.RestaurantWeekdayPlan);
            Assert.Equal(7, suggestion.TargetCoverageDays);
            Assert.True(suggestion.ComparableDays >= 0);
            using var oneDay = await client.PostAsJsonAsync(
                "/api/commerce/v1/purchase-orders/suggestions",
                request with { TargetCoverageDays = 1 });
            oneDay.EnsureSuccessStatusCode();
            var friday = Assert.Single(await oneDay.Content
                .ReadFromJsonAsync<PurchaseOrderSuggestion[]>() ?? []);
            Assert.Equal(20m, friday.ForecastDailyDemand);
            Assert.Equal(2, friday.ComparableDays);
            using var production = await client.GetAsync(
                $"/api/commerce/v1/inventory/production-products/{fixture.ProductId:D}/suggestion" +
                $"?warehouseId={warehouseId:D}&startDate={plannedFriday:yyyy-MM-dd}&days=7");
            Assert.True(production.IsSuccessStatusCode,
                await production.Content.ReadAsStringAsync());
        }
        finally
        {
            await using (var cleanup = new SqlCommand("""
                DELETE FROM reporting.ProductDailyRotationSnapshots
                WHERE BusinessId=@BusinessId AND WarehouseId=@WarehouseId
                  AND ProductId=@ProductId AND BusinessLocalDate IN (@FirstFriday,@SecondFriday);
                DELETE FROM reporting.SalesReportDailyDimensionTotals
                WHERE BusinessId=@BusinessId AND DimensionType=N'Warehouse'
                  AND DimensionKey=CONVERT(nvarchar(80),@WarehouseId)
                  AND BusinessLocalDate IN (@FirstFriday,@SecondFriday);
                """, connection))
            {
                cleanup.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
                cleanup.Parameters.AddWithValue("@WarehouseId", warehouseId);
                cleanup.Parameters.AddWithValue("@ProductId", fixture.ProductId);
                cleanup.Parameters.AddWithValue("@FirstFriday", firstFriday.ToDateTime(TimeOnly.MinValue));
                cleanup.Parameters.AddWithValue("@SecondFriday", secondFriday.ToDateTime(TimeOnly.MinValue));
                await cleanup.ExecuteNonQueryAsync();
            }
            await using var removeWarehouse = new SqlCommand(
                "DELETE dbo.Warehouses WHERE WarehouseId=@WarehouseId AND BusinessId=@BusinessId", connection);
            removeWarehouse.Parameters.AddWithValue("@WarehouseId", warehouseId);
            removeWarehouse.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            await removeWarehouse.ExecuteNonQueryAsync();
            await using var restore = new SqlCommand(
                "UPDATE dbo.Businesses SET PointOfSaleMode=@Mode WHERE BusinessId=@BusinessId", connection);
            restore.Parameters.AddWithValue("@Mode", previousMode ?? "DirectSale");
            restore.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            await restore.ExecuteNonQueryAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Local_capture_is_saved_only_on_request_and_the_saved_draft_can_be_confirmed(bool fractional)
    {
        using var client = CreateClient();
        var orderedAt = new DateTimeOffset(2026, 9, 1, 9, 0, 0, TimeSpan.FromHours(-5));
        var purchaseOrderId = Guid.NewGuid();
        var expectedQuantity = fractional ? 1.999998m : 2m;
        var line = new PurchaseOrderLineRequest(
            Guid.NewGuid(), 1, fixture.ProductId, "Producto desde captura",
            fractional ? 1.9999980000000002m : expectedQuantity, 5_000m, 0m, "01", 19m,
            PurchasingTaxTreatments.DeductibleInputVat, fractional ? "Caja" : "Unidad",
            fractional ? 0.333333m : 2m, fractional ? 6m : 1m);
        var draftRequest = new SavePurchaseOrderDraftRequest(
            purchaseOrderId, fixture.BusinessId, fixture.WarehouseId, fixture.SupplierId,
            orderedAt, orderedAt.AddDays(7), "COP", "Captura local",
            [line], null, CostCenterId: fixture.BusinessId);

        using var rejected = await client.PutAsJsonAsync(
            $"/api/commerce/v1/purchase-orders/{purchaseOrderId:D}/draft",
            draftRequest with { CostCenterId = fractional ? Guid.NewGuid() : null });
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, rejected.StatusCode);
        using var save = await client.PutAsJsonAsync(
            $"/api/commerce/v1/purchase-orders/{purchaseOrderId:D}/draft", draftRequest);
        var saveBody = await save.Content.ReadAsStringAsync();
        Assert.True(save.IsSuccessStatusCode,
            $"Expected draft save to succeed, got {save.StatusCode}: {saveBody}");
        var saved = await save.Content.ReadFromJsonAsync<PurchaseOrderDetail>();
        Assert.NotNull(saved);
        Assert.Equal(PurchaseOrderStatuses.Draft, saved.Status);
        Assert.Equal(draftRequest.CostCenterId, saved.CostCenterId);
        Assert.False(string.IsNullOrWhiteSpace(saved.ConcurrencyToken));
        Assert.Equal(expectedQuantity, Assert.Single(saved.Lines).OrderedQuantity);

        using var changedSave = await client.PutAsJsonAsync(
            $"/api/commerce/v1/purchase-orders/{purchaseOrderId:D}/draft",
            draftRequest with
            {
                ConcurrencyToken = saved.ConcurrencyToken,
                Lines = [line with { OrderedQuantity = 3m, PresentationQuantity = fractional ? 0.5m : 3m }]
            });
        changedSave.EnsureSuccessStatusCode();

        var confirmRequest = new ConfirmPurchaseOrderRequest(
            purchaseOrderId, fixture.BusinessId, fixture.WarehouseId, fixture.SupplierId,
            orderedAt, orderedAt.AddDays(7), "COP", "Captura local",
            [line], saved.ConcurrencyToken, CostCenterId: fixture.BusinessId);
        using var confirmMessage = new HttpRequestMessage(
            HttpMethod.Post, "/api/commerce/v1/purchase-orders/confirm")
        {
            Content = JsonContent.Create(confirmRequest)
        };
        confirmMessage.Headers.Add("Idempotency-Key", $"purchase-order-{purchaseOrderId:N}");
        using var confirm = await client.SendAsync(confirmMessage);
        var confirmBody = await confirm.Content.ReadAsStringAsync();
        Assert.True(confirm.StatusCode == HttpStatusCode.Created,
            $"Expected confirmation to succeed, got {confirm.StatusCode}: {confirmBody}");
        var confirmed = await client.GetFromJsonAsync<PurchaseOrderDetail>(
            $"/api/commerce/v1/purchase-orders/{purchaseOrderId:D}");
        Assert.Equal(expectedQuantity, Assert.Single(confirmed!.Lines).OrderedQuantity);
    }

    [Fact]
    public async Task Saved_purchase_order_draft_can_be_discarded_with_its_version()
    {
        using var client = CreateClient();
        var orderedAt = new DateTimeOffset(2026, 9, 2, 10, 0, 0, TimeSpan.FromHours(-5));
        var purchaseOrderId = Guid.NewGuid();
        var request = new SavePurchaseOrderDraftRequest(
            purchaseOrderId, fixture.BusinessId, fixture.WarehouseId, fixture.SupplierId,
            orderedAt, orderedAt.AddDays(12), "COP", "Borrador descartable", [], null, CostCenterId: fixture.BusinessId);
        using var save = await client.PutAsJsonAsync(
            $"/api/commerce/v1/purchase-orders/{purchaseOrderId:D}/draft", request);
        save.EnsureSuccessStatusCode();
        var draft = await save.Content.ReadFromJsonAsync<PurchaseOrderDetail>();
        Assert.NotNull(draft);

        using var delete = await client.DeleteAsync(
            $"/api/commerce/v1/purchase-orders/{purchaseOrderId:D}/draft?concurrencyToken={Uri.EscapeDataString(draft.ConcurrencyToken!)}");
        delete.EnsureSuccessStatusCode();
        using var get = await client.GetAsync(
            $"/api/commerce/v1/purchase-orders/{purchaseOrderId:D}");
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
    }

    [Fact]
    public async Task Order_can_be_recovered_and_received_in_changed_partial_quantities()
    {
        using var client = CreateClient();
        var order = await ConfirmOrderAsync(client, 10m);
        Assert.Matches(@"^OCP[A-Z0-9]{1,16}-\d{8}$", order.DocumentNumber);

        var source = await client.GetFromJsonAsync<PurchaseOrderReceiptSource>(
            $"/api/commerce/v1/purchase-orders/{order.PurchaseOrderId:D}/receipt-source");
        Assert.NotNull(source);
        Assert.Equal(10m, source.Lines.Single().RemainingQuantity);

        await ConfirmReceiptAsync(client, source, 8m);
        var partial = await WaitForOrderAsync(order.PurchaseOrderId, PurchaseOrderStatuses.PartiallyReceived);
        Assert.Equal(8m, partial.Lines.Single().ReceivedQuantity);
        Assert.Equal(2m, partial.Lines.Single().RemainingQuantity);

        var recoveredAgain = await client.GetFromJsonAsync<PurchaseOrderReceiptSource>(
            $"/api/commerce/v1/purchase-orders/{order.PurchaseOrderId:D}/receipt-source");
        Assert.NotNull(recoveredAgain);
        Assert.Equal(2m, recoveredAgain.Lines.Single().RemainingQuantity);

        await ConfirmReceiptAsync(client, recoveredAgain, 2m);
        var completed = await WaitForOrderAsync(order.PurchaseOrderId, PurchaseOrderStatuses.Received);
        Assert.Equal(10m, completed.Lines.Single().ReceivedQuantity);
        Assert.Equal(0m, completed.Lines.Single().RemainingQuantity);
    }

    [Fact]
    public async Task Correcting_a_fully_received_purchase_changes_order_availability_without_writing_the_order()
    {
        using var client = CreateClient();
        var order = await ConfirmOrderAsync(client, 10m);
        var orderPath = $"/api/commerce/v1/purchase-orders/{order.PurchaseOrderId:D}";
        var source = (await client.GetFromJsonAsync<PurchaseOrderReceiptSource>($"{orderPath}/receipt-source"))!;
        using var initial = CreateReceiptMessage(source, 10m, null);
        var original = JsonSerializer.Deserialize<ConfirmGoodsReceiptRequest>(
            await initial.Content!.ReadAsStringAsync(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        using var response = await client.SendAsync(initial);
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        var completed = await WaitForOrderAsync(order.PurchaseOrderId, PurchaseOrderStatuses.Received);
        var receiptPath = $"/api/commerce/v1/goods-receipts/{original.DocumentId:D}";
        var detail = (await client.GetFromJsonAsync<GoodsReceiptDetail>(receiptPath))!;
        var changedLine = original.Lines.Single() with { LineNumber = 2, Quantity = 6m,
            PresentationQuantity = 6m, PurchaseOrderLineId = null };
        var draftId = Guid.NewGuid();
        var draft = new SaveGoodsReceiptDraftRequest(draftId, fixture.BusinessId, original.WarehouseId,
            original.SupplierId, original.SupplierInvoiceNumber, original.SupplierInvoiceDate, original.ReceivedAt,
            true, original.DueDate, "COP", original.Notes, [changedLine], null, original.PurchaseEvidenceType,
            order.PurchaseOrderId, detail.ExchangeRate, detail.ExchangeRateDate, detail.ExchangeRateSource,
            CostEditOfReceiptId: original.DocumentId, BaseCostRevisionNumber: 0, CostCenterId: fixture.BusinessId);
        using var saved = await client.PutAsJsonAsync($"/api/commerce/v1/goods-receipts/drafts/{draftId:D}", draft);
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        var savedDraft = (await saved.Content.ReadFromJsonAsync<GoodsReceiptDraft>())!;
        var edit = original with { DocumentId = Guid.NewGuid(), Lines = [changedLine],
            ExchangeRate = detail.ExchangeRate, ExchangeRateDate = detail.ExchangeRateDate,
            ExchangeRateSource = detail.ExchangeRateSource, DraftConcurrencyToken = savedDraft.ConcurrencyToken,
            CostEditOfReceiptId = original.DocumentId, CostEditDraftId = draftId, BaseCostRevisionNumber = 0 };
        using var confirmation = new HttpRequestMessage(HttpMethod.Post, "/api/commerce/v1/goods-receipts/confirm")
        { Content = JsonContent.Create(edit) };
        confirmation.Headers.Add("Idempotency-Key", $"purchase-order-edit-{edit.DocumentId:N}");
        using var corrected = await client.SendAsync(confirmation);
        Assert.True(corrected.IsSuccessStatusCode, await corrected.Content.ReadAsStringAsync());
        var reopened = await WaitForOrderAsync(order.PurchaseOrderId, PurchaseOrderStatuses.PartiallyReceived);
        Assert.Equal(completed.ConcurrencyToken, reopened.ConcurrencyToken);
        Assert.Equal(completed.UpdatedAt, reopened.UpdatedAt);
        Assert.Equal(10m, Assert.Single(reopened.Lines).OrderedQuantity);
        Assert.Equal(6m, Assert.Single(reopened.Lines).ReceivedQuantity);
        Assert.Equal(4m, Assert.Single(reopened.Lines).RemainingQuantity);
        var recovered = (await client.GetFromJsonAsync<PurchaseOrderReceiptSource>($"{orderPath}/receipt-source"))!;
        Assert.Equal(4m, Assert.Single(recovered.Lines).RemainingQuantity);
        var listed = (await client.GetFromJsonAsync<PurchaseOrderPage>(
            $"/api/commerce/v1/purchase-orders?status=PartiallyReceived&search={completed.DocumentNumber}"))!;
        Assert.Equal(60m, Assert.Single(listed.Items).FulfillmentPercent);
        await ConfirmReceiptAsync(client, recovered, 4m);
        Assert.Equal(0m, Assert.Single((await WaitForOrderAsync(order.PurchaseOrderId,
            PurchaseOrderStatuses.Received)).Lines).RemainingQuantity);
    }

    [Fact]
    public async Task Purchase_order_confirmation_requires_an_active_supplier_product_association()
    {
        using var client = CreateClient();
        var request = CreateOrderRequest(2.75m);
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var relation = new SqlCommand("""
            UPDATE dbo.SupplierProducts SET IsActive=@Active
            WHERE TenantId=@TenantId AND ProductId=@ProductId AND SupplierId=@SupplierId;
            """, connection);
        relation.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        relation.Parameters.AddWithValue("@ProductId", fixture.ProductId);
        relation.Parameters.AddWithValue("@SupplierId", fixture.SupplierId);
        var active = relation.Parameters.AddWithValue("@Active", false);
        try
        {
            Assert.Equal(1, await relation.ExecuteNonQueryAsync());
            using var message = CreateOrderMessage(request);
            using var rejected = await client.SendAsync(message);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Contains("asociado con el proveedor", await rejected.Content.ReadAsStringAsync());
        }
        finally
        {
            active.Value = true;
            await relation.ExecuteNonQueryAsync();
        }

        using var retry = CreateOrderMessage(request);
        using var accepted = await client.SendAsync(retry);
        Assert.Equal(HttpStatusCode.Created, accepted.StatusCode);
        var source = await client.GetFromJsonAsync<PurchaseOrderReceiptSource>(
            $"/api/commerce/v1/purchase-orders/{request.PurchaseOrderId:D}/receipt-source");
        Assert.NotNull(source);
        Assert.Equal(2.75m, Assert.Single(source.Lines).RemainingQuantity);
    }

    [Fact]
    public async Task Receipt_source_and_warehouses_are_scoped_to_the_selected_business()
    {
        using var client = CreateClient();
        var order = await ConfirmOrderAsync(client, 2m);
        var orderList = $"/api/commerce/v1/purchase-orders?status=Open&search={order.DocumentNumber}";
        var sourcePath = $"/api/commerce/v1/purchase-orders/{order.PurchaseOrderId:D}/receipt-source";
        var ownOrders = await client.GetFromJsonAsync<PurchaseOrderPage>(orderList);
        Assert.Equal(order.PurchaseOrderId, Assert.Single(ownOrders!.Items).PurchaseOrderId);
        var ownOptions = await client.GetFromJsonAsync<GoodsReceiptWorkspaceOptions>("/api/commerce/v1/goods-receipts/options");
        Assert.Contains(ownOptions!.Warehouses, item => item.WarehouseId == fixture.WarehouseId);

        var otherBusinessId = Guid.NewGuid();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var setup = new SqlCommand("""
            INSERT dbo.Businesses(BusinessId,TenantId,Name,Description,Address,Phone,Email,Website)
            VALUES(@BusinessId,@TenantId,N'Otra sede de compras',N'',N'',N'',N'',N'');
            INSERT dbo.UserRoles(UserRoleId,UserId,RoleId,BusinessId,AssignedAt)
            VALUES(NEWID(),@UserId,@RoleId,@BusinessId,SYSUTCDATETIME());
            """, connection);
        setup.Parameters.AddWithValue("@BusinessId", otherBusinessId);
        setup.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        setup.Parameters.AddWithValue("@UserId", fixture.UserId);
        setup.Parameters.AddWithValue("@RoleId", fixture.RoleId);
        await setup.ExecuteNonQueryAsync();

        client.DefaultRequestHeaders.Remove("X-Business-Id");
        client.DefaultRequestHeaders.Add("X-Business-Id", otherBusinessId.ToString("D"));
        var otherOrders = await client.GetFromJsonAsync<PurchaseOrderPage>(orderList);
        Assert.Empty(otherOrders!.Items);
        var otherOptions = await client.GetFromJsonAsync<GoodsReceiptWorkspaceOptions>("/api/commerce/v1/goods-receipts/options");
        Assert.DoesNotContain(otherOptions!.Warehouses, item => item.WarehouseId == fixture.WarehouseId);
        using var inaccessibleOrder = await client.GetAsync(sourcePath);
        Assert.Equal(HttpStatusCode.NotFound, inaccessibleOrder.StatusCode);
        using var wrongWarehouse = CreateOrderMessage(CreateOrderRequest(1m) with { BusinessId = otherBusinessId });
        using var rejected = await client.SendAsync(wrongWarehouse);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
    }

    [Fact]
    public async Task Over_receipt_requires_reason_and_explicit_permission_but_preserves_actual_quantity()
    {
        using var authorized = CreateClient(PurchasingPermissionCodes.AuthorizeOverReceipt);
        var order = await ConfirmOrderAsync(authorized, 10m);
        var source = await authorized.GetFromJsonAsync<PurchaseOrderReceiptSource>(
            $"/api/commerce/v1/purchase-orders/{order.PurchaseOrderId:D}/receipt-source");
        Assert.NotNull(source);

        using (var missingReason = CreateReceiptMessage(source, 12m, null))
        using (var response = await authorized.SendAsync(missingReason))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        using var unauthorized = CreateClient();
        using (var denied = CreateReceiptMessage(source, 12m, "El proveedor despachó dos unidades adicionales"))
        using (var response = await unauthorized.SendAsync(denied))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        await ConfirmReceiptAsync(authorized, source, 12m,
            "El proveedor despachó dos unidades adicionales");
        var completed = await WaitForOrderAsync(order.PurchaseOrderId, PurchaseOrderStatuses.Received);
        Assert.Equal(12m, completed.Lines.Single().ReceivedQuantity);
        Assert.Equal(0m, completed.Lines.Single().RemainingQuantity);

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT line.OverReceiptAuthorized,line.OverReceiptReason,
              (SELECT COUNT(*) FROM dbo.Payables payable
               WHERE payable.SourceDocumentId=line.GoodsReceiptId AND payable.SourceDocumentType=N'GoodsReceipt'),
              JSON_VALUE(payload.PayloadJson,'$.lines[0].overReceiptAuthorized')
            FROM dbo.GoodsReceiptLines line
            JOIN dbo.DocumentProcessingPayloads payload ON payload.DocumentId=line.GoodsReceiptId
              AND payload.DocumentType=N'GoodsReceipt'
            WHERE line.PurchaseOrderLineId=@LineId AND line.Quantity=12;
            """, connection);
        command.Parameters.AddWithValue("@LineId", source.Lines.Single().LineId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.True(reader.GetBoolean(0));
        Assert.Equal("El proveedor despachó dos unidades adicionales", reader.GetString(1));
        Assert.Equal(1, reader.GetInt32(2));
        Assert.Equal("true", reader.GetString(3));
    }

    [Fact]
    public async Task Multiple_orders_are_listed_in_the_standard_paged_grid_and_scoped_by_status()
    {
        using var client = CreateClient();
        var first = await ConfirmOrderAsync(client, 4m);
        var second = await ConfirmOrderAsync(client, 7m);

        var page = await client.GetFromJsonAsync<PurchaseOrderPage>(
            "/api/commerce/v1/purchase-orders?status=Open&page=1&pageSize=100");
        Assert.NotNull(page);
        Assert.Contains(page.Items, item => item.PurchaseOrderId == first.PurchaseOrderId);
        Assert.Contains(page.Items, item => item.PurchaseOrderId == second.PurchaseOrderId);
        Assert.All(page.Items, item => Assert.Equal(PurchaseOrderStatuses.Open, item.Status));
    }

    [Fact]
    public async Task Accepted_receipt_is_counted_as_pending_until_processing_finishes()
    {
        using var client = CreateClient();
        var order = await ConfirmOrderAsync(client, 10m);
        var source = await client.GetFromJsonAsync<PurchaseOrderReceiptSource>(
            $"/api/commerce/v1/purchase-orders/{order.PurchaseOrderId:D}/receipt-source");
        Assert.NotNull(source);

        fixture.PauseDocumentProcessing();
        try
        {
            await ConfirmReceiptAsync(client, source, 8m);
            var recovered = await client.GetFromJsonAsync<PurchaseOrderReceiptSource>(
                $"/api/commerce/v1/purchase-orders/{order.PurchaseOrderId:D}/receipt-source");
            Assert.NotNull(recovered);
            Assert.Equal(2m, recovered.Lines.Single().RemainingQuantity);

            using var duplicateBalance = CreateReceiptMessage(recovered, 3m, null);
            using var response = await client.SendAsync(duplicateBalance);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

            var signal = Assert.Single(fixture.DrainDocumentSignals());
            fixture.ResumeDocumentProcessing();
            await fixture.DocumentSignals.PublishAsync(signal);
        }
        finally
        {
            fixture.ResumeDocumentProcessing();
            fixture.DrainDocumentSignals();
        }

        var partial = await WaitForOrderAsync(order.PurchaseOrderId,
            PurchaseOrderStatuses.PartiallyReceived);
        Assert.Equal(8m, partial.Lines.Single().ReceivedQuantity);
    }

    private HttpClient CreateClient(params string[] extraPermissions) => fixture.CreateAdminClient(
        [
            PurchasingPermissionCodes.ReadPurchaseOrders,
            PurchasingPermissionCodes.CreatePurchaseOrders,
            PurchasingPermissionCodes.ConfirmPurchaseOrders,
            PurchasingPermissionCodes.ReadGoodsReceipts,
            PurchasingPermissionCodes.CreateGoodsReceipts,
            PurchasingPermissionCodes.ConfirmGoodsReceipts,
            .. extraPermissions
        ]);

    private async Task<PurchaseOrderConfirmation> ConfirmOrderAsync(HttpClient client, decimal quantity)
    {
        using var message = CreateOrderMessage(CreateOrderRequest(quantity));
        using var response = await client.SendAsync(message);
        var responseBody = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created,
            $"Expected Created, got {response.StatusCode}: {responseBody}");
        return await response.Content.ReadFromJsonAsync<PurchaseOrderConfirmation>()
            ?? throw new InvalidOperationException("The purchase order response was empty.");
    }

    private ConfirmPurchaseOrderRequest CreateOrderRequest(decimal quantity)
    {
        var orderedAt = new DateTimeOffset(2026, 8, 30, 9, 0, 0, TimeSpan.FromHours(-5));
        return new ConfirmPurchaseOrderRequest(
            Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId, fixture.SupplierId,
            orderedAt, orderedAt.AddDays(5), "COP", "Orden de prueba",
            [new PurchaseOrderLineRequest(Guid.NewGuid(), 1, fixture.ProductId,
                "Producto E2E", quantity, 5_000m, 0m, "01", 19m,
                PurchasingTaxTreatments.DeductibleInputVat, "Unidad", quantity, 1m)], null, CostCenterId: fixture.BusinessId);
    }

    private static HttpRequestMessage CreateOrderMessage(ConfirmPurchaseOrderRequest request)
    {
        var message = new HttpRequestMessage(HttpMethod.Post,
            "/api/commerce/v1/purchase-orders/confirm") { Content = JsonContent.Create(request) };
        message.Headers.Add("Idempotency-Key", $"purchase-order-{request.PurchaseOrderId:N}");
        return message;
    }

    private async Task ConfirmReceiptAsync(HttpClient client, PurchaseOrderReceiptSource source,
        decimal quantity, string? overReceiptReason = null)
    {
        using var message = CreateReceiptMessage(source, quantity, overReceiptReason);
        using var response = await client.SendAsync(message);
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
    }

    private HttpRequestMessage CreateReceiptMessage(PurchaseOrderReceiptSource source,
        decimal quantity, string? overReceiptReason)
    {
        var receivedAt = new DateTimeOffset(2026, 8, 30, 12, 0, 0, TimeSpan.FromHours(-5));
        var orderLine = source.Lines.Single();
        var request = new ConfirmGoodsReceiptRequest(
            Guid.NewGuid(), fixture.BusinessId, source.WarehouseId, source.SupplierId,
            $"FC-{Guid.NewGuid():N}", receivedAt, receivedAt, true, receivedAt, "COP",
            "Recepción vinculada", [new GoodsReceiptLineRequest(1, orderLine.ProductId,
                orderLine.Description, quantity, orderLine.UnitCost, 0m, orderLine.TaxCode,
                orderLine.TaxRate, orderLine.TaxTreatment, orderLine.PresentationName,
                quantity / orderLine.UnitsPerPresentation, orderLine.UnitsPerPresentation,
                orderLine.LineId, overReceiptReason)], PurchaseEvidenceType:
                PurchaseEvidenceTypes.SupplierElectronicInvoice, PurchaseOrderId: source.PurchaseOrderId, CostCenterId: fixture.BusinessId,
                PurchaseOrderAmendment: source.AmendmentNumber == 0 ? null : source.AmendmentNumber);
        var message = new HttpRequestMessage(HttpMethod.Post,
            "/api/commerce/v1/goods-receipts/confirm") { Content = JsonContent.Create(request) };
        message.Headers.Add("Idempotency-Key", $"purchase-receipt-{request.DocumentId:N}");
        return message;
    }

    private async Task<PurchaseOrderDetail> WaitForOrderAsync(Guid orderId, string expectedStatus)
    {
        using var client = CreateClient(PurchasingPermissionCodes.AuthorizeOverReceipt);
        PurchaseOrderDetail? order = null;
        for (var attempt = 0; attempt < 80; attempt++)
        {
            order = await client.GetFromJsonAsync<PurchaseOrderDetail>(
                $"/api/commerce/v1/purchase-orders/{orderId:D}");
            if (order?.Status == expectedStatus) return order;
            await Task.Delay(25);
        }
        return Assert.IsType<PurchaseOrderDetail>(order);
    }
}
