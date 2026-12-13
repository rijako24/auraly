using System.Net;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.Contracts.Catalog;
using Auraly.Platform.Domain.Enums;
using Auraly.Pos.Edge.Infrastructure;

namespace Auraly.Foundation.Tests;

public sealed class PosCaptureServiceTests
{
    [Fact]
    public async Task Ingredient_stays_in_local_catalog_but_search_and_scanner_ignore_it_until_reclassified()
    {
        var path = Path.Combine(Path.GetTempPath(), $"auraly-ingredient-{Guid.NewGuid():N}.db");
        var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false
        }.ToString();
        try
        {
            var catalog = new PosCatalogStore(connectionString);
            await catalog.InitializeAsync();
            await using (var legacy = new Microsoft.Data.Sqlite.SqliteConnection(connectionString))
            {
                await legacy.OpenAsync();
                await using var downgrade = legacy.CreateCommand();
                downgrade.CommandText = """
                    ALTER TABLE PosCatalogProducts DROP COLUMN IsIngredient;
                    ALTER TABLE PosCatalogStagingProducts DROP COLUMN IsIngredient;
                    """;
                await downgrade.ExecuteNonQueryAsync();
            }
            await catalog.InitializeAsync();
            var item = new PosCatalogItem(
                Guid.NewGuid(), "ING-1", null, "Tomate", "KG", "01", 0m,
                100m, "COP", true, false, true, null, ["770987"], [],
                IsIngredient: true);
            var sessionId = Guid.NewGuid();
            await catalog.BeginBootstrapAsync(new CatalogSyncSessionResponse(
                sessionId, 0, 1, DateTimeOffset.UtcNow.AddHours(1)));
            await catalog.ApplyBootstrapPageAsync(new CatalogBootstrapPage(
                sessionId, 0, null, false, CatalogBootstrapIntegrity.Compute([item]), [item]));
            await catalog.PromoteBootstrapAsync();

            Assert.Empty(await catalog.SearchAsync("Tomate"));
            Assert.Null(await catalog.CaptureAsync("770987"));
            Assert.Null(await catalog.GetByProductIdAsync(item.ProductId));

            await catalog.ApplyChangesAsync(new CatalogDeltaPage(0, 1, false,
                [new CatalogDelta(1, "Upsert", item with { IsIngredient = false })]));
            Assert.Single(await catalog.SearchAsync("Tomate"));
            Assert.NotNull(await catalog.CaptureAsync("770987"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task Scanner_uses_local_catalog_customer_price_and_persists_the_line()
    {
        await WithServiceAsync(async (service, drafts, scope, productId, customerId, availability) =>
        {
            availability.Response = new(
                productId, scope.WarehouseId.Value, 1m, 10m, true, true, "Available");

            var result = await service.CaptureAsync(
                "770123",
                scope,
                customerId,
                warehouseAllowsNegativeStock: false,
                Guid.NewGuid());

            Assert.True(result.Added);
            Assert.Equal(80m, result.Draft!.Lines.Single().UnitPrice);
            Assert.Equal("PriceChannel", result.Draft.Lines.Single().PriceSource);
            Assert.Single(availability.Requests);
            Assert.Equal(1m, availability.Requests[0].Quantity);
            Assert.Equal(
                result.Draft.DraftId,
                (await drafts.GetOrCreateActiveAsync(scope)).DraftId);
        });
    }

    [Fact]
    public async Task Quantity_change_revalidates_total_and_keeps_previous_value_when_unavailable()
    {
        await WithServiceAsync(async (service, _, scope, productId, customerId, availability) =>
        {
            availability.Response = new(
                productId, scope.WarehouseId.Value, 1m, 10m, true, true, "Available");
            var captured = await service.CaptureAsync(
                "770123", scope, customerId, false, Guid.NewGuid());
            var line = captured.Draft!.Lines.Single();
            availability.Response = new(
                productId, scope.WarehouseId.Value, 5m, 2m, true, false, "Insufficient");

            var changed = await service.ChangeQuantityAsync(
                captured.Draft.DraftId,
                line.LineId,
                5m,
                false,
                Guid.NewGuid());

            Assert.Equal(PosCaptureStatus.InsufficientInventory, changed.Status);
            Assert.Equal(1m, changed.Draft!.Lines.Single().Quantity);
            Assert.Equal(5m, availability.Requests[^1].Quantity);
        });
    }

    [Fact]
    public async Task Recovered_draft_reports_the_lines_that_no_longer_have_inventory()
    {
        await WithServiceAsync(async (service, _, scope, productId, customerId, availability) =>
        {
            availability.Response = new(
                productId, scope.WarehouseId.Value, 1m, 10m, true, true, "Available");
            var captured = await service.CaptureAsync(
                "770123", scope, customerId, false, Guid.NewGuid());
            availability.Response = new(
                productId, scope.WarehouseId.Value, 1m, 0m, true, false, "Insufficient");

            var validation = await service.ValidateDraftInventoryAsync(
                captured.Draft!.DraftId, false, Guid.NewGuid());

            Assert.True(validation.WasValidated);
            Assert.False(validation.IsValid);
            var issue = Assert.Single(validation.Issues);
            Assert.Equal(captured.Draft.Lines.Single().LineId, issue.LineId);
            Assert.Equal(1m, issue.RequestedQuantity);
            Assert.Equal(0m, issue.AvailableQuantity);
            Assert.Single(availability.BatchRequests);
            Assert.Single(availability.BatchRequests[0].Items);
        });
    }

    [Fact]
    public async Task Recovered_draft_checks_multiple_products_in_one_server_request()
    {
        var secondProductId = Guid.NewGuid();
        await WithServiceAsync(async (service, _, scope, firstProductId, customerId, availability) =>
        {
            var first = await service.CaptureAsync(
                "770123", scope, customerId, false, Guid.NewGuid());
            await service.CaptureAsync("770124", scope, customerId, false, Guid.NewGuid());
            availability.BatchAvailable[firstProductId] = 0m;
            availability.BatchAvailable[secondProductId] = 0m;

            var validation = await service.ValidateDraftInventoryAsync(
                first.Draft!.DraftId, false, Guid.NewGuid());

            Assert.False(validation.IsValid);
            Assert.Equal(2, validation.Issues.Count);
            var request = Assert.Single(availability.BatchRequests);
            Assert.Equal(2, request.Items.Count);
            Assert.Equal([firstProductId, secondProductId], request.Items.Select(item => item.ProductId));
        }, additionalItemsFactory: _ =>
        [
            new PosCatalogItem(
                secondProductId, "P-2", "REF-2", "Second product", "EA", "VAT19", 19m,
                100m, "COP", IsActive: true, IsWeighable: false,
                AllowsFractionalSale: false, Scale: null, Barcodes: ["770124"],
                Identifiers: [], UnitCost: 0m, ManagesStock: true)
        ]);
    }

    [Fact]
    public async Task Recovered_draft_remains_sellable_when_inventory_cannot_be_revalidated_offline()
    {
        await WithServiceAsync(async (service, _, scope, productId, customerId, availability) =>
        {
            availability.Response = new(
                productId, scope.WarehouseId.Value, 1m, 10m, true, true, "Available");
            var captured = await service.CaptureAsync(
                "770123", scope, customerId, false, Guid.NewGuid());
            availability.Failure = new HttpRequestException("offline");

            var validation = await service.ValidateDraftInventoryAsync(
                captured.Draft!.DraftId, false, Guid.NewGuid());

            Assert.False(validation.WasValidated);
            Assert.True(validation.IsValid);
            Assert.Empty(validation.Issues);
        });
    }

    [Fact]
    public async Task Blocking_warehouse_does_not_add_a_product_with_zero_inventory()
    {
        await WithServiceAsync(async (service, _, scope, productId, customerId, availability) =>
        {
            availability.Response = new(
                productId, scope.WarehouseId.Value, 1m, 0m, true, false, "Insufficient");

            var result = await service.CaptureAsync(
                "770123", scope, customerId, false, Guid.NewGuid());

            Assert.Equal(PosCaptureStatus.InsufficientInventory, result.Status);
            Assert.Equal(0m, result.Availability!.AvailableQuantity);
            Assert.Empty(result.Draft!.Lines);
        });
    }

    [Fact]
    public async Task Blocking_warehouse_adds_a_line_when_network_is_unavailable()
    {
        await WithServiceAsync(async (service, _, scope, _, customerId, availability) =>
        {
            availability.Failure = new HttpRequestException("offline");
            var result = await service.CaptureAsync(
                "770123", scope, customerId, false, Guid.NewGuid());

            Assert.Equal(PosCaptureStatus.Added, result.Status);
            Assert.Single(result.Draft!.Lines);
        });
    }

    [Fact]
    public async Task Quantity_change_remains_available_when_network_is_lost_after_capture()
    {
        await WithServiceAsync(async (service, _, scope, productId, customerId, availability) =>
        {
            availability.Response = new(
                productId, scope.WarehouseId.Value, 1m, 10m, true, true, "Available");
            var captured = await service.CaptureAsync(
                "770123", scope, customerId, false, Guid.NewGuid());
            var line = Assert.Single(captured.Draft!.Lines);
            availability.Failure = new HttpRequestException("offline");

            var changed = await service.ChangeQuantityAsync(
                captured.Draft.DraftId, line.LineId, 7m, false, Guid.NewGuid());

            Assert.True(changed.Added);
            Assert.Equal(7m, Assert.Single(changed.Draft!.Lines).Quantity);
        });
    }

    [Fact]
    public async Task Server_rejection_does_not_bypass_checkout_inventory_validation()
    {
        await WithServiceAsync(async (service, _, scope, _, customerId, availability) =>
        {
            var captured = await service.CaptureAsync(
                "770123", scope, customerId, false, Guid.NewGuid());
            availability.Failure = new HttpRequestException(
                "Forbidden", null, HttpStatusCode.Forbidden);

            await Assert.ThrowsAsync<HttpRequestException>(() =>
                service.ValidateDraftInventoryAsync(
                    captured.Draft!.DraftId, false, Guid.NewGuid()));
        });
    }

    [Fact]
    public async Task Server_rejection_does_not_bypass_capture_inventory_validation()
    {
        await WithServiceAsync(async (service, _, scope, _, customerId, availability) =>
        {
            availability.Failure = new HttpRequestException(
                "Forbidden", null, HttpStatusCode.Forbidden);

            await Assert.ThrowsAsync<HttpRequestException>(() =>
                service.CaptureAsync(
                    "770123", scope, customerId, false, Guid.NewGuid()));
        });
    }

    [Fact]
    public async Task Explicit_capture_quantity_is_priced_validated_and_persisted_once()
    {
        await WithServiceAsync(async (service, _, scope, productId, customerId, availability) =>
        {
            availability.Response = new(
                productId, scope.WarehouseId.Value, 3m, 10m, true, true, "Available");

            var result = await service.CaptureAsync(
                "770123",
                scope,
                customerId,
                warehouseAllowsNegativeStock: false,
                Guid.NewGuid(),
                requestedQuantity: 3m);

            Assert.True(result.Added);
            Assert.Equal(3m, Assert.Single(result.Draft!.Lines).Quantity);
            Assert.Equal(3m, result.CapturedProduct!.Quantity);
            Assert.Single(availability.Requests);
            Assert.Equal(3m, availability.Requests[0].Quantity);
        });
    }

    [Fact]
    public async Task Explicit_capture_quantity_selects_the_customer_volume_tier_in_the_same_command()
    {
        await WithServiceAsync(async (service, _, scope, productId, customerId, availability) =>
        {
            availability.Response = new(
                productId, scope.WarehouseId.Value, 3m, 10m, true, true, "Available");

            var result = await service.CaptureAsync(
                "770123", scope, customerId, false, Guid.NewGuid(),
                requestedQuantity: 3m);

            var line = Assert.Single(result.Draft!.Lines);
            Assert.Equal(3m, line.Quantity);
            Assert.Equal(70m, line.UnitPrice);
            Assert.Equal("PriceChannel", line.PriceSource);
            Assert.Equal(210m, result.Draft.PayableAmount, 2);
        }, priceTiersFactory: (productId, channelId) =>
        [
            new(channelId, productId, 1m, 80m, "COP"),
            new(channelId, productId, 3m, 70m, "COP")
        ]);
    }

    [Fact]
    public async Task Explicit_capture_quantity_activates_a_cart_promotion_without_a_customer()
    {
        await WithServiceAsync(async (service, _, scope, productId, _, availability) =>
        {
            availability.Response = new(
                productId, scope.WarehouseId.Value, 3m, 10m, true, true, "Available");

            var result = await service.CaptureAsync(
                "770123", scope, null, false, Guid.NewGuid(),
                requestedQuantity: 3m);

            var line = Assert.Single(result.Draft!.Lines);
            Assert.Equal(3m, line.Quantity);
            Assert.Equal("Promotion", line.PriceSource);
            Assert.Equal(200m, result.Draft.PayableAmount, 2);
        }, promotionsFactory: productId =>
        [
            new PosPromotion(
                Guid.NewGuid(), "Buy 2 get 1", 100, false, null, null, null,
                DateTimeOffset.UnixEpoch,
                [new((int)PromotionItemType.Product, productId, null, 3m, null)],
                [new((int)PromotionBenefitType.FreeItem, (int)PromotionItemType.Product,
                    productId, null, null, null, null, 1m)])
        ], assignCustomer: false);
    }

    [Fact]
    public async Task Anonymous_capture_without_channel_or_promotion_uses_the_public_price()
    {
        await WithServiceAsync(async (service, _, scope, productId, _, availability) =>
        {
            availability.Response = new(
                productId, scope.WarehouseId.Value, 1m, 10m, true, true, "Available");

            var result = await service.CaptureAsync(
                "770123", scope, null, false, Guid.NewGuid());

            var line = Assert.Single(result.Draft!.Lines);
            Assert.Equal(100m, line.UnitPrice);
            Assert.Equal("Base", line.PriceSource);
        }, assignCustomer: false);
    }

    [Fact]
    public async Task Generic_product_starts_unpriced_manual_and_does_not_infer_from_inventory()
    {
        await WithServiceAsync(async (service, _, scope, _, _, availability) =>
        {
            var result = await service.CaptureAsync(
                "770123", scope, null, false, Guid.NewGuid());

            var line = Assert.Single(result.Draft!.Lines);
            Assert.True(line.AllowsDocumentCostOverride);
            Assert.True(line.IsPriceOverridden);
            Assert.Equal("Manual", line.PriceSource);
            Assert.Equal(0m, line.PublicUnitPrice);
            Assert.Equal(0m, line.DocumentUnitCost);
            Assert.Empty(availability.Requests);
        }, managesStock: false, isGenericProduct: true, assignCustomer: false);

        await WithServiceAsync(async (service, _, scope, _, _, _) =>
        {
            var result = await service.CaptureAsync(
                "770123", scope, null, false, Guid.NewGuid());
            Assert.False(Assert.Single(result.Draft!.Lines).AllowsDocumentCostOverride);
        }, managesStock: false, isGenericProduct: false, assignCustomer: false);
    }

    [Fact]
    public async Task Line_discount_keeps_automatic_price_source_when_more_products_are_added()
    {
        await WithServiceAsync(async (service, drafts, scope, productId, customerId, availability) =>
        {
            availability.Response = new(
                productId, scope.WarehouseId.Value, 1m, 10m, true, true, "Available");
            var captured = await service.CaptureAsync(
                "770123", scope, customerId, false, Guid.NewGuid());
            var original = Assert.Single(captured.Draft!.Lines);
            var edited = await drafts.UpdateLinesAsync(
                captured.Draft.DraftId,
                [new(original.LineId, original.Description, original.UnitPrice, 5m, original.DocumentUnitCost)]);

            availability.Response = new(
                productId, scope.WarehouseId.Value, 2m, 10m, true, true, "Available");
            var addedAgain = await service.CaptureAsync(
                "770123", scope, customerId, false, Guid.NewGuid());

            Assert.Equal(2, addedAgain.Draft!.Lines.Count);
            Assert.Equal(2, availability.Requests.Count);
            Assert.Equal([1m, 2m], availability.Requests.Select(request => request.Quantity));
            var editedLine = addedAgain.Draft.Lines.Single(line => line.LineId == original.LineId);
            var automatic = addedAgain.Draft.Lines.Single(line => line.LineId != original.LineId);
            Assert.Equal(original.UnitPrice, editedLine.UnitPrice);
            Assert.Equal(5m, editedLine.Discount);
            Assert.Equal("PriceChannel", editedLine.PriceSource);
            Assert.False(editedLine.IsPriceOverridden);
            Assert.Equal(80m, automatic.UnitPrice);

            availability.Response = new(
                productId, scope.WarehouseId.Value, 4m, 10m, true, true, "Available");
            var changed = await service.ChangeQuantityAsync(
                edited.DraftId, automatic.LineId, 3m, false, Guid.NewGuid());
            Assert.Equal(original.UnitPrice, changed.Draft!.Lines.Single(line => line.LineId == original.LineId).UnitPrice);
            Assert.Equal(5m, changed.Draft.Lines.Single(line => line.LineId == original.LineId).Discount);

            var recovered = await drafts.GetOrCreateActiveAsync(scope);
            Assert.Equal(original.UnitPrice, recovered.Lines.Single(line => line.LineId == original.LineId).UnitPrice);
            Assert.Equal(5m, recovered.Lines.Single(line => line.LineId == original.LineId).Discount);
            Assert.Equal("PriceChannel", recovered.Lines.Single(line => line.LineId == original.LineId).PriceSource);
            Assert.False(recovered.Lines.Single(line => line.LineId == original.LineId).IsPriceOverridden);
        });
    }

    [Fact]
    public async Task Linked_inventory_family_is_validated_once_in_the_selected_product_unit()
    {
        Guid childId = Guid.Empty;
        await WithServiceAsync(async (service, _, scope, productId, customerId, availability) =>
        {
            availability.Response = null;

            var root = await service.CaptureAsync(
                "770123", scope, customerId, false, Guid.NewGuid());
            var child = await service.CaptureAsync(
                "770124", scope, customerId, false, Guid.NewGuid());

            Assert.True(root.Added);
            Assert.True(child.Added);
            Assert.Equal(2, availability.Requests.Count);
            Assert.Equal(productId, availability.Requests[0].ProductId);
            Assert.Equal(1m, availability.Requests[0].Quantity);
            Assert.Equal(childId, availability.Requests[1].ProductId);
            // One root unit already captured plus one child that represents half
            // a root equals three units expressed in the selected child unit.
            Assert.Equal(3m, availability.Requests[1].Quantity);
        }, additionalItemsFactory: productId =>
        {
            childId = Guid.NewGuid();
            return
            [
                new PosCatalogItem(
                    childId, "P-2", "REF-2", "Child", "EA", "VAT19", 19m,
                    60m, "COP", IsActive: true, IsWeighable: false,
                    AllowsFractionalSale: false, Scale: null, Barcodes: ["770124"],
                    Identifiers: [], UnitCost: 0m, ManagesStock: false,
                    InventoryProductId: productId, InventoryFactor: 0.5m)
            ];
        });
    }

    [Fact]
    public async Task Linked_inventory_shortage_reports_only_the_quantity_still_available_for_the_selected_child()
    {
        Guid childId = Guid.Empty;
        await WithServiceAsync(async (service, _, scope, productId, customerId, availability) =>
        {
            availability.Response = new(
                productId, scope.WarehouseId.Value, 1m, 10m, true, true, "Available");
            Assert.True((await service.CaptureAsync(
                "770123", scope, customerId, false, Guid.NewGuid())).Added);

            availability.Response = new(
                childId, scope.WarehouseId.Value, 3m, 2.5m, true, false, "Insufficient");
            var child = await service.CaptureAsync(
                "770124", scope, customerId, false, Guid.NewGuid());

            Assert.Equal(PosCaptureStatus.InsufficientInventory, child.Status);
            Assert.Equal(3m, availability.Requests[^1].Quantity);
            Assert.Equal(0m, child.MaximumQuantity);
        }, additionalItemsFactory: productId =>
        {
            childId = Guid.NewGuid();
            return
            [
                new PosCatalogItem(
                    childId, "P-2", "REF-2", "Child", "EA", "VAT19", 19m,
                    60m, "COP", IsActive: true, IsWeighable: false,
                    AllowsFractionalSale: false, Scale: null, Barcodes: ["770124"],
                    Identifiers: [], UnitCost: 0m, ManagesStock: false,
                    InventoryProductId: productId, InventoryFactor: 0.5m)
            ];
        });
    }

    [Fact]
    public async Task Third_captured_unit_activates_buy_two_get_one_and_reprices_the_open_draft()
    {
        await WithServiceAsync(async (service, _, scope, productId, customerId, availability) =>
        {
            for (var quantity = 1; quantity <= 3; quantity++)
            {
                availability.Response = new(
                    productId, scope.WarehouseId.Value, quantity, 10m, true, true, "Available");
                var result = await service.CaptureAsync(
                    "770123", scope, customerId, false, Guid.NewGuid());
                Assert.Equal(quantity, result.Draft!.Lines.Count);
                Assert.Equal(quantity < 3 ? quantity * 80m : 200m, result.Draft.PayableAmount, 2);
            }
        }, promotionsFactory: productId =>
        [
            new PosPromotion(
                Guid.NewGuid(), "Buy 2 get 1", 100, false, null, null, null,
                DateTimeOffset.UnixEpoch,
                [new((int)PromotionItemType.Product, productId, null, 3m, null)],
                [new((int)PromotionBenefitType.FreeItem, (int)PromotionItemType.Product,
                    productId, null, null, null, null, 1m)])
        ]);
    }

    [Fact]
    public async Task Warehouse_that_allows_negatives_never_queries_inventory()
    {
        await WithServiceAsync(async (service, _, scope, _, customerId, availability) =>
        {
            var result = await service.CaptureAsync(
                "770123", scope, customerId, true, Guid.NewGuid());

            Assert.True(result.Added);
            Assert.Empty(availability.Requests);
            var validation = await service.ValidateDraftInventoryAsync(
                result.Draft!.DraftId, true, Guid.NewGuid());
            Assert.True(validation.IsValid);
            Assert.Empty(availability.BatchRequests);
        });
    }

    [Fact]
    public async Task Product_that_does_not_manage_stock_never_queries_or_blocks_inventory()
    {
        await WithServiceAsync(async (service, _, scope, _, customerId, availability) =>
        {
            availability.Failure = new HttpRequestException("Inventory must not be queried.");
            var captured = await service.CaptureAsync(
                "770123", scope, customerId, false, Guid.NewGuid());
            var line = Assert.Single(captured.Draft!.Lines);

            var changed = await service.ChangeQuantityAsync(
                captured.Draft.DraftId, line.LineId, 999_999m, false, Guid.NewGuid());
            var validation = await service.ValidateDraftInventoryAsync(
                captured.Draft.DraftId, false, Guid.NewGuid());

            Assert.True(captured.Added);
            Assert.True(changed.Added);
            Assert.Equal(999_999m, Assert.Single(changed.Draft!.Lines).Quantity);
            Assert.True(validation.WasValidated);
            Assert.True(validation.IsValid);
            Assert.Empty(validation.Issues);
            Assert.Empty(availability.Requests);
        }, managesStock: false);
    }

    [Fact]
    public async Task Channel_replaces_manual_prices_and_removal_restores_customer_or_public_price()
    {
        PosCatalogStore? testCatalog = null;
        await WithServiceAsync(async (_, drafts, scope, productId, _, _) =>
        {
            var catalog = testCatalog!;
            var pricing = new PosDraftPricingService(catalog, drafts);
            var channel = Assert.Single(await catalog.SearchPriceChannelsAsync("Tier",0,20,default));
            var active = await drafts.GetOrCreateActiveAsync(scope);
            var added = await drafts.AddOrIncrementLineAsync(scope, new PosDraftLineInput(
                new ProductId(productId),"P-1","Product","EA","VAT19",19m,1m,100m,123m,"COP","Manual",
                AllowsDocumentCostOverride:true));
            var saved = await drafts.SetObservationAsync(scope, active.DraftId, "Entrega en la entrada");
            Assert.Equal("Entrega en la entrada",saved.Observation);
            Assert.True(Assert.Single(added.Lines).IsPriceOverridden);
            var changed = await pricing.SelectPriceChannelAsync(scope,active.DraftId,channel.PriceChannelId);
            Assert.Equal(80m,Assert.Single(changed.Lines).UnitPrice);
            Assert.False(changed.Lines[0].IsPriceOverridden);
            Assert.Equal(channel.PriceChannelId,await drafts.ActivePriceChannelAsync(scope,default));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                pricing.SelectPriceChannelAsync(scope,active.DraftId,Guid.NewGuid()));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                pricing.SelectPriceChannelAsync(scope with { UserId=new UserId(Guid.NewGuid()) },active.DraftId,null));
            var restored = await pricing.SelectPriceChannelAsync(scope,active.DraftId,null);
            Assert.Equal(80m,Assert.Single(restored.Lines).UnitPrice);
            Assert.Null(restored.SelectedPriceChannelId);
            await pricing.RepriceAsync(active.DraftId,null,null);
            await pricing.SelectPriceChannelAsync(scope,active.DraftId,channel.PriceChannelId);
            var regular = await pricing.SelectPriceChannelAsync(scope,active.DraftId,null);
            Assert.Equal(100m,Assert.Single(regular.Lines).UnitPrice);
            Assert.Equal(saved.Observation,regular.Observation);
        }, onCatalog:catalog=>testCatalog=catalog);
    }

    private static async Task WithServiceAsync(
        Func<PosCaptureService, PosDraftStore, PosDraftScope, Guid, Guid, RecordingAvailabilityClient, Task> test,
        bool managesStock = true,
        Func<Guid, IReadOnlyCollection<PosPromotion>>? promotionsFactory = null,
        Func<Guid, IReadOnlyCollection<PosCatalogItem>>? additionalItemsFactory = null,
        Func<Guid, Guid, IReadOnlyCollection<PosPriceChannelTier>>? priceTiersFactory = null,
        bool isGenericProduct = false,
        bool assignCustomer = true, Action<PosCatalogStore>? onCatalog = null)
    {
        var path = Path.Combine(Path.GetTempPath(), $"auraly-capture-{Guid.NewGuid():N}.db");
        var connectionString = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false,
        }.ToString();
        try
        {
            var catalog = new PosCatalogStore(connectionString);
            await catalog.InitializeAsync();
            var productId = Guid.NewGuid();
            var item = new PosCatalogItem(
                productId, "P-1", "REF-1", "Product", "EA", "VAT19", 19m,
                100m, "COP", IsActive: true, IsWeighable: false,
                AllowsFractionalSale: false, Scale: null, Barcodes: ["770123"],
                Identifiers: [], UnitCost: 0m, ManagesStock: managesStock,
                IsGenericProduct: isGenericProduct);
            var sessionId = Guid.NewGuid();
            var items = new[] { item }
                .Concat(additionalItemsFactory?.Invoke(productId) ?? [])
                .ToArray();
            var hash = CatalogBootstrapIntegrity.Compute(items);
            await catalog.BeginBootstrapAsync(
                new CatalogSyncSessionResponse(sessionId, 0, items.Length, DateTimeOffset.UtcNow.AddHours(1)));
            await catalog.ApplyBootstrapPageAsync(
                new CatalogBootstrapPage(sessionId, 0, null, false, hash, items));
            await catalog.PromoteBootstrapAsync();
            var customerId = Guid.NewGuid();
            var priceChannelId = Guid.NewGuid();
            await catalog.ApplyPricingSnapshotAsync(new PosPricingSnapshot(
                [new(priceChannelId,"TIER","Tiered", "TieredProductPrice",null)],
                priceTiersFactory?.Invoke(productId, priceChannelId)
                    ?? [new(priceChannelId, productId, 1m, 80m, "COP")],
                [],
                [new(customerId, "1", "Customer", priceChannelId, true)],
                Promotions: promotionsFactory?.Invoke(productId)));

            var drafts = new PosDraftStore(
                connectionString,
                new TestIdGenerator(),
                TimeProvider.System);
            await drafts.InitializeAsync();
            var availability = new RecordingAvailabilityClient();
            var pricing = new PosDraftPricingService(catalog, drafts);
            var service = new PosCaptureService(catalog, drafts, pricing, availability);
            var scope = new PosDraftScope(
                new BusinessId(Guid.NewGuid()),
                new WarehouseId(Guid.NewGuid()),
                new DeviceId(Guid.NewGuid()),
                new WorkSessionId(Guid.NewGuid()),
                new UserId(Guid.NewGuid()));
            var active = await drafts.GetOrCreateActiveAsync(scope);
            if (assignCustomer)
                await drafts.AssignPartiesAsync(
                    active.DraftId, customerId, null, Guid.NewGuid());
            onCatalog?.Invoke(catalog);
            await test(service, drafts, scope, productId, customerId, availability);
        }
        finally
        {
            for (var attempt = 0; attempt < 10 && File.Exists(path); attempt++)
            {
                try
                {
                    File.Delete(path);
                }
                catch (IOException) when (attempt < 9)
                {
                    await Task.Delay(50);
                }
            }
        }
    }

