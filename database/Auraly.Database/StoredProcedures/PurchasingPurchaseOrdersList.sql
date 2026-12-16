CREATE PROCEDURE [purchasing].[PurchaseOrdersList]
    @BusinessId UNIQUEIDENTIFIER,
    @Search NVARCHAR(160) = NULL,
    @Status NVARCHAR(24) = NULL,
    @Offset INT,
    @PageSize INT
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @TenantId UNIQUEIDENTIFIER=(SELECT TenantId FROM dbo.Businesses WHERE BusinessId=@BusinessId);

    CREATE TABLE #Orders
    (
        PurchaseOrderId UNIQUEIDENTIFIER NOT NULL,
        DocumentNumber NVARCHAR(40) NULL,
        Status NVARCHAR(24) NOT NULL,
        SupplierName NVARCHAR(250) NULL,
        WarehouseName NVARCHAR(200) NULL,
        OrderedAt DATETIMEOFFSET(7) NOT NULL,
        ExpectedAt DATETIMEOFFSET(7) NULL,
        GrandTotal DECIMAL(19,4) NOT NULL,
        UpdatedAt DATETIMEOFFSET(7) NOT NULL
    );

    INSERT #Orders
    SELECT d.PurchaseOrderId,NULL,N'Draft',s.Name,w.Name,d.OrderedAt,d.ExpectedAt,d.GrandTotal,d.UpdatedAt
    FROM purchasing.PurchaseOrderDrafts d
    LEFT JOIN dbo.Suppliers s ON s.SupplierId=d.SupplierId AND s.TenantId=@TenantId
    LEFT JOIN dbo.Warehouses w ON w.WarehouseId=d.WarehouseId AND w.BusinessId=d.BusinessId
    WHERE d.BusinessId=@BusinessId AND (@Search IS NULL OR s.Name LIKE N'%'+@Search+N'%');

    INSERT #Orders
    SELECT o.PurchaseOrderId,o.DocumentNumber,o.Status,s.Name,w.Name,o.OrderedAt,o.ExpectedAt,o.GrandTotal,o.UpdatedAt
    FROM purchasing.PurchaseOrders o
    JOIN dbo.Suppliers s ON s.SupplierId=o.SupplierId AND s.TenantId=@TenantId
    JOIN dbo.Warehouses w ON w.WarehouseId=o.WarehouseId AND w.BusinessId=o.BusinessId
    WHERE o.BusinessId=@BusinessId
      AND (@Search IS NULL OR o.DocumentNumber LIKE N'%'+@Search+N'%' OR s.Name LIKE N'%'+@Search+N'%');

    IF @Status IN(N'Open',N'PartiallyReceived',N'Received')
        UPDATE orders SET Status=fulfillment.Status
        FROM #Orders orders
        CROSS APPLY purchasing.OrderFulfillment(@BusinessId,orders.PurchaseOrderId) fulfillment
        WHERE orders.Status IN(N'Open',N'PartiallyReceived',N'Received')
          AND EXISTS(SELECT 1 FROM dbo.GoodsReceipts receipt
              JOIN purchasing.GoodsReceiptCostRevisions revision ON revision.GoodsReceiptId=receipt.GoodsReceiptId
                AND revision.BusinessId=@BusinessId AND revision.Status=N'Processed'
              WHERE receipt.BusinessId=@BusinessId AND receipt.PurchaseOrderId=orders.PurchaseOrderId);

    SELECT COUNT(*) FROM #Orders WHERE @Status IS NULL OR Status=@Status;

    SELECT * INTO #Page FROM #Orders
    WHERE @Status IS NULL OR Status=@Status
    ORDER BY UpdatedAt DESC,PurchaseOrderId OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;

    SELECT page.PurchaseOrderId,page.DocumentNumber,
        CASE WHEN page.Status IN(N'Open',N'PartiallyReceived',N'Received') THEN fulfillment.Status ELSE page.Status END,
        page.SupplierName,page.WarehouseName,page.OrderedAt,page.ExpectedAt,
        page.GrandTotal,fulfillment.FulfillmentPercent,page.UpdatedAt
    FROM #Page page
    CROSS APPLY purchasing.OrderFulfillment(@BusinessId,page.PurchaseOrderId) fulfillment
    ORDER BY page.UpdatedAt DESC,page.PurchaseOrderId;
END;
