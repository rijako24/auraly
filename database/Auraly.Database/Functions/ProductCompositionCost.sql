CREATE FUNCTION [catalog].[ProductCompositionCost](
    @TenantId UNIQUEIDENTIFIER,@BusinessId UNIQUEIDENTIFIER,@Components NVARCHAR(MAX),@AsOf DATETIMEOFFSET(7))
RETURNS TABLE
AS RETURN
(
    SELECT Cost,ComponentCount,Missing
    FROM catalog.ProductCompositionCostBreakdown(@TenantId,@BusinessId,@Components,@AsOf)
    WHERE IsTotal=1
);
GO
