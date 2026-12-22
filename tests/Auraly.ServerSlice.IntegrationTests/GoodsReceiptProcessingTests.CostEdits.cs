using System.Net;
using System.Net.Http.Json;
using Auraly.Commerce.Accounting.Contracts;
using Auraly.Contracts.Expenses;
using Auraly.Contracts.Inventory;
using Auraly.Contracts.Pricing;
using Auraly.Contracts.Purchasing;
using Microsoft.Data.SqlClient;

namespace Auraly.ServerSlice.IntegrationTests;

public sealed partial class GoodsReceiptProcessingTests
{
    [Theory]
    [InlineData("LatestReceiptCost", 10_000, 11_000, 12_000, 7_000)]
    [InlineData("WeightedAverageCost", 8_500, 9_000, 9_500, 9_500)]
    public async Task Cost_edit_prepares_from_the_effective_cost_and_preserves_the_publication(
        string basis, int afterHistoricalEdit, int afterPendingEdit, int afterPublishedEdit, int afterRemoval)
    {
        using var client = fixture.CreateAdminClient(PurchasingPermissionCodes.ReadGoodsReceipts,
            PurchasingPermissionCodes.CreateGoodsReceipts, PurchasingPermissionCodes.ConfirmGoodsReceipts,
            PricingPermissionCodes.Read, PricingPermissionCodes.ReadCostBasis, PricingPermissionCodes.PublishPrices,
            PricingPermissionCodes.BulkPublish);
        var template = await CreateIsolatedCostEditRequestAsync();
        var product = template.Lines.Single() with { DiscountAmount = 0m, TaxCode = "IVA-0",
            TaxRate = 0m, TaxTreatment = PurchasingTaxTreatments.NotApplicable };
        var otherProduct = (await CreateIsolatedCostEditRequestAsync()).Lines.Single().ProductId;
        var otherLine = product with { ProductId = otherProduct, LineNumber = 2 };
        var older = template with { CurrencyCode = "COP", PurchaseEvidenceType = PurchaseEvidenceTypes.InternalReceiptVoucher,
            SupplierInvoiceNumber = null, Lines = [product] };
        var newer = older with
        {
            DocumentId = Guid.NewGuid(), ReceivedAt = older.ReceivedAt.AddHours(1),
            Lines = [product with { UnitCost = 10_000m }, otherLine]
        };
        await SetPrimaryCostPolicyAsync(false, basis);
        try
        {
            await ConfirmAsync(older);
            await ConfirmAsync(newer);
            var initialPending = await PendingAsync();
            var publicBefore = await ScalarAsync<decimal>(
                "SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Id AND IsActive=1", product.ProductId);

            var historical = older with { Lines = [product with { UnitCost = 7_000m }] };
            await EditAsync(historical, 0);
            var pendingAfterHistorical = await PendingAsync();
            Assert.Equal(afterHistoricalEdit, pendingAfterHistorical.ObservedUnitCost);
            Assert.Equal(10_000m, pendingAfterHistorical.LatestUnitCost);
            if (basis == "LatestReceiptCost") Assert.Equal(initialPending.ProposalId, pendingAfterHistorical.ProposalId);

            var higher = newer with { Lines = [product with { UnitCost = 11_000m }, otherLine] };
            await EditAsync(higher, 0);
            var pendingAfterIncrease = await PendingAsync();
            Assert.NotEqual(pendingAfterHistorical.ProposalId, pendingAfterIncrease.ProposalId);
            Assert.Equal(afterPendingEdit, pendingAfterIncrease.ObservedUnitCost);
            Assert.Equal(11_000m, pendingAfterIncrease.LatestUnitCost);
            Assert.Equal(11_000m, pendingAfterIncrease.LatestLandedUnitCost);
            Assert.Equal(publicBefore, pendingAfterIncrease.CurrentSalePrice);

            using var published = await client.PostAsJsonAsync("/api/commerce/v1/pricing/publish",
                new PublishPricesRequest([product.ProductId]));
            Assert.True(published.IsSuccessStatusCode, await published.Content.ReadAsStringAsync());
            var publicAfter = await ScalarAsync<decimal>(
                "SELECT Amount FROM dbo.ProductPrices WHERE ProductId=@Id AND IsActive=1", product.ProductId);

            var next = higher with { Lines = [product with { UnitCost = 12_000m }, otherLine] };
            await EditAsync(next, 1);
            var preparedAgain = await PendingAsync();
            Assert.NotEqual(pendingAfterIncrease.ProposalId, preparedAgain.ProposalId);
            Assert.Equal(afterPublishedEdit, preparedAgain.ObservedUnitCost);
            Assert.Equal(12_000m, preparedAgain.LatestUnitCost);
            Assert.Equal(publicAfter, preparedAgain.CurrentSalePrice);
            Assert.Equal("Published", await ScalarAsync<string>(
                "SELECT Status FROM dbo.PriceRevisionProposals WHERE PriceRevisionProposalId=@Id", pendingAfterIncrease.ProposalId));

            await EditAsync(next with { Lines = [otherLine] }, 2);
            var afterRemovingLatest = await PendingAsync();
            Assert.Equal(afterRemoval, afterRemovingLatest.ObservedUnitCost);
            Assert.Equal(7_000m, afterRemovingLatest.LatestUnitCost);
            Assert.Equal(7_000m, afterRemovingLatest.LatestLandedUnitCost);
            Assert.Equal(publicAfter, afterRemovingLatest.CurrentSalePrice);
        }
        finally
        {
            await SetPrimaryCostPolicyAsync(false, "LatestReceiptCost");
        }

        async Task ConfirmAsync(ConfirmGoodsReceiptRequest request)
        {
            using var message = CreateMessage(request, $"price-receipt-{request.DocumentId:N}");
            using var response = await client.SendAsync(message);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }

        async Task EditAsync(ConfirmGoodsReceiptRequest purchase, int baseRevision)
        {
            var details = (await client.GetFromJsonAsync<GoodsReceiptDetail>(
                $"/api/commerce/v1/goods-receipts/{purchase.DocumentId:D}"))!;
            var draftRequest = new SaveGoodsReceiptDraftRequest(Guid.NewGuid(), fixture.BusinessId,
                purchase.WarehouseId, purchase.SupplierId, null, purchase.SupplierInvoiceDate, purchase.ReceivedAt,
                true, purchase.DueDate, "COP", purchase.Notes, purchase.Lines, null, purchase.PurchaseEvidenceType,
                purchase.PurchaseOrderId, purchase.ExchangeRate, details.ExchangeRateDate, purchase.ExchangeRateSource,
                PartySiteId: purchase.PartySiteId, CostEditOfReceiptId: purchase.DocumentId,
                BaseCostRevisionNumber: baseRevision, CostCenterId: fixture.BusinessId);
            using var saved = await client.PutAsJsonAsync($"/api/commerce/v1/goods-receipts/drafts/{draftRequest.DraftId:D}", draftRequest);
            Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
            var draft = (await saved.Content.ReadFromJsonAsync<GoodsReceiptDraft>())!;
            var revision = purchase with { DocumentId = Guid.NewGuid(), CostEditOfReceiptId = purchase.DocumentId,
                BaseCostRevisionNumber = baseRevision, CostEditDraftId = draft.DraftId,
                DraftConcurrencyToken = draft.ConcurrencyToken, ExchangeRateDate = details.ExchangeRateDate };
            using var message = CreateMessage(revision, $"price-revision-{revision.DocumentId:N}");
            using var response = await client.SendAsync(message);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            Assert.Equal("Completed", await ScalarAsync<string>("""
                SELECT CONCAT(Status,CASE WHEN Status<>N'Completed' THEN N': '+COALESCE(LastError,N'') END)
                FROM dbo.DocumentProcessingJobs WHERE DocumentId=@Id
                """, revision.DocumentId));
        }

        async Task<PriceRevisionListItem> PendingAsync()
        {
            var page = (await client.GetFromJsonAsync<PriceRevisionPage>(
                $"/api/commerce/v1/pricing/proposals?search={product.ProductId:D}&status=PendingReview"))!;
            return Assert.Single(page.Items);
        }
    }

