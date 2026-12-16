using System.Net.Http.Json;
using System.Net;
using System.Diagnostics;
using Auraly.Api;
using Auraly.Contracts.Authorization;
using Auraly.Contracts.Orders;
using Auraly.Contracts.Sales;
using Auraly.Contracts.WorkSessions;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed partial class OrderRecoveryTests(
    ServerSliceFixture fixture,
    ITestOutputHelper output)
{
    [Fact]
    public async Task User_can_create_independent_lines_for_the_same_product_at_different_prices()
    {
        var userId = Guid.NewGuid();
        var customerPartyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var taxProfileId = Guid.NewGuid();
        await fixture.EnsureOrdersWarehouseAsync();
        await ExecuteAsync(
            """
            INSERT dbo.AppUsers(
              UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,
              FirstName,LastName,IsActive,CreatedAt)
            VALUES(@UserId,@TenantId,@Username,UPPER(@Username),
              CONCAT(@Username,N'@test.local'),UPPER(CONCAT(@Username,N'@test.local')),
              N'Administrador',N'Pedidos',1,SYSDATETIMEOFFSET());
            INSERT dbo.Parties(
              PartyId,TenantId,PartyType,DisplayName,CompletionStatus,IsActive,CreatedBy,CreatedAt)
            VALUES(@CustomerPartyId,@TenantId,N'Organization',N'Cliente pedido administrativo',
              N'Incomplete',1,@UserId,SYSDATETIMEOFFSET());
            INSERT dbo.Customers(CustomerId,PartyId,TenantId,IsActive,CreatedBy,CreatedAt)
            VALUES(@CustomerId,@CustomerPartyId,@TenantId,1,@UserId,SYSDATETIMEOFFSET());
            INSERT dbo.TaxProfiles(TaxProfileId,TenantId,Code,Name,Rate,IsActive,CreatedAt)
            VALUES(@TaxProfileId,@TenantId,@TaxCode,N'Sin impuesto pedido administrativo',0,1,SYSDATETIMEOFFSET());
            INSERT dbo.Products(
              ProductId,TenantId,ProductCode,Sku,Name,BaseUnitCode,TaxProfileId,
              ManageStock,IsWeighable,IsActive,Source,Currency,CreatedAt)
            VALUES(@ProductId,@TenantId,@ProductCode,@ProductCode,
              N'Producto pedido administrativo',N'EA',@TaxProfileId,0,0,1,0,N'COP',SYSDATETIMEOFFSET());
            INSERT dbo.ProductPrices(
              ProductPriceId,BusinessId,ProductId,Amount,CostBasisAmount,CurrencyCode,ValidFrom,
              RoundingIncrement,RoundingMode,IsActive,CreatedAt)
            VALUES(NEWID(),@BusinessId,@ProductId,12500,6000,N'COP',
              DATEADD(day,-1,SYSDATETIMEOFFSET()),1,N'Nearest',1,SYSDATETIMEOFFSET());
            """,
            new("@UserId", userId), new("@TenantId", fixture.TenantId),
            new("@Username", $"admin-order-{userId:N}"),
            new("@CustomerPartyId", customerPartyId), new("@CustomerId", customerId),
            new("@BusinessId", fixture.BusinessId), new("@ProductId", productId),
            new("@TaxProfileId", taxProfileId), new("@TaxCode", $"OA-{taxProfileId:N}"[..32]),
            new("@ProductCode", $"ADM-{productId:N}"[..24]));
        var partySiteId = await SeedPrimarySiteAsync(customerPartyId, userId);
        var secondaryPartySiteId = await SeedPrimarySiteAsync(
            customerPartyId, userId, "Sede alterna", false);

        using var client = fixture.CreateUserClient(userId, OrderPermissionCodes.Create);
        var stopwatch = Stopwatch.StartNew();
        using var response = await client.PostAsJsonAsync(
            "/api/commerce/v1/seller-orders",
            new
            {
                businessId = fixture.BusinessId,
                warehouseId = fixture.WarehouseId,
                customerId,
                partySiteId,
                routeId = (Guid?)null,
                routeStopId = (Guid?)null,
                capturedOffline = false,
                notes = "Creado por permiso sin rol comercial",
                idempotencyKey = Guid.NewGuid().ToString("N"),
                lines = new[]
                {
                    new
                    {
                        productId,
                        quantity = 1m,
                        unitPrice = 12500m,
                        discountAmount = 0m,
                        priceSource = "Public",
                        documentUnitCost = 7100m
                    },
                    new
                    {
                        productId,
                        quantity = 2m,
                        unitPrice = 15000m,
                        discountAmount = 1000m,
                        priceSource = "Captured",
                        documentUnitCost = 8200m
                    }
                }
            });
        stopwatch.Stop();
        output.WriteLine(
            "Actualizar pedido sin cambios de reserva: {0:N0} ms.",
            stopwatch.Elapsed.TotalMilliseconds);

        Assert.True(response.IsSuccessStatusCode,
            $"El pedido respondió {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(1),
            $"Guardar el pedido tardó {stopwatch.Elapsed.TotalMilliseconds:N0} ms.");
        var body = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        var orderId = body.GetProperty("orderId").GetGuid();
        var firstNumber = body.GetProperty("orderNumber").GetString()!;
        Assert.Matches("^PED[0-9]{2,8}-[0-9]{8}$", firstNumber);

        var configuredRequest = new
        {
            businessId = fixture.BusinessId,
            warehouseId = fixture.WarehouseId,
            customerId,
            partySiteId = secondaryPartySiteId,
            capturedOffline = false,
            useConfiguredOrderWarehouse = true,
            notes = "Pedido para la segunda sede del mismo cliente",
            idempotencyKey = Guid.NewGuid().ToString("N"),
            lines = new[]
            {
                new
                {
                    productId,
                    quantity = 1m,
                    unitPrice = 12500m,
                    discountAmount = 0m,
                    priceSource = "Public",
                },
            },
        };

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var configure = new SqlCommand("""
            UPDATE dbo.Businesses SET OrderSalesWarehouseId=@WarehouseId
            OUTPUT deleted.OrderSalesWarehouseId WHERE BusinessId=@BusinessId;
            """, connection);
        configure.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        var warehouseParameter = configure.Parameters.Add("@WarehouseId", System.Data.SqlDbType.UniqueIdentifier);
        warehouseParameter.Value = DBNull.Value;
        var originalWarehouse = await configure.ExecuteScalarAsync() ?? DBNull.Value;
        Guid secondOrderId;
        try
        {
            using var missingWarehouse = await client.PostAsJsonAsync("/api/commerce/v1/seller-orders", configuredRequest);
            Assert.Equal(HttpStatusCode.Conflict, missingWarehouse.StatusCode);

            warehouseParameter.Value = fixture.WarehouseId;
            await configure.ExecuteScalarAsync();
            var secondStopwatch = Stopwatch.StartNew();
            using var secondResponse = await client.PostAsJsonAsync("/api/commerce/v1/seller-orders", configuredRequest);
            secondStopwatch.Stop();
            Assert.True(secondResponse.IsSuccessStatusCode,
                $"El pedido de la sede alterna respondió {(int)secondResponse.StatusCode}: {await secondResponse.Content.ReadAsStringAsync()}");
            Assert.True(secondStopwatch.Elapsed < TimeSpan.FromSeconds(1),
                $"Guardar el pedido de la sede alterna tardó {secondStopwatch.Elapsed.TotalMilliseconds:N0} ms.");
            var secondBody = await secondResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            secondOrderId = secondBody.GetProperty("orderId").GetGuid();
            var secondNumber = secondBody.GetProperty("orderNumber").GetString()!;
            Assert.Equal(firstNumber[..^8], secondNumber[..^8]);
            Assert.Equal(int.Parse(firstNumber[^8..]) + 1, int.Parse(secondNumber[^8..]));

            var orderRequests = Enumerable.Range(0, 20).Select(index => new SellerOrdersApi.CreateSellerOrderRequest(
                fixture.BusinessId, fixture.WarehouseId, customerId, partySiteId,
                null, null, index % 2 == 0, null, $"concurrent-order:{Guid.NewGuid():N}",
                [new(productId, 1m, 12500m, PriceSource: "Public")])).ToArray();
            var concurrent = Stopwatch.StartNew();
            var results = await Task.WhenAll(orderRequests.Append(orderRequests[0]).Select(async request =>
            {
                using var created = await client.PostAsJsonAsync("/api/commerce/v1/seller-orders", request);
                Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
                return (await created.Content.ReadFromJsonAsync<SellerOrdersApi.SellerOrderResult>())!;
            }));
            Assert.Equal(results[0].OrderId, results[^1].OrderId);
            Assert.Equal(results[0].OrderNumber, results[^1].OrderNumber);
            Assert.All(results, order => Assert.StartsWith(secondNumber[..^8], order.OrderNumber));
            Assert.Equal(Enumerable.Range(int.Parse(secondNumber[^8..]) + 1, 20),
                results[..^1].Select(order => int.Parse(order.OrderNumber[^8..])).Order());
            output.WriteLine("Veinte capturas concurrentes y un reintento: {0:N0} ms.", concurrent.Elapsed.TotalMilliseconds);

            warehouseParameter.Value = DBNull.Value;
            await configure.ExecuteScalarAsync();
            using var replay = await client.PostAsJsonAsync("/api/commerce/v1/seller-orders", configuredRequest);
            replay.EnsureSuccessStatusCode();
            Assert.Equal(secondOrderId,
                (await replay.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("orderId").GetGuid());
        }
        finally
        {
            warehouseParameter.Value = originalWarehouse;
            await configure.ExecuteScalarAsync();
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT CapturedByUserId,SellerId,PartySiteId
            FROM dbo.Orders
            WHERE OrderId=@OrderId AND BusinessId=@BusinessId;
            SELECT Quantity,UnitPrice,DiscountAmount,DocumentUnitCost,
                   TRY_CONVERT(int,JSON_VALUE(RawPayloadJson,'$.LinePosition'))
            FROM dbo.OrderItems
            WHERE OrderId=@OrderId AND BusinessId=@BusinessId
            ORDER BY TRY_CONVERT(int,JSON_VALUE(RawPayloadJson,'$.LinePosition'));
            SELECT PartySiteId,WarehouseId
            FROM dbo.Orders
            WHERE OrderId=@SecondOrderId AND BusinessId=@BusinessId;
            """;
        command.Parameters.AddWithValue("@OrderId", orderId);
        command.Parameters.AddWithValue("@SecondOrderId", secondOrderId);
        command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(userId, reader.GetGuid(0));
        Assert.True(reader.IsDBNull(1));
        Assert.Equal(partySiteId, reader.GetGuid(2));
        Assert.True(await reader.NextResultAsync());
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1m, reader.GetDecimal(0));
        Assert.Equal(12500m, reader.GetDecimal(1));
        Assert.Equal(0m, reader.GetDecimal(2));
        Assert.Equal(7100m, reader.GetDecimal(3));
        Assert.Equal(1, reader.GetInt32(4));
        Assert.True(await reader.ReadAsync());
        Assert.Equal(2m, reader.GetDecimal(0));
        Assert.Equal(15000m, reader.GetDecimal(1));
        Assert.Equal(1000m, reader.GetDecimal(2));
        Assert.Equal(8200m, reader.GetDecimal(3));
        Assert.Equal(2, reader.GetInt32(4));
        Assert.False(await reader.ReadAsync());
        Assert.True(await reader.NextResultAsync());
        Assert.True(await reader.ReadAsync());
        Assert.Equal(secondaryPartySiteId, reader.GetGuid(0));
        Assert.Equal(fixture.WarehouseId, reader.GetGuid(1));
    }

    [Fact]
    public async Task Seller_order_creation_preserves_the_prices_captured_by_the_shared_resolver()
    {
        var userId = Guid.NewGuid();
        var partyId = Guid.NewGuid();
        var sellerPartyId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var firstProductId = Guid.NewGuid();
        var secondProductId = Guid.NewGuid();
        var taxProfileId = Guid.NewGuid();
        var promotionId = Guid.NewGuid();
        await fixture.EnsureOrdersWarehouseAsync();
        await ExecuteAsync(
            """
            INSERT dbo.AppUsers(
              UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,
              FirstName,LastName,IsActive,CreatedAt)
            VALUES(@UserId,@TenantId,@Username,UPPER(@Username),
              CONCAT(@Username,N'@test.local'),UPPER(CONCAT(@Username,N'@test.local')),
              N'Precio',N'Pedido',1,SYSDATETIMEOFFSET());
            INSERT dbo.Parties(
              PartyId,TenantId,PartyType,DisplayName,CompletionStatus,IsActive,CreatedBy,CreatedAt)
            VALUES
              (@PartyId,@TenantId,N'Organization',N'Cliente precios pedido',
               N'Incomplete',1,@UserId,SYSDATETIMEOFFSET()),
              (@SellerPartyId,@TenantId,N'NaturalPerson',N'Vendedor precios pedido',
               N'Complete',1,@UserId,SYSDATETIMEOFFSET());
            UPDATE dbo.AppUsers SET PartyId=@SellerPartyId WHERE UserId=@UserId;
            INSERT dbo.Customers(CustomerId,PartyId,TenantId,IsActive,CreatedBy,CreatedAt)
            VALUES(@CustomerId,@PartyId,@TenantId,1,@UserId,SYSDATETIMEOFFSET());
            INSERT dbo.CommerceSellers(
              SellerId,TenantId,PartyId,Code,CommissionBasis,CommissionTrigger,IsActive,CreatedAt)
            VALUES(@SellerId,@TenantId,@SellerPartyId,@SellerCode,
              N'SaleAfterTax',N'Sale',1,SYSDATETIMEOFFSET());

            INSERT dbo.TaxProfiles(TaxProfileId,TenantId,Code,Name,Rate,IsActive,CreatedAt)
            VALUES(@TaxProfileId,@TenantId,@TaxCode,N'Sin impuesto pedido',0,1,SYSDATETIMEOFFSET());

            INSERT dbo.Products(
              ProductId,TenantId,ProductCode,Sku,Name,BaseUnitCode,TaxProfileId,
              ManageStock,IsWeighable,IsGenericProduct,IsActive,Source,Currency,CreatedAt)
            VALUES
              (@FirstProductId,@TenantId,@FirstCode,@FirstCode,N'Producto disparador',N'EA',@TaxProfileId,0,0,1,1,0,N'COP',SYSDATETIMEOFFSET()),
              (@SecondProductId,@TenantId,@SecondCode,@SecondCode,N'Producto beneficiado',N'EA',@TaxProfileId,0,0,0,1,0,N'COP',SYSDATETIMEOFFSET());
            INSERT dbo.ProductPrices(
              ProductPriceId,BusinessId,ProductId,Amount,CurrencyCode,ValidFrom,
              RoundingIncrement,RoundingMode,IsActive,CreatedAt)
            VALUES
              (NEWID(),@BusinessId,@FirstProductId,100,N'COP',DATEADD(day,-1,SYSDATETIMEOFFSET()),1,N'Nearest',1,SYSDATETIMEOFFSET()),
              (NEWID(),@BusinessId,@SecondProductId,200,N'COP',DATEADD(day,-1,SYSDATETIMEOFFSET()),1,N'Nearest',1,SYSDATETIMEOFFSET());

            INSERT dbo.Promotions(
              PromotionId,TenantId,Name,IsActive,Priority,IsCombinable,CreatedAt)
            VALUES(@PromotionId,@TenantId,N'Pedido compra A y B al 50',1,100,0,SYSUTCDATETIME());
            INSERT pricing.PromotionBusinessScopes(PromotionId,BusinessId,TenantId)
            VALUES(@PromotionId,@BusinessId,@TenantId);
            INSERT dbo.PromotionConditions(
              PromotionConditionId,PromotionId,TenantId,ItemType,ProductId,MinQuantity,CreatedAt)
            VALUES(NEWID(),@PromotionId,@TenantId,1,@FirstProductId,1,SYSUTCDATETIME());
            INSERT dbo.PromotionBenefits(
              PromotionBenefitId,PromotionId,TenantId,BenefitType,TargetItemType,ProductId,
              DiscountPercentage,AppliesToQuantity,CreatedAt)
            VALUES(NEWID(),@PromotionId,@TenantId,0,1,@SecondProductId,50,1,SYSUTCDATETIME());
            """,
            new("@UserId", userId), new("@TenantId", fixture.TenantId),
            new("@Username", $"seller-price-{userId:N}"), new("@PartyId", partyId),
            new("@SellerPartyId", sellerPartyId), new("@SellerId", sellerId),
            new("@SellerCode", $"SP-{sellerId:N}"[..20]),
            new("@CustomerId", customerId), new("@BusinessId", fixture.BusinessId),
            new("@FirstProductId", firstProductId), new("@SecondProductId", secondProductId),
            new("@FirstCode", $"SP-A-{firstProductId:N}"[..24]),
            new("@SecondCode", $"SP-B-{secondProductId:N}"[..24]),
            new("@TaxProfileId", taxProfileId), new("@TaxCode", $"SO-{taxProfileId:N}"[..32]),
            new("@PromotionId", promotionId));
        var partySiteId = await SeedPrimarySiteAsync(partyId, userId);
        await ExecuteAsync("UPDATE dbo.PartySites SET Phone=N'3001234567' WHERE PartySiteId=@Id;",
            new SqlParameter("@Id", partySiteId));


        using var client = fixture.CreateUserClient(
            userId,
            CommercePermissionCodes.SalesCreate,
            OrderPermissionCodes.Create,
            OrderPermissionCodes.Read,
            OrderPermissionCodes.Recover);
        using var response = await client.PostAsJsonAsync(
            "/api/commerce/v1/seller-orders",
            new
            {
                businessId = fixture.BusinessId,
                warehouseId = fixture.WarehouseId,
                customerId,
                partySiteId,
                routeId = (Guid?)null,
                routeStopId = (Guid?)null,
                capturedOffline = false,
                notes = "Prueba de paridad documental",
                idempotencyKey = Guid.NewGuid().ToString("N"),
                lines = new[]
                {
                    new { productId = firstProductId, description = "Nombre capturado A", quantity = 1m, unitPrice = 111m, discountAmount = 1m, priceSource = "Promotion" },
                    new { productId = secondProductId, description = "Nombre capturado B", quantity = 1m, unitPrice = 99m, discountAmount = 4m, priceSource = "Promotion" }
                }
            });
        Assert.True(response.IsSuccessStatusCode,
            $"El pedido respondió {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        var body = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal(205m, body.GetProperty("total").GetDecimal());
        var orderId = body.GetProperty("orderId").GetGuid();

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ProductId,UnitPrice,ProductNameSnapshot,IsGenericProductSnapshot
            FROM dbo.OrderItems
            WHERE OrderId=@OrderId
            ORDER BY ProductId;
            """;
        command.Parameters.AddWithValue("@OrderId", orderId);
        await using var reader = await command.ExecuteReaderAsync();
        var persistedLines = new Dictionary<Guid, (decimal Price, string Name, bool Generic)>();
        while (await reader.ReadAsync())
            persistedLines.Add(reader.GetGuid(0), (reader.GetDecimal(1), reader.GetString(2), reader.GetBoolean(3)));
        await reader.CloseAsync();
        Assert.Equal((111m, "Nombre capturado A", true), persistedLines[firstProductId]);
        Assert.Equal((99m, "Nombre capturado B", false), persistedLines[secondProductId]);

        await ExecuteAsync("UPDATE dbo.PartySites SET Phone=N'3007654321',AddressLine=N'Dirección modificada' WHERE PartySiteId=@Id;",
            new SqlParameter("@Id", partySiteId));

        using var printResponse = await client.PostAsJsonAsync(
            "/api/commerce/v1/orders/print-batch",
            new OrderPrintBatchRequest([orderId, orderId]));
        printResponse.EnsureSuccessStatusCode();
        var printable = Assert.Single(Assert.IsType<List<OrderPrintDocument>>(
            await printResponse.Content.ReadFromJsonAsync<List<OrderPrintDocument>>()));
        Assert.Equal(orderId, printable.OrderId);
        Assert.Equal(205m, printable.Total);
        Assert.Equal("Cliente precios pedido", printable.CustomerName);
        Assert.Equal("3001234567", printable.CustomerPhone);
        Assert.Contains("Calle de prueba 1", printable.DeliveryAddress);
        foreach (var format in new[] { "Receipt", "HalfLetter", "HalfLegal", "Letter" })
        {
            using var renderedResponse = await client.PostAsJsonAsync(
                "/api/commerce/v1/orders/print-batch/render", new OrderPrintRenderRequest([orderId], format));
            renderedResponse.EnsureSuccessStatusCode();
            var rendered = await renderedResponse.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            var html = rendered.GetProperty("html").GetString()!;
            Assert.Equal(1, rendered.GetProperty("printedCount").GetInt32());
            Assert.Contains("3001234567", html);
            Assert.Contains("Calle de prueba 1", html);
            Assert.DoesNotContain("3007654321", html);
        }

        Assert.Collection(
            printable.Lines.OrderBy(line => line.UnitPrice),
            line =>
            {
                Assert.Equal("Nombre capturado B", line.ProductName);
                Assert.Equal(99m, line.UnitPrice);
                Assert.Equal(4m, line.DiscountAmount);
                Assert.Equal(95m, line.LineTotal);
            },
            line =>
            {
                Assert.Equal("Nombre capturado A", line.ProductName);
                Assert.Equal(111m, line.UnitPrice);
                Assert.Equal(1m, line.DiscountAmount);
                Assert.Equal(110m, line.LineTotal);
            });

        using var missingPrint = await client.PostAsJsonAsync(
            "/api/commerce/v1/orders/print-batch",
            new OrderPrintBatchRequest([orderId, Guid.NewGuid()]));
        Assert.Equal(System.Net.HttpStatusCode.NotFound, missingPrint.StatusCode);

        await using (var deactivate = connection.CreateCommand())
        {
            deactivate.CommandText = """
                UPDATE dbo.Products
                SET IsActive=0,IsGenericProduct=0,Name=N'Nombre posterior del catálogo'
                WHERE ProductId IN (@FirstProductId,@SecondProductId);
                """;
            deactivate.Parameters.AddWithValue("@FirstProductId", firstProductId);
            deactivate.Parameters.AddWithValue("@SecondProductId", secondProductId);
            Assert.Equal(2, await deactivate.ExecuteNonQueryAsync());
        }

        var workSession = await fixture.OpenWorkSessionAsync(client);
        var activeDraft = await OpenDraftAsync(client, workSession.WorkSessionId);
        await RecoverAsync(client, userId, workSession.WorkSessionId, orderId, activeDraft);
        var recovered = await OpenDraftAsync(client, workSession.WorkSessionId);
        Assert.Equal("Prueba de paridad documental",recovered.Observation);
        Assert.Equal(
            ["Nombre capturado A", "Nombre capturado B"],
            recovered.Lines.OrderBy(line => line.Description).Select(line => line.Description));
        Assert.All(recovered.Lines, line => Assert.Equal("EA", line.UnitCode));
        Assert.True(recovered.Lines.Single(line => line.ProductId == firstProductId).AllowsDocumentCostOverride);
        Assert.False(recovered.Lines.Single(line => line.ProductId == secondProductId).AllowsDocumentCostOverride);
    }

    [Fact]
    public async Task Insufficient_seller_order_reserves_sufficient_lines_then_review_completes_only_the_pending_inventory()
    {
        var userId = Guid.NewGuid();
        var customerPartyId = Guid.NewGuid();
        var sellerPartyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var taxProfileId = Guid.NewGuid();
        var firstProductId = Guid.NewGuid();
        var secondProductId = Guid.NewGuid();
        var ordersWarehouseId = await fixture.EnsureOrdersWarehouseAsync();
        await ExecuteAsync(
            """
            DECLARE @CountryId UNIQUEIDENTIFIER=(SELECT TOP(1) CountryId FROM dbo.Countries WHERE IsActive=1 ORDER BY Code);
            INSERT dbo.AppUsers(UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,FirstName,LastName,IsActive,CreatedAt)
            VALUES(@UserId,@TenantId,@Username,UPPER(@Username),CONCAT(@Username,N'@test.local'),UPPER(CONCAT(@Username,N'@test.local')),N'Revisión',N'Pedido',1,SYSDATETIMEOFFSET());
            INSERT dbo.Parties(PartyId,TenantId,PartyType,IdentificationCountryId,IdentificationTypeCode,Identification,NormalizedIdentification,DisplayName,LegalName,CompletionStatus,IsActive,CreatedBy,CreatedAt)
            VALUES
              (@CustomerPartyId,@TenantId,N'Organization',@CountryId,N'31',@CustomerIdentification,@CustomerIdentification,N'Cliente revisión',N'Cliente revisión',N'Complete',1,@UserId,SYSDATETIMEOFFSET()),
              (@SellerPartyId,@TenantId,N'NaturalPerson',NULL,NULL,NULL,NULL,N'Vendedor revisión',N'Vendedor revisión',N'Complete',1,@UserId,SYSDATETIMEOFFSET());
            UPDATE dbo.AppUsers SET PartyId=@SellerPartyId WHERE UserId=@UserId;
            INSERT dbo.Customers(CustomerId,PartyId,TenantId,IsActive,CreatedBy,CreatedAt)
            VALUES(@CustomerId,@CustomerPartyId,@TenantId,1,@UserId,SYSDATETIMEOFFSET());
            INSERT dbo.CommerceSellers(SellerId,TenantId,PartyId,Code,CommissionBasis,CommissionTrigger,IsActive,CreatedAt)
            VALUES(@SellerId,@TenantId,@SellerPartyId,@SellerCode,N'SaleAfterTax',N'Sale',1,SYSDATETIMEOFFSET());
            INSERT dbo.TaxProfiles(TaxProfileId,TenantId,Code,Name,Rate,IsActive,CreatedAt)
            VALUES(@TaxProfileId,@TenantId,@TaxCode,N'IVA revisión',0,1,SYSDATETIMEOFFSET());
            INSERT dbo.Products(ProductId,TenantId,ProductCode,Sku,Name,BaseUnitCode,TaxProfileId,ManageStock,IsWeighable,IsActive,Source,Currency,CreatedAt)
            VALUES
              (@FirstProductId,@TenantId,@FirstCode,@FirstCode,N'Producto suficiente',N'EA',@TaxProfileId,1,0,1,0,N'COP',SYSDATETIMEOFFSET()),
              (@SecondProductId,@TenantId,@SecondCode,@SecondCode,N'Producto insuficiente',N'EA',@TaxProfileId,1,0,1,0,N'COP',SYSDATETIMEOFFSET());
            INSERT dbo.ProductPrices(ProductPriceId,BusinessId,ProductId,Amount,CurrencyCode,ValidFrom,RoundingIncrement,RoundingMode,IsActive,CreatedAt)
            VALUES
              (NEWID(),@BusinessId,@FirstProductId,1000,N'COP',DATEADD(day,-1,SYSDATETIMEOFFSET()),1,N'Nearest',1,SYSDATETIMEOFFSET()),
              (NEWID(),@BusinessId,@SecondProductId,2000,N'COP',DATEADD(day,-1,SYSDATETIMEOFFSET()),1,N'Nearest',1,SYSDATETIMEOFFSET());
            INSERT dbo.InventoryBalances(BusinessId,WarehouseId,ProductId,QuantityOnHand,AverageUnitCost,InventoryValue,LastProcessingSequence,UpdatedAt)
            VALUES
              (@BusinessId,@WarehouseId,@FirstProductId,7,500,3500,0,SYSDATETIMEOFFSET()),
              (@BusinessId,@WarehouseId,@SecondProductId,2,1000,2000,0,SYSDATETIMEOFFSET());
            """,
            new("@UserId", userId), new("@TenantId", fixture.TenantId),
            new("@Username", $"review-{userId:N}"), new("@CustomerPartyId", customerPartyId),
            new("@CustomerIdentification", ServerSliceFixture.UniqueNit(customerId)),
            new("@SellerPartyId", sellerPartyId), new("@CustomerId", customerId),
            new("@SellerId", sellerId), new("@SellerCode", $"RV-{sellerId:N}"[..20]),
            new("@BusinessId", fixture.BusinessId), new("@WarehouseId", fixture.WarehouseId),
            new("@TaxProfileId", taxProfileId), new("@TaxCode", $"RV-{taxProfileId:N}"[..16]),
            new("@FirstProductId", firstProductId), new("@SecondProductId", secondProductId),
            new("@FirstCode", $"RV-A-{firstProductId:N}"[..24]),
            new("@SecondCode", $"RV-B-{secondProductId:N}"[..24]));
        var partySiteId = await SeedPrimarySiteAsync(customerPartyId, userId);

        await ExecuteAsync(
            "UPDATE dbo.Warehouses SET AllowNegativeStockSales=0 WHERE WarehouseId=@WarehouseId;",
            new SqlParameter("@WarehouseId", fixture.WarehouseId));
        try
        {
        using var client = fixture.CreateUserClient(userId,
            OrderPermissionCodes.Read, OrderPermissionCodes.Create, OrderPermissionCodes.Update,
            OrderPermissionCodes.Recover, OrderPermissionCodes.Cancel,
            CommercePermissionCodes.SalesCreate, CommercePermissionCodes.SalesRestartDraft);
        using var create = await client.PostAsJsonAsync("/api/commerce/v1/seller-orders", new
        {
            businessId = fixture.BusinessId,
            warehouseId = fixture.WarehouseId,
            customerId,
            partySiteId,
            capturedOffline = false,
            idempotencyKey = Guid.NewGuid().ToString("N"),
            lines = new[]
            {
                new { productId = firstProductId, quantity = 5m, unitPrice = 1111m, discountAmount = 0m, priceSource = "PriceChannel" },
                new { productId = secondProductId, quantity = 10m, unitPrice = 2222m, discountAmount = 0m, priceSource = "Promotion" },
            },
        });
        Assert.True(create.IsSuccessStatusCode,
            $"El pedido respondió {(int)create.StatusCode}: {await create.Content.ReadAsStringAsync()}");
        var created = await create.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.True(created.GetProperty("requiresReview").GetBoolean());
        Assert.Equal("InReview", created.GetProperty("status").GetString());
        var warning = Assert.Single(created.GetProperty("warnings").EnumerateArray());
        Assert.Contains("Producto insuficiente", warning.GetString(), StringComparison.Ordinal);
        var orderId = created.GetProperty("orderId").GetGuid();
        Assert.Equal((2m, 2m, 5m, 0m), await ReadBalancesAsync(firstProductId, secondProductId, ordersWarehouseId));

        var reviews = Assert.IsType<OrderPage>(await client.GetFromJsonAsync<OrderPage>(
            "/api/commerce/v1/orders?page=1&pageSize=20&status=InReview"));
        Assert.Contains(reviews.Items, order => order.OrderId == orderId && order.Status == "InReview");

        using var detailResponse = await client.GetAsync($"/api/commerce/v1/orders/{orderId:D}");
        Assert.True(detailResponse.IsSuccessStatusCode,
            $"El detalle respondió {(int)detailResponse.StatusCode}: {await detailResponse.Content.ReadAsStringAsync()}");
        var detail = Assert.IsType<OrderDetail>(await detailResponse.Content.ReadFromJsonAsync<OrderDetail>());
        Assert.Equal("InReview", detail.Status);
        var sufficientLine = Assert.Single(detail.Lines, line => line.ProductId == firstProductId);
        Assert.Equal(2m, sufficientLine.QuantityOnHand);
        Assert.Equal(5m, sufficientLine.ReservedQuantity);
        var insufficientLine = Assert.Single(detail.Lines, line => line.ProductId == secondProductId);
        Assert.Equal(2m, insufficientLine.QuantityOnHand);
        Assert.Equal(0m, insufficientLine.ReservedQuantity);

        var workSession = await fixture.OpenWorkSessionAsync(client);
        var draft = await OpenDraftAsync(client, workSession.WorkSessionId);
        await RecoverAsync(client, userId, workSession.WorkSessionId, orderId, draft);
        Assert.Equal((2m, 2m, 5m, 0m),
            await ReadBalancesAsync(firstProductId, secondProductId, ordersWarehouseId));
        var recoveredDraft = await OpenDraftAsync(client, workSession.WorkSessionId);
        Assert.Equal(orderId, recoveredDraft.SourceOrderId);
        Assert.Equal(2, recoveredDraft.Lines.Count);

        using (var stillInReview = await client.PutAsJsonAsync($"/api/commerce/v1/seller-orders/{orderId:D}", new
        {
            customerId,
            partySiteId,
            notes = "Continúa pendiente después de recuperar",
            workSessionId = workSession.WorkSessionId,
            idempotencyKey = Guid.NewGuid().ToString("N"),
            lines = new[]
            {
                new { productId = firstProductId, quantity = 5m, unitPrice = 1111m, discountAmount = 0m, priceSource = "PriceChannel" },
                new { productId = secondProductId, quantity = 10m, unitPrice = 2222m, discountAmount = 0m, priceSource = "Promotion" },
            },
        }))
        {
            Assert.True(stillInReview.IsSuccessStatusCode,
                $"La revisión respondió {(int)stillInReview.StatusCode}: {await stillInReview.Content.ReadAsStringAsync()}");
            var result = await stillInReview.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            Assert.True(result.GetProperty("requiresReview").GetBoolean());
            Assert.Equal("InReview", result.GetProperty("status").GetString());
        }
        Assert.Equal((2m, 2m, 5m, 0m),
            await ReadBalancesAsync(firstProductId, secondProductId, ordersWarehouseId));
        Assert.Empty(await ActiveClaimOrderIdsAsync(userId, workSession.WorkSessionId));

        await ExecuteAsync(
            "UPDATE dbo.Orders SET CapturedByUserId=@OtherUserId WHERE OrderId=@OrderId;",
            new("@OtherUserId", fixture.UserId), new("@OrderId", orderId));
        try
        {
            using var cleanupRequest = new HttpRequestMessage(
                HttpMethod.Post,
                $"/api/commerce/v1/pos/drafts/{recoveredDraft.DraftId:D}/complete-order")
            {
                Content = JsonContent.Create(
                    new CompleteOnlineSalesOrderDraftRequest(orderId, recoveredDraft.Version)),
            };
            cleanupRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
            using var cleanup = await client.SendAsync(cleanupRequest);
            Assert.True(cleanup.IsSuccessStatusCode,
                $"La limpieza respondió {(int)cleanup.StatusCode}: {await cleanup.Content.ReadAsStringAsync()}");
        }
        finally
        {
            await ExecuteAsync(
                "UPDATE dbo.Orders SET CapturedByUserId=@UserId WHERE OrderId=@OrderId;",
                new("@UserId", userId), new("@OrderId", orderId));
        }

        using var readOnly = fixture.CreateUserClient(userId, OrderPermissionCodes.Read);
        using (var forbiddenReview = await readOnly.PutAsJsonAsync($"/api/commerce/v1/seller-orders/{orderId:D}", new
        {
            customerId,
            partySiteId,
            notes = "Sin permiso de revisión",
            idempotencyKey = Guid.NewGuid().ToString("N"),
            lines = new[]
            {
                new { productId = firstProductId, quantity = 5m, unitPrice = 1111m, discountAmount = 0m, priceSource = "PriceChannel" },
                new { productId = secondProductId, quantity = 2m, unitPrice = 2222m, discountAmount = 0m, priceSource = "Promotion" },
            },
        }))
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, forbiddenReview.StatusCode);

        using var reviewer = fixture.CreateUserClient(userId,
            OrderPermissionCodes.Read, OrderPermissionCodes.Review);
        using (var forbiddenChange = await reviewer.PutAsJsonAsync($"/api/commerce/v1/seller-orders/{orderId:D}", new
        {
            customerId,
            partySiteId,
            notes = "Intento de cambiar una línea ya reservada",
            idempotencyKey = Guid.NewGuid().ToString("N"),
            lines = new[]
            {
                new { productId = firstProductId, quantity = 4m, unitPrice = 1111m, discountAmount = 0m, priceSource = "PriceChannel" },
                new { productId = secondProductId, quantity = 2m, unitPrice = 2222m, discountAmount = 0m, priceSource = "Promotion" },
            },
        }))
            Assert.Equal(System.Net.HttpStatusCode.Conflict, forbiddenChange.StatusCode);

        var reviewKey = Guid.NewGuid().ToString("N");
        var reviewRequest = new
        {
            customerId,
            partySiteId,
            notes = "Ajustado a existencia disponible",
            idempotencyKey = reviewKey,
            lines = new[]
            {
                new { productId = firstProductId, quantity = 5m, unitPrice = 1111m, discountAmount = 0m, priceSource = "PriceChannel" },
                new { productId = secondProductId, quantity = 2m, unitPrice = 2222m, discountAmount = 0m, priceSource = "Promotion" },
            },
        };
        using var confirm = await reviewer.PutAsJsonAsync($"/api/commerce/v1/seller-orders/{orderId:D}", reviewRequest);
        confirm.EnsureSuccessStatusCode();
        Assert.Equal((2m, 0m, 5m, 2m), await ReadBalancesAsync(firstProductId, secondProductId, ordersWarehouseId));
        using (var replay = await reviewer.PutAsJsonAsync($"/api/commerce/v1/seller-orders/{orderId:D}", reviewRequest))
            replay.EnsureSuccessStatusCode();
        Assert.Equal((2m, 0m, 5m, 2m), await ReadBalancesAsync(firstProductId, secondProductId, ordersWarehouseId));

        await ExecuteAsync("""
            UPDATE dbo.OrderItems SET UnitPrice=1110.75,LineTotal=5553.75
            WHERE OrderId=@OrderId AND ProductId=@ProductId AND RemovedAt IS NULL;
            """, new("@OrderId", orderId), new("@ProductId", firstProductId));
        using (var reduceAndRemove = await client.PutAsJsonAsync($"/api/commerce/v1/seller-orders/{orderId:D}", new
        {
            customerId,
            partySiteId,
            notes = "Edición completa con devolución a ventas",
            idempotencyKey = Guid.NewGuid().ToString("N"),
            lines = new[]
            {
                new { productId = firstProductId, quantity = 3m, unitPrice = 1110.75m, discountAmount = 0m, priceSource = "PriceChannel" },
            },
        }))
            reduceAndRemove.EnsureSuccessStatusCode();
        var savedOrder = (await client.GetFromJsonAsync<OrderDetail>($"/api/commerce/v1/orders/{orderId:D}"))!;
        var retainedLine = Assert.Single(savedOrder.Lines);
        Assert.Equal(1_110.75m, retainedLine.UnitPrice);
        Assert.Equal(3_332.25m, retainedLine.LineTotal);
        Assert.Equal((4m, 2m, 3m, 0m), await ReadBalancesAsync(firstProductId, secondProductId, ordersWarehouseId));

        using (var increaseAndAdd = await client.PutAsJsonAsync($"/api/commerce/v1/seller-orders/{orderId:D}", new
        {
            customerId,
            partySiteId,
            notes = "Edición completa con reserva incremental y producto agregado",
            idempotencyKey = Guid.NewGuid().ToString("N"),
            lines = new[]
            {
                new { productId = firstProductId, quantity = 6m, unitPrice = 1111m, discountAmount = 0m, priceSource = "PriceChannel" },
                new { productId = secondProductId, quantity = 1m, unitPrice = 2222m, discountAmount = 0m, priceSource = "Promotion" },
            },
        }))
            increaseAndAdd.EnsureSuccessStatusCode();
        Assert.Equal((1m, 1m, 6m, 1m), await ReadBalancesAsync(firstProductId, secondProductId, ordersWarehouseId));
        var expandedDetail = Assert.IsType<OrderDetail>(
            await client.GetFromJsonAsync<OrderDetail>($"/api/commerce/v1/orders/{orderId:D}"));
        Assert.Equal(2, expandedDetail.Lines.Count);
        Assert.Contains(expandedDetail.Lines, line => line.ProductId == secondProductId && line.Quantity == 1m);

        var noInventoryChangeKey = Guid.NewGuid().ToString("N");
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        using var noInventoryChange = await client.PutAsJsonAsync(
            $"/api/commerce/v1/seller-orders/{orderId:D}", new
            {
                customerId,
                partySiteId,
                notes = "Edición de datos sin cambio de reserva",
                idempotencyKey = noInventoryChangeKey,
                lines = new[]
                {
                    new { productId = firstProductId, quantity = 6m, unitPrice = 1111m, discountAmount = 0m, priceSource = "PriceChannel" },
                    new { productId = secondProductId, quantity = 1m, unitPrice = 2222m, discountAmount = 0m, priceSource = "Promotion" },
                },
            });
        stopwatch.Stop();
        noInventoryChange.EnsureSuccessStatusCode();
        Assert.True(
            stopwatch.Elapsed < TimeSpan.FromSeconds(1),
            $"Actualizar un pedido sin cambios de reserva tomó {stopwatch.Elapsed.TotalMilliseconds:N0} ms.");
        Assert.Equal(0, await CountInventoryOperationsAsync(noInventoryChangeKey));

        using var createForRemoval = await client.PostAsJsonAsync("/api/commerce/v1/seller-orders", new
        {
            businessId = fixture.BusinessId,
            warehouseId = fixture.WarehouseId,
            customerId,
            partySiteId,
            capturedOffline = false,
            idempotencyKey = Guid.NewGuid().ToString("N"),
            lines = new[]
            {
                new { productId = firstProductId, quantity = 1m, unitPrice = 1111m, discountAmount = 0m, priceSource = "PriceChannel" },
                new { productId = secondProductId, quantity = 10m, unitPrice = 2222m, discountAmount = 0m, priceSource = "Promotion" },
            },
        });
        createForRemoval.EnsureSuccessStatusCode();
        var removalReview = await createForRemoval.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal("InReview", removalReview.GetProperty("status").GetString());
        var removalOrderId = removalReview.GetProperty("orderId").GetGuid();
        Assert.Equal((0m, 1m, 7m, 1m), await ReadBalancesAsync(firstProductId, secondProductId, ordersWarehouseId));

        using (var removePendingLine = await reviewer.PutAsJsonAsync($"/api/commerce/v1/seller-orders/{removalOrderId:D}", new
        {
            customerId,
            partySiteId,
            notes = "Línea faltante eliminada durante revisión",
            idempotencyKey = Guid.NewGuid().ToString("N"),
            lines = new[]
            {
                new { productId = firstProductId, quantity = 1m, unitPrice = 999999m, discountAmount = 0m, priceSource = "Manipulated" },
            },
        }))
            removePendingLine.EnsureSuccessStatusCode();
        Assert.Equal((0m, 1m, 7m, 1m), await ReadBalancesAsync(firstProductId, secondProductId, ordersWarehouseId));

        using var removedDetailResponse = await client.GetAsync($"/api/commerce/v1/orders/{removalOrderId:D}");
        removedDetailResponse.EnsureSuccessStatusCode();
        var removedDetail = Assert.IsType<OrderDetail>(await removedDetailResponse.Content.ReadFromJsonAsync<OrderDetail>());
        var preservedLine = Assert.Single(removedDetail.Lines);
        Assert.Equal(firstProductId, preservedLine.ProductId);
        Assert.Equal(1111m, preservedLine.UnitPrice);

        await ExecuteAsync(
            "UPDATE dbo.Warehouses SET AllowNegativeStockSales=1 WHERE WarehouseId=@WarehouseId;",
            new SqlParameter("@WarehouseId", fixture.WarehouseId));
        try
        {
            using var negativeCreate = await client.PostAsJsonAsync(
                "/api/commerce/v1/seller-orders", new
                {
                    businessId = fixture.BusinessId,
                    warehouseId = fixture.WarehouseId,
                    customerId,
                    partySiteId,
                    capturedOffline = false,
                    idempotencyKey = Guid.NewGuid().ToString("N"),
                    lines = new[]
                    {
                        new { productId = secondProductId, quantity = 9m, unitPrice = 2222m, discountAmount = 0m, priceSource = "Captured" },
                    },
                });
            negativeCreate.EnsureSuccessStatusCode();
            var negativeOrder = await negativeCreate.Content
                .ReadFromJsonAsync<System.Text.Json.JsonElement>();
            Assert.False(negativeOrder.GetProperty("requiresReview").GetBoolean());
            Assert.Equal("Confirmed", negativeOrder.GetProperty("status").GetString());
            var balances = await ReadBalancesAsync(
                firstProductId, secondProductId, ordersWarehouseId);
            Assert.Equal(-8m, balances.SecondSource);
            Assert.Equal(10m, balances.SecondReserved);

            var negativeId = negativeOrder.GetProperty("orderId").GetGuid();
            var emptyDraft = await OpenDraftAsync(client, workSession.WorkSessionId);
            await RecoverAsync(client, userId, workSession.WorkSessionId, negativeId, emptyDraft);
            var occupied = await OpenDraftAsync(client, workSession.WorkSessionId);
            Assert.Equal(negativeId, occupied.SourceOrderId);
            var change = new
            {
                customerId,
                partySiteId,
                workSessionId = workSession.WorkSessionId,
                orderRecoveryClaimId = Assert.IsType<Guid>(occupied.OrderRecoveryClaimId),
                idempotencyKey = Guid.NewGuid().ToString("N"),
                lines = new[]
                {
                    new { productId = secondProductId, quantity = 10m, unitPrice = 2222m, discountAmount = 0m, priceSource = "Captured" }
                }
            };
            var path = $"/api/commerce/v1/seller-orders/{negativeId:D}";
            using (var denied = await reviewer.PutAsJsonAsync(path, change))
            {
                Assert.Equal(System.Net.HttpStatusCode.Forbidden, denied.StatusCode);
                Assert.Contains("Editar pedidos", await denied.Content.ReadAsStringAsync());
            }
            Assert.Equal(balances, await ReadBalancesAsync(firstProductId, secondProductId, ordersWarehouseId));
            Assert.Contains(negativeId, await ActiveClaimOrderIdsAsync(userId, workSession.WorkSessionId));
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var saved = await client.PutAsJsonAsync(path, change);
                Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
                var result = await saved.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
                Assert.Equal(negativeId, result.GetProperty("orderId").GetGuid());
                Assert.Equal("Confirmed", result.GetProperty("status").GetString());
                Assert.False(result.GetProperty("requiresReview").GetBoolean());
                var afterSave = await ReadBalancesAsync(firstProductId, secondProductId, ordersWarehouseId);
                Assert.Equal(-9m, afterSave.SecondSource);
                Assert.Equal(11m, afterSave.SecondReserved);
            }
            Assert.Empty(await ActiveClaimOrderIdsAsync(userId, workSession.WorkSessionId));
            using var finish = new HttpRequestMessage(HttpMethod.Post,
                $"/api/commerce/v1/pos/drafts/{occupied.DraftId:D}/complete-order")
            {
                Content = JsonContent.Create(new CompleteOnlineSalesOrderDraftRequest(negativeId, occupied.Version))
            };
            finish.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
            using var completed = await client.SendAsync(finish);
            Assert.True(completed.IsSuccessStatusCode, await completed.Content.ReadAsStringAsync());
        }
        finally
        {
            await ExecuteAsync(
                "UPDATE dbo.Warehouses SET AllowNegativeStockSales=0 WHERE WarehouseId=@WarehouseId;",
                new SqlParameter("@WarehouseId", fixture.WarehouseId));
        }

        using (var forbiddenCancel = await readOnly.PostAsJsonAsync(
            $"/api/commerce/v1/orders/{orderId:D}/cancel",
            new CancelOrderRequest("Sin permiso")))
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, forbiddenCancel.StatusCode);

        var cancelKey = Guid.NewGuid().ToString("N");
        using (var cancelRequest = new HttpRequestMessage(
            HttpMethod.Post, $"/api/commerce/v1/orders/{orderId:D}/cancel")
        {
            Content = JsonContent.Create(new CancelOrderRequest("Pedido eliminado desde la bandeja.")),
        })
        {
            cancelRequest.Headers.Add("Idempotency-Key", cancelKey);
            using var cancelled = await client.SendAsync(cancelRequest);
            Assert.True(
                cancelled.IsSuccessStatusCode,
                $"La cancelación respondió {(int)cancelled.StatusCode}: {await cancelled.Content.ReadAsStringAsync()}");
            var result = await cancelled.Content.ReadFromJsonAsync<CancelOrderResponse>();
            Assert.Equal("Cancelled", result!.Status);
            Assert.False(result.IsReplay);
        }
        Assert.Equal((6m, -8m, 1m, 10m),
            await ReadBalancesAsync(firstProductId, secondProductId, ordersWarehouseId));
        using (var replayRequest = new HttpRequestMessage(
            HttpMethod.Post, $"/api/commerce/v1/orders/{orderId:D}/cancel")
        {
            Content = JsonContent.Create(new CancelOrderRequest("Pedido eliminado desde la bandeja.")),
        })
        {
            replayRequest.Headers.Add("Idempotency-Key", cancelKey);
            using var replay = await client.SendAsync(replayRequest);
            replay.EnsureSuccessStatusCode();
            Assert.True((await replay.Content.ReadFromJsonAsync<CancelOrderResponse>())!.IsReplay);
        }
        Assert.Equal((6m, -8m, 1m, 10m),
            await ReadBalancesAsync(firstProductId, secondProductId, ordersWarehouseId));

        var activeForRemoval = await OpenDraftAsync(client, workSession.WorkSessionId);
        await RecoverAsync(
            client, userId, workSession.WorkSessionId, removalOrderId, activeForRemoval);
        var recoveredForRemoval = await OpenDraftAsync(client, workSession.WorkSessionId);
        // Positive balance and a fully reserved line: the same permission check applies.
        using (var deniedPositive = await reviewer.PutAsJsonAsync($"/api/commerce/v1/seller-orders/{removalOrderId:D}", new
        {
            customerId,
            partySiteId,
            workSessionId = workSession.WorkSessionId,
            orderRecoveryClaimId = recoveredForRemoval.OrderRecoveryClaimId,
            idempotencyKey = Guid.NewGuid().ToString("N"),
            lines = new[] { new { productId = firstProductId, quantity = 2m, unitPrice = 1111m } }
        }))
        {
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, deniedPositive.StatusCode);
            Assert.Contains("Editar pedidos", await deniedPositive.Content.ReadAsStringAsync());
        }
        Assert.Equal((6m, -8m, 1m, 10m),
            await ReadBalancesAsync(firstProductId, secondProductId, ordersWarehouseId));
        using var resetRequester = fixture.CreateUserClient(
            userId,
            CommercePermissionCodes.SalesCreate);
        using var approvalCreation = await resetRequester.PostAsJsonAsync(
            "/api/commerce/v1/pos/approvals/",
            new CreatePosApprovalRequest(
                fixture.BusinessId,
                fixture.DeviceId,
                workSession.WorkSessionId,
                recoveredForRemoval.DraftId,
                null,
                CommercePermissionCodes.SalesRestartDraft,
                "{\"action\":\"RestartRecoveredOrder\"}"));
        approvalCreation.EnsureSuccessStatusCode();
        var restartApproval = Assert.IsType<PosApprovalRequestView>(
            await approvalCreation.Content.ReadFromJsonAsync<PosApprovalRequestView>());
        using var approver = fixture.CreateAdminClient(
            CommercePermissionCodes.SalesRestartDraft,
            CommercePermissionCodes.PosApprovalsRead,
            CommercePermissionCodes.PosApprovalsAuthorize);
        using var approvalDecision = await approver.PostAsJsonAsync(
            $"/api/commerce/v1/pos/approvals/{restartApproval.ApprovalRequestId:D}/decision",
            new DecidePosApprovalRequest(true));
        approvalDecision.EnsureSuccessStatusCode();
        using (var resetRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/commerce/v1/pos/drafts/{recoveredForRemoval.DraftId:D}/reset")
        {
            Content = JsonContent.Create(
                new ResetOnlineSalesDraftRequest(recoveredForRemoval.Version)),
        })
        {
            var operationId = Guid.NewGuid();
            resetRequest.Headers.Add("Idempotency-Key", operationId.ToString("D"));
            resetRequest.Headers.Add(
                "X-Auraly-Approval-Id",
                restartApproval.ApprovalRequestId.ToString("D"));
            using var reset = await resetRequester.SendAsync(resetRequest);
            Assert.True(reset.IsSuccessStatusCode,
                $"El reinicio respondió {(int)reset.StatusCode}: {await reset.Content.ReadAsStringAsync()}");
        }
        Assert.Equal((7m, -8m, 0m, 10m),
            await ReadBalancesAsync(firstProductId, secondProductId, ordersWarehouseId));
        var cancelledRecovered = Assert.IsType<OrderDetail>(
            await client.GetFromJsonAsync<OrderDetail>(
                $"/api/commerce/v1/orders/{removalOrderId:D}"));
        Assert.Equal("Cancelled", cancelledRecovered.Status);
        using var createForInvoice = await client.PostAsJsonAsync("/api/commerce/v1/seller-orders", new
        {
            businessId = fixture.BusinessId,
            warehouseId = fixture.WarehouseId,
            customerId,
            partySiteId,
            capturedOffline = false,
            idempotencyKey = Guid.NewGuid().ToString("N"),
            lines = new[]
            {
                new { productId = firstProductId, quantity = 1m, unitPrice = 1111m, discountAmount = 0m, priceSource = "PriceChannel" },
            },
        });
        createForInvoice.EnsureSuccessStatusCode();
        var invoiceOrder = await createForInvoice.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal("Confirmed", invoiceOrder.GetProperty("status").GetString());
        var invoiceOrderId = invoiceOrder.GetProperty("orderId").GetGuid();
        var cleanDraft = await OpenDraftAsync(client, workSession.WorkSessionId);
        await RecoverAsync(client, userId, workSession.WorkSessionId, invoiceOrderId, cleanDraft);
        var recoveredForInvoice = await OpenDraftAsync(client, workSession.WorkSessionId);
        Assert.Equal(invoiceOrderId, recoveredForInvoice.SourceOrderId);
        await ExecuteAsync(
            "UPDATE dbo.Products SET IsActive=0 WHERE ProductId=@ProductId;",
            new SqlParameter("@ProductId", firstProductId));
        using (var invoiceRequest = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/commerce/v1/pos/drafts/{recoveredForInvoice.DraftId:D}/complete")
        {
            Content = JsonContent.Create(new CompleteOnlineSalesDraftRequest(
                recoveredForInvoice.Version,
                [new OnlineSalesPayment(
                    "Cash",
                    recoveredForInvoice.PayableAmount,
                    null,
                    RoundingAdjustment: PosPaymentRoundingPolicy.Adjustment(
                        recoveredForInvoice.PayableAmount))], CostCenterId: fixture.BusinessId)),
        })
        {
            invoiceRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
            using var invoiced = await client.SendAsync(invoiceRequest);
            Assert.True(invoiced.IsSuccessStatusCode,
                $"La facturación respondió {(int)invoiced.StatusCode}: {await invoiced.Content.ReadAsStringAsync()}");
        }
        var invoicedDetail = Assert.IsType<OrderDetail>(
            await client.GetFromJsonAsync<OrderDetail>($"/api/commerce/v1/orders/{invoiceOrderId:D}"));
        Assert.Equal("Invoiced", invoicedDetail.Status);
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.OrderInvoiceLinks WHERE OrderId=@OrderId;",
            new SqlParameter("@OrderId", invoiceOrderId)));
        Assert.Equal(1, await ScalarAsync<int>(
            """
            SELECT COUNT(*) FROM dbo.OrderInvoiceLinks link
            JOIN dbo.SalesDocuments document ON document.DocumentId=link.DocumentId
            JOIN dbo.DocumentProcessingJobs job
              ON job.DocumentId=document.DocumentId AND job.DocumentType=document.DocumentType
            WHERE link.OrderId=@OrderId AND document.ProcessingStatus=N'Completed'
              AND job.Status=N'Completed';
            """,
            new SqlParameter("@OrderId", invoiceOrderId)));

        async Task<(decimal FirstSource, decimal SecondSource, decimal FirstReserved, decimal SecondReserved)> ReadBalancesAsync(
            Guid first, Guid second, Guid reservedWarehouse)
        {
            await using var connection = new SqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT
                  COALESCE((SELECT QuantityOnHand FROM dbo.InventoryBalances WHERE BusinessId=@BusinessId AND WarehouseId=@SourceWarehouseId AND ProductId=@FirstProductId),0),
                  COALESCE((SELECT QuantityOnHand FROM dbo.InventoryBalances WHERE BusinessId=@BusinessId AND WarehouseId=@SourceWarehouseId AND ProductId=@SecondProductId),0),
                  COALESCE((SELECT QuantityOnHand FROM dbo.InventoryBalances WHERE BusinessId=@BusinessId AND WarehouseId=@ReservedWarehouseId AND ProductId=@FirstProductId),0),
                  COALESCE((SELECT QuantityOnHand FROM dbo.InventoryBalances WHERE BusinessId=@BusinessId AND WarehouseId=@ReservedWarehouseId AND ProductId=@SecondProductId),0);
                """;
            command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            command.Parameters.AddWithValue("@SourceWarehouseId", fixture.WarehouseId);
            command.Parameters.AddWithValue("@ReservedWarehouseId", reservedWarehouse);
            command.Parameters.AddWithValue("@FirstProductId", first);
            command.Parameters.AddWithValue("@SecondProductId", second);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return (reader.GetDecimal(0), reader.GetDecimal(1), reader.GetDecimal(2), reader.GetDecimal(3));
        }
        }
        finally
        {
            await ExecuteAsync(
                "UPDATE dbo.Warehouses SET AllowNegativeStockSales=1 WHERE WarehouseId=@WarehouseId;",
                new SqlParameter("@WarehouseId", fixture.WarehouseId));
        }
    }

    [Fact]
    public async Task Linked_inventory_family_is_allocated_in_parent_units_and_review_moves_only_the_pending_quantity()
    {
        var userId = Guid.NewGuid();
        var partyId = Guid.NewGuid();
        var sellerPartyId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var taxProfileId = Guid.NewGuid();
        var parentProductId = Guid.NewGuid();
        var childProductId = Guid.NewGuid();
        var ordersWarehouseId = await fixture.EnsureOrdersWarehouseAsync();
        await ExecuteAsync(
            """
            INSERT dbo.AppUsers(UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,FirstName,LastName,IsActive,CreatedAt)
            VALUES(@UserId,@TenantId,@Username,UPPER(@Username),CONCAT(@Username,N'@test.local'),UPPER(CONCAT(@Username,N'@test.local')),N'Familia',N'Inventario',1,SYSDATETIMEOFFSET());
            INSERT dbo.Parties(PartyId,TenantId,PartyType,DisplayName,CompletionStatus,IsActive,CreatedBy,CreatedAt)
            VALUES
              (@PartyId,@TenantId,N'Organization',N'Cliente familia inventario',N'Incomplete',1,@UserId,SYSDATETIMEOFFSET()),
              (@SellerPartyId,@TenantId,N'NaturalPerson',N'Vendedor familia inventario',N'Complete',1,@UserId,SYSDATETIMEOFFSET());
            UPDATE dbo.AppUsers SET PartyId=@SellerPartyId WHERE UserId=@UserId;
            INSERT dbo.Customers(CustomerId,PartyId,TenantId,IsActive,CreatedBy,CreatedAt)
            VALUES(@CustomerId,@PartyId,@TenantId,1,@UserId,SYSDATETIMEOFFSET());
            INSERT dbo.CommerceSellers(SellerId,TenantId,PartyId,Code,CommissionBasis,CommissionTrigger,IsActive,CreatedAt)
            VALUES(@SellerId,@TenantId,@SellerPartyId,@SellerCode,N'SaleAfterTax',N'Sale',1,SYSDATETIMEOFFSET());
            INSERT dbo.TaxProfiles(TaxProfileId,TenantId,Code,Name,Rate,IsActive,CreatedAt)
            VALUES(@TaxProfileId,@TenantId,@TaxCode,N'Sin impuesto familia',0,1,SYSDATETIMEOFFSET());
            INSERT dbo.Products(ProductId,TenantId,ProductCode,Sku,Name,BaseUnitCode,TaxProfileId,ManageStock,IsWeighable,IsActive,Source,Currency,CreatedAt)
            VALUES
              (@ParentProductId,@TenantId,@ParentCode,@ParentCode,N'Unidad padre',N'EA',@TaxProfileId,1,0,1,0,N'COP',SYSDATETIMEOFFSET()),
              (@ChildProductId,@TenantId,@ChildCode,@ChildCode,N'Media unidad',N'EA',@TaxProfileId,0,0,1,0,N'COP',SYSDATETIMEOFFSET());
            INSERT dbo.ProductLinks(ProductLinkId,TenantId,ChildProductId,ParentProductId,InventoryFactor,SharesInventory,SharesPrice,AllowsConversion,IsActive,CreatedAt)
            VALUES(NEWID(),@TenantId,@ChildProductId,@ParentProductId,0.5,1,0,0,1,SYSDATETIMEOFFSET());
            INSERT dbo.ProductPrices(ProductPriceId,BusinessId,ProductId,Amount,CurrencyCode,ValidFrom,RoundingIncrement,RoundingMode,IsActive,CreatedAt)
            VALUES
              (NEWID(),@BusinessId,@ParentProductId,1000,N'COP',DATEADD(day,-1,SYSDATETIMEOFFSET()),1,N'Nearest',1,SYSDATETIMEOFFSET()),
              (NEWID(),@BusinessId,@ChildProductId,550,N'COP',DATEADD(day,-1,SYSDATETIMEOFFSET()),1,N'Nearest',1,SYSDATETIMEOFFSET());
            INSERT dbo.InventoryBalances(BusinessId,WarehouseId,ProductId,QuantityOnHand,AverageUnitCost,InventoryValue,LastProcessingSequence,UpdatedAt)
            VALUES(@BusinessId,@WarehouseId,@ParentProductId,5,400,2000,0,SYSDATETIMEOFFSET());
            """,
            new("@UserId", userId), new("@TenantId", fixture.TenantId),
            new("@Username", $"inventory-family-{userId:N}"), new("@PartyId", partyId),
            new("@SellerPartyId", sellerPartyId), new("@SellerId", sellerId),
            new("@SellerCode", $"IF-{sellerId:N}"[..20]),
            new("@CustomerId", customerId), new("@BusinessId", fixture.BusinessId),
            new("@WarehouseId", fixture.WarehouseId), new("@TaxProfileId", taxProfileId),
            new("@TaxCode", $"IF-{taxProfileId:N}"[..12]),
            new("@ParentProductId", parentProductId), new("@ChildProductId", childProductId),
            new("@ParentCode", $"IF-P-{parentProductId:N}"[..16]),
            new("@ChildCode", $"IF-C-{childProductId:N}"[..16]));
        var partySiteId = await SeedPrimarySiteAsync(partyId, userId);

        await ExecuteAsync(
            "UPDATE dbo.Warehouses SET AllowNegativeStockSales=0 WHERE WarehouseId=@WarehouseId;",
            new SqlParameter("@WarehouseId", fixture.WarehouseId));
        try
        {
        using var client = fixture.CreateUserClient(userId,
            OrderPermissionCodes.Read, OrderPermissionCodes.Create, OrderPermissionCodes.Review);
        using var create = await client.PostAsJsonAsync("/api/commerce/v1/seller-orders", new
        {
            businessId = fixture.BusinessId,
            warehouseId = fixture.WarehouseId,
            customerId,
            partySiteId,
            capturedOffline = false,
            idempotencyKey = Guid.NewGuid().ToString("N"),
            lines = new[]
            {
                new { productId = childProductId, quantity = 8m, unitPrice = 550m, discountAmount = 0m, priceSource = "Captured" },
                new { productId = parentProductId, quantity = 3m, unitPrice = 1000m, discountAmount = 0m, priceSource = "Captured" },
            },
        });
        Assert.True(create.IsSuccessStatusCode,
            $"El pedido vinculado respondió {(int)create.StatusCode}: {await create.Content.ReadAsStringAsync()}");
        var created = await create.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal("InReview", created.GetProperty("status").GetString());
        var orderId = created.GetProperty("orderId").GetGuid();
        Assert.Equal((1m, 4m), await ReadParentBalancesAsync());

        var detail = Assert.IsType<OrderDetail>(await client.GetFromJsonAsync<OrderDetail>(
            $"/api/commerce/v1/orders/{orderId:D}"));
        Assert.Equal(8m, Assert.Single(detail.Lines, line => line.ProductId == childProductId).ReservedQuantity);
        Assert.Equal(0m, Assert.Single(detail.Lines, line => line.ProductId == parentProductId).ReservedQuantity);

        using var review = await client.PutAsJsonAsync($"/api/commerce/v1/seller-orders/{orderId:D}", new
        {
            customerId,
            partySiteId,
            notes = "Cantidad padre ajustada a la existencia restante",
            idempotencyKey = Guid.NewGuid().ToString("N"),
            lines = new[]
            {
                new { productId = childProductId, quantity = 8m, unitPrice = 550m, discountAmount = 0m, priceSource = "Captured" },
                new { productId = parentProductId, quantity = 1m, unitPrice = 1000m, discountAmount = 0m, priceSource = "Captured" },
            },
        });
        Assert.True(review.IsSuccessStatusCode,
            $"La revisión vinculada respondió {(int)review.StatusCode}: {await review.Content.ReadAsStringAsync()}");
        var reviewed = await review.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal("Confirmed", reviewed.GetProperty("status").GetString());
        Assert.Equal((0m, 5m), await ReadParentBalancesAsync());

        async Task<(decimal Sales, decimal Orders)> ReadParentBalancesAsync()
        {
            await using var connection = new SqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT
                  COALESCE((SELECT QuantityOnHand FROM dbo.InventoryBalances WHERE BusinessId=@BusinessId AND WarehouseId=@SalesWarehouseId AND ProductId=@ProductId),0),
                  COALESCE((SELECT QuantityOnHand FROM dbo.InventoryBalances WHERE BusinessId=@BusinessId AND WarehouseId=@OrdersWarehouseId AND ProductId=@ProductId),0);
                """;
            command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            command.Parameters.AddWithValue("@SalesWarehouseId", fixture.WarehouseId);
            command.Parameters.AddWithValue("@OrdersWarehouseId", ordersWarehouseId);
            command.Parameters.AddWithValue("@ProductId", parentProductId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return (reader.GetDecimal(0), reader.GetDecimal(1));
        }
        }
        finally
        {
            await ExecuteAsync(
                "UPDATE dbo.Warehouses SET AllowNegativeStockSales=1 WHERE WarehouseId=@WarehouseId;",
                new SqlParameter("@WarehouseId", fixture.WarehouseId));
        }
    }

    [Fact]
    public async Task Seller_route_can_list_todays_orders_and_open_detail_with_legacy_non_json_attributes()
    {
        var orderId = Guid.NewGuid();
        var customerPartyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var orderNumber = $"PED-RUTA-{orderId:N}";
        await ExecuteAsync(
            """
            INSERT dbo.Parties(
              PartyId,TenantId,PartyType,DisplayName,CompletionStatus,
              IsActive,CreatedBy,CreatedAt)
            VALUES(
              @PartyId,@TenantId,N'Organization',N'Cliente de ruta',N'Incomplete',
              1,@UserId,SYSDATETIMEOFFSET());
            INSERT dbo.Customers(
              CustomerId,PartyId,TenantId,IsActive,CreatedBy,CreatedAt)
            VALUES(
              @CustomerId,@PartyId,@TenantId,1,@UserId,SYSDATETIMEOFFSET());
            """,
            new("@PartyId", customerPartyId),
            new("@CustomerId", customerId),
            new("@TenantId", fixture.TenantId),
            new("@BusinessId", fixture.BusinessId),
            new("@UserId", fixture.UserId));
        var partySiteId = await SeedPrimarySiteAsync(customerPartyId, fixture.UserId);
        await ExecuteAsync(
            """
            INSERT dbo.Orders(
              OrderId,BusinessId,Source,FulfillmentMode,Status,CustomerId,PartySiteId,
              WarehouseId,CapturedByUserId,CustomerNameSnapshot,Currency,
              Subtotal,DiscountTotal,Total,CustomerConfirmed,
              ExternalDocumentNumber,CustomAttributesJson,CreatedAt)
            VALUES(
              @OrderId,@BusinessId,1,0,3,@CustomerId,@PartySiteId,
              @WarehouseId,@UserId,N'Cliente de ruta',N'COP',
              12500,0,12500,1,@OrderNumber,
              N'<!doctype html><meta name="viewport" content="width=device-width"><h1>legacy</h1>',
              SYSUTCDATETIME());

            INSERT dbo.OrderItems(
              OrderItemId,OrderId,BusinessId,ProductId,Sku,ProductCodeSnapshot,
              ProductNameSnapshot,UnitCodeSnapshot,Quantity,UnitPrice,
              DocumentUnitCost,DiscountAmount,LineTotal,CreatedAt)
            VALUES(
              NEWID(),@OrderId,@BusinessId,@ProductId,N'P-RUTA',N'P-RUTA',
              N'Producto tomado en ruta',N'EA',1,12500,6000,0,12500,SYSUTCDATETIME());
            """,
            new("@OrderId", orderId),
            new("@BusinessId", fixture.BusinessId),
            new("@CustomerId", customerId),
            new("@PartySiteId", partySiteId),
            new("@WarehouseId", fixture.WarehouseId),
            new("@UserId", fixture.UserId),
            new("@OrderNumber", orderNumber),
            new("@ProductId", fixture.ProductId));

        using var client = fixture.CreateAdminClient(OrderPermissionCodes.Read);
        using (var response = await client.GetAsync(
                   $"/api/commerce/v1/orders?page=1&pageSize=100&source=1&warehouseId={fixture.WarehouseId:D}&onlyMine=true&createdFrom=2020-01-01T00:00:00Z&createdTo=2035-01-01T00:00:00Z"))
        {
            Assert.True(response.IsSuccessStatusCode,
                $"La pestaña Pedidos respondió {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
            var page = Assert.IsType<OrderPage>(await response.Content.ReadFromJsonAsync<OrderPage>());
            Assert.Contains(page.Items, item => item.OrderId == orderId && item.OrderNumber == orderNumber);
        }

        using (var response = await client.GetAsync($"/api/commerce/v1/orders/{orderId:D}"))
        {
            Assert.True(response.IsSuccessStatusCode,
                $"El detalle respondió {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
            var detail = Assert.IsType<OrderDetail>(await response.Content.ReadFromJsonAsync<OrderDetail>());
            Assert.Equal(orderId, detail.OrderId);
            Assert.Equal("Producto tomado en ruta", Assert.Single(detail.Lines).ProductName);
        }
    }

    [Fact]
    public async Task Recovered_order_can_change_customer_and_site_then_invoice_to_the_same_receivable_site()
    {
        var userId = Guid.NewGuid();
        var customerPartyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var updatedCustomerPartyId = Guid.NewGuid();
        var updatedCustomerId = Guid.NewGuid();
        var partySiteId = Guid.NewGuid();
        var updatedPartySiteId = Guid.NewGuid();
        var sellerPartyId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var ordersWarehouseId = await fixture.EnsureOrdersWarehouseAsync();
        var attributes = System.Text.Json.JsonSerializer.Serialize(new
        {
            WarehouseId = fixture.WarehouseId,
            ordersWarehouseId,
            createdBy = userId,
        });
        await ExecuteAsync(
            """
            DECLARE @CountryId UNIQUEIDENTIFIER,
                    @DivisionId UNIQUEIDENTIFIER,
                    @CityId UNIQUEIDENTIFIER;
            SELECT TOP(1)
              @CountryId=country.CountryId,
              @DivisionId=division.AdministrativeDivisionId,
              @CityId=city.CityId
            FROM dbo.Cities city
            JOIN dbo.AdministrativeDivisions division
              ON division.AdministrativeDivisionId=city.AdministrativeDivisionId
            JOIN dbo.Countries country ON country.CountryId=division.CountryId
            WHERE city.IsActive=1 AND division.IsActive=1 AND country.IsActive=1;

            INSERT dbo.AppUsers(
              UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,
              FirstName,LastName,IsActive,CreatedAt)
            VALUES(
              @UserId,@TenantId,@Username,UPPER(@Username),
              CONCAT(@Username,N'@test.local'),UPPER(CONCAT(@Username,N'@test.local')),
              N'Edición',N'Pedido',1,SYSDATETIMEOFFSET());

            INSERT dbo.Parties(
              PartyId,TenantId,PartyType,IdentificationCountryId,
              IdentificationTypeCode,Identification,NormalizedIdentification,
              DisplayName,LegalName,CompletionStatus,
              IsActive,CreatedBy,CreatedAt)
            VALUES
              (@PartyId,@TenantId,N'Organization',@CountryId,N'31',N'900100200',N'900100200',
               N'Cliente edición',N'Cliente edición',N'Complete',1,@UserId,SYSDATETIMEOFFSET()),
              (@UpdatedPartyId,@TenantId,N'Organization',@CountryId,N'31',N'900100201',N'900100201',
               N'Cliente actualizado',N'Cliente actualizado',N'Complete',1,@UserId,SYSDATETIMEOFFSET()),
              (@SellerPartyId,@TenantId,N'NaturalPerson',NULL,NULL,NULL,NULL,
               N'Vendedor edición',N'Vendedor edición',
               N'Complete',1,@UserId,SYSDATETIMEOFFSET());

            INSERT dbo.Customers(CustomerId,PartyId,TenantId,IsActive,CreatedBy,CreatedAt)
            VALUES
              (@CustomerId,@PartyId,@TenantId,1,@UserId,SYSDATETIMEOFFSET()),
              (@UpdatedCustomerId,@UpdatedPartyId,@TenantId,1,@UserId,SYSDATETIMEOFFSET());

            INSERT dbo.PartySites(
              PartySiteId,PartyId,Code,Name,CountryId,AdministrativeDivisionId,
              CityId,AddressLine,IsPrimary,IsActive,CreatedBy,CreatedAt)
            VALUES
              (@PartySiteId,@PartyId,N'PRINCIPAL',N'Sede principal',@CountryId,
               @DivisionId,@CityId,N'Calle edición 1',1,1,@UserId,SYSDATETIMEOFFSET()),
              (@UpdatedPartySiteId,@UpdatedPartyId,N'PRINCIPAL',N'Sede principal',@CountryId,
               @DivisionId,@CityId,N'Calle edición 2',1,1,@UserId,SYSDATETIMEOFFSET());

            INSERT dbo.CustomerCreditProfiles(
              CustomerId,BusinessId,CreditLimit,DefaultDueDays,IsCreditEnabled,
              UpdatedByUserId,UpdatedAt)
            VALUES(
              @UpdatedCustomerId,@BusinessId,500000,30,1,@UserId,SYSDATETIMEOFFSET());

            INSERT dbo.CommerceSellers(
              SellerId,TenantId,PartyId,Code,CommissionBasis,CommissionTrigger,IsActive,CreatedAt)
            VALUES(@SellerId,@TenantId,@SellerPartyId,@SellerCode,
              N'SaleAfterTax',N'Sale',1,SYSDATETIMEOFFSET());

            MERGE dbo.InventoryBalances AS target
            USING (SELECT @BusinessId BusinessId,@OrdersWarehouseId WarehouseId,@ProductId ProductId) AS source
              ON target.BusinessId=source.BusinessId AND target.WarehouseId=source.WarehouseId
             AND target.ProductId=source.ProductId
            WHEN MATCHED THEN UPDATE SET QuantityOnHand=2,AverageUnitCost=5000,
              InventoryValue=10000,LastProcessingSequence=1,OriginContextId=NULL,
              OriginSnapshotSequence=NULL,UpdatedAt=SYSDATETIMEOFFSET()
            WHEN NOT MATCHED THEN INSERT(
              BusinessId,WarehouseId,ProductId,QuantityOnHand,AverageUnitCost,
              InventoryValue,LastProcessingSequence,UpdatedAt)
            VALUES(source.BusinessId,source.WarehouseId,source.ProductId,2,5000,10000,1,SYSDATETIMEOFFSET());

            UPDATE dbo.InventoryBalances
            SET QuantityOnHand=100,AverageUnitCost=5000,InventoryValue=500000,
                OriginContextId=NULL,OriginSnapshotSequence=NULL,
                UpdatedAt=SYSDATETIMEOFFSET()
            WHERE BusinessId=@BusinessId AND WarehouseId=@WarehouseId AND ProductId=@ProductId;

            INSERT dbo.Orders(
              OrderId,BusinessId,CostCenterId,Source,FulfillmentMode,Status,CustomerId,PartySiteId,SellerId,WarehouseId,OrdersWarehouseId,
              CustomerNameSnapshot,CustomerDocumentSnapshot,Currency,
              Subtotal,DiscountTotal,Total,CustomerConfirmed,
              ExternalDocumentNumber,CustomAttributesJson,CreatedAt)
            VALUES(
              @OrderId,@BusinessId,@BusinessId,1,0,2,@CustomerId,@PartySiteId,@SellerId,@WarehouseId,@OrdersWarehouseId,
              N'Cliente edición',N'900100200',N'COP',
              20000,1000,19000,1,@OrderNumber,@Attributes,SYSUTCDATETIME());

            INSERT dbo.OrderItems(
              OrderItemId,OrderId,BusinessId,ProductId,Sku,ProductCodeSnapshot,
              ProductNameSnapshot,UnitCodeSnapshot,Quantity,UnitPrice,
              DocumentUnitCost,DiscountAmount,LineTotal,CreatedAt)
            VALUES(
              NEWID(),@OrderId,@BusinessId,@ProductId,N'P-E2E',N'P-E2E',
              N'Producto edición',N'EA',2,10000,6000,1000,19000,SYSUTCDATETIME());
            """,
            new("@UserId", userId),
            new("@TenantId", fixture.TenantId),
            new("@Username", $"order-edit-{userId:N}"),
            new("@PartyId", customerPartyId),
            new("@CustomerId", customerId),
            new("@PartySiteId", partySiteId),
            new("@UpdatedPartyId", updatedCustomerPartyId),
            new("@UpdatedCustomerId", updatedCustomerId),
            new("@UpdatedPartySiteId", updatedPartySiteId),
            new("@SellerPartyId", sellerPartyId),
            new("@SellerId", sellerId),
            new("@SellerCode", $"SE-{sellerId:N}"[..20]),
            new("@BusinessId", fixture.BusinessId),
            new("@WarehouseId", fixture.WarehouseId),
            new("@OrdersWarehouseId", ordersWarehouseId),
            new("@ProductId", fixture.ProductId),
            new("@OrderId", orderId),
            new("@OrderNumber", $"PED-EDIT-{orderId:N}"),
            new("@Attributes", attributes));

        using var client = fixture.CreateUserClient(
            userId,
            CommercePermissionCodes.SalesCreate,
            OrderPermissionCodes.Read,
            OrderPermissionCodes.Recover,
            OrderPermissionCodes.Update,
            OrderPermissionCodes.Invoice);
        using (var filteredResponse = await client.GetAsync(
                   $"/api/commerce/v1/orders?page=1&pageSize=20&sellerId={sellerId:D}&customerId={customerId:D}"))
        {
            filteredResponse.EnsureSuccessStatusCode();
            var filteredPage = Assert.IsType<OrderPage>(
                await filteredResponse.Content.ReadFromJsonAsync<OrderPage>());
            Assert.Contains(filteredPage.Items, item => item.OrderId == orderId);
        }
        using (var otherSellerResponse = await client.GetAsync(
                   $"/api/commerce/v1/orders?page=1&pageSize=20&sellerId={Guid.NewGuid():D}&customerId={customerId:D}"))
        {
            otherSellerResponse.EnsureSuccessStatusCode();
            var filteredPage = Assert.IsType<OrderPage>(
                await otherSellerResponse.Content.ReadFromJsonAsync<OrderPage>());
            Assert.DoesNotContain(filteredPage.Items, item => item.OrderId == orderId);
        }
        var workSession = await fixture.OpenWorkSessionAsync(client);
        var draft = await OpenDraftAsync(client, workSession.WorkSessionId);
        await RecoverAsync(client, userId, workSession.WorkSessionId, orderId, draft);

        var replacementLines = new[]
        {
            new
            {
                productId = fixture.ProductId,
                quantity = 2m,
                unitPrice = 12_500m,
                discountAmount = 2_500m,
            },
        };
        using (var missingSite = await client.PutAsJsonAsync(
                   $"/api/commerce/v1/seller-orders/{orderId:D}",
                   new
                   {
                       customerId = updatedCustomerId,
                       notes = "Cambio sin sede",
                       idempotencyKey = Guid.NewGuid().ToString("N"),
                       workSessionId = workSession.WorkSessionId,
                       lines = replacementLines,
                   }))
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, missingSite.StatusCode);
        using (var crossedSite = await client.PutAsJsonAsync(
                   $"/api/commerce/v1/seller-orders/{orderId:D}",
                   new
                   {
                       customerId = updatedCustomerId,
                       partySiteId,
                       notes = "Cliente y sede cruzados",
                       idempotencyKey = Guid.NewGuid().ToString("N"),
                       workSessionId = workSession.WorkSessionId,
                       lines = replacementLines,
                   }))
            Assert.Equal(System.Net.HttpStatusCode.Conflict, crossedSite.StatusCode);

        var updateBody = new
        {
            sellerId,
            customerId = updatedCustomerId,
            partySiteId = updatedPartySiteId,
            notes = "Pedido actualizado desde el POS",
            idempotencyKey = Guid.NewGuid().ToString("N"),
            workSessionId = workSession.WorkSessionId,
            lines = replacementLines,
        };
        using var response = await client.PutAsJsonAsync($"/api/commerce/v1/seller-orders/{orderId:D}",updateBody);
        Assert.True(
            response.IsSuccessStatusCode,
            $"La actualización del pedido respondió {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");

        // Editing notes must retain an existing seller even if its catalog role was deactivated later.
        await ExecuteAsync("UPDATE dbo.CommerceSellers SET IsActive=0 WHERE SellerId=@Id;",new SqlParameter("@Id",sellerId));
        using var later = await client.PutAsJsonAsync($"/api/commerce/v1/seller-orders/{orderId:D}",
            updateBody with { notes="Segunda edición confirmada", idempotencyKey=Guid.NewGuid().ToString("N") });
        Assert.True(later.IsSuccessStatusCode,await later.Content.ReadAsStringAsync());
        using var replay = await client.PutAsJsonAsync($"/api/commerce/v1/seller-orders/{orderId:D}",updateBody);
        Assert.True(replay.IsSuccessStatusCode,await replay.Content.ReadAsStringAsync());
        Assert.Equal(await response.Content.ReadAsStringAsync(),await replay.Content.ReadAsStringAsync());
        Assert.Equal(2,await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.OrderMutationReceipts WHERE OrderId=@Id;",new SqlParameter("@Id",orderId)));

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT o.CustomerId,o.PartySiteId,o.CustomerNameSnapshot,o.Subtotal,o.DiscountTotal,o.Total,
                   i.Quantity,i.UnitPrice,i.DiscountAmount,i.LineTotal,
                   b.QuantityOnHand,o.Notes
            FROM dbo.Orders o
            JOIN dbo.OrderItems i ON i.OrderId=o.OrderId
            JOIN dbo.InventoryBalances b
              ON b.BusinessId=o.BusinessId AND b.WarehouseId=@OrdersWarehouseId
             AND b.ProductId=i.ProductId
            WHERE o.OrderId=@OrderId;
            """;
        command.Parameters.AddWithValue("@OrderId", orderId);
        command.Parameters.AddWithValue("@OrdersWarehouseId", ordersWarehouseId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(updatedCustomerId, reader.GetGuid(0));
        Assert.Equal(updatedPartySiteId, reader.GetGuid(1));
        Assert.Equal("Cliente actualizado", reader.GetString(2));
        Assert.Equal(25_000m, reader.GetDecimal(3));
        Assert.Equal(2_500m, reader.GetDecimal(4));
        Assert.Equal(22_500m, reader.GetDecimal(5));
        Assert.Equal(2m, reader.GetDecimal(6));
        Assert.Equal(12_500m, reader.GetDecimal(7));
        Assert.Equal(2_500m, reader.GetDecimal(8));
        Assert.Equal(22_500m, reader.GetDecimal(9));
        Assert.Equal(2m, reader.GetDecimal(10));
        Assert.Equal("Segunda edición confirmada", reader.GetString(11));
        await reader.DisposeAsync();
        await command.DisposeAsync();
        await connection.DisposeAsync();

        fixture.PauseDocumentProcessing();
        try
        {
            using var invoiceRequest = new HttpRequestMessage(
                HttpMethod.Post,
                "/api/commerce/v1/orders/invoice")
            {
                Content = JsonContent.Create(new InvoiceOrdersRequest(
                    workSession.WorkSessionId,
                    fixture.WarehouseId,
                    userId,
                    [orderId],
                    "Credit",
                    null))
            };
            invoiceRequest.Headers.Add("Idempotency-Key", $"site-change-invoice-{Guid.NewGuid():N}");
            using var invoiceResponse = await client.SendAsync(invoiceRequest);
            Assert.True(invoiceResponse.IsSuccessStatusCode,
                $"La facturación respondió {(int)invoiceResponse.StatusCode}: {await invoiceResponse.Content.ReadAsStringAsync()}");
            var invoice = Assert.IsType<InvoiceOrdersResponse>(
                await invoiceResponse.Content.ReadFromJsonAsync<InvoiceOrdersResponse>());
            var invoiceResult = Assert.Single(invoice.Results);
            Assert.True(
                string.Equals("Invoiced", invoiceResult.Status, StringComparison.Ordinal),
                $"La facturacion termino como {invoiceResult.Status}: {invoiceResult.Error ?? "sin detalle"}.");
            Assert.NotNull(invoiceResult.DocumentId);

            var signal = Assert.Single(fixture.DrainDocumentSignals());
            fixture.ResumeDocumentProcessing();
            await fixture.DocumentSignals.PublishAsync(signal);

            await using var verifyConnection = new SqlConnection(fixture.ConnectionString);
            await verifyConnection.OpenAsync();
            await using var verify = verifyConnection.CreateCommand();
            verify.CommandText = """
                SELECT document.CustomerId,document.CustomerPartySiteId,
                       receivable.CustomerId,receivable.PartySiteId,receivable.OutstandingAmount,
                       report.PartySiteId,line.PartySiteId,
                       document.ProcessingStatus,processingJob.Status,processingJob.LastError
                FROM dbo.SalesDocuments document
                LEFT JOIN dbo.Receivables receivable
                  ON receivable.SourceDocumentId=document.DocumentId
                LEFT JOIN reporting.SalesReportDocuments report
                  ON report.DocumentId=document.DocumentId
                LEFT JOIN reporting.SalesReportLineFacts line
                  ON line.SourceDocumentId=document.DocumentId AND line.SourceLineNumber=1
                LEFT JOIN dbo.DocumentProcessingJobs processingJob
                  ON processingJob.DocumentId=document.DocumentId
                 AND processingJob.DocumentType=document.DocumentType
                WHERE document.DocumentId=@DocumentId;
                """;
            verify.Parameters.AddWithValue("@DocumentId", invoiceResult.DocumentId.Value);
            await using var verifyReader = await verify.ExecuteReaderAsync();
            Assert.True(await verifyReader.ReadAsync());
            var processingDiagnostic =
                $"document={verifyReader.GetString(7)}, " +
                $"job={(verifyReader.IsDBNull(8) ? "missing" : verifyReader.GetString(8))}, " +
                $"error={(verifyReader.IsDBNull(9) ? "none" : verifyReader.GetString(9))}";
            Assert.Equal(updatedCustomerId, verifyReader.GetGuid(0));
            Assert.Equal(updatedPartySiteId, verifyReader.GetGuid(1));
            Assert.False(verifyReader.IsDBNull(2), processingDiagnostic);
            Assert.False(verifyReader.IsDBNull(5), processingDiagnostic);
            Assert.False(verifyReader.IsDBNull(6), processingDiagnostic);
            Assert.Equal(updatedCustomerId, verifyReader.GetGuid(2));
            Assert.Equal(updatedPartySiteId, verifyReader.GetGuid(3));
            Assert.Equal(22_500m, verifyReader.GetDecimal(4));
            Assert.Equal(updatedPartySiteId, verifyReader.GetGuid(5));
            Assert.Equal(updatedPartySiteId, verifyReader.GetGuid(6));
            await verifyReader.DisposeAsync();

            var staleDraft = await OpenDraftAsync(client, workSession.WorkSessionId);
            Assert.Equal(orderId, staleDraft.SourceOrderId);
            using var duplicateRequest = new HttpRequestMessage(HttpMethod.Post,
                $"/api/commerce/v1/pos/drafts/{staleDraft.DraftId:D}/complete")
            {
                Content = JsonContent.Create(new CompleteOnlineSalesDraftRequest(
                    staleDraft.Version,
                    [new OnlineSalesPayment("Cash", staleDraft.PayableAmount,
                        null, RoundingAdjustment: 0m)], CostCenterId: fixture.BusinessId))
            };
            duplicateRequest.Headers.Add("Idempotency-Key",
                $"stale-order-draft-{Guid.NewGuid():N}");
            using var duplicateResponse = await client.SendAsync(duplicateRequest);
            Assert.Equal(HttpStatusCode.Conflict, duplicateResponse.StatusCode);
            Assert.Contains(OrderRecoveryLostException.Code, await duplicateResponse.Content.ReadAsStringAsync());
            Assert.Equal(0, await ScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.OnlineSalesCheckoutReceipts WHERE SalesDraftId=@DraftId",
                new SqlParameter("@DraftId", staleDraft.DraftId)));
        }
        finally
        {
            fixture.ResumeDocumentProcessing();
            foreach (var signal in fixture.DrainDocumentSignals())
                await fixture.DocumentSignals.PublishAsync(signal);
        }
    }

    [Fact]
    public async Task Recovered_order_keeps_its_price_on_quantity_changes_and_reprices_on_channel_selection()
    {
        var userId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var taxProfileId = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT dbo.AppUsers(
              UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,
              FirstName,LastName,IsActive,CreatedAt)
            VALUES(
              @UserId,@TenantId,@Username,UPPER(@Username),
              CONCAT(@Username,N'@test.local'),UPPER(CONCAT(@Username,N'@test.local')),
              N'Pedidos',N'Prueba',1,SYSDATETIMEOFFSET());

            INSERT dbo.Orders(
              OrderId,BusinessId,Source,FulfillmentMode,Status,WarehouseId,CostCenterId,
              CustomerNameSnapshot,CustomerDocumentSnapshot,Currency,
              Subtotal,DiscountTotal,Total,CustomerConfirmed,
              ExternalDocumentNumber,CreatedAt)
            VALUES(
              @OrderId,@BusinessId,0,0,2,@WarehouseId,@BusinessId,
              N'Cliente pedido',N'123456789',N'COP',
              4358.62,0,4358.62,1,N'PED-PRUEBA-01',DATEADD(day,-4,SYSUTCDATETIME()));

            INSERT dbo.OrderItems(
              OrderItemId,OrderId,BusinessId,ProductId,Sku,ProductCodeSnapshot,
              ProductNameSnapshot,UnitCodeSnapshot,Quantity,UnitPrice,
              DocumentUnitCost,DiscountAmount,LineTotal,RawPayloadJson,CreatedAt)
            VALUES(
              @ItemId,@OrderId,@BusinessId,@ProductId,N'P-E2E',N'P-E2E',
              N'Producto del pedido',N'EA',.96,4549.71,
              3500,0,4358.62,N'{"PriceSource":"Captured","TaxCode":"01","TaxRate":0}',DATEADD(day,-4,SYSUTCDATETIME()));

            INSERT dbo.TaxProfiles(
              TaxProfileId,TenantId,Code,Name,Rate,IsActive,CreatedAt)
            VALUES(
              @TaxProfileId,@TenantId,N'IVA-5-PEDIDO',N'IVA vigente al facturar',5,1,SYSDATETIMEOFFSET());
            UPDATE dbo.Products
            SET TaxProfileId=@TaxProfileId
            WHERE ProductId=@ProductId AND TenantId=@TenantId;
            """,
            new("@UserId", userId),
            new("@TenantId", fixture.TenantId),
            new("@Username", $"orders-{userId:N}"),
            new("@OrderId", orderId),
            new("@BusinessId", fixture.BusinessId),
            new("@WarehouseId", fixture.WarehouseId),
            new("@ItemId", itemId),
            new("@ProductId", fixture.ProductId),
            new("@TaxProfileId", taxProfileId));

        try
        {
            using var client = fixture.CreateUserClient(
                userId,
                CommercePermissionCodes.SalesCreate,
                CommercePermissionCodes.SalesSelectPriceChannel,
                OrderPermissionCodes.Read,
                OrderPermissionCodes.Recover);
            var workSession = await fixture.OpenWorkSessionAsync(client);
            var draft = await OpenDraftAsync(client, workSession.WorkSessionId);
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"/api/commerce/v1/orders/{orderId:D}/recover")
            {
                Content = JsonContent.Create(new RecoverOrderIntoSaleRequest(
                    workSession.WorkSessionId,
                    userId,
                    draft.DraftId,
                    draft.Version))
            };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
            using var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();

            var recovered = await OpenDraftAsync(client, workSession.WorkSessionId);
            var line = Assert.Single(recovered.Lines);
            Assert.Equal("Producto del pedido", line.Description);
            Assert.Equal(.96m, line.Quantity);
            Assert.Equal(4_549.71m, line.UnitPrice);
            Assert.Equal(0m, line.Discount);
            Assert.Equal(0m, line.PromotionDiscount);
            Assert.Equal(0m, line.TotalDiscount);
            Assert.Equal("Captured", line.PriceSource);
            Assert.Equal(0m, line.TaxRate);
            Assert.Equal(0m, line.Tax);
            Assert.Equal(4_358.62m, line.PublicLineTotal);
            Assert.NotEqual(
                decimal.Round(line.Quantity * line.UnitPrice, 2, MidpointRounding.AwayFromZero),
                line.PublicLineTotal);
            Assert.Equal(4_358.62m, recovered.PayableAmount);

            using var capturedQuantity = new HttpRequestMessage(HttpMethod.Put,
                $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/lines/{line.LineId:D}/quantity")
            { Content = JsonContent.Create(new ChangeOnlineSalesDraftQuantityRequest(2m, recovered.Version)) };
            capturedQuantity.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
            using var capturedQuantityResponse = await client.SendAsync(capturedQuantity);
            Assert.True(capturedQuantityResponse.IsSuccessStatusCode, await capturedQuantityResponse.Content.ReadAsStringAsync());
            var capturedDraft = (await capturedQuantityResponse.Content.ReadFromJsonAsync<OnlineSalesDraft>())!;
            var resizedLine = Assert.Single(capturedDraft.Lines);
            Assert.Equal(4_549.71m, resizedLine.PublicUnitPrice);
            Assert.Equal(9_099.42m, resizedLine.PublicLineTotal);
            Assert.Equal("Captured", resizedLine.PriceSource);

            var channelId = Guid.NewGuid();
            await ExecuteAsync("""
                INSERT dbo.PriceChannels(PriceChannelId,TenantId,Code,Name,Strategy,Value,IsActive,CreatedAt,ScopeKind)
                VALUES(@Channel,@Tenant,LEFT(CONVERT(nvarchar(36),@Channel),20),N'Costo recuperado',
                    N'SellAtAverageCost',NULL,1,SYSDATETIMEOFFSET(),N'All');
                """, new("@Channel",channelId),new("@Tenant",fixture.TenantId));
            async Task<OnlineSalesDraft> ChangeChannel(Guid? id, long version)
            {
                using var change = new HttpRequestMessage(HttpMethod.Put,
                    $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/price-channel")
                { Content = JsonContent.Create(new SelectSalesPriceChannelRequest(id,version)) };
                change.Headers.Add("Idempotency-Key",Guid.NewGuid().ToString("N"));
                using var updated = await client.SendAsync(change);
                updated.EnsureSuccessStatusCode();
                return Assert.IsType<OnlineSalesDraft>(await updated.Content.ReadFromJsonAsync<OnlineSalesDraft>());
            }
            var overrideDraft = await ChangeChannel(channelId,capturedDraft.Version);
            Assert.Equal(orderId,overrideDraft.SourceOrderId);
            Assert.Equal(6000m,Assert.Single(overrideDraft.Lines).PublicUnitPrice);
            var restored = await ChangeChannel(null,overrideDraft.Version);
            Assert.Equal("Base",Assert.Single(restored.Lines).PriceSource);
            Assert.Equal(10000m,restored.Lines[0].PublicUnitPrice);
            Assert.Equal(recovered.OrderRecoveryClaimId,restored.OrderRecoveryClaimId);

            using var quantityRequest = new HttpRequestMessage(
                HttpMethod.Put,
                $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/lines/{line.LineId:D}/quantity")
            {
                Content = JsonContent.Create(new ChangeOnlineSalesDraftQuantityRequest(3m, restored.Version))
            };
            quantityRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
            using (var quantityResponse = await client.SendAsync(quantityRequest))
                Assert.True(quantityResponse.IsSuccessStatusCode,
                    $"El cambio de cantidad respondió {(int)quantityResponse.StatusCode}: {await quantityResponse.Content.ReadAsStringAsync()}");
            var repriced = await OpenDraftAsync(client, workSession.WorkSessionId);
            var repricedLine = Assert.Single(repriced.Lines);
            Assert.Equal("Producto del pedido", repricedLine.Description);
            Assert.Equal(3m, repricedLine.Quantity);
            Assert.Equal(10_000m, repricedLine.PublicUnitPrice);
            Assert.Equal(30_000m, repricedLine.PublicLineTotal);
            Assert.Equal("Base", repricedLine.PriceSource);
            Assert.Equal(0m, repricedLine.TaxRate);

            var page = await client.GetFromJsonAsync<OrderPage>(
                $"/api/commerce/v1/orders?orderNumber={orderId:D}");
            var listed = Assert.Single(page!.Items);
            Assert.NotNull(listed.Claim);
            Assert.False(listed.Claim.IsOwnedByCurrentActor);

            await using var connection = new SqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT SourceOrderId
                FROM dbo.SalesDrafts
                WHERE SalesDraftId=@DraftId;
                """;
            command.Parameters.AddWithValue("@DraftId", draft.DraftId);
            Assert.Equal(orderId, Assert.IsType<Guid>(await command.ExecuteScalarAsync()));
        }
        finally
        {
            await ExecuteAsync(
                "UPDATE dbo.Products SET ProductCode=NULL,TaxProfileId=NULL WHERE ProductId=@ProductId; DELETE dbo.TaxProfiles WHERE TaxProfileId=@TaxProfileId;",
                new SqlParameter("@ProductId", fixture.ProductId),
                new SqlParameter("@TaxProfileId", taxProfileId));
        }
    }

    [Fact]
    public async Task Recovering_an_order_preserves_an_occupied_capture_and_its_claim()
    {
        var userId = Guid.NewGuid();
        var replacementUserId = Guid.NewGuid();
        var firstOrderId = Guid.NewGuid();
        var secondOrderId = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT dbo.AppUsers(
              UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,
              FirstName,LastName,IsActive,CreatedAt)
            VALUES
              (
              @UserId,@TenantId,@Username,UPPER(@Username),
              CONCAT(@Username,N'@test.local'),UPPER(CONCAT(@Username,N'@test.local')),
              N'Cambio',N'Pedido',1,SYSDATETIMEOFFSET()),
              (
              @ReplacementUserId,@TenantId,@ReplacementUsername,UPPER(@ReplacementUsername),
              CONCAT(@ReplacementUsername,N'@test.local'),UPPER(CONCAT(@ReplacementUsername,N'@test.local')),
              N'Relevo',N'Pedido',1,SYSDATETIMEOFFSET());

            INSERT dbo.Orders(
              OrderId,BusinessId,CostCenterId,Source,FulfillmentMode,Status,WarehouseId,
              CustomerNameSnapshot,CustomerDocumentSnapshot,Currency,
              Subtotal,DiscountTotal,Total,CustomerConfirmed,
              ExternalDocumentNumber,CreatedAt)
            VALUES
              (@FirstOrderId,@BusinessId,@BusinessId,0,0,2,@WarehouseId,N'Cliente A',N'1001',N'COP',
               10000,0,10000,1,N'PED-CAMBIO-A',SYSUTCDATETIME()),
              (@SecondOrderId,@BusinessId,@BusinessId,0,0,2,@WarehouseId,N'Cliente B',N'1002',N'COP',
               12000,0,12000,1,N'PED-CAMBIO-B',SYSUTCDATETIME());

            INSERT dbo.OrderItems(
              OrderItemId,OrderId,BusinessId,ProductId,Sku,ProductCodeSnapshot,
              ProductNameSnapshot,UnitCodeSnapshot,Quantity,UnitPrice,
              DocumentUnitCost,DiscountAmount,LineTotal,CreatedAt)
            VALUES
              (NEWID(),@FirstOrderId,@BusinessId,@ProductId,N'P-A',N'P-A',
               N'Producto A',N'EA',1,10000,6000,0,10000,SYSUTCDATETIME()),
              (NEWID(),@SecondOrderId,@BusinessId,@ProductId,N'P-B',N'P-B',
               N'Producto B',N'EA',1,12000,6000,0,12000,SYSUTCDATETIME());
            """,
            new("@UserId", userId),
            new("@ReplacementUserId", replacementUserId),
            new("@TenantId", fixture.TenantId),
            new("@Username", $"order-switch-{userId:N}"),
            new("@ReplacementUsername", $"order-replacement-{replacementUserId:N}"),
            new("@FirstOrderId", firstOrderId),
            new("@SecondOrderId", secondOrderId),
            new("@BusinessId", fixture.BusinessId),
            new("@WarehouseId", fixture.WarehouseId),
            new("@ProductId", fixture.ProductId));

        using var client = fixture.CreateUserClient(
            userId,
            CommercePermissionCodes.SalesCreate,
            CommercePermissionCodes.SalesRestartDraft,
            OrderPermissionCodes.Read,
            OrderPermissionCodes.Recover);
        var workSession = await fixture.OpenWorkSessionAsync(client);
        var draft = await OpenDraftAsync(client, workSession.WorkSessionId);
        var recoveryKey = Guid.NewGuid().ToString("N");
        await RecoverAsync(client, userId, workSession.WorkSessionId, firstOrderId, draft, recoveryKey);
        // A retry of the completed command returns its original result without importing again.
        await RecoverAsync(client, userId, workSession.WorkSessionId, firstOrderId, draft, recoveryKey);
        draft = await OpenDraftAsync(client, workSession.WorkSessionId);
        foreach (var targetOrderId in new[] { firstOrderId, secondOrderId })
        {
            using var blockedRequest = new HttpRequestMessage(HttpMethod.Post,
                $"/api/commerce/v1/orders/{targetOrderId:D}/recover")
            {
                Content = JsonContent.Create(new RecoverOrderIntoSaleRequest(
                    workSession.WorkSessionId, userId, draft.DraftId, draft.Version))
            };
            blockedRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
            using var blocked = await client.SendAsync(blockedRequest);
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, blocked.StatusCode);
            var unchanged = await OpenDraftAsync(client, workSession.WorkSessionId);
            Assert.Equal(firstOrderId, unchanged.SourceOrderId);
            Assert.Equal(draft.Version, unchanged.Version);
            Assert.Equal(draft.Lines, unchanged.Lines);
        }
        Assert.Equal(
            new[] { firstOrderId },
            await ActiveClaimOrderIdsAsync(userId, workSession.WorkSessionId));

        // Explicitly empty the capture; a different order can then be recovered.
        using (var resetRequest = new HttpRequestMessage(HttpMethod.Post,
            $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/reset")
        {
            Content = JsonContent.Create(new ResetOnlineSalesDraftRequest(draft.Version))
        })
        {
            resetRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
            using var reset = await client.SendAsync(resetRequest);
            Assert.True(reset.IsSuccessStatusCode, await reset.Content.ReadAsStringAsync());
        }
        draft = await OpenDraftAsync(client, workSession.WorkSessionId);
        Assert.Empty(draft.Lines);
        async Task<System.Net.HttpStatusCode> ConcurrentRecoveryAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,
                $"/api/commerce/v1/orders/{secondOrderId:D}/recover")
            {
                Content = JsonContent.Create(new RecoverOrderIntoSaleRequest(
                    workSession.WorkSessionId, userId, draft.DraftId, draft.Version))
            };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
            using var response = await client.SendAsync(request);
            Assert.Contains(response.StatusCode, new[] { System.Net.HttpStatusCode.OK,
                System.Net.HttpStatusCode.BadRequest, System.Net.HttpStatusCode.Conflict });
            return response.StatusCode;
        }
        var concurrentResults = await Task.WhenAll(ConcurrentRecoveryAsync(), ConcurrentRecoveryAsync());
        Assert.Single(concurrentResults, status => status == System.Net.HttpStatusCode.OK);

        Assert.Equal(
            new[] { secondOrderId },
            await ActiveClaimOrderIdsAsync(userId, workSession.WorkSessionId));
        var switchedDraft = await OpenDraftAsync(client, workSession.WorkSessionId);
        Assert.Equal(secondOrderId, switchedDraft.SourceOrderId);
        var claimId = Assert.IsType<Guid>(switchedDraft.OrderRecoveryClaimId);
        var releasePath = $"/api/commerce/v1/orders/{secondOrderId:D}/claim/revoke";
        var release = new ReleaseOccupiedOrderRequest(claimId, "Prueba con dos sesiones");
        using var rejected = await client.PostAsJsonAsync(releasePath, release);
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        using var supervisor = fixture.CreateAdminClient(OrderPermissionCodes.Read, OrderPermissionCodes.ReleaseRecovery);
        using var released = await supervisor.PostAsJsonAsync(releasePath, release);
        Assert.True(released.IsSuccessStatusCode, await released.Content.ReadAsStringAsync());
        var available = (await supervisor.GetFromJsonAsync<OrderDetail>($"/api/commerce/v1/orders/{secondOrderId:D}"))!;
        Assert.Equal("Available", available.Status);
        Assert.Null(available.Claim);
        Assert.Equal(12_000m, available.Total);

        using var checkout = new HttpRequestMessage(HttpMethod.Post,
            $"/api/commerce/v1/pos/drafts/{switchedDraft.DraftId:D}/complete")
        {
            Content = JsonContent.Create(new CompleteOnlineSalesDraftRequest(
                switchedDraft.Version, [new OnlineSalesPayment("Cash", switchedDraft.PayableAmount, null)], CostCenterId: fixture.BusinessId))
        };
        checkout.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        using var outdated = await client.SendAsync(checkout);
        Assert.Equal(HttpStatusCode.Conflict, outdated.StatusCode);
        Assert.Contains(OrderRecoveryLostException.Code, await outdated.Content.ReadAsStringAsync());
        using var attemptedSave = fixture.CreateUserClient(userId, OrderPermissionCodes.Update);
        using var outdatedSave = await attemptedSave.PutAsJsonAsync($"/api/commerce/v1/seller-orders/{secondOrderId:D}",
            new SellerOrdersApi.UpdateSellerOrderRequest(Guid.NewGuid(), Guid.NewGuid(), null,
                Guid.NewGuid().ToString("N"), [new(fixture.ProductId, 1, 12_000)],
                WorkSessionId: workSession.WorkSessionId, OrderRecoveryClaimId: claimId));
        Assert.Equal(HttpStatusCode.Conflict, outdatedSave.StatusCode);
        Assert.Contains(OrderRecoveryLostException.Code, await outdatedSave.Content.ReadAsStringAsync());
        var empty = await OpenDraftAsync(client, workSession.WorkSessionId);
        Assert.Empty(empty.Lines);
        Assert.NotEqual(switchedDraft.DraftId, empty.DraftId);
        await RecoverAsync(client, userId, workSession.WorkSessionId, secondOrderId, empty);
        var acquiredAgain = await OpenDraftAsync(client, workSession.WorkSessionId);
        Assert.NotEqual(claimId, acquiredAgain.OrderRecoveryClaimId);
        using var replayRelease = await supervisor.PostAsJsonAsync(releasePath, release);
        Assert.True(replayRelease.IsSuccessStatusCode, await replayRelease.Content.ReadAsStringAsync());
        var stillOccupied = (await supervisor.GetFromJsonAsync<OrderDetail>($"/api/commerce/v1/orders/{secondOrderId:D}"))!;
        Assert.Equal(acquiredAgain.OrderRecoveryClaimId, stillOccupied.Claim?.ClaimId);

        await ExecuteAsync(
            "UPDATE dbo.WorkSessions SET Status=N'Closed',ClosedAt=SYSDATETIMEOFFSET() WHERE WorkSessionId=@WorkSessionId;",
            new SqlParameter("@WorkSessionId", workSession.WorkSessionId));

        using var replacementClient = fixture.CreateUserClient(
            replacementUserId,
            CommercePermissionCodes.SalesCreate,
            OrderPermissionCodes.Read,
            OrderPermissionCodes.Recover);
        var replacementSession = await fixture.OpenWorkSessionAsync(replacementClient);
        var replacementDraft = await OpenDraftAsync(
            replacementClient,
            replacementSession.WorkSessionId);

        await RecoverAsync(
            replacementClient,
            replacementUserId,
            replacementSession.WorkSessionId,
            secondOrderId,
            replacementDraft);
        Assert.Equal(
            new[] { secondOrderId },
            await ActiveClaimOrderIdsAsync(
                replacementUserId,
                replacementSession.WorkSessionId));
    }

    [Fact]
    public async Task Enrolled_checkout_and_supervisor_release_exclude_each_other()
    {
        var orderId = Guid.NewGuid();
        var sessionId = fixture.WorkSessionId;
        await ExecuteAsync("""
            INSERT dbo.Orders(OrderId,BusinessId,Source,FulfillmentMode,Status,WarehouseId,
              CustomerNameSnapshot,Currency,Subtotal,DiscountTotal,Total,CustomerConfirmed,ExternalDocumentNumber,CreatedAt)
            VALUES(@OrderId,@BusinessId,0,0,2,@WarehouseId,N'Cliente prueba',N'COP',1000,0,1000,1,N'PED-EDGE-GUARD',SYSUTCDATETIME());
            INSERT dbo.OrderItems(OrderItemId,OrderId,BusinessId,ProductId,ProductNameSnapshot,Quantity,UnitPrice,DocumentUnitCost,LineTotal,CreatedAt)
            VALUES(NEWID(),@OrderId,@BusinessId,@ProductId,N'Producto de prueba',1,1000,0,1000,SYSUTCDATETIME());
            """, new("@OrderId", orderId), new("@BusinessId", fixture.BusinessId),
            new("@WarehouseId", fixture.WarehouseId), new("@ProductId", fixture.ProductId));
        {
            using var device = fixture.CreateClient();
            device.DefaultRequestHeaders.Add("X-Auraly-Device-Id", fixture.DeviceId.ToString("D"));
            device.DefaultRequestHeaders.Add("X-Auraly-Device-Secret", ServerSliceFixture.DeviceSecret);
            device.DefaultRequestHeaders.Add("X-Auraly-User-Id", fixture.UserId.ToString("D"));
            device.DefaultRequestHeaders.Add("X-Auraly-Business-Id", fixture.BusinessId.ToString("D"));
            device.DefaultRequestHeaders.Add("X-Auraly-Work-Session-Id", sessionId.ToString("D"));
            using var supervisor = fixture.CreateAdminClient(OrderPermissionCodes.Read, OrderPermissionCodes.ReleaseRecovery, OrderPermissionCodes.Cancel);
            var route = $"/api/commerce/v1/orders/{orderId:D}";
            async Task<OrderClaimSummary> ClaimAsync()
            {
                using var claimed = await device.PostAsJsonAsync($"{route}/claim", new ClaimOrderRequest(sessionId, fixture.UserId, GuardedCheckout: true));
                Assert.True(claimed.IsSuccessStatusCode, await claimed.Content.ReadAsStringAsync());
                var claim = (await claimed.Content.ReadFromJsonAsync<OrderClaimSummary>())!;
                Assert.True(claim.GuardedCheckout);
                return claim;
            }

            var first = await ClaimAsync();
            using (var released = await supervisor.PostAsJsonAsync($"{route}/claim/revoke", new ReleaseOccupiedOrderRequest(first.ClaimId)))
                Assert.True(released.IsSuccessStatusCode, await released.Content.ReadAsStringAsync());
            var prepared = new PrepareRecoveredOrderCheckoutRequest(sessionId, fixture.UserId, first.ClaimId, Guid.NewGuid());
            using (var outdated = await device.PostAsJsonAsync($"{route}/claim/prepare-checkout", prepared))
            {
                Assert.Equal(HttpStatusCode.Conflict, outdated.StatusCode);
                Assert.Contains(OrderRecoveryLostException.Code, await outdated.Content.ReadAsStringAsync());
            }

            var second = await ClaimAsync();
            prepared = prepared with { ClaimId = second.ClaimId };
            for (var retry = 0; retry < 2; retry++)
            {
                using var accepted = await device.PostAsJsonAsync($"{route}/claim/prepare-checkout", prepared);
                Assert.True(accepted.IsSuccessStatusCode, await accepted.Content.ReadAsStringAsync());
            }
            await ExecuteAsync("UPDATE dbo.OrderClaims SET ClaimedAt=DATEADD(minute,-20,SYSDATETIMEOFFSET()),ExpiresAt=DATEADD(minute,-10,SYSDATETIMEOFFSET()) WHERE OrderClaimId=@ClaimId;",
                new SqlParameter("@ClaimId", second.ClaimId));
            using var blockedRelease = await supervisor.PostAsJsonAsync($"{route}/claim/revoke", new ReleaseOccupiedOrderRequest(second.ClaimId));
            Assert.Equal(HttpStatusCode.Conflict, blockedRelease.StatusCode);
            using var blockedReplacement = await device.PostAsJsonAsync($"{route}/claim/prepare-checkout", prepared with { DocumentId = Guid.NewGuid() });
            Assert.Equal(HttpStatusCode.Conflict, blockedReplacement.StatusCode);
            using var ordinaryRelease = await device.PostAsJsonAsync($"{route}/claim/release", new ReleaseOrderClaimRequest(sessionId, fixture.UserId));
            Assert.Equal(HttpStatusCode.Conflict, ordinaryRelease.StatusCode);
            var occupied = (await supervisor.GetFromJsonAsync<OrderDetail>(route))!;
            Assert.Equal(second.ClaimId, occupied.Claim?.ClaimId);
            for (var retry = 0; retry < 2; retry++)
            {
                using var safeRelease = await device.PostAsJsonAsync($"{route}/claim/release",
                    new ReleaseOrderClaimRequest(sessionId, fixture.UserId, second.ClaimId, prepared.DocumentId));
                Assert.True(safeRelease.IsSuccessStatusCode, await safeRelease.Content.ReadAsStringAsync());
            }
        }
    }

    [Fact]
    public async Task Orders_api_requires_explicit_read_permission()
    {
        using var client = fixture.CreateAdminClient();
        using var response = await client.GetAsync("/api/commerce/v1/orders");
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Enrolled_device_transport_reaches_the_same_orders_api()
    {
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Add(
            "X-Auraly-Device-Id", fixture.DeviceId.ToString("D"));
        client.DefaultRequestHeaders.Add(
            "X-Auraly-Device-Secret", ServerSliceFixture.DeviceSecret);
        client.DefaultRequestHeaders.Add(
            "X-Auraly-User-Id", fixture.UserId.ToString("D"));
        client.DefaultRequestHeaders.Add(
            "X-Auraly-Business-Id", fixture.BusinessId.ToString("D"));

        using var response = await client.GetAsync(
            "/api/commerce/v1/orders?page=1&pageSize=1");

        Assert.True(response.IsSuccessStatusCode,
            $"Device orders returned {(int)response.StatusCode}: " +
            await response.Content.ReadAsStringAsync());
        Assert.NotNull(await response.Content.ReadFromJsonAsync<OrderPage>());
    }

    [Fact]
    public async Task Legacy_device_order_routes_are_not_exposed()
    {
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Add(
            "X-Auraly-Device-Id", fixture.DeviceId.ToString("D"));
        client.DefaultRequestHeaders.Add(
            "X-Auraly-Device-Secret", ServerSliceFixture.DeviceSecret);

        using var page = await client.GetAsync("/api/pos/v1/orders");
        using var save = await client.PostAsJsonAsync(
            "/api/pos/v1/orders/save", new { draftId = Guid.NewGuid() });
        using var invoice = await client.PostAsJsonAsync(
            "/api/pos/v1/orders/invoice", new { orderIds = Array.Empty<Guid>() });

        Assert.Equal(System.Net.HttpStatusCode.NotFound, page.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, save.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, invoice.StatusCode);
    }
    private async Task<OnlineSalesDraft> OpenDraftAsync(HttpClient client, Guid workSessionId)
    {
        using var response = await client.PostAsJsonAsync(
            "/api/commerce/v1/pos/drafts/active",
            new OpenOnlineSalesDraftRequest(new(
                fixture.BusinessId,
                fixture.WarehouseId,
                workSessionId)));
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<OnlineSalesDraft>()
            ?? throw new InvalidOperationException("Empty draft response.");
    }

    private static async Task RecoverAsync(
        HttpClient client,
        Guid userId,
        Guid workSessionId,
        Guid orderId,
        OnlineSalesDraft draft,
        string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/commerce/v1/orders/{orderId:D}/recover")
        {
            Content = JsonContent.Create(new RecoverOrderIntoSaleRequest(
                workSessionId,
                userId,
                draft.DraftId,
                draft.Version))
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey ?? Guid.NewGuid().ToString("N"));
        using var response = await client.SendAsync(request);
        Assert.True(
            response.IsSuccessStatusCode,
            $"La recuperación del pedido respondió {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private async Task<Guid[]> ActiveClaimOrderIdsAsync(
        Guid userId,
        Guid workSessionId)
    {
        var result = new List<Guid>();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT OrderId
            FROM dbo.OrderClaims
            WHERE BusinessId=@BusinessId AND UserId=@UserId
              AND WorkSessionId=@WorkSessionId AND ReleasedAt IS NULL
            ORDER BY OrderId;
            """;
        command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        command.Parameters.AddWithValue("@UserId", userId);
        command.Parameters.AddWithValue("@WorkSessionId", workSessionId);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            result.Add(reader.GetGuid(0));
        return result.ToArray();
    }

    private Task<int> CountInventoryOperationsAsync(string idempotencyKey) =>
        ScalarAsync<int>(
            """
            SELECT COUNT(*)
            FROM dbo.InventoryOperations
            WHERE BusinessId=@BusinessId
              AND IdempotencyKey LIKE N'%:' + @IdempotencyKey;
            """,
            new SqlParameter("@BusinessId", fixture.BusinessId),
            new SqlParameter("@IdempotencyKey", idempotencyKey));

    private async Task<Guid> SeedPrimarySiteAsync(
        Guid partyId,
        Guid userId,
        string siteName = "Sede principal",
        bool isPrimary = true)
    {
        var partySiteId = Guid.NewGuid();
        await ExecuteAsync(
            """
            DECLARE @CountryId UNIQUEIDENTIFIER,
                    @DivisionId UNIQUEIDENTIFIER,
                    @CityId UNIQUEIDENTIFIER;
            SELECT TOP(1)
              @CountryId=country.CountryId,
              @DivisionId=division.AdministrativeDivisionId,
              @CityId=city.CityId
            FROM dbo.Cities city
            JOIN dbo.AdministrativeDivisions division
              ON division.AdministrativeDivisionId=city.AdministrativeDivisionId
            JOIN dbo.Countries country ON country.CountryId=division.CountryId
            WHERE city.IsActive=1 AND division.IsActive=1 AND country.IsActive=1;

            INSERT dbo.PartySites(
              PartySiteId,PartyId,Code,Name,CountryId,AdministrativeDivisionId,
              CityId,AddressLine,IsPrimary,IsActive,CreatedBy,CreatedAt)
            VALUES(
              @PartySiteId,@PartyId,@Code,@SiteName,@CountryId,
              @DivisionId,@CityId,N'Calle de prueba 1',@IsPrimary,1,@UserId,SYSDATETIMEOFFSET());
            """,
            new SqlParameter("@PartySiteId", partySiteId),
            new SqlParameter("@PartyId", partyId),
            new SqlParameter("@Code", $"SITE-{partySiteId:N}"[..20]),
            new SqlParameter("@SiteName", siteName),
            new SqlParameter("@IsPrimary", isPrimary),
            new SqlParameter("@UserId", userId));
        return partySiteId;
    }

    private async Task ExecuteAsync(
        string sql,
        params SqlParameter[] parameters)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarAsync<T>(
        string sql,
        params SqlParameter[] parameters)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddRange(parameters);
        return (T)Convert.ChangeType(
            await command.ExecuteScalarAsync()
                ?? throw new InvalidOperationException("The scalar query returned no value."),
            typeof(T));
    }
}
