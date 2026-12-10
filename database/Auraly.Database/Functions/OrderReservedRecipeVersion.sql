CREATE FUNCTION [inventory].[OrderReservedRecipeVersion]
(
    @BusinessId UNIQUEIDENTIFIER,
    @OrderId UNIQUEIDENTIFIER,
    @ProductId UNIQUEIDENTIFIER
)
RETURNS TABLE
AS
RETURN
(
    SELECT TOP(1) frozen.VersionId
    FROM dbo.OrderItems item
    CROSS APPLY (SELECT TRY_CONVERT(uniqueidentifier,JSON_VALUE(
        CASE WHEN ISJSON(item.RawPayloadJson)=1 THEN item.RawPayloadJson END,'$.ReservedRecipeVersionId')) VersionId) frozen
    WHERE item.BusinessId=@BusinessId AND item.OrderId=@OrderId AND item.ProductId=@ProductId
      AND item.RemovedAt IS NULL AND frozen.VersionId IS NOT NULL
    ORDER BY item.OrderItemId
);
