using System.Net.Http.Json;
using Auraly.Api;
using Auraly.Contracts.Authorization;
using Auraly.Contracts.Orders;
using Auraly.Contracts.Sales;
using Microsoft.Data.SqlClient;

namespace Auraly.ServerSlice.IntegrationTests;

public sealed partial class OrderRecoveryTests
{
    [Theory]
    [InlineData("Ingredients", false, true, false)]
    [InlineData("Ingredients", false, false, false)]
    [InlineData("Ingredients", true, false, false)]
    [InlineData("Combo", false, true, true)]
    [InlineData("Combo", false, false, false)]
    [InlineData("Combo", true, true, false)]
    public async Task Seller_order_reserves_edits_cancels_and_invoices_the_expected_inventory(
        string kind, bool ownStock, bool configuredWarehouse, bool allowNegative)
    {
        var ordersWarehouse = await fixture.EnsureOrdersWarehouseAsync();
        var userId = Guid.NewGuid();
        var customerParty = Guid.NewGuid();
        var customer = Guid.NewGuid();
        var finished = Guid.NewGuid();
        var component = Guid.NewGuid();
        var recipe = Guid.NewGuid();
        var tax = Guid.NewGuid();
        var inventoryProduct = ownStock ? finished : component;
        var factor = ownStock ? 1m : .375m;
        var opening = allowNegative ? .25m : 1.5m * (ownStock ? 4m : 1m);
        var excludedProduct = ownStock ? component : finished;
        var originalWarehouse = await ScalarAsync<Guid>("""
            SELECT COALESCE(OrderSalesWarehouseId,CONVERT(uniqueidentifier,'00000000-0000-0000-0000-000000000000'))
            FROM dbo.Businesses WHERE BusinessId=@BusinessId;
            """, new SqlParameter("@BusinessId", fixture.BusinessId));
        var originalNegative = await ScalarAsync<bool>(
            "SELECT AllowNegativeStockSales FROM dbo.Warehouses WHERE WarehouseId=@WarehouseId;",
            new SqlParameter("@WarehouseId", fixture.WarehouseId));

        await ExecuteAsync("""
            DECLARE @CountryId uniqueidentifier=(SELECT TOP(1) CountryId FROM dbo.Countries WHERE IsActive=1 ORDER BY Code);
            INSERT dbo.AppUsers(UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,FirstName,LastName,IsActive,CreatedAt)
            VALUES(@UserId,@TenantId,@Username,UPPER(@Username),CONCAT(@Username,N'@test.local'),
                UPPER(CONCAT(@Username,N'@test.local')),N'Caja',N'Prueba',1,SYSDATETIMEOFFSET());
            INSERT dbo.Parties(PartyId,TenantId,PartyType,IdentificationCountryId,IdentificationTypeCode,Identification,NormalizedIdentification,
                LegalName,DisplayName,CompletionStatus,IsActive,CreatedBy,CreatedAt)
            VALUES(@PartyId,@TenantId,N'Organization',@CountryId,N'31',@Identification,@Identification,
                N'Cliente prueba composición',N'Cliente prueba composición',N'Complete',1,@UserId,SYSDATETIMEOFFSET());
            INSERT dbo.Customers(CustomerId,PartyId,TenantId,IsActive,CreatedBy,CreatedAt)
            VALUES(@CustomerId,@PartyId,@TenantId,1,@UserId,SYSDATETIMEOFFSET());
            INSERT dbo.TaxProfiles(TaxProfileId,TenantId,Code,Name,Rate,IsActive,CreatedAt)
            VALUES(@Tax,@TenantId,@TaxCode,N'Prueba composición',0,1,SYSDATETIMEOFFSET());
            INSERT dbo.Products(ProductId,TenantId,ProductCode,Sku,Name,BaseUnitCode,TaxProfileId,ManageStock,
                IsWeighable,IsActive,Source,Currency,CreatedAt,AllowsFractionalSale,IsIngredient,HasIngredients,IsCombo)
            VALUES (@Finished,@TenantId,@FinishedCode,@FinishedCode,N'Producto compuesto de prueba',N'EA',@Tax,@OwnStock,
                0,1,0,N'COP',SYSDATETIMEOFFSET(),1,0,IIF(@Kind=N'Ingredients',1,0),IIF(@Kind=N'Combo',1,0)),
              (@Component,@TenantId,@ComponentCode,@ComponentCode,N'Componente de prueba',N'EA',@Tax,1,
                0,1,0,N'COP',SYSDATETIMEOFFSET(),1,IIF(@Kind=N'Ingredients',1,0),0,0);
            INSERT dbo.ProductPrices(ProductPriceId,BusinessId,ProductId,Amount,CostBasisAmount,CurrencyCode,ValidFrom,
                RoundingIncrement,RoundingMode,IsActive,CreatedAt)
            VALUES(NEWID(),@BusinessId,@Finished,10000,3000,N'COP',DATEADD(day,-1,SYSDATETIMEOFFSET()),1,N'Nearest',1,SYSDATETIMEOFFSET());
            INSERT catalog.ProductCompositionVersions(ProductRecipeVersionId,TenantId,ProductId,Version,IsEnabled,PublishedAt,PublishedByUserId,CompositionKind)
            VALUES(@Recipe,@TenantId,@Finished,1,1,SYSDATETIMEOFFSET(),@UserId,@Kind);
            INSERT catalog.ProductCompositionComponents(ProductRecipeVersionId,LineNumber,TenantId,IngredientProductId,QuantityPerUnit,BaseUnitCodeSnapshot)
            VALUES(@Recipe,1,@TenantId,@Component,0.375,N'EA');
            INSERT dbo.InventoryBalances(BusinessId,WarehouseId,ProductId,QuantityOnHand,AverageUnitCost,InventoryValue,LastProcessingSequence,UpdatedAt)
            VALUES(@BusinessId,@WarehouseId,@Inventory, @Opening,1000,@Opening*1000,0,SYSDATETIMEOFFSET());
            UPDATE dbo.Warehouses SET AllowNegativeStockSales=@AllowNegative WHERE WarehouseId=@WarehouseId;
            UPDATE dbo.Businesses SET OrderSalesWarehouseId=@WarehouseId WHERE BusinessId=@BusinessId;
            """, new("@PartyId",customerParty),new("@TenantId",fixture.TenantId),new("@UserId",userId),new("@Username",$"recipes-{userId:N}"),
            new("@CustomerId",customer),new("@Identification",ServerSliceFixture.UniqueNit(customer)),new("@Tax",tax),new("@TaxCode",$"R-{tax:N}"[..20]),
            new("@Finished",finished),new("@FinishedCode",$"R-{finished:N}"[..20]),new("@OwnStock",ownStock),
            new("@Component",component),new("@ComponentCode",$"C-{component:N}"[..20]),new("@Kind",kind),new("@Recipe",recipe),
            new("@BusinessId",fixture.BusinessId),new("@WarehouseId",fixture.WarehouseId),new("@Inventory",inventoryProduct),
            new("@Opening",opening),new("@AllowNegative",allowNegative));
        try
        {
            var site = await SeedPrimarySiteAsync(customerParty,userId);
            using var client = fixture.CreateUserClient(userId,OrderPermissionCodes.Create,OrderPermissionCodes.Read,
                OrderPermissionCodes.Update,OrderPermissionCodes.Cancel,OrderPermissionCodes.Recover,
                OrderPermissionCodes.Invoice,CommercePermissionCodes.SalesCreate);
            using var catalog = await client.PostAsJsonAsync("/api/commerce/v1/seller-orders/catalog",
                new SellerOrdersApi.SellerCatalogRequest(fixture.BusinessId,fixture.WarehouseId,customer,$"R-{finished:N}"[..20]));
            Assert.True(catalog.IsSuccessStatusCode,await catalog.Content.ReadAsStringAsync());
            var product = Assert.Single((await catalog.Content.ReadFromJsonAsync<SellerOrdersApi.SellerCatalogPage>())!.Items);
            Assert.True(product.ManageStock);
            Assert.Equal(opening/factor,product.QuantityOnHand,6);

            var request = new SellerOrdersApi.CreateSellerOrderRequest(fixture.BusinessId,fixture.WarehouseId,customer,site,null,null,
                false,"Regresión de composición",Guid.NewGuid().ToString("N"),[new(finished,4m,10000m)],
                UseConfiguredOrderWarehouse: configuredWarehouse);
            if (kind=="Ingredients"&&!ownStock&&configuredWarehouse)
            {
                var concurrent = await Task.WhenAll(Enumerable.Range(0,20).Select(_=>CreateAsync(request with
                {
                    IdempotencyKey=Guid.NewGuid().ToString("N"),Lines=[new(finished,1m,10000m)]
                })));
                Assert.Equal(20,concurrent.Select(item=>item.OrderNumber).Distinct().Count());
                var reserved=concurrent.Where(item=>item.Status=="Confirmed").ToArray();
                Assert.Equal(4,reserved.Length);
                Assert.Equal(16,concurrent.Count(item=>item.Status=="InReview"));
                Assert.Equal((0m,opening),await BalanceAsync(inventoryProduct));
                foreach (var item in reserved) await CancelAsync(item.OrderId);
                Assert.Equal((opening,0m),await BalanceAsync(inventoryProduct));
            }
            if (!allowNegative)
            {
                var shortOrder = await CreateAsync(request with { IdempotencyKey=Guid.NewGuid().ToString("N"),Lines=[new(finished,40m,10000m)] });
                Assert.Equal("InReview",shortOrder.Status);
                Assert.Equal((opening,0m),await BalanceAsync(inventoryProduct));
                var detail=await client.GetFromJsonAsync<OrderDetail>($"/api/commerce/v1/orders/{shortOrder.OrderId:D}");
                var shortage=Assert.Single(detail!.StockReview!);
                Assert.Equal(40m,shortage.PendingQuantity);
                Assert.Equal(opening/factor,shortage.AvailableQuantity);
                Assert.Equal(40m-opening/factor,shortage.MissingQuantity);
                using var resolved = await client.PutAsJsonAsync($"/api/commerce/v1/seller-orders/{shortOrder.OrderId:D}",
                    new SellerOrdersApi.UpdateSellerOrderRequest(customer,site,null,Guid.NewGuid().ToString("N"),[new(finished,1m,10000m)]));
                Assert.True(resolved.IsSuccessStatusCode,await resolved.Content.ReadAsStringAsync());
                Assert.Equal("Confirmed",(await resolved.Content.ReadFromJsonAsync<SellerOrdersApi.SellerOrderResult>())!.Status);
                Assert.Equal((opening-factor,factor),await BalanceAsync(inventoryProduct));
                await CancelAsync(shortOrder.OrderId);
            }

            var order = await CreateAsync(request);
            Assert.Equal("Confirmed",order.Status);
            Assert.Equal((opening-4*factor,4*factor),await BalanceAsync(inventoryProduct));
            Assert.Equal((0m,0m),await BalanceAsync(excludedProduct));
            Assert.Equal(order.OrderId,(await CreateAsync(request)).OrderId);
            Assert.Equal((opening-4*factor,4*factor),await BalanceAsync(inventoryProduct));
            using var edit = await client.PutAsJsonAsync($"/api/commerce/v1/seller-orders/{order.OrderId:D}",
                new SellerOrdersApi.UpdateSellerOrderRequest(customer,site,null,Guid.NewGuid().ToString("N"),[new(finished,2.5m,10000m)]));
            Assert.True(edit.IsSuccessStatusCode,await edit.Content.ReadAsStringAsync());
            Assert.Equal((opening-2.5m*factor,2.5m*factor),await BalanceAsync(inventoryProduct));
            await CancelAsync(order.OrderId);
            Assert.Equal((opening,0m),await BalanceAsync(inventoryProduct));

            var billing = await CreateAsync(request with { IdempotencyKey=Guid.NewGuid().ToString("N") });
            var session = await fixture.OpenWorkSessionAsync(client);
            Guid documentId;
            if (configuredWarehouse)
            {
                using var batch = new HttpRequestMessage(HttpMethod.Post,"/api/commerce/v1/orders/invoice")
                { Content=JsonContent.Create(new InvoiceOrdersRequest(session.WorkSessionId,fixture.WarehouseId,userId,
                    [billing.OrderId],"Cash",null,DocumentType:PosSaleDocumentTypes.Receipt)) };
                batch.Headers.Add("Idempotency-Key",Guid.NewGuid().ToString("N"));
                using var response = await client.SendAsync(batch);
                Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
                var result=Assert.Single((await response.Content.ReadFromJsonAsync<InvoiceOrdersResponse>())!.Results);
                Assert.Equal("Invoiced",result.Status);
                documentId=result.DocumentId!.Value;
            }
            else
            {
                var draft=await OpenDraftAsync(client,session.WorkSessionId);
                await RecoverAsync(client,userId,session.WorkSessionId,billing.OrderId,draft);
                var recovered=await OpenDraftAsync(client,session.WorkSessionId);
                using var checkout = new HttpRequestMessage(HttpMethod.Post,$"/api/commerce/v1/pos/drafts/{recovered.DraftId:D}/complete")
                { Content=JsonContent.Create(new CompleteOnlineSalesDraftRequest(recovered.Version,
                    [new OnlineSalesPayment("Cash",recovered.PayableAmount,null,
                        RoundingAdjustment:PosPaymentRoundingPolicy.Adjustment(recovered.PayableAmount))],
                    DocumentType: kind=="Ingredients"&&!ownStock?PosSaleDocumentTypes.Invoice:PosSaleDocumentTypes.Receipt, CostCenterId: fixture.BusinessId)) };
                checkout.Headers.Add("Idempotency-Key",Guid.NewGuid().ToString("N"));
                using var response=await client.SendAsync(checkout);
                Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
                documentId=await ScalarAsync<Guid>("SELECT DocumentId FROM dbo.OrderInvoiceLinks WHERE OrderId=@OrderId;",new SqlParameter("@OrderId",billing.OrderId));
            }
            Assert.Equal((opening-4*factor,0m),await BalanceAsync(inventoryProduct));
            Assert.Equal((0m,0m),await BalanceAsync(excludedProduct));
            Assert.Equal(configuredWarehouse?ordersWarehouse:fixture.WarehouseId,await ScalarAsync<Guid>("""
                SELECT WarehouseId FROM dbo.InventoryMovements WHERE DocumentId=@DocumentId AND ProductId=@ProductId AND MovementType=N'Sale';
                """,new("@DocumentId",documentId),new("@ProductId",inventoryProduct)));
            Assert.Equal(configuredWarehouse?0:2,await ScalarAsync<int>("""
                SELECT COUNT(*) FROM dbo.InventoryMovements WHERE DocumentId=@DocumentId AND ProductId=@ProductId
                  AND MovementType IN(N'TransferOut',N'TransferIn');
                """,new("@DocumentId",documentId),new("@ProductId",inventoryProduct)));

            async Task<SellerOrdersApi.SellerOrderResult> CreateAsync(SellerOrdersApi.CreateSellerOrderRequest draft)
            {
                using var response=await client.PostAsJsonAsync("/api/commerce/v1/seller-orders",draft);
                Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
                return (await response.Content.ReadFromJsonAsync<SellerOrdersApi.SellerOrderResult>())!;
            }

            async Task CancelAsync(Guid orderId)
            {
                using var request=new HttpRequestMessage(HttpMethod.Post,$"/api/commerce/v1/orders/{orderId:D}/cancel")
                { Content=JsonContent.Create(new CancelOrderRequest("Regresión de composición")) };
                request.Headers.Add("Idempotency-Key",Guid.NewGuid().ToString("N"));
                using var response=await client.SendAsync(request);
                Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
            }
        }
        finally
        {
            await ExecuteAsync("""
                UPDATE dbo.Businesses SET OrderSalesWarehouseId=@PreviousWarehouse WHERE BusinessId=@BusinessId;
                UPDATE dbo.Warehouses SET AllowNegativeStockSales=@AllowNegative WHERE WarehouseId=@WarehouseId;
                """,new("@PreviousWarehouse",originalWarehouse==Guid.Empty?(object)DBNull.Value:originalWarehouse),
                new("@BusinessId",fixture.BusinessId),new("@AllowNegative",originalNegative),new("@WarehouseId",fixture.WarehouseId));
        }

        async Task<(decimal Sales,decimal Orders)> BalanceAsync(Guid productId)
        {
            await using var connection=new SqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using var command=new SqlCommand("""
                SELECT COALESCE(MAX(CASE WHEN WarehouseId=@Sales THEN QuantityOnHand END),0),
                       COALESCE(MAX(CASE WHEN WarehouseId=@Pending THEN QuantityOnHand END),0)
                FROM dbo.InventoryBalances WHERE BusinessId=@BusinessId AND ProductId=@ProductId
                  AND WarehouseId IN(@Sales,@Pending);
                """,connection);
            command.Parameters.AddWithValue("@BusinessId",fixture.BusinessId);
            command.Parameters.AddWithValue("@ProductId",productId);
            command.Parameters.AddWithValue("@Sales",fixture.WarehouseId);
            command.Parameters.AddWithValue("@Pending",ordersWarehouse);
            await using var reader=await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return (reader.GetDecimal(0),reader.GetDecimal(1));
        }
    }
}
