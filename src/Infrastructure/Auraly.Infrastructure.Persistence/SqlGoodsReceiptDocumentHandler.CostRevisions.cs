using System.Data;
using System.Text.Json;
using Auraly.Application.DocumentProcessing;
using Auraly.Commerce.Accounting.Infrastructure;
using Auraly.Contracts.DocumentProcessing;
using Auraly.Contracts.Purchasing;
using Auraly.Domain.Inventory;
using Auraly.Domain.Pricing;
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
        if (edit is not null)
        {
            foreach (var line in edit.CurrentLines)
            {
                previousLines!.TryGetValue(line.LineNumber, out var previous);
                quantityDelta.Add(line.LineNumber, line.Quantity - (previous?.Quantity ?? 0));
                unitCostDelta.Add(line.LineNumber, previous is null ? 0 :
                    line.RecognizedInventoryCostAmount / line.Quantity -
                    previous.RecognizedInventoryCostAmount / previous.Quantity);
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
        var targets = await SqlProductLinkResolution.ResolveInventoryBatchAsync(session,
            revision.BusinessId, affectedLines.Select(line => line.ProductId).ToArray(),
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
        var valuationByProduct = new Dictionary<Guid, InventoryLedgerPostingResult>();
        for (var index = 0; index < quantityPostings.Length; index++)
            valuationByProduct[targets[quantityPostings[index].ProductId].ProductId] = quantityValuations[index];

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
            valuationByProduct[targets[postings[index].ProductId].ProductId] = valued[index];

        var effects = new List<ReceiptLineEffects>(affectedLines.Length);
        var families = new List<SqlLinkedProductCostPreparation.Family>(affectedLines.Length);
        foreach (var line in affectedLines)
        {
            if (!currentLines.ContainsKey(line.LineNumber) || IsSupplierBonus(line)) continue;
            var state = states[line.ProductId];
            var target = targets[line.ProductId];
            var acquisition = decimal.Round(
                (line.RecognizedInventoryCostAmount + (edit is null
                    ? origins[line.LineNumber].CumulativeAllocation : 0m)) /
                line.Quantity, 6, MidpointRounding.AwayFromZero);
            var hasValuation = valuationByProduct.TryGetValue(target.ProductId, out var valuation);
            var useAverage = state.ManageStock && state.PriceFormationCostBasis == "WeightedAverageCost" &&
                hasValuation;
            // Consumed ingredients keep their production history. With no retained
            // units to revalue, prepare future prices from the revised acquisition.
            var observed = useAverage
                ? valuation!.AverageUnitCostAfter * target.Factor
                : acquisition;
            ReceiptPriceProposal? proposal = null;
            if (state.CostParentProductId is { } parent)
                families.Add(new(parent, null, line.ProductId, revision.GoodsReceiptId, line.LineNumber));
            else
            {
                if (state.TargetMarginPercent is null or <= 0 or >= 100)
                    throw new InvalidOperationException("El producto requiere un margen válido para preparar el precio.");
                var targetMargin = state.TargetMarginPercent.Value;
                var raw = PriceMargin.CalculateGrossSalePrice(observed, targetMargin, state.SalesTaxRate);
                var rounded = PriceMargin.RoundPrice(raw, state.RoundingIncrement, state.RoundingMode);
                proposal = new(observed,
                    observed <= 0 ? null : PriceMargin.CalculateMarginPercentFromGross(
                        observed, state.CurrentSalePrice, state.SalesTaxRate),
                    targetMargin, raw, rounded,
                    PriceMargin.CalculateMarginPercentFromGross(observed, rounded, state.SalesTaxRate),
                    useAverage ? "WeightedAverageCost" : "LatestReceiptCost",
                    state.RoundingIncrement, state.RoundingMode);
                families.Add(new(line.ProductId, observed, null, revision.GoodsReceiptId, line.LineNumber));
            }
            effects.Add(new(ids.NewId(), line.LineNumber, line.ProductId,
                decimal.Round(line.FunctionalNetAmount / line.Quantity, 6, MidpointRounding.AwayFromZero),
                state.PreviousObservedUnitCost, proposal));
        }
        var now = timeProvider.GetUtcNow();
        if (edit is not null)
            await PersistCostEditProjectionAsync(session, revision, edit, cancellationToken);
        if (families.Count > 0)
            await SqlLinkedProductCostPreparation.PrepareFamiliesAsync(session.Connection,
                session.Transaction, revision.BusinessId, families,
                revision.AcceptedByUserId, now, cancellationToken);
        if (effects.Count > 0)
            await PersistLineEffectsAsync(session, revision.BusinessId, revision.SupplierId,
                revision.GoodsReceiptId, revision.AcceptedByUserId, revision.OccurredAt,
                effects, now, cancellationToken, revision.RevisionNumber,
                persistSupplierCosts: false, updateLatestSupplierCosts: edit is not null);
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

    private static async Task PersistCostEditProjectionAsync(
        SqlDocumentProcessingSessionAccessor.Session session,
        GoodsReceiptCostRevisionPayload revision, GoodsReceiptCostEditSnapshot edit,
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
            DECLARE @Removed TABLE(LineNumber int PRIMARY KEY,ProductId uniqueidentifier);
            UPDATE line SET IsRemoved=1
            OUTPUT inserted.LineNumber,inserted.ProductId INTO @Removed
            FROM dbo.GoodsReceiptLines line
            WHERE line.GoodsReceiptId=@ReceiptId AND line.IsRemoved=0
              AND NOT EXISTS (SELECT 1 FROM @Desired desired WHERE desired.LineNumber=line.LineNumber);
            UPDATE proposal SET Status=N'Superseded'
            FROM dbo.PriceRevisionProposals proposal JOIN @Removed line ON line.LineNumber=proposal.SourceLineNumber
            WHERE proposal.SourceDocumentId=@ReceiptId AND proposal.Status IN(N'PendingReview',N'Approved');
            UPDATE preparation SET Status=N'Superseded',SupersededAt=@Now
            FROM dbo.ProductPricePreparations preparation JOIN @Removed line ON line.LineNumber=preparation.SourceLineNumber
            WHERE preparation.SourceDocumentId=@ReceiptId AND preparation.Status=N'Pending';
            DECLARE @Latest TABLE(ProductId uniqueidentifier PRIMARY KEY,SourceDocumentId uniqueidentifier,
              SourceLineNumber int,ObservedAt datetimeoffset,UnitCost decimal(19,6));
            INSERT @Latest SELECT removed.ProductId,replacement.SourceDocumentId,replacement.SourceLineNumber,
                replacement.ObservedAt,replacement.UnitCost
            FROM (SELECT DISTINCT ProductId FROM @Removed) removed
            OUTER APPLY (
                SELECT TOP(1) observation.SourceDocumentId,observation.SourceLineNumber,observation.ObservedAt,
                    CONVERT(decimal(19,6),line.FunctionalNetAmount/NULLIF(line.Quantity,0)) UnitCost
                FROM dbo.SupplierCostObservations observation
                JOIN dbo.GoodsReceiptLines line ON line.GoodsReceiptId=observation.SourceDocumentId
                  AND line.LineNumber=observation.SourceLineNumber AND line.IsRemoved=0
                WHERE observation.BusinessId=@BusinessId AND observation.SupplierId=@SupplierId
                  AND observation.ProductId=removed.ProductId
                ORDER BY observation.ObservedAt DESC,observation.SourceDocumentId,observation.SourceLineNumber DESC
            ) replacement;
            UPDATE cost SET SourceDocumentId=latest.SourceDocumentId,SourceLineNumber=latest.SourceLineNumber,
              LatestUnitCost=latest.UnitCost,ObservedAt=latest.ObservedAt,PreviousUnitCost=NULL
            FROM dbo.SupplierProductLatestCosts cost
            JOIN @Removed removed ON removed.LineNumber=cost.SourceLineNumber AND removed.ProductId=cost.ProductId
            JOIN @Latest latest ON latest.ProductId=cost.ProductId AND latest.SourceDocumentId IS NOT NULL
            WHERE cost.BusinessId=@BusinessId AND cost.SupplierId=@SupplierId AND cost.SourceDocumentId=@ReceiptId;
            DELETE cost FROM dbo.SupplierProductLatestCosts cost
            JOIN @Removed removed ON removed.LineNumber=cost.SourceLineNumber AND removed.ProductId=cost.ProductId
            JOIN @Latest latest ON latest.ProductId=cost.ProductId AND latest.SourceDocumentId IS NULL
            WHERE cost.BusinessId=@BusinessId AND cost.SupplierId=@SupplierId AND cost.SourceDocumentId=@ReceiptId;
            UPDATE dbo.GoodsReceipts SET NetAmount=@Net,TaxAmount=@Tax,
              GrandTotal=@Grand,FunctionalNetAmount=@FunctionalNet,
              FunctionalTaxAmount=@FunctionalTax,FunctionalGrandTotal=@FunctionalGrand,
              Notes=CASE WHEN @NotesChanged=1 THEN @Notes ELSE Notes END,
              PurchaseEvidenceType=COALESCE(@EvidenceType,PurchaseEvidenceType),
              SupplierInvoiceNumber=CASE WHEN @EvidenceType IS NOT NULL THEN @InvoiceNumber ELSE SupplierInvoiceNumber END,
              SupplierInvoiceDate=COALESCE(@IssuedAt,SupplierInvoiceDate),
              DueDate=COALESCE(@DueAt,DueDate),ReservedSupplierInvoiceNumber=NULL
            WHERE GoodsReceiptId=@ReceiptId AND BusinessId=@BusinessId
              AND Status=N'Processed'
              AND (@InvoiceNumber IS NULL OR ReservedSupplierInvoiceNumber=@InvoiceNumber);
            IF @@ROWCOUNT<>1
              THROW 51680,N'La recepción no está disponible para ajustar costos.',1;
            """, session.Connection, session.Transaction);
        var lines = edit.CurrentLines;
        command.Parameters.Add("@LinesJson", SqlDbType.NVarChar, -1).Value =
            JsonSerializer.Serialize(lines);
        command.Parameters.AddWithValue("@LineCount", lines.Count);
        command.Parameters.AddWithValue("@ReceiptId", revision.GoodsReceiptId);
        command.Parameters.AddWithValue("@BusinessId", revision.BusinessId);
        command.Parameters.AddWithValue("@SupplierId", revision.SupplierId);
        command.Parameters.AddWithValue("@Now", revision.OccurredAt);
        command.Parameters.AddWithValue("@Net", lines.Sum(line => line.NetAmount));
        command.Parameters.AddWithValue("@Tax", lines.Sum(line => line.TaxAmount));
        command.Parameters.AddWithValue("@Grand", lines.Sum(line => line.LineTotal));
        command.Parameters.AddWithValue("@FunctionalNet", lines.Sum(line => line.FunctionalNetAmount));
        command.Parameters.AddWithValue("@FunctionalTax", lines.Sum(line => line.FunctionalTaxAmount));
        command.Parameters.AddWithValue("@FunctionalGrand", edit.CurrentFunctionalGrandTotal);
        command.Parameters.AddWithValue("@NotesChanged", edit.NotesChange is not null);
        command.Parameters.Add("@Notes", SqlDbType.NVarChar, 1000).Value = (object?)edit.NotesChange?.Current ?? DBNull.Value;
        var invoice = edit.InvoiceChange?.Current;
        command.Parameters.Add("@EvidenceType", SqlDbType.NVarChar, 64).Value=(object?)invoice?.EvidenceType ?? DBNull.Value;
        command.Parameters.Add("@InvoiceNumber", SqlDbType.NVarChar, 80).Value=(object?)invoice?.Number ?? DBNull.Value;
        command.Parameters.Add("@IssuedAt", SqlDbType.DateTimeOffset).Value=(object?)invoice?.IssuedAt ?? DBNull.Value;
        command.Parameters.Add("@DueAt", SqlDbType.DateTimeOffset).Value=(object?)invoice?.DueAt ?? DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

public sealed class SqlGoodsReceiptCostRevisionDocumentHandler(
    SqlGoodsReceiptDocumentHandler receipts) : IConfirmedDocumentHandler
{
    public string DocumentType => PurchasingDocumentTypes.GoodsReceiptCostRevision;
    public Task HandleAsync(ConfirmedDocument document, CancellationToken cancellationToken) =>
        receipts.HandleCostRevisionAsync(document, cancellationToken);
}
