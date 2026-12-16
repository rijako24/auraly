CREATE FUNCTION [purchasing].[OrderLineReceiptTotals](@BusinessId UNIQUEIDENTIFIER,@LineId UNIQUEIDENTIFIER)
RETURNS TABLE AS RETURN
(
    SELECT CONVERT(decimal(19,6),SUM(CASE WHEN receipt.Status=N'Processed'
                THEN CASE WHEN line.IsRemoved=0 THEN line.Quantity ELSE 0 END END)) ReceivedQuantity,
           CONVERT(decimal(19,6),COALESCE(SUM(CASE WHEN receipt.Status=N'Accepted' AND line.IsRemoved=0 THEN line.Quantity END),0)) PendingQuantity
    FROM dbo.GoodsReceiptLines line
    JOIN dbo.GoodsReceipts receipt ON receipt.GoodsReceiptId=line.GoodsReceiptId AND receipt.BusinessId=@BusinessId
    WHERE line.PurchaseOrderLineId=@LineId
);
