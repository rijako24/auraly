CREATE FUNCTION [purchasing].[OrderFulfillment](@BusinessId UNIQUEIDENTIFIER,@PurchaseOrderId UNIQUEIDENTIFIER)
RETURNS TABLE AS RETURN
(
    SELECT CASE WHEN SUM(CASE WHEN line.OrderedQuantity-line.CancelledQuantity>quantity.Received THEN 1 ELSE 0 END)=0
                THEN N'Received' WHEN SUM(quantity.Received)>0 THEN N'PartiallyReceived' ELSE N'Open' END Status,
           CONVERT(decimal(9,4),COALESCE(100*SUM(quantity.Received)/NULLIF(SUM(line.OrderedQuantity),0),0)) FulfillmentPercent
    FROM purchasing.PurchaseOrderLines line
    CROSS APPLY purchasing.OrderLineReceiptTotals(@BusinessId,line.LineId) received
    CROSS APPLY (VALUES(COALESCE(received.ReceivedQuantity,line.ReceivedQuantity))) quantity(Received)
    WHERE line.PurchaseOrderId=@PurchaseOrderId
);
