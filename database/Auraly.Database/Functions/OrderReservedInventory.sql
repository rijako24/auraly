CREATE FUNCTION [inventory].[OrderReservedInventory]
(
    @BusinessId UNIQUEIDENTIFIER,
    @OrderId UNIQUEIDENTIFIER
)
RETURNS TABLE
AS
RETURN
(
    WITH reserved AS (
        SELECT item.ProductId, product.TenantId, reservation.RecipeVersionId, reservation.Quantity,
               COALESCE(link.ParentProductId,item.ProductId) InventoryProductId,
               COALESCE(link.InventoryFactor,CONVERT(decimal(19,6),1)) InventoryFactor,
               CASE WHEN correction.Quantity IS NULL THEN 0
                    WHEN correction.Quantity>reservation.Quantity THEN reservation.Quantity ELSE correction.Quantity END Held
        FROM dbo.Orders orders
        JOIN dbo.Businesses business ON business.BusinessId=orders.BusinessId
        JOIN dbo.OrderItems item ON item.OrderId=orders.OrderId AND item.BusinessId=orders.BusinessId
        JOIN dbo.Products product ON product.ProductId=item.ProductId AND product.TenantId=business.TenantId
        LEFT JOIN dbo.ProductLinks link ON link.TenantId=product.TenantId AND link.ChildProductId=item.ProductId
          AND link.IsActive=1 AND link.SharesInventory=1
        LEFT JOIN sales.RestaurantCancellationRequests correction
          ON correction.OrderItemId=item.OrderItemId AND correction.OrderId=item.OrderId
         AND correction.BusinessId=item.BusinessId AND correction.Status=N'Requested'
        CROSS APPLY (SELECT CASE WHEN ISJSON(item.RawPayloadJson)=1 THEN item.RawPayloadJson END Payload) jsonRow
        CROSS APPLY (SELECT TRY_CONVERT(uniqueidentifier,JSON_VALUE(jsonRow.Payload,'$.ReservedRecipeVersionId')) RecipeVersionId,
            COALESCE(TRY_CONVERT(decimal(19,6),JSON_VALUE(jsonRow.Payload,'$.ReservedQuantity')),
                CASE WHEN orders.Status=2 AND product.ManageStock=1 THEN item.Quantity ELSE 0 END) Quantity) reservation
        WHERE orders.BusinessId=@BusinessId AND orders.OrderId=@OrderId AND item.RemovedAt IS NULL
          AND orders.ReleaseTransferId IS NULL
          AND (product.ManageStock=1 OR link.ProductLinkId IS NOT NULL OR reservation.RecipeVersionId IS NOT NULL OR orders.Source=3)
          AND reservation.Quantity>0
    ), stock AS (
        SELECT InventoryProductId ProductId,ROUND(InventoryFactor*SUM(Quantity-Held),6) Quantity
        FROM reserved WHERE RecipeVersionId IS NULL
        GROUP BY ProductId,InventoryProductId,InventoryFactor
        UNION ALL
        SELECT component.InventoryProductId,
            ROUND(component.InventoryFactor*reserved.Quantity,6)-ROUND(component.InventoryFactor*reserved.Held,6)
        FROM reserved CROSS APPLY inventory.ProductConsumption(TenantId,ProductId,0,RecipeVersionId) component
        WHERE RecipeVersionId IS NOT NULL AND component.IsComponent=1
    )
    SELECT ProductId,CONVERT(decimal(19,6),SUM(Quantity)) Quantity
    FROM stock WHERE Quantity>0 GROUP BY ProductId
);