    [Fact]
    public async Task Cost_edit_reduces_the_original_quantity_even_after_stock_was_consumed()
    {
        using var client = fixture.CreateAdminClient(PurchasingPermissionCodes.ReadGoodsReceipts,
            PurchasingPermissionCodes.CreateGoodsReceipts, PurchasingPermissionCodes.ConfirmGoodsReceipts,
            InventoryPermissionCodes.Adjust);
        var receipt = await CreateIsolatedCostEditRequestAsync();
        var line = receipt.Lines.Single() with { DiscountAmount = 0m, TaxCode = "IVA-0",
            TaxRate = 0m, TaxTreatment = PurchasingTaxTreatments.NotApplicable };
        receipt = receipt with { PurchaseEvidenceType = PurchaseEvidenceTypes.InternalReceiptVoucher,
            SupplierInvoiceNumber = null, Lines = [line] };
        using (var message = CreateMessage(receipt, $"receipt-{receipt.DocumentId:N}"))
        using (var response = await client.SendAsync(message))
            Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());

        var depletion = new ConfirmInventoryAdjustmentRequest(Guid.NewGuid(), fixture.BusinessId,
            fixture.WarehouseId, DateTimeOffset.UtcNow, "INITIAL_BALANCE", fixture.BusinessId,
            "Salida posterior a la compra", [new(1, line.ProductId, -8m, null)]);
        using (var message = new HttpRequestMessage(HttpMethod.Post, "/api/commerce/v1/inventory-adjustments/confirm"))
        {
            message.Content = JsonContent.Create(depletion);
            message.Headers.Add("Idempotency-Key", $"depletion-{depletion.DocumentId:N}");
            using var response = await client.SendAsync(message);
            Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        }

