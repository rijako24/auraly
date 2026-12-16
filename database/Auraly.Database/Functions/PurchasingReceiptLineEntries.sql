CREATE FUNCTION [purchasing].[ReceiptLineEntries](@ReceiptId UNIQUEIDENTIFIER,@BusinessId UNIQUEIDENTIFIER)
RETURNS TABLE AS RETURN
(
    SELECT movement.LineNumber,movement.InventoryMovementId,movement.ProductId,
           movement.QuantityChange,movement.WarehouseId,0 RevisionNumber
    FROM dbo.InventoryMovements movement
    WHERE movement.DocumentId=@ReceiptId AND movement.DocumentType=N'GoodsReceipt'
      AND movement.BusinessId=@BusinessId AND movement.MovementType=N'GoodsReceipt'
    UNION ALL
    SELECT movement.LineNumber,movement.InventoryMovementId,movement.ProductId,
           movement.QuantityChange,movement.WarehouseId,revision.RevisionNumber
    FROM purchasing.GoodsReceiptCostRevisions revision
    JOIN dbo.InventoryMovements movement ON movement.DocumentId=revision.RevisionId
      AND movement.BusinessId=revision.BusinessId AND movement.DocumentType=N'GoodsReceiptCostRevision'
      AND movement.MovementType=N'GoodsReceiptQuantityCorrection' AND movement.QuantityChange>0
    WHERE revision.GoodsReceiptId=@ReceiptId AND revision.BusinessId=@BusinessId AND revision.Status=N'Processed'
);