    private sealed class RecordingAvailabilityClient : IPosInventoryAvailabilityClient
    {
        public List<InventoryAvailabilityRequest> Requests { get; } = [];
        public List<InventoryAvailabilityBatchRequest> BatchRequests { get; } = [];
        public Dictionary<Guid, decimal> BatchAvailable { get; } = [];
        public InventoryAvailabilityResponse? Response { get; set; }
        public Exception? Failure { get; set; }

        public Task<IReadOnlyList<InventoryAvailabilityResponse>> CheckAvailabilityBatchAsync(
            InventoryAvailabilityBatchRequest request,
            CancellationToken cancellationToken = default)
        {
            BatchRequests.Add(request);
            if (Failure is not null)
                return Task.FromException<IReadOnlyList<InventoryAvailabilityResponse>>(Failure);
            return Task.FromResult<IReadOnlyList<InventoryAvailabilityResponse>>(
                request.Items.Select(item =>
                {
                    var available = BatchAvailable.TryGetValue(item.ProductId, out var configured)
                        ? configured : Response?.AvailableQuantity ?? item.Quantity;
                    return new InventoryAvailabilityResponse(
                        item.ProductId, request.WarehouseId, item.Quantity, available,
                        true, available >= item.Quantity,
                        available >= item.Quantity ? "Available" : "Insufficient");
                }).ToArray());
        }

        public Task<InventoryAvailabilityResponse> CheckAvailabilityAsync(
            InventoryAvailabilityRequest request,
            CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            if (Failure is not null) return Task.FromException<InventoryAvailabilityResponse>(Failure);
            return Task.FromResult(Response ??
                new InventoryAvailabilityResponse(
                    request.ProductId,
                    request.WarehouseId,
                    request.Quantity,
                    request.Quantity,
                    true,
                    true,
                    "Available"));
        }
    }

    private sealed class TestIdGenerator : IAuralyIdGenerator
    {
        public Guid NewId() => Guid.NewGuid();
    }
}
