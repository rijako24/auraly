using System.Net;
using System.Net.Http.Json;
using Auraly.BuildingBlocks.Application.Synchronization;
using Auraly.Contracts.Catalog;
using Auraly.Contracts.Inventory;
using Auraly.Contracts.Pricing;
using Auraly.Pos.Edge.Infrastructure;
using Microsoft.Data.SqlClient;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed partial class CatalogVerticalSliceTests(ServerSliceFixture fixture)
{
    [Fact]
    public async Task Commercial_hierarchy_can_be_created_and_edited_from_masters()
    {
        using var client = fixture.CreateAdminClient("products.read", "products.update");
        var url = $"/api/v1/businesses/{fixture.BusinessId:D}/product-categories";
        var suffix = Guid.NewGuid().ToString("N");
        Guid? parent = null;
        var ids = new List<Guid>();
        foreach (var name in new[] { "ASEO", "ASEO HOGAR", "Jabones", "Líquidos" })
        {
            var request = new { parentProductCategoryId = parent, name = name + suffix, displayOrder = 0, isBrowsable = true, isActive = true };
            using var response = await client.PostAsJsonAsync(url, request);
            Assert.True(response.StatusCode == HttpStatusCode.Created, $"{response.StatusCode} {await response.Content.ReadAsStringAsync()}");
            var row = await response.Content.ReadFromJsonAsync<Auraly.Platform.Application.Identity.DTOs.ProductCategoryAdminDto>();
            Assert.NotNull(row);
            Assert.Equal(ids.Count, row.Depth);
            Assert.Equal(parent, row.ParentProductCategoryId);
            ids.Add(row.ProductCategoryId);
            using var edited = await client.PutAsJsonAsync($"{url}/{row.ProductCategoryId}", request with { displayOrder = 2 });
            Assert.True(edited.IsSuccessStatusCode, await edited.Content.ReadAsStringAsync());
            parent = row.ProductCategoryId;
        }
        using var duplicate = await client.PostAsJsonAsync(url, new { name = "ASEO HOGAR" + suffix, displayOrder = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.Contains("Ya existe", await duplicate.Content.ReadAsStringAsync());
        using var inactive = await client.PostAsJsonAsync(url, new { name = "Inactiva" + suffix, displayOrder = 0, isActive = false });
        inactive.EnsureSuccessStatusCode();
        var rows = await client.GetFromJsonAsync<List<Auraly.Platform.Application.Identity.DTOs.ProductCategoryAdminDto>>(url + "?includeInactive=true");
        Assert.False(rows!.Single(row => row.Name == "Inactiva" + suffix).IsActive);
        Assert.All(ids, id => Assert.Equal(2, rows!.Single(item => item.ProductCategoryId == id).DisplayOrder));
    }

    [Fact]
    public async Task Product_and_quantity_channel_share_one_commit_and_replay_the_saved_result()
    {
        var (tax, _, _) = await ConfigureCatalogAsync();
        using var client = fixture.CreateAdminClient(CatalogPermissionCodes.Create, CatalogPermissionCodes.Update,
            CatalogPermissionCodes.ManagePrices, CatalogPermissionCodes.ManageCosts,
            PricingPermissionCodes.ManageSegments, PricingPermissionCodes.ReadCostBasis, "pricing.segments.read");
        var name = $"Escala {Guid.NewGuid():N}";
        var row = new ProductChannelTierChange(null, name, 2.5m, 15_000m, null, false, "SalePrice", null, null);
        var request = ProductRequest(tax, [new ProductPriceInput(12_000m)], []) with
        {
            Reference = Guid.NewGuid().ToString("N"),
            ChannelChanges = new(Guid.NewGuid(), [row])
        };
        const string path = "/api/commerce/v1/products";
        using var denied = await client.PostAsJsonAsync(path, request);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var grantId = Guid.NewGuid();
        await ExecuteAsync("""
            INSERT dbo.RolePermissions(RolePermissionId,RoleId,PermissionId,AssignedAt)
            SELECT @Grant,@Role,PermissionId,SYSUTCDATETIME() FROM dbo.Permissions
            WHERE Resource=N'pricing.segments.manage';
            """, new SqlParameter("@Grant", grantId), new SqlParameter("@Role", fixture.RoleId));
        try
        {
            var invalid = request with { ChannelChanges = new(Guid.NewGuid(), [row, row]) };
            using var rejected = await client.PostAsJsonAsync(path, invalid);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Products WHERE Reference=@Ref;",
                new SqlParameter("@Ref", request.Reference)));
            Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.PriceChannels WHERE Name=@Name;",
                new SqlParameter("@Name", name)));

            using var created = await client.PostAsJsonAsync(path, request);
            Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
            var product = (await created.Content.ReadFromJsonAsync<ProductDetail>())!;
            var tier = Assert.Single(product.ChannelTiers!.Rows);
            const string channels = "/api/commerce/v1/pricing/segments";
            async Task<Auraly.Api.PriceSegmentSummary> ReadChannel() =>
                Assert.Single((await client.GetFromJsonAsync<Auraly.Api.PriceSegmentSummary[]>(channels))!,
                    channel => channel.Id == tier.ChannelId);
            var channelBeforeProductEdit = await ReadChannel();
            Assert.Equal((name, 2.5m, 15_000m), (tier.ChannelName, tier.MinimumQuantity, tier.Amount));
            using var replay = await client.PostAsJsonAsync(path, request);
            Assert.True(replay.IsSuccessStatusCode, await replay.Content.ReadAsStringAsync());
            Assert.Equal(await created.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
            var modified = request with { ProductCode = product.ProductCode, ChannelChanges = new(Guid.NewGuid(),
                [row with { ChannelId = tier.ChannelId, NewChannelName = null, OriginalItemId = tier.OriginalItemId,
                    OriginalVersion = tier.OriginalVersion, Amount = 15_500m }]) };
            using var updated = await client.PutAsJsonAsync($"{path}/{product.ProductId}", modified);
            Assert.True(updated.IsSuccessStatusCode, await updated.Content.ReadAsStringAsync());
            var editedTier = Assert.Single((await updated.Content.ReadFromJsonAsync<ProductDetail>())!.ChannelTiers!.Rows);
            Assert.Equal(15_500m, editedTier.Amount);
            using var stale = await client.PutAsJsonAsync($"{path}/{product.ProductId}", modified with
                { ChannelChanges = modified.ChannelChanges! with { OperationId = Guid.NewGuid() } });
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

            var channelEdit = new Auraly.Api.SavePriceChannelSettingsRequest(name, "TieredProductPrice", null,
                NewItems: [new(product.ProductId, 16_000m, tier.MinimumQuantity)],
                RetiredItems: [new(product.ProductId, tier.MinimumQuantity)], Version: channelBeforeProductEdit.Version);
            var settings = $"{channels}/{tier.ChannelId}/settings";
            using var staleChannel = await client.PutAsJsonAsync(settings, channelEdit);
            Assert.Equal(HttpStatusCode.Conflict, staleChannel.StatusCode);
            using var currentChannel = await client.PutAsJsonAsync(settings, channelEdit with { Version = (await ReadChannel()).Version });
            Assert.True(currentChannel.IsSuccessStatusCode, await currentChannel.Content.ReadAsStringAsync());

            var pendingEdit = modified.ChannelChanges!.Rows.Single() with
                { OriginalItemId = editedTier.OriginalItemId, OriginalVersion = editedTier.OriginalVersion };
            using var staleProduct = await client.PutAsJsonAsync($"{path}/{product.ProductId}", modified with
                { ChannelChanges = new(Guid.NewGuid(), [pendingEdit]) });
            Assert.Equal(HttpStatusCode.Conflict, staleProduct.StatusCode);
            var persisted = Assert.Single((await client.GetFromJsonAsync<Auraly.Api.PriceSegmentItem[]>(
                $"{channels}/{tier.ChannelId}/items"))!);
            Assert.Equal((product.ProductId, 2.5m, 16_000m), (persisted.ProductId, persisted.MinimumQuantity, persisted.Amount));
            var tiersPath = $"{channels}/products/{product.ProductId}/tiers";
            using var observer = fixture.CreateAdminClient(PricingPermissionCodes.ReadSegments);
            var visible = await observer.GetFromJsonAsync<ProductChannelTierSummary>(tiersPath);
            Assert.Null(visible!.CostBasisAmount);
            Assert.Null(Assert.Single(visible.Rows).TargetMarginPercent);
            var source = Assert.Single((await client.GetFromJsonAsync<ProductChannelTierSummary>(tiersPath))!.Rows);
            var destinationName = $"Traslado {Guid.NewGuid():N}";
            var move = new ProductChannelChanges(Guid.NewGuid(), [
                pendingEdit with { OriginalItemId = source.OriginalItemId, OriginalVersion = source.OriginalVersion, Remove = true },
                row with { NewChannelName = destinationName, Amount = source.Amount }
            ]);
            using var moved = await client.PutAsJsonAsync($"{path}/{product.ProductId}", modified with { ChannelChanges = move });
            Assert.True(moved.IsSuccessStatusCode, await moved.Content.ReadAsStringAsync());
            var destination = Assert.Single((await moved.Content.ReadFromJsonAsync<ProductDetail>())!.ChannelTiers!.Rows);
            Assert.Equal((destinationName, source.MinimumQuantity, source.Amount),
                (destination.ChannelName, destination.MinimumQuantity, destination.Amount));
            Assert.Empty((await client.GetFromJsonAsync<Auraly.Api.PriceSegmentItem[]>($"{channels}/{source.ChannelId}/items"))!);
        }
        finally
        {
            await ExecuteAsync("DELETE dbo.RolePermissions WHERE RolePermissionId=@Grant;", new SqlParameter("@Grant", grantId));
        }
    }

    [Fact]
    public async Task Product_price_below_its_untaxed_cost_explains_the_invalid_margin_without_partial_creation()
    {
        var (tax, _, _) = await ConfigureCatalogAsync();
        var request = ProductRequest(tax, [new(8500m, "COP", 8000m, 20m, 8500m, "SalePrice")], []) with
        { Reference = $"INVALID-MARGIN-{Guid.NewGuid():N}" };
        using var client = fixture.CreateAdminClient(CatalogPermissionCodes.Create,
            CatalogPermissionCodes.ManagePrices, CatalogPermissionCodes.ManageCosts);
        using var response = await client.PostAsJsonAsync("/api/commerce/v1/products", request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("menor que el costo", await response.Content.ReadAsStringAsync());
        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Products WHERE TenantId=@Tenant AND Reference=@Reference;",
            new SqlParameter("@Tenant", fixture.TenantId), new SqlParameter("@Reference", request.Reference)));
    }

    [Theory]
    [InlineData("10555.56", "25.4608", "16600", "14161", false, "25.460349")]
    [InlineData("12222.22", "29.8246", "19000", "17417", false, "29.825917")]
    [InlineData("8990", "30.2013", "14900", "12880", false, "30.201863")]
    [InlineData("38477.5", "35.004223", "59200", "59200", true, "22.655025")]
    public async Task Product_cost_edit_recalculates_preparation_even_when_the_form_sends_the_previous_price(
        string costText, string marginText, string oldPriceText, string expectedPriceText, bool byPrice, string effectiveText)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var cost = decimal.Parse(costText, culture); var margin = decimal.Parse(marginText, culture);
        var oldPrice = decimal.Parse(oldPriceText, culture); var expected = decimal.Parse(expectedPriceText, culture);
        var effective = decimal.Parse(effectiveText, culture);
        var (tax, _, _) = await ConfigureCatalogAsync();
        await ExecuteAsync("UPDATE dbo.TaxProfiles SET Rate=@Rate WHERE TaxProfileId=@Tax;",
            new SqlParameter("@Tax", tax), new SqlParameter("@Rate", byPrice ? 19m : 0m));
        using var client = fixture.CreateAdminClient(CatalogPermissionCodes.Create, CatalogPermissionCodes.Read,
            CatalogPermissionCodes.Update, CatalogPermissionCodes.ManagePrices, CatalogPermissionCodes.ManageCosts,
            PricingPermissionCodes.PublishPrices, PricingPermissionCodes.ReadCostBasis, PricingPermissionCodes.Read);
        var request = ProductRequest(tax, [new(oldPrice, "COP", 8000m, 20m, oldPrice, "SalePrice")], []) with
        { PurchaseTaxTreatment = byPrice ? "DeductibleInputVat" : "NotApplicable" };
        using var created = await client.PostAsJsonAsync("/api/commerce/v1/products", request);
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var product = (await created.Content.ReadFromJsonAsync<ProductDetail>())!;
        using var preparationWrites = new InventoryBalanceProcessingTests.CommandCounter(
            new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog,
            commandFilter: command => command.CommandText.Contains("INSERT dbo.ProductPricePreparations", StringComparison.Ordinal)
                && command.CommandText.Contains("@CompositionChanged", StringComparison.Ordinal));
        using var validationReads = new InventoryBalanceProcessingTests.CommandCounter(
            new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog,
            commandFilter: command => command.CommandText.Contains("SELECT Rate FROM dbo.TaxProfiles WITH(HOLDLOCK)", StringComparison.Ordinal));
        var saveTime = System.Diagnostics.Stopwatch.StartNew();
        using var edited = await client.PutAsJsonAsync($"/api/commerce/v1/products/{product.ProductId}", request with
        {
            ProductCode = product.ProductCode,
            Prices = [new(oldPrice, "COP", cost, margin, oldPrice, byPrice ? "SalePrice" : "Margin")]
        });
        saveTime.Stop();
        Assert.True(edited.IsSuccessStatusCode, await edited.Content.ReadAsStringAsync());
        Assert.Equal(1, preparationWrites.Count);
        Assert.Equal(1, validationReads.Count);
        Assert.True(saveTime.Elapsed < TimeSpan.FromSeconds(2), $"El guardado tardó {saveTime.ElapsedMilliseconds} ms.");
        Assert.Equal(expected, await ScalarAsync<decimal>(
            "SELECT PreparedAmount FROM dbo.ProductPricePreparations WHERE ProductId=@Product AND Status=N'Pending' AND BusinessId=@Business;",
            new SqlParameter("@Product", product.ProductId), new SqlParameter("@Business", fixture.BusinessId)));
        Assert.Equal(effective, await ScalarAsync<decimal>(
            "SELECT EffectiveMarginPercent FROM dbo.ProductPricePreparations WHERE ProductId=@Product AND Status=N'Pending' AND BusinessId=@Business;",
            new SqlParameter("@Product", product.ProductId), new SqlParameter("@Business", fixture.BusinessId)));
        Assert.Equal(oldPrice, await ScalarAsync<decimal>(
            "SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Product AND BusinessId=@Business AND IsActive=1;",
            new SqlParameter("@Product", product.ProductId), new SqlParameter("@Business", fixture.BusinessId)));
        var context = (await client.GetFromJsonAsync<ProductPricingContext>($"/api/commerce/v1/pricing/products/{product.ProductId}/context"))!;
        Assert.Equal(byPrice ? "SalePrice" : "Margin", context.InputMode);
        using var published = await client.PostAsJsonAsync("/api/commerce/v1/pricing/publish", new PublishPricesRequest([product.ProductId]));
        Assert.True(published.IsSuccessStatusCode, await published.Content.ReadAsStringAsync());
        Assert.Equal(context.InputMode, (await client.GetFromJsonAsync<ProductPricingContext>($"/api/commerce/v1/pricing/products/{product.ProductId}/context"))!.InputMode);
        Assert.Equal(expected, await ScalarAsync<decimal>(
            "SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Product AND BusinessId=@Business AND IsActive=1;",
            new SqlParameter("@Product", product.ProductId), new SqlParameter("@Business", fixture.BusinessId)));
    }

    [Fact]
    public async Task Manual_voucher_creator_can_read_only_active_tax_profiles_without_product_or_configuration_access()
    {
        using var creator = fixture.CreateAdminClient("accounting.manual.create");
        using var active = await creator.GetAsync("/api/commerce/v1/tax-profiles?includeInactive=false");
        Assert.True(active.IsSuccessStatusCode, await active.Content.ReadAsStringAsync());
        var profiles = (await active.Content.ReadFromJsonAsync<TaxProfileSummary[]>())!;
        Assert.NotEmpty(profiles);
        Assert.All(profiles, profile => { Assert.True(profile.IsActive); Assert.Equal(fixture.TenantId, profile.TenantId); });
        using var inactive = await creator.GetAsync("/api/commerce/v1/tax-profiles?includeInactive=true");
        Assert.Equal(HttpStatusCode.Forbidden, inactive.StatusCode);
        using var products = await creator.GetAsync($"/api/commerce/v1/products/{fixture.ProductId}");
        Assert.Equal(HttpStatusCode.Forbidden, products.StatusCode);
        using var mutation = await creator.PostAsJsonAsync("/api/commerce/v1/tax-profiles",
            new SaveTaxProfileRequest(fixture.BusinessId, "DENIED", "No autorizado", 19, true));
        Assert.Equal(HttpStatusCode.Forbidden, mutation.StatusCode);
        using var unrelated = fixture.CreateAdminClient("accounting.read");
        using var denied = await unrelated.GetAsync("/api/commerce/v1/tax-profiles?includeInactive=false");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task Local_sale_captured_before_ingredient_change_still_uploads()
    {
        var sale = fixture.CreateValidRequest(9_884);
        await ExecuteAsync(
            "UPDATE dbo.Products SET IsIngredient=1 WHERE ProductId=@Product;",
            new SqlParameter("@Product", fixture.ProductId));
        try
        {
            using var client = fixture.CreateClient();
            using var upload = fixture.CreateUploadMessage(sale);
            using var response = await client.SendAsync(upload);
            Assert.True(response.IsSuccessStatusCode,
                await response.Content.ReadAsStringAsync());
            Assert.Equal(1, await fixture.CountAsync("SalesDocuments", sale.DocumentId));
        }
        finally
        {
            await ExecuteAsync(
                "UPDATE dbo.Products SET IsIngredient=0 WHERE ProductId=@Product;",
                new SqlParameter("@Product", fixture.ProductId));
        }
    }

    [Fact]
    public async Task Ingredient_is_tenant_wide_and_local_catalog_sync_preserves_its_flag()
    {
        var (taxProfileId, _, _) = await ConfigureCatalogAsync();
        var request = ProductRequest(taxProfileId, [new ProductPriceInput(10_000m)], []) with
        {
            Name = $"Ingrediente {Guid.NewGuid():N}",
            IsIngredient = true
        };
        using var client = fixture.CreateAdminClient(
            CatalogPermissionCodes.Create, CatalogPermissionCodes.Read,
            CatalogPermissionCodes.Update, CatalogPermissionCodes.ManagePrices,
            CatalogPermissionCodes.ManageCosts, "sales.create");
        var fromCursor = await ScalarAsync<long>(
            "SELECT ISNULL(MAX(CatalogChangeId),0) FROM dbo.CatalogChanges WHERE BusinessId=@BusinessId;",
            new SqlParameter("@BusinessId", fixture.BusinessId));
        Guid productId = Guid.Empty;
        try
        {
            using (var created = await client.PostAsJsonAsync("/api/commerce/v1/products", request))
            {
                Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
                var product = (await created.Content.ReadFromJsonAsync<ProductDetail>())!;
                productId = product.ProductId;
                Assert.True(product.IsIngredient);
            }
            using (var legacyUpdate = await client.PutAsJsonAsync(
                $"/api/commerce/v1/products/{productId:D}", request with { IsIngredient = null }))
            {
                Assert.True(legacyUpdate.IsSuccessStatusCode,
                    await legacyUpdate.Content.ReadAsStringAsync());
                Assert.True((await legacyUpdate.Content.ReadFromJsonAsync<ProductDetail>())!.IsIngredient);
            }
            using var device = fixture.CreateClient();
            var delta = await ReadCatalogPageAsync(device, fromCursor, 50);
            var ingredientDelta = Assert.Single(delta.Changes,
                change => change.Product.ProductId == productId).Product;
            Assert.True(ingredientDelta.IsActive);
            Assert.True(ingredientDelta.IsIngredient);
            var context = new Auraly.Contracts.Sales.OnlineSalesDraftContext(
                fixture.BusinessId, fixture.WarehouseId, fixture.WorkSessionId);
            using var search = await client.PostAsJsonAsync(
                "/api/commerce/v1/pos/drafts/products/search",
                new Auraly.Contracts.Sales.SearchOnlineSalesRequest(context, request.Name));
            Assert.True(search.IsSuccessStatusCode, await search.Content.ReadAsStringAsync());
            var page = (await search.Content.ReadFromJsonAsync<
                Auraly.Contracts.Sales.OnlineSalesProductPage>())!;
            Assert.DoesNotContain(page.Items, item => item.ProductId == productId);
            using var open = await client.PostAsJsonAsync(
                "/api/commerce/v1/pos/drafts/active",
                new Auraly.Contracts.Sales.OpenOnlineSalesDraftRequest(context));
            Assert.True(open.IsSuccessStatusCode, await open.Content.ReadAsStringAsync());
            var draft = (await open.Content.ReadFromJsonAsync<
                Auraly.Contracts.Sales.OnlineSalesDraft>())!;
            using var add = new HttpRequestMessage(HttpMethod.Post,
                $"/api/commerce/v1/pos/drafts/{draft.DraftId:D}/items")
            {
                Content = JsonContent.Create(new Auraly.Contracts.Sales.AddOnlineSalesDraftItemRequest(
                    productId.ToString("D"), 1m, draft.Version))
            };
            add.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
            using var rejected = await client.SendAsync(add);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            using var restored = await client.PutAsJsonAsync(
                $"/api/commerce/v1/products/{productId:D}", request with { IsIngredient = false });
            Assert.True(restored.IsSuccessStatusCode, await restored.Content.ReadAsStringAsync());
            var activeDelta = await ReadCatalogPageAsync(device, delta.ToCursor, 50);
            var sellableDelta = Assert.Single(activeDelta.Changes,
                change => change.Product.ProductId == productId).Product;
            Assert.True(sellableDelta.IsActive);
            Assert.False(sellableDelta.IsIngredient);
        }
        finally
        {
            if (productId != Guid.Empty)
                await ExecuteAsync(
                    "UPDATE dbo.Products SET IsIngredient=0 WHERE ProductId=@Product;",
                    new SqlParameter("@Product", productId));
        }
    }

    [Fact]
    public async Task Product_weight_is_persisted_and_a_weight_product_can_be_saved_without_a_scale()
    {
        var (taxProfileId, _, _) = await ConfigureCatalogAsync();
        var request = ProductRequest(taxProfileId, [new ProductPriceInput(10_000m)], []) with
        {
            Name = $"Producto con peso {Guid.NewGuid():N}",
            AllowsFractionalSale = true,
            IsWeighable = true,
            Scale = null,
            UnitGrossWeightKg = 1.275m,
            PurchasePackage = new("Caja", 10m)
        };
        using var client = fixture.CreateAdminClient(
            CatalogPermissionCodes.Create, CatalogPermissionCodes.Read,
            CatalogPermissionCodes.Update, CatalogPermissionCodes.ManagePrices,
            CatalogPermissionCodes.ManageCosts);

        using var response = await client.PostAsJsonAsync("/api/commerce/v1/products", request);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var product = (await response.Content.ReadFromJsonAsync<ProductDetail>())!;
        Assert.Equal(1.275m, product.UnitGrossWeightKg);
        Assert.Equal(request.PurchasePackage, product.PurchasePackage);

        var merchandising = await client.GetFromJsonAsync<ProductMerchandisingConfiguration>(
            $"/api/commerce/v1/products/{product.ProductId:D}/merchandising");
        Assert.NotNull(merchandising);
        Assert.True(merchandising.IsWeighable);
        Assert.Null(merchandising.Scale);
        Assert.Equal(1.275m, merchandising.UnitGrossWeightKg);
        Assert.Equal(request.PurchasePackage, merchandising.PurchasePackage);
        Assert.Equal(1.275m, await ScalarAsync<decimal>(
            "SELECT UnitGrossWeightKg FROM dbo.Products WHERE ProductId=@Product;",
            new SqlParameter("@Product", product.ProductId)));

        var path = $"/api/commerce/v1/products/{product.ProductId:D}/merchandising";
        var edit = new SaveProductMerchandisingRequest(merchandising.ProductCategoryId, merchandising.ProductBrandId,
            merchandising.BaseUnitCode, merchandising.ManageInventory, merchandising.AllowsFractionalSale,
            merchandising.IsWeighable, null, merchandising.Barcodes, null, [],
            UnitGrossWeightKg: merchandising.UnitGrossWeightKg, PurchasePackage: new("Bulto", 5.5m));
        using var invalid = await client.PutAsJsonAsync(path, edit with { PurchasePackage = new("NoExiste", 5m) });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var edited = await client.PutAsJsonAsync(path, edit);
        edited.EnsureSuccessStatusCode();
        Assert.Equal(edit.PurchasePackage, (await edited.Content.ReadFromJsonAsync<ProductMerchandisingConfiguration>())!.PurchasePackage);
        using var cleared = await client.PutAsJsonAsync(path, edit with { PurchasePackage = new(null, null) });
        cleared.EnsureSuccessStatusCode();
        Assert.Null((await cleared.Content.ReadFromJsonAsync<ProductMerchandisingConfiguration>())!.PurchasePackage);
    }

    [Fact]
    public async Task Zero_purchase_vat_is_loaded_and_saved_as_not_applicable()
    {
        var (salesTaxProfileId, _, _) = await ConfigureCatalogAsync();
        var zeroTaxProfileId = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT dbo.TaxProfiles(
                TaxProfileId,TenantId,Code,DianTaxCode,Name,Rate,IsActive,CreatedAt)
            VALUES(@Tax,@Tenant,@Code,N'01',N'IVA compra 0 %',0,1,SYSDATETIMEOFFSET());
            """,
            new SqlParameter("@Tax", zeroTaxProfileId),
            new SqlParameter("@Tenant", fixture.TenantId),
            new SqlParameter("@Code", ($"VAT0-{zeroTaxProfileId:N}")[..16]));
        using var admin = fixture.CreateAdminClient(
            CatalogPermissionCodes.Create,
            CatalogPermissionCodes.Read,
            CatalogPermissionCodes.Update,
            CatalogPermissionCodes.ManagePrices,
            CatalogPermissionCodes.ManageCosts);
        using var creation = await admin.PostAsJsonAsync(
            "/api/commerce/v1/products",
            ProductRequest(salesTaxProfileId, [new ProductPriceInput(10_000m)], []));
        creation.EnsureSuccessStatusCode();
        var product = (await creation.Content.ReadFromJsonAsync<ProductDetail>())!;

        await ExecuteAsync(
            """
            UPDATE dbo.Products
            SET PurchaseTaxProfileId=@Tax,PurchaseTaxTreatment=N'DeductibleInputVat'
            WHERE ProductId=@Product;
            """,
            new SqlParameter("@Tax", zeroTaxProfileId),
            new SqlParameter("@Product", product.ProductId));

        var loaded = await admin.GetFromJsonAsync<ProductTaxConfiguration>(
            $"/api/commerce/v1/products/{product.ProductId:D}/tax-configuration");
        Assert.NotNull(loaded);
        Assert.Equal("NotApplicable", loaded.PurchaseTaxTreatment);

        using var saved = await admin.PutAsJsonAsync(
            $"/api/commerce/v1/products/{product.ProductId:D}/tax-configuration",
            new SaveProductTaxConfigurationRequest(
                salesTaxProfileId,
                zeroTaxProfileId,
                loaded.PurchaseTaxTreatment));
        saved.EnsureSuccessStatusCode();
        Assert.Equal("NotApplicable", await ScalarAsync<string>(
            "SELECT PurchaseTaxTreatment FROM dbo.Products WHERE ProductId=@Product;",
            new SqlParameter("@Product", product.ProductId)));
    }

    [Fact]
    public async Task Generic_product_round_trip_clears_purchase_configuration_and_requires_full_data_when_changed_back_to_ordinary()
    {
        var (taxProfileId, _, _) = await ConfigureCatalogAsync();
        var genericRequest = ProductRequest(taxProfileId, [new ProductPriceInput(0m, "COP", 0m, 0m)], []) with
        {
            Name = $"Producto genérico {Guid.NewGuid():N}",
            IsGenericProduct = true,
            ManageInventory = true,
            IsWeighable = true,
            AllowsFractionalSale = true,
            PurchaseTaxProfileId = null,
            PurchaseTaxTreatment = "NotApplicable",
            Suppliers = []
        };
        using var admin = fixture.CreateAdminClient(
            CatalogPermissionCodes.Create, CatalogPermissionCodes.Read,
            CatalogPermissionCodes.Update, CatalogPermissionCodes.ManagePrices,
            CatalogPermissionCodes.ManageCosts);

        using var creation = await admin.PostAsJsonAsync("/api/commerce/v1/products", genericRequest);
        Assert.True(creation.IsSuccessStatusCode, await creation.Content.ReadAsStringAsync());
        var generic = (await creation.Content.ReadFromJsonAsync<ProductDetail>())!;
        Assert.True(generic.IsGenericProduct);
        Assert.False(generic.ManageInventory);
        Assert.False(generic.IsWeighable);
        Assert.Null(generic.PurchaseTaxProfileId);
        Assert.Empty(generic.Suppliers!);
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.Products WHERE ProductId=@Product AND PurchaseTaxProfileId IS NOT NULL;",
            new SqlParameter("@Product", generic.ProductId)));

        var taxConfiguration = await admin.GetFromJsonAsync<ProductTaxConfiguration>(
            $"/api/commerce/v1/products/{generic.ProductId:D}/tax-configuration");
        Assert.NotNull(taxConfiguration);
        Assert.Null(taxConfiguration.PurchaseTaxProfileId);
        Assert.Equal("NotApplicable", taxConfiguration.PurchaseTaxTreatment);

        using var incompleteOrdinary = await admin.PutAsJsonAsync(
            $"/api/commerce/v1/products/{generic.ProductId:D}",
            genericRequest with { ProductCode = generic.ProductCode, IsGenericProduct = false });
        Assert.Equal(HttpStatusCode.BadRequest, incompleteOrdinary.StatusCode);

        var ordinaryRequest = ProductRequest(taxProfileId,
            [new ProductPriceInput(11_900m, "COP", 10_000m, 0m)], []) with
        {
            ProductCode = generic.ProductCode,
            Name = generic.Name,
            IsGenericProduct = false,
            ManageInventory = true,
            PurchaseTaxProfileId = taxProfileId
        };
        using var ordinaryUpdate = await admin.PutAsJsonAsync(
            $"/api/commerce/v1/products/{generic.ProductId:D}", ordinaryRequest);
        Assert.True(ordinaryUpdate.IsSuccessStatusCode, await ordinaryUpdate.Content.ReadAsStringAsync());
        var ordinary = (await ordinaryUpdate.Content.ReadFromJsonAsync<ProductDetail>())!;
        Assert.False(ordinary.IsGenericProduct);
        Assert.True(ordinary.ManageInventory);
        Assert.Equal(taxProfileId, ordinary.PurchaseTaxProfileId);
        Assert.Single(ordinary.Suppliers!);
        Assert.Equal(11_900m, await ScalarAsync<decimal>(
            "SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Product AND BusinessId=@Business AND IsActive=1;",
            new SqlParameter("@Product", generic.ProductId), new SqlParameter("@Business", fixture.BusinessId)));

        using var childCreation = await admin.PostAsJsonAsync(
            "/api/commerce/v1/products",
            ProductRequest(taxProfileId, [new ProductPriceInput(8_500m, CostBasisAmount: 5_000m)], []) with
            {
                Name = $"Integrante familia {Guid.NewGuid():N}"
            });
        Assert.True(childCreation.IsSuccessStatusCode, await childCreation.Content.ReadAsStringAsync());
        var child = (await childCreation.Content.ReadFromJsonAsync<ProductDetail>())!;
        var ordinaryWithFamily = ordinaryRequest with
        {
            LinkedProducts =
            [
                new LinkedProductInput(child.ProductId, false, null, true, 1m, false, null)
            ]
        };
        using var familyUpdate = await admin.PutAsJsonAsync(
            $"/api/commerce/v1/products/{generic.ProductId:D}", ordinaryWithFamily);
        Assert.True(familyUpdate.IsSuccessStatusCode, await familyUpdate.Content.ReadAsStringAsync());
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.ProductLinks WHERE TenantId=@Tenant AND ParentProductId=@Product AND IsActive=1;",
            new SqlParameter("@Tenant", fixture.TenantId),
            new SqlParameter("@Product", generic.ProductId)));

        using var genericAgainUpdate = await admin.PutAsJsonAsync(
            $"/api/commerce/v1/products/{generic.ProductId:D}", ordinaryWithFamily with
            {
                IsGenericProduct = true,
                ManageInventory = true,
                PurchaseTaxProfileId = taxProfileId,
                Suppliers = []
            });
        Assert.True(genericAgainUpdate.IsSuccessStatusCode, await genericAgainUpdate.Content.ReadAsStringAsync());
        var genericAgain = (await genericAgainUpdate.Content.ReadFromJsonAsync<ProductDetail>())!;
        Assert.True(genericAgain.IsGenericProduct);
        Assert.False(genericAgain.ManageInventory);
        Assert.Null(genericAgain.PurchaseTaxProfileId);
        Assert.Empty(genericAgain.Suppliers!);
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.SupplierProducts WHERE ProductId=@Product AND IsActive=1;",
            new SqlParameter("@Product", generic.ProductId)));
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.ProductLinks WHERE TenantId=@Tenant AND IsActive=1 AND (ParentProductId=@Product OR ChildProductId=@Product);",
            new SqlParameter("@Tenant", fixture.TenantId),
            new SqlParameter("@Product", generic.ProductId)));
    }

    [Fact]
    public async Task Catalog_delta_coalesces_repeated_product_changes_without_skipping_other_products()
    {
        var (taxProfileId, _, _) = await ConfigureCatalogAsync();
        using var admin = fixture.CreateAdminClient(
            CatalogPermissionCodes.Create,
            CatalogPermissionCodes.ManagePrices,
            CatalogPermissionCodes.ManageCosts);
        using var firstCreation = await admin.PostAsJsonAsync(
            "/api/commerce/v1/products",
            ProductRequest(taxProfileId, [new ProductPriceInput(10_000m)], []));
        firstCreation.EnsureSuccessStatusCode();
        var first = (await firstCreation.Content.ReadFromJsonAsync<ProductDetail>())!;
        using var secondCreation = await admin.PostAsJsonAsync(
            "/api/commerce/v1/products",
            ProductRequest(taxProfileId, [new ProductPriceInput(20_000m)], []));
        secondCreation.EnsureSuccessStatusCode();
        var second = (await secondCreation.Content.ReadFromJsonAsync<ProductDetail>())!;
        var fromCursor = await ScalarAsync<long>(
            "SELECT MAX(CatalogChangeId) FROM dbo.CatalogChanges WHERE BusinessId=@BusinessId;",
            new SqlParameter("@BusinessId", fixture.BusinessId));

        await ExecuteAsync(
            """
            INSERT dbo.CatalogChanges(BusinessId,ProductId,ChangeKind,OccurredAt)
            SELECT TOP (10) @BusinessId,@FirstProduct,N'Upsert',SYSDATETIMEOFFSET()
            FROM sys.all_objects;
            INSERT dbo.CatalogChanges(BusinessId,ProductId,ChangeKind,OccurredAt)
            VALUES(@BusinessId,@SecondProduct,N'Upsert',SYSDATETIMEOFFSET());
            INSERT dbo.CatalogChanges(BusinessId,ProductId,ChangeKind,OccurredAt)
            SELECT TOP (10) @BusinessId,@FirstProduct,N'Upsert',SYSDATETIMEOFFSET()
            FROM sys.all_objects;
            """,
            new SqlParameter("@BusinessId", fixture.BusinessId),
            new SqlParameter("@FirstProduct", first.ProductId),
            new SqlParameter("@SecondProduct", second.ProductId));
        var latestCursor = await ScalarAsync<long>(
            "SELECT MAX(CatalogChangeId) FROM dbo.CatalogChanges WHERE BusinessId=@BusinessId;",
            new SqlParameter("@BusinessId", fixture.BusinessId));

        using var device = fixture.CreateClient();
        var firstPage = await ReadCatalogPageAsync(device, fromCursor, pageSize: 1);
        Assert.True(firstPage.HasMore);
        Assert.Equal(second.ProductId, Assert.Single(firstPage.Changes).Product.ProductId);

        var secondPage = await ReadCatalogPageAsync(device, firstPage.ToCursor, pageSize: 1);
        Assert.False(secondPage.HasMore);
        Assert.Equal(first.ProductId, Assert.Single(secondPage.Changes).Product.ProductId);
        Assert.Equal(latestCursor, secondPage.ToCursor);
    }

    [Fact]
    public async Task Product_category_endpoint_returns_zero_based_area_line_group_and_subgroup_depths()
    {
        var ids = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        await ExecuteAsync(
            """
            INSERT dbo.ProductCategories(ProductCategoryId,TenantId,ParentProductCategoryId,Name,DisplayOrder,IsActive,IsBrowsable,CreatedAt)
            VALUES
              (@Area,@Tenant,NULL,N'Área profundidad',0,1,1,SYSUTCDATETIME()),
              (@Line,@Tenant,@Area,N'Línea profundidad',0,1,1,SYSUTCDATETIME()),
              (@Group,@Tenant,@Line,N'Grupo profundidad',0,1,1,SYSUTCDATETIME()),
              (@Subgroup,@Tenant,@Group,N'Subgrupo profundidad',0,1,1,SYSUTCDATETIME());
            """,
            new SqlParameter("@Area", ids[0]), new SqlParameter("@Line", ids[1]),
            new SqlParameter("@Group", ids[2]), new SqlParameter("@Subgroup", ids[3]),
            new SqlParameter("@Tenant", fixture.TenantId));
        try
        {
            using var client = fixture.CreateAdminClient("products.read");
            var categories = (await client.GetFromJsonAsync<List<Auraly.Platform.Application.Identity.DTOs.ProductCategoryAdminDto>>(
                $"/api/v1/businesses/{fixture.BusinessId:D}/product-categories"))!;
            Assert.Equal([0, 1, 2, 3], ids.Select(id => categories.Single(item => item.ProductCategoryId == id).Depth));
            foreach (var depth in Enumerable.Range(0, 4))
            {
                var parent = depth == 0 ? "" : $"&parentId={ids[depth - 1]:D}";
                var result = (await client.GetFromJsonAsync<Auraly.Platform.Application.Common.DTOs.PagedResponse<Auraly.Platform.Application.Identity.DTOs.ProductCategoryAdminDto>>(
                    $"/api/v1/businesses/{fixture.BusinessId:D}/product-categories/browse?depth={depth}&search=profundidad&page=1&pageSize=1{parent}"))!;
                Assert.Equal(1, result.TotalCount);
                var category = Assert.Single(result.Items);
                Assert.Equal(ids[depth], category.ProductCategoryId);
                Assert.Equal(depth, category.Depth);
                Assert.StartsWith("Área profundidad", category.Path);
            }
            var paged = $"/api/v1/businesses/{fixture.BusinessId:D}/product-categories/browse?search=profundidad&pageSize=2";
            var first = (await client.GetFromJsonAsync<Auraly.Platform.Application.Common.DTOs.PagedResponse<Auraly.Platform.Application.Identity.DTOs.ProductCategoryAdminDto>>(paged + "&page=1"))!;
            var second = (await client.GetFromJsonAsync<Auraly.Platform.Application.Common.DTOs.PagedResponse<Auraly.Platform.Application.Identity.DTOs.ProductCategoryAdminDto>>(paged + "&page=2"))!;
            Assert.Equal(4, first.TotalCount);
            Assert.Equal(2, first.Items.Count);
            Assert.Equal(2, second.Items.Count);
            Assert.Empty(first.Items.Select(item => item.ProductCategoryId).Intersect(second.Items.Select(item => item.ProductCategoryId)));
            using var denied = fixture.CreateAdminClient("sales.create");
            using var forbidden = await denied.GetAsync(paged);
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            using var unknown = await client.GetAsync($"/api/v1/businesses/{Guid.NewGuid():D}/product-categories/browse");
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        }
        finally
        {
            await ExecuteAsync(
                "DELETE dbo.ProductCategories WHERE ProductCategoryId IN (@Area,@Line,@Group,@Subgroup);",
                new SqlParameter("@Area", ids[0]), new SqlParameter("@Line", ids[1]),
                new SqlParameter("@Group", ids[2]), new SqlParameter("@Subgroup", ids[3]));
        }
    }

    [Fact]
    public async Task Pos_areas_include_active_descendant_products_without_stock_or_branch_price_filters()
    {
        var area = Guid.NewGuid();
        var line = Guid.NewGuid();
        var group = Guid.NewGuid();
        var subgroup = Guid.NewGuid();
        var empty = Guid.NewGuid();
        var oldCategory = await ScalarAsync<string>(
            "SELECT COALESCE(CONVERT(varchar(36),ProductCategoryId),'') FROM dbo.Products WHERE ProductId=@Product;",
            new SqlParameter("@Product", fixture.ProductId));
        var priceId = await ScalarAsync<Guid>(
            "SELECT ProductPriceId FROM dbo.ProductPrices WHERE BusinessId=@Business AND ProductId=@Product AND IsActive=1;",
            new SqlParameter("@Business", fixture.BusinessId), new SqlParameter("@Product", fixture.ProductId));
        await ExecuteAsync("""
            INSERT dbo.ProductCategories(ProductCategoryId,TenantId,ParentProductCategoryId,Name,DisplayOrder,IsActive,IsBrowsable,CreatedAt)
            VALUES(@Area,@Tenant,NULL,N'Área POS descendientes',0,1,0,SYSUTCDATETIME()),
                  (@Line,@Tenant,@Area,N'Línea POS descendientes',0,1,0,SYSUTCDATETIME()),
                  (@Group,@Tenant,@Line,N'Grupo POS descendientes',0,1,0,SYSUTCDATETIME()),
                  (@Subgroup,@Tenant,@Group,N'Subgrupo POS descendientes',0,1,0,SYSUTCDATETIME()),
                  (@Empty,@Tenant,NULL,N'Área POS vacía',0,1,1,SYSUTCDATETIME());
            UPDATE dbo.Products SET ProductCategoryId=@Subgroup WHERE ProductId=@Product AND TenantId=@Tenant;
            """, new SqlParameter("@Area", area), new SqlParameter("@Line", line),
            new SqlParameter("@Group", group), new SqlParameter("@Subgroup", subgroup),
            new SqlParameter("@Empty", empty), new SqlParameter("@Tenant", fixture.TenantId),
            new SqlParameter("@Product", fixture.ProductId));
        try
        {
            using var client = fixture.CreateAdminClient("sales.create");
            var areas = (await client.GetFromJsonAsync<List<PosCatalogCategory>>("/api/commerce/v1/pos/catalog/categories"))!;
            Assert.Contains(areas, item => item.CategoryId == area);
            Assert.DoesNotContain(areas, item => new[] { line, group, subgroup, empty }.Contains(item.CategoryId));
            Assert.Equal(1, await ScalarAsync<int>(
                "SELECT ProductCount FROM catalog.ActiveProductAreas(@Tenant) WHERE ProductCategoryId=@Area;",
                new SqlParameter("@Tenant", fixture.TenantId), new SqlParameter("@Area", area)));
            Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM catalog.ActiveProductAreas(@Tenant);",
                new SqlParameter("@Tenant", Guid.NewGuid())));
            using var search = await client.PostAsJsonAsync("/api/commerce/v1/pos/drafts/products/search",
                new Auraly.Contracts.Sales.SearchOnlineSalesRequest(
                    new(fixture.BusinessId, fixture.WarehouseId, fixture.WorkSessionId), "P-E2E", 0, 20, CategoryId: area));
            search.EnsureSuccessStatusCode();
            var page = (await search.Content.ReadFromJsonAsync<Auraly.Contracts.Sales.OnlineSalesProductPage>())!;
            Assert.Contains(page.Items, item => item.ProductId == fixture.ProductId);
            await ExecuteAsync("UPDATE dbo.ProductPrices SET IsActive=0 WHERE ProductPriceId=@Price;",
                new SqlParameter("@Price", priceId));
            areas = (await client.GetFromJsonAsync<List<PosCatalogCategory>>("/api/commerce/v1/pos/catalog/categories"))!;
            Assert.Contains(areas, item => item.CategoryId == area);
            await ExecuteAsync("UPDATE dbo.Products SET IsActive=0 WHERE ProductId=@Product;", new SqlParameter("@Product", fixture.ProductId));
            areas = (await client.GetFromJsonAsync<List<PosCatalogCategory>>("/api/commerce/v1/pos/catalog/categories"))!;
            Assert.DoesNotContain(areas, item => item.CategoryId == area);
            await ExecuteAsync("UPDATE dbo.Products SET IsActive=1 WHERE ProductId=@Product;", new SqlParameter("@Product", fixture.ProductId));
            await ExecuteAsync("UPDATE dbo.ProductCategories SET IsActive=0 WHERE ProductCategoryId=@Area;", new SqlParameter("@Area", area));
            areas = (await client.GetFromJsonAsync<List<PosCatalogCategory>>("/api/commerce/v1/pos/catalog/categories"))!;
            Assert.DoesNotContain(areas, item => item.CategoryId == area);
        }
        finally
        {
            await ExecuteAsync("""
                UPDATE dbo.Products SET ProductCategoryId=TRY_CONVERT(uniqueidentifier,NULLIF(@Old,'')),IsActive=1 WHERE ProductId=@Product;
                UPDATE dbo.ProductPrices SET IsActive=1 WHERE ProductPriceId=@Price;
                DELETE dbo.ProductCategories WHERE ProductCategoryId IN(@Area,@Line,@Group,@Subgroup,@Empty);
                """, new SqlParameter("@Old", oldCategory), new SqlParameter("@Product", fixture.ProductId), new SqlParameter("@Price", priceId),
                new SqlParameter("@Area", area), new SqlParameter("@Line", line), new SqlParameter("@Group", group),
                new SqlParameter("@Subgroup", subgroup), new SqlParameter("@Empty", empty));
        }
    }

    [Fact]
    public async Task Product_creation_provisions_initial_unit_cost_without_inventory_value()
    {
        var (taxProfileId, _, _) = await ConfigureCatalogAsync();
        using var admin = fixture.CreateAdminClient(
            CatalogPermissionCodes.Create,
            CatalogPermissionCodes.ManagePrices,
            CatalogPermissionCodes.ManageCosts);
        using var response = await admin.PostAsJsonAsync(
            "/api/commerce/v1/products",
            ProductRequest(taxProfileId, [new ProductPriceInput(10_000m)], []));
        response.EnsureSuccessStatusCode();
        var product = (await response.Content.ReadFromJsonAsync<ProductDetail>())!;

        var invalidBalances = await ScalarAsync<string?>(
            """
            SELECT STRING_AGG(CONCAT(warehouse.Code,N':',COALESCE(CONVERT(nvarchar(40),balance.QuantityOnHand),N'missing'),N':',
              COALESCE(CONVERT(nvarchar(40),balance.AverageUnitCost),N'missing'),N':',
              COALESCE(CONVERT(nvarchar(40),balance.InventoryValue),N'missing')),N',')
            FROM dbo.Warehouses warehouse
            LEFT JOIN dbo.InventoryBalances balance
              ON balance.BusinessId=warehouse.BusinessId
             AND balance.WarehouseId=warehouse.WarehouseId
             AND balance.ProductId=@ProductId
            WHERE warehouse.BusinessId=@BusinessId
              AND (balance.ProductId IS NULL OR balance.QuantityOnHand<>0
                   OR balance.AverageUnitCost<>8000 OR balance.InventoryValue<>0);
            """,
            new SqlParameter("@ProductId", product.ProductId),
            new SqlParameter("@BusinessId", fixture.BusinessId));
        Assert.True(string.IsNullOrEmpty(invalidBalances), $"Every product balance must start with its declared unit cost and zero value: {invalidBalances}");
        Assert.True(await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.InventoryBalances WHERE BusinessId=@BusinessId AND ProductId=@ProductId;",
            new SqlParameter("@BusinessId", fixture.BusinessId),
            new SqlParameter("@ProductId", product.ProductId)) > 0);
    }

    [Fact]
    public async Task Product_edit_does_not_create_update_or_repair_inventory_balances()
    {
        var (taxProfileId, _, _) = await ConfigureCatalogAsync();
        var request = ProductRequest(taxProfileId, [new ProductPriceInput(10_000m)], []) with
        {
            Name = $"Balance read only {Guid.NewGuid():N}"
        };
        using var client = fixture.CreateAdminClient(
            CatalogPermissionCodes.Create,
            CatalogPermissionCodes.Read,
            CatalogPermissionCodes.Update,
            CatalogPermissionCodes.ManagePrices,
            CatalogPermissionCodes.ManageCosts);
        using var create = await client.PostAsJsonAsync("/api/commerce/v1/products", request);
        create.EnsureSuccessStatusCode();
        var product = (await create.Content.ReadFromJsonAsync<ProductDetail>())!;

        await ExecuteAsync(
            "DELETE dbo.InventoryBalances WHERE BusinessId=@BusinessId AND WarehouseId=@WarehouseId AND ProductId=@ProductId;",
            new SqlParameter("@BusinessId", fixture.BusinessId),
            new SqlParameter("@WarehouseId", fixture.WarehouseId),
            new SqlParameter("@ProductId", product.ProductId));
        var before = await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.InventoryBalances WHERE BusinessId=@BusinessId AND ProductId=@ProductId;",
            new SqlParameter("@BusinessId", fixture.BusinessId),
            new SqlParameter("@ProductId", product.ProductId));

        using var update = await client.PutAsJsonAsync(
            $"/api/commerce/v1/products/{product.ProductId:D}",
            request with { Name = $"{request.Name} editado" });
        update.EnsureSuccessStatusCode();

        Assert.Equal(before, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.InventoryBalances WHERE BusinessId=@BusinessId AND ProductId=@ProductId;",
            new SqlParameter("@BusinessId", fixture.BusinessId),
            new SqlParameter("@ProductId", product.ProductId)));
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.InventoryBalances WHERE BusinessId=@BusinessId AND WarehouseId=@WarehouseId AND ProductId=@ProductId;",
            new SqlParameter("@BusinessId", fixture.BusinessId),
            new SqlParameter("@WarehouseId", fixture.WarehouseId),
            new SqlParameter("@ProductId", product.ProductId)));
    }

    [Fact]
    public async Task Product_workspace_creates_classification_brand_and_link_atomically()
    {
        var (taxProfileId, _, _) = await ConfigureCatalogAsync();
        var categoryId = Guid.NewGuid();
        var brandId = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT dbo.ProductCategories(ProductCategoryId,TenantId,Name,DisplayOrder,IsActive,IsBrowsable,CreatedAt)
              VALUES(@Category,@Tenant,N'Aceites',0,1,1,SYSUTCDATETIME());
            INSERT dbo.ProductBrands(ProductBrandId,TenantId,Name,IsActive,CreatedAt)
              VALUES(@Brand,@Tenant,N'Marca prueba',1,SYSDATETIMEOFFSET());
            """,
            new SqlParameter("@Category", categoryId),
            new SqlParameter("@Brand", brandId),
            new SqlParameter("@Tenant", fixture.TenantId));

        using var admin = fixture.CreateAdminClient(
            CatalogPermissionCodes.Create,
            CatalogPermissionCodes.ManagePrices,
            CatalogPermissionCodes.ManageCosts);
        using var parentResponse = await admin.PostAsJsonAsync(
            "/api/commerce/v1/products",
            ProductRequest(taxProfileId, [new ProductPriceInput(10_000m)], []));
        parentResponse.EnsureSuccessStatusCode();
        var parent = await parentResponse.Content.ReadFromJsonAsync<ProductDetail>();
        Assert.NotNull(parent);

        var request = ProductRequest(
            taxProfileId,
            [new ProductPriceInput(20_000m)],
            [new ProductBarcodeInput($"ATOMIC-{Guid.NewGuid():N}", true)]) with
        {
            ProductCategoryId = categoryId,
            ProductBrandId = brandId,
            AllowsFractionalSale = true,
            ManageInventory = false,
            Link = new ProductLinkInput(parent.ProductId, true, 2m, true, 2m)
        };
        using var childResponse = await admin.PostAsJsonAsync("/api/commerce/v1/products", request);
        Assert.Equal(HttpStatusCode.Created, childResponse.StatusCode);
        var child = await childResponse.Content.ReadFromJsonAsync<ProductDetail>();
        Assert.NotNull(child);

        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.Products WHERE ProductId=@Id AND ProductCategoryId=@Category AND ProductBrandId=@Brand AND AllowsFractionalSale=1;",
            new SqlParameter("@Id", child.ProductId), new SqlParameter("@Category", categoryId), new SqlParameter("@Brand", brandId)));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.ProductLinks WHERE ChildProductId=@Child AND ParentProductId=@Parent AND InventoryFactor=2 AND PriceFactor=2 AND IsActive=1;",
            new SqlParameter("@Child", child.ProductId), new SqlParameter("@Parent", parent.ProductId)));
    }

    [Fact]
    public async Task Linked_product_family_persists_bidirectional_conversion_configuration()
    {
        var (taxProfileId, _, _) = await ConfigureCatalogAsync();
        using var client = fixture.CreateAdminClient(
            CatalogPermissionCodes.Create,
            CatalogPermissionCodes.Read,
            CatalogPermissionCodes.Update,
            CatalogPermissionCodes.ManagePrices,
            CatalogPermissionCodes.ManageCosts);
        async Task<ProductDetail> CreateAsync(string name)
        {
            using var response = await client.PostAsJsonAsync("/api/commerce/v1/products",
                ProductRequest(taxProfileId, [new ProductPriceInput(10_000m)], []) with { Name = name });
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<ProductDetail>())!;
        }
        var rootRequest = ProductRequest(taxProfileId, [new ProductPriceInput(10_000m)], []) with
        {
            Name = $"Familia conversión {Guid.NewGuid():N}"
        };
        using var rootResponse = await client.PostAsJsonAsync("/api/commerce/v1/products", rootRequest);
        Assert.True(rootResponse.IsSuccessStatusCode, await rootResponse.Content.ReadAsStringAsync());
        var root = (await rootResponse.Content.ReadFromJsonAsync<ProductDetail>())!;
        var child = await CreateAsync($"Presentación conversión {Guid.NewGuid():N}");
        var current = (await client.GetFromJsonAsync<ProductMerchandisingConfiguration>(
            $"/api/commerce/v1/products/{root.ProductId:D}/merchandising"))!;
        var save = new SaveProductMerchandisingRequest(
            current.ProductCategoryId, current.ProductBrandId, current.BaseUnitCode,
            true, current.AllowsFractionalSale, current.IsWeighable, current.Scale,
            current.Barcodes, null,
            [new LinkedProductInput(child.ProductId, false, null, false, null, true, 0.5m)],
            2.5m);

        using var response = await client.PutAsJsonAsync(
            $"/api/commerce/v1/products/{root.ProductId:D}/merchandising", save);
        response.EnsureSuccessStatusCode();
        var configured = (await response.Content.ReadFromJsonAsync<ProductMerchandisingConfiguration>())!;

        Assert.Equal(2.5m, configured.ConversionMaximumLossPercent);
        var link = Assert.Single(configured.LinkedProducts);
        Assert.True(link.AllowsConversion);
        Assert.Equal(0.5m, link.ConversionFactor);
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.ProductLinks WHERE ParentProductId=@Parent AND ChildProductId=@Child AND AllowsConversion=1 AND ConversionFactor=0.5 AND SharesInventory=0;",
            new SqlParameter("@Parent", root.ProductId), new SqlParameter("@Child", child.ProductId)));

        await ExecuteAsync(
            "UPDATE dbo.InventoryBalances SET QuantityOnHand=5,AverageUnitCost=1000,InventoryValue=5000 WHERE BusinessId=@Business AND ProductId=@Child;",
            new SqlParameter("@Business", fixture.BusinessId), new SqlParameter("@Child", child.ProductId));
        using var merchandisingEditResponse = await client.PutAsJsonAsync(
            $"/api/commerce/v1/products/{root.ProductId:D}/merchandising", save with
            {
                ConversionMaximumLossPercent = 3m
            });
        Assert.True(merchandisingEditResponse.IsSuccessStatusCode,
            await merchandisingEditResponse.Content.ReadAsStringAsync());
        var merchandisingEdit = (await merchandisingEditResponse.Content
            .ReadFromJsonAsync<ProductMerchandisingConfiguration>())!;
        Assert.Equal(3m, merchandisingEdit.ConversionMaximumLossPercent);
        Assert.Equal(0.5m, Assert.Single(merchandisingEdit.LinkedProducts).ConversionFactor);
        Assert.Equal(5m, await ScalarAsync<decimal>(
            "SELECT QuantityOnHand FROM dbo.InventoryBalances WHERE BusinessId=@Business AND ProductId=@Child;",
            new SqlParameter("@Business", fixture.BusinessId), new SqlParameter("@Child", child.ProductId)));
        var completeEdit = rootRequest with
        {
            Name = rootRequest.Name + " editada",
            LinkedProducts = [new LinkedProductInput(child.ProductId, false, null, false, null, true, 0.5m)],
            ConversionMaximumLossPercent = 2.5m
        };
        using var completeEditResponse = await client.PutAsJsonAsync(
            $"/api/commerce/v1/products/{root.ProductId:D}", completeEdit);
        Assert.True(completeEditResponse.IsSuccessStatusCode,
            await completeEditResponse.Content.ReadAsStringAsync());
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.InventoryBalances WHERE BusinessId=@Business AND ProductId=@Child AND QuantityOnHand<>5;",
            new SqlParameter("@Business", fixture.BusinessId), new SqlParameter("@Child", child.ProductId)));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.ProductLinks WHERE ParentProductId=@Parent AND ChildProductId=@Child AND AllowsConversion=1 AND SharesInventory=0 AND IsActive=1;",
            new SqlParameter("@Parent", root.ProductId), new SqlParameter("@Child", child.ProductId)));

        using var sharingInventoryResponse = await client.PutAsJsonAsync(
            $"/api/commerce/v1/products/{root.ProductId:D}", completeEdit with
            {
                LinkedProducts = [new LinkedProductInput(child.ProductId, true, 1m, false, null, false, null)]
            });
        Assert.Equal(HttpStatusCode.BadRequest, sharingInventoryResponse.StatusCode);
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.ProductLinks WHERE ParentProductId=@Parent AND ChildProductId=@Child AND SharesInventory=0 AND IsActive=1;",
            new SqlParameter("@Parent", root.ProductId), new SqlParameter("@Child", child.ProductId)));

        using var invalidRootUpdate = await client.PutAsJsonAsync(
            $"/api/commerce/v1/products/{root.ProductId:D}", rootRequest with { ManageInventory = false });
        var invalidRootBody = await invalidRootUpdate.Content.ReadAsStringAsync();
        Assert.True(invalidRootUpdate.StatusCode == HttpStatusCode.BadRequest,
            $"Expected BadRequest, received {invalidRootUpdate.StatusCode}: {invalidRootBody}");
    }

    [Fact]
    public async Task Editing_inventory_management_controls_inventory_product_search()
    {
        var (taxProfileId, _, _) = await ConfigureCatalogAsync();
        var request = ProductRequest(
            taxProfileId,
            [new ProductPriceInput(10_000m)],
            [new ProductBarcodeInput($"INV-{Guid.NewGuid():N}", true)]) with
        {
            Name = $"Inventory editable {Guid.NewGuid():N}"
        };

        using var client = fixture.CreateAdminClient(
            CatalogPermissionCodes.Create,
            CatalogPermissionCodes.Read,
            CatalogPermissionCodes.Update,
            CatalogPermissionCodes.ManagePrices,
            CatalogPermissionCodes.ManageCosts,
            InventoryPermissionCodes.Read);
        using var create = await client.PostAsJsonAsync("/api/commerce/v1/products", request);
        create.EnsureSuccessStatusCode();
        var product = (await create.Content.ReadFromJsonAsync<ProductDetail>())!;

        var configuration = await client.GetFromJsonAsync<ProductMerchandisingConfiguration>(
            $"/api/commerce/v1/products/{product.ProductId:D}/merchandising");
        Assert.NotNull(configuration);
        Assert.True(configuration.ManageInventory);

        async Task SaveInventoryManagementAsync(bool manageInventory)
        {
            var save = new SaveProductMerchandisingRequest(
                configuration.ProductCategoryId,
                configuration.ProductBrandId,
                configuration.BaseUnitCode,
                manageInventory,
                configuration.AllowsFractionalSale,
                configuration.IsWeighable,
                configuration.Scale,
                configuration.Barcodes,
                configuration.Link is null ? null : new ProductLinkInput(
                    configuration.Link.ParentProductId,
                    configuration.Link.SharesInventory,
                    configuration.Link.InventoryFactor,
                    configuration.Link.SharesPrice,
                    configuration.Link.PriceFactor),
                configuration.LinkedProducts.Select(item => new LinkedProductInput(
                    item.ChildProductId,
                    item.SharesInventory,
                    item.InventoryFactor,
                    item.SharesPrice,
                    item.PriceFactor)).ToArray());
            using var response = await client.PutAsJsonAsync(
                $"/api/commerce/v1/products/{product.ProductId:D}/merchandising", save);
            response.EnsureSuccessStatusCode();
        }

        async Task<InventoryProductPage> SearchAsync() =>
            (await client.GetFromJsonAsync<InventoryProductPage>(
                $"/api/commerce/v1/inventory/products?warehouseId={fixture.WarehouseId:D}&search={Uri.EscapeDataString(request.Name)}&page=1&pageSize=50"))!;

        await SaveInventoryManagementAsync(false);
        Assert.DoesNotContain((await SearchAsync()).Items, item => item.ProductId == product.ProductId);
        Assert.Equal(0, await ScalarAsync<int>("SELECT CONVERT(int,ManageStock) FROM dbo.Products WHERE ProductId=@Product;", new SqlParameter("@Product", product.ProductId)));

        await SaveInventoryManagementAsync(true);
        Assert.Contains((await SearchAsync()).Items, item => item.ProductId == product.ProductId);
        Assert.Equal(1, await ScalarAsync<int>("SELECT CONVERT(int,ManageStock) FROM dbo.Products WHERE ProductId=@Product;", new SqlParameter("@Product", product.ProductId)));
    }

    [Fact]
    public async Task Catalog_push_failure_remains_durable_and_recovers_without_polling()
    {
        fixture.DrainSynchronizationMessages();
        var (taxProfileId, _, _) = await ConfigureCatalogAsync();
        var request = ProductRequest(
            taxProfileId,
            [new ProductPriceInput(9_900m)],
            [new ProductBarcodeInput(
                $"78{Random.Shared.NextInt64(10_000_000_000, 99_999_999_999)}",
                true)]);

        var previousCursor = await ScalarAsync<long>("""
            SELECT COALESCE(MAX(AvailableThroughCursor),0)
            FROM dbo.PosSynchronizationOutboxMessages
            WHERE BusinessId=@Business AND Stream=N'Catalog';
            """, new SqlParameter("@Business", fixture.BusinessId));

        fixture.FailNextSynchronizationPublication(fixture.BusinessId, "Catalog", previousCursor);
        using var admin = fixture.CreateAdminClient(
            CatalogPermissionCodes.Create,
            CatalogPermissionCodes.ManagePrices,
            CatalogPermissionCodes.ManageCosts);
        using var response = await admin.PostAsJsonAsync(
            "/api/commerce/v1/products",
            request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<ProductDetail>())!;

        var recovered = await ReadCatalogSynchronizationMessageAsync(previousCursor);
        Assert.Equal("Catalog", recovered.Stream);
        var durableReceiptObserved = false;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            durableReceiptObserved = await ScalarAsync<int>(
                """
                SELECT COUNT(*)
                FROM dbo.PosSynchronizationOutboxMessages o
                JOIN dbo.CatalogChanges c ON c.BusinessId=o.BusinessId
                  AND c.CatalogChangeId=o.AvailableThroughCursor
                WHERE c.ProductId=@Product AND o.Stream=N'Catalog'
                  AND o.AttemptCount=2 AND o.PublishedAt IS NOT NULL
                  AND o.LastError IS NULL;
                """,
                new SqlParameter("@Product", created.ProductId)) == 1;
            if (durableReceiptObserved) break;
            await Task.Delay(50);
        }

        Assert.True(
            durableReceiptObserved,
            "The failed push must be retried and durably acknowledged exactly once.");
    }

    [Fact]
    public async Task Product_is_administered_once_and_synchronized_to_physical_pos_sqlite()
    {
        fixture.DrainSynchronizationMessages();
        var (taxProfileId, priceChannelId, secondChannelId) = await ConfigureCatalogAsync();
        var request = ProductRequest(
            taxProfileId,
            [
                new ProductPriceInput(12_500m)
            ],
            [new ProductBarcodeInput("7701234500012", true)]);

        using var admin = fixture.CreateAdminClient(
            CatalogPermissionCodes.Create,
            CatalogPermissionCodes.Read,
            CatalogPermissionCodes.Update,
            CatalogPermissionCodes.Deactivate,
            CatalogPermissionCodes.ManagePrices,
            CatalogPermissionCodes.ReadCosts,
            CatalogPermissionCodes.ManageCosts);
        using var create = await admin.PostAsJsonAsync("/api/commerce/v1/products", request);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await create.Content.ReadFromJsonAsync<ProductDetail>();
        Assert.NotNull(created);
        var createdSignal = await ReadCatalogSynchronizationMessageAsync(0);
        Assert.Equal("Catalog", createdSignal.Stream);
        Assert.Equal(fixture.TenantId, createdSignal.TenantId);
        Assert.Equal(fixture.BusinessId, createdSignal.BusinessId);
        Assert.True(createdSignal.AvailableThroughCursor > 0);
        var suppliers = created.Suppliers!;

        Assert.Equal(12_500m, await ScalarAsync<decimal>(
            "SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Id AND IsActive=1;",
            new SqlParameter("@Id", created.ProductId)));
        Assert.Equal(12_500m, await ScalarAsync<decimal>(
            "SELECT PreparedAmount FROM dbo.ProductPrices WHERE ProductId=@Id AND IsActive=1;",
            new SqlParameter("@Id", created.ProductId)));
        var publishedSignal = createdSignal;
        var tierChannelId = Guid.NewGuid();
        var tierItemId = Guid.NewGuid();
        var tierCustomerId = Guid.NewGuid();
        var channelCustomerId = Guid.NewGuid();
        var tierPartyId = Guid.NewGuid();
        var channelPartyId = Guid.NewGuid();
        var countryId = await ScalarAsync<Guid>(
            "SELECT CountryId FROM dbo.Countries WHERE Code=N'CO';");
        await ExecuteAsync(
            """
            INSERT dbo.PriceChannels(PriceChannelId,TenantId,Code,Name,Strategy,IsActive,CreatedAt,ScopeKind,IndependentBusinessId)
              VALUES(@TierChannel,@Tenant,N'VIP',N'VIP',N'TieredProductPrice',1,SYSDATETIMEOFFSET(),'Independent',@Business);
            INSERT dbo.PriceChannelItems
              (PriceChannelItemId,PriceChannelId,ProductId,MinimumQuantity,Amount,CurrencyCode,ValidFrom,IsActive,CreatedAt)
              VALUES(@TierItem,@TierChannel,@Product,1,11000,N'COP',SYSDATETIMEOFFSET(),1,SYSDATETIMEOFFSET());
            UPDATE dbo.PriceChannels
              SET Strategy=N'PercentageOverBasePrice',Value=10,ScopeKind='All',IndependentBusinessId=NULL
              WHERE PriceChannelId=@Channel AND TenantId=@Tenant;
            INSERT dbo.Parties
              (PartyId,TenantId,PartyType,IdentificationCountryId,IdentificationTypeCode,
               Identification,NormalizedIdentification,DisplayName,CompletionStatus,IsActive,CreatedBy,CreatedAt)
              VALUES
              (@TierParty,@Tenant,N'NaturalPerson',@Country,N'CC',N'1001',N'1001',
               N'Tier channel customer',N'Complete',1,@User,SYSDATETIMEOFFSET()),
              (@ChannelParty,@Tenant,N'NaturalPerson',@Country,N'CC',N'1002',N'1002',
               N'Channel customer',N'Complete',1,@User,SYSDATETIMEOFFSET());
            INSERT dbo.Customers(CustomerId,PartyId,TenantId,IsActive,CreatedBy,CreatedAt)
              VALUES
              (@TierCustomer,@TierParty,@Tenant,1,@User,SYSDATETIMEOFFSET()),
              (@ChannelCustomer,@ChannelParty,@Tenant,1,@User,SYSDATETIMEOFFSET());
            INSERT dbo.CustomerPricingSettings(CustomerId,PriceChannelId,UpdatedBy,UpdatedAt)
              VALUES
              (@TierCustomer,@TierChannel,@User,SYSDATETIMEOFFSET()),
              (@ChannelCustomer,@Channel,@User,SYSDATETIMEOFFSET());
            """,
            new SqlParameter("@TierChannel", tierChannelId),
            new SqlParameter("@Business", fixture.BusinessId),
            new SqlParameter("@Tenant", fixture.TenantId),
            new SqlParameter("@User", fixture.UserId),
            new SqlParameter("@Country", countryId),
            new SqlParameter("@TierParty", tierPartyId),
            new SqlParameter("@ChannelParty", channelPartyId),
            new SqlParameter("@TierItem", tierItemId),
            new SqlParameter("@Channel", priceChannelId),
            new SqlParameter("@Product", created.ProductId),
            new SqlParameter("@TierCustomer", tierCustomerId),
            new SqlParameter("@ChannelCustomer", channelCustomerId));
        Assert.Single(suppliers);
        var filterUri = $"/api/commerce/v1/products?barcode=7701234500012&supplierId={suppliers.Single().SupplierId:D}&minimumPrice=12000&maximumPrice=13000&sortDescending=true";
        var page = await admin.GetFromJsonAsync<ProductPage>(filterUri);
        Assert.NotNull(page);
        Assert.Contains(page.Items, product => product.ProductId == created.ProductId);

        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.Products WHERE ProductId=@Id;",
            new SqlParameter("@Id", created.ProductId)));
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM sys.tables WHERE name=N'CatalogProducts';"));

        var sqlitePath = Path.Combine(Path.GetTempPath(), $"auraly-pos-catalog-{Guid.NewGuid():N}.db");
        try
        {
            var local = new PosCatalogStore($"Data Source={sqlitePath}");
            var sync = new PosCatalogSynchronizer(
                fixture.CreateClient(),
                local,
                new PosDeviceCredentials(fixture.DeviceId, ServerSliceFixture.DeviceSecret),
                new PosOperationalScope(fixture.BusinessId, fixture.WarehouseId));
            await sync.SynchronizeAsync();

            var captured = await local.CaptureAsync("7701234500012");
            Assert.NotNull(captured);
            Assert.Equal(12_500m, captured.Product.UnitPrice);
            Assert.Equal(1, await ScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.ProductPrices WHERE ProductId=@Id AND BusinessId=@BusinessId AND IsActive=1;",
                new SqlParameter("@Id", created.ProductId),
                new SqlParameter("@BusinessId", fixture.BusinessId)));
            Assert.Equal(0, await LocalScalarAsync(
                sqlitePath,
                "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name LIKE '%Supplier%';"));

            var tierPrice = await local.ResolvePriceAsync(created.ProductId, tierCustomerId, 1m);
            Assert.Equal("PriceChannel", tierPrice.Source);
            Assert.Equal(11_000m, tierPrice.Amount);
            var channelPrice = await local.ResolvePriceAsync(created.ProductId, channelCustomerId, 1m);
            Assert.Equal("PriceChannel", channelPrice.Source);
            Assert.Equal(13_750m, channelPrice.Amount);
            Assert.Equal(12_500m, (await local.ResolvePriceAsync(created.ProductId, null, 1m)).Amount);

            var attempted = request with
            {
                Name = "Coffee updated",
                Barcodes = [new ProductBarcodeInput("7701234500098", true)],
                Prices = [request.Prices.Single() with
                {
                    Amount = 13_250m,
                    PreparedAmount = 13_250m
                }]
            };
            using (var rejected = await admin.PutAsJsonAsync(
                       $"/api/commerce/v1/products/{created.ProductId:D}",
                       attempted))
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);

            var updated = attempted with
            {
                Prices = [request.Prices.Single() with
                {
                    Amount = 12_500m,
                    PreparedAmount = 12_500m
                }]
            };
            using var update = await admin.PutAsJsonAsync(
                $"/api/commerce/v1/products/{created.ProductId:D}",
                updated);
            update.EnsureSuccessStatusCode();
            Assert.Equal(0, await ScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.ProductPricePreparations WHERE ProductId=@Product;",
                new SqlParameter("@Product", created.ProductId)));
            var updatedSignal = await ReadCatalogSynchronizationMessageAsync(
                publishedSignal.AvailableThroughCursor);
            Assert.True(
                updatedSignal.AvailableThroughCursor >
                publishedSignal.AvailableThroughCursor);

            await sync.SynchronizeAsync();
            Assert.Null(await local.CaptureAsync("7701234500012"));
            var changed = await local.CaptureAsync("7701234500098");
            Assert.NotNull(changed);
            Assert.Equal(12_500m, changed.Product.UnitPrice);

            using var deactivate = await admin.PostAsync(
                $"/api/commerce/v1/products/{created.ProductId:D}/deactivate",
                content: null);
            Assert.Equal(HttpStatusCode.NoContent, deactivate.StatusCode);
            var deactivatedSignal = await ReadCatalogSynchronizationMessageAsync(
                updatedSignal.AvailableThroughCursor);
            Assert.True(deactivatedSignal.AvailableThroughCursor >
                        updatedSignal.AvailableThroughCursor);
            await sync.SynchronizeAsync();
            Assert.Null(await local.CaptureAsync("7701234500098"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(sqlitePath)) File.Delete(sqlitePath);
        }
    }

    [Fact]
    public async Task Supplier_cost_changes_are_versioned_without_recreating_the_supplier_product()
    {
        var (taxProfileId, _, _) = await ConfigureCatalogAsync();
        var request = ProductRequest(
            taxProfileId,
            [new ProductPriceInput(12_500m)],
            [new ProductBarcodeInput($"76{Random.Shared.NextInt64(10_000_000_000, 99_999_999_999)}", true)]);

        using var admin = fixture.CreateAdminClient(
            CatalogPermissionCodes.Create,
            CatalogPermissionCodes.Update,
            CatalogPermissionCodes.ManagePrices,
            CatalogPermissionCodes.ManageCosts);
        using var creation = await admin.PostAsJsonAsync("/api/commerce/v1/products", request);
        creation.EnsureSuccessStatusCode();
        var created = (await creation.Content.ReadFromJsonAsync<ProductDetail>())!;
        var supplier = Assert.Single(created.Suppliers!);
        var supplierProductId = await ScalarAsync<Guid>(
            "SELECT SupplierProductId FROM dbo.SupplierProducts WHERE ProductId=@Product AND SupplierId=@Supplier;",
            new SqlParameter("@Product", created.ProductId),
            new SqlParameter("@Supplier", supplier.SupplierId));

        var changedRequest = request with
        {
            Prices = request.Prices,
            Suppliers = [supplier with { BaseUnitCost = 8_500m }]
        };
        using var changed = await admin.PutAsJsonAsync(
            $"/api/commerce/v1/products/{created.ProductId:D}", changedRequest);
        Assert.True(changed.IsSuccessStatusCode, await changed.Content.ReadAsStringAsync());

        Assert.Equal(supplierProductId, await ScalarAsync<Guid>(
            "SELECT SupplierProductId FROM dbo.SupplierProducts WHERE ProductId=@Product AND SupplierId=@Supplier;",
            new SqlParameter("@Product", created.ProductId),
            new SqlParameter("@Supplier", supplier.SupplierId)));
        Assert.Equal(2, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.SupplierCostAgreements WHERE SupplierProductId=@Id;",
            new SqlParameter("@Id", supplierProductId)));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.SupplierCostAgreements WHERE SupplierProductId=@Id AND IsActive=1 AND BaseUnitCost=8500;",
            new SqlParameter("@Id", supplierProductId)));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.SupplierCostAgreements WHERE SupplierProductId=@Id AND IsActive=0 AND ValidUntil IS NOT NULL;",
            new SqlParameter("@Id", supplierProductId)));

        using var replay = await admin.PutAsJsonAsync(
            $"/api/commerce/v1/products/{created.ProductId:D}", changedRequest);
        replay.EnsureSuccessStatusCode();
        Assert.Equal(2, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.SupplierCostAgreements WHERE SupplierProductId=@Id;",
            new SqlParameter("@Id", supplierProductId)));
    }

    [Fact]
    public async Task Complete_product_edit_can_change_primary_supplier_and_prepare_a_new_sale_price()
    {
        var (taxProfileId, _, _) = await ConfigureCatalogAsync();
        var request = ProductRequest(taxProfileId, [new ProductPriceInput(12_500m)], []);
        using var admin = fixture.CreateAdminClient(
            CatalogPermissionCodes.Create, CatalogPermissionCodes.Read, CatalogPermissionCodes.Update,
            CatalogPermissionCodes.ManagePrices, CatalogPermissionCodes.ManageCosts);
        using var creation = await admin.PostAsJsonAsync("/api/commerce/v1/products", request);
        Assert.True(creation.IsSuccessStatusCode, await creation.Content.ReadAsStringAsync());
        var created = (await creation.Content.ReadFromJsonAsync<ProductDetail>())!;

        var secondSupplierId = Guid.NewGuid();
        var secondPartyId = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT dbo.Parties(PartyId,TenantId,PartyType,DisplayName,LegalName,CompletionStatus,IsActive,CreatedBy,CreatedAt)
            VALUES(@Party,@Tenant,N'Organization',N'Proveedor alterno',N'Proveedor alterno',N'Incomplete',1,@User,SYSDATETIMEOFFSET());
            INSERT dbo.Suppliers(SupplierId,TenantId,PartyId,Identification,Name,IsActive,CreatedAt)
            VALUES(@Supplier,@Tenant,@Party,@Identification,N'Proveedor alterno',1,SYSDATETIMEOFFSET());
            """,
            new SqlParameter("@Party", secondPartyId), new SqlParameter("@Tenant", fixture.TenantId),
            new SqlParameter("@User", fixture.UserId), new SqlParameter("@Supplier", secondSupplierId),
            new SqlParameter("@Business", fixture.BusinessId),
            new SqlParameter("@Identification", $"ALT-{secondSupplierId:N}"));
        try
        {
            await using (var connection = new SqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
                await using var legacy = new SqlCommand("""
                    UPDATE dbo.Products SET UnitsPerPurchasePackage=NULL WHERE ProductId=@Product;
                    UPDATE dbo.SupplierProducts SET PurchasePresentationName=N'Caja',UnitsPerPresentation=12 WHERE ProductId=@Product;
                    """, connection, transaction);
                legacy.Parameters.AddWithValue("@Product", created.ProductId);
                await legacy.ExecuteNonQueryAsync();
                const string release = "0.1.1-rc102";
                await fixture.ApplyReleaseScriptAsync(release, "post.sql", connection, transaction);
                await using var factor = new SqlCommand("""
                    SELECT UnitsPerPurchasePackage FROM dbo.Products WHERE ProductId=@Product;
                    """, connection, transaction);
                factor.Parameters.AddWithValue("@Product", created.ProductId);
                Assert.Equal(12m, (decimal)(await factor.ExecuteScalarAsync())!);

                legacy.CommandText = """
                    INSERT dbo.SupplierProducts(SupplierProductId,TenantId,ProductId,SupplierId,PurchasePresentationName,UnitsPerPresentation,IsPrimary,IsActive,CreatedAt)
                    SELECT NEWID(),TenantId,ProductId,@OtherSupplier,N'Bulto',24,0,1,SYSDATETIMEOFFSET()
                    FROM dbo.Products WHERE ProductId=@Product;
                    """;
                legacy.Parameters.AddWithValue("@OtherSupplier", secondSupplierId);
                await legacy.ExecuteNonQueryAsync();
                await fixture.ApplyReleaseScriptAsync(release, "post.sql", connection, transaction);
                Assert.Equal(12m, (decimal)(await factor.ExecuteScalarAsync())!);

                legacy.CommandText = """
                    UPDATE dbo.Products SET PurchasePackageCode=NULL,UnitsPerPurchasePackage=NULL WHERE ProductId=@Product;
                    """;
                await legacy.ExecuteNonQueryAsync();
                await fixture.ApplyReleaseScriptAsync(release, "post.sql", connection, transaction);
                Assert.Equal(1m, (decimal)(await factor.ExecuteScalarAsync())!);
                await transaction.RollbackAsync();
            }

            var changed = request with
            {
                Prices = [request.Prices.Single() with { PreparedAmount = 14_900m, InputMode = "SalePrice" }],
                PurchasePackage = new("Caja", 12m),
                Suppliers = [request.Suppliers.Single() with { IsPrimary = false },
                    new SupplierCostInput(secondSupplierId, $"ALT-{secondSupplierId:N}",
                        "Proveedor alterno", "ALT-CODE", 8_400m, true)]
            };
            using var response = await admin.PutAsJsonAsync(
                $"/api/commerce/v1/products/{created.ProductId:D}", changed);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            var detail = (await response.Content.ReadFromJsonAsync<ProductDetail>())!;
            Assert.Equal(changed.PurchasePackage, detail.PurchasePackage);
            Assert.Equal(12_500m, Assert.Single(detail.Prices).Amount);
            Assert.Equal(14_900m, Assert.Single(detail.Prices).PreparedAmount);
            Assert.Equal(1, await ScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.SupplierProducts WHERE ProductId=@Product AND SupplierId=@Supplier AND IsPrimary=1 AND IsActive=1;",
                new SqlParameter("@Product", created.ProductId), new SqlParameter("@Supplier", secondSupplierId)));
            Assert.Equal(1, await ScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.SupplierProducts WHERE ProductId=@Product AND SupplierId=@Supplier AND IsPrimary=0 AND IsActive=1;",
                new SqlParameter("@Product", created.ProductId), new SqlParameter("@Supplier", fixture.SupplierId)));
            Assert.Equal(14_900m, await ScalarAsync<decimal>(
                "SELECT PreparedAmount FROM dbo.ProductPricePreparations WHERE ProductId=@Product AND Status=N'Pending';",
                new SqlParameter("@Product", created.ProductId)));
        }
        finally
        {
            await ExecuteAsync(
                """
                DELETE agreements FROM dbo.SupplierCostAgreements agreements
                  JOIN dbo.SupplierProducts relations ON relations.SupplierProductId=agreements.SupplierProductId
                  WHERE relations.SupplierId=@Supplier;
                DELETE dbo.SupplierProducts WHERE SupplierId=@Supplier;
                DELETE dbo.Suppliers WHERE SupplierId=@Supplier;
                DELETE dbo.Parties WHERE PartyId=@Party;
                """,
                new SqlParameter("@Supplier", secondSupplierId), new SqlParameter("@Party", secondPartyId));
        }
    }

    [Fact]
    public async Task Complete_product_edit_is_one_transaction_including_aliases_images_and_prepared_price()
    {
        var (taxProfileId, _, _) = await ConfigureCatalogAsync();
        var firstBaseRequest = ProductRequest(taxProfileId, [new ProductPriceInput(12_500m)], []);
        var firstRequest = firstBaseRequest with
        {
            PurchaseTaxProfileId = taxProfileId,
            PurchaseTaxTreatment = "DeductibleInputVat",
            Suppliers = [firstBaseRequest.Suppliers.Single() with { SupplierId = Guid.NewGuid() }]
        };
        var secondBaseRequest = ProductRequest(taxProfileId, [new ProductPriceInput(15_000m)], []);
        var secondRequest = secondBaseRequest with
        {
            PurchaseTaxProfileId = taxProfileId,
            PurchaseTaxTreatment = "DeductibleInputVat",
            Suppliers = [secondBaseRequest.Suppliers.Single() with { SupplierId = Guid.NewGuid() }]
        };
        using var admin = fixture.CreateAdminClient(
            CatalogPermissionCodes.Create,
            CatalogPermissionCodes.Read,
            CatalogPermissionCodes.Update,
            CatalogPermissionCodes.ManagePrices,
            CatalogPermissionCodes.ManageCosts);

        using var firstCreation = await admin.PostAsJsonAsync("/api/commerce/v1/products", firstRequest);
        using var secondCreation = await admin.PostAsJsonAsync("/api/commerce/v1/products", secondRequest);
        Assert.True(firstCreation.IsSuccessStatusCode, await firstCreation.Content.ReadAsStringAsync());
        Assert.True(secondCreation.IsSuccessStatusCode, await secondCreation.Content.ReadAsStringAsync());
        var first = (await firstCreation.Content.ReadFromJsonAsync<ProductDetail>())!;
        var second = (await secondCreation.Content.ReadFromJsonAsync<ProductDetail>())!;
        var alias = $"Presentación especial {Guid.NewGuid():N}";
        var firstImageId = Guid.NewGuid();
        var successfulEdit = firstRequest with
        {
            Name = "Producto editado completamente",
            Prices = [firstRequest.Prices.Single() with { PreparedAmount = 13_900m }],
            Suppliers = first.Suppliers!.Select(supplier => supplier with { BaseUnitCost = 8_000m }).ToArray(),
            Aliases = [new ProductAliasInput(alias)],
            Images = [new ProductImageInput(firstImageId, null, $"products/{first.ProductId:N}/image.webp", "Portada", 0, true)]
        };

        using var success = await admin.PutAsJsonAsync(
            $"/api/commerce/v1/products/{first.ProductId:D}", successfulEdit);
        success.EnsureSuccessStatusCode();
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.ProductAliases WHERE ProductId=@Product AND Alias=@Alias AND Status=1;",
            new SqlParameter("@Product", first.ProductId), new SqlParameter("@Alias", alias)));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.ProductImages WHERE ProductId=@Product AND ProductImageId=@Image AND IsPrimary=1;",
            new SqlParameter("@Product", first.ProductId), new SqlParameter("@Image", firstImageId)));
        Assert.Equal(13_900m, await ScalarAsync<decimal>(
            "SELECT PreparedAmount FROM dbo.ProductPricePreparations WHERE ProductId=@Product AND Status=N'Pending';",
            new SqlParameter("@Product", first.ProductId)));

        var rejectedImageId = Guid.NewGuid();
        var rejectedEdit = secondRequest with
        {
            Name = "Este nombre debe revertirse",
            Prices = [secondRequest.Prices.Single() with { PreparedAmount = 99_000m }],
            Suppliers = second.Suppliers!.Select(supplier => supplier with { BaseUnitCost = 8_000m }).ToArray(),
            Aliases = [new ProductAliasInput(alias)],
            Images = [new ProductImageInput(rejectedImageId, null, $"products/{second.ProductId:N}/rejected.webp", null, 0, true)]
        };
        using var rejected = await admin.PutAsJsonAsync(
            $"/api/commerce/v1/products/{second.ProductId:D}", rejectedEdit);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(secondRequest.Name, await ScalarAsync<string>(
            "SELECT Name FROM dbo.Products WHERE ProductId=@Product;",
            new SqlParameter("@Product", second.ProductId)));
        Assert.Equal(secondRequest.Prices.Single().Amount, await ScalarAsync<decimal>(
            "SELECT PreparedAmount FROM dbo.ProductPrices WHERE ProductId=@Product AND IsActive=1;",
            new SqlParameter("@Product", second.ProductId)));
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.ProductImages WHERE ProductId=@Product AND ProductImageId=@Image;",
            new SqlParameter("@Product", second.ProductId), new SqlParameter("@Image", rejectedImageId)));
    }
    [Fact]
    public async Task Security_uniqueness_and_warehouse_negative_policy_are_enforced()
    {
        var (taxProfileId, priceChannelId, _) = await ConfigureCatalogAsync();
        var barcode = $"77{Random.Shared.NextInt64(10_000_000_000, 99_999_999_999)}";
        var request = ProductRequest(
            taxProfileId,
            [new ProductPriceInput(10_000m)],
            [new ProductBarcodeInput(barcode, true)]) with
        {
            ProductCode = $"SEC-{Guid.NewGuid():N}"
        };

        using var denied = fixture.CreateAdminClient(CatalogPermissionCodes.Read);
        using var deniedResponse = await denied.PostAsJsonAsync("/api/commerce/v1/products", request);
        Assert.Equal(HttpStatusCode.Forbidden, deniedResponse.StatusCode);

        using var admin = fixture.CreateAdminClient(
            CatalogPermissionCodes.Create,
            CatalogPermissionCodes.Update,
            CatalogPermissionCodes.ManagePrices,
            CatalogPermissionCodes.ManageCosts);
        using var createdResponse = await admin.PostAsJsonAsync("/api/commerce/v1/products", request);
        createdResponse.EnsureSuccessStatusCode();
        var created = (await createdResponse.Content.ReadFromJsonAsync<ProductDetail>())!;

        using var wrongScope = await admin.PostAsJsonAsync(
            "/api/commerce/v1/products",
            request with { BusinessId = Guid.NewGuid(), ProductCode = $"OTHER-{Guid.NewGuid():N}" });
        Assert.Equal(HttpStatusCode.Forbidden, wrongScope.StatusCode);

        using var duplicate = await admin.PostAsJsonAsync(
            "/api/commerce/v1/products",
            request with { ProductCode = $"DUP-{Guid.NewGuid():N}" });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        var duplicateBody = await duplicate.Content.ReadAsStringAsync();
        Assert.Contains(barcode, duplicateBody, StringComparison.Ordinal);
        Assert.Contains("asignado", duplicateBody, StringComparison.OrdinalIgnoreCase);

        var secondRequest = request with
        {
            ProductCode = $"SECOND-{Guid.NewGuid():N}",
            Barcodes = [new ProductBarcodeInput($"79{Random.Shared.NextInt64(10_000_000_000, 99_999_999_999)}", true)],
            Identifiers = [new ProductIdentifierInput("Alternate", $"ALT-{Guid.NewGuid():N}")]
        };
        using var secondCreation = await admin.PostAsJsonAsync(
            "/api/commerce/v1/products", secondRequest);
        secondCreation.EnsureSuccessStatusCode();
        var secondProduct = (await secondCreation.Content.ReadFromJsonAsync<ProductDetail>())!;
        using var duplicateUpdate = await admin.PutAsJsonAsync(
            $"/api/commerce/v1/products/{secondProduct.ProductId:D}",
            secondRequest with { Barcodes = [new ProductBarcodeInput(barcode, true)] });
        Assert.Equal(HttpStatusCode.Conflict, duplicateUpdate.StatusCode);
        Assert.Contains(barcode, await duplicateUpdate.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        using var ownBarcodeUpdate = await admin.PutAsJsonAsync(
            $"/api/commerce/v1/products/{created.ProductId:D}", request);
        ownBarcodeUpdate.EnsureSuccessStatusCode();

        var sync = new PosCatalogSynchronizer(
            fixture.CreateClient(),
            new PosCatalogStore($"Data Source={Path.Combine(Path.GetTempPath(), $"unused-{Guid.NewGuid():N}.db")}"),
            new PosDeviceCredentials(fixture.DeviceId, ServerSliceFixture.DeviceSecret),
                new PosOperationalScope(fixture.BusinessId, fixture.WarehouseId));
        var allowed = await sync.CheckAvailabilityAsync(
            new InventoryAvailabilityRequest(created.ProductId, fixture.WarehouseId, 1m, Guid.NewGuid()));
        Assert.False(allowed.ValidationRequired);
        Assert.True(allowed.IsAvailable);

        await ExecuteAsync(
            "UPDATE dbo.Warehouses SET AllowNegativeStockSales=0 WHERE WarehouseId=@Id;",
            new SqlParameter("@Id", fixture.WarehouseId));
        var blocked = await sync.CheckAvailabilityAsync(
            new InventoryAvailabilityRequest(created.ProductId, fixture.WarehouseId, 1m, Guid.NewGuid()));
        Assert.True(blocked.ValidationRequired);
        Assert.False(blocked.IsAvailable);
        var batch = await sync.CheckAvailabilityBatchAsync(
            new InventoryAvailabilityBatchRequest(fixture.WarehouseId, Guid.NewGuid(),
            [new(created.ProductId, 1m), new(secondProduct.ProductId, 1m)]));
        Assert.Equal([created.ProductId, secondProduct.ProductId], batch.Select(item => item.ProductId));
        Assert.All(batch, item =>
        {
            Assert.True(item.ValidationRequired);
            Assert.False(item.IsAvailable);
        });
        var outsideProduct = await Assert.ThrowsAsync<HttpRequestException>(() =>
            sync.CheckAvailabilityBatchAsync(new InventoryAvailabilityBatchRequest(
                fixture.WarehouseId, Guid.NewGuid(),
                [new(created.ProductId, 1m), new(Guid.NewGuid(), 1m)])));
        Assert.Equal(HttpStatusCode.Forbidden, outsideProduct.StatusCode);
        await ExecuteAsync(
            "UPDATE dbo.Warehouses SET AllowNegativeStockSales=1 WHERE WarehouseId=@Id;",
            new SqlParameter("@Id", fixture.WarehouseId));
    }

    [Fact]
    public async Task New_product_keeps_one_tenant_ficha_and_independent_business_price_rows()
    {
        var (taxProfileId, _, _) = await ConfigureCatalogAsync();
        var secondBusinessId = Guid.NewGuid();
        await ExecuteAsync(
            """
            INSERT dbo.Businesses(BusinessId,TenantId,Name,Description,Address,Phone,Email,Website,IsActive,CreatedAt)
            VALUES(@OtherBusiness,@Tenant,N'Sede de prueba',N'Precios independientes',N'Bogotá',N'3000000000',
              @Email,N'https://auraly.test',1,SYSUTCDATETIME());
            DECLARE @RoleId UNIQUEIDENTIFIER=(SELECT TOP(1) RoleId FROM dbo.UserRoles WHERE UserId=@UserId);
            INSERT dbo.UserRoles(UserRoleId,UserId,RoleId,BusinessId,AssignedAt)
            VALUES(NEWID(),@UserId,@RoleId,@OtherBusiness,SYSUTCDATETIME());
            """,
            new SqlParameter("@OtherBusiness", secondBusinessId),
            new SqlParameter("@Tenant", fixture.TenantId),
            new SqlParameter("@UserId", fixture.UserId),
            new SqlParameter("@Email", $"branch-{secondBusinessId:N}@auraly.test"));
        try
        {
            using var admin = fixture.CreateAdminClient(
                CatalogPermissionCodes.Create, CatalogPermissionCodes.Read,
                CatalogPermissionCodes.ManagePrices, CatalogPermissionCodes.ManageCosts);
            var barcode = $"TENANT-{Guid.NewGuid():N}";
            var firstRequest = ProductRequest(taxProfileId,
                [new ProductPriceInput(10_000m)], [new ProductBarcodeInput(barcode, true)]);
            using var firstResponse = await admin.PostAsJsonAsync(
                "/api/commerce/v1/products", firstRequest);
            Assert.True(firstResponse.IsSuccessStatusCode, await firstResponse.Content.ReadAsStringAsync());
            var first = (await firstResponse.Content.ReadFromJsonAsync<ProductDetail>())!;
            Assert.Equal(1, await ScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.Products WHERE ProductId=@Product AND TenantId=@Tenant;",
                new SqlParameter("@Product", first.ProductId), new SqlParameter("@Tenant", fixture.TenantId)));
            Assert.Equal(1, await ScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.ProductPrices WHERE ProductId=@Product AND BusinessId=@OtherBusiness;",
                new SqlParameter("@Product", first.ProductId), new SqlParameter("@OtherBusiness", secondBusinessId)));
            await ExecuteAsync(
                "UPDATE dbo.ProductPrices SET Amount=15000,PreparedAmount=15000 WHERE BusinessId=@OtherBusiness AND ProductId=@Product;",
                new SqlParameter("@OtherBusiness", secondBusinessId), new SqlParameter("@Product", first.ProductId));
            Assert.Equal(10_000m, await ScalarAsync<decimal>(
                "SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Product AND BusinessId=@Business;",
                new SqlParameter("@Product", first.ProductId), new SqlParameter("@Business", fixture.BusinessId)));

            using var secondAdmin = fixture.CreateAdminClientWithBusinessHeader(secondBusinessId,
                CatalogPermissionCodes.Read, CatalogPermissionCodes.Update,
                CatalogPermissionCodes.ManagePrices, CatalogPermissionCodes.ReadCosts,
                CatalogPermissionCodes.ManageCosts);
            var secondDetail = await secondAdmin.GetFromJsonAsync<ProductDetail>(
                $"/api/commerce/v1/products/{first.ProductId:D}");
            Assert.NotNull(secondDetail);
            Assert.Equal(first.ProductId, secondDetail.ProductId);
            Assert.Equal(secondBusinessId, secondDetail.BusinessId);
            Assert.Equal(firstRequest.Name, secondDetail.Name);
            Assert.Equal(taxProfileId, secondDetail.SalesTaxProfileId);
            Assert.Equal(taxProfileId, secondDetail.PurchaseTaxProfileId);
            Assert.Contains(barcode, secondDetail.Barcodes);
            Assert.Contains(secondDetail.Suppliers!, supplier => supplier.SupplierId == fixture.SupplierId);
            Assert.Equal(15_000m, Assert.Single(secondDetail.Prices).Amount);

            using var editedFromSecond = await secondAdmin.PutAsJsonAsync(
                $"/api/commerce/v1/products/{first.ProductId:D}",
                firstRequest with {
                    BusinessId = secondBusinessId,
                    Name = "Coffee 500 g actualizado",
                    Prices = [firstRequest.Prices.Single() with { Amount = 15_000m }]
                });
            Assert.True(editedFromSecond.IsSuccessStatusCode,
                await editedFromSecond.Content.ReadAsStringAsync());
            var firstDetail = await admin.GetFromJsonAsync<ProductDetail>(
                $"/api/commerce/v1/products/{first.ProductId:D}");
            Assert.NotNull(firstDetail);
            Assert.Equal("Coffee 500 g actualizado", firstDetail.Name);
            Assert.Equal(10_000m, Assert.Single(firstDetail.Prices).Amount);

            await ExecuteAsync(
                "UPDATE dbo.Businesses SET SharesProductPrices=1 WHERE BusinessId IN (@Business,@OtherBusiness);",
                new SqlParameter("@Business", fixture.BusinessId),
                new SqlParameter("@OtherBusiness", secondBusinessId));
            using var secondResponse = await admin.PostAsJsonAsync(
                "/api/commerce/v1/products",
                ProductRequest(taxProfileId, [new ProductPriceInput(12_000m)], []));
            Assert.True(secondResponse.IsSuccessStatusCode, await secondResponse.Content.ReadAsStringAsync());
            var second = (await secondResponse.Content.ReadFromJsonAsync<ProductDetail>())!;
            Assert.Equal(2, await ScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.ProductPrices WHERE ProductId=@Product AND BusinessId IN (@Business,@OtherBusiness) AND IsActive=1;",
                new SqlParameter("@Product", second.ProductId),
                new SqlParameter("@Business", fixture.BusinessId),
                new SqlParameter("@OtherBusiness", secondBusinessId)));
        }
        finally
        {
            await ExecuteAsync(
                """
                UPDATE dbo.Businesses SET SharesProductPrices=0 WHERE BusinessId=@Business;
                DELETE dbo.UserRoles WHERE BusinessId=@OtherBusiness;
                UPDATE dbo.Businesses SET IsActive=0,SharesProductPrices=0 WHERE BusinessId=@OtherBusiness;
                """,
                new SqlParameter("@Business", fixture.BusinessId),
                new SqlParameter("@OtherBusiness", secondBusinessId));
        }
    }

    [Fact]
    public async Task Warehouse_availability_uses_stable_product_identity_and_hides_system_warehouses()
    {
        await ConfigureCatalogAsync();
        var currentProductId = Guid.NewGuid();
        var otherBusinessId = Guid.NewGuid();
        var otherWarehouseId = Guid.NewGuid();
        var otherSystemWarehouseId = Guid.NewGuid();
        var barcode = $"AVAIL-{Guid.NewGuid():N}";
        var productCode = $"SITE-{Guid.NewGuid():N}";

        try
        {
            await ExecuteAsync(
                """
                INSERT dbo.Businesses(BusinessId,TenantId,Name,Description,Address,Phone,Email,Website,IsActive,CreatedAt)
                VALUES(@OtherBusiness,@Tenant,N'Sede secundaria',N'Prueba de disponibilidad',N'Bogotá',N'3000000000',
                  @Email,N'https://auraly.test',1,SYSUTCDATETIME());
                INSERT dbo.Warehouses(WarehouseId,BusinessId,Code,Name,AllowNegativeStockSales,IsSystem,UseForSales,UseForGoodsReceipts,IsInventoryVisible,IsActive,CreatedAt)
                VALUES
                  (@OtherWarehouse,@OtherBusiness,N'PUBLIC',N'Bodega pública',0,0,1,1,1,1,SYSDATETIMEOFFSET()),
                  (@OtherSystemWarehouse,@OtherBusiness,N'AVE',N'Averías',0,1,0,0,0,1,SYSDATETIMEOFFSET());
                INSERT dbo.Products(ProductId,TenantId,ProductCode,BaseUnitCode,TaxProfileId,Name,ManageStock,IsActive)
                VALUES(@CurrentProduct,@Tenant,@ProductCode,N'EA',@CurrentTax,N'Producto tenant',1,1);
                INSERT dbo.ProductBarcodes(ProductBarcodeId,TenantId,ProductId,Barcode,IsPrimary,IsActive,CreatedAt)
                VALUES(NEWID(),@Tenant,@CurrentProduct,@Barcode,1,1,SYSDATETIMEOFFSET());
                INSERT dbo.InventoryBalances(BusinessId,WarehouseId,ProductId,QuantityOnHand,AverageUnitCost,InventoryValue,LastProcessingSequence,UpdatedAt)
                VALUES
                  (@Business,@CurrentWarehouse,@CurrentProduct,-3,10,-30,1,SYSDATETIMEOFFSET()),
                  (@OtherBusiness,@OtherWarehouse,@CurrentProduct,7,10,70,1,SYSDATETIMEOFFSET()),
                  (@OtherBusiness,@OtherSystemWarehouse,@CurrentProduct,99,0,0,1,SYSDATETIMEOFFSET());
                """,
                new SqlParameter("@Tenant", fixture.TenantId),
                new SqlParameter("@Business", fixture.BusinessId),
                new SqlParameter("@CurrentWarehouse", fixture.WarehouseId),
                new SqlParameter("@CurrentTax", fixture.TaxProfileId),
                new SqlParameter("@CurrentProduct", currentProductId),
                new SqlParameter("@OtherBusiness", otherBusinessId),
                new SqlParameter("@OtherWarehouse", otherWarehouseId),
                new SqlParameter("@OtherSystemWarehouse", otherSystemWarehouseId),
                new SqlParameter("@ProductCode", productCode),
                new SqlParameter("@Barcode", barcode),
                new SqlParameter("@Email", $"availability-{otherBusinessId:N}@auraly.test"));

            using var currentOnly = fixture.CreateAdminClient("inventory.read");
            var currentItems = await currentOnly.GetFromJsonAsync<List<ProductWarehouseAvailabilityItem>>(
                $"/api/commerce/v1/products/{currentProductId:D}/warehouse-availability");
            Assert.NotNull(currentItems);
            Assert.All(currentItems, item => Assert.Equal(fixture.BusinessId, item.BusinessId));
            Assert.Contains(currentItems, item => item.WarehouseId == fixture.WarehouseId && item.QuantityOnHand == -3m);

            using var allSites = fixture.CreateAdminClient("inventory.read", "businesses.read");
            var allItems = await allSites.GetFromJsonAsync<List<ProductWarehouseAvailabilityItem>>(
                $"/api/commerce/v1/products/{currentProductId:D}/warehouse-availability");
            Assert.NotNull(allItems);
            Assert.Contains(allItems, item => item.BusinessId == otherBusinessId
                && item.WarehouseId == otherWarehouseId
                && item.ProductId == currentProductId
                && item.QuantityOnHand == 7m);
            Assert.DoesNotContain(allItems, item => item.WarehouseId == otherSystemWarehouseId);

            using var cashier = fixture.CreateAdminClient("pos.inventory.availability.read");
            var posItems = await cashier.GetFromJsonAsync<List<ProductWarehouseAvailabilityItem>>(
                $"/api/commerce/v1/pos/catalog/products/{currentProductId:D}/warehouse-availability");
            Assert.NotNull(posItems);
            Assert.All(posItems, item => Assert.Equal(fixture.BusinessId, item.BusinessId));

            using var inventoryOnly = fixture.CreateAdminClient("inventory.read");
            using var deniedPosResponse = await inventoryOnly.GetAsync(
                $"/api/commerce/v1/pos/catalog/products/{currentProductId:D}/warehouse-availability");
            Assert.Equal(HttpStatusCode.Forbidden, deniedPosResponse.StatusCode);
        }
        finally
        {
            await ExecuteAsync(
                """
                DELETE dbo.InventoryBalances WHERE ProductId=@CurrentProduct;
                DELETE dbo.ProductBarcodes WHERE ProductId=@CurrentProduct;
                DELETE dbo.Products WHERE ProductId=@CurrentProduct;
                DELETE dbo.Warehouses WHERE BusinessId=@OtherBusiness;
                DELETE dbo.Businesses WHERE BusinessId=@OtherBusiness;
                """,
                new SqlParameter("@CurrentProduct", currentProductId),
                new SqlParameter("@OtherBusiness", otherBusinessId));
        }
    }

    private async Task<(Guid Tax, Guid Channel, Guid Second)> ConfigureCatalogAsync()
    {
        var tax = fixture.TaxProfileId;
        var channel = fixture.PriceChannelId;
        var second = Guid.Parse("019ad230-6e45-7a28-a71e-25584f52bd65");
        const string sql = """
            IF NOT EXISTS (SELECT 1 FROM dbo.ProductUnits WHERE TenantId=@Tenant AND Code=N'EA')
              INSERT dbo.ProductUnits(ProductUnitId,TenantId,Code,Name,Symbol,AllowsFractionalQuantity,DecimalPlaces,IsActive,CreatedAt)
              VALUES(NEWID(),@Tenant,N'EA',N'Unidad',N'und',0,0,1,SYSDATETIMEOFFSET());
            IF NOT EXISTS (SELECT 1 FROM dbo.TaxProfiles WHERE TaxProfileId=@Tax)
              INSERT dbo.TaxProfiles(TaxProfileId,TenantId,Code,Name,Rate,IsActive,CreatedAt)
              VALUES(@Tax,@Tenant,N'VAT19',N'IVA 19%',19,1,SYSDATETIMEOFFSET());
            IF NOT EXISTS (SELECT 1 FROM dbo.PriceChannels WHERE PriceChannelId=@Channel)
              INSERT dbo.PriceChannels(PriceChannelId,TenantId,Code,Name,IsActive,CreatedAt,ScopeKind,IndependentBusinessId)
              VALUES(@Channel,@Tenant,N'POS',N'POS',1,SYSDATETIMEOFFSET(),'Independent',@Business);
            IF NOT EXISTS (SELECT 1 FROM dbo.PriceChannels WHERE PriceChannelId=@Second)
              INSERT dbo.PriceChannels(PriceChannelId,TenantId,Code,Name,IsActive,CreatedAt,ScopeKind,IndependentBusinessId)
              VALUES(@Second,@Tenant,N'WHOLESALE',N'Wholesale',1,SYSDATETIMEOFFSET(),'Independent',@Business);
            """;
        await ExecuteAsync(
            sql,
            new SqlParameter("@Tax", tax),
            new SqlParameter("@Channel", channel),
            new SqlParameter("@Second", second),
            new SqlParameter("@Tenant", fixture.TenantId),
            new SqlParameter("@Business", fixture.BusinessId));
        return (tax, channel, second);
    }

    private async Task<PosSynchronizationInvalidation> ReadCatalogSynchronizationMessageAsync(
        long afterCursor)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var message = await fixture.ReadSynchronizationMessageAsync();
            if (message.Stream == "Catalog" && message.BusinessId == fixture.BusinessId &&
                message.AvailableThroughCursor > afterCursor)
                return message;
        }
        throw new InvalidOperationException("No newer catalog synchronization signal was published.");
    }

    private async Task<CatalogDeltaPage> ReadCatalogPageAsync(
        HttpClient client,
        long cursor,
        int pageSize)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/pos/v1/catalog/changes?businessId={fixture.BusinessId:D}&warehouseId={fixture.WarehouseId:D}&cursor={cursor}&pageSize={pageSize}");
        request.Headers.Add("X-Auraly-Device-Id", fixture.DeviceId.ToString("D"));
        request.Headers.Add("X-Auraly-Device-Secret", ServerSliceFixture.DeviceSecret);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CatalogDeltaPage>())!;
    }

    private SaveProductRequest ProductRequest(
        Guid taxProfileId,
        IReadOnlyCollection<ProductPriceInput> prices,
        IReadOnlyCollection<ProductBarcodeInput> barcodes) =>
        new(
            fixture.BusinessId,
            $"P-{Guid.NewGuid():N}",
            "REF-COFFEE",
            "Coffee 500 g",
            "Ground coffee",
            "EA",
            taxProfileId,
            true,
            false,
            barcodes,
            [new ProductIdentifierInput("Alternate", $"ALT-{Guid.NewGuid():N}")],
            prices.Select(price => price with { CostBasisAmount = price.CostBasisAmount ?? 8_000m,
                TargetMarginPercent = price.TargetMarginPercent ?? 20m,
                InputMode = price.TargetMarginPercent is null ? "SalePrice" : price.InputMode }).ToArray(),
            [new SupplierCostInput(fixture.SupplierId, "900999001", "Proveedor E2E", null, 8_000m)],
            null,
            taxProfileId);

    private async Task ExecuteAsync(string sql, params SqlParameter[] parameters)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarAsync<T>(string sql, params SqlParameter[] parameters)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        var value = (await command.ExecuteScalarAsync())!;
        return value is T typed ? typed : (T)Convert.ChangeType(value, typeof(T));
    }

    private static async Task<long> LocalScalarAsync(string path, string sql)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
