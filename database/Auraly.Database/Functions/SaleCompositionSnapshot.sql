CREATE FUNCTION [inventory].[SaleCompositionSnapshot]
(
    @TenantId UNIQUEIDENTIFIER,
    @DocumentId UNIQUEIDENTIFIER,
    @PayloadJson NVARCHAR(MAX)
)
RETURNS TABLE
AS
RETURN
(
    SELECT input.LineNumber,product.ManageStock,
           CASE WHEN restaurant.DocumentId IS NOT NULL AND product.ManageStock=0
                THEN restaurant.ProductRecipeVersionId
                WHEN reserved.RecipeVersionId IS NOT NULL THEN reserved.RecipeVersionId
                WHEN latest.IsEnabled=1 THEN latest.ProductRecipeVersionId END ProductRecipeVersionId,
           CONVERT(bit,CASE WHEN reserved.RecipeVersionId IS NULL THEN 0 ELSE 1 END) ReservedInOrder
    FROM OPENJSON(@PayloadJson,'$.lines') WITH
        (LineNumber INT '$.lineNumber',ProductId UNIQUEIDENTIFIER '$.productId') input
    JOIN dbo.Products product ON product.TenantId=@TenantId AND product.ProductId=input.ProductId
    LEFT JOIN sales.RestaurantCheckoutLines restaurant
      ON restaurant.DocumentId=@DocumentId AND restaurant.LineNumber=input.LineNumber
     AND restaurant.TenantId=@TenantId
    OUTER APPLY
    (
        SELECT TOP(1) recipe.VersionId RecipeVersionId
        FROM dbo.Orders orders
        JOIN dbo.Businesses business ON business.TenantId=@TenantId AND business.BusinessId=orders.BusinessId
        JOIN dbo.OrderItems item ON item.OrderId=orders.OrderId AND item.BusinessId=orders.BusinessId
        CROSS APPLY (SELECT TRY_CONVERT(uniqueidentifier,JSON_VALUE(
            CASE WHEN ISJSON(item.RawPayloadJson)=1 THEN item.RawPayloadJson END,'$.ReservedRecipeVersionId')) VersionId) recipe
        WHERE orders.OrderId=TRY_CONVERT(uniqueidentifier,JSON_VALUE(@PayloadJson,'$.sourceOrderId'))
          AND orders.BusinessId=TRY_CONVERT(uniqueidentifier,JSON_VALUE(@PayloadJson,'$.businessId'))
          AND orders.Source=3
          AND item.ProductId=product.ProductId AND item.RemovedAt IS NULL AND recipe.VersionId IS NOT NULL
        ORDER BY item.OrderItemId
    ) reserved
    OUTER APPLY
    (
        SELECT TOP(1) versionRow.ProductRecipeVersionId,versionRow.IsEnabled
        FROM catalog.ProductCompositionVersions versionRow
        WHERE versionRow.TenantId=@TenantId AND versionRow.ProductId=input.ProductId
        ORDER BY versionRow.[Version] DESC
    ) latest
    WHERE product.HasIngredients=1 OR product.IsCombo=1
       OR restaurant.ProductRecipeVersionId IS NOT NULL OR reserved.RecipeVersionId IS NOT NULL
);