        var before = (await client.GetFromJsonAsync<GoodsReceiptDetail>(
            $"/api/commerce/v1/goods-receipts/{receipt.DocumentId:D}"))!;
        var corrected = line with { Quantity = 6m, PresentationQuantity = 6m };
        var draftId = Guid.NewGuid();
        var draftRequest = new SaveGoodsReceiptDraftRequest(draftId, fixture.BusinessId,
            receipt.WarehouseId, receipt.SupplierId, null, receipt.SupplierInvoiceDate,
            receipt.ReceivedAt, true, receipt.DueDate, "COP", "Cantidad verificada", [corrected],
            null, receipt.PurchaseEvidenceType, receipt.PurchaseOrderId, receipt.ExchangeRate,
            before.ExchangeRateDate, receipt.ExchangeRateSource, PartySiteId: receipt.PartySiteId,
            CostEditOfReceiptId: receipt.DocumentId, BaseCostRevisionNumber: 0, CostCenterId: fixture.BusinessId);
        using var saved = await client.PutAsJsonAsync($"/api/commerce/v1/goods-receipts/drafts/{draftId:D}", draftRequest);
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        var draft = (await saved.Content.ReadFromJsonAsync<GoodsReceiptDraft>())!;
        var revision = receipt with { DocumentId = Guid.NewGuid(), CurrencyCode = "COP", Lines = [corrected],
            Notes = draftRequest.Notes, ExchangeRateDate = before.ExchangeRateDate,
            DraftConcurrencyToken = draft.ConcurrencyToken, CostEditOfReceiptId = receipt.DocumentId,
            CostEditDraftId = draftId, BaseCostRevisionNumber = 0 };
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var message = CreateMessage(revision, $"revision-{revision.DocumentId:N}");
            using var response = await client.SendAsync(message);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        }

        Assert.Equal(-2m, await ScalarAsync<decimal>(
            "SELECT QuantityAfter FROM dbo.InventoryMovements WHERE DocumentId=@Id AND MovementType=N'GoodsReceiptQuantityCorrection'",
            revision.DocumentId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.InventoryMovements WHERE DocumentId=@Id", revision.DocumentId));
        Assert.Equal(36_000m, await ScalarAsync<decimal>(
            "SELECT OutstandingAmount FROM dbo.Payables WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceipt'",
            receipt.DocumentId));
        Assert.Equal(36_000m, await ScalarAsync<decimal>(
            "SELECT TotalAmount FROM reporting.PurchaseReportDocuments WHERE SourceDocumentId=@Id", receipt.DocumentId));
        Assert.Equal(6m, await ScalarAsync<decimal>(
            "SELECT Quantity FROM reporting.PurchaseReportLineFacts WHERE SourceDocumentId=@Id", receipt.DocumentId));
        var after = (await client.GetFromJsonAsync<GoodsReceiptDetail>(
            $"/api/commerce/v1/goods-receipts/{receipt.DocumentId:D}"))!;
        Assert.Equal(6m, Assert.Single(after.Lines).Quantity);
        Assert.Equal("Cantidad verificada", after.Notes);

        var replacementProduct = (await CreateIsolatedCostEditRequestAsync()).Lines.Single().ProductId;
        var nextLine = corrected with { LineNumber = 2, ProductId = replacementProduct };
        var invoice = $"FE-{Guid.NewGuid():N}";
        var nextDraft = draftRequest with { DraftId = Guid.NewGuid(), BaseCostRevisionNumber = 1,
            Lines = [nextLine], PurchaseEvidenceType = PurchaseEvidenceTypes.SupplierElectronicInvoice,
            SupplierInvoiceNumber = invoice };
        var payableId = await ScalarAsync<Guid>(
            "SELECT PayableId FROM dbo.Payables WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceipt'",
            receipt.DocumentId);
        using var savedReplacement = await client.PutAsJsonAsync(
            $"/api/commerce/v1/goods-receipts/drafts/{nextDraft.DraftId:D}", nextDraft);
        Assert.True(savedReplacement.IsSuccessStatusCode, await savedReplacement.Content.ReadAsStringAsync());
        var replacementDraft = (await savedReplacement.Content.ReadFromJsonAsync<GoodsReceiptDraft>())!;
        var replacement = revision with { DocumentId = Guid.NewGuid(), CostEditDraftId = nextDraft.DraftId,
            BaseCostRevisionNumber = 1, Lines = [nextLine], PurchaseEvidenceType = nextDraft.PurchaseEvidenceType!,
            SupplierInvoiceNumber = invoice, DraftConcurrencyToken = replacementDraft.ConcurrencyToken };
        using (var message = CreateMessage(replacement, $"revision-{replacement.DocumentId:N}"))
        using (var response = await client.SendAsync(message))
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(2, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.InventoryMovements WHERE DocumentId=@Id AND MovementType=N'GoodsReceiptQuantityCorrection'",
            replacement.DocumentId));
        Assert.Equal(payableId, await ScalarAsync<Guid>(
            "SELECT PayableId FROM dbo.Payables WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceipt'",
            receipt.DocumentId));
        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Payables WHERE SourceDocumentId=@Id", replacement.DocumentId));
        var linked = (await client.GetFromJsonAsync<GoodsReceiptDetail>(
            $"/api/commerce/v1/goods-receipts/{receipt.DocumentId:D}"))!;
        Assert.Equal(invoice, linked.SupplierInvoiceNumber);
        Assert.Equal(replacementProduct, Assert.Single(linked.Lines).ProductId);
        Assert.Equal(replacementProduct, await ScalarAsync<Guid>(
            "SELECT ProductId FROM reporting.PurchaseReportLineFacts WHERE SourceDocumentId=@Id", receipt.DocumentId));
        var duplicate = receipt with { DocumentId = Guid.NewGuid(),
            PurchaseEvidenceType = PurchaseEvidenceTypes.SupplierElectronicInvoice, SupplierInvoiceNumber = invoice };
        using var duplicateMessage = CreateMessage(duplicate, $"receipt-{duplicate.DocumentId:N}");
        using var duplicateResponse = await client.SendAsync(duplicateMessage);
        Assert.Equal(HttpStatusCode.Conflict, duplicateResponse.StatusCode);
        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM dbo.Payables WHERE SourceDocumentId=@Id", duplicate.DocumentId));

        var increase = nextLine with { Quantity = 8m, PresentationQuantity = 8m, UnitCost = 7_000m };
        var increaseDraft = nextDraft with { DraftId = Guid.NewGuid(), BaseCostRevisionNumber = 2, Lines = [increase] };
        using var savedIncrease = await client.PutAsJsonAsync(
            $"/api/commerce/v1/goods-receipts/drafts/{increaseDraft.DraftId:D}", increaseDraft);
        Assert.True(savedIncrease.IsSuccessStatusCode, await savedIncrease.Content.ReadAsStringAsync());
        var increasedDraft = (await savedIncrease.Content.ReadFromJsonAsync<GoodsReceiptDraft>())!;
        var increaseRevision = replacement with { DocumentId = Guid.NewGuid(), CostEditDraftId = increaseDraft.DraftId,
            BaseCostRevisionNumber = 2, Lines = [increase], DraftConcurrencyToken = increasedDraft.ConcurrencyToken };
        using (var message = CreateMessage(increaseRevision, $"revision-{increaseRevision.DocumentId:N}"))
        using (var increaseResponse = await client.SendAsync(message))
            Assert.True(increaseResponse.IsSuccessStatusCode, await increaseResponse.Content.ReadAsStringAsync());
        Assert.Equal(20_000m, await ScalarAsync<decimal>(
            "SELECT SUM(ValueChange) FROM dbo.InventoryMovements WHERE DocumentId=@Id", increaseRevision.DocumentId));
        Assert.Equal(56_000m, await ScalarAsync<decimal>(
            "SELECT OutstandingAmount FROM dbo.Payables WHERE PayableId=@Id", payableId));
    }

    [Fact]
    public async Task Cost_edit_adds_an_independent_invoice_and_adjusts_the_same_receipt()
    {
        using var client = fixture.CreateAdminClient(
            PurchasingPermissionCodes.ReadGoodsReceipts,
            PurchasingPermissionCodes.CreateGoodsReceipts,
            PurchasingPermissionCodes.ConfirmGoodsReceipts);
        var original = await CreateIsolatedCostEditRequestAsync();
        var line = original.Lines.Single();
        original = original with
        {
            PurchaseEvidenceType = PurchaseEvidenceTypes.InternalReceiptVoucher,
            SupplierInvoiceNumber = null,
            Lines = [line with { DiscountAmount = 0m, TaxCode = "IVA-0",
                TaxRate = 0m, TaxTreatment = PurchasingTaxTreatments.NotApplicable }]
        };
        using (var message = CreateMessage(original, $"cost-add-original-{original.DocumentId:N}"))
        using (var response = await client.SendAsync(message))
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("Completed", (await ReadJobAsync(original.DocumentId)).Status);
        var before = (await client.GetFromJsonAsync<GoodsReceiptDetail>(
            $"/api/commerce/v1/goods-receipts/{original.DocumentId:D}"))!;
        var invoiceId = Guid.NewGuid();
        var invoice = new GoodsReceiptCostDocumentRequest(invoiceId, fixture.SupplierId,
            PurchaseEvidenceTypes.SupplierElectronicInvoice, $"FLETE-{invoiceId:N}",
            original.ReceivedAt.AddDays(2), true, original.ReceivedAt.AddDays(30),
            "COP", 1m, DateOnly.FromDateTime(original.ReceivedAt.AddDays(2).Date),
            "FunctionalCurrency", [new GoodsReceiptCostLineRequest(
                1, PurchaseCostKinds.Freight, "Flete adicional", 2_000m, 0m,
                "IVA-0", 0m, 0m, PurchasingTaxTreatments.NotApplicable,
                PurchaseCostTreatments.Capitalize, PurchaseCostAllocationMethods.Value)]);
        var draftId = Guid.NewGuid();
        var correctedLines = original.Lines.Select(item => item with { Quantity = 11m, PresentationQuantity = 11m }).ToArray();
        var draftRequest = new SaveGoodsReceiptDraftRequest(draftId, fixture.BusinessId,
            original.WarehouseId, original.SupplierId, null, original.SupplierInvoiceDate,
            original.ReceivedAt, true, original.DueDate, "COP", original.Notes,
            correctedLines, null, original.PurchaseEvidenceType, original.PurchaseOrderId,
            original.ExchangeRate, before.ExchangeRateDate, original.ExchangeRateSource,
            PartySiteId: original.PartySiteId, CostEditOfReceiptId: original.DocumentId,
            BaseCostRevisionNumber: 0, AdditionalCostDocuments: [invoice], CostCenterId: fixture.BusinessId);
        using var saved = await client.PutAsJsonAsync(
            $"/api/commerce/v1/goods-receipts/drafts/{draftId:D}", draftRequest);
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        var draft = (await saved.Content.ReadFromJsonAsync<GoodsReceiptDraft>())!;
        var revisionId = Guid.NewGuid();
        var revision = original with
        {
            DocumentId = revisionId, CurrencyCode = "COP",
            Lines = correctedLines,
            AdditionalCostDocuments = [invoice],
            ExchangeRateDate = before.ExchangeRateDate,
            DraftConcurrencyToken = draft.ConcurrencyToken,
            CostEditOfReceiptId = original.DocumentId, CostEditDraftId = draftId,
            BaseCostRevisionNumber = 0
        };
        var revisionKey = $"cost-add-invoice-{revisionId:N}";
        await SetOriginalReceiptPeriodAsync(original.DocumentId, closed: true);
        try
        {
            using var message = CreateMessage(revision, revisionKey);
            using var response = await client.SendAsync(message);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.Contains("contable cerrado", await response.Content.ReadAsStringAsync());
            Assert.Equal(0, await ScalarAsync<int>(
                "SELECT COUNT(*) FROM dbo.DocumentProcessingJobs WHERE DocumentId=@Id", revisionId));
        }
        finally
        {
            await SetOriginalReceiptPeriodAsync(original.DocumentId, closed: false);
        }
        using (var message = CreateMessage(revision, revisionKey))
        using (var response = await client.SendAsync(message))
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("Completed", await ScalarAsync<string>(
            "SELECT CONCAT(Status,CASE WHEN Status=N'Completed' THEN N'' ELSE N': '+COALESCE(LastError,N'') END) FROM dbo.DocumentProcessingJobs WHERE DocumentId=@Id AND DocumentType=N'GoodsReceiptCostRevision'",
            revisionId));
        Assert.Equal("Posted", await ScalarAsync<string>(
            "SELECT Status FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceiptCostRevision'",
            revisionId));
        string invoicePosting = "Pending::";
        for (var attempt = 0; attempt < 100; attempt++)
        {
            invoicePosting = await ScalarAsync<string>(
                "SELECT CONCAT(Status,N':',COALESCE(LastErrorCode,N''),N':',COALESCE(LastErrorMessage,N'')) FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceiptCostDocument'",
                invoiceId);
            if (invoicePosting != "Pending::") break;
            await Task.Delay(200);
        }
        Assert.Equal("Posted::", invoicePosting);
        var after = (await client.GetFromJsonAsync<GoodsReceiptDetail>(
            $"/api/commerce/v1/goods-receipts/{original.DocumentId:D}"))!;
        Assert.Equal(invoiceId, Assert.Single(after.AdditionalCostDocuments ?? []).CostDocumentId);
        Assert.Equal(11m, Assert.Single(after.Lines).Quantity);
        Assert.Equal(1m, await ScalarAsync<decimal>(
            "SELECT QuantityChange FROM dbo.InventoryMovements WHERE DocumentId=@Id AND MovementType=N'GoodsReceiptQuantityCorrection'",
            revisionId));
        Assert.Equal(before.Lines.Single().RecognizedInventoryCostAmount + 8_000m,
            after.Lines.Single().RecognizedInventoryCostAmount);
        Assert.Equal(2_000m, await ScalarAsync<decimal>(
            "SELECT OutstandingAmount FROM dbo.Payables WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceiptCostDocument'",
            invoiceId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.GoodsReceipts WHERE GoodsReceiptId=@Id", original.DocumentId));
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.GoodsReceipts WHERE GoodsReceiptId=@Id", revisionId));
    }

    [Fact]
    public async Task Cost_edit_removes_invoice_from_cost_without_cancelling_its_payable()
    {
        using var client = fixture.CreateAdminClient(
            PurchasingPermissionCodes.ReadGoodsReceipts,
            PurchasingPermissionCodes.CreateGoodsReceipts,
            PurchasingPermissionCodes.ConfirmGoodsReceipts);
        var original = await CreateIsolatedCostEditRequestAsync();
        var line = original.Lines.Single();
        var invoiceId = Guid.NewGuid();
        original = original with
        {
            PurchaseEvidenceType = PurchaseEvidenceTypes.InternalReceiptVoucher,
            SupplierInvoiceNumber = null,
            Lines = [line with { DiscountAmount = 0m, TaxCode = "IVA-0",
                TaxRate = 0m, TaxTreatment = PurchasingTaxTreatments.NotApplicable }],
            AdditionalCostDocuments = [new GoodsReceiptCostDocumentRequest(
                invoiceId, fixture.SupplierId, PurchaseEvidenceTypes.SupplierElectronicInvoice,
                $"FLETE-{invoiceId:N}", original.ReceivedAt, true,
                original.ReceivedAt.AddDays(30), "COP", 1m,
                DateOnly.FromDateTime(original.ReceivedAt.Date), "FunctionalCurrency",
                [new GoodsReceiptCostLineRequest(1, PurchaseCostKinds.Freight,
                    "Flete asociado a mercancía", 2_000m, 0m, "IVA-0", 0m, 0m,
                    PurchasingTaxTreatments.NotApplicable,
                    PurchaseCostTreatments.Capitalize, PurchaseCostAllocationMethods.Value)])]
        };
        using (var message = CreateMessage(original, $"cost-invoice-original-{original.DocumentId:N}"))
        using (var response = await client.SendAsync(message))
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("Completed", (await ReadJobAsync(original.DocumentId)).Status);
        var before = (await client.GetFromJsonAsync<GoodsReceiptDetail>(
            $"/api/commerce/v1/goods-receipts/{original.DocumentId:D}"))!;
        Assert.Single(before.AdditionalCostDocuments ?? []);
        var invoicePayable = await ScalarAsync<decimal>(
            "SELECT OutstandingAmount FROM dbo.Payables WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceiptCostDocument'",
            invoiceId);
        var replacementProduct = (await CreateIsolatedCostEditRequestAsync()).Lines.Single().ProductId;
        var replacementLine = original.Lines.Single() with { LineNumber = 2, ProductId = replacementProduct,
            Quantity = 9m, PresentationQuantity = 9m, UnitCost = 6_100m };
        var draftId = Guid.NewGuid();
        var draftRequest = new SaveGoodsReceiptDraftRequest(draftId, fixture.BusinessId,
            original.WarehouseId, original.SupplierId, null, original.SupplierInvoiceDate,
            original.ReceivedAt, true, original.DueDate, "COP", original.Notes,
            [replacementLine], null, original.PurchaseEvidenceType, original.PurchaseOrderId,
            original.ExchangeRate, before.ExchangeRateDate, original.ExchangeRateSource,
            PartySiteId: original.PartySiteId, CostEditOfReceiptId: original.DocumentId,
            BaseCostRevisionNumber: 0, CostCenterId: fixture.BusinessId);
        using var saved = await client.PutAsJsonAsync(
            $"/api/commerce/v1/goods-receipts/drafts/{draftId:D}", draftRequest);
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        var draft = (await saved.Content.ReadFromJsonAsync<GoodsReceiptDraft>())!;
        var revisionId = Guid.NewGuid();
        using (var message = CreateMessage(original with
        {
            DocumentId = revisionId, CurrencyCode = "COP", AdditionalCostDocuments = null, Lines = [replacementLine],
            ExchangeRateDate = before.ExchangeRateDate,
            DraftConcurrencyToken = draft.ConcurrencyToken,
            CostEditOfReceiptId = original.DocumentId, CostEditDraftId = draftId,
            BaseCostRevisionNumber = 0
        }, $"cost-invoice-remove-{revisionId:N}"))
        using (var response = await client.SendAsync(message))
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("Completed", await ScalarAsync<string>(
            "SELECT CONCAT(Status,CASE WHEN Status=N'Completed' THEN N'' ELSE N': '+COALESCE(LastError,N'') END) FROM dbo.DocumentProcessingJobs WHERE DocumentId=@Id AND DocumentType=N'GoodsReceiptCostRevision'",
            revisionId));
        Assert.Equal("Posted", await ScalarAsync<string>(
            "SELECT Status FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceiptCostRevision'",
            revisionId));
        var after = (await client.GetFromJsonAsync<GoodsReceiptDetail>(
            $"/api/commerce/v1/goods-receipts/{original.DocumentId:D}"))!;
        Assert.Empty(after.AdditionalCostDocuments ?? []);
        Assert.Equal(replacementProduct, Assert.Single(after.Lines).ProductId);
        Assert.Equal(54_900m, Assert.Single(after.Lines).RecognizedInventoryCostAmount);
        Assert.Equal(54_900m, await ScalarAsync<decimal>(
            "SELECT OutstandingAmount FROM dbo.Payables WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceipt'",
            original.DocumentId));
        Assert.Equal(2, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.InventoryMovements WHERE DocumentId=@Id AND MovementType=N'GoodsReceiptQuantityCorrection'",
            revisionId));
        Assert.Equal(invoicePayable, await ScalarAsync<decimal>(
            "SELECT OutstandingAmount FROM dbo.Payables WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceiptCostDocument'",
            invoiceId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.GoodsReceipts WHERE GoodsReceiptId=@Id",
            original.DocumentId));
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.GoodsReceipts WHERE GoodsReceiptId=@Id",
            revisionId));
    }

    [Fact]
    public async Task Cost_edit_distributes_an_existing_expense_without_creating_another_receipt_or_payable()
    {
        using var client = fixture.CreateAdminClient(
            AccountingPermissionCodes.Read, AccountingPermissionCodes.Configure,
            ExpensePermissionCodes.Read, ExpensePermissionCodes.Create, ExpensePermissionCodes.Configure,
            PurchasingPermissionCodes.ReadGoodsReceipts,
            PurchasingPermissionCodes.CreateGoodsReceipts,
            PurchasingPermissionCodes.ConfirmGoodsReceipts);
        var account = await PortfolioOriginalAccountScenario.CreateConfiguredAuxiliaryAsync(
            fixture, client, "5196", "Expense", "General", "Debit");
        var concept = new SaveExpenseConceptRequest(Guid.NewGuid(), fixture.BusinessId,
            "Flete para edición de costo", account.AccountId, null, true);
        using (var response = await client.PutAsJsonAsync(
            $"/api/commerce/v1/expenses/concepts/{concept.ConceptId}", concept))
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var occurredAt = new DateTimeOffset(2026, 8, 2, 9, 0, 0, TimeSpan.FromHours(-5));
        var expense = new ConfirmExpenseRequest(Guid.NewGuid(), fixture.BusinessId,
            fixture.SupplierId, concept.ConceptId, fixture.BusinessId, $"FLETE-{Guid.NewGuid():N}",
            occurredAt, occurredAt.AddDays(30), "COP", "Flete compartido",
            5_000m, 0, null, null);
        using (var message = new HttpRequestMessage(HttpMethod.Post,
            "/api/commerce/v1/expenses/confirm") { Content = JsonContent.Create(expense) })
        {
            message.Headers.Add("Idempotency-Key", $"expense-cost-edit-{expense.ExpenseId:N}");
            using var response = await client.SendAsync(message);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        }
        var entryId = await ScalarAsync<Guid>(
            "SELECT EntryId FROM dbo.AccountingEntries WHERE SourceDocumentId=@Id AND SourceDocumentType=N'Expense'",
            expense.ExpenseId);
        var voucher = (await client.GetFromJsonAsync<GoodsReceiptCostVoucher>(
            $"/api/commerce/v1/goods-receipts/cost-vouchers/{entryId:D}"))!;
        var sourceLine = Assert.Single(voucher.Lines.Where(line => line.EligibleFunctionalAmount > 0));

        var original = await CreateIsolatedCostEditRequestAsync();
        var originalLine = original.Lines.Single();
        original = original with
        {
            PurchaseEvidenceType = PurchaseEvidenceTypes.InternalReceiptVoucher,
            SupplierInvoiceNumber = null,
            Lines = [originalLine with { DiscountAmount = 0m, TaxCode = "IVA-0",
                TaxRate = 0m, TaxTreatment = PurchasingTaxTreatments.NotApplicable }]
        };
        using (var message = CreateMessage(original, $"cost-voucher-original-{original.DocumentId:N}"))
        using (var response = await client.SendAsync(message))
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("Completed", (await ReadJobAsync(original.DocumentId)).Status);
        var before = (await client.GetFromJsonAsync<GoodsReceiptDetail>(
            $"/api/commerce/v1/goods-receipts/{original.DocumentId:D}"))!;
        var originalPayable = await ScalarAsync<decimal>(
            "SELECT OutstandingAmount FROM dbo.Payables WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceipt'",
            original.DocumentId);
        var reference = new GoodsReceiptVoucherCostRequest(Guid.NewGuid(), entryId,
            GoodsReceiptCostAssociationModes.Distribute,
            [new(sourceLine.LineNumber, 2_000m, PurchaseCostAllocationMethods.Value)],
            voucher.EntryNumber);
        var draftId = Guid.NewGuid();
        var draftRequest = new SaveGoodsReceiptDraftRequest(draftId, fixture.BusinessId,
            original.WarehouseId, original.SupplierId, null, original.SupplierInvoiceDate,
            original.ReceivedAt, true, original.DueDate, "COP", original.Notes,
            original.Lines, null, original.PurchaseEvidenceType, original.PurchaseOrderId,
            original.ExchangeRate, before.ExchangeRateDate, original.ExchangeRateSource,
            PartySiteId: original.PartySiteId, CostEditOfReceiptId: original.DocumentId,
            BaseCostRevisionNumber: 0, ReferencedCostDocuments: [reference], CostCenterId: fixture.BusinessId);
        using var saved = await client.PutAsJsonAsync(
            $"/api/commerce/v1/goods-receipts/drafts/{draftId:D}", draftRequest);
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        var draft = (await saved.Content.ReadFromJsonAsync<GoodsReceiptDraft>())!;
        var displayedReference = Assert.Single(draft.ReferencedCostDocuments!);
        Assert.False(string.IsNullOrWhiteSpace(displayedReference.PartyName));
        Assert.NotNull(displayedReference.PartyId);
        var revisionId = Guid.NewGuid();
        var revision = original with
        {
            DocumentId = revisionId, CurrencyCode = "COP",
            ExchangeRateDate = before.ExchangeRateDate,
            DraftConcurrencyToken = draft.ConcurrencyToken,
            CostEditOfReceiptId = original.DocumentId, CostEditDraftId = draftId,
            BaseCostRevisionNumber = 0, ReferencedCostDocuments = [reference]
        };
        GoodsReceiptAcceptance firstAcceptance;
        using (var message = CreateMessage(revision, $"cost-voucher-edit-{revisionId:N}"))
        using (var response = await client.SendAsync(message))
        {
            Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
            firstAcceptance = (await response.Content.ReadFromJsonAsync<GoodsReceiptAcceptance>())!;
            Assert.Equal(original.DocumentId, firstAcceptance.DocumentId);
        }
        using (var message = CreateMessage(revision with { ReferencedCostDocuments = [displayedReference] },
                   $"cost-voucher-edit-{revisionId:N}"))
        using (var response = await client.SendAsync(message))
        {
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            var replay = (await response.Content.ReadFromJsonAsync<GoodsReceiptAcceptance>())!;
            Assert.Equal(firstAcceptance with { Status = replay.Status, IdempotentReplay = true }, replay);
        }
        Assert.Equal("Completed", await ScalarAsync<string>(
            "SELECT CONCAT(Status,CASE WHEN Status=N'Completed' THEN N'' ELSE N': '+COALESCE(LastError,N'') END) FROM dbo.DocumentProcessingJobs WHERE DocumentId=@Id AND DocumentType=N'GoodsReceiptCostRevision'",
            revisionId));
        Assert.Equal("Posted", await ScalarAsync<string>(
            "SELECT Status FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceiptCostRevision'",
            revisionId));
        Assert.Equal(originalPayable, await ScalarAsync<decimal>(
            "SELECT OutstandingAmount FROM dbo.Payables WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceipt'",
            original.DocumentId));

        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.GoodsReceipts WHERE GoodsReceiptId=@Id", original.DocumentId));
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.GoodsReceipts WHERE GoodsReceiptId=@Id", revisionId));
        var after = (await client.GetFromJsonAsync<GoodsReceiptDetail>(
            $"/api/commerce/v1/goods-receipts/{original.DocumentId:D}"))!;
        Assert.Equal(before.Lines.Single().RecognizedInventoryCostAmount + 2_000m,
            after.Lines.Single().RecognizedInventoryCostAmount);
        var remaining = (await client.GetFromJsonAsync<GoodsReceiptCostVoucher>(
            $"/api/commerce/v1/goods-receipts/cost-vouchers/{entryId:D}"))!;
        Assert.Equal(2_000m, Assert.Single(remaining.Lines.Where(line =>
            line.LineNumber == sourceLine.LineNumber)).AssignedFunctionalAmount);

        // Replacing an assignment in one revision may reuse only the amount released
        // by this same receipt; the voucher remains reserved for other receipts.
        var replacement = reference with { AssociationId = Guid.NewGuid() };
        var replacementDraftId = Guid.NewGuid();
        using var replacementSaved = await client.PutAsJsonAsync(
            $"/api/commerce/v1/goods-receipts/drafts/{replacementDraftId:D}",
            draftRequest with { DraftId = replacementDraftId,
                BaseCostRevisionNumber = 1, ReferencedCostDocuments = [replacement] });
        Assert.True(replacementSaved.IsSuccessStatusCode,
            await replacementSaved.Content.ReadAsStringAsync());
        var replacementDraft = (await replacementSaved.Content.ReadFromJsonAsync<GoodsReceiptDraft>())!;
        var replacementId = Guid.NewGuid();
        using (var message = CreateMessage(revision with
        {
            DocumentId = replacementId, CostEditDraftId = replacementDraftId,
            BaseCostRevisionNumber = 1,
            DraftConcurrencyToken = replacementDraft.ConcurrencyToken,
            ReferencedCostDocuments = [replacement]
        }, $"cost-voucher-replace-{replacementId:N}"))
        using (var response = await client.SendAsync(message))
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("Completed", await ScalarAsync<string>(
            "SELECT CONCAT(Status,CASE WHEN Status=N'Completed' THEN N'' ELSE N': '+COALESCE(LastError,N'') END) FROM dbo.DocumentProcessingJobs WHERE DocumentId=@Id AND DocumentType=N'GoodsReceiptCostRevision'",
            replacementId));
        Assert.Equal("Posted", await ScalarAsync<string>(
            "SELECT Status FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceiptCostRevision'",
            replacementId));
        var afterReplacement = (await client.GetFromJsonAsync<GoodsReceiptCostVoucher>(
            $"/api/commerce/v1/goods-receipts/cost-vouchers/{entryId:D}"))!;
        Assert.Equal(2_000m, Assert.Single(afterReplacement.Lines.Where(line =>
            line.LineNumber == sourceLine.LineNumber)).AssignedFunctionalAmount);

        var removalDraftId = Guid.NewGuid();
        using var removalSaved = await client.PutAsJsonAsync(
            $"/api/commerce/v1/goods-receipts/drafts/{removalDraftId:D}",
            draftRequest with { DraftId = removalDraftId,
                BaseCostRevisionNumber = 2, ReferencedCostDocuments = null });
        Assert.True(removalSaved.IsSuccessStatusCode,
            await removalSaved.Content.ReadAsStringAsync());
        var removalDraft = (await removalSaved.Content.ReadFromJsonAsync<GoodsReceiptDraft>())!;
        var removalId = Guid.NewGuid();
        using (var message = CreateMessage(revision with
        {
            DocumentId = removalId, CostEditDraftId = removalDraftId,
            BaseCostRevisionNumber = 2,
            DraftConcurrencyToken = removalDraft.ConcurrencyToken,
            ReferencedCostDocuments = null
        }, $"cost-voucher-remove-{removalId:N}"))
        using (var response = await client.SendAsync(message))
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("Completed", await ScalarAsync<string>(
            "SELECT CONCAT(Status,CASE WHEN Status=N'Completed' THEN N'' ELSE N': '+COALESCE(LastError,N'') END) FROM dbo.DocumentProcessingJobs WHERE DocumentId=@Id AND DocumentType=N'GoodsReceiptCostRevision'",
            removalId));
        Assert.Equal("Posted", await ScalarAsync<string>(
            "SELECT Status FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceiptCostRevision'",
            removalId));
        var restored = (await client.GetFromJsonAsync<GoodsReceiptCostVoucher>(
            $"/api/commerce/v1/goods-receipts/cost-vouchers/{entryId:D}"))!;
        Assert.Equal(0m, Assert.Single(restored.Lines.Where(line =>
            line.LineNumber == sourceLine.LineNumber)).AssignedFunctionalAmount);
        var final = (await client.GetFromJsonAsync<GoodsReceiptDetail>(
            $"/api/commerce/v1/goods-receipts/{original.DocumentId:D}"))!;
        Assert.Empty(final.ReferencedCostDocuments ?? []);
        Assert.Equal(before.Lines.Single().RecognizedInventoryCostAmount,
            final.Lines.Single().RecognizedInventoryCostAmount);
        Assert.Equal(originalPayable, await ScalarAsync<decimal>(
            "SELECT OutstandingAmount FROM dbo.Payables WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceipt'",
            original.DocumentId));
        var association = new GoodsReceiptVoucherCostRequest(Guid.NewGuid(), entryId,
            GoodsReceiptCostAssociationModes.Associate, [], voucher.EntryNumber);
        var associationDraftId = Guid.NewGuid();
        using var associationSaved = await client.PutAsJsonAsync(
            $"/api/commerce/v1/goods-receipts/drafts/{associationDraftId:D}",
            draftRequest with { DraftId = associationDraftId,
                BaseCostRevisionNumber = 3, ReferencedCostDocuments = [association] });
        Assert.True(associationSaved.IsSuccessStatusCode,
            await associationSaved.Content.ReadAsStringAsync());
        var associationDraft = (await associationSaved.Content.ReadFromJsonAsync<GoodsReceiptDraft>())!;
        var associationRevisionId = Guid.NewGuid();
        using (var message = CreateMessage(revision with
        {
            DocumentId = associationRevisionId, CostEditDraftId = associationDraftId,
            BaseCostRevisionNumber = 3,
            DraftConcurrencyToken = associationDraft.ConcurrencyToken,
            ReferencedCostDocuments = [association]
        }, $"cost-voucher-associate-{associationRevisionId:N}"))
        using (var response = await client.SendAsync(message))
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("Completed", await ScalarAsync<string>(
            "SELECT CONCAT(Status,CASE WHEN Status=N'Completed' THEN N'' ELSE N': '+COALESCE(LastError,N'') END) FROM dbo.DocumentProcessingJobs WHERE DocumentId=@Id AND DocumentType=N'GoodsReceiptCostRevision'",
            associationRevisionId));
        Assert.Equal("CommercialEffectsApplied", await ScalarAsync<string>(
            "SELECT Status FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceiptCostRevision'",
            associationRevisionId));
        var associated = (await client.GetFromJsonAsync<GoodsReceiptDetail>(
            $"/api/commerce/v1/goods-receipts/{original.DocumentId:D}"))!;
        Assert.Equal(GoodsReceiptCostAssociationModes.Associate,
            Assert.Single(associated.ReferencedCostDocuments ?? []).Mode);
        Assert.Equal(before.Lines.Single().RecognizedInventoryCostAmount,
            associated.Lines.Single().RecognizedInventoryCostAmount);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Cost_edit_keeps_the_receipt_and_can_complete_its_missing_cost_center(
        bool missingCostCenter, bool changeUnitCost)
    {
        using var client = fixture.CreateAdminClient(
            PurchasingPermissionCodes.ReadGoodsReceipts,
            PurchasingPermissionCodes.CreateGoodsReceipts,
            PurchasingPermissionCodes.ConfirmGoodsReceipts);
        var original = await CreateIsolatedCostEditRequestAsync();
        var line = original.Lines.Single();
        original = original with
        {
            PurchaseEvidenceType = PurchaseEvidenceTypes.InternalReceiptVoucher,
            SupplierInvoiceNumber = null,
            Lines = [line with { DiscountAmount = 0m, TaxCode = "IVA-0",
                TaxRate = 0m, TaxTreatment = PurchasingTaxTreatments.NotApplicable }]
        };
        using (var accepted = CreateMessage(original, $"cost-edit-original-{original.DocumentId:N}"))
        using (var response = await client.SendAsync(accepted))
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("Completed", (await ReadJobAsync(original.DocumentId)).Status);
        var before = (await client.GetFromJsonAsync<GoodsReceiptDetail>(
            $"/api/commerce/v1/goods-receipts/{original.DocumentId:D}"))!;
        // A historical balance in another warehouse must not block this receipt's origin.
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new SqlCommand("""
                DECLARE @OtherWarehouseId uniqueidentifier=NEWID();
                INSERT dbo.Warehouses(WarehouseId,BusinessId,Code,Name,AllowNegativeStockSales,
                    IsSystem,UseForSales,UseForGoodsReceipts,IsInventoryVisible,
                    PriceFormationCostBasis,IsActive,CreatedAt)
                VALUES(@OtherWarehouseId,@BusinessId,CONCAT(N'COST-',LEFT(CONVERT(nvarchar(36),@OtherWarehouseId),8)),
                    N'Bodega histórica de otra recepción',0,0,1,1,1,N'WeightedAverageCost',1,SYSUTCDATETIME());
                INSERT dbo.InventoryBalances(BusinessId,WarehouseId,ProductId,QuantityOnHand,
                    AverageUnitCost,InventoryValue,LastProcessingSequence,UpdatedAt)
                VALUES(@BusinessId,@OtherWarehouseId,@ProductId,1,1000,1000,1,SYSUTCDATETIME());
                """, connection);
            command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            command.Parameters.AddWithValue("@ProductId", line.ProductId);
            await command.ExecuteNonQueryAsync();
            if (missingCostCenter)
            {
                await using var legacy = new SqlCommand("""
                    UPDATE dbo.GoodsReceipts SET CostCenterId=NULL WHERE GoodsReceiptId=@ReceiptId;
                    UPDATE dbo.DocumentProcessingPayloads
                    SET PayloadJson=JSON_MODIFY(PayloadJson,'$.costCenterId',NULL)
                    WHERE DocumentId=@ReceiptId AND DocumentType=N'GoodsReceipt';
                    """, connection);
                legacy.Parameters.AddWithValue("@ReceiptId", original.DocumentId);
                Assert.Equal(2, await legacy.ExecuteNonQueryAsync());
            }
        }
        var originalPayable = await ScalarAsync<decimal>(
            "SELECT OutstandingAmount FROM dbo.Payables WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceipt'",
            original.DocumentId);
        var state = (await client.GetFromJsonAsync<GoodsReceiptCostEditState>(
            $"/api/commerce/v1/goods-receipts/{original.DocumentId:D}/cost-edit"))!;
        Assert.Equal(0, state.BaseCostRevisionNumber);
        var draftId = Guid.NewGuid();
        var costDifference = changeUnitCost ? 100m : 0m;
        var changedLine = original.Lines.Single() with { UnitCost = original.Lines.Single().UnitCost + costDifference };
        var draftRequest = new SaveGoodsReceiptDraftRequest(draftId, fixture.BusinessId,
            original.WarehouseId, original.SupplierId, null, original.SupplierInvoiceDate,
            original.ReceivedAt, true, original.DueDate, "COP", original.Notes, [changedLine],
            null, original.PurchaseEvidenceType, original.PurchaseOrderId,
            original.ExchangeRate, before.ExchangeRateDate, original.ExchangeRateSource,
            PartySiteId: original.PartySiteId,
            CostEditOfReceiptId: original.DocumentId, BaseCostRevisionNumber: 0, CostCenterId: fixture.BusinessId);
        using (var invalid = await client.PutAsJsonAsync(
            $"/api/commerce/v1/goods-receipts/drafts/{draftId:D}",
            draftRequest with { Lines = [changedLine with { ProductId = fixture.ProductId }] }))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var save = await client.PutAsJsonAsync(
            $"/api/commerce/v1/goods-receipts/drafts/{draftId:D}", draftRequest);
        Assert.True(save.IsSuccessStatusCode, await save.Content.ReadAsStringAsync());
        var draft = (await save.Content.ReadFromJsonAsync<GoodsReceiptDraft>())!;
        var revisionId = Guid.NewGuid();
        var change = original with
        {
            DocumentId = revisionId, CurrencyCode = "COP", Lines = [changedLine],
            ExchangeRateDate = before.ExchangeRateDate,
            DraftConcurrencyToken = draft.ConcurrencyToken,
            CostEditOfReceiptId = original.DocumentId, CostEditDraftId = draftId,
            BaseCostRevisionNumber = 0
        };
        var database = new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog;
        using (var activity = new System.Diagnostics.Activity("receipt-cost-edit-measurement")
            .SetIdFormat(System.Diagnostics.ActivityIdFormat.W3C).Start())
        using (var counter = new InventoryBalanceProcessingTests.CommandCounter(
            database, activity.TraceId))
        using (var message = CreateMessage(change, $"cost-edit-{revisionId:N}"))
        {
            message.Headers.Add("traceparent", activity.Id);
            var started = System.Diagnostics.Stopwatch.StartNew();
            using var response = await client.SendAsync(message);
            started.Stop();
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            Assert.InRange(counter.Count, 1, 55);
            output.WriteLine($"Edición de costos, una partida: {counter.Count} viajes SQL, {started.Elapsed.TotalMilliseconds:F1} ms.");
        }
        Assert.Equal("Completed", await ScalarAsync<string>(
            "SELECT CONCAT(Status,CASE WHEN Status=N'Completed' THEN N'' ELSE N': '+COALESCE(LastError,N'') END) FROM dbo.DocumentProcessingJobs WHERE DocumentId=@Id AND DocumentType=N'GoodsReceiptCostRevision'",
            revisionId));
        using (var replay = CreateMessage(change, $"cost-edit-{revisionId:N}"))
        using (var response = await client.SendAsync(replay))
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.GoodsReceipts WHERE GoodsReceiptId=@Id", original.DocumentId));
        Assert.Equal(0, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.GoodsReceipts WHERE GoodsReceiptId=@Id", revisionId));
        Assert.Equal(before.Lines.Single().Quantity, await ScalarAsync<decimal>(
            "SELECT Quantity FROM dbo.GoodsReceiptLines WHERE GoodsReceiptId=@Id", original.DocumentId));
        Assert.Equal(changedLine.UnitCost, await ScalarAsync<decimal>(
            "SELECT UnitCost FROM dbo.GoodsReceiptLines WHERE GoodsReceiptId=@Id", original.DocumentId));
        Assert.Equal(originalPayable + changedLine.Quantity * costDifference, await ScalarAsync<decimal>(
            "SELECT OutstandingAmount FROM dbo.Payables WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceipt'",
            original.DocumentId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM purchasing.GoodsReceiptCostRevisions WHERE GoodsReceiptId=@Id", original.DocumentId));
        Assert.Equal(changeUnitCost ? "Posted" : "CommercialEffectsApplied", await ScalarAsync<string>(
            "SELECT Status FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceiptCostRevision'",
            revisionId));
        Assert.Equal(fixture.BusinessId, (await client.GetFromJsonAsync<GoodsReceiptDetail>(
            $"/api/commerce/v1/goods-receipts/{original.DocumentId:D}"))!.CostCenterId);
        if (missingCostCenter)
            Assert.Equal(0, await ScalarAsync<int>("""
                SELECT COUNT(*) FROM dbo.DocumentProcessingPayloads WHERE DocumentId=@Id
                AND DocumentType=N'GoodsReceipt' AND JSON_VALUE(PayloadJson,'$.costCenterId') IS NOT NULL
                """, original.DocumentId));

        var nextState = (await client.GetFromJsonAsync<GoodsReceiptCostEditState>(
            $"/api/commerce/v1/goods-receipts/{original.DocumentId:D}/cost-edit"))!;
        Assert.Equal(1, nextState.BaseCostRevisionNumber);
        var discountDraftId = Guid.NewGuid();
        var discount = new GoodsReceiptFinancialDiscountRequest(10m, null, true);
        using var discountSave = await client.PutAsJsonAsync(
            $"/api/commerce/v1/goods-receipts/drafts/{discountDraftId:D}",
            draftRequest with { DraftId = discountDraftId, BaseCostRevisionNumber = 1,
                FinancialDiscount = discount });
        Assert.True(discountSave.IsSuccessStatusCode,
            await discountSave.Content.ReadAsStringAsync());
        var discountDraft = (await discountSave.Content.ReadFromJsonAsync<GoodsReceiptDraft>())!;
        var discountRevisionId = Guid.NewGuid();
        using (var discountMessage = CreateMessage(change with {
            DocumentId = discountRevisionId, CostEditDraftId = discountDraftId,
            BaseCostRevisionNumber = 1, DraftConcurrencyToken = discountDraft.ConcurrencyToken,
            FinancialDiscount = discount
        }, $"cost-edit-discount-{discountRevisionId:N}"))
        using (var discountResponse = await client.SendAsync(discountMessage))
            Assert.Equal(HttpStatusCode.Accepted, discountResponse.StatusCode);
        Assert.Equal("Completed", await ScalarAsync<string>(
            "SELECT CONCAT(Status,CASE WHEN Status=N'Completed' THEN N'' ELSE N': '+COALESCE(LastError,N'') END) FROM dbo.DocumentProcessingJobs WHERE DocumentId=@Id AND DocumentType=N'GoodsReceiptCostRevision'",
            discountRevisionId));
        var afterDiscount = (await client.GetFromJsonAsync<GoodsReceiptDetail>(
            $"/api/commerce/v1/goods-receipts/{original.DocumentId:D}"))!;
        Assert.NotNull(afterDiscount.FinancialDiscount);
        Assert.Equal(originalPayable + changedLine.Quantity * costDifference -
            afterDiscount.FinancialDiscount.FunctionalAmount,
            await ScalarAsync<decimal>(
                "SELECT OutstandingAmount FROM dbo.Payables WHERE SourceDocumentId=@Id AND SourceDocumentType=N'GoodsReceipt'",
                original.DocumentId));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.GoodsReceipts WHERE GoodsReceiptId=@Id", original.DocumentId));
    }

    private async Task SetOriginalReceiptPeriodAsync(Guid receiptId, bool closed)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            UPDATE period SET Status=@Status,
                ClosedAt=CASE WHEN @Status=N'Closed' THEN SYSDATETIMEOFFSET() END,
                ClosedByUserId=CASE WHEN @Status=N'Closed' THEN @UserId END
            FROM dbo.AccountingPeriods period
            JOIN dbo.AccountingEntries entry ON entry.PeriodId=period.PeriodId
              AND entry.TenantId=period.TenantId
            WHERE entry.SourceDocumentId=@ReceiptId AND entry.SourceDocumentType=N'GoodsReceipt';
            """, connection);
        command.Parameters.AddWithValue("@Status", closed ? "Closed" : "Open");
        command.Parameters.AddWithValue("@UserId", fixture.UserId);
        command.Parameters.AddWithValue("@ReceiptId", receiptId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private async Task<ConfirmGoodsReceiptRequest> CreateIsolatedCostEditRequestAsync()
    {
        var request = CreateRequest();
        var productId = Guid.NewGuid();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            DECLARE @TaxId uniqueidentifier=NEWID();
            INSERT dbo.TaxProfiles(TaxProfileId,TenantId,Code,DianTaxCode,Name,Rate,IsActive,CreatedAt)
            VALUES(@TaxId,@TenantId,LEFT(CONVERT(nvarchar(36),@TaxId),32),N'01',N'IVA prueba costo',19,1,SYSDATETIMEOFFSET());
            INSERT dbo.Products(ProductId,TenantId,ProductCode,Reference,Sku,Name,Description,BaseUnitCode,
              TaxProfileId,PurchaseTaxProfileId,ManageStock,IsWeighable,IsActive,Source,Currency,CreatedAt)
            SELECT @ProductId,source.TenantId,CONVERT(nvarchar(36),@ProductId),
              CONVERT(nvarchar(36),@ProductId),CONVERT(nvarchar(36),@ProductId),
              N'Producto edición de costo',source.Description,COALESCE(source.BaseUnitCode,N'EA'),
              COALESCE(source.TaxProfileId,@TaxId),source.PurchaseTaxProfileId,
              source.ManageStock,source.IsWeighable,1,source.Source,source.Currency,SYSDATETIMEOFFSET()
            FROM dbo.Products source WHERE source.ProductId=@Parent;
            INSERT dbo.ProductPrices(ProductPriceId,BusinessId,ProductId,Amount,PreparedAmount,CurrencyCode,
              CostBasisType,CostBasisAmount,TargetMarginPercent,EffectiveMarginPercent,InputMode,
              RoundingIncrement,RoundingMode,ValidFrom,IsActive,CreatedAt)
            SELECT NEWID(),source.BusinessId,@ProductId,source.Amount,source.PreparedAmount,source.CurrencyCode,
              source.CostBasisType,source.CostBasisAmount,source.TargetMarginPercent,source.EffectiveMarginPercent,
              source.InputMode,source.RoundingIncrement,source.RoundingMode,SYSDATETIMEOFFSET(),1,SYSDATETIMEOFFSET()
            FROM dbo.ProductPrices source
            WHERE source.ProductId=@Parent AND source.BusinessId=@BusinessId AND source.IsActive=1;
            INSERT dbo.SupplierProducts(SupplierProductId,ProductId,SupplierId,TenantId,IsPrimary,IsActive,CreatedAt)
            VALUES(NEWID(),@ProductId,@SupplierId,@TenantId,1,1,SYSDATETIMEOFFSET());
            """, connection);
        command.Parameters.AddWithValue("@ProductId", productId);
        command.Parameters.AddWithValue("@Parent", fixture.ProductId);
        command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        command.Parameters.AddWithValue("@SupplierId", fixture.SupplierId);
        await command.ExecuteNonQueryAsync();
        return request with { Lines = request.Lines.Select(line => line with
            { ProductId = productId }).ToArray() };
    }
}
