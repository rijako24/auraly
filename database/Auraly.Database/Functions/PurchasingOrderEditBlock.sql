CREATE FUNCTION [purchasing].[OrderEditBlock]
(
    @BusinessId UNIQUEIDENTIFIER,
    @PurchaseOrderId UNIQUEIDENTIFIER,
    @Status NVARCHAR(24)
)
RETURNS TABLE AS RETURN
(
    SELECT CASE
        WHEN receipt.DocumentNumber IS NOT NULL
            THEN CONCAT(N'La orden ya está vinculada a la recepción ',receipt.DocumentNumber,N'.')
        WHEN @Status<>N'Open' THEN N'La orden debe estar abierta para editarla.'
        WHEN EXISTS
        (
            SELECT 1 FROM dbo.GoodsReceiptDrafts draft
            WHERE draft.PurchaseOrderId=@PurchaseOrderId AND draft.BusinessId=@BusinessId
        ) THEN N'Desvincula la orden del borrador de compra antes de editarla.'
    END AS Reason
    FROM (VALUES (1)) seed(Value)
    OUTER APPLY
    (
        SELECT TOP (1) r.DocumentNumber
        FROM dbo.GoodsReceipts r
        WHERE r.PurchaseOrderId=@PurchaseOrderId AND r.BusinessId=@BusinessId
    ) receipt
);
