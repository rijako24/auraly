using System.Net;
using System.Net.Http.Json;
using Auraly.Contracts.Pricing;
using Auraly.Application.Pricing;
using Auraly.BuildingBlocks.Application.Synchronization;
using Auraly.Contracts.Purchasing;
using Auraly.Infrastructure.Persistence;
using Auraly.Pos.Edge.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed class PricingVerticalSliceTests(ServerSliceFixture fixture)
{
    [Theory]
    [InlineData("WeightedAverageCost", "LatestReceiptCost")]
    [InlineData("LatestReceiptCost", "WeightedAverageCost")]
    public async Task Receipt_proposal_lists_the_basis_used_to_prepare_its_cost(string basis, string newBasis)
    {
        var productId = Guid.NewGuid();
        await SeedProductAsync(productId, $"BASIS-{productId:N}"[..26], 20_000m, 20m);
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        using var read = new SqlCommand(
            "SELECT InventoryCostBasis FROM dbo.Tenants WHERE TenantId=@TenantId", connection);
        read.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        var originalBasis = (string)(await read.ExecuteScalarAsync())!;
        using var change = new SqlCommand(
            "UPDATE dbo.Tenants SET InventoryCostBasis=@Basis WHERE TenantId=@TenantId", connection);
        change.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        var costBasis = change.Parameters.AddWithValue("@Basis", basis);

        try
        {
            await change.ExecuteNonQueryAsync();
            var receiptId = await ConfirmReceiptAsync(productId, 9_300.25m);
            var processing = await ScalarAsync<string>("""
                SELECT CONCAT(Status, COALESCE(N': '+LastError, N''))
                FROM dbo.DocumentProcessingJobs
                WHERE DocumentId=@Product AND DocumentType=N'GoodsReceipt'
                """, receiptId);
            Assert.Equal("Completed", processing);
            costBasis.Value = newBasis;
            await change.ExecuteNonQueryAsync();

            using var pricing = fixture.CreateAdminClient(PricingPermissionCodes.Read,
                PricingPermissionCodes.ReadCostBasis, PricingPermissionCodes.ReviewProposals);
            var query = $"/api/commerce/v1/pricing/proposals?sourceDocumentId={receiptId:D}&pageSize=1";
            var first = (await pricing.GetFromJsonAsync<PriceRevisionPage>($"{query}&page=1"))!;
            var candidate = Assert.Single(first.Items);
            Assert.Equal(1, first.TotalCount);
            Assert.Equal(basis, candidate.CostBasisType);
            Assert.Equal(9_300.25m, candidate.ObservedUnitCost);
            Assert.Equal(9_300.25m, candidate.LatestUnitCost);
            Assert.Equal(9_300.25m, candidate.LatestLandedUnitCost);

            using var review = await pricing.PutAsJsonAsync(
                $"/api/commerce/v1/pricing/proposals/{candidate.ProposalId:D}",
                new ReviewPriceProposalRequest(PriceInputModes.Margin, 25m, null, 1m,
                    PricingRoundingModes.Nearest, candidate.ConcurrencyToken));
            review.EnsureSuccessStatusCode();
            var reviewed = (await pricing.GetFromJsonAsync<PriceRevisionPage>($"{query}&page=1"))!;
            Assert.Equal(basis, Assert.Single(reviewed.Items).CostBasisType);
            var next = (await pricing.GetFromJsonAsync<PriceRevisionPage>($"{query}&page=2"))!;
            Assert.Equal(1, next.TotalCount);
            Assert.Empty(next.Items);
        }
        finally
        {
            costBasis.Value = originalBasis;
            await change.ExecuteNonQueryAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VAT_changed_between_calculation_and_save_rolls_back_the_preparation(bool review)
    {
        var product = Guid.NewGuid();
        await SeedProductAsync(product, $"SAVE-RACE-{product:N}", 9000m);
        using var client = fixture.CreateAdminClient(PricingPermissionCodes.PreparePrices, PricingPermissionCodes.ReadCostBasis);
        using var prepared = await client.PutAsJsonAsync($"/api/commerce/v1/pricing/products/{product}/prepared-price",
            new PublishProductPriceRequest(PriceInputModes.Margin, 20m, null, 1m, PricingRoundingModes.Nearest, 8000m));
        Assert.True(prepared.IsSuccessStatusCode, await prepared.Content.ReadAsStringAsync());
        var original = (await prepared.Content.ReadFromJsonAsync<PreparedProductPrice>())!;
        using var scope = fixture.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IPricingStore>();
        var user = new PricingUserIdentity(fixture.UserId, fixture.TenantId, fixture.BusinessId, new HashSet<string>());
        var source = (await store.GetProposalAsync(user, original.ProductPriceId, default))!;
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var change = new SqlCommand("UPDATE tax SET Rate=19 FROM dbo.TaxProfiles tax JOIN dbo.Products p ON p.TaxProfileId=tax.TaxProfileId WHERE p.ProductId=@Product;", connection);
            change.Parameters.AddWithValue("@Product", product); await change.ExecuteNonQueryAsync();
        }
        if (review)
            await Assert.ThrowsAsync<PricingConflictException>(() => store.ReviewAsync(user, source.ProposalId,
                new(8000m, "Margin", 20m, 10000m, 10000m, 20m, 1m, "Nearest"),
                source.SalesTaxRate, source.RowVersion, default));
        else
            await Assert.ThrowsAsync<PricingConflictException>(() => store.SavePreparedProductAsync(user,
                new(product, 8000m, "Manual", "Margin", 20m, 10000m, 20m, 1m, "Nearest", source.SalesTaxRate),
                DateTimeOffset.UtcNow, default));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.ProductPricePreparations WHERE ProductId=@Product", product));
        Assert.Equal(9000m, await ScalarAsync<decimal>("SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Product AND IsActive=1", product));
        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.PricePublicationAudits WHERE ProductId=@Product", product));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invalid_preparation_or_changed_VAT_rejects_the_entire_publication_batch(bool taxChanged)
    {
        var products = new[] { Guid.NewGuid(), Guid.NewGuid() };
        using var client = fixture.CreateAdminClient(PricingPermissionCodes.ReadCostBasis,
            PricingPermissionCodes.PreparePrices, PricingPermissionCodes.PublishPrices, PricingPermissionCodes.BulkPublish);
        foreach (var product in products)
        {
            await SeedProductAsync(product, $"BATCH-MATH-{product:N}", 9000m);
            using var preparation = await client.PutAsJsonAsync($"/api/commerce/v1/pricing/products/{product}/prepared-price",
                new PublishProductPriceRequest(PriceInputModes.Margin, 20m, null, 1m, PricingRoundingModes.Nearest, 8000m));
            Assert.True(preparation.IsSuccessStatusCode, await preparation.Content.ReadAsStringAsync());
        }
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var stale = connection.CreateCommand();
            stale.CommandText = taxChanged
                ? "UPDATE tax SET Rate=19 FROM dbo.TaxProfiles tax JOIN dbo.Products product ON product.TaxProfileId=tax.TaxProfileId WHERE product.ProductId=@Product;"
                : "UPDATE dbo.ProductPricePreparations SET PreparedAmount=9999 WHERE ProductId=@Product AND Status=N'Pending';";
            stale.Parameters.AddWithValue("@Product", products[1]); await stale.ExecuteNonQueryAsync();
        }
        using var publication = await client.PostAsJsonAsync("/api/commerce/v1/pricing/publish", new PublishPricesRequest(products));
        Assert.Equal(HttpStatusCode.Conflict, publication.StatusCode);
        foreach (var product in products)
        {
            Assert.Equal(9000m, await ScalarAsync<decimal>("SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Product AND IsActive=1", product));
            Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.PricePublicationAudits WHERE ProductId=@Product", product));
            Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.CatalogChanges WHERE ProductId=@Product", product));
            Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.ProductPricePreparations WHERE ProductId=@Product AND Status=N'Pending'", product));
        }
    }

    [Fact]
    public async Task Publisher_rejects_a_preparation_whose_cost_and_margin_no_longer_match_its_price()
    {
        var product = Guid.NewGuid();
        await SeedProductAsync(product, $"INVALID-MATH-{product:N}", 16600m);
        using var client = fixture.CreateAdminClient(PricingPermissionCodes.Read, PricingPermissionCodes.ReadCostBasis,
            PricingPermissionCodes.PreparePrices, PricingPermissionCodes.PublishPrices);
        using var prepared = await client.PutAsJsonAsync($"/api/commerce/v1/pricing/products/{product:D}/prepared-price",
            new PublishProductPriceRequest(PriceInputModes.Margin, 25.4608m, null, 1m, PricingRoundingModes.Nearest, 10555.56m));
        prepared.EnsureSuccessStatusCode();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var legacy = connection.CreateCommand();
            // Reproduce the historical inconsistent combination in the durable
            // preparation. The public API itself calculated it correctly.
            legacy.CommandText = "UPDATE dbo.ProductPricePreparations SET PreparedAmount=16600,EffectiveMarginPercent=25.4608 WHERE ProductId=@Product AND Status=N'Pending';";
            legacy.Parameters.AddWithValue("@Product", product);
            await legacy.ExecuteNonQueryAsync();
        }
        using var response = await client.PostAsJsonAsync("/api/commerce/v1/pricing/publish", new PublishPricesRequest([product]));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var rejection = await response.Content.ReadAsStringAsync();
        Assert.Contains("Vuelve a preparar el precio", rejection);
        Assert.Equal(16600m, await ScalarAsync<decimal>("SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Product AND IsActive=1", product));
        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.PricePublicationAudits WHERE ProductId=@Product", product));
    }

    [Theory]
    [InlineData("10555.56", "25.4608", "16600", "14161", false, "25.460349")]
    [InlineData("12222.22", "29.8246", "19000", "17417", false, "29.825917")]
    [InlineData("8990", "30.2013", "14900", "12880", false, "30.201863")]
    [InlineData("38477.5", "35.004223", "59200", "59200", true, "22.655025")]
    public async Task Historical_cost_margin_inconsistency_is_corrected_only_by_preparing_and_publishing(
        string costText, string marginText, string oldPriceText, string expectedPriceText, bool byPrice, string expectedMarginText)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var cost = decimal.Parse(costText, culture); var margin = decimal.Parse(marginText, culture);
        var oldPrice = decimal.Parse(oldPriceText, culture); var expectedPrice = decimal.Parse(expectedPriceText, culture);
        var expectedMargin = decimal.Parse(expectedMarginText, culture);
        var product = Guid.NewGuid();
        await SeedProductAsync(product, $"REPRICE-{product:N}", oldPrice, margin);
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var legacy = connection.CreateCommand();
            legacy.CommandText = """
                UPDATE dbo.ProductPrices SET CostBasisAmount=@Cost,CostBasisType=N'Manual',
                  TargetMarginPercent=@Margin,EffectiveMarginPercent=@Margin,InputMode=@Mode,
                  RoundingIncrement=1,RoundingMode=N'Nearest' WHERE ProductId=@Product AND IsActive=1;
                UPDATE tax SET Rate=@Tax FROM dbo.TaxProfiles tax JOIN dbo.Products p ON p.TaxProfileId=tax.TaxProfileId WHERE p.ProductId=@Product;
                """;
            legacy.Parameters.AddWithValue("@Product", product); legacy.Parameters.AddWithValue("@Cost", cost);
            legacy.Parameters.AddWithValue("@Margin", margin); legacy.Parameters.AddWithValue("@Mode", byPrice ? "SalePrice" : "Margin");
            legacy.Parameters.AddWithValue("@Tax", byPrice ? 19m : 0m);
            await legacy.ExecuteNonQueryAsync();
        }
        using var client = fixture.CreateAdminClient(PricingPermissionCodes.Read, PricingPermissionCodes.ReadCostBasis,
            PricingPermissionCodes.PreparePrices, PricingPermissionCodes.PublishPrices);
        using var preparedResponse = await client.PutAsJsonAsync($"/api/commerce/v1/pricing/products/{product:D}/prepared-price",
            new PublishProductPriceRequest(byPrice ? PriceInputModes.SalePrice : PriceInputModes.Margin,
                margin, byPrice ? oldPrice : null, 1m, PricingRoundingModes.Nearest, cost));
        Assert.True(preparedResponse.IsSuccessStatusCode, await preparedResponse.Content.ReadAsStringAsync());
        var prepared = (await preparedResponse.Content.ReadFromJsonAsync<PreparedProductPrice>())!;
        Assert.Equal(expectedPrice, prepared.PreparedAmount);
        Assert.Equal(expectedMargin, prepared.EffectiveMarginPercent);
        Assert.Equal(oldPrice, await ScalarAsync<decimal>("SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Product AND IsActive=1", product));
        for (var replay = 0; replay < 2; replay++)
        {
            using var published = await client.PostAsJsonAsync("/api/commerce/v1/pricing/publish", new PublishPricesRequest([product]));
            // Publishing a selection already consumed is rejected as stale;
            // it must leave its authoritative price and audit unchanged.
            Assert.Equal(replay == 0 ? HttpStatusCode.OK : HttpStatusCode.Conflict, published.StatusCode);
            Assert.Equal(expectedPrice, await ScalarAsync<decimal>("SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Product AND IsActive=1", product));
            Assert.Equal(expectedMargin, await ScalarAsync<decimal>("SELECT EffectiveMarginPercent FROM dbo.ProductPrices WHERE ProductId=@Product AND IsActive=1", product));
            Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.PricePublicationAudits WHERE ProductId=@Product", product));
        }
    }

    [Theory]
    [InlineData("2000000", "10000", "-19900")]
    [InlineData("20000000", "0.0001", "-19999999999900")]
    public async Task A_large_negative_current_margin_does_not_block_purchase_stock_payable_or_price_review(
        string costText, string priceText, string marginText)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var cost = decimal.Parse(costText, culture);
        var price = decimal.Parse(priceText, culture);
        var margin = decimal.Parse(marginText, culture);
        var productId = Guid.NewGuid();
        await SeedProductAsync(productId, $"MARGIN-{productId:N}", price, 20m);
        var at = new DateTimeOffset(2026, 9, 23, 10, 0, 0, TimeSpan.FromHours(-5));
        var receipt = new ConfirmGoodsReceiptRequest(Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId,
            fixture.SupplierId, $"NEGATIVE-{Guid.NewGuid():N}", at, at, true, at.AddDays(30), "COP", null,
            [new(1, productId, "Compra con margen actual negativo", 1, cost, 0, "00", 0, PurchasingTaxTreatments.NotApplicable)], CostCenterId: fixture.BusinessId);
        using var client = fixture.CreateAdminClient(PurchasingPermissionCodes.CreateGoodsReceipts,
            PurchasingPermissionCodes.ConfirmGoodsReceipts, PurchasingPermissionCodes.ReadGoodsReceipts,
            PricingPermissionCodes.Read, PricingPermissionCodes.ReadCostBasis, PricingPermissionCodes.ReviewProposals,
            PricingPermissionCodes.PublishPrices, PricingPermissionCodes.BulkPublish);
        async Task Confirm()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/commerce/v1/goods-receipts/confirm")
            { Content = JsonContent.Create(receipt) };
            request.Headers.Add("Idempotency-Key", receipt.DocumentId.ToString("N"));
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }
        await Confirm();
        Assert.Equal("Completed", await ScalarAsync<string>(
            "SELECT Status FROM dbo.DocumentProcessingJobs WHERE DocumentId=@Product AND DocumentType=N'GoodsReceipt'", receipt.DocumentId));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.InventoryMovements WHERE DocumentId=@Product", receipt.DocumentId));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Payables WHERE SourceDocumentId=@Product AND OpeningEntryId IS NOT NULL", receipt.DocumentId));
        Assert.Equal(cost, await ScalarAsync<decimal>("SELECT OutstandingAmount FROM dbo.Payables WHERE SourceDocumentId=@Product", receipt.DocumentId));
        Assert.Equal(0m, await ScalarAsync<decimal>("""
            SELECT SUM(line.Debit-line.Credit) FROM dbo.AccountingEntries entry
            JOIN dbo.AccountingEntryLines line ON line.EntryId=entry.EntryId WHERE entry.SourceDocumentId=@Product
            """, receipt.DocumentId));
        Assert.Equal(price, await ScalarAsync<decimal>("SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Product AND IsActive=1", productId));
        var page = (await client.GetFromJsonAsync<PriceRevisionPage>(
            $"/api/commerce/v1/pricing/proposals?page=1&pageSize=1&sourceDocumentId={receipt.DocumentId}"))!;
        var proposal = Assert.Single(page.Items);
        Assert.Equal(margin, proposal.CurrentMarginPercent);
        Assert.Equal(cost, proposal.ObservedUnitCost);
        Assert.Equal(cost / .8m, proposal.SuggestedSalePrice);
        var listed = (await client.GetFromJsonAsync<GoodsReceiptPage>(
            $"/api/commerce/v1/goods-receipts?page=1&pageSize=1&search={receipt.SupplierInvoiceNumber}"))!;
        var purchase = Assert.Single(listed.Items);
        Assert.NotNull(purchase.PayableId);
        Assert.Equal(cost, purchase.OutstandingAmount);
        Assert.Equal("COP", purchase.CurrencyCode);
        Assert.Equal("Open", purchase.PayableStatus);
        await Confirm();
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.InventoryMovements WHERE DocumentId=@Product", receipt.DocumentId));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Payables WHERE SourceDocumentId=@Product", receipt.DocumentId));
        Assert.Equal(1, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.AccountingEntries WHERE SourceDocumentId=@Product", receipt.DocumentId));
        using (var review = await client.PutAsJsonAsync($"/api/commerce/v1/pricing/proposals/{proposal.ProposalId}",
            new ReviewPriceProposalRequest(PriceInputModes.Margin, 20, null, 1, PricingRoundingModes.Nearest, proposal.ConcurrencyToken)))
        {
            Assert.True(review.IsSuccessStatusCode, await review.Content.ReadAsStringAsync());
            Assert.Equal(cost / .8m, (await review.Content.ReadFromJsonAsync<ReviewedPricePreparation>())!.PreparedAmount);
        }
        Assert.Equal(price, await ScalarAsync<decimal>("SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Product AND IsActive=1", productId));
        using var published = await client.PostAsJsonAsync("/api/commerce/v1/pricing/publish", new PublishPricesRequest([productId]));
        Assert.True(published.IsSuccessStatusCode, await published.Content.ReadAsStringAsync());
        Assert.Equal(cost / .8m, await ScalarAsync<decimal>("SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Product AND IsActive=1", productId));
        Assert.Equal(margin, await ScalarAsync<decimal>("SELECT CurrentMarginPercent FROM dbo.PriceRevisionProposals WHERE ProductId=@Product", productId));
    }

    [Fact]
    public async Task Goods_receipt_proposal_is_reviewed_published_pushed_and_applied_once()
    {
        fixture.DrainSynchronizationMessages();
        var productId = Guid.NewGuid();
        var barcode = $"79{Random.Shared.NextInt64(10_000_000_000, 99_999_999_999)}";
        await SeedProductAsync(productId, barcode, 10_000m, 20m);

        var documentId = Guid.NewGuid();
        var receivedAt = new DateTimeOffset(2026, 8, 2, 10, 0, 0, TimeSpan.FromHours(-5));
        var receipt = new ConfirmGoodsReceiptRequest(
            documentId, fixture.BusinessId, fixture.WarehouseId, fixture.SupplierId,
            $"PRICE-{documentId:N}", receivedAt, receivedAt, false, null, "COP",
            "Costo para pricing",
            [new GoodsReceiptLineRequest(
                1, productId, "Producto pricing", 2m, 8_500m, 0m,
                "00", 0m, PurchasingTaxTreatments.NotApplicable)], CostCenterId: fixture.BusinessId);
        using (var purchasing = fixture.CreateAdminClient(
                   PurchasingPermissionCodes.CreateGoodsReceipts,
                   PurchasingPermissionCodes.ConfirmGoodsReceipts))
        using (var message = new HttpRequestMessage(
                   HttpMethod.Post, "/api/commerce/v1/goods-receipts/confirm")
               { Content = JsonContent.Create(receipt) })
        {
            message.Headers.Add("Idempotency-Key", $"pricing-receipt-{documentId:N}");
            using var response = await purchasing.SendAsync(message);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }

        Assert.Equal(10_000m, await ScalarAsync<decimal>(
            "SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Product AND IsActive=1",
            productId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.ProductPrices WHERE ProductId=@Product", productId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.ProductPricePreparations WHERE ProductId=@Product AND PreparationOrigin=N'GoodsReceipt' AND CostBasisAmount=8500 AND PreparedAmount=10625 AND Status=N'Pending'",
            productId));
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.PricePublicationAudits WHERE ProductId=@Product", productId));

        var allPermissions = new[]
        {
            PricingPermissionCodes.Read,
            PricingPermissionCodes.ReadCostBasis,
            PricingPermissionCodes.ReviewProposals,
            PricingPermissionCodes.PublishPrices,
            PricingPermissionCodes.BulkPublish,
            PricingPermissionCodes.ReadHistory
        };
        using var pricing = fixture.CreateAdminClient(allPermissions);
        var pending = await pricing.GetFromJsonAsync<PriceRevisionPage>(
            "/api/commerce/v1/pricing/proposals?page=1&pageSize=20&status=PendingReview");
        var proposal = Assert.Single(pending!.Items.Where(x => x.ProductId == productId));
        Assert.Equal(8_500m, proposal.ObservedUnitCost);
        Assert.Equal(8_500m, proposal.LatestUnitCost);
        Assert.Equal(8_500m, proposal.LatestLandedUnitCost);
        Assert.Equal(10_000m, proposal.CurrentSalePrice);

        using var calculatedResponse = await pricing.PostAsJsonAsync(
            "/api/commerce/v1/pricing/calculate",
            new PriceCalculationRequest(8_500m, PriceInputModes.Margin, 20m, null, 50m, PricingRoundingModes.Up));
        calculatedResponse.EnsureSuccessStatusCode();
        var calculated = await calculatedResponse.Content.ReadFromJsonAsync<PriceCalculationResult>();
        Assert.NotNull(calculated);
        Assert.Equal(10_650m, calculated.RoundedSalePrice);
        Assert.Equal(
            decimal.Round((10_650m - 8_500m) / 10_650m * 100m, 6, MidpointRounding.AwayFromZero),
            calculated.EffectiveMarginPercent);

        using (var review = await pricing.PutAsJsonAsync(
                   $"/api/commerce/v1/pricing/proposals/{proposal.ProposalId:D}",
                   new ReviewPriceProposalRequest(
                       PriceInputModes.Margin, 20m, null, 50m,
                       PricingRoundingModes.Up, proposal.ConcurrencyToken)))
        {
            Assert.Equal(HttpStatusCode.OK, review.StatusCode);
            var saved = await review.Content.ReadFromJsonAsync<ReviewedPricePreparation>();
            Assert.NotNull(saved);
            Assert.Equal(productId, saved!.ProductId);
            Assert.Equal(10_650m, saved.PreparedAmount);
            Assert.False(string.IsNullOrWhiteSpace(saved.ConcurrencyToken));
        }

        var approved = await pricing.GetFromJsonAsync<PriceRevisionPage>(
            "/api/commerce/v1/pricing/proposals?page=1&pageSize=20&status=Approved");
        var reviewed = Assert.Single(approved!.Items.Where(x => x.ProductId == productId));
        Assert.Equal(10_650m, reviewed.SuggestedSalePrice);
        Assert.Equal(1, await ScalarAsync<int>("""
            SELECT COUNT(*) FROM dbo.ProductPricePreparations
            WHERE ProductId=@Product AND Status=N'Pending'
              AND RoundingIncrement=50 AND RoundingMode=N'Up' AND PreparedAmount=10650;
            """, productId));

        var publishRequest = new PublishPricesRequest([reviewed.ProductId]);
        using var publishedResponse = await pricing.PostAsJsonAsync(
            "/api/commerce/v1/pricing/publish", publishRequest);
        publishedResponse.EnsureSuccessStatusCode();
        var published = await publishedResponse.Content.ReadFromJsonAsync<PublishPricesResult>();
        var publication = Assert.Single(published!.Items);
        Assert.Equal(10_650m, publication.Amount);
        Assert.True(publication.CatalogCursor > 0);

        PosSynchronizationInvalidation signal;
        do
        {
            signal = await fixture.ReadSynchronizationMessageAsync();
        }
        while (signal.Stream != "Catalog" || signal.BusinessId != fixture.BusinessId ||
               signal.AvailableThroughCursor < publication.CatalogCursor);
        Assert.Equal(fixture.BusinessId, signal.BusinessId);
        Assert.True(signal.AvailableThroughCursor >= publication.CatalogCursor);

        Assert.Equal(10_650m, await ScalarAsync<decimal>(
            "SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Product AND IsActive=1",
            productId));
        Assert.Equal(2, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.ProductPrices WHERE ProductId=@Product", productId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.PricePublicationAudits WHERE ProductId=@Product", productId));
        var history = await pricing.GetFromJsonAsync<ProductPriceHistoryPage>(
            $"/api/commerce/v1/pricing/products/{productId:D}/history");
        Assert.NotNull(history);
        Assert.Equal(5, history!.PageSize);
        Assert.Contains(history.Items, item => item.ActivityType == "Preparation"
            && item.Origin == "GoodsReceipt" && item.Status == "Superseded");
        Assert.Contains(history.Items, item => item.ActivityType == "Preparation"
            && item.Origin == "ProposalReview" && item.Status == "Published");
        Assert.Contains(history.Items, item => item.ActivityType == "Publication"
            && item.PublicAmount == 10_000m && item.PreparedAmount == 10_650m);
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.PosSynchronizationOutboxMessages WHERE BusinessId=@Business AND Stream=N'Catalog' AND AvailableThroughCursor=@Cursor",
            productId, new SqlParameter("@Cursor", publication.CatalogCursor)));

        using var replay = await pricing.PostAsJsonAsync(
            "/api/commerce/v1/pricing/publish", publishRequest);
        Assert.Equal(HttpStatusCode.Conflict, replay.StatusCode);
        Assert.Equal(2, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.ProductPrices WHERE ProductId=@Product", productId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.PricePublicationAudits WHERE ProductId=@Product", productId));

        var sqlitePath = Path.Combine(Path.GetTempPath(), $"auraly-pricing-{Guid.NewGuid():N}.db");
        try
        {
            var local = new PosCatalogStore($"Data Source={sqlitePath}");
            var sync = new PosCatalogSynchronizer(
                fixture.CreateClient(), local,
                new PosDeviceCredentials(fixture.DeviceId, ServerSliceFixture.DeviceSecret),
                new PosOperationalScope(fixture.BusinessId, fixture.WarehouseId));
            await sync.SynchronizeAsync();
            var captured = await local.CaptureAsync(barcode);
            Assert.NotNull(captured);
            Assert.Equal(10_650m, captured.Product.UnitPrice);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(sqlitePath)) File.Delete(sqlitePath);
        }
    }


    [Fact]
    public async Task Product_without_supplier_cost_is_prepared_then_published_from_the_single_pricing_view()
    {
        fixture.DrainSynchronizationMessages();
        var productId = Guid.NewGuid();
        var barcode = $"79{Random.Shared.NextInt64(10_000_000_000, 99_999_999_999)}";
        await SeedProductAsync(productId, barcode, 4_000m);

        using var pricing = fixture.CreateAdminClient(
            PricingPermissionCodes.Read,
            PricingPermissionCodes.ReadCostBasis,
            PricingPermissionCodes.PreparePrices,
            PricingPermissionCodes.PublishPrices);
        var context = await pricing.GetFromJsonAsync<ProductPricingContext>(
            $"/api/commerce/v1/pricing/products/{productId:D}/context");
        Assert.NotNull(context);
        Assert.Null(context!.CostBasisAmount);

        using var response = await pricing.PutAsJsonAsync(
            $"/api/commerce/v1/pricing/products/{productId:D}/prepared-price",
            new PublishProductPriceRequest(
                PriceInputModes.SalePrice, null, 5_500m, 1m, PricingRoundingModes.Nearest));
        response.EnsureSuccessStatusCode();
        var published = await response.Content.ReadFromJsonAsync<PreparedProductPrice>();
        Assert.NotNull(published);
        Assert.Equal(5_500m, published!.PreparedAmount);
        Assert.Null(published.CostBasisAmount);
        Assert.Null(published.EffectiveMarginPercent);
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.PricePublicationAudits WHERE ProductId=@Product", productId));

        var candidates = await pricing.GetFromJsonAsync<PriceRevisionPage>(
            "/api/commerce/v1/pricing/proposals?page=1&pageSize=20&status=Pending");
        var candidate = Assert.Single(candidates!.Items.Where(x => x.ProductId == productId));
        Assert.Equal("Product", candidate.Origin);
        Assert.Equal(4_000m, candidate.CurrentSalePrice);
        Assert.Equal(5_500m, candidate.SuggestedSalePrice);

        using var publicationResponse = await pricing.PostAsJsonAsync(
            "/api/commerce/v1/pricing/publish",
            new PublishPricesRequest([candidate.ProductId]));
        publicationResponse.EnsureSuccessStatusCode();
        var remaining = await pricing.GetFromJsonAsync<PriceRevisionPage>(
            "/api/commerce/v1/pricing/proposals?page=1&pageSize=20&status=Pending");
        Assert.DoesNotContain(remaining!.Items, item => item.ProductId == productId);
        Assert.Equal(5_500m, await ScalarAsync<decimal>(
            "SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Product AND IsActive=1", productId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.PricePublicationAudits WHERE ProductId=@Product AND PublicationOrigin=N'Manual' AND ProposalId IS NULL", productId));
    }
    [Fact]
    public async Task Product_manual_cost_calculates_margin_and_persists_the_published_price_version()
    {
        fixture.DrainSynchronizationMessages();
        var productId = Guid.NewGuid();
        var barcode = $"79{Random.Shared.NextInt64(10_000_000_000, 99_999_999_999)}";
        await SeedProductAsync(productId, barcode, 4_000m);

        using var pricing = fixture.CreateAdminClient(
            PricingPermissionCodes.Read,
            PricingPermissionCodes.ReadCostBasis,
            PricingPermissionCodes.PreparePrices);
        using var response = await pricing.PutAsJsonAsync(
            $"/api/commerce/v1/pricing/products/{productId:D}/prepared-price",
            new PublishProductPriceRequest(
                PriceInputModes.Margin, 25m, null, 1m, PricingRoundingModes.Nearest, 4_000m));
        response.EnsureSuccessStatusCode();
        var published = await response.Content.ReadFromJsonAsync<PreparedProductPrice>();

        Assert.NotNull(published);
        // The established gross-margin rule uses cost / (100 - margin) * 100.
        // It is intentionally not a 25% markup over cost.
        Assert.Equal(5_333m, published!.PreparedAmount);
        Assert.Equal(4_000m, published.CostBasisAmount);
        Assert.Equal(24.995312m, published.EffectiveMarginPercent);
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.ProductPricePreparations WHERE ProductId=@Product AND PreparationOrigin=N'Product' AND CostBasisAmount=4000 AND TargetMarginPercent=25 AND PublicAmountSnapshot=4000 AND PreparedAmount=5333 AND Status=N'Pending'",
            productId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.ProductPrices WHERE ProductId=@Product AND Amount=4000 AND PreparedAmount IN(0,4000) AND CostBasisAmount IS NULL",
            productId));
    }

    [Fact]
    public async Task Publishing_new_cost_refreshes_only_automatic_tier_price()
    {
        await using var tenantAccess = await GrantTenantBusinessAccessAsync();
        var productId = Guid.NewGuid();
        var barcode = $"79{Random.Shared.NextInt64(10_000_000_000, 99_999_999_999)}";
        await SeedProductAsync(productId, barcode, 4_000m);
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var tax = new SqlCommand("""
                UPDATE profile SET Rate=19
                FROM dbo.TaxProfiles profile
                JOIN dbo.Products product ON product.TaxProfileId=profile.TaxProfileId
                WHERE product.ProductId=@ProductId;
                """, connection);
            tax.Parameters.AddWithValue("@ProductId", productId);
            Assert.Equal(1, await tax.ExecuteNonQueryAsync());
        }
        await fixture.EnsureAdminAccessToTenantBusinessesAsync();
        using var pricing = fixture.CreateAdminClient(
            PricingPermissionCodes.Read, PricingPermissionCodes.ReadCostBasis,
            PricingPermissionCodes.PreparePrices, PricingPermissionCodes.PublishPrices,
            PricingPermissionCodes.BulkPublish,
            "pricing.segments.read", "pricing.segments.manage");

        using (var prepared = await pricing.PutAsJsonAsync(
            $"/api/commerce/v1/pricing/products/{productId:D}/prepared-price",
            new PublishProductPriceRequest(PriceInputModes.Margin, 20m,
                null, 1m, PricingRoundingModes.Nearest, 4_000m)))
            prepared.EnsureSuccessStatusCode();
        using (var published = await pricing.PostAsJsonAsync(
            "/api/commerce/v1/pricing/publish",
            new PublishPricesRequest([productId])))
            published.EnsureSuccessStatusCode();

        using var created = await pricing.PostAsJsonAsync(
            "/api/commerce/v1/pricing/segments",
            new Auraly.Api.SavePriceSegmentRequest(
                $"Auto {Guid.NewGuid():N}", "TieredProductPrice", null,
                [new Auraly.Api.CreatePriceSegmentItemRequest(
                    productId, 0m, 1m, 50m, true, PriceInputModes.Margin),
                 new Auraly.Api.CreatePriceSegmentItemRequest(
                    productId, 10_000m, 3m, null, false,
                    PriceInputModes.SalePrice)]));
        created.EnsureSuccessStatusCode();
        var channel = (await created.Content.ReadFromJsonAsync<
            Auraly.Api.PriceSegmentSummary>())!;
        using var withoutCost = fixture.CreateAdminClient("pricing.segments.read");
        var visibleTiers = await withoutCost.GetFromJsonAsync<Auraly.Api.PriceSegmentItem[]>(
            $"/api/commerce/v1/pricing/segments/{channel.Id:D}/items");
        Assert.Equal(2, visibleTiers!.Length);
        Assert.All(visibleTiers, tier =>
        {
            Assert.Null(tier.CostBasisAmount);
            Assert.Null(tier.TargetMarginPercent);
        });
        Assert.Equal(9_520m, await ScalarAsync<decimal>(
            "SELECT Amount FROM dbo.PriceChannelItems WHERE PriceChannelId=@ChannelId AND ProductId=@Product AND MinimumQuantity=1 AND IsActive=1",
            productId, new SqlParameter("@ChannelId", channel.Id)));

        using (var prepared = await pricing.PutAsJsonAsync(
            $"/api/commerce/v1/pricing/products/{productId:D}/prepared-price",
            new PublishProductPriceRequest(PriceInputModes.Margin, 20m,
                null, 1m, PricingRoundingModes.Nearest, 6_000m)))
            prepared.EnsureSuccessStatusCode();
        using (var published = await pricing.PostAsJsonAsync(
            "/api/commerce/v1/pricing/publish",
            new PublishPricesRequest([productId])))
            published.EnsureSuccessStatusCode();
        Assert.Equal(14_280m, await ScalarAsync<decimal>(
            "SELECT Amount FROM dbo.PriceChannelItems WHERE PriceChannelId=@ChannelId AND ProductId=@Product AND MinimumQuantity=1 AND IsActive=1",
            productId, new SqlParameter("@ChannelId", channel.Id)));
        using var staleEdit = await pricing.PutAsJsonAsync(
            $"/api/commerce/v1/pricing/segments/{channel.Id:D}/settings",
            new Auraly.Api.SavePriceChannelSettingsRequest(channel.Name, channel.Strategy, null,
                Version: channel.Version));
        Assert.Equal(HttpStatusCode.Conflict, staleEdit.StatusCode);
        Assert.Equal(10_000m, await ScalarAsync<decimal>(
            "SELECT Amount FROM dbo.PriceChannelItems WHERE PriceChannelId=@ChannelId AND ProductId=@Product AND MinimumQuantity=3 AND IsActive=1",
            productId, new SqlParameter("@ChannelId", channel.Id)));
    }

    [Theory]
    [InlineData(0, 10000, 15000, 8000)]
    [InlineData(19, 11900, 17850, 9520)]
    public async Task Editing_a_synchronized_tier_price_captures_its_margin_and_preserves_vat_and_fixed_scales(
        decimal vat, decimal capturedPrice, decimal updatedPrice, decimal fixedPrice)
    {
        await using var tenantAccess = await GrantTenantBusinessAccessAsync();
        var product = Guid.NewGuid();
        await SeedProductAsync(product, $"79{Random.Shared.NextInt64(10_000_000_000, 99_999_999_999)}", 10_000m);
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var tax = new SqlCommand("""
                UPDATE tax SET Rate=@Rate FROM dbo.TaxProfiles tax
                JOIN dbo.Products product ON product.TaxProfileId=tax.TaxProfileId
                WHERE product.ProductId=@Product AND product.TenantId=@Tenant;
                """, connection);
            tax.Parameters.AddWithValue("@Rate", vat); tax.Parameters.AddWithValue("@Product", product);
            tax.Parameters.AddWithValue("@Tenant", fixture.TenantId);
            Assert.Equal(1, await tax.ExecuteNonQueryAsync());
        }
        await fixture.EnsureAdminAccessToTenantBusinessesAsync();
        using var pricing = fixture.CreateAdminClient(PricingPermissionCodes.Read,
            PricingPermissionCodes.ReadCostBasis, PricingPermissionCodes.PreparePrices,
            PricingPermissionCodes.PublishPrices, "pricing.segments.read", "pricing.segments.manage");
        async Task Prepare(decimal cost)
        {
            using var response = await pricing.PutAsJsonAsync(
                $"/api/commerce/v1/pricing/products/{product:D}/prepared-price",
                new PublishProductPriceRequest(PriceInputModes.Margin, 20m, null, 1m,
                    PricingRoundingModes.Nearest, cost));
            response.EnsureSuccessStatusCode();
        }
        async Task Publish()
        {
            using var response = await pricing.PostAsJsonAsync("/api/commerce/v1/pricing/publish",
                new PublishPricesRequest([product]));
            response.EnsureSuccessStatusCode();
        }
        await Prepare(4_000m); await Publish();
        var contextUrl = $"/api/commerce/v1/pricing/products/{product:D}/context";
        Assert.Null((await pricing.GetFromJsonAsync<ProductPricingContext>(contextUrl))!.PublicationComparison);
        await Prepare(4_000m);
        Assert.Null((await pricing.GetFromJsonAsync<ProductPricingContext>(contextUrl))!.PublicationComparison);
        await Prepare(6_000m);
        var pending = await pricing.GetFromJsonAsync<ProductPricingContext>(contextUrl);
        Assert.Equal(4_000m, pending!.PublicationComparison!.Published!.Cost);
        Assert.Equal(6_000m, pending.PublicationComparison.Pending.Cost);
        Assert.Equal(pending.PreparedSalePrice, pending.PublicationComparison.Pending.Price);
        Assert.Equal(pending.PublicSalePrice, pending.PublicationComparison.Published.Price);
        using var created = await pricing.PostAsJsonAsync("/api/commerce/v1/pricing/segments",
            new Auraly.Api.SavePriceSegmentRequest($"IVA y escalas {Guid.NewGuid():N}", "TieredProductPrice", null,
                [new(product, capturedPrice, 1m, null, true, PriceInputModes.SalePrice),
                 new(product, fixedPrice, 5m, null, false, PriceInputModes.SalePrice)]));
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var channel = (await created.Content.ReadFromJsonAsync<Auraly.Api.PriceSegmentSummary>())!;
        async Task<Auraly.Api.PriceSegmentItem[]> Items() => (await pricing.GetFromJsonAsync<
            Auraly.Api.PriceSegmentItem[]>($"/api/commerce/v1/pricing/segments/{channel.Id:D}/items"))!;
        Assert.Equal(new decimal?[] { 60m, 50m }, (await Items()).Select(item => item.TargetMarginPercent));
        Assert.Equal(new[] { capturedPrice, fixedPrice }, (await Items()).Select(item => item.Amount));
        await Publish();
        Assert.Null((await pricing.GetFromJsonAsync<ProductPricingContext>(contextUrl))!.PublicationComparison);
        var after = await Items();
        Assert.Equal(new[] { updatedPrice, fixedPrice }, after.Select(item => item.Amount));
        Assert.Equal(new decimal?[] { 60m, 50m }, after.Select(item => item.TargetMarginPercent));
        Assert.Equal(new[] { true, false }, after.Select(item => item.AutoUpdatePrice));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Channel_cost_uses_the_publication_clock_and_its_validity_interval(bool linked)
    {
        var parent = Guid.NewGuid(); var product = linked ? Guid.NewGuid() : parent;
        await SeedProductAsync(parent, $"CLOCK-{parent:N}", 10_000m);
        if (linked) await SeedProductAsync(product, $"CLOCK-{product:N}", 5_000m);
        var at = new DateTimeOffset(2030, 1, 2, 12, 0, 0, TimeSpan.Zero);
        await using var connection = new SqlConnection(fixture.ConnectionString); await connection.OpenAsync();
        await using (var arrange = new SqlCommand("""
            UPDATE dbo.ProductPrices SET IsActive=0,ValidUntil=@Start
            WHERE BusinessId=@Business AND ProductId=@Parent AND IsActive=1;
            INSERT dbo.ProductPrices(ProductPriceId,BusinessId,ProductId,Amount,CurrencyCode,
              CostBasisAmount,CostBasisType,ValidFrom,ValidUntil,IsActive,CreatedAt)
            VALUES(NEWID(),@Business,@Parent,6000,N'COP',3000,N'Manual',@Start,@Next,0,@Start),
              (NEWID(),@Business,@Parent,12000,N'COP',6000,N'Manual',@Next,NULL,1,@Next);
            IF @Linked=1
              INSERT dbo.ProductLinks(ProductLinkId,TenantId,ChildProductId,ParentProductId,
                PriceFactor,SharesInventory,SharesPrice,IsActive,CreatedAt)
              VALUES(NEWID(),@Tenant,@Product,@Parent,.5,0,1,1,@Start);
            """, connection))
        {
            arrange.Parameters.AddWithValue("@Business", fixture.BusinessId);
            arrange.Parameters.AddWithValue("@Tenant", fixture.TenantId);
            arrange.Parameters.AddWithValue("@Parent", parent); arrange.Parameters.AddWithValue("@Product", product);
            arrange.Parameters.AddWithValue("@Start", at.AddMinutes(-1));
            arrange.Parameters.AddWithValue("@Next", at.AddMinutes(1)); arrange.Parameters.AddWithValue("@Linked", linked);
            await arrange.ExecuteNonQueryAsync();
        }
        // A publication and its immediate reader share the application clock,
        // including when the database clock has not reached that instant yet.
        try
        {
            using var reads = new InventoryBalanceProcessingTests.CommandCounter(connection.Database,
                commandFilter: command => command.CommandText.Contains("WITH Requested AS", StringComparison.Ordinal));
            var costs = await SqlPriceSegmentCostStore.LoadAsync(connection, null, fixture.BusinessId, [product], at, default);
            Assert.Equal(linked ? 1500m : 3000m, costs[product].Amount);
            var next = await SqlPriceSegmentCostStore.LoadAsync(connection, null, fixture.BusinessId, [product], at.AddMinutes(1), default);
            Assert.Equal(linked ? 3000m : 6000m, next[product].Amount);
            var before = await SqlPriceSegmentCostStore.LoadAsync(connection, null, fixture.BusinessId, [product], at.AddMinutes(-2), default);
            Assert.Equal(0m, before[product].Amount);
            Assert.Equal(3, reads.Count);
        }
        finally
        {
            // Synthetic future versions must not become candidates of later
            // catalogue tests sharing this fixture.
            await using var deactivate = new SqlCommand("""
                UPDATE dbo.ProductLinks SET IsActive=0
                WHERE TenantId=@Tenant AND ChildProductId=@Product AND ParentProductId=@Parent;
                UPDATE dbo.Products SET IsActive=0 WHERE TenantId=@Tenant AND ProductId IN(@Product,@Parent);
                """, connection);
            deactivate.Parameters.AddWithValue("@Tenant", fixture.TenantId);
            deactivate.Parameters.AddWithValue("@Product", product); deactivate.Parameters.AddWithValue("@Parent", parent);
            await deactivate.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Channel_sync_selection_updates_all_active_tiers_without_repricing_until_publication()
    {
        await using var tenantAccess = await GrantTenantBusinessAccessAsync();
        var product = Guid.NewGuid();
        await SeedProductAsync(product, $"79{Random.Shared.NextInt64(10_000_000_000, 99_999_999_999)}", 10_000m);
        await fixture.EnsureAdminAccessToTenantBusinessesAsync();
        using var pricing = fixture.CreateAdminClient(
            PricingPermissionCodes.Read, PricingPermissionCodes.ReadCostBasis,
            PricingPermissionCodes.PreparePrices, PricingPermissionCodes.PublishPrices,
            PricingPermissionCodes.BulkPublish, "pricing.segments.read", "pricing.segments.manage");
        async Task Prepare(decimal cost)
        {
            using var result = await pricing.PutAsJsonAsync(
                $"/api/commerce/v1/pricing/products/{product:D}/prepared-price",
                new PublishProductPriceRequest(PriceInputModes.Margin, 20m, null,
                    1m, PricingRoundingModes.Nearest, cost));
            result.EnsureSuccessStatusCode();
        }
        async Task Publish()
        {
            using var result = await pricing.PostAsJsonAsync("/api/commerce/v1/pricing/publish",
                new PublishPricesRequest([product]));
            result.EnsureSuccessStatusCode();
        }
        async Task<Auraly.Api.PriceSegmentSummary> Create(string name, bool automatic)
        {
            using var result = await pricing.PostAsJsonAsync("/api/commerce/v1/pricing/segments",
                new Auraly.Api.SavePriceSegmentRequest(name, "TieredProductPrice", null,
                    [new(product, 0m, 1m, 50m, automatic, PriceInputModes.Margin),
                     new(product, 0m, 5m, 25m, false, PriceInputModes.Margin)]));
            Assert.True(result.IsSuccessStatusCode,
                $"Crear canal {name}: {(int)result.StatusCode} {await result.Content.ReadAsStringAsync()}");
            return (await result.Content.ReadFromJsonAsync<Auraly.Api.PriceSegmentSummary>())!;
        }
        async Task<Auraly.Api.PriceSegmentItem[]> Items(Guid id) =>
            (await pricing.GetFromJsonAsync<Auraly.Api.PriceSegmentItem[]>(
                $"/api/commerce/v1/pricing/segments/{id:D}/items"))!;
        await Prepare(3_000m);
        await Publish();
        var channel = await Create($"Marcar todos {Guid.NewGuid():N}", true);
        var other = await Create($"Precios fijos {Guid.NewGuid():N}", false);
        var before = await Items(channel.Id);
        Assert.Equal(new[] { true, false }, before.Select(item => item.AutoUpdatePrice));
        var settingsUrl = $"/api/commerce/v1/pricing/segments/{channel.Id:D}/settings";
        using (var forbidden = fixture.CreateAdminClient("pricing.segments.read"))
        using (var result = await forbidden.PutAsJsonAsync(settingsUrl,
            new Auraly.Api.SavePriceChannelSettingsRequest(channel.Name, channel.Strategy, null, true)))
            Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        using (var enabled = await pricing.PutAsJsonAsync(settingsUrl,
            new Auraly.Api.SavePriceChannelSettingsRequest(channel.Name, channel.Strategy, null, true)))
        {
            enabled.EnsureSuccessStatusCode();
            var response = await enabled.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            Assert.True(response.GetProperty("autoUpdatePrice").GetBoolean());
        }
        var selected = await Items(channel.Id);
        Assert.All(selected, item => Assert.True(item.AutoUpdatePrice));
        Assert.Equal(before.Select(item => (item.Amount, item.TargetMarginPercent)),
            selected.Select(item => (item.Amount, item.TargetMarginPercent)));
        await Prepare(6_000m);
        Assert.Equal(before.Select(item => item.Amount), (await Items(channel.Id)).Select(item => item.Amount));
        await Publish();
        Assert.Equal(new[] { 12_000m, 8_000m }, (await Items(channel.Id)).Select(item => item.Amount));
        Assert.Equal(new decimal?[] { 50m, 25m }, (await Items(channel.Id)).Select(item => item.TargetMarginPercent));
        Assert.Equal(new[] { 6_000m, 4_000m }, (await Items(other.Id)).Select(item => item.Amount));
        // One scale can opt out after selecting all; its margin and fixed amount remain intact.
        using (var exception = await pricing.PutAsJsonAsync(settingsUrl,
            new Auraly.Api.SavePriceChannelSettingsRequest(channel.Name, channel.Strategy, null, true,
                [new(product, 5m, false)])))
            exception.EnsureSuccessStatusCode();
        await Prepare(9_000m);
        await Publish();
        Assert.Equal(new[] { true, false }, (await Items(channel.Id)).Select(item => item.AutoUpdatePrice));
        Assert.Equal(new[] { 18_000m, 8_000m }, (await Items(channel.Id)).Select(item => item.Amount));
        using (var individual = await pricing.PutAsJsonAsync(settingsUrl,
            new Auraly.Api.SavePriceChannelSettingsRequest(channel.Name, channel.Strategy, null, null,
                [new(product, 1m, false)])))
            individual.EnsureSuccessStatusCode();
        Assert.All(await Items(channel.Id), item => Assert.False(item.AutoUpdatePrice));
        using (var disabled = await pricing.PutAsJsonAsync(settingsUrl,
            new Auraly.Api.SavePriceChannelSettingsRequest(channel.Name, channel.Strategy, null, false)))
            disabled.EnsureSuccessStatusCode();
        // Repeating the explicit selection does not create another tier/version.
        using (var replay = await pricing.PutAsJsonAsync(settingsUrl,
            new Auraly.Api.SavePriceChannelSettingsRequest(channel.Name, channel.Strategy, null, false)))
            replay.EnsureSuccessStatusCode();
        await Prepare(12_000m);
        await Publish();
        Assert.All(await Items(channel.Id), item => Assert.False(item.AutoUpdatePrice));
        Assert.Equal(new[] { 18_000m, 8_000m }, (await Items(channel.Id)).Select(item => item.Amount));
        Assert.Equal(5, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.PriceChannelItems WHERE PriceChannelId=@ChannelId AND ProductId=@Product",
            product, new SqlParameter("@ChannelId", channel.Id)));

        using (var duplicate = await pricing.PutAsJsonAsync(settingsUrl,
            new Auraly.Api.SavePriceChannelSettingsRequest("No se debe guardar", channel.Strategy, null, true,
                NewItems: [new(product, 20_000m, 5m), new(product, 21_000m, 10m)])))
            Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal(new[] { 1m, 5m }, (await Items(channel.Id)).Select(item => item.MinimumQuantity));
        Assert.All(await Items(channel.Id), item => Assert.False(item.AutoUpdatePrice));

        using (var invalid = await pricing.PutAsJsonAsync(settingsUrl,
            new Auraly.Api.SavePriceChannelSettingsRequest(channel.Name, channel.Strategy, null,
                NewItems: [new(product, 20_000m, 10m), new(product, 21_000m, 10m)])))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        using (var added = await pricing.PutAsJsonAsync(settingsUrl,
            new Auraly.Api.SavePriceChannelSettingsRequest(channel.Name, channel.Strategy, null,
                NewItems: [new(product, 20_000m, 10m), new(product, 0m, 15m, 20m, true, PriceInputModes.Margin)])))
        {
            Assert.True(added.IsSuccessStatusCode, await added.Content.ReadAsStringAsync());
            var response = await added.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            Assert.Equal(4, response.GetProperty("productCount").GetInt32());
            Assert.Equal(2, response.GetProperty("addedItems").GetArrayLength());
            Assert.All(response.GetProperty("addedItems").EnumerateArray(),
                item => Assert.Equal(12_000m, item.GetProperty("costBasisAmount").GetDecimal()));
        }
        var afterAdding = await Items(channel.Id);
        Assert.Equal(new[] { 1m, 5m, 10m, 15m }, afterAdding.Select(item => item.MinimumQuantity));
        Assert.Equal(new[] { 18_000m, 8_000m, 20_000m, 15_000m }, afterAdding.Select(item => item.Amount));
        Assert.Equal(new[] { false, false, false, true }, afterAdding.Select(item => item.AutoUpdatePrice));
        using (var conflictingEdit = await pricing.PutAsJsonAsync(settingsUrl,
            new Auraly.Api.SavePriceChannelSettingsRequest(channel.Name, channel.Strategy, null,
                NewItems: [new(product, 25_000m, 15m)],
                RetiredItems: [new(product, 10m)])))
            Assert.Equal(HttpStatusCode.Conflict, conflictingEdit.StatusCode);
        Assert.Equal(afterAdding, await Items(channel.Id));

        using var settingsEditor = fixture.CreateAdminClient("pricing.segments.read", "pricing.segments.manage");
        using (var edited = await settingsEditor.PutAsJsonAsync(settingsUrl,
            new Auraly.Api.SavePriceChannelSettingsRequest(channel.Name, channel.Strategy, null, true,
                NewItems: [new(product, 21_000m, 2m), new(product, 22_000m, 10m)],
                RetiredItems: [new(product, 1m), new(product, 5m), new(product, 10m)])))
        {
            Assert.True(edited.IsSuccessStatusCode, await edited.Content.ReadAsStringAsync());
            var response = await edited.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            Assert.Equal(3, response.GetProperty("productCount").GetInt32());
            Assert.All(response.GetProperty("addedItems").EnumerateArray(),
                item => Assert.Equal(System.Text.Json.JsonValueKind.Null, item.GetProperty("costBasisAmount").ValueKind));
        }
        var afterEditing = await Items(channel.Id);
        Assert.Equal(new[] { 2m, 10m, 15m }, afterEditing.Select(item => item.MinimumQuantity));
        Assert.Equal(new[] { 21_000m, 22_000m, 15_000m }, afterEditing.Select(item => item.Amount));
        Assert.Equal(new[] { false, false, true }, afterEditing.Select(item => item.AutoUpdatePrice));

        using var staleEdit = await pricing.PutAsJsonAsync(settingsUrl,
            new Auraly.Api.SavePriceChannelSettingsRequest(channel.Name, channel.Strategy, null,
                RetiredItems: [new(product, 1m), new(product, 2m)]));
        Assert.Equal(HttpStatusCode.Conflict, staleEdit.StatusCode);
        Assert.Equal(afterEditing, await Items(channel.Id));
    }

    [Fact]
    public async Task Channel_sync_requires_margins_and_rejects_other_strategies_without_partial_changes()
    {
        await using var tenantAccess = await GrantTenantBusinessAccessAsync();
        var product = Guid.NewGuid();
        await SeedProductAsync(product, $"79{Random.Shared.NextInt64(10_000_000_000, 99_999_999_999)}", 10_000m);
        await fixture.EnsureAdminAccessToTenantBusinessesAsync();
        using var pricing = fixture.CreateAdminClient("pricing.segments.read", "pricing.segments.manage");
        using var created = await pricing.PostAsJsonAsync("/api/commerce/v1/pricing/segments",
            new Auraly.Api.SavePriceSegmentRequest($"Sin costo {Guid.NewGuid():N}", "TieredProductPrice", null,
                [new(product, 10_000m, 1m)]));
        created.EnsureSuccessStatusCode();
        var channel = (await created.Content.ReadFromJsonAsync<Auraly.Api.PriceSegmentSummary>())!;
        var url = $"/api/commerce/v1/pricing/segments/{channel.Id:D}/settings";
        using (var invalid = await pricing.PutAsJsonAsync(url,
            new Auraly.Api.SavePriceChannelSettingsRequest("No debe guardarse", channel.Strategy, null, true)))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using (var invalid = await pricing.PutAsJsonAsync(url,
            new Auraly.Api.SavePriceChannelSettingsRequest("No debe guardarse", "PercentageOverBasePrice", 10m, false)))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using (var invalidTarget = await pricing.PutAsJsonAsync(url,
            new Auraly.Api.SavePriceChannelSettingsRequest("No debe guardarse", channel.Strategy, null, null,
                [new(Guid.NewGuid(), 1m, false)])))
            Assert.Equal(HttpStatusCode.BadRequest, invalidTarget.StatusCode);
        using (var excludedMissingMargin = await pricing.PutAsJsonAsync(url,
            new Auraly.Api.SavePriceChannelSettingsRequest(channel.Name, channel.Strategy, null, true,
                [new(product, 1m, false)])))
            excludedMissingMargin.EnsureSuccessStatusCode();
        var stored = Assert.Single((await pricing.GetFromJsonAsync<Auraly.Api.PriceSegmentSummary[]>(
            "/api/commerce/v1/pricing/segments"))!, item => item.Id == channel.Id);
        Assert.Equal(channel.Name, stored.Name);
        Assert.Equal(channel.Strategy, stored.Strategy);
        var tiers = await pricing.GetFromJsonAsync<Auraly.Api.PriceSegmentItem[]>(
            $"/api/commerce/v1/pricing/segments/{channel.Id:D}/items");
        Assert.False(Assert.Single(tiers!).AutoUpdatePrice);
        Assert.Equal(10_000m, tiers![0].Amount);
    }

    [Fact]
    public async Task Publishing_twenty_products_updates_all_automatic_channel_prices_in_one_batch()
    {
        await using var tenantAccess = await GrantTenantBusinessAccessAsync();
        var products = new List<Guid>();
        for (var index = 0; index < 20; index++)
        {
            var productId = Guid.NewGuid();
            products.Add(productId);
            await SeedProductAsync(productId,
                $"79{Random.Shared.NextInt64(10_000_000_000, 99_999_999_999)}",
                4_000m);
            await using var connection = new SqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using var update = new SqlCommand("""
                UPDATE dbo.ProductPrices SET CostBasisAmount=@Cost,
                  EffectiveMarginPercent=20
                WHERE BusinessId=@BusinessId AND ProductId=@ProductId AND IsActive=1;
                """, connection);
            update.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            update.Parameters.AddWithValue("@ProductId", productId);
            update.Parameters.AddWithValue("@Cost", 1_000m * (index + 1));
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
        }

        await fixture.EnsureAdminAccessToTenantBusinessesAsync();
        using var pricing = fixture.CreateAdminClient(
            PricingPermissionCodes.Read, PricingPermissionCodes.ReadCostBasis,
            PricingPermissionCodes.PreparePrices, PricingPermissionCodes.PublishPrices,
            PricingPermissionCodes.BulkPublish,
            "pricing.segments.read", "pricing.segments.manage");
        using var created = await pricing.PostAsJsonAsync(
            "/api/commerce/v1/pricing/segments",
            new Auraly.Api.SavePriceSegmentRequest(
                $"Bulk {Guid.NewGuid():N}", "TieredProductPrice", null,
                products.Select((productId, index) =>
                    new Auraly.Api.CreatePriceSegmentItemRequest(productId, 0m, 1m,
                        50m, true, PriceInputModes.Margin)).ToArray()));
        created.EnsureSuccessStatusCode();
        var channel = (await created.Content.ReadFromJsonAsync<
            Auraly.Api.PriceSegmentSummary>())!;

        foreach (var (productId, index) in products.Select((id, at) => (id, at)))
        {
            using var prepared = await pricing.PutAsJsonAsync(
                $"/api/commerce/v1/pricing/products/{productId:D}/prepared-price",
                new PublishProductPriceRequest(PriceInputModes.Margin, 20m,
                    null, 1m, PricingRoundingModes.Nearest, 2_000m * (index + 1)));
            prepared.EnsureSuccessStatusCode();
        }

        using var published = await pricing.PostAsJsonAsync(
            "/api/commerce/v1/pricing/publish", new PublishPricesRequest(products));
        published.EnsureSuccessStatusCode();
        var result = (await published.Content.ReadFromJsonAsync<PublishPricesResult>())!;
        Assert.Equal(20, result.Items.Count);
        foreach (var (productId, index) in products.Select((id, at) => (id, at)))
        {
            Assert.Equal(2_500m * (index + 1), await ScalarAsync<decimal>(
                "SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Product AND BusinessId=@Business AND IsActive=1",
                productId));
            Assert.Equal(4_000m * (index + 1), await ScalarAsync<decimal>(
                "SELECT Amount FROM dbo.PriceChannelItems WHERE PriceChannelId=@ChannelId AND ProductId=@Product AND IsActive=1",
                productId, new SqlParameter("@ChannelId", channel.Id)));
        }
    }

    [Fact]
    public async Task A_channel_recalculation_failure_rolls_back_the_whole_price_batch()
    {
        await using var tenantAccess = await GrantTenantBusinessAccessAsync();
        var products = new[] { Guid.NewGuid(), Guid.NewGuid() };
        foreach (var productId in products)
        {
            await SeedProductAsync(productId,
                $"79{Random.Shared.NextInt64(10_000_000_000, 99_999_999_999)}",
                4_000m);
            await using var connection = new SqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using var update = new SqlCommand("""
                UPDATE dbo.ProductPrices SET CostBasisAmount=1000,
                  EffectiveMarginPercent=20
                WHERE BusinessId=@BusinessId AND ProductId=@ProductId AND IsActive=1;
                """, connection);
            update.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            update.Parameters.AddWithValue("@ProductId", productId);
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
        }
        await fixture.EnsureAdminAccessToTenantBusinessesAsync();
        using var pricing = fixture.CreateAdminClient(
            PricingPermissionCodes.Read, PricingPermissionCodes.ReadCostBasis,
            PricingPermissionCodes.PreparePrices, PricingPermissionCodes.PublishPrices,
            PricingPermissionCodes.BulkPublish,
            "pricing.segments.read", "pricing.segments.manage");
        using var created = await pricing.PostAsJsonAsync(
            "/api/commerce/v1/pricing/segments",
            new Auraly.Api.SavePriceSegmentRequest(
                $"Rollback {Guid.NewGuid():N}", "TieredProductPrice", null,
                products.Select(productId =>
                    new Auraly.Api.CreatePriceSegmentItemRequest(productId, 0m, 1m,
                        50m, true, PriceInputModes.Margin)).ToArray()));
        created.EnsureSuccessStatusCode();
        var channel = (await created.Content.ReadFromJsonAsync<
            Auraly.Api.PriceSegmentSummary>())!;

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var update = new SqlCommand("""
                UPDATE dbo.PriceChannelItems SET TargetMarginPercent=99.999999
                WHERE PriceChannelId=@ChannelId AND ProductId=@ProductId AND IsActive=1;
                """, connection);
            update.Parameters.AddWithValue("@ChannelId", channel.Id);
            update.Parameters.AddWithValue("@ProductId", products[1]);
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
        }

        foreach (var (productId, cost) in new[]
                 { (products[0], 2_000m), (products[1], 1_000_000_000m) })
        {
            using var prepared = await pricing.PutAsJsonAsync(
                $"/api/commerce/v1/pricing/products/{productId:D}/prepared-price",
                new PublishProductPriceRequest(PriceInputModes.Margin, 20m,
                    null, 1m, PricingRoundingModes.Nearest, cost));
            prepared.EnsureSuccessStatusCode();
        }
        using var published = await pricing.PostAsJsonAsync(
            "/api/commerce/v1/pricing/publish", new PublishPricesRequest(products));
        Assert.Equal(HttpStatusCode.Conflict, published.StatusCode);
        foreach (var productId in products)
        {
            Assert.Equal(4_000m, await ScalarAsync<decimal>(
                "SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Product AND BusinessId=@Business AND IsActive=1",
                productId));
            Assert.Equal(0, await ScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.PricePublicationAudits WHERE ProductId=@Product AND BusinessId=@Business",
                productId));
            Assert.Equal(2_000m, await ScalarAsync<decimal>(
                "SELECT Amount FROM dbo.PriceChannelItems WHERE PriceChannelId=@ChannelId AND ProductId=@Product AND IsActive=1",
                productId, new SqlParameter("@ChannelId", channel.Id)));
        }
    }

    [Fact]
    public async Task Goods_receipt_preparation_never_changes_the_price_downloaded_by_a_box_until_publication()
    {
        fixture.DrainSynchronizationMessages();
        var productId = Guid.NewGuid();
        var barcode = $"79{Random.Shared.NextInt64(10_000_000_000, 99_999_999_999)}";
        await SeedProductAsync(productId, barcode, 10_000m, 20m);
        var sqlitePath = Path.Combine(
            Path.GetTempPath(), $"auraly-receipt-price-{Guid.NewGuid():N}.db");

        try
        {
            var local = new PosCatalogStore($"Data Source={sqlitePath}");
            var sync = new PosCatalogSynchronizer(
                fixture.CreateClient(), local,
                new PosDeviceCredentials(fixture.DeviceId, ServerSliceFixture.DeviceSecret),
                new PosOperationalScope(fixture.BusinessId, fixture.WarehouseId));
            await sync.SynchronizeAsync();
            Assert.Equal(10_000m, (await local.CaptureAsync(barcode))!.Product.UnitPrice);

            await ConfirmReceiptAsync(productId, 8_500m);
            await sync.SynchronizeAsync();
            Assert.Equal(10_000m, (await local.CaptureAsync(barcode))!.Product.UnitPrice);
            Assert.Equal(1, await ScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.ProductPrices WHERE ProductId=@Product AND Amount=10000 AND IsActive=1",
                productId));
            Assert.Equal(1, await ScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.ProductPricePreparations WHERE ProductId=@Product AND PreparedAmount=10625 AND Status=N'Pending'",
                productId));

            using var pricing = fixture.CreateAdminClient(
                PricingPermissionCodes.Read, PricingPermissionCodes.ReadCostBasis,
                PricingPermissionCodes.ReviewProposals, PricingPermissionCodes.PublishPrices);
            var pending = await pricing.GetFromJsonAsync<PriceRevisionPage>(
                "/api/commerce/v1/pricing/proposals?page=1&pageSize=100&status=PendingReview");
            var proposal = Assert.Single(pending!.Items.Where(item => item.ProductId == productId));
            using (var review = await pricing.PutAsJsonAsync(
                       $"/api/commerce/v1/pricing/proposals/{proposal.ProposalId:D}",
                       new ReviewPriceProposalRequest(
                           PriceInputModes.Margin, 20m, null, 1m,
                           PricingRoundingModes.Nearest, proposal.ConcurrencyToken)))
                review.EnsureSuccessStatusCode();
            var approved = await pricing.GetFromJsonAsync<PriceRevisionPage>(
                "/api/commerce/v1/pricing/proposals?page=1&pageSize=100&status=Approved");
            var reviewed = Assert.Single(approved!.Items.Where(item => item.ProductId == productId));
            using (var publication = await pricing.PostAsJsonAsync(
                       "/api/commerce/v1/pricing/publish",
                       new PublishPricesRequest([reviewed.ProductId])))
                publication.EnsureSuccessStatusCode();

            await sync.SynchronizeAsync();
            Assert.Equal(10_625m, (await local.CaptureAsync(barcode))!.Product.UnitPrice);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(sqlitePath)) File.Delete(sqlitePath);
        }
    }

    [Fact]
    public async Task Receipt_price_publication_updates_channel_tier_and_enrolled_box_together()
    {
        await using var tenantAccess = await GrantTenantBusinessAccessAsync();
        var productId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var partyId = Guid.NewGuid();
        var barcode = $"79{Random.Shared.NextInt64(10_000_000_000, 99_999_999_999)}";
        await SeedProductAsync(productId, barcode, 10_000m, 20m);
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var seed = new SqlCommand("""
                UPDATE dbo.ProductPrices SET CostBasisAmount=8000,EffectiveMarginPercent=20
                WHERE ProductId=@ProductId AND BusinessId=@BusinessId AND IsActive=1;
                INSERT dbo.Parties(PartyId,TenantId,PartyType,DisplayName,
                    CompletionStatus,IsActive,CreatedBy,CreatedAt)
                VALUES(@PartyId,@TenantId,N'NaturalPerson',N'Cliente prueba canal',
                    N'Incomplete',1,@UserId,SYSDATETIMEOFFSET());
                INSERT dbo.Customers(CustomerId,PartyId,TenantId,IsActive,CreatedBy,CreatedAt)
                VALUES(@CustomerId,@PartyId,@TenantId,1,@UserId,SYSDATETIMEOFFSET());
                """, connection);
            seed.Parameters.AddWithValue("@ProductId", productId);
            seed.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            seed.Parameters.AddWithValue("@PartyId", partyId);
            seed.Parameters.AddWithValue("@CustomerId", customerId);
            seed.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            seed.Parameters.AddWithValue("@UserId", fixture.UserId);
            await seed.ExecuteNonQueryAsync();
        }

        await fixture.EnsureAdminAccessToTenantBusinessesAsync();
        using var pricing = fixture.CreateAdminClient(
            PricingPermissionCodes.Read, PricingPermissionCodes.ReadCostBasis,
            PricingPermissionCodes.ReviewProposals, PricingPermissionCodes.PublishPrices,
            PricingPermissionCodes.PreparePrices,
            "pricing.segments.read", "pricing.segments.manage");
        using var created = await pricing.PostAsJsonAsync(
            "/api/commerce/v1/pricing/segments",
            new Auraly.Api.SavePriceSegmentRequest(
                $"Receipt box {Guid.NewGuid():N}", "TieredProductPrice", null,
                [new Auraly.Api.CreatePriceSegmentItemRequest(
                    productId, 0m, 1m, 50m, true, PriceInputModes.Margin),
                 new Auraly.Api.CreatePriceSegmentItemRequest(
                    productId, 12_000m, 3m, null, false, PriceInputModes.SalePrice)]));
        created.EnsureSuccessStatusCode();
        var channel = (await created.Content.ReadFromJsonAsync<Auraly.Api.PriceSegmentSummary>())!;
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var assign = new SqlCommand("""
                INSERT dbo.CustomerPricingSettings(CustomerId,PriceChannelId,UpdatedBy,UpdatedAt)
                VALUES(@CustomerId,@ChannelId,@UserId,SYSDATETIMEOFFSET());
                """, connection);
            assign.Parameters.AddWithValue("@CustomerId", customerId);
            assign.Parameters.AddWithValue("@ChannelId", channel.Id);
            assign.Parameters.AddWithValue("@UserId", fixture.UserId);
            await assign.ExecuteNonQueryAsync();
        }

        var sqlitePath = Path.Combine(Path.GetTempPath(),
            $"auraly-receipt-channel-box-{Guid.NewGuid():N}.db");
        try
        {
            var local = new PosCatalogStore($"Data Source={sqlitePath}");
            var events = new Auraly.Pos.Edge.Host.PosSynchronizationEventLog(TimeProvider.System);
            using var server = fixture.CreateClient();
            var sync = new PosCatalogSynchronizer(server, local,
                new PosDeviceCredentials(fixture.DeviceId, ServerSliceFixture.DeviceSecret),
                new PosOperationalScope(fixture.BusinessId, fixture.WarehouseId), events);
            await sync.SynchronizeAsync();
            Assert.Equal(10_000m, (await local.CaptureAsync(barcode))!.Product.UnitPrice);
            Assert.Equal(16_000m, (await local.ResolvePriceAsync(productId, customerId, 1m)).Amount);
            Assert.Equal(12_000m, (await local.ResolvePriceAsync(productId, customerId, 3m)).Amount);

            await ConfirmReceiptAsync(productId, 8_500m);
            await sync.SynchronizeAsync();
            Assert.Equal(10_000m, (await local.CaptureAsync(barcode))!.Product.UnitPrice);
            Assert.Equal(16_000m, (await local.ResolvePriceAsync(productId, customerId, 1m)).Amount);
            Assert.Equal(16_000m, await ScalarAsync<decimal>(
                "SELECT Amount FROM dbo.PriceChannelItems WHERE PriceChannelId=@ChannelId AND ProductId=@Product AND MinimumQuantity=1 AND IsActive=1",
                productId, new SqlParameter("@ChannelId", channel.Id)));
            Assert.Equal(10_625m, await ScalarAsync<decimal>(
                "SELECT PreparedAmount FROM dbo.ProductPricePreparations WHERE ProductId=@Product AND Status=N'Pending' AND PreparationOrigin=N'GoodsReceipt'",
                productId));

            var pending = await pricing.GetFromJsonAsync<PriceRevisionPage>(
                "/api/commerce/v1/pricing/proposals?page=1&pageSize=100&status=PendingReview");
            var proposal = Assert.Single(pending!.Items.Where(item => item.ProductId == productId));
            using (var review = await pricing.PutAsJsonAsync(
                       $"/api/commerce/v1/pricing/proposals/{proposal.ProposalId:D}",
                       new ReviewPriceProposalRequest(
                           PriceInputModes.Margin, 20m, null, 1m,
                           PricingRoundingModes.Nearest, proposal.ConcurrencyToken)))
                review.EnsureSuccessStatusCode();
            using (var publication = await pricing.PostAsJsonAsync(
                       "/api/commerce/v1/pricing/publish",
                       new PublishPricesRequest([productId])))
                publication.EnsureSuccessStatusCode();

            Assert.Equal(10_625m, await ScalarAsync<decimal>(
                "SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Product AND BusinessId=@Business AND IsActive=1",
                productId));
            Assert.Equal(17_000m, await ScalarAsync<decimal>(
                "SELECT Amount FROM dbo.PriceChannelItems WHERE PriceChannelId=@ChannelId AND ProductId=@Product AND MinimumQuantity=1 AND IsActive=1",
                productId, new SqlParameter("@ChannelId", channel.Id)));
            Assert.Equal(12_000m, await ScalarAsync<decimal>(
                "SELECT Amount FROM dbo.PriceChannelItems WHERE PriceChannelId=@ChannelId AND ProductId=@Product AND MinimumQuantity=3 AND IsActive=1",
                productId, new SqlParameter("@ChannelId", channel.Id)));

            // The enrolled box still has its previous snapshot until it synchronizes.
            Assert.Equal(10_000m, (await local.CaptureAsync(barcode))!.Product.UnitPrice);
            Assert.Equal(16_000m, (await local.ResolvePriceAsync(productId, customerId, 1m)).Amount);
            await sync.SynchronizeAsync();
            await sync.SynchronizeConfigurationAsync();
            Assert.Equal(10_625m, (await local.CaptureAsync(barcode))!.Product.UnitPrice);
            Assert.Equal(17_000m, (await local.ResolvePriceAsync(productId, customerId, 1m)).Amount);
            Assert.Equal(12_000m, (await local.ResolvePriceAsync(productId, customerId, 3m)).Amount);
            var tierEvent = Assert.Single(events.Read(250).Where(value =>
                value.ProductId == productId && value.NewPrice == 17_000m));
            Assert.Equal(16_000m, tierEvent.PreviousPrice);
            Assert.DoesNotContain(productId.ToString("D"), tierEvent.Title, StringComparison.Ordinal);
            Assert.DoesNotContain(events.Read(250), value => value.ProductId == productId && value.NewPrice == 12_000m);
            await sync.SynchronizeConfigurationAsync();
            Assert.Single(events.Read(250).Where(value => value.ProductId == productId && value.NewPrice == 17_000m));

            async Task AssertScales(decimal publicPrice, decimal firstScale)
            {
                foreach (var quantity in new[] { .5m, 1m, 2.999m, 3m, 3.001m, 10m })
                    Assert.Equal(quantity < 1 ? publicPrice : quantity < 3 ? firstScale : 12_000m,
                        (await local.ResolvePriceAsync(productId, customerId, quantity)).Amount);
            }
            async Task PrepareAndPublish(decimal cost)
            {
                using var prepared = await pricing.PutAsJsonAsync(
                    $"/api/commerce/v1/pricing/products/{productId:D}/prepared-price",
                    new PublishProductPriceRequest(PriceInputModes.Margin, 20m, null,
                        1m, PricingRoundingModes.Nearest, cost));
                prepared.EnsureSuccessStatusCode();
                using var published = await pricing.PostAsJsonAsync(
                    "/api/commerce/v1/pricing/publish", new PublishPricesRequest([productId]));
                published.EnsureSuccessStatusCode();
            }
            await AssertScales(10_625m, 17_000m);
            // Editing a synchronized final price captures its new margin: 60%.
            using (var edited = await pricing.PutAsJsonAsync(
                       $"/api/commerce/v1/pricing/segments/{channel.Id:D}/items/{productId:D}",
                       new Auraly.Api.SavePriceSegmentItemRequest(21_250m, 1m, null,
                           true, PriceInputModes.SalePrice)))
                edited.EnsureSuccessStatusCode();
            var editedItems = (await pricing.GetFromJsonAsync<Auraly.Api.PriceSegmentItem[]>(
                $"/api/commerce/v1/pricing/segments/{channel.Id:D}/items"))!;
            Assert.Equal(60m, Assert.Single(editedItems, item => item.MinimumQuantity == 1).TargetMarginPercent);
            await AssertScales(10_625m, 17_000m); // The box still has its last snapshot.
            await sync.SynchronizeConfigurationAsync();
            await AssertScales(10_625m, 21_250m);
            using (var pendingCost = await pricing.PutAsJsonAsync(
                       $"/api/commerce/v1/pricing/products/{productId:D}/prepared-price",
                       new PublishProductPriceRequest(PriceInputModes.Margin, 20m, null,
                           1m, PricingRoundingModes.Nearest, 10_000m)))
                pendingCost.EnsureSuccessStatusCode();
            await sync.SynchronizeAsync();
            await sync.SynchronizeConfigurationAsync();
            await AssertScales(10_625m, 21_250m); // Preparation cannot reprice the box.
            using (var published = await pricing.PostAsJsonAsync(
                       "/api/commerce/v1/pricing/publish", new PublishPricesRequest([productId])))
                published.EnsureSuccessStatusCode();
            await sync.SynchronizeAsync();
            await sync.SynchronizeConfigurationAsync();
            await AssertScales(12_500m, 25_000m);
            await PrepareAndPublish(8_500m); // A cost decrease keeps the same 60% margin.
            await sync.SynchronizeAsync();
            await sync.SynchronizeConfigurationAsync();
            await AssertScales(10_625m, 21_250m);
            using (var disabled = await pricing.PutAsJsonAsync(
                       $"/api/commerce/v1/pricing/segments/{channel.Id:D}/settings",
                       new Auraly.Api.SavePriceChannelSettingsRequest(channel.Name, channel.Strategy, null, false)))
                disabled.EnsureSuccessStatusCode();
            await PrepareAndPublish(6_000m);
            await sync.SynchronizeAsync();
            await sync.SynchronizeConfigurationAsync();
            await AssertScales(7_500m, 21_250m);
            using (var enabled = await pricing.PutAsJsonAsync(
                       $"/api/commerce/v1/pricing/segments/{channel.Id:D}/settings",
                       new Auraly.Api.SavePriceChannelSettingsRequest(channel.Name, channel.Strategy, null, null,
                           [new(productId, 1m, true)])))
                enabled.EnsureSuccessStatusCode();
            await sync.SynchronizeConfigurationAsync();
            await AssertScales(7_500m, 21_250m); // Enabling alone does not publish a price.
            await PrepareAndPublish(7_000m);
            await sync.SynchronizeAsync();
            await sync.SynchronizeConfigurationAsync();
            await AssertScales(8_750m, 17_500m);
            await sync.SynchronizeAsync();
            await sync.SynchronizeConfigurationAsync();
            await AssertScales(8_750m, 17_500m); // Replay retains the same scales.
            var aggregate = await local.ResolvePricesAsync(
                [new("first", productId, 2m), new("second", productId, 1m)], customerId);
            Assert.All(aggregate.Values, price => Assert.Equal(12_000m, price.Amount));
            var independent = await local.ResolvePricesAsync(
                [new("first", productId, 2m), new("second", productId, 1m)], customerId, independentLines: true);
            // Independent promotion evaluation still shares the product's channel quantity.
            Assert.All(independent.Values, price => Assert.Equal(12_000m, price.Amount));
            var reduced = await local.ResolvePricesAsync([new("first", productId, 2m)], customerId);
            Assert.Equal(17_500m, reduced["first"].Amount);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var path in new[] { sqlitePath, sqlitePath + "-wal", sqlitePath + "-shm" })
                if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task Last_preparation_wins_in_both_receipt_and_product_directions_and_kardex_preserves_the_replaced_values()
    {
        fixture.DrainSynchronizationMessages();
        var productId = Guid.NewGuid();
        await SeedProductAsync(productId,
            $"79{Random.Shared.NextInt64(10_000_000_000, 99_999_999_999)}", 10_000m, 20m);

        await ConfirmReceiptAsync(productId, 8_000m);
        Assert.Equal(10_000m, await ScalarAsync<decimal>(
            "SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Product AND IsActive=1", productId));
        Assert.Equal(10_000m, await ScalarAsync<decimal>(
            "SELECT PreparedAmount FROM dbo.ProductPricePreparations WHERE ProductId=@Product AND Status=N'Pending'", productId));

        using var pricing = fixture.CreateAdminClient(
            PricingPermissionCodes.Read, PricingPermissionCodes.ReadCostBasis,
            PricingPermissionCodes.PreparePrices, PricingPermissionCodes.PublishPrices,
            PricingPermissionCodes.ReadHistory);
        using (var productPreparation = await pricing.PutAsJsonAsync(
                   $"/api/commerce/v1/pricing/products/{productId:D}/prepared-price",
                   new PublishProductPriceRequest(
                       PriceInputModes.Margin, 20m, null, 1m,
                       PricingRoundingModes.Nearest, 7_000m)))
            productPreparation.EnsureSuccessStatusCode();

        Assert.Equal(8_750m, await ScalarAsync<decimal>(
            "SELECT PreparedAmount FROM dbo.ProductPricePreparations WHERE ProductId=@Product AND Status=N'Pending' AND PreparationOrigin=N'Product'", productId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.ProductPricePreparations WHERE ProductId=@Product AND PreparationOrigin=N'GoodsReceipt' AND Status=N'Superseded'", productId));

        await ConfirmReceiptAsync(productId, 9_000m);
        Assert.Equal(11_250m, await ScalarAsync<decimal>(
            "SELECT PreparedAmount FROM dbo.ProductPricePreparations WHERE ProductId=@Product AND Status=N'Pending' AND PreparationOrigin=N'GoodsReceipt'", productId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.ProductPricePreparations WHERE ProductId=@Product AND PreparationOrigin=N'Product' AND Status=N'Superseded'", productId));
        Assert.Equal(10_000m, await ScalarAsync<decimal>(
            "SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Product AND IsActive=1", productId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.ProductPrices WHERE ProductId=@Product", productId));

        var pending = await pricing.GetFromJsonAsync<PriceRevisionPage>(
            "/api/commerce/v1/pricing/proposals?page=1&pageSize=100&status=Pending");
        var latest = Assert.Single(pending!.Items.Where(item => item.ProductId == productId));
        using var publicationResponse = await pricing.PostAsJsonAsync(
            "/api/commerce/v1/pricing/publish",
            new PublishPricesRequest([latest.ProductId]));
        publicationResponse.EnsureSuccessStatusCode();

        Assert.Equal(11_250m, await ScalarAsync<decimal>(
            "SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Product AND IsActive=1", productId));
        var history = await pricing.GetFromJsonAsync<ProductPriceHistoryPage>(
            $"/api/commerce/v1/pricing/products/{productId:D}/history?page=1&pageSize=5");
        Assert.NotNull(history);
        Assert.True(history!.TotalCount >= history.Items.Count);
        Assert.Contains(history.Items, item => item.ActivityType == "Preparation"
            && item.Origin == "GoodsReceipt" && item.PreparedAmount == 10_000m
            && item.Status == "Superseded");
        Assert.Contains(history.Items, item => item.ActivityType == "Preparation"
            && item.Origin == "Product" && item.PreparedAmount == 8_750m
            && item.Status == "Superseded");
        Assert.Contains(history.Items, item => item.ActivityType == "Preparation"
            && item.Origin == "GoodsReceipt" && item.PreparedAmount == 11_250m
            && item.Status == "Published");
        Assert.Contains(history.Items, item => item.ActivityType == "Publication"
            && item.PreparedAmount == 11_250m && item.Status == "Published");
    }

    [Fact]
    public async Task Published_price_reaches_only_its_site_when_isolated_and_all_site_boxes_when_prices_are_shared()
    {
        async Task<List<PosSynchronizationInvalidation>> ReadCatalogSignalsAsync(params Guid[] expectedBusinesses)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var signals = new List<PosSynchronizationInvalidation>();
            for (var attempt = 0; attempt < 20; attempt++)
            {
                signals.Add(await fixture.ReadSynchronizationMessageAsync(timeout.Token));
                signals.AddRange(fixture.DrainSynchronizationMessages());
                if (expectedBusinesses.All(business => signals.Any(signal => signal.Stream == "Catalog" && signal.BusinessId == business)))
                    return signals;
            }
            Assert.Fail("No llegaron las invalidaciones de catálogo esperadas dentro del lote acotado.");
            return signals;
        }
        fixture.DrainSynchronizationMessages();
        var productId = Guid.NewGuid();
        var barcode = $"79{Random.Shared.NextInt64(10_000_000_000, 99_999_999_999)}";
        await SeedProductAsync(productId, barcode, 10_000m, 20m);
        var otherBusinessId = Guid.NewGuid();
        var otherWarehouseId = Guid.NewGuid();
        var otherDeviceId = Guid.NewGuid();
        var otherDeviceSecret = $"Auraly-price-box-{Guid.NewGuid():N}";
        var otherCredential = PosDeviceCredentialHasher.Create(otherDeviceSecret);
        var independentChannelId = Guid.NewGuid();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE dbo.Businesses SET SharesProductPrices=0 WHERE BusinessId=@BusinessId;
                INSERT dbo.Businesses
                  (BusinessId,TenantId,Name,Description,Address,Phone,Email,Website,
                   TimeZone,SharesProductPrices,IsActive,CreatedAt)
                VALUES(@OtherBusinessId,@TenantId,N'Sede de prueba de precios',N'',N'',N'',N'',N'',
                       N'America/Bogota',0,1,SYSDATETIMEOFFSET());
                INSERT dbo.Warehouses
                  (WarehouseId,BusinessId,Code,Name,AllowNegativeStockSales,IsSystem,
                   UseForSales,UseForGoodsReceipts,IsInventoryVisible,PriceFormationCostBasis,
                   IsActive,CreatedAt)
                VALUES(@OtherWarehouseId,@OtherBusinessId,N'VEN',N'Bodega de venta',0,1,1,1,1,
                       N'LatestReceiptCost',1,SYSDATETIMEOFFSET());
                INSERT dbo.ProductPrices
                  (ProductPriceId,BusinessId,ProductId,Amount,PreparedAmount,CurrencyCode,
                   CostBasisType,CostBasisAmount,TargetMarginPercent,EffectiveMarginPercent,
                   InputMode,RoundingIncrement,RoundingMode,ValidFrom,IsActive,CreatedAt)
                VALUES(NEWID(),@OtherBusinessId,@ProductId,10000,10000,N'COP',N'Manual',8000,
                       20,20,N'Margin',1,N'Nearest',SYSDATETIMEOFFSET(),1,SYSDATETIMEOFFSET());
                INSERT dbo.EnrolledDevices
                  (DeviceId,TenantId,Name,CredentialSalt,CredentialHash,
                   CredentialIterations,IsActive,CreatedAt)
                VALUES(@OtherDeviceId,@TenantId,N'Caja sede B',@CredentialSalt,@CredentialHash,
                       @CredentialIterations,1,SYSDATETIMEOFFSET());
                DECLARE @Tier NVARCHAR(MAX)=(SELECT @ProductId ProductId, 1 MinimumQuantity,
                    16000 Amount, 50 TargetMarginPercent, CAST(1 AS BIT) AutoUpdatePrice FOR JSON PATH);
                EXEC dbo.PriceSegmentCreate @Id=@Channel, @BusinessId=@OtherBusinessId, @Code=N'ISOLATED-B',
                    @Name=N'Escalas exclusivas sede B', @Strategy=N'TieredProductPrice',
                    @ScopeKind='Independent', @IndependentBusinessId=@OtherBusinessId, @ItemsJson=@Tier;
                """;
            command.Parameters.AddWithValue("@Channel", independentChannelId);
            command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            command.Parameters.AddWithValue("@OtherBusinessId", otherBusinessId);
            command.Parameters.AddWithValue("@OtherWarehouseId", otherWarehouseId);
            command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            command.Parameters.AddWithValue("@ProductId", productId);
            command.Parameters.AddWithValue("@OtherDeviceId", otherDeviceId);
            command.Parameters.AddWithValue("@CredentialSalt", otherCredential.Salt);
            command.Parameters.AddWithValue("@CredentialHash", otherCredential.Hash);
            command.Parameters.AddWithValue("@CredentialIterations", otherCredential.Iterations);
            await command.ExecuteNonQueryAsync();
        }

        var firstPath = Path.Combine(Path.GetTempPath(), $"auraly-price-site-a-{Guid.NewGuid():N}.db");
        var secondPath = Path.Combine(Path.GetTempPath(), $"auraly-price-site-b-{Guid.NewGuid():N}.db");
        try
        {
            var firstBox = new PosCatalogStore($"Data Source={firstPath}");
            var secondBox = new PosCatalogStore($"Data Source={secondPath}");
            var firstSync = new PosCatalogSynchronizer(
                fixture.CreateClient(), firstBox,
                new PosDeviceCredentials(fixture.DeviceId, ServerSliceFixture.DeviceSecret),
                new PosOperationalScope(fixture.BusinessId, fixture.WarehouseId));
            var secondSync = new PosCatalogSynchronizer(
                fixture.CreateClient(), secondBox,
                new PosDeviceCredentials(otherDeviceId, otherDeviceSecret),
                new PosOperationalScope(otherBusinessId, otherWarehouseId));
            await firstSync.SynchronizeAsync();
            await secondSync.SynchronizeAsync();
            Assert.Equal(10_000m, (await firstBox.CaptureAsync(barcode))!.Product.UnitPrice);
            Assert.Equal(10_000m, (await secondBox.CaptureAsync(barcode))!.Product.UnitPrice);
            fixture.DrainSynchronizationMessages();

            using var pricing = fixture.CreateAdminClient(
                PricingPermissionCodes.Read, PricingPermissionCodes.ReadCostBasis,
                PricingPermissionCodes.PreparePrices, PricingPermissionCodes.PublishPrices);
            await PrepareAndPublishAsync(pricing, productId, 12_000m);
            var isolatedSignals = await ReadCatalogSignalsAsync(fixture.BusinessId);
            Assert.Contains(isolatedSignals, signal =>
                signal.Stream == "Catalog" && signal.BusinessId == fixture.BusinessId);
            Assert.DoesNotContain(isolatedSignals, signal =>
                signal.Stream == "Catalog" && signal.BusinessId == otherBusinessId);
            await firstSync.SynchronizeAsync();
            await secondSync.SynchronizeAsync();
            Assert.Equal(12_000m, (await firstBox.CaptureAsync(barcode))!.Product.UnitPrice);
            Assert.Equal(10_000m, (await secondBox.CaptureAsync(barcode))!.Product.UnitPrice);
            Assert.Equal(1, await ScalarAsync<int>("""
                SELECT COUNT(*) FROM dbo.PriceChannelItems WHERE PriceChannelId=@Channel
                AND ProductId=@Product AND Amount=16000 AND IsActive=1 AND AutoUpdatePrice=1
                """, productId, new SqlParameter("@Channel", independentChannelId)));

            await using (var connection = new SqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var share = connection.CreateCommand();
                share.CommandText = """
                    UPDATE dbo.PriceChannels SET IsActive=0 WHERE PriceChannelId=@Channel;
                    UPDATE dbo.Businesses SET SharesProductPrices=1 WHERE BusinessId IN(@BusinessId,@OtherBusinessId);
                    """;
                share.Parameters.AddWithValue("@Channel", independentChannelId);
                share.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
                share.Parameters.AddWithValue("@OtherBusinessId", otherBusinessId);
                await share.ExecuteNonQueryAsync();
            }

            fixture.DrainSynchronizationMessages();
            await PrepareAndPublishAsync(pricing, productId, 14_000m);
            var sharedSignals = await ReadCatalogSignalsAsync(fixture.BusinessId, otherBusinessId);
            Assert.Contains(sharedSignals, signal =>
                signal.Stream == "Catalog" && signal.BusinessId == fixture.BusinessId);
            Assert.Contains(sharedSignals, signal =>
                signal.Stream == "Catalog" && signal.BusinessId == otherBusinessId);
            await firstSync.SynchronizeAsync();
            await secondSync.SynchronizeAsync();
            Assert.Equal(14_000m, (await firstBox.CaptureAsync(barcode))!.Product.UnitPrice);
            Assert.Equal(14_000m, (await secondBox.CaptureAsync(barcode))!.Product.UnitPrice);
            Assert.Equal(1, await ScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.PricePublicationAudits WHERE ProductId=@Product AND BusinessId=@Business AND PublishedSalePrice=14000",
                productId));
            await using var verification = new SqlConnection(fixture.ConnectionString);
            await verification.OpenAsync();
            await using var verifyCommand = verification.CreateCommand();
            verifyCommand.CommandText = """
                SELECT COUNT(*) FROM dbo.PricePublicationAudits
                WHERE ProductId=@ProductId AND BusinessId=@OtherBusinessId AND PublishedSalePrice=14000;
                """;
            verifyCommand.Parameters.AddWithValue("@ProductId", productId);
            verifyCommand.Parameters.AddWithValue("@OtherBusinessId", otherBusinessId);
            Assert.Equal(1, Convert.ToInt32(await verifyCommand.ExecuteScalarAsync()));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(firstPath)) File.Delete(firstPath);
            if (File.Exists(secondPath)) File.Delete(secondPath);
            await using var cleanup = new SqlConnection(fixture.ConnectionString);
            await cleanup.OpenAsync();
            await using var command = cleanup.CreateCommand();
            command.CommandText = """
                UPDATE dbo.Businesses SET SharesProductPrices=0 WHERE BusinessId=@BusinessId;
                UPDATE dbo.Businesses SET SharesProductPrices=0,IsActive=0 WHERE BusinessId=@OtherBusinessId;
                UPDATE dbo.Warehouses SET IsActive=0 WHERE BusinessId=@OtherBusinessId;
                DELETE dbo.CatalogSyncSessions WHERE DeviceId=@OtherDeviceId;
                DELETE dbo.EnrolledDevices WHERE DeviceId=@OtherDeviceId;
                """;
            command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            command.Parameters.AddWithValue("@OtherBusinessId", otherBusinessId);
            command.Parameters.AddWithValue("@OtherDeviceId", otherDeviceId);
            await command.ExecuteNonQueryAsync();
        }
    }
    [Fact]
    public async Task Pricing_permissions_and_business_scope_are_enforced()
    {
        using var readOnly = fixture.CreateAdminClient(
            PricingPermissionCodes.Read, PricingPermissionCodes.ReadCostBasis);
        using var denied = await readOnly.PostAsJsonAsync(
            "/api/commerce/v1/pricing/publish", new PublishPricesRequest([]));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        using var withoutCosts = fixture.CreateAdminClient(PricingPermissionCodes.Read);
        using var hiddenCosts = await withoutCosts.GetAsync(
            "/api/commerce/v1/pricing/proposals?page=1&pageSize=20");
        Assert.Equal(HttpStatusCode.Forbidden, hiddenCosts.StatusCode);
    }

    private async Task SeedProductAsync(
        Guid productId,
        string barcode,
        decimal price,
        decimal? targetMarginPercent = null)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DECLARE @TaxProfileId UNIQUEIDENTIFIER=NEWID();
            INSERT dbo.TaxProfiles
              (TaxProfileId,TenantId,Code,Name,Rate,IsActive,CreatedAt)
            VALUES
              (@TaxProfileId,@TenantId,@TaxCode,N'Sin impuesto',0,1,SYSDATETIMEOFFSET());
            INSERT dbo.Products
              (ProductId,TenantId,ProductCode,Reference,Sku,Name,Description,
               BaseUnitCode,TaxProfileId,ManageStock,IsWeighable,IsActive,Source,
               Currency,CreatedAt)
            VALUES
              (@ProductId,@TenantId,@ProductCode,@ProductCode,@ProductCode,
               N'Producto pricing',N'Producto de prueba de publicacion',N'EA',
               @TaxProfileId,1,0,1,0,N'COP',SYSDATETIMEOFFSET());
            INSERT dbo.ProductBarcodes
              (ProductBarcodeId,TenantId,ProductId,Barcode,IsPrimary,IsActive,CreatedAt)
            VALUES
              (NEWID(),@TenantId,@ProductId,@Barcode,1,1,SYSDATETIMEOFFSET());
            INSERT dbo.ProductPrices
              (ProductPriceId,BusinessId,ProductId,Amount,CurrencyCode,ValidFrom,
               TargetMarginPercent,RoundingIncrement,RoundingMode,IsActive,CreatedAt)
            VALUES
              (NEWID(),@BusinessId,@ProductId,@Price,N'COP',SYSDATETIMEOFFSET(),
               @TargetMarginPercent,1,N'Nearest',1,SYSDATETIMEOFFSET());
            INSERT dbo.SupplierProducts
              (SupplierProductId,TenantId,ProductId,SupplierId,SupplierProductCode,IsPrimary,IsActive,CreatedAt)
            VALUES
              (NEWID(),@TenantId,@ProductId,@SupplierId,@ProductCode,1,1,SYSDATETIMEOFFSET());
            """;
        command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        command.Parameters.AddWithValue("@ProductId", productId);
        command.Parameters.AddWithValue("@SupplierId", fixture.SupplierId);
        command.Parameters.AddWithValue("@ProductCode", $"PR-{productId:N}");
        command.Parameters.AddWithValue("@TaxCode", $"T-{productId:N}"[..32]);
        command.Parameters.AddWithValue("@Barcode", barcode);
        command.Parameters.AddWithValue("@Price", price);
        command.Parameters.AddWithValue(
            "@TargetMarginPercent",
            targetMarginPercent is { } margin ? margin : DBNull.Value);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<Guid> ConfirmReceiptAsync(Guid productId, decimal unitCost)
    {
        var documentId = Guid.NewGuid();
        var receivedAt = new DateTimeOffset(2026, 9, 11, 9, 0, 0, TimeSpan.FromHours(-5));
        var receipt = new ConfirmGoodsReceiptRequest(
            documentId, fixture.BusinessId, fixture.WarehouseId, fixture.SupplierId,
            $"PRICE-{documentId:N}", receivedAt, receivedAt, false, null, "COP",
            "Secuencia de preparación",
            [new GoodsReceiptLineRequest(
                1, productId, "Producto pricing", 1m, unitCost, 0m,
                "00", 0m, PurchasingTaxTreatments.NotApplicable)], CostCenterId: fixture.BusinessId);
        using var purchasing = fixture.CreateAdminClient(
            PurchasingPermissionCodes.CreateGoodsReceipts,
            PurchasingPermissionCodes.ConfirmGoodsReceipts);
        using var message = new HttpRequestMessage(
            HttpMethod.Post, "/api/commerce/v1/goods-receipts/confirm")
        { Content = JsonContent.Create(receipt) };
        message.Headers.Add("Idempotency-Key", $"pricing-sequence-{documentId:N}");
        using var response = await purchasing.SendAsync(message);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return documentId;
    }

    private static async Task PrepareAndPublishAsync(
        HttpClient pricing,
        Guid productId,
        decimal salePrice)
    {
        using (var prepare = await pricing.PutAsJsonAsync(
                   $"/api/commerce/v1/pricing/products/{productId:D}/prepared-price",
                   new PublishProductPriceRequest(
                       PriceInputModes.SalePrice, null, salePrice, 1m,
                       PricingRoundingModes.Nearest)))
            prepare.EnsureSuccessStatusCode();
        var candidates = await pricing.GetFromJsonAsync<PriceRevisionPage>(
            "/api/commerce/v1/pricing/proposals?page=1&pageSize=100&status=Pending");
        var candidate = Assert.Single(candidates!.Items.Where(item => item.ProductId == productId));
        using var publish = await pricing.PostAsJsonAsync(
            "/api/commerce/v1/pricing/publish",
            new PublishPricesRequest([candidate.ProductId]));
        publish.EnsureSuccessStatusCode();
    }

    private async Task<T> ScalarAsync<T>(
        string sql, Guid productId, params SqlParameter[] extra)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@Product", productId);
        command.Parameters.AddWithValue("@Business", fixture.BusinessId);
        command.Parameters.AddRange(extra);
        var value = await command.ExecuteScalarAsync()
            ?? throw new InvalidOperationException("Expected SQL scalar was not returned.");
        return (T)Convert.ChangeType(value, typeof(T));
    }

    private async Task<IAsyncDisposable> GrantTenantBusinessAccessAsync()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            INSERT dbo.UserRoles(UserRoleId,UserId,RoleId,BusinessId,AssignedAt)
            OUTPUT inserted.UserRoleId
            SELECT NEWID(),@UserId,@RoleId,businessValue.BusinessId,SYSUTCDATETIME()
            FROM dbo.Businesses businessValue
            WHERE businessValue.TenantId=@TenantId AND businessValue.IsActive=1
              AND NOT EXISTS(SELECT 1 FROM dbo.UserRoles existing
                WHERE existing.UserId=@UserId AND existing.RoleId=@RoleId
                  AND existing.BusinessId=businessValue.BusinessId);
            """, connection);
        command.Parameters.AddWithValue("@UserId", fixture.UserId);
        command.Parameters.AddWithValue("@RoleId", fixture.RoleId);
        command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        var added = new List<Guid>();
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync()) added.Add(reader.GetGuid(0));
        return new TenantBusinessAccessGrant(fixture.ConnectionString, added);
    }

    private sealed class TenantBusinessAccessGrant(
        string connectionString, IReadOnlyCollection<Guid> roleIds) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            if (roleIds.Count == 0) return;
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand("""
                DELETE dbo.UserRoles WHERE UserRoleId IN (
                  SELECT TRY_CONVERT(uniqueidentifier,[value]) FROM OPENJSON(@RoleIdsJson));
                """, connection);
            command.Parameters.AddWithValue("@RoleIdsJson",
                System.Text.Json.JsonSerializer.Serialize(roleIds));
            await command.ExecuteNonQueryAsync();
        }
    }
}
