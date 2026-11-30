CREATE FUNCTION [sales].[RestaurantOrderKitchenStatus]
(
    @BusinessId uniqueidentifier,
    @OrderId uniqueidentifier
)
RETURNS int
AS
BEGIN
    RETURN CASE WHEN EXISTS (
        SELECT 1
        FROM sales.RestaurantCommandRounds roundRow
        JOIN sales.RestaurantCommandCards card
          ON card.BusinessId=roundRow.BusinessId AND card.RoundId=roundRow.RoundId
        WHERE roundRow.BusinessId=@BusinessId AND roundRow.OrderId=@OrderId
          AND card.State IN (N'Pending',N'Preparing')
    ) THEN 9 ELSE 10 END;
END;
