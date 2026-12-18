using System.Data;
using System.Text.Json;
using Auraly.Application.DocumentProcessing;
using Auraly.Commerce.Accounting.Infrastructure;
using Auraly.Contracts.DocumentProcessing;
using Auraly.Contracts.Purchasing;
using Auraly.Domain.Inventory;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed partial class SqlGoodsReceiptDocumentHandler
{
    internal async Task HandleCostRevisionAsync(ConfirmedDocument document,
        CancellationToken cancellationToken)
    {
        var revision = GoodsReceiptContractSerializer.DeserializeCostRevision(document.Payload);
        var edit = revision.CostEdit;
        if (revision.RevisionId != document.DocumentId.Value ||
            revision.BusinessId != document.BusinessId.Value ||
            revision.TenantId != document.TenantId.Value ||
            (edit is null && (revision.ReferencedCostDocuments.Count == 0 ||
            revision.ReferencedCostDocuments.All(item => item.Mode == GoodsReceiptCostAssociationModes.Associate))))
            throw new InvalidOperationException("The cost revision does not match its document envelope.");
        var session = sessions.Current;
        var previousLines = edit?.PreviousLines.ToDictionary(line => line.LineNumber);
        var currentLines = (edit?.CurrentLines ?? revision.ReceiptLines).ToDictionary(line => line.LineNumber);
        var quantityDelta = new Dictionary<int, decimal>();
        var unitCostDelta = new Dictionary<int, decimal>();
        var supplierCostChanges = new HashSet<int>();
        if (edit is not null)
        {
            foreach (var line in edit.CurrentLines)
            {
                previousLines!.TryGetValue(line.LineNumber, out var previous);
                quantityDelta.Add(line.LineNumber, line.Quantity - (previous?.Quantity ?? 0));
                unitCostDelta.Add(line.LineNumber, previous is null ? 0 :
                    line.RecognizedInventoryCostAmount / line.Quantity -
                    previous.RecognizedInventoryCostAmount / previous.Quantity);
                if (previous is not null && (IsSupplierBonus(line) != IsSupplierBonus(previous) ||
                    SupplierReceiptUnitCost(line) != SupplierReceiptUnitCost(previous)))
                    supplierCostChanges.Add(line.LineNumber);
            }
            foreach (var line in edit.PreviousLines.Where(line => !currentLines.ContainsKey(line.LineNumber)))
            {
                quantityDelta.Add(line.LineNumber, -line.Quantity);
                unitCostDelta.Add(line.LineNumber, 0);
            }
        }
        var affected = edit is null ? revision.ReferencedCostDocuments
            .SelectMany(item => item.Lines)
            .SelectMany(item => item.Allocations)
            .Where(item => item.FunctionalAmount > 0m)
            .Select(item => item.ReceiptLineNumber).Distinct().Order().ToArray()
            : quantityDelta.Keys.Where(number => quantityDelta[number] != 0m || unitCostDelta[number] != 0m).Order().ToArray();
        if (edit is null && (affected.Length == 0 || affected.Any(number => !currentLines.ContainsKey(number))))
            throw new InvalidOperationException("The cost revision has no valid merchandise allocation.");

        var expectedByLine = revision.ReferencedCostDocuments
            .SelectMany(document => document.Lines)
            .SelectMany(line => line.Allocations)
            .GroupBy(allocation => allocation.ReceiptLineNumber)
            .ToDictionary(group => group.Key, group => group.Sum(allocation => allocation.FunctionalAmount));
        var affectedLines = affected.Select(number => currentLines.TryGetValue(number, out var current)
            ? current : previousLines![number]).ToArray();
        var pricingLines = affectedLines.Concat(supplierCostChanges.Where(number =>
            quantityDelta[number] == 0m && unitCostDelta[number] == 0m).Select(number => currentLines[number]))
            .OrderBy(line => line.LineNumber).ToArray();
        var targets = await SqlProductLinkResolution.ResolveInventoryBatchAsync(session,
            revision.BusinessId, pricingLines.Select(line => line.ProductId).ToArray(),
            cancellationToken);
        var states = await LoadLineStatesAsync(session, revision.BusinessId, revision.WarehouseId,
            revision.SupplierId, targets, cancellationToken);
        var quantityPostings = affectedLines.Where(line => states[line.ProductId].ManageStock &&
                quantityDelta.GetValueOrDefault(line.LineNumber) != 0m)
            .OrderBy(line => quantityDelta[line.LineNumber] > 0m)
            .Select(line =>
            {
                var delta = quantityDelta[line.LineNumber];
                return new InventoryLedgerPosting(revision.BusinessId, revision.WarehouseId,
                    line.ProductId, revision.RevisionId, PurchasingDocumentTypes.GoodsReceiptCostRevision,
                    line.LineNumber, "GoodsReceiptQuantityCorrection", delta,
                    delta > 0m ? line.RecognizedInventoryCostAmount / line.Quantity : null,
                    delta > 0m ? InventoryValuationMode.WeightedAverageReceipt : InventoryValuationMode.AverageCost,
                    revision.OccurredAt);
            }).ToArray();
        var quantityValuations = await inventoryWriter.PostBatchAsync(session, quantityPostings, cancellationToken);
        var averageByProduct = new Dictionary<Guid, (decimal Before, decimal After)>();
        for (var index = 0; index < quantityPostings.Length; index++)
            RecordAverage(quantityPostings[index], quantityValuations[index]);

        var valueAffected = edit is null ? affected : affected.Where(number => unitCostDelta[number] != 0m).ToArray();
        var origins = valueAffected.Length == 0
            ? new Dictionary<int, RevisionOrigin>()
            : await LoadRevisionOriginsAsync(session, revision, valueAffected, cancellationToken);
        if (edit is null && affected.Any(number => origins[number].NewAllocation != expectedByLine[number]))
            throw new InvalidOperationException(
                "La revisión y sus asignaciones aceptadas no concilian; no se ajustó el inventario.");
        var capitalizedByProduct = new Dictionary<Guid, decimal>();
        var firstProductLine = new Dictionary<Guid, GoodsReceiptLineSnapshot>();
        foreach (var line in affectedLines)
        {
            if (states[line.ProductId].ManageStock && origins.TryGetValue(line.LineNumber, out var origin))
            {
                if (origin.InventoryProductId is null || !origin.Traceable ||
                    origin.InventoryProductId != targets[line.ProductId].ProductId)
                    throw new InvalidOperationException(
                        $"La línea {line.LineNumber} no conserva el origen de inventario necesario para ajustar su costo con seguridad.");
                if (origin.RemainingQuantity < 0m || (edit is null && origin.RemainingQuantity > origin.ReceivedQuantity) ||
                    origin.ReceivedQuantity <= 0m)
                    throw new InvalidOperationException("El origen de la recepción no concilia con sus existencias actuales.");
                var retained = edit is null
                    ? origin.NewAllocation * origin.RemainingQuantity / origin.ReceivedQuantity
                    : unitCostDelta[line.LineNumber] * Math.Min(origin.RemainingQuantity /
                        targets[line.ProductId].Factor, Math.Min(line.Quantity, previousLines![line.LineNumber].Quantity));
                retained = decimal.Round(retained, 4, MidpointRounding.AwayFromZero);
                if (retained != 0m)
                {
                    var productId = origin.InventoryProductId.Value;
                    capitalizedByProduct[productId] = capitalizedByProduct.GetValueOrDefault(productId) + retained;
                    firstProductLine.TryAdd(productId, line);
                }
            }
        }
        var postings = capitalizedByProduct.Where(item => item.Value != 0m)
            .OrderBy(item => item.Key).Select(item =>
            new InventoryLedgerPosting(revision.BusinessId, revision.WarehouseId,
                firstProductLine[item.Key].ProductId, revision.RevisionId,
                PurchasingDocumentTypes.GoodsReceiptCostRevision,
                firstProductLine[item.Key].LineNumber, "GoodsReceiptCostRevision", 0m, null,
                InventoryValuationMode.ValueAdjustment, revision.OccurredAt,
                ValueAdjustmentAmount: item.Value, AllowPartialValueAdjustment: edit is not null)).ToArray();
        var valued = await inventoryWriter.PostBatchAsync(session, postings, cancellationToken);
        for (var index = 0; index < postings.Length; index++)
            RecordAverage(postings[index], valued[index]);

        var lastLineByProduct = pricingLines.GroupBy(line => line.ProductId)
            .ToDictionary(group => group.Key, group => group.Last().LineNumber);
        var changedLandedCosts = edit is null ? null : await PersistCostEditProjectionAsync(session,
            revision, edit, lastLineByProduct.Keys.ToArray(), cancellationToken);
        var effects = new List<ReceiptLineEffects>(pricingLines.Length);
        var families = new List<SqlLinkedProductCostPreparation.Family>(pricingLines.Length);
        foreach (var line in pricingLines)
        {
            var usableLine = currentLines.ContainsKey(line.LineNumber) && !IsSupplierBonus(line);
            var state = states[line.ProductId];
            var target = targets[line.ProductId];
            var hasAverage = averageByProduct.TryGetValue(target.ProductId, out var average);
            var useAverage = state.ManageStock && state.PriceFormationCostBasis == "WeightedAverageCost";
            decimal? cost = null;
            if (edit is null)
            {
                if (!usableLine) continue;
                useAverage &= hasAverage;
                cost = useAverage ? average.After * target.Factor : decimal.Round(
                    (line.RecognizedInventoryCostAmount + origins[line.LineNumber].CumulativeAllocation) /
                    line.Quantity, 6, MidpointRounding.AwayFromZero);
            }
            else if (lastLineByProduct[line.ProductId] == line.LineNumber)
            {
                if (useAverage && hasAverage && average.Before != average.After)
                    cost = average.After * target.Factor;
                if (!useAverage && changedLandedCosts!.TryGetValue(line.ProductId, out var landedCost))
                    cost = landedCost;
            }
            ReceiptPriceProposal? proposal = null;
            if (cost is { } observed)
            {
                if (state.CostParentProductId is { } parent)
                    families.Add(new(parent, null, line.ProductId, revision.GoodsReceiptId, line.LineNumber));
                else
                {
                    proposal = PrepareReceiptPrice(state, observed, useAverage);
                    families.Add(new(line.ProductId, observed, null, revision.GoodsReceiptId, line.LineNumber));
                }
            }
            if (usableLine || cost.HasValue)
                effects.Add(new(ids.NewId(), line.LineNumber, line.ProductId,
                    usableLine ? SupplierReceiptUnitCost(line) : null, state.PreviousObservedUnitCost, proposal));
        }
        var now = timeProvider.GetUtcNow();
        if (families.Count > 0)
            await SqlLinkedProductCostPreparation.PrepareFamiliesAsync(session.Connection,
                session.Transaction, revision.BusinessId, families,
                revision.AcceptedByUserId, now, cancellationToken);
        if (effects.Count > 0)
            await PersistLineEffectsAsync(session, revision.BusinessId, revision.SupplierId,
                revision.GoodsReceiptId, revision.AcceptedByUserId, revision.OccurredAt,
                effects, now, cancellationToken, revision.RevisionNumber,
                persistSupplierCosts: false, captureAddedObservations: edit is not null);
        await SqlSalesReportingJobWriter.InsertAsync(session, document, ids, timeProvider, cancellationToken);
        var newInvoices = revision.NewAdditionalCostDocuments ?? [];
        if (newInvoices.Count > 0)
        {
            await SqlWithholdingRuleStore.InsertDocumentSnapshotsAsync(session.Connection,
                session.Transaction, revision.BusinessId,
                newInvoices.Select(invoice => new SqlWithholdingRuleStore.DocumentSnapshotSource(
                    invoice.CostDocumentId, PurchasingDocumentTypes.GoodsReceiptCostDocument,
                    invoice.IssuedAt, invoice.Withholding)).ToArray(), cancellationToken);
            await SqlAccountingPostingJobWriter.InsertSourcesAsync(session.Connection,
                session.Transaction, newInvoices.Select(invoice =>
                    new SqlAccountingPostingJobWriter.Source(revision.TenantId,
                        revision.BusinessId, invoice.CostDocumentId,
                        PurchasingDocumentTypes.GoodsReceiptCostDocument,
                        GoodsReceiptContractSerializer.SerializeCostDocument(
                            new GoodsReceiptCostDocumentAccountingPayload(revision.TenantId,
                                revision.BusinessId, revision.GoodsReceiptId, invoice)),
                        invoice.IssuedAt, ids.NewId())).ToArray(), now,
                AccountingJobRequirement.PreserveCommercialEffects, cancellationToken);
        }
        await SqlAccountingPostingJobWriter.InsertSourceAsync(session.Connection,
            session.Transaction, revision.TenantId, revision.BusinessId, revision.RevisionId,
            PurchasingDocumentTypes.GoodsReceiptCostRevision, document.Payload,
            revision.OccurredAt, ids, timeProvider, cancellationToken);
        await using var finish = new SqlCommand("""
            UPDATE purchasing.GoodsReceiptCostRevisions SET Status=N'Processed',ProcessedAt=@Now
            WHERE RevisionId=@RevisionId AND GoodsReceiptId=@ReceiptId AND BusinessId=@BusinessId
              AND RevisionNumber=@RevisionNumber AND Status=N'Accepted';
            """, session.Connection, session.Transaction);
        finish.Parameters.AddWithValue("@RevisionId", revision.RevisionId);
        finish.Parameters.AddWithValue("@ReceiptId", revision.GoodsReceiptId);
        finish.Parameters.AddWithValue("@BusinessId", revision.BusinessId);
        finish.Parameters.AddWithValue("@RevisionNumber", revision.RevisionNumber);
        finish.Parameters.AddWithValue("@Now", now);
        if (await finish.ExecuteNonQueryAsync(cancellationToken) != 1)
            throw new DBConcurrencyException("La revisión del costo cambió antes de procesarse.");
        await InsertOutboxAsync(session, revision.BusinessId, revision.GoodsReceiptId, document, cancellationToken);

        void RecordAverage(InventoryLedgerPosting posting, InventoryLedgerPostingResult valuation)
        {
            var productId = targets[posting.ProductId].ProductId;
            var before = averageByProduct.TryGetValue(productId, out var initial)
                ? initial.Before : valuation.AverageUnitCostBefore;
            averageByProduct[productId] = (before, valuation.AverageUnitCostAfter);
        }
    }

    private static async Task<IReadOnlyDictionary<int, RevisionOrigin>> LoadRevisionOriginsAsync(
        SqlDocumentProcessingSessionAccessor.Session session,
        GoodsReceiptCostRevisionPayload revision, IReadOnlyList<int> affected,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("""
            DECLARE @Affected TABLE(LineNumber int PRIMARY KEY);
            INSERT @Affected SELECT value FROM OPENJSON(@LinesJson) WITH(value int '$');
            WITH quantitySources AS
            (
              SELECT entry.*
              FROM purchasing.ReceiptLineEntries(@ReceiptId,@BusinessId) entry
              JOIN @Affected target ON target.LineNumber=entry.LineNumber
              WHERE entry.RevisionNumber<@RevisionNumber
            ), source AS
            (
              SELECT target.LineNumber,entry.InventoryMovementId,entry.ProductId,entry.QuantityChange
              FROM @Affected target
              OUTER APPLY (
                SELECT TOP(1) * FROM quantitySources candidate WHERE candidate.LineNumber=target.LineNumber
                ORDER BY candidate.RevisionNumber
              ) entry
            ), retained AS
            (
              SELECT quantitySources.LineNumber,SUM(position.Quantity) Quantity
              FROM quantitySources
              JOIN inventory.OriginPositions position WITH(UPDLOCK,HOLDLOCK)
                ON position.SourceMovementId=quantitySources.InventoryMovementId
              JOIN dbo.InventoryBalances balance WITH(UPDLOCK,HOLDLOCK)
                ON balance.BusinessId=position.BusinessId
               AND balance.WarehouseId=position.WarehouseId AND balance.ProductId=position.ProductId
               AND balance.OriginContextId=position.ContextId
               AND balance.OriginSnapshotSequence=balance.LastProcessingSequence
              JOIN dbo.Warehouses warehouse ON warehouse.WarehouseId=position.WarehouseId
              WHERE position.BusinessId=@BusinessId
                AND NOT(warehouse.IsSystem=1 AND warehouse.Code=N'AVE')
              GROUP BY quantitySources.LineNumber
            ), tracked AS
            (
              SELECT origin.InventoryMovementId FROM inventory.MovementOrigins origin
              WHERE origin.InventoryMovementId IN
                    (SELECT InventoryMovementId FROM source WHERE InventoryMovementId IS NOT NULL)
              GROUP BY origin.InventoryMovementId
            ), allocated AS
            (
              SELECT allocation.ReceiptLineNumber,SUM(allocation.FunctionalAmount) Amount,
                SUM(CASE WHEN cost.CostRevisionId=@RevisionId THEN allocation.FunctionalAmount ELSE 0 END) NewAmount
              FROM purchasing.GoodsReceiptCostAllocations allocation
              JOIN purchasing.GoodsReceiptCostDocuments cost
                ON cost.CostDocumentId=allocation.CostDocumentId
              JOIN purchasing.GoodsReceiptCostRevisions previous
                ON previous.RevisionId=cost.CostRevisionId
               AND previous.RevisionNumber<=@RevisionNumber
               AND previous.GoodsReceiptId=@ReceiptId
              WHERE allocation.GoodsReceiptId=@ReceiptId
                AND allocation.ReceiptLineNumber IN(SELECT LineNumber FROM @Affected)
              GROUP BY allocation.ReceiptLineNumber
            )
            SELECT source.LineNumber,source.ProductId,source.QuantityChange,
              COALESCE(retained.Quantity,0),
              CONVERT(bit,CASE WHEN tracked.InventoryMovementId IS NULL THEN 0 ELSE 1 END),
              COALESCE(allocated.Amount,0),COALESCE(allocated.NewAmount,0)
            FROM source LEFT JOIN retained ON retained.LineNumber=source.LineNumber
            LEFT JOIN tracked ON tracked.InventoryMovementId=source.InventoryMovementId
            LEFT JOIN allocated ON allocated.ReceiptLineNumber=source.LineNumber
            ORDER BY source.LineNumber;
            SELECT DISTINCT source.ProductId
            FROM dbo.InventoryMovements source
            JOIN dbo.InventoryBalances balance ON balance.BusinessId=@BusinessId
              AND balance.WarehouseId=source.WarehouseId
              AND balance.ProductId=source.ProductId AND balance.QuantityOnHand>0
            WHERE source.BusinessId=@BusinessId AND source.DocumentId=@ReceiptId
              AND source.DocumentType=N'GoodsReceipt'
              AND source.LineNumber IN(SELECT LineNumber FROM @Affected)
              AND (balance.OriginContextId IS NULL OR
                   balance.OriginSnapshotSequence<>balance.LastProcessingSequence);
            """, session.Connection, session.Transaction);
        command.Parameters.AddWithValue("@BusinessId", revision.BusinessId);
        command.Parameters.AddWithValue("@ReceiptId", revision.GoodsReceiptId);
        command.Parameters.AddWithValue("@RevisionId", revision.RevisionId);
        command.Parameters.AddWithValue("@RevisionNumber", revision.RevisionNumber);
        command.Parameters.Add("@LinesJson", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(affected);
        var result = new Dictionary<int, RevisionOrigin>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(reader.GetInt32(0), new(
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.IsDBNull(2) ? 0m : reader.GetDecimal(2),
                reader.GetDecimal(3), reader.GetBoolean(4),
                reader.GetDecimal(5), reader.GetDecimal(6)));
        await reader.NextResultAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException(
                "El inventario de esta compra no conserva el origen necesario para ajustar el costo con seguridad.");
        if (result.Count != affected.Count)
            throw new InvalidOperationException("La revisión no conserva todas sus partidas de compra.");
        return result;
    }

    private sealed record RevisionOrigin(Guid? InventoryProductId,
        decimal ReceivedQuantity, decimal RemainingQuantity, bool Traceable,
        decimal CumulativeAllocation, decimal NewAllocation);

    private static async Task<Dictionary<Guid, decimal>> PersistCostEditProjectionAsync(
        SqlDocumentProcessingSessionAccessor.Session session,
        GoodsReceiptCostRevisionPayload revision, GoodsReceiptCostEditSnapshot edit, Guid[] affectedProducts,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("""
            DECLARE @Desired TABLE(LineNumber int PRIMARY KEY,Quantity decimal(19,6),
              PresentationQuantity decimal(19,6),TotalGrossWeightKg decimal(19,6),TotalVolumeM3 decimal(19,6),UnitCost decimal(19,6),
              DiscountAmount decimal(19,4),CommercialDiscountPercent decimal(9,6),
              NetAmount decimal(19,4),TaxAmount decimal(19,4),LineTotal decimal(19,4),
              FunctionalNetAmount decimal(19,4),FunctionalTaxAmount decimal(19,4),
              FunctionalLineTotal decimal(19,4),AllocatedLandedCostAmount decimal(19,4),
              RecognizedInventoryCostAmount decimal(19,4));
            INSERT @Desired SELECT * FROM OPENJSON(@LinesJson) WITH(
              LineNumber int,Quantity decimal(19,6),PresentationQuantity decimal(19,6),
              TotalGrossWeightKg decimal(19,6),TotalVolumeM3 decimal(19,6),UnitCost decimal(19,6),DiscountAmount decimal(19,4),
              CommercialDiscountPercent decimal(9,6),NetAmount decimal(19,4),
              TaxAmount decimal(19,4),LineTotal decimal(19,4),
              FunctionalNetAmount decimal(19,4),FunctionalTaxAmount decimal(19,4),
              FunctionalLineTotal decimal(19,4),AllocatedLandedCostAmount decimal(19,4),
              RecognizedInventoryCostAmount decimal(19,4));
            IF (SELECT COUNT(*) FROM @Desired)<>@LineCount
              THROW 51680,N'La revisión no conserva todas las líneas de costo.',1;

            DECLARE @SharesPrices bit=(SELECT SharesProductPrices FROM dbo.Businesses
                WHERE BusinessId=@BusinessId AND TenantId=@TenantId);
            DECLARE @Before TABLE(ProductId uniqueidentifier PRIMARY KEY,ReceiptId uniqueidentifier,
              LineNumber int,LandedUnitCost decimal(19,6));
            INSERT @Before
            SELECT affected.ProductId,cost.GoodsReceiptId,cost.LineNumber,cost.LandedUnitCost
            FROM OPENJSON(@Products) WITH(ProductId uniqueidentifier '$') affected
            OUTER APPLY purchasing.LatestReceiptPriceCosts(
                @TenantId,@BusinessId,@SharesPrices,affected.ProductId,NULL) cost;

            DECLARE @Retired TABLE(LineNumber int PRIMARY KEY);
            INSERT @Retired SELECT line.LineNumber FROM dbo.GoodsReceiptLines line
            LEFT JOIN @Desired desired ON desired.LineNumber=line.LineNumber
            WHERE line.GoodsReceiptId=@ReceiptId AND line.IsRemoved=0
              AND (desired.LineNumber IS NULL OR ((line.UnitCost<>0 OR line.TaxAmount=0)
                AND desired.UnitCost=0 AND desired.TaxAmount>0));
            UPDATE line SET IsRemoved=0,Quantity=desired.Quantity,PresentationQuantity=desired.PresentationQuantity,
              TotalGrossWeightKg=desired.TotalGrossWeightKg,TotalVolumeM3=desired.TotalVolumeM3,
              UnitCost=desired.UnitCost,DiscountAmount=desired.DiscountAmount,
              CommercialDiscountPercent=desired.CommercialDiscountPercent,
              NetAmount=desired.NetAmount,TaxAmount=desired.TaxAmount,
              LineTotal=desired.LineTotal,FunctionalNetAmount=desired.FunctionalNetAmount,
              FunctionalTaxAmount=desired.FunctionalTaxAmount,
              FunctionalLineTotal=desired.FunctionalLineTotal,
              AllocatedLandedCostAmount=desired.AllocatedLandedCostAmount,
              RecognizedInventoryCostAmount=desired.RecognizedInventoryCostAmount
            FROM dbo.GoodsReceiptLines line JOIN @Desired desired
              ON desired.LineNumber=line.LineNumber
            WHERE line.GoodsReceiptId=@ReceiptId;
            IF @@ROWCOUNT<>@LineCount
              THROW 51680,N'La recepción cambió antes de aplicar su ajuste de costos.',1;
            UPDATE line SET IsRemoved=1
            FROM dbo.GoodsReceiptLines line
            WHERE line.GoodsReceiptId=@ReceiptId AND line.IsRemoved=0
              AND NOT EXISTS (SELECT 1 FROM @Desired desired WHERE desired.LineNumber=line.LineNumber);
            UPDATE proposal SET Status=N'Superseded'
            FROM dbo.PriceRevisionProposals proposal JOIN @Retired line ON line.LineNumber=proposal.SourceLineNumber
            WHERE proposal.SourceDocumentId=@ReceiptId AND proposal.Status IN(N'PendingReview',N'Approved')
              AND NOT EXISTS(SELECT 1 FROM dbo.ProductPricePreparations preparation
                  WHERE preparation.SourceProposalId=proposal.PriceRevisionProposalId
                    AND preparation.Status=N'Pending' AND preparation.CostBasisType=N'WeightedAverageCost');
            UPDATE preparation SET Status=N'Superseded',SupersededAt=@Now
            FROM dbo.ProductPricePreparations preparation JOIN @Retired line ON line.LineNumber=preparation.SourceLineNumber
            WHERE preparation.SourceDocumentId=@ReceiptId AND preparation.Status=N'Pending'
              AND COALESCE(preparation.CostBasisType,N'') NOT IN(N'WeightedAverageCost',N'LinkedProduct');
            UPDATE dbo.GoodsReceipts SET NetAmount=@Net,TaxAmount=@Tax,
              GrandTotal=@Grand,FunctionalNetAmount=@FunctionalNet,
              FunctionalTaxAmount=@FunctionalTax,FunctionalGrandTotal=@FunctionalGrand,
              Notes=CASE WHEN @NotesChanged=1 THEN @Notes ELSE Notes END,
              CostCenterId=COALESCE(CostCenterId,@InitialCostCenterId),
              PurchaseEvidenceType=COALESCE(@EvidenceType,PurchaseEvidenceType),
              SupplierInvoiceNumber=CASE WHEN @EvidenceType IS NOT NULL THEN @InvoiceNumber ELSE SupplierInvoiceNumber END,
              SupplierInvoiceDate=COALESCE(@IssuedAt,SupplierInvoiceDate),
              DueDate=COALESCE(@DueAt,DueDate),ReservedSupplierInvoiceNumber=NULL
            WHERE GoodsReceiptId=@ReceiptId AND BusinessId=@BusinessId
              AND Status=N'Processed'
              AND (@InitialCostCenterId IS NULL OR CostCenterId IS NULL OR CostCenterId=@InitialCostCenterId)
              AND (@InvoiceNumber IS NULL OR ReservedSupplierInvoiceNumber=@InvoiceNumber);
            IF @@ROWCOUNT<>1
              THROW 51680,N'La recepción no está disponible para ajustar costos.',1;

            DECLARE @Latest TABLE(ProductId uniqueidentifier PRIMARY KEY,ReceiptId uniqueidentifier,
              LineNumber int,ReceivedAt datetimeoffset,UnitCost decimal(19,6));
            INSERT @Latest SELECT affected.ProductId,cost.GoodsReceiptId,cost.LineNumber,cost.ReceivedAt,cost.SupplierUnitCost
            FROM @Before affected
            OUTER APPLY purchasing.LatestReceiptPriceCosts(@TenantId,@BusinessId,0,affected.ProductId,@SupplierId) cost;
            UPDATE cost SET SourceDocumentId=latest.ReceiptId,SourceLineNumber=latest.LineNumber,
              LatestUnitCost=latest.UnitCost,ObservedAt=latest.ReceivedAt,PreviousUnitCost=cost.LatestUnitCost
            FROM dbo.SupplierProductLatestCosts cost
            JOIN @Latest latest ON latest.ProductId=cost.ProductId AND latest.ReceiptId IS NOT NULL
            WHERE cost.BusinessId=@BusinessId AND cost.SupplierId=@SupplierId
              AND (cost.SourceDocumentId<>latest.ReceiptId OR cost.SourceLineNumber<>latest.LineNumber
                  OR cost.LatestUnitCost<>latest.UnitCost);
            INSERT dbo.SupplierProductLatestCosts(BusinessId,SupplierId,ProductId,LatestUnitCost,
              CurrencyCode,SourceDocumentId,SourceLineNumber,ObservedAt)
            SELECT @BusinessId,@SupplierId,latest.ProductId,latest.UnitCost,N'COP',
              latest.ReceiptId,latest.LineNumber,latest.ReceivedAt
            FROM @Latest latest WHERE latest.ReceiptId IS NOT NULL
              AND NOT EXISTS(SELECT 1 FROM dbo.SupplierProductLatestCosts cost WITH(UPDLOCK,HOLDLOCK)
                WHERE cost.BusinessId=@BusinessId AND cost.SupplierId=@SupplierId AND cost.ProductId=latest.ProductId);
            DELETE cost FROM dbo.SupplierProductLatestCosts cost
            JOIN @Latest latest ON latest.ProductId=cost.ProductId AND latest.ReceiptId IS NULL
            WHERE cost.BusinessId=@BusinessId AND cost.SupplierId=@SupplierId AND cost.SourceDocumentId=@ReceiptId;

            SELECT prior.ProductId,cost.LandedUnitCost FROM @Before prior
            CROSS APPLY purchasing.LatestReceiptPriceCosts(
                @TenantId,@BusinessId,@SharesPrices,prior.ProductId,NULL) cost
            WHERE EXISTS(SELECT prior.ReceiptId,prior.LineNumber,prior.LandedUnitCost
              EXCEPT SELECT cost.GoodsReceiptId,cost.LineNumber,cost.LandedUnitCost);
            """, session.Connection, session.Transaction);
        var lines = edit.CurrentLines;
        command.Parameters.Add("@LinesJson", SqlDbType.NVarChar, -1).Value =
            JsonSerializer.Serialize(lines);
        command.Parameters.AddWithValue("@LineCount", lines.Count);
        command.Parameters.Add("@Products", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(affectedProducts);
        command.Parameters.AddWithValue("@ReceiptId", revision.GoodsReceiptId);
        command.Parameters.AddWithValue("@BusinessId", revision.BusinessId);
        command.Parameters.AddWithValue("@TenantId", revision.TenantId);
        command.Parameters.AddWithValue("@SupplierId", revision.SupplierId);
        command.Parameters.AddWithValue("@Now", revision.OccurredAt);
        command.Parameters.AddWithValue("@Net", lines.Sum(line => line.NetAmount));
        command.Parameters.AddWithValue("@Tax", lines.Sum(line => line.TaxAmount));
        command.Parameters.AddWithValue("@Grand", lines.Sum(line => line.LineTotal));
        command.Parameters.AddWithValue("@FunctionalNet", lines.Sum(line => line.FunctionalNetAmount));
        command.Parameters.AddWithValue("@FunctionalTax", lines.Sum(line => line.FunctionalTaxAmount));
        command.Parameters.AddWithValue("@FunctionalGrand", edit.CurrentFunctionalGrandTotal);
        command.Parameters.AddWithValue("@NotesChanged", edit.NotesChange is not null);
        command.Parameters.Add("@InitialCostCenterId", SqlDbType.UniqueIdentifier).Value =
            (object?)revision.InitialCostCenterId ?? DBNull.Value;
        command.Parameters.Add("@Notes", SqlDbType.NVarChar, 1000).Value = (object?)edit.NotesChange?.Current ?? DBNull.Value;
        var invoice = edit.InvoiceChange?.Current;
        command.Parameters.Add("@EvidenceType", SqlDbType.NVarChar, 64).Value=(object?)invoice?.EvidenceType ?? DBNull.Value;
        command.Parameters.Add("@InvoiceNumber", SqlDbType.NVarChar, 80).Value=(object?)invoice?.Number ?? DBNull.Value;
        command.Parameters.Add("@IssuedAt", SqlDbType.DateTimeOffset).Value=(object?)invoice?.IssuedAt ?? DBNull.Value;
        command.Parameters.Add("@DueAt", SqlDbType.DateTimeOffset).Value=(object?)invoice?.DueAt ?? DBNull.Value;
        var changedCosts = new Dictionary<Guid, decimal>(affectedProducts.Length);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            changedCosts.Add(reader.GetGuid(0), reader.GetDecimal(1));
        return changedCosts;
    }
}

public sealed class SqlGoodsReceiptCostRevisionDocumentHandler(
    SqlGoodsReceiptDocumentHandler receipts) : IConfirmedDocumentHandler
{
    public string DocumentType => PurchasingDocumentTypes.GoodsReceiptCostRevision;
    public Task HandleAsync(ConfirmedDocument document, CancellationToken cancellationToken) =>
        receipts.HandleCostRevisionAsync(document, cancellationToken);
}
