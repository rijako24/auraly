CREATE PROCEDURE [dbo].[SellerOrderEditableGet]
    @OrderId UNIQUEIDENTIFIER,
    @BusinessId UNIQUEIDENTIFIER,
    @UserId UNIQUEIDENTIFIER,
    @WorkSessionId UNIQUEIDENTIFIER = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT o.ExternalDocumentNumber,o.CustomerId,o.PartySiteId,o.Status,
           COALESCE(o.WarehouseId,TRY_CONVERT(uniqueidentifier,JSON_VALUE(CASE WHEN ISJSON(o.CustomAttributesJson)=1 THEN o.CustomAttributesJson END,'$.WarehouseId'))),
           COALESCE(o.OrdersWarehouseId,TRY_CONVERT(uniqueidentifier,JSON_VALUE(CASE WHEN ISJSON(o.CustomAttributesJson)=1 THEN o.CustomAttributesJson END,'$.ordersWarehouseId'))),o.SellerId,
           o.Source,CAST(COALESCE(sourceWarehouse.AllowNegativeStockSales,0) AS bit)
    FROM dbo.Orders o WITH(UPDLOCK,HOLDLOCK)
    LEFT JOIN dbo.Warehouses sourceWarehouse ON sourceWarehouse.BusinessId=o.BusinessId
       AND sourceWarehouse.WarehouseId=o.WarehouseId AND sourceWarehouse.IsActive=1
       AND sourceWarehouse.UseForSales=1 AND sourceWarehouse.IsSystem=0
    WHERE o.OrderId=@OrderId AND o.BusinessId=@BusinessId
      AND (o.Source=1 OR (o.Source=3 AND o.Status IN(2,4) AND @WorkSessionId IS NOT NULL AND sourceWarehouse.WarehouseId IS NOT NULL))
      AND NOT EXISTS(SELECT 1 FROM dbo.OrderInvoiceLinks link WHERE link.OrderId=o.OrderId)
      AND NOT EXISTS(SELECT 1 FROM dbo.OrderClaims claim WITH(UPDLOCK,HOLDLOCK)
                     WHERE claim.OrderId=o.OrderId AND claim.ReleasedAt IS NULL
                       AND (claim.CheckoutDocumentId IS NOT NULL OR (claim.GuardedCheckout=1
                            AND (claim.WorkSessionId<>ISNULL(@WorkSessionId,'00000000-0000-0000-0000-000000000000')
                                 OR claim.UserId<>@UserId))));

    SELECT COALESCE(TRY_CONVERT(INT,JSON_VALUE(
             CASE WHEN ISJSON(item.RawPayloadJson)=1 THEN item.RawPayloadJson END,
             '$.LinePosition')),
             CAST(ROW_NUMBER() OVER(ORDER BY item.CreatedAt,item.OrderItemId) AS INT)),
           item.ProductId,
           item.Quantity,
           CASE WHEN orders.ExternalStatus=N'InventoryReleasedForInvoice' THEN 0 ELSE COALESCE(
             TRY_CONVERT(DECIMAL(19,6),JSON_VALUE(
               CASE WHEN ISJSON(item.RawPayloadJson)=1 THEN item.RawPayloadJson END,
               '$.ReservedQuantity')),
             CASE WHEN orders.Status=2 THEN item.Quantity ELSE 0 END) END,
           item.UnitPrice,item.DiscountAmount,
           COALESCE(NULLIF(JSON_VALUE(
             CASE WHEN ISJSON(item.RawPayloadJson)=1 THEN item.RawPayloadJson END,
             '$.PriceSource'),N''),N'Captured'),
           item.DocumentUnitCost,
           CAST(COALESCE(product.ManageStock,0) AS BIT),item.ProductNameSnapshot,
           item.IsGenericProductSnapshot,item.OrderItemId,
           TRY_CONVERT(int,JSON_VALUE(CASE WHEN ISJSON(item.RawPayloadJson)=1 THEN item.RawPayloadJson END,'$.ParentLine')),
           TRY_CONVERT(uniqueidentifier,JSON_VALUE(CASE WHEN ISJSON(item.RawPayloadJson)=1 THEN item.RawPayloadJson END,'$.ReservedRecipeVersionId'))
    FROM dbo.OrderItems item
    INNER JOIN dbo.Orders orders
      ON orders.OrderId=item.OrderId AND orders.BusinessId=item.BusinessId
    LEFT JOIN dbo.Products product
      ON product.ProductId=item.ProductId
     AND product.TenantId=(SELECT TenantId FROM dbo.Businesses WHERE BusinessId=item.BusinessId)
    WHERE item.OrderId=@OrderId AND item.BusinessId=@BusinessId AND item.ProductId IS NOT NULL AND item.RemovedAt IS NULL
    ORDER BY COALESCE(TRY_CONVERT(INT,JSON_VALUE(
             CASE WHEN ISJSON(item.RawPayloadJson)=1 THEN item.RawPayloadJson END,
             '$.LinePosition')),2147483647),item.CreatedAt,item.OrderItemId;
END
