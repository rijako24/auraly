using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Auraly.Application.Sales;
using Xunit.Abstractions;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Auraly.Contracts.Authorization;
using Auraly.Contracts.Sales;
using Auraly.Contracts.WorkSessions;
using Auraly.Platform.Application.Identity.DTOs;
using Auraly.Platform.Domain.Enums;
using Auraly.Pos.Edge.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed class OnlineSalesDraftCommandTests(ServerSliceFixture fixture, ITestOutputHelper output)
{
    [Fact]
    public async Task Invoice_history_filters_and_pages_before_payment_enrichment_with_constant_SQL_budget()
    {
        // Read-model load only; native issuing and payment corrections have their
        // own end-to-end tests. Never run these seeded rows through a writer.
        var marker=$"H{Guid.NewGuid():N}"[..8];
        var dispatchId=Guid.NewGuid();
        var seller=Guid.NewGuid();
        var rows=Enumerable.Range(0,2000).Select(index=>new { Id=Guid.NewGuid(), Index=index }).ToArray();
        try
        {
            await ExecuteAsync("""
                DECLARE @Rows TABLE(Id uniqueidentifier PRIMARY KEY,[Index] int);
                INSERT @Rows SELECT Id,[Index] FROM OPENJSON(@Json) WITH(Id uniqueidentifier,[Index] int);
                DECLARE @At datetimeoffset='2026-11-20T12:00:00+00:00';
                INSERT dbo.SalesDocuments(DocumentId,BusinessId,WarehouseId,SourceMode,DocumentSeriesId,
                  DocumentNumber,DocumentPrefix,DocumentSeriesCode,DocumentConsecutive,DocumentType,IdempotencyKey,
                  PayloadHash,IssuedAt,CustomerIdentification,UntaxedAmount,TaxAmount,PayableAmount,ProcessingStatus,
                  ReceivedAt,SellerIdSnapshot,SellerNameSnapshot,SoldByUserId)
                SELECT Id,@Business,@Warehouse,N'Online',@Series,CONCAT(@Marker,N'-',[Index]),@Marker,N'QA',[Index]+1,
                  N'SalesReceipt',CONVERT(nvarchar(36),Id),HASHBYTES('SHA2_256',CONVERT(nvarchar(36),Id)),
                  DATEADD(second,[Index],@At),N'222222222222',10000,0,10000,N'Completed',@At,
                  CASE WHEN [Index]%2=0 THEN @Seller END,N'Vendedor de prueba',@User FROM @Rows;
                DECLARE @Sequence bigint=(SELECT ISNULL(MAX(ProcessingSequence),0) FROM dbo.DocumentProcessingJobs WHERE BusinessId=@Business);
                INSERT dbo.DocumentProcessingJobs(JobId,BusinessId,ProcessingSequence,DocumentId,DocumentType,Status,AvailableAt,CreatedAt)
                SELECT NEWID(),@Business,@Sequence+[Index]+1,Id,N'SalesReceipt',N'Completed',@At,@At FROM @Rows;
                INSERT dbo.DocumentProcessingPayloads(DocumentId,DocumentType,BusinessId,PayloadJson,PayloadHash,AcceptedAt)
                SELECT Id,N'SalesReceipt',@Business,N'{"commercialSnapshot":{"customerName":"Cliente de prueba"}}',
                  HASHBYTES('SHA2_256',CONVERT(nvarchar(36),Id)),@At FROM @Rows;
                INSERT dbo.SalesPayments(DocumentId,PaymentNumber,MethodCode,Amount,RegisteredAt,PaymentMethodName)
                SELECT Id,n.Number,N'Cash',2000,@At,CONCAT(N'Caja ',n.Number)
                FROM @Rows CROSS JOIN(VALUES(1),(2),(3),(4),(5)) n(Number);
                INSERT dbo.Dispatches(DispatchId,TenantId,BusinessId,DispatchNumber,ScheduledDate,DriverUserId,DriverName,Status,CreatedBy,CreatedAt,UpdatedAt)
                VALUES(@Dispatch,@Tenant,@Business,CONCAT(@Marker,N'-DSP'),CONVERT(date,@At),@User,N'Transportador QA',N'Draft',@User,@At,@At);
                INSERT dbo.DispatchSourceDocuments(DispatchSourceDocumentId,DispatchId,SourceDocumentId,SourceDocumentType,
                  DocumentNumberSnapshot,CustomerNameSnapshot,SellerNameSnapshot,DocumentTotalSnapshot,CreditAmountSnapshot,CreatedAt)
                SELECT NEWID(),@Dispatch,Id,N'SalesReceipt',CONCAT(@Marker,N'-',[Index]),N'Cliente QA',N'Vendedor QA',10000,0,@At
                FROM @Rows WHERE [Index] IN(1998,1996);
                UPDATE sale SET CollectionMode=N'Dispatch' FROM dbo.SalesDocuments sale JOIN @Rows input ON input.Id=sale.DocumentId WHERE input.[Index]=1996;

                """,new("@Business",fixture.BusinessId),new("@Warehouse",fixture.WarehouseId),
                new("@Series",fixture.OnlineSalesReceiptSeriesId),new("@User",fixture.UserId),
                new("@Seller",seller),new("@Marker",marker),new("@Json",JsonSerializer.Serialize(rows)),
                new("@Tenant",fixture.TenantId),new("@Dispatch",dispatchId));
            using var scope=fixture.CreateScope();
            var store=scope.ServiceProvider.GetRequiredService<IOnlineSalesHistoryStore>();
            var actor=new OnlineSalesUserIdentity(fixture.UserId,fixture.TenantId,new HashSet<string>{CommercePermissionCodes.SalesReprint});
            var request=new SearchOnlineSalesIssuedSalesRequest(new(fixture.BusinessId),marker,Take:20,
                From:new(2026,11,20),To:new(2026,11,20),DateRangeVersion:2,SellerId:seller,BilledByUserId:fixture.UserId);
            await store.SearchAsync(actor,request,CancellationToken.None);
            var times=new List<double>();var pages=new List<OnlineSalesIssuedSalePage>();
            var database=new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog;
            for(var attempt=0;attempt<8;attempt++)
            {
                using var counter=new InventoryBalanceProcessingTests.CommandCounter(database);
                var watch=Stopwatch.StartNew();
                var page=await store.SearchAsync(actor,request with { Skip=attempt%2*20 },CancellationToken.None);
                times.Add(watch.Elapsed.TotalMilliseconds);pages.Add(page);
                Assert.Equal(2,counter.Count);Assert.Equal(20,page.Items.Count);Assert.True(page.HasMore);
                Assert.All(page.Items,row=>{Assert.Equal(5,row.Payments!.Count);Assert.Equal(row.Total,row.Payments.Sum(payment=>payment.Amount));});
            }
            Assert.Null(pages[0].Items.Single(row=>row.DocumentId==rows[1998].Id).DispatchId);
            Assert.Equal(dispatchId,pages[0].Items.Single(row=>row.DocumentId==rows[1996].Id).DispatchId);
            Assert.Empty(pages[0].Items.Select(row=>row.DocumentId).Intersect(pages[1].Items.Select(row=>row.DocumentId)));
            var p95=times.OrderBy(value=>value).ElementAt((int)Math.Ceiling(times.Count*.95)-1);
            output.WriteLine($"Invoice history:2000 documents/10000 payments;20 rows;2 SQL commands + read transaction begin/commit; first={times[0]:F2}ms,next={times[1]:F2}ms,p95={p95:F2}ms;budget=750ms.");
            Assert.True(p95<750,$"Invoice history p95 {p95:F2}ms exceeds750ms.");
        }
        finally
        {
            // Synthetic history jobs do not reserve the operational cursor.
            // Remove them before other tests exercise the canonical writer.
            await ExecuteAsync("""
                DECLARE @Rows TABLE(Id uniqueidentifier PRIMARY KEY);
                INSERT @Rows SELECT Id FROM OPENJSON(@Json) WITH(Id uniqueidentifier);
                DELETE dbo.DispatchSourceDocuments WHERE DispatchId=@Dispatch;
                DELETE dbo.Dispatches WHERE DispatchId=@Dispatch;
                DELETE payload FROM dbo.DocumentProcessingPayloads payload JOIN @Rows source ON source.Id=payload.DocumentId;
                DELETE job FROM dbo.DocumentProcessingJobs job JOIN @Rows source ON source.Id=job.DocumentId;
                DELETE payment FROM dbo.SalesPayments payment JOIN @Rows source ON source.Id=payment.DocumentId;
                DELETE document FROM dbo.SalesDocuments document JOIN @Rows source ON source.Id=document.DocumentId;
                """,new("@Json",JsonSerializer.Serialize(rows)),new("@Dispatch",dispatchId));
        }
    }

    [Fact]
    public async Task Optional_seller_selection_is_tenant_scoped_versioned_idempotent_and_kept_in_native_upload()
    {
        var sellerId=Guid.NewGuid();var partyId=Guid.NewGuid();var otherTenant=Guid.NewGuid();var otherSeller=Guid.NewGuid();
        await ExecuteAsync("""
            INSERT dbo.Parties(PartyId,TenantId,PartyType,DisplayName,CompletionStatus,IsActive,CreatedBy,CreatedAt)
            VALUES(@Party,@Tenant,N'NaturalPerson',N'Vendedora POS',N'Complete',1,@User,SYSDATETIMEOFFSET());
            INSERT dbo.CommerceSellers(SellerId,TenantId,PartyId,Code,CommissionBasis,CommissionTrigger,IsActive,CreatedAt)
            VALUES(@Seller,@Tenant,@Party,@Code,N'SaleAfterTax',N'Sale',1,SYSDATETIMEOFFSET());
            INSERT dbo.Tenants(TenantId,TenantKey,Name,Email,IsActive,CreatedAt)
            VALUES(@OtherTenant,CONCAT(N'@seller-',REPLACE(CONVERT(nvarchar(36),@OtherTenant),N'-',N'')),N'Ajeno',CONCAT(@OtherTenant,N'@test.local'),1,SYSUTCDATETIME());
            INSERT dbo.Parties(PartyId,TenantId,PartyType,DisplayName,CompletionStatus,IsActive,CreatedAt)
            VALUES(@OtherSeller,@OtherTenant,N'NaturalPerson',N'Vendedor ajeno',N'Complete',1,SYSDATETIMEOFFSET());
            INSERT dbo.CommerceSellers(SellerId,TenantId,PartyId,Code,CommissionBasis,CommissionTrigger,IsActive,CreatedAt)
            VALUES(@OtherSeller,@OtherTenant,@OtherSeller,N'V-AJENO',N'SaleAfterTax',N'Sale',1,SYSDATETIMEOFFSET());
            """,new("@Tenant",fixture.TenantId),new("@Seller",sellerId),new("@Party",partyId),new("@User",fixture.UserId),
            new("@Code",$"V-{sellerId:N}"[..32]),new("@OtherTenant",otherTenant),new("@OtherSeller",otherSeller));
        await ExecuteAsync("""
            IF EXISTS(SELECT 1 FROM dbo.AppUsers WHERE UserId=@User AND PartyId IS NULL)
            BEGIN
              DECLARE @Party uniqueidentifier=NEWID();
              INSERT dbo.Parties(PartyId,TenantId,PartyType,DisplayName,CompletionStatus,IsActive,CreatedBy,CreatedAt)
              SELECT @Party,TenantId,N'NaturalPerson',COALESCE(NULLIF(LTRIM(RTRIM(CONCAT(FirstName,N' ',LastName))),N''),Username),
                N'Complete',1,UserId,SYSDATETIMEOFFSET() FROM dbo.AppUsers WHERE UserId=@User;
              UPDATE dbo.AppUsers SET PartyId=@Party WHERE UserId=@User;
            END;
            """,new SqlParameter("@User",fixture.UserId));
        using var client=fixture.CreateAdminClient(CommercePermissionCodes.SalesCreate,CommercePermissionCodes.SalesReprint);
        var session=await fixture.OpenWorkSessionAsync(client);
        var draft=await OpenAsync(client,session.WorkSessionId);
        using var first=Mutation(HttpMethod.Put,$"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/seller",
            new SelectOnlineSalesDraftSellerRequest(sellerId,draft.Version));
        var key=first.Headers.GetValues("Idempotency-Key").Single();
        using var response=await client.SendAsync(first);response.EnsureSuccessStatusCode();
        var selected=(await response.Content.ReadFromJsonAsync<OnlineSalesDraft>())!;
        Assert.Equal(sellerId,selected.SellerId);Assert.Equal("Vendedora POS",selected.SellerName);
        Assert.Equal(draft.Version+1,selected.Version);
        using var replay=Mutation(HttpMethod.Put,$"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/seller",
            new SelectOnlineSalesDraftSellerRequest(sellerId,draft.Version));
        replay.Headers.Remove("Idempotency-Key");replay.Headers.Add("Idempotency-Key",key);
        using var replayResponse=await client.SendAsync(replay);replayResponse.EnsureSuccessStatusCode();
        Assert.Equal(selected.Version,(await replayResponse.Content.ReadFromJsonAsync<OnlineSalesDraft>())!.Version);
        using var forbidden=Mutation(HttpMethod.Put,$"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/seller",
            new SelectOnlineSalesDraftSellerRequest(otherSeller,selected.Version));
        using var forbiddenResponse=await client.SendAsync(forbidden);Assert.Equal(HttpStatusCode.BadRequest,forbiddenResponse.StatusCode);
        using var options=await client.GetAsync("/api/commerce/v1/parties/role-options?role=Seller&page=1&pageSize=20&search=Vendedora%20POS");
        options.EnsureSuccessStatusCode();Assert.Contains(sellerId.ToString(),await options.Content.ReadAsStringAsync());
        using var uploader=fixture.CreateClient();
        var sale=fixture.CreateUniqueValidRequest() with { SellerId=sellerId };
        using var upload=fixture.CreateUploadMessage(sale);using var uploaded=await uploader.SendAsync(upload);
        Assert.True(uploaded.IsSuccessStatusCode,await uploaded.Content.ReadAsStringAsync());
        using(var history=await client.PostAsJsonAsync("/api/commerce/v1/pos/drafts/sales/search",
            new SearchOnlineSalesIssuedSalesRequest(new(fixture.BusinessId),sale.DocumentNumber.FullNumber,Take:10,DateRangeVersion:2,SellerId:sellerId,BilledByUserId:fixture.UserId)))
        {
            Assert.True(history.IsSuccessStatusCode,await history.Content.ReadAsStringAsync());
            var row=Assert.Single((await history.Content.ReadFromJsonAsync<OnlineSalesIssuedSalePage>())!.Items);
            Assert.Equal(sale.DocumentId,row.DocumentId);Assert.Equal("Vendedora POS",row.SellerName);Assert.NotEmpty(row.Payments!);
            Assert.Equal(sale.CommercialSnapshot.PayableAmount,row.Payments!.Sum(payment=>payment.Amount));
        }
        foreach(var filters in new[]{(Seller:(Guid?)Guid.NewGuid(),BilledBy:(Guid?)fixture.UserId),
            (Seller:(Guid?)sellerId,BilledBy:(Guid?)Guid.NewGuid())})
        {
            using var filtered=await client.PostAsJsonAsync("/api/commerce/v1/pos/drafts/sales/search",
                new SearchOnlineSalesIssuedSalesRequest(new(fixture.BusinessId),sale.DocumentNumber.FullNumber,
                    SellerId:filters.Seller,BilledByUserId:filters.BilledBy));
            filtered.EnsureSuccessStatusCode();Assert.Empty((await filtered.Content.ReadFromJsonAsync<OnlineSalesIssuedSalePage>())!.Items);
        }
        using(var reader=fixture.CreateAdminClient(CommercePermissionCodes.SalesReprint))
        {
            foreach(var role in new[]{("Seller",sellerId),("User",fixture.UserId)})
            {
                using var optionsResponse=await reader.GetAsync($"/api/commerce/v1/parties/role-options?role={role.Item1}&roleId={role.Item2:D}&page=1&pageSize=10");
                optionsResponse.EnsureSuccessStatusCode();Assert.Contains(role.Item2.ToString(),await optionsResponse.Content.ReadAsStringAsync());
            }
            using var employeeOptions=await reader.GetAsync("/api/commerce/v1/parties/role-options?role=Employee&page=1&pageSize=10");
            Assert.Equal(HttpStatusCode.Forbidden,employeeOptions.StatusCode);
        }
        Assert.Equal(sellerId,await ScalarAsync<Guid>("SELECT SellerIdSnapshot FROM dbo.SalesDocuments WHERE DocumentId=@Id;",new SqlParameter("@Id",sale.DocumentId)));
        using var repeat=fixture.CreateUploadMessage(sale);using var repeated=await uploader.SendAsync(repeat);repeated.EnsureSuccessStatusCode();
        Assert.Equal(1,await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.SalesDocuments WHERE DocumentId=@Id;",new SqlParameter("@Id",sale.DocumentId)));
        await ExecuteAsync("UPDATE dbo.CommerceSellers SET IsActive=0 WHERE SellerId=@Id;",new SqlParameter("@Id",sellerId));
        using(var inactiveFilter=await client.GetAsync($"/api/commerce/v1/parties/role-options?role=Seller&roleId={sellerId:D}&includeInactive=true&pageSize=10"))
        {inactiveFilter.EnsureSuccessStatusCode();Assert.Contains(sellerId.ToString(),await inactiveFilter.Content.ReadAsStringAsync());}
        using var inactive=Mutation(HttpMethod.Put,$"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/seller",
            new SelectOnlineSalesDraftSellerRequest(sellerId,selected.Version));
        using var inactiveResponse=await client.SendAsync(inactive);Assert.Equal(HttpStatusCode.BadRequest,inactiveResponse.StatusCode);
        var automatic=await MutateAsync<OnlineSalesDraft>(client,HttpMethod.Put,$"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/seller",
            new SelectOnlineSalesDraftSellerRequest(null,selected.Version));
        Assert.Null(automatic.SellerId);Assert.Null(automatic.SellerName);
    }

    [Fact]
    public async Task Enrolled_pos_downloads_scoped_promotion_and_applies_it_from_sqlite_offline()
    {
        var promotionId = Guid.Empty;
        var productId = Guid.NewGuid();
        var productCategoryId = Guid.NewGuid();
        var taxProfileId = Guid.NewGuid();
        var sqlitePath = Path.Combine(
            Path.GetTempPath(), $"auraly-promotion-sync-{Guid.NewGuid():N}.db");
        var configurationCursor = await ScalarAsync<long>(
            "SELECT ISNULL(MAX(AvailableThroughCursor),0) FROM dbo.PosSynchronizationOutboxMessages WHERE BusinessId=@BusinessId AND Stream=N'Configuration';",
            new SqlParameter("@BusinessId", fixture.BusinessId));
        await ExecuteAsync(
            """
            INSERT dbo.TaxProfiles(TaxProfileId,TenantId,Code,Name,Rate,IsActive,CreatedAt)
            VALUES(@TaxProfileId,@TenantId,@TaxCode,N'Sin impuesto promoción offline',0,1,SYSDATETIMEOFFSET());
            INSERT dbo.ProductCategories(ProductCategoryId,TenantId,Name,IsActive,IsBrowsable,CreatedAt)
            VALUES(@ProductCategoryId,@TenantId,N'Categoría promoción offline',1,1,SYSDATETIMEOFFSET());
            INSERT dbo.Products(
              ProductId,TenantId,ProductCategoryId,CategoryName,ProductCode,Reference,Sku,Name,
              BaseUnitCode,TaxProfileId,ManageStock,IsWeighable,IsActive,Source,Currency,CreatedAt)
            VALUES(
              @ProductId,@TenantId,@ProductCategoryId,N'Categoría promoción offline',@ProductCode,@ProductCode,@ProductCode,
              N'Producto promoción offline',N'EA',@TaxProfileId,0,0,1,0,N'COP',SYSDATETIMEOFFSET());
            INSERT dbo.ProductPrices(
              ProductPriceId,BusinessId,ProductId,Amount,CurrencyCode,ValidFrom,
              RoundingIncrement,RoundingMode,IsActive,CreatedAt)
            VALUES(
              NEWID(),@BusinessId,@ProductId,10000,N'COP',DATEADD(day,-1,SYSDATETIMEOFFSET()),
              1,N'Nearest',1,SYSDATETIMEOFFSET());
            """,
            new("@TenantId", fixture.TenantId),
            new("@BusinessId", fixture.BusinessId), new("@ProductId", productId),
            new("@ProductCategoryId", productCategoryId),
            new("@ProductCode", $"PO-{productId:N}"),
            new("@TaxProfileId", taxProfileId), new("@TaxCode", $"T-{taxProfileId:N}"[..32]));
        try
        {
            using var admin = fixture.CreateAdminClient(
                "promotions.create", "promotions.update", "promotions.delete");
            using var createdResponse = await admin.PostAsJsonAsync(
                $"/api/v1/businesses/{fixture.BusinessId:D}/promotions",
                new CreatePromotionRequest(
                    "Promoción descargable 10", null, true, null, null, 100, false, null,
                    [new PromotionConditionDto(
                        null, PromotionItemType.AnyProduct,
                        null, null, 1m, null)],
                    [new PromotionBenefitDto(
                        null, PromotionBenefitType.PercentageDiscount,
                        PromotionItemType.ProductCategory, null, null,
                        10m, null, null, null,
                        productCategoryId)],
                    false, [fixture.BusinessId]));
            createdResponse.EnsureSuccessStatusCode();
            var createdPromotion = (await createdResponse.Content.ReadFromJsonAsync<PromotionDto>())!;
            promotionId = createdPromotion.PromotionId;
            var createdCursor = await ScalarAsync<long>(
                "SELECT ISNULL(MAX(AvailableThroughCursor),0) FROM dbo.PosSynchronizationOutboxMessages WHERE BusinessId=@BusinessId AND Stream=N'Configuration';",
                new SqlParameter("@BusinessId", fixture.BusinessId));
            Assert.True(createdCursor > configurationCursor);

            var local = new PosCatalogStore($"Data Source={sqlitePath}");
            using (var server = fixture.CreateClient())
            {
                var synchronization = new PosCatalogSynchronizer(
                    server,
                    local,
                    new PosDeviceCredentials(
                        fixture.DeviceId, ServerSliceFixture.DeviceSecret),
                    new PosOperationalScope(fixture.BusinessId, fixture.WarehouseId));
                await synchronization.SynchronizeAsync();
            }

            var downloaded = await local.ReadPricingSnapshotAsync();
            Assert.Equal("America/Bogota", downloaded.TimeZone);
            Assert.Equal("America/Bogota", (await local.WorkspaceConfigurationAsync()).TimeZone);
            Assert.Contains(
                downloaded.Promotions ?? [], item => item.PromotionId == promotionId);

            // From this point there is no server client: pricing is resolved only from SQLite.
            var resolved = await local.ResolvePriceAsync(productId, null, 1m);
            Assert.Equal(9_000m, resolved.Amount);
            Assert.Equal("Promotion", resolved.Source);
            Assert.Equal(promotionId, Assert.Single(resolved.PromotionIds!));

            using (var invalidResponse = await admin.PutAsJsonAsync(
                       $"/api/v1/businesses/{fixture.BusinessId:D}/promotions/{promotionId:D}",
                       new UpdatePromotionRequest(
                           createdPromotion.Name, createdPromotion.Description,
                           createdPromotion.IsActive, createdPromotion.StartsAtUtc,
                           createdPromotion.EndsAtUtc, createdPromotion.Priority,
                           createdPromotion.IsCombinable, createdPromotion.CouponCode,
                           createdPromotion.Conditions,
                           [createdPromotion.Benefits[0] with
                           {
                               PromotionBenefitId = Guid.NewGuid(),
                               DiscountPercentage = 20m
                           }],
                           createdPromotion.AppliesToAllBusinesses,
                           createdPromotion.ApplicableBusinessIds)))
                Assert.Equal(HttpStatusCode.BadRequest, invalidResponse.StatusCode);

            using var updatedResponse = await admin.PutAsJsonAsync(
                $"/api/v1/businesses/{fixture.BusinessId:D}/promotions/{promotionId:D}",
                new UpdatePromotionRequest(
                    "Promoción descargable 20", "Actualización completa", true,
                    null, null, 200, true, "",
                    createdPromotion.Conditions,
                    [createdPromotion.Benefits[0] with { DiscountPercentage = 20m }],
                    false, [fixture.BusinessId]));
            updatedResponse.EnsureSuccessStatusCode();
            var updatedPromotion = await updatedResponse.Content.ReadFromJsonAsync<PromotionDto>();
            Assert.NotNull(updatedPromotion);
            Assert.Equal("Promoción descargable 20", updatedPromotion!.Name);
            Assert.Equal("Actualización completa", updatedPromotion.Description);
            Assert.Equal(200, updatedPromotion.Priority);
            Assert.True(updatedPromotion.IsCombinable);
            Assert.Null(updatedPromotion.CouponCode);
            Assert.Equal(
                createdPromotion.Benefits[0].PromotionBenefitId,
                Assert.Single(updatedPromotion.Benefits).PromotionBenefitId);
            Assert.Equal(
                createdPromotion.Conditions[0].PromotionConditionId,
                Assert.Single(updatedPromotion.Conditions).PromotionConditionId);
            var updatedCursor = await ScalarAsync<long>(
                "SELECT ISNULL(MAX(AvailableThroughCursor),0) FROM dbo.PosSynchronizationOutboxMessages WHERE BusinessId=@BusinessId AND Stream=N'Configuration';",
                new SqlParameter("@BusinessId", fixture.BusinessId));
            Assert.True(updatedCursor > createdCursor);
            using (var server = fixture.CreateClient())
            {
                var synchronization = new PosCatalogSynchronizer(
                    server, local,
                    new PosDeviceCredentials(fixture.DeviceId, ServerSliceFixture.DeviceSecret),
                    new PosOperationalScope(fixture.BusinessId, fixture.WarehouseId));
                await synchronization.SynchronizeConfigurationAsync();
            }
            Assert.Equal(8_000m, (await local.ResolvePriceAsync(productId, null, 1m)).Amount);

            using var deactivatedResponse = await admin.DeleteAsync(
                $"/api/v1/businesses/{fixture.BusinessId:D}/promotions/{promotionId:D}");
            Assert.Equal(HttpStatusCode.NoContent, deactivatedResponse.StatusCode);
            var deactivatedCursor = await ScalarAsync<long>(
                "SELECT ISNULL(MAX(AvailableThroughCursor),0) FROM dbo.PosSynchronizationOutboxMessages WHERE BusinessId=@BusinessId AND Stream=N'Configuration';",
                new SqlParameter("@BusinessId", fixture.BusinessId));
            Assert.True(deactivatedCursor > updatedCursor);
            using (var server = fixture.CreateClient())
            {
                var synchronization = new PosCatalogSynchronizer(
                    server, local,
                    new PosDeviceCredentials(fixture.DeviceId, ServerSliceFixture.DeviceSecret),
                    new PosOperationalScope(fixture.BusinessId, fixture.WarehouseId));
                await synchronization.SynchronizeConfigurationAsync();
            }
            var withoutPromotion = await local.ResolvePriceAsync(productId, null, 1m);
            Assert.Equal(10_000m, withoutPromotion.Amount);
            Assert.Equal("Base", withoutPromotion.Source);
        }
        finally
        {
            if (promotionId != Guid.Empty)
                await ExecuteAsync(
                    "DELETE dbo.Promotions WHERE PromotionId=@PromotionId;",
                    new SqlParameter("@PromotionId", promotionId));
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var path in new[] { sqlitePath, sqlitePath + "-wal", sqlitePath + "-shm" })
                if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task Promotion_scope_isolated_by_tenant_and_selected_business()
    {
        var userId = Guid.NewGuid();
        var otherBusinessId = Guid.NewGuid();
        var foreignTenantId = Guid.NewGuid();
        var foreignBusinessId = Guid.NewGuid();
        var scopedPromotionId = Guid.NewGuid();
        var foreignPromotionId = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT dbo.AppUsers(UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,
              FirstName,LastName,IsActive,CreatedAt)
            VALUES(@UserId,@TenantId,@Username,UPPER(@Username),CONCAT(@Username,N'@test.local'),
              UPPER(CONCAT(@Username,N'@test.local')),N'Scope',N'Promotion',1,SYSDATETIMEOFFSET());
            INSERT dbo.Businesses(BusinessId,TenantId,Name,Description,Address,Phone,Email,Website,IsActive,CreatedAt)
            VALUES(@OtherBusinessId,@TenantId,N'Otra sede',N'',N'',N'',CONCAT(@OtherBusinessId,N'@test.local'),N'',1,SYSUTCDATETIME());
            INSERT dbo.Tenants(TenantId,TenantKey,Name,Email,IsActive,CreatedAt)
            VALUES(@ForeignTenantId,CONCAT(N'@foreign-',REPLACE(CONVERT(NVARCHAR(36),@ForeignTenantId),N'-',N'')),
              N'Empresa ajena',CONCAT(@ForeignTenantId,N'@test.local'),1,SYSUTCDATETIME());
            INSERT dbo.Businesses(BusinessId,TenantId,Name,Description,Address,Phone,Email,Website,IsActive,CreatedAt)
            VALUES(@ForeignBusinessId,@ForeignTenantId,N'Sede ajena',N'',N'',N'',CONCAT(@ForeignBusinessId,N'@test.local'),N'',1,SYSUTCDATETIME());

            INSERT dbo.Promotions(PromotionId,TenantId,Name,IsActive,Priority,IsCombinable,CreatedAt)
            VALUES(@ScopedPromotionId,@TenantId,N'Solo otra sede',1,500,0,SYSUTCDATETIME());
            INSERT pricing.PromotionBusinessScopes(PromotionId,BusinessId,TenantId)
            VALUES(@ScopedPromotionId,@OtherBusinessId,@TenantId);
            INSERT dbo.PromotionBenefits(PromotionId,TenantId,BenefitType,TargetItemType,ProductId,DiscountPercentage,CreatedAt)
            VALUES(@ScopedPromotionId,@TenantId,0,1,@ProductId,50,SYSUTCDATETIME());

            INSERT dbo.Promotions(PromotionId,TenantId,Name,IsActive,Priority,IsCombinable,AppliesToAllBusinesses,CreatedAt)
            VALUES(@ForeignPromotionId,@ForeignTenantId,N'Promoción ajena',1,1000,0,1,SYSUTCDATETIME());
            INSERT dbo.PromotionBenefits(PromotionId,TenantId,BenefitType,TargetItemType,ProductId,DiscountPercentage,CreatedAt)
            VALUES(@ForeignPromotionId,@ForeignTenantId,0,1,@ProductId,90,SYSUTCDATETIME());
            """,
            new("@UserId", userId), new("@TenantId", fixture.TenantId),
            new("@Username", $"scope-{userId:N}"), new("@OtherBusinessId", otherBusinessId),
            new("@ForeignTenantId", foreignTenantId), new("@ForeignBusinessId", foreignBusinessId),
            new("@ScopedPromotionId", scopedPromotionId), new("@ForeignPromotionId", foreignPromotionId),
            new("@BusinessId", fixture.BusinessId), new("@ProductId", fixture.ProductId));

        using var client = fixture.CreateUserClient(
            userId, CommercePermissionCodes.SalesCreate,
            "promotions.read");
        using var listResponse = await client.GetAsync(
            $"/api/v1/businesses/{fixture.BusinessId:D}/promotions?page=1&pageSize=100");
        listResponse.EnsureSuccessStatusCode();
        var listed = await listResponse.Content.ReadFromJsonAsync<JsonElement>();
        var listedIds = listed.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("promotionId").GetGuid())
            .ToArray();
        Assert.Contains(scopedPromotionId, listedIds);
        Assert.DoesNotContain(foreignPromotionId, listedIds);

        var workSession = await fixture.OpenWorkSessionAsync(client);
        var context = new OnlineSalesDraftContext(
            fixture.BusinessId, fixture.WarehouseId, workSession.WorkSessionId);

        var isolated = await SearchAsync(client, context);
        Assert.Equal(10_000m, isolated.UnitPrice);
        Assert.Equal("Base", isolated.PriceSource);

        await ExecuteAsync(
            "INSERT pricing.PromotionBusinessScopes(PromotionId,BusinessId,TenantId) VALUES(@PromotionId,@BusinessId,@TenantId);",
            new("@PromotionId", scopedPromotionId), new("@BusinessId", fixture.BusinessId),
            new("@TenantId", fixture.TenantId));
        var included = await SearchAsync(client, context);
        Assert.Equal(5_000m, included.UnitPrice);
        Assert.Equal("Promotion", included.PriceSource);

        await ExecuteAsync(
            "DELETE dbo.Promotions WHERE PromotionId IN (@ScopedPromotionId,@ForeignPromotionId);",
            new("@ScopedPromotionId", scopedPromotionId), new("@ForeignPromotionId", foreignPromotionId));
    }

    [Fact]
    public async Task Online_capture_uses_customer_pricing_and_supports_line_commands()
    {
        var userId = Guid.NewGuid();
        var partyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var partySiteId = Guid.NewGuid();
        var priceChannelId = Guid.NewGuid();
        var priceChannelItemId = Guid.NewGuid();
        var volumePriceChannelItemId = Guid.NewGuid();
        var areaId = Guid.NewGuid();
        var subgroupId = Guid.NewGuid();
        var brandId = Guid.NewGuid();
        var taxProfileId = Guid.NewGuid();
        var categoryExclusionId = Guid.NewGuid();
        var barcodeId = Guid.NewGuid();
        var promotionId = Guid.NewGuid();
        var promotionConditionId = Guid.NewGuid();
        var promotionBenefitId = Guid.NewGuid();
        var barcode = $"770{Random.Shared.NextInt64(1_000_000_000, 9_999_999_999)}";
        await ExecuteAsync(
            """
            DECLARE @CountryId UNIQUEIDENTIFIER,@DivisionId UNIQUEIDENTIFIER,@CityId UNIQUEIDENTIFIER;
            SELECT TOP(1) @CountryId=country.CountryId,
                          @DivisionId=division.AdministrativeDivisionId,
                          @CityId=city.CityId
            FROM dbo.Cities city
            JOIN dbo.AdministrativeDivisions division
              ON division.AdministrativeDivisionId=city.AdministrativeDivisionId
            JOIN dbo.Countries country ON country.CountryId=division.CountryId
            WHERE city.IsActive=1 AND division.IsActive=1 AND country.IsActive=1;

            INSERT dbo.AppUsers(
              UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,FirstName,LastName,
              IsActive,CreatedAt)
            VALUES(
              @UserId,@TenantId,@Username,@NormalizedUsername,
              CONCAT(@Username,N'@test.local'),UPPER(CONCAT(@Username,N'@test.local')),N'Venta',N'Online',
              1,SYSDATETIMEOFFSET());
            INSERT dbo.Parties(
              PartyId,TenantId,PartyType,DisplayName,CompletionStatus,IsActive,
              CreatedBy,CreatedAt)
            VALUES(
              @PartyId,@TenantId,N'NaturalPerson',N'Cliente canal online',
              N'Incomplete',1,@UserId,SYSDATETIMEOFFSET());
            INSERT dbo.Customers(
              CustomerId,PartyId,TenantId,IsActive,CreatedBy,CreatedAt)
            VALUES(
              @CustomerId,@PartyId,@TenantId,1,@UserId,SYSDATETIMEOFFSET());
            INSERT dbo.PartySites(
              PartySiteId,PartyId,Code,Name,CountryId,AdministrativeDivisionId,
              CityId,AddressLine,IsPrimary,IsActive,CreatedBy,CreatedAt)
            VALUES(@PartySiteId,@PartyId,N'PRINCIPAL',N'Sede principal',@CountryId,
              @DivisionId,@CityId,N'Calle prueba 1',1,1,@UserId,SYSDATETIMEOFFSET());
            INSERT dbo.PriceChannels(
              PriceChannelId,TenantId,Code,Name,Strategy,IsActive,CreatedAt,ScopeKind,IndependentBusinessId)
            VALUES(
              @PriceChannelId,@TenantId,@ChannelCode,N'Canal online',N'TieredProductPrice',1,SYSDATETIMEOFFSET(),'Independent',@BusinessId);
            INSERT dbo.PriceChannelItems(
              PriceChannelItemId,PriceChannelId,ProductId,MinimumQuantity,Amount,
              CurrencyCode,ValidFrom,ValidUntil,IsActive,CreatedAt)
            VALUES(
              @PriceChannelItemId,@PriceChannelId,@ProductId,1,8000,N'COP',
              DATEADD(day,-2,SYSDATETIMEOFFSET()),DATEADD(day,-1,SYSDATETIMEOFFSET()),1,SYSDATETIMEOFFSET());
            INSERT dbo.PriceChannelItems(
              PriceChannelItemId,PriceChannelId,ProductId,MinimumQuantity,Amount,
              CurrencyCode,ValidFrom,IsActive,CreatedAt)
            VALUES(
              @VolumePriceChannelItemId,@PriceChannelId,@ProductId,3,7000,N'COP',
              DATEADD(day,-1,SYSDATETIMEOFFSET()),1,SYSDATETIMEOFFSET());
            -- Same product, threshold and site, but this channel is not assigned to the customer.
            DECLARE @OtherChannel uniqueidentifier=NEWID();
            INSERT dbo.PriceChannels(PriceChannelId,TenantId,Code,Name,Strategy,IsActive,CreatedAt,ScopeKind,IndependentBusinessId)
            VALUES(@OtherChannel,@TenantId,CONCAT(@ChannelCode,'-B'),N'Otro canal',N'TieredProductPrice',
              1,SYSDATETIMEOFFSET(),'Independent',@BusinessId);
            INSERT dbo.PriceChannelItems(PriceChannelItemId,PriceChannelId,ProductId,MinimumQuantity,Amount,
              CurrencyCode,ValidFrom,IsActive,CreatedAt)
            VALUES(NEWID(),@OtherChannel,@ProductId,1,3500,N'COP',SYSDATETIMEOFFSET(),1,SYSDATETIMEOFFSET());
            INSERT dbo.CustomerPricingSettings(
              CustomerId,PriceChannelId,UpdatedBy,UpdatedAt)
            VALUES(
              @CustomerId,@PriceChannelId,@UserId,SYSDATETIMEOFFSET());
            INSERT dbo.ProductCategories(ProductCategoryId,TenantId,Name,CreatedAt)
            VALUES(@AreaId,@TenantId,N'Área excluible',SYSUTCDATETIME());
            INSERT dbo.ProductCategories(
              ProductCategoryId,TenantId,ParentProductCategoryId,Name,CreatedAt)
            VALUES(@SubgroupId,@TenantId,@AreaId,N'Subgrupo excluible',SYSUTCDATETIME());
            INSERT dbo.ProductBrands(ProductBrandId,TenantId,Name,IsActive,CreatedAt)
            VALUES(@BrandId,@TenantId,N'Marca excluible',1,SYSDATETIMEOFFSET());
            INSERT dbo.TaxProfiles(TaxProfileId,TenantId,Code,Name,Rate,IsActive,CreatedAt)
            VALUES(@TaxProfileId,@TenantId,@TaxCode,N'IVA prueba canal',0,1,SYSDATETIMEOFFSET());
            UPDATE dbo.Products
            SET ProductCode=N'P-E2E',BaseUnitCode=N'EA',TaxProfileId=@TaxProfileId,
                ProductCategoryId=@SubgroupId, ProductBrandId=@BrandId
            WHERE ProductId=@ProductId AND TenantId=@TenantId;
            INSERT dbo.ProductBarcodes(
              ProductBarcodeId,TenantId,ProductId,Barcode,IsPrimary,IsActive,CreatedAt)
            VALUES(
              @BarcodeId,@TenantId,@ProductId,@Barcode,1,1,SYSDATETIMEOFFSET());
            UPDATE dbo.Tenants SET AllowPromotionChannelCombination=0 WHERE TenantId=@TenantId;
            INSERT dbo.Promotions(PromotionId,TenantId,Name,IsActive,Priority,IsCombinable,CreatedAt)
            VALUES(@PromotionId,@TenantId,N'Promoción online 10',1,100,0,SYSUTCDATETIME());
            INSERT pricing.PromotionBusinessScopes(PromotionId,BusinessId,TenantId)
            VALUES(@PromotionId,@BusinessId,@TenantId);
            INSERT dbo.PromotionConditions(
              PromotionConditionId,PromotionId,TenantId,ItemType,ProductId,MinQuantity,CreatedAt)
            VALUES(@PromotionConditionId,@PromotionId,@TenantId,1,@ProductId,1,SYSUTCDATETIME());
            INSERT dbo.PromotionBenefits(
              PromotionBenefitId,PromotionId,TenantId,BenefitType,TargetItemType,ProductId,
              DiscountPercentage,CreatedAt)
            VALUES(@PromotionBenefitId,@PromotionId,@TenantId,0,1,@ProductId,10,SYSUTCDATETIME());
            """,
            new("@UserId", userId),
            new("@TenantId", fixture.TenantId),
            new("@Username", $"online-{userId:N}"),
            new("@NormalizedUsername", $"ONLINE-{userId:N}".ToUpperInvariant()),
            new("@PartyId", partyId),
            new("@CustomerId", customerId),
            new("@PartySiteId", partySiteId),
            new("@BusinessId", fixture.BusinessId),
            new("@PriceChannelId", priceChannelId),
            new("@ChannelCode", $"C-{priceChannelId:N}"[..20]),
            new("@PriceChannelItemId", priceChannelItemId),
            new("@VolumePriceChannelItemId", volumePriceChannelItemId),
            new("@AreaId", areaId),
            new("@SubgroupId", subgroupId),
            new("@BrandId", brandId),
            new("@TaxProfileId", taxProfileId),
            new("@TaxCode", $"C-{taxProfileId:N}"[..16]),
            new("@ProductId", fixture.ProductId),
            new("@BarcodeId", barcodeId),
            new("@Barcode", barcode),
            new("@PromotionId", promotionId),
            new("@PromotionConditionId", promotionConditionId),
            new("@PromotionBenefitId", promotionBenefitId));

        using var client = fixture.CreateUserClient(
            userId,
            CommercePermissionCodes.SalesCreate,
            CommercePermissionCodes.SalesChangePrice,
            CommercePermissionCodes.SalesSelectPriceChannel,
            CommercePermissionCodes.SalesReadCostAndMargin,
            CommercePermissionCodes.SalesRemoveLine,
            "orders.create");
        var workSession = await fixture.OpenWorkSessionAsync(client);
        var draft = await OpenAsync(client, workSession.WorkSessionId);
        var context = new OnlineSalesDraftContext(
            fixture.BusinessId, fixture.WarehouseId, workSession.WorkSessionId);

        using (var searchResponse = await client.PostAsJsonAsync(
                   "/api/commerce/v1/pos/drafts/products/search",
                   new SearchOnlineSalesRequest(context, "P-E2E", 0, 50, customerId)))
        {
            searchResponse.EnsureSuccessStatusCode();
            var products = await searchResponse.Content.ReadFromJsonAsync<OnlineSalesProductPage>();
            var product = Assert.Single(products!.Items, item => item.ProductId == fixture.ProductId);
            Assert.Equal(9_000m, product.UnitPrice);
            Assert.Equal("Promotion", product.PriceSource);
        }

        await ExecuteAsync(
            "UPDATE dbo.Tenants SET AllowPromotionChannelCombination=1 WHERE TenantId=@TenantId;",
            new SqlParameter("@TenantId", fixture.TenantId));
        using (var combinedSearchResponse = await client.PostAsJsonAsync(
                   "/api/commerce/v1/pos/drafts/products/search",
                   new SearchOnlineSalesRequest(context, "P-E2E", 0, 50, customerId)))
        {
            combinedSearchResponse.EnsureSuccessStatusCode();
            var products = await combinedSearchResponse.Content.ReadFromJsonAsync<OnlineSalesProductPage>();
            var product = Assert.Single(products!.Items, item => item.ProductId == fixture.ProductId);
            Assert.Equal(7_200m, product.UnitPrice);
            Assert.Equal("Promotion+PriceChannel", product.PriceSource);
        }
        await ExecuteAsync(
            "DELETE dbo.Promotions WHERE PromotionId=@PromotionId; UPDATE dbo.Tenants SET AllowPromotionChannelCombination=0 WHERE TenantId=@TenantId;",
            new SqlParameter("@PromotionId", promotionId),
            new SqlParameter("@TenantId", fixture.TenantId));
        using (var channelSearchResponse = await client.PostAsJsonAsync(
                   "/api/commerce/v1/pos/drafts/products/search",
                   new SearchOnlineSalesRequest(context, "P-E2E", 0, 50, customerId)))
        {
            channelSearchResponse.EnsureSuccessStatusCode();
            var products = await channelSearchResponse.Content.ReadFromJsonAsync<OnlineSalesProductPage>();
            var product = Assert.Single(products!.Items, item => item.ProductId == fixture.ProductId);
            Assert.Equal(8_000m, product.UnitPrice);
            Assert.Equal("PriceChannel", product.PriceSource);
        }

        await ExecuteAsync(
            "UPDATE dbo.PriceChannels SET IsActive=0 WHERE PriceChannelId=@PriceChannelId;",
            new SqlParameter("@PriceChannelId", priceChannelId));
        using (var inactiveChannelSearch = await client.PostAsJsonAsync(
                   "/api/commerce/v1/pos/drafts/products/search",
                   new SearchOnlineSalesRequest(context, "P-E2E", 0, 50, customerId)))
        {
            inactiveChannelSearch.EnsureSuccessStatusCode();
            var products = await inactiveChannelSearch.Content.ReadFromJsonAsync<OnlineSalesProductPage>();
            var product = Assert.Single(products!.Items, item => item.ProductId == fixture.ProductId);
            Assert.Equal(10_000m, product.UnitPrice);
            Assert.Equal("Base", product.PriceSource);
        }
        await ExecuteAsync(
            "UPDATE dbo.PriceChannels SET IsActive=1,ScopeKind='Shared',IndependentBusinessId=NULL WHERE PriceChannelId=@Channel;",
            new SqlParameter("@Channel", priceChannelId));
        using (var outsideScope = await client.PostAsJsonAsync("/api/commerce/v1/pos/drafts/products/search",
                   new SearchOnlineSalesRequest(context, "P-E2E", 0, 50, customerId)))
        {
            outsideScope.EnsureSuccessStatusCode();
            var page = await outsideScope.Content.ReadFromJsonAsync<OnlineSalesProductPage>();
            var product = Assert.Single(page!.Items, item => item.ProductId == fixture.ProductId);
            Assert.Equal(10_000m, product.UnitPrice);
            Assert.Equal("Base", product.PriceSource);
        }
        await ExecuteAsync(
            "UPDATE dbo.PriceChannels SET ScopeKind='Independent',IndependentBusinessId=@Site WHERE PriceChannelId=@Channel;",
            new SqlParameter("@Site", fixture.BusinessId), new SqlParameter("@Channel", priceChannelId));

        using (var catalogResponse = await client.PostAsJsonAsync(
                   "/api/commerce/v1/seller-orders/catalog",
                   new { businessId = fixture.BusinessId, warehouseId = fixture.WarehouseId,
                       customerId, search = "P-E2E", skip = 0, take = 50 }))
        {
            catalogResponse.EnsureSuccessStatusCode();
            var catalog = await catalogResponse.Content.ReadFromJsonAsync<JsonElement>();
            var product = Assert.Single(catalog.GetProperty("items").EnumerateArray()
                .Where(item => item.GetProperty("productId").GetGuid() == fixture.ProductId));
            Assert.True(product.TryGetProperty("reference", out _));
            Assert.Equal(8_000m, product.GetProperty("unitPrice").GetDecimal());
            Assert.Equal("PriceChannel", product.GetProperty("priceSource").GetString());
        }

        await ExecuteAsync(
            "UPDATE dbo.PriceChannels SET Strategy=N'ProductMarginAdjustment',Value=10,ScopeKind='All',IndependentBusinessId=NULL WHERE PriceChannelId=@PriceChannelId;",
            new SqlParameter("@PriceChannelId", priceChannelId));
        decimal salesAdjustmentPrice;
        using (var adjustedSearchResponse = await client.PostAsJsonAsync(
                   "/api/commerce/v1/pos/drafts/products/search",
                   new SearchOnlineSalesRequest(context, "P-E2E", 0, 50, customerId)))
        {
            adjustedSearchResponse.EnsureSuccessStatusCode();
            var products = await adjustedSearchResponse.Content.ReadFromJsonAsync<OnlineSalesProductPage>();
            var product = Assert.Single(products!.Items, item => item.ProductId == fixture.ProductId);
            salesAdjustmentPrice = product.UnitPrice;
            Assert.True(salesAdjustmentPrice > 0);
            Assert.Equal("PriceChannel", product.PriceSource);
        }
        using (var adjustedCatalogResponse = await client.PostAsJsonAsync(
                   "/api/commerce/v1/seller-orders/catalog",
                   new { businessId = fixture.BusinessId, warehouseId = fixture.WarehouseId,
                       customerId, search = "P-E2E", skip = 0, take = 50 }))
        {
            adjustedCatalogResponse.EnsureSuccessStatusCode();
            var catalog = await adjustedCatalogResponse.Content.ReadFromJsonAsync<JsonElement>();
            var product = Assert.Single(catalog.GetProperty("items").EnumerateArray()
                .Where(item => item.GetProperty("productId").GetGuid() == fixture.ProductId));
            Assert.Equal(salesAdjustmentPrice, product.GetProperty("unitPrice").GetDecimal());
            Assert.Equal("PriceChannel", product.GetProperty("priceSource").GetString());
        }
        await ExecuteAsync(
            "UPDATE dbo.PriceChannels SET Strategy=N'TieredProductPrice',Value=NULL,ScopeKind='Independent',IndependentBusinessId=@Site WHERE PriceChannelId=@PriceChannelId;",
            new SqlParameter("@PriceChannelId", priceChannelId), new SqlParameter("@Site", fixture.BusinessId));

        await ExecuteAsync(
            """
            INSERT dbo.PriceChannelExclusions(
              PriceChannelExclusionId,PriceChannelId,ScopeType,ProductCategoryId,CreatedAt)
            VALUES(@ExclusionId,@PriceChannelId,N'Category',@AreaId,SYSDATETIMEOFFSET());
            """,
            new("@ExclusionId", categoryExclusionId),
            new("@PriceChannelId", priceChannelId),
            new("@AreaId", areaId));

        using (var excludedSearchResponse = await client.PostAsJsonAsync(
                   "/api/commerce/v1/pos/drafts/products/search",
                   new SearchOnlineSalesRequest(context, "P-E2E", 0, 50, customerId)))
        {
            excludedSearchResponse.EnsureSuccessStatusCode();
            var products = await excludedSearchResponse.Content.ReadFromJsonAsync<OnlineSalesProductPage>();
            var product = Assert.Single(products!.Items, item => item.ProductId == fixture.ProductId);
            Assert.Equal(10_000m, product.UnitPrice);
            Assert.Equal("Base", product.PriceSource);
        }

        using (var excludedCatalogResponse = await client.PostAsJsonAsync(
                   "/api/commerce/v1/seller-orders/catalog",
                   new { businessId = fixture.BusinessId, warehouseId = fixture.WarehouseId,
                       customerId, search = "P-E2E", skip = 0, take = 50 }))
        {
            excludedCatalogResponse.EnsureSuccessStatusCode();
            var catalog = await excludedCatalogResponse.Content.ReadFromJsonAsync<JsonElement>();
            var product = Assert.Single(catalog.GetProperty("items").EnumerateArray()
                .Where(item => item.GetProperty("productId").GetGuid() == fixture.ProductId));
            Assert.Equal(10_000m, product.GetProperty("unitPrice").GetDecimal());
            Assert.Equal("Base", product.GetProperty("priceSource").GetString());
        }

        var localPath = Path.Combine(Path.GetTempPath(),$"auraly-channel-rules-{Guid.NewGuid():N}.db");
        try
        {
            var local = new PosCatalogStore($"Data Source={localPath}");
            using (var server = fixture.CreateClient())
                await new PosCatalogSynchronizer(
                    server,local,
                    new PosDeviceCredentials(fixture.DeviceId,ServerSliceFixture.DeviceSecret),
                    new PosOperationalScope(fixture.BusinessId,fixture.WarehouseId))
                    .SynchronizeAsync();

            var downloaded = await local.ReadPricingSnapshotAsync();
            Assert.Single(downloaded.PriceChannels,value => value.PriceChannelId==priceChannelId);
            Assert.Equal(2,downloaded.PriceChannelTiers.Count(value => value.PriceChannelId==priceChannelId));
            Assert.Contains(downloaded.PriceChannelExclusions,value =>
                value.PriceChannelId==priceChannelId && value.ProductCategoryId==areaId);
            var excludedOffline = await local.ResolvePriceAsync(fixture.ProductId,customerId,1m);
            Assert.Equal(10_000m,excludedOffline.Amount);
            Assert.Equal("Base",excludedOffline.Source);

            await ExecuteAsync(
                """
                DELETE dbo.PriceChannelExclusions
                WHERE PriceChannelExclusionId=@ExclusionId;

                DECLARE @Cursor BIGINT;
                SELECT @Cursor=ISNULL(MAX(AvailableThroughCursor),0)+1
                FROM dbo.PosSynchronizationOutboxMessages WITH(UPDLOCK,HOLDLOCK)
                WHERE BusinessId=@BusinessId AND Stream=N'Configuration';
                INSERT dbo.PosSynchronizationOutboxMessages(
                  NotificationId,BusinessId,Stream,AvailableThroughCursor,OccurredAt)
                VALUES(NEWID(),@BusinessId,N'Configuration',@Cursor,SYSDATETIMEOFFSET());
                """,
                new SqlParameter("@ExclusionId", categoryExclusionId),
                new SqlParameter("@BusinessId", fixture.BusinessId));
            using (var server = fixture.CreateClient())
                await new PosCatalogSynchronizer(
                    server,local,
                    new PosDeviceCredentials(fixture.DeviceId,ServerSliceFixture.DeviceSecret),
                    new PosOperationalScope(fixture.BusinessId,fixture.WarehouseId))
                    .SynchronizeConfigurationAsync();
            var oneOffline = await local.ResolvePriceAsync(fixture.ProductId,customerId,1m);
            var threeOffline = await local.ResolvePriceAsync(fixture.ProductId,customerId,3m);
            Assert.Equal(8_000m,oneOffline.Amount);
            Assert.Equal(7_000m,threeOffline.Amount);
            Assert.All(new[] { oneOffline,threeOffline },value => Assert.Equal("PriceChannel",value.Source));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var path in new[] { localPath,localPath+"-wal",localPath+"-shm" })
                if (File.Exists(path)) File.Delete(path);
        }

        var captured = await MutateAsync<OnlineSalesDraft>(
            client,
            HttpMethod.Post,
            $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/items",
            new AddOnlineSalesDraftItemRequest(barcode, 1m, draft.Version));
        var baseLine = Assert.Single(captured.Lines);
        Assert.Equal(10_000m, baseLine.UnitPrice);
        Assert.Equal("Base", baseLine.PriceSource);

        var selected = await MutateAsync<OnlineSalesCustomerSelection>(
            client,
            HttpMethod.Put,
            $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/customer",
            new SelectOnlineSalesDraftCustomerRequest(customerId, captured.Version, partySiteId));
        Assert.NotNull(selected.Customer);
        Assert.Equal(customerId, selected.Customer.CustomerId);
        var customerLine = Assert.Single(selected.Draft.Lines);
        Assert.Equal(8_000m, customerLine.UnitPrice);
        Assert.Equal("PriceChannel", customerLine.PriceSource);

        var discounted = await MutateAsync<OnlineSalesDraft>(
            client,
            HttpMethod.Put,
            $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/lines/{customerLine.LineId:D}/discount",
            new SetOnlineSalesDraftDiscountRequest(1_000m, selected.Draft.Version));
        Assert.Equal(7_000m, discounted.PayableAmount);

        var changed = await MutateAsync<OnlineSalesDraft>(
            client,
            HttpMethod.Put,
            $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/lines/{customerLine.LineId:D}/quantity",
            new ChangeOnlineSalesDraftQuantityRequest(2m, discounted.Version));
        Assert.Equal(15_000m, changed.PayableAmount);

        var withAnotherLine = await MutateAsync<OnlineSalesDraft>(
            client,
            HttpMethod.Post,
            $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/items",
            new AddOnlineSalesDraftItemRequest(barcode, 1m, changed.Version));
        Assert.Equal(2, withAnotherLine.Lines.Count);
        Assert.Equal(8_000m, withAnotherLine.Lines.Single(line => line.LineId == customerLine.LineId).UnitPrice);
        Assert.Equal(7_000m, withAnotherLine.Lines.Single(line => line.LineId != customerLine.LineId).UnitPrice);
        Assert.Equal(22_000m, withAnotherLine.PayableAmount);

        var pathPrefix = $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}";
        using (var cashier = fixture.CreateUserClient(userId, CommercePermissionCodes.SalesCreate))
        {
            using var forbidden = Mutation(HttpMethod.Put, pathPrefix + "/price-channel",
                new SelectSalesPriceChannelRequest(null,withAnotherLine.Version));
            using var denied = await cashier.SendAsync(forbidden);
            Assert.Equal(System.Net.HttpStatusCode.Forbidden, denied.StatusCode);
        }
        var options = await client.GetFromJsonAsync<RestaurantPriceChannelOption[]>(
            pathPrefix + "/price-channels?search=Otro%20canal&skip=0&take=20");
        var other = Assert.Single(options!);
        var note = new string('a', 800);
        var annotated = await MutateAsync<OnlineSalesDraft>(client, HttpMethod.Put, pathPrefix + "/observation",
            new SetOrderObservationRequest(note,withAnotherLine.Version));
        Assert.Equal(withAnotherLine.PayableAmount,annotated.PayableAmount);
        var channel = await MutateAsync<OnlineSalesDraft>(client, HttpMethod.Put, pathPrefix + "/price-channel",
            new SelectSalesPriceChannelRequest(other.PriceChannelId,annotated.Version));
        Assert.Equal(note,channel.Observation);
        Assert.Equal(other.Name,channel.SelectedPriceChannelName);
        // La tarifa de 3500 está por debajo del costo promedio de 6000.
        Assert.Equal(18_000m,channel.PayableAmount);
        Assert.All(channel.Lines,line=>Assert.Equal(6_000m,line.UnitPrice));
        using (var results = await client.PostAsJsonAsync("/api/commerce/v1/pos/drafts/products/search",
                   new SearchOnlineSalesRequest(context, "P-E2E", 0, 50, customerId)))
        {
            results.EnsureSuccessStatusCode();
            var products = await results.Content.ReadFromJsonAsync<OnlineSalesProductPage>();
            Assert.Equal(6_000m,products!.Items.Single(row=>row.ProductId==fixture.ProductId).UnitPrice);
        }
        var restored = await MutateAsync<OnlineSalesDraft>(client, HttpMethod.Put, pathPrefix + "/price-channel",
            new SelectSalesPriceChannelRequest(null,channel.Version));
        Assert.Null(restored.SelectedPriceChannelId);
        Assert.All(restored.Lines,line=>Assert.Equal(7_000m,line.UnitPrice));
        Assert.Equal(21_000m,restored.PayableAmount);

        var removed = await MutateAsync<OnlineSalesDraft>(
            client,
            HttpMethod.Post,
            $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/lines/{customerLine.LineId:D}/remove",
            new RemoveOnlineSalesDraftLineRequest(restored.Version));
        var remaining = Assert.Single(removed.Lines);
        Assert.Equal(8_000m, remaining.UnitPrice);
        Assert.Equal(8_000m, removed.PayableAmount);

        var emptied = await MutateAsync<OnlineSalesDraft>(
            client,
            HttpMethod.Post,
            $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/lines/{remaining.LineId:D}/remove",
            new RemoveOnlineSalesDraftLineRequest(removed.Version));
        Assert.Empty(emptied.Lines);
        Assert.Equal(0m, emptied.PayableAmount);
    }

    [Fact]
    public async Task Online_draft_reprices_when_buy_two_get_one_enters_and_leaves_eligibility()
    {
        var userId = Guid.NewGuid();
        var promotionId = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT dbo.AppUsers(
              UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,FirstName,LastName,
              IsActive,CreatedAt)
            VALUES(@UserId,@TenantId,@Username,UPPER(@Username),CONCAT(@Username,N'@test.local'),
              UPPER(CONCAT(@Username,N'@test.local')),N'Promo',N'Online',1,SYSDATETIMEOFFSET());
            UPDATE dbo.Tenants SET AllowPromotionChannelCombination=0 WHERE TenantId=@TenantId;
            INSERT dbo.Promotions(PromotionId,TenantId,Name,IsActive,Priority,IsCombinable,CreatedAt)
            VALUES(@PromotionId,@TenantId,N'Compra dos y recibe uno',1,100,0,SYSUTCDATETIME());
            INSERT pricing.PromotionBusinessScopes(PromotionId,BusinessId,TenantId)
            VALUES(@PromotionId,@BusinessId,@TenantId);
            INSERT dbo.PromotionConditions(PromotionId,TenantId,ItemType,ProductId,MinQuantity,CreatedAt)
            VALUES(@PromotionId,@TenantId,1,@ProductId,3,SYSUTCDATETIME());
            INSERT dbo.PromotionBenefits(
              PromotionId,TenantId,BenefitType,TargetItemType,ProductId,AppliesToQuantity,CreatedAt)
            VALUES(@PromotionId,@TenantId,3,1,@ProductId,1,SYSUTCDATETIME());
            """,
            new("@UserId", userId), new("@TenantId", fixture.TenantId),
            new("@Username", $"promo-{userId:N}"), new("@PromotionId", promotionId),
            new("@BusinessId", fixture.BusinessId), new("@ProductId", fixture.ProductId));
        try
        {
            using var client = fixture.CreateUserClient(
                userId, CommercePermissionCodes.SalesCreate,
                CommercePermissionCodes.SalesRestartDraft);
            var session = await fixture.OpenWorkSessionAsync(client);
            var draft = await OpenAsync(client, session.WorkSessionId);
            var captured = await MutateAsync<OnlineSalesDraft>(
                client, HttpMethod.Post,
                $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/items",
                new AddOnlineSalesDraftItemRequest("P-E2E", 1m, draft.Version));
            var line = Assert.Single(captured.Lines);
            Assert.Equal(10_000m, line.UnitPrice);

            var eligible = await MutateAsync<OnlineSalesDraft>(
                client, HttpMethod.Put,
                $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/lines/{line.LineId:D}/quantity",
                new ChangeOnlineSalesDraftQuantityRequest(3m, captured.Version));
            var promoted = Assert.Single(eligible.Lines);
            Assert.Equal(20_000m, eligible.PayableAmount, 2);
            Assert.Equal("Promotion", promoted.PriceSource);

            var noLongerEligible = await MutateAsync<OnlineSalesDraft>(
                client, HttpMethod.Put,
                $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/lines/{line.LineId:D}/quantity",
                new ChangeOnlineSalesDraftQuantityRequest(2m, eligible.Version));
            Assert.Equal(20_000m, noLongerEligible.PayableAmount, 2);
            Assert.Equal("Base", Assert.Single(noLongerEligible.Lines).PriceSource);

            var empty = await MutateAsync<OnlineSalesDraft>(
                client, HttpMethod.Post,
                $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/reset",
                new ResetOnlineSalesDraftRequest(noLongerEligible.Version));
            var directlyEligible = await MutateAsync<OnlineSalesDraft>(
                client, HttpMethod.Post,
                $"/api/commerce/v1/pos/drafts/{empty.DraftId:D}/items",
                new AddOnlineSalesDraftItemRequest("P-E2E", 3m, empty.Version));
            Assert.Equal(3m, Assert.Single(directlyEligible.Lines).Quantity);
            Assert.Equal(20_000m, directlyEligible.PayableAmount, 2);
            Assert.Equal("Promotion", directlyEligible.Lines[0].PriceSource);
        }
        finally
        {
            await ExecuteAsync(
                "DELETE dbo.Promotions WHERE PromotionId=@PromotionId;",
                new SqlParameter("@PromotionId", promotionId));
        }
    }

    [Fact]
    public async Task Online_capture_respects_warehouse_negative_policy()
    {
        var userId = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT dbo.AppUsers(
              UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,FirstName,LastName,
              IsActive,CreatedAt)
            VALUES(
              @UserId,@TenantId,@Username,@NormalizedUsername,
              CONCAT(@Username,N'@test.local'),UPPER(CONCAT(@Username,N'@test.local')),N'Venta',N'Inventario',
              1,SYSDATETIMEOFFSET());
            UPDATE dbo.Warehouses
            SET AllowNegativeStockSales=1
            WHERE WarehouseId=@WarehouseId;
            """,
            new("@UserId", userId),
            new("@TenantId", fixture.TenantId),
            new("@Username", $"stock-{userId:N}"),
            new("@NormalizedUsername", $"STOCK-{userId:N}".ToUpperInvariant()),
            new("@WarehouseId", fixture.WarehouseId));
        try
        {
            using var client = fixture.CreateUserClient(
                userId,
                CommercePermissionCodes.SalesCreate);
            var workSession = await fixture.OpenWorkSessionAsync(client);
            var draft = await OpenAsync(client, workSession.WorkSessionId);
            var captured = await MutateAsync<OnlineSalesDraft>(
                client,
                HttpMethod.Post,
                $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/items",
                new AddOnlineSalesDraftItemRequest("P-E2E", 1m, draft.Version));
            var line = Assert.Single(captured.Lines);
            var negativeAllowed = await MutateAsync<OnlineSalesDraft>(
                client,
                HttpMethod.Put,
                $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/lines/{line.LineId:D}/quantity",
                new ChangeOnlineSalesDraftQuantityRequest(999_999m, captured.Version));
            Assert.Equal(999_999m, Assert.Single(negativeAllowed.Lines).Quantity);
            await ExecuteAsync(
                "UPDATE dbo.Warehouses SET AllowNegativeStockSales=0 WHERE WarehouseId=@WarehouseId;",
                new SqlParameter("@WarehouseId", fixture.WarehouseId));
            using var request = Mutation(
                HttpMethod.Put,
                $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/lines/{line.LineId:D}/quantity",
                new ChangeOnlineSalesDraftQuantityRequest(1_000_000m, negativeAllowed.Version));
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var problem = await response.Content.ReadAsStringAsync();
            Assert.Contains("Inventario insuficiente", problem, StringComparison.Ordinal);
            Assert.Contains("Disponible:", problem, StringComparison.Ordinal);
            var unchanged = await OpenAsync(client, workSession.WorkSessionId);
            Assert.Equal(999_999m, Assert.Single(unchanged.Lines).Quantity);
        }
        finally
        {
            await ExecuteAsync(
                """
                UPDATE dbo.Warehouses
                SET AllowNegativeStockSales=1
                WHERE WarehouseId=@WarehouseId;
                """,
                new SqlParameter("@WarehouseId", fixture.WarehouseId));
        }
    }

    [Fact]
    public async Task Online_capture_aggregates_linked_presentations_in_parent_inventory_units()
    {
        var userId = Guid.NewGuid();
        var taxProfileId = Guid.NewGuid();
        var parentProductId = Guid.NewGuid();
        var childProductId = Guid.NewGuid();
        var parentCode = $"ON-P-{parentProductId:N}"[..16];
        var childCode = $"ON-C-{childProductId:N}"[..16];
        await ExecuteAsync(
            """
            INSERT dbo.AppUsers(UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,FirstName,LastName,IsActive,CreatedAt)
            VALUES(@UserId,@TenantId,@Username,UPPER(@Username),CONCAT(@Username,N'@test.local'),UPPER(CONCAT(@Username,N'@test.local')),N'Venta',N'Familia',1,SYSDATETIMEOFFSET());
            UPDATE dbo.Warehouses SET AllowNegativeStockSales=0 WHERE WarehouseId=@WarehouseId;
            INSERT dbo.TaxProfiles(TaxProfileId,TenantId,Code,Name,Rate,IsActive,CreatedAt)
            VALUES(@TaxProfileId,@TenantId,@TaxCode,N'Sin impuesto familia online',0,1,SYSDATETIMEOFFSET());
            INSERT dbo.Products(ProductId,TenantId,ProductCode,Sku,Name,BaseUnitCode,TaxProfileId,ManageStock,IsWeighable,IsActive,Source,Currency,CreatedAt)
            VALUES
              (@ParentProductId,@TenantId,@ParentCode,@ParentCode,N'Padre online',N'EA',@TaxProfileId,1,0,1,0,N'COP',SYSDATETIMEOFFSET()),
              (@ChildProductId,@TenantId,@ChildCode,@ChildCode,N'Media unidad online',N'EA',@TaxProfileId,0,0,1,0,N'COP',SYSDATETIMEOFFSET());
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
            new("@Username", $"online-family-{userId:N}"), new("@WarehouseId", fixture.WarehouseId),
            new("@TaxProfileId", taxProfileId), new("@BusinessId", fixture.BusinessId),
            new("@TaxCode", $"OF-{taxProfileId:N}"[..12]),
            new("@ParentProductId", parentProductId), new("@ChildProductId", childProductId),
            new("@ParentCode", parentCode), new("@ChildCode", childCode));
        try
        {
            using var client = fixture.CreateUserClient(
                userId, CommercePermissionCodes.SalesCreate);
            var workSession = await fixture.OpenWorkSessionAsync(client);
            var draft = await OpenAsync(client, workSession.WorkSessionId);
            var withChild = await MutateAsync<OnlineSalesDraft>(
                client, HttpMethod.Post,
                $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/items",
                new AddOnlineSalesDraftItemRequest(childCode, 8m, draft.Version));

            using (var rejectedRequest = Mutation(
                HttpMethod.Post,
                $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/items",
                new AddOnlineSalesDraftItemRequest(parentCode, 2m, withChild.Version)))
            using (var rejected = await client.SendAsync(rejectedRequest))
            {
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
                Assert.Contains("Inventario insuficiente", await rejected.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }

            var accepted = await MutateAsync<OnlineSalesDraft>(
                client, HttpMethod.Post,
                $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/items",
                new AddOnlineSalesDraftItemRequest(parentCode, 1m, withChild.Version));
            Assert.Equal(2, accepted.Lines.Count);
            Assert.Contains(accepted.Lines, line => line.ProductId == childProductId && line.Quantity == 8m);
            Assert.Contains(accepted.Lines, line => line.ProductId == parentProductId && line.Quantity == 1m);
        }
        finally
        {
            await ExecuteAsync(
                "UPDATE dbo.Warehouses SET AllowNegativeStockSales=1 WHERE WarehouseId=@WarehouseId;",
                new SqlParameter("@WarehouseId", fixture.WarehouseId));
        }
    }

    [Fact]
    public async Task Online_capture_does_not_validate_inventory_for_non_stock_products()
    {
        var userId = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT dbo.AppUsers(
              UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,FirstName,LastName,
              IsActive,CreatedAt)
            VALUES(
              @UserId,@TenantId,@Username,@NormalizedUsername,
              CONCAT(@Username,N'@test.local'),UPPER(CONCAT(@Username,N'@test.local')),N'Venta',N'Sin inventario',
              1,SYSDATETIMEOFFSET());
            UPDATE dbo.Warehouses SET AllowNegativeStockSales=0 WHERE WarehouseId=@WarehouseId;
            UPDATE dbo.Products SET ManageStock=0 WHERE ProductId=@ProductId;
            """,
            new("@UserId", userId),
            new("@TenantId", fixture.TenantId),
            new("@Username", $"no-stock-{userId:N}"),
            new("@NormalizedUsername", $"NO-STOCK-{userId:N}".ToUpperInvariant()),
            new("@WarehouseId", fixture.WarehouseId),
            new("@ProductId", fixture.ProductId));
        try
        {
            using var client = fixture.CreateUserClient(
                userId, CommercePermissionCodes.SalesCreate);
            var workSession = await fixture.OpenWorkSessionAsync(client);
            var draft = await OpenAsync(client, workSession.WorkSessionId);
            var captured = await MutateAsync<OnlineSalesDraft>(
                client,
                HttpMethod.Post,
                $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/items",
                new AddOnlineSalesDraftItemRequest("P-E2E", 999_999m, draft.Version));
            var line = Assert.Single(captured.Lines);
            Assert.Equal(999_999m, line.Quantity);

            var changed = await MutateAsync<OnlineSalesDraft>(
                client,
                HttpMethod.Put,
                $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/lines/{line.LineId:D}/quantity",
                new ChangeOnlineSalesDraftQuantityRequest(1_000_000m, captured.Version));
            Assert.Equal(1_000_000m, Assert.Single(changed.Lines).Quantity);
        }
        finally
        {
            await ExecuteAsync(
                """
                UPDATE dbo.Products SET ManageStock=1 WHERE ProductId=@ProductId;
                UPDATE dbo.Warehouses SET AllowNegativeStockSales=1 WHERE WarehouseId=@WarehouseId;
                """,
                new("@ProductId", fixture.ProductId),
                new("@WarehouseId", fixture.WarehouseId));
        }
    }

    [Fact]
    public async Task Online_capture_persists_the_DIAN_tax_code_instead_of_the_internal_profile_code()
    {
        var userId = Guid.NewGuid();
        var taxProfileId = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT dbo.AppUsers(
              UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,FirstName,LastName,
              IsActive,CreatedAt)
            VALUES(
              @UserId,@TenantId,@Username,UPPER(@Username),
              CONCAT(@Username,N'@test.local'),UPPER(CONCAT(@Username,N'@test.local')),
              N'Código',N'DIAN',1,SYSDATETIMEOFFSET());
            INSERT dbo.TaxProfiles(
              TaxProfileId,TenantId,Code,DianTaxCode,Name,Rate,IsActive,CreatedAt)
            VALUES(
              @TaxProfileId,@TenantId,@TaxCode,N'01',N'IVA 0%',0,1,SYSDATETIMEOFFSET());
            UPDATE dbo.Products
            SET TaxProfileId=@TaxProfileId
            WHERE ProductId=@ProductId;
            """,
            new("@UserId", userId),
            new("@TenantId", fixture.TenantId),
            new("@Username", $"dian-tax-{userId:N}"),
            new("@TaxProfileId", taxProfileId),
            new("@TaxCode", $"IVA0-{taxProfileId:N}"[..32]),
            new("@BusinessId", fixture.BusinessId),
            new("@ProductId", fixture.ProductId));
        try
        {
            using var client = fixture.CreateUserClient(
                userId, CommercePermissionCodes.SalesCreate);
            var workSession = await fixture.OpenWorkSessionAsync(client);
            var draft = await OpenAsync(client, workSession.WorkSessionId);
            var captured = await MutateAsync<OnlineSalesDraft>(
                client,
                HttpMethod.Post,
                $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/items",
                new AddOnlineSalesDraftItemRequest("P-E2E", 1m, draft.Version));

            var line = Assert.Single(captured.Lines);
            Assert.Equal("01", line.TaxCode);
            Assert.Equal(0m, line.TaxRate);
        }
        finally
        {
            await ExecuteAsync(
                """
                UPDATE dbo.Products SET TaxProfileId=NULL WHERE ProductId=@ProductId;
                DELETE dbo.TaxProfiles WHERE TaxProfileId=@TaxProfileId;
                """,
                new("@ProductId", fixture.ProductId),
                new("@TaxProfileId", taxProfileId));
        }
    }

    [Fact]
    public async Task Online_capture_allows_decimals_only_for_fractional_products()
    {
        var userId = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT dbo.AppUsers(
              UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,FirstName,LastName,
              IsActive,CreatedAt)
            VALUES(
              @UserId,@TenantId,@Username,@NormalizedUsername,
              CONCAT(@Username,N'@test.local'),UPPER(CONCAT(@Username,N'@test.local')),N'Venta',N'Fraccionada',
              1,SYSDATETIMEOFFSET());
            UPDATE dbo.Products SET AllowsFractionalSale=0 WHERE ProductId=@ProductId;
            """,
            new("@UserId", userId), new("@TenantId", fixture.TenantId),
            new("@Username", $"fraction-{userId:N}"),
            new("@NormalizedUsername", $"FRACTION-{userId:N}".ToUpperInvariant()),
            new("@ProductId", fixture.ProductId));
        try
        {
            using var client = fixture.CreateUserClient(
                userId, CommercePermissionCodes.SalesCreate);
            var workSession = await fixture.OpenWorkSessionAsync(client);
            var draft = await OpenAsync(client, workSession.WorkSessionId);
            using var rejectedRequest = Mutation(
                HttpMethod.Post,
                $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/items",
                new AddOnlineSalesDraftItemRequest("P-E2E", 1.5m, draft.Version));
            using var rejected = await client.SendAsync(rejectedRequest);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);

            await ExecuteAsync(
                "UPDATE dbo.Products SET AllowsFractionalSale=1 WHERE ProductId=@ProductId;",
                new SqlParameter("@ProductId", fixture.ProductId));
            var accepted = await MutateAsync<OnlineSalesDraft>(
                client,
                HttpMethod.Post,
                $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/items",
                new AddOnlineSalesDraftItemRequest("P-E2E", 1.5m, draft.Version));
            Assert.Equal(1.5m, Assert.Single(accepted.Lines).Quantity);
        }
        finally
        {
            await ExecuteAsync(
                "UPDATE dbo.Products SET AllowsFractionalSale=0 WHERE ProductId=@ProductId;",
                new SqlParameter("@ProductId", fixture.ProductId));
        }
    }

    private async Task<OnlineSalesDraft> OpenAsync(HttpClient client, Guid workSessionId)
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

    private async Task<OnlineSalesProduct> SearchAsync(
        HttpClient client,
        OnlineSalesDraftContext context)
    {
        using var response = await client.PostAsJsonAsync(
            "/api/commerce/v1/pos/drafts/products/search",
            new SearchOnlineSalesRequest(context, "P-E2E", 0, 50));
        response.EnsureSuccessStatusCode();
        var page = await response.Content.ReadFromJsonAsync<OnlineSalesProductPage>()
            ?? throw new InvalidOperationException("Empty product search response.");
        return Assert.Single(page.Items, item => item.ProductId == fixture.ProductId);
    }

    private static async Task<T> MutateAsync<T>(
        HttpClient client,
        HttpMethod method,
        string path,
        object body)
    {
        using var request = Mutation(method, path, body);
        using var response = await client.SendAsync(request);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"{(int)response.StatusCode} {response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return await response.Content.ReadFromJsonAsync<T>()
            ?? throw new InvalidOperationException("Empty mutation response.");
    }

    private static HttpRequestMessage Mutation(
        HttpMethod method,
        string path,
        object body)
    {
        var request = new HttpRequestMessage(method, path)
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
        return request;
    }

    private async Task ExecuteAsync(string sql, params SqlParameter[] parameters)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarAsync<T>(string sql, params SqlParameter[] parameters)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddRange(parameters);
        var value = await command.ExecuteScalarAsync()
            ?? throw new InvalidOperationException("Expected SQL scalar was not returned.");
        return (T)Convert.ChangeType(value, typeof(T));
    }
}
