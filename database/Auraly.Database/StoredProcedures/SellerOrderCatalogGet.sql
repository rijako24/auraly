CREATE PROCEDURE [dbo].[SellerOrderCatalogGet]
    @TenantId UNIQUEIDENTIFIER,
    @BusinessId UNIQUEIDENTIFIER,
    @WarehouseId UNIQUEIDENTIFIER,
    @CustomerId UNIQUEIDENTIFIER,
    @Search NVARCHAR(250),
    @Contains NVARCHAR(252),
    @Prefix NVARCHAR(251),
    @Skip INT,
    @Take INT
AS
BEGIN
    SET NOCOUNT ON;

    IF NOT EXISTS (
        SELECT 1
        FROM dbo.Businesses b
        INNER JOIN dbo.Warehouses w ON w.BusinessId = b.BusinessId
        INNER JOIN dbo.Customers c ON c.TenantId = b.TenantId
        WHERE b.BusinessId = @BusinessId AND b.TenantId = @TenantId
          AND w.WarehouseId = @WarehouseId AND w.IsActive = 1 AND w.UseForSales = 1
          AND c.CustomerId = @CustomerId AND c.IsActive = 1)
        THROW 51300, 'Selecciona una bodega de venta válida.', 1;

    WITH catalogPage AS (
        SELECT p.ProductId,COALESCE(NULLIF(p.ProductCode,N''),NULLIF(p.Sku,N''),N'') ProductCode,
               p.Reference,p.Name,COALESCE(NULLIF(p.BaseUnitCode,N''),N'EA') UnitCode,
               p.ManageStock,p.HasIngredients,p.IsCombo,COALESCE(activePrice.CostBasisAmount,0) CostBasisAmount,
               CASE WHEN p.ProductCode=@Search OR p.Sku=@Search THEN 0 ELSE 1 END SearchRank
        FROM dbo.Products p
        CROSS APPLY (
            SELECT TOP(1) price.CostBasisAmount
            FROM dbo.ProductPrices price
            WHERE price.BusinessId=@BusinessId AND price.ProductId=p.ProductId
              AND price.IsActive=1 AND price.ValidFrom<=SYSDATETIMEOFFSET()
              AND (price.ValidUntil IS NULL OR price.ValidUntil>SYSDATETIMEOFFSET())
            ORDER BY price.ValidFrom DESC,price.ProductPriceId
        ) activePrice
        WHERE p.TenantId=@TenantId AND p.IsActive=1
          AND(@Search=N''
          OR p.Name COLLATE Latin1_General_100_CI_AI LIKE @Contains COLLATE Latin1_General_100_CI_AI
          OR p.ProductCode COLLATE Latin1_General_100_CI_AI LIKE @Prefix COLLATE Latin1_General_100_CI_AI
          OR p.Sku COLLATE Latin1_General_100_CI_AI LIKE @Prefix COLLATE Latin1_General_100_CI_AI
          OR p.Reference COLLATE Latin1_General_100_CI_AI LIKE @Prefix COLLATE Latin1_General_100_CI_AI)
        ORDER BY CASE WHEN p.ProductCode=@Search OR p.Sku=@Search THEN 0 ELSE 1 END,p.Name,p.ProductId
        OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY
    )
    SELECT page.ProductId,page.ProductCode,page.Reference,page.Name,page.UnitCode,
           COALESCE(stock.Available,0),
           CAST(CASE WHEN stock.Tracked=1 OR page.ManageStock=1 OR page.HasIngredients=1 OR page.IsCombo=1
                     THEN 1 ELSE 0 END AS BIT),page.CostBasisAmount
    FROM catalogPage page
    CROSS APPLY (
        SELECT MIN(COALESCE(balance.QuantityOnHand,0)/NULLIF(consumption.InventoryFactor,0)) Available,
               MAX(CONVERT(int,consumption.ManageStock)) Tracked
        FROM inventory.CurrentProductConsumption(@TenantId,page.ProductId) consumption
        LEFT JOIN dbo.InventoryBalances balance ON balance.BusinessId=@BusinessId
          AND balance.WarehouseId=@WarehouseId AND balance.ProductId=consumption.InventoryProductId
    ) stock
    ORDER BY page.SearchRank,page.Name,page.ProductId;
END
