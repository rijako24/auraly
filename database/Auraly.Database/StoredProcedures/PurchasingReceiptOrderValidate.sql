CREATE PROCEDURE [purchasing].[ReceiptOrderValidate]
    @BusinessId UNIQUEIDENTIFIER,
    @PurchaseOrderId UNIQUEIDENTIFIER,
    @WarehouseId UNIQUEIDENTIFIER,
    @SupplierId UNIQUEIDENTIFIER,
    @CanAuthorizeOverReceipt BIT,
    @LinesJson NVARCHAR(MAX),
    @PurchaseOrderAmendment INT = NULL,
    @ForDraft BIT = 0
AS
BEGIN
    SET NOCOUNT ON;

    IF NOT EXISTS
    (
        SELECT 1 FROM purchasing.PurchaseOrders purchaseOrder WITH(UPDLOCK,HOLDLOCK)
        CROSS APPLY purchasing.OrderFulfillment(@BusinessId,purchaseOrder.PurchaseOrderId) fulfillment
        WHERE PurchaseOrderId=@PurchaseOrderId AND BusinessId=@BusinessId
          AND WarehouseId=@WarehouseId AND SupplierId=@SupplierId
          AND purchaseOrder.Status IN(N'Open',N'PartiallyReceived',N'Received') AND fulfillment.Status<>N'Received'
    ) THROW 51209,'The purchase order is unavailable, closed or belongs to another supplier or warehouse.',1;

    IF EXISTS(SELECT 1 FROM purchasing.PurchaseOrders
        WHERE PurchaseOrderId=@PurchaseOrderId AND BusinessId=@BusinessId
          AND AmendmentNumber<>COALESCE(@PurchaseOrderAmendment,0))
        THROW 51209,N'La orden fue editada. Vuelve a cargarla en la recepción antes de confirmar.',1;

    IF @ForDraft=1 RETURN;

    IF EXISTS(SELECT 1 FROM dbo.GoodsReceipts receipt
      JOIN purchasing.GoodsReceiptCostRevisions revision ON revision.GoodsReceiptId=receipt.GoodsReceiptId
        AND revision.BusinessId=receipt.BusinessId AND revision.Status=N'Accepted'
      WHERE receipt.BusinessId=@BusinessId AND receipt.PurchaseOrderId=@PurchaseOrderId)
      THROW 51209,'Espera a que se aplique la corrección de compra antes de recibir esta orden.',1;

    SELECT PurchaseOrderLineId,ProductId,Quantity,OverReceiptReason
    INTO #Requested
    FROM OPENJSON(@LinesJson) WITH
    (
        PurchaseOrderLineId uniqueidentifier '$.PurchaseOrderLineId',
        ProductId uniqueidentifier '$.ProductId',
        Quantity decimal(19,6) '$.Quantity',
        OverReceiptReason nvarchar(500) '$.OverReceiptReason'
    );

    IF EXISTS(SELECT 1 FROM #Requested WHERE PurchaseOrderLineId IS NULL)
        THROW 51209,'Every recovered receipt line requires PurchaseOrderLineId.',1;
    IF EXISTS(SELECT PurchaseOrderLineId FROM #Requested GROUP BY PurchaseOrderLineId HAVING COUNT(*)>1)
        THROW 51209,'A purchase-order line can appear only once in a receipt.',1;
    IF EXISTS
    (
        SELECT 1 FROM #Requested requested
        LEFT JOIN purchasing.PurchaseOrderLines line WITH(UPDLOCK,HOLDLOCK)
          ON line.PurchaseOrderId=@PurchaseOrderId AND line.LineId=requested.PurchaseOrderLineId
        WHERE line.LineId IS NULL OR line.ProductId<>requested.ProductId
    ) THROW 51209,'A receipt line does not match the selected purchase order.',1;

    SELECT requested.PurchaseOrderLineId,requested.OverReceiptReason,requested.Quantity,
        CASE WHEN line.OrderedQuantity-COALESCE(received.ReceivedQuantity,line.ReceivedQuantity)-line.CancelledQuantity-received.PendingQuantity>0
             THEN line.OrderedQuantity-COALESCE(received.ReceivedQuantity,line.ReceivedQuantity)-line.CancelledQuantity-received.PendingQuantity ELSE 0 END RemainingQuantity
    INTO #Evaluated
    FROM #Requested requested
    JOIN purchasing.PurchaseOrderLines line WITH(UPDLOCK,HOLDLOCK)
      ON line.PurchaseOrderId=@PurchaseOrderId AND line.LineId=requested.PurchaseOrderLineId
    CROSS APPLY purchasing.OrderLineReceiptTotals(@BusinessId,line.LineId) received;


    IF EXISTS(SELECT 1 FROM #Evaluated WHERE Quantity>RemainingQuantity AND NULLIF(LTRIM(RTRIM(OverReceiptReason)),N'') IS NULL)
        THROW 51209,'Receiving above the pending quantity requires a reason.',1;
    IF EXISTS(SELECT 1 FROM #Evaluated WHERE Quantity<=RemainingQuantity AND OverReceiptReason IS NOT NULL)
        THROW 51209,'OverReceiptReason is only valid when quantity exceeds the order balance.',1;
    IF @CanAuthorizeOverReceipt=0 AND EXISTS(SELECT 1 FROM #Evaluated WHERE Quantity>RemainingQuantity)
        THROW 51211,'Receiving above the pending quantity requires the over-receipt permission.',1;

    SELECT PurchaseOrderLineId FROM #Evaluated WHERE Quantity>RemainingQuantity;
END;
