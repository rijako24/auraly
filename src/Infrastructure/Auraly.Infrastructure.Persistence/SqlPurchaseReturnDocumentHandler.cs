using Auraly.Commerce.Accounting.Infrastructure;
using System.Data;
using Auraly.Application.DocumentProcessing;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.Contracts.DocumentProcessing;
using Auraly.Contracts.Purchasing;
using Auraly.Domain.Inventory;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed class SqlPurchaseReturnDocumentHandler(
    SqlDocumentProcessingSessionAccessor sessions,
    IAuralyIdGenerator ids,
    SqlInventoryLedgerWriter inventoryWriter,
    TimeProvider timeProvider) : IConfirmedDocumentHandler
{
    public string DocumentType => PurchasingDocumentTypes.PurchaseReturn;

    public async Task HandleAsync(ConfirmedDocument document,CancellationToken cancellationToken)
    {
        var value=PurchaseReturnContractSerializer.Deserialize(document.Payload);
        if(value.ReturnId!=document.DocumentId.Value || value.BusinessId!=document.BusinessId.Value ||
           value.TenantId!=document.TenantId.Value)
            throw new InvalidOperationException(
                "The purchase return envelope does not match its payload.");
        var session=sessions.Current;
        if (value.Discount is null)
        {
            var receiptId = value.OriginalGoodsReceiptId;
            var unlinked = value.UnlinkedPartySiteId.HasValue && value.UnlinkedCostCenterId.HasValue;
            if (value.WarehouseId is not { } warehouseId || receiptId.HasValue == unlinked || value.Lines.Count == 0)
                throw new InvalidOperationException("La devolución física requiere bodega y productos y un origen válido.");
            var movements = new List<InventoryLedgerPosting>();
            if (value.ReplacesReturnId is { } previous)
            {
                await using var reverse = new SqlCommand("""
                    SELECT l.ProductId,l.LineNumber,l.Quantity,l.RecognizedUnitCost
                    FROM dbo.PurchaseReturns r JOIN dbo.PurchaseReturnLines l ON l.PurchaseReturnId=r.PurchaseReturnId
                    WHERE r.BusinessId=@Business AND r.PurchaseReturnId=@Previous AND r.OriginalGoodsReceiptId=@Receipt
                      AND r.WarehouseId=@Warehouse AND r.Status=N'Processed'
                    UNION ALL
                    SELECT movement.ProductId,movement.LineNumber,-movement.QuantityChange,movement.RecognizedUnitCost
                    FROM dbo.PurchaseReturns r JOIN dbo.InventoryMovements movement ON movement.DocumentId=r.PurchaseReturnId
                      AND movement.BusinessId=r.BusinessId AND movement.WarehouseId=r.WarehouseId
                      AND movement.DocumentType=N'PurchaseReturn' AND movement.MovementType=N'PurchaseReturn'
                    WHERE r.BusinessId=@Business AND r.PurchaseReturnId=@Previous AND @Receipt IS NULL
                      AND r.UnlinkedPartySiteId IS NOT NULL AND r.WarehouseId=@Warehouse AND r.Status=N'Processed'
                    ORDER BY LineNumber;
                    """, session.Connection, session.Transaction);
                reverse.Parameters.AddWithValue("@Business", value.BusinessId);
                reverse.Parameters.AddWithValue("@Previous", previous);
                reverse.Parameters.Add("@Receipt", SqlDbType.UniqueIdentifier).Value = (object?)receiptId ?? DBNull.Value;
                reverse.Parameters.AddWithValue("@Warehouse", warehouseId);
                await using var reader = await reverse.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    movements.Add(new(value.BusinessId, warehouseId, reader.GetGuid(0), value.ReturnId,
                        PurchasingDocumentTypes.PurchaseReturn, reader.GetInt32(1), "PurchaseReturnReversal",
                        reader.GetDecimal(2), reader.GetDecimal(3), InventoryValuationMode.WeightedAverageReceipt,
                        value.ReturnedAt, OriginReference: new(previous, PurchasingDocumentTypes.PurchaseReturn,
                            reader.GetInt32(1), "PurchaseReturn")));
                if (movements.Count == 0)
                    throw new InvalidOperationException("No hay líneas originales para la corrección.");
            }
            movements.AddRange(value.Lines.OrderBy(line => line.LineNumber).Select(line => new InventoryLedgerPosting(
                    value.BusinessId, warehouseId, line.ProductId, value.ReturnId,
                    PurchasingDocumentTypes.PurchaseReturn, line.LineNumber, "PurchaseReturn",
                    -line.Quantity, unlinked ? null : line.RecognizedUnitCost,
                    unlinked ? InventoryValuationMode.AverageCost : InventoryValuationMode.SpecifiedCostIssue,
                    value.ReturnedAt, OriginReference: receiptId is { } receipt ? new(receipt,
                        PurchasingDocumentTypes.GoodsReceipt,line.OriginalLineNumber,"GoodsReceipt") : null,
                    RequireStockOnHand: unlinked)));
            _ = await inventoryWriter.PostBatchAsync(session, movements, cancellationToken);
        }
        else if (value.Lines.Count != 0 || value.WarehouseId.HasValue || value.OriginalGoodsReceiptId.HasValue ||
            value.UnlinkedPartySiteId.HasValue || value.UnlinkedCostCenterId.HasValue ||
            value.Discount.Amount != value.TotalAmount || value.Discount.SupplierId != value.SupplierId || value.TaxAmount != 0)
            throw new InvalidOperationException("El descuento general no corresponde a la nota crédito.");
        await SqlAccountingPostingJobWriter.InsertAsync(
            session.Connection, session.Transaction,document,value.ReturnedAt,ids,timeProvider,cancellationToken,
            AccountingJobRequirement.PreserveCommercialEffects);
        await SqlSalesReportingJobWriter.InsertAsync(
            session,document,ids,timeProvider,cancellationToken);
        await InsertOutboxAsync(session,value,document.Payload,cancellationToken);
        await MarkProcessedAsync(session,value,cancellationToken);
    }

    private async Task InsertOutboxAsync(
        SqlDocumentProcessingSessionAccessor.Session session,
        PurchaseReturnDocumentPayload value,string payload,
        CancellationToken cancellationToken)
    {
        await using var command=new SqlCommand("""
            INSERT dbo.ServerOutboxMessages
              (MessageId,DocumentId,DocumentType,Type,Payload,OccurredAt)
            VALUES(@Id,@DocumentId,N'PurchaseReturn',N'purchasing.purchase-return.processed',
                   @Payload,@Now);
            """,session.Connection,session.Transaction);
        command.Parameters.AddWithValue("@Id",ids.NewId());
        command.Parameters.AddWithValue("@DocumentId",value.ReturnId);
        command.Parameters.AddWithValue("@Payload",payload);
        command.Parameters.AddWithValue("@Now",timeProvider.GetUtcNow());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task MarkProcessedAsync(
        SqlDocumentProcessingSessionAccessor.Session session,
        PurchaseReturnDocumentPayload value,CancellationToken cancellationToken)
    {
        await using var command=new SqlCommand("""
            UPDATE dbo.PurchaseReturns SET Status=N'Processed',ProcessedAt=@Now
            WHERE PurchaseReturnId=@Id AND BusinessId=@BusinessId AND Status=N'Accepted';
            """,session.Connection,session.Transaction);
        command.Parameters.AddWithValue("@Id",value.ReturnId);
        command.Parameters.AddWithValue("@BusinessId",value.BusinessId);
        command.Parameters.AddWithValue("@Now",timeProvider.GetUtcNow());
        if(await command.ExecuteNonQueryAsync(cancellationToken)!=1)
            throw new DBConcurrencyException(
                "The purchase return could not be marked as processed.");
    }
}
