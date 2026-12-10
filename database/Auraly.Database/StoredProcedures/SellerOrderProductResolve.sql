CREATE PROCEDURE [dbo].[SellerOrderProductResolve]
    @BusinessId UNIQUEIDENTIFIER,
    @WarehouseId UNIQUEIDENTIFIER,
    @CustomerId UNIQUEIDENTIFIER,
    @ProductId UNIQUEIDENTIFIER = NULL,
    @Quantity DECIMAL(19,6) = NULL,
    @LinesJson NVARCHAR(MAX) = NULL,
    @OrderId UNIQUEIDENTIFIER = NULL
AS
BEGIN
    SET NOCOUNT ON;

    -- Preserve the former result shape while old application instances drain.
    IF @LinesJson IS NULL
    BEGIN
        SELECT COALESCE(NULLIF(p.ProductCode,N''),NULLIF(p.Sku,N''),N''),p.Name,
               COALESCE(NULLIF(p.BaseUnitCode,N''),N'EA'),
               COALESCE(balance.QuantityOnHand,0),
               p.ManageStock,COALESCE(tax.Rate,0)
        FROM dbo.Products p
        LEFT JOIN dbo.InventoryBalances balance
          ON balance.BusinessId=@BusinessId
         AND balance.WarehouseId=@WarehouseId
         AND balance.ProductId=p.ProductId
        LEFT JOIN dbo.TaxProfiles tax ON tax.TaxProfileId=p.TaxProfileId AND tax.IsActive=1
        WHERE p.TenantId=(SELECT TenantId FROM dbo.Businesses WHERE BusinessId=@BusinessId)
          AND p.ProductId=@ProductId AND p.IsActive=1
          AND EXISTS(
            SELECT 1 FROM dbo.ProductPrices price
            WHERE price.BusinessId=@BusinessId AND price.ProductId=p.ProductId
              AND price.IsActive=1 AND price.ValidFrom<=SYSDATETIMEOFFSET()
              AND (price.ValidUntil IS NULL OR price.ValidUntil>SYSDATETIMEOFFSET()));
        RETURN;
    END;

    DECLARE @TenantId UNIQUEIDENTIFIER=(SELECT TenantId FROM dbo.Businesses WHERE BusinessId=@BusinessId);
    IF @OrderId IS NULL AND EXISTS (
        SELECT 1 FROM OPENJSON(@LinesJson) WITH(ProductId UNIQUEIDENTIFIER '$.productId') requested
        JOIN dbo.Products product ON product.TenantId=@TenantId AND product.ProductId=requested.ProductId
        WHERE product.ManageStock=1 OR product.HasIngredients=1 OR product.IsCombo=1
           OR EXISTS (SELECT 1 FROM dbo.ProductLinks link WHERE link.TenantId=@TenantId
                      AND link.ChildProductId=product.ProductId AND link.IsActive=1 AND link.SharesInventory=1)
    )
        EXEC dbo.InventoryProcessingSequenceRequireCurrent @BusinessId,@RequireCurrent=0;
    DECLARE @ReservedRecipes TABLE(ProductId UNIQUEIDENTIFIER PRIMARY KEY,VersionId UNIQUEIDENTIFIER NOT NULL);
    -- Only edits read order rows. New reservations may be concurrent in the same site.
    IF @OrderId IS NOT NULL
    BEGIN
        INSERT @ReservedRecipes(ProductId,VersionId)
        SELECT requested.ProductId,recipe.VersionId
        FROM OPENJSON(@LinesJson) WITH(ProductId UNIQUEIDENTIFIER '$.productId') requested
        CROSS APPLY inventory.OrderReservedRecipeVersion(@BusinessId,@OrderId,requested.ProductId) recipe;
    END;
    ;WITH requested AS
    (
        SELECT ProductId,Quantity
        FROM OPENJSON(@LinesJson)
        WITH(ProductId UNIQUEIDENTIFIER '$.productId',Quantity DECIMAL(19,6) '$.quantity')
    )
    SELECT requested.ProductId,
           COALESCE(NULLIF(p.ProductCode,N''),NULLIF(p.Sku,N''),N''),p.Name,
           COALESCE(NULLIF(p.BaseUnitCode,N''),N'EA'),
           COALESCE(balance.QuantityOnHand,0),
           CAST(CASE WHEN p.ManageStock=1 OR inventoryLink.ProductLinkId IS NOT NULL THEN 1 ELSE 0 END AS BIT),
           COALESCE(tax.Rate,0),
           COALESCE(inventoryLink.ParentProductId,p.ProductId),
           COALESCE(NULLIF(inventoryLink.InventoryFactor,0),1),
           COALESCE(price.CostBasisAmount,0),COALESCE(tax.DianTaxCode,N'01'),
           p.IsGenericProduct,recipe.VersionId,component.InventoryProductId,component.InventoryFactor,
           COALESCE(componentBalance.QuantityOnHand,0),
           CAST(CASE WHEN recipe.VersionId IS NOT NULL AND (p.ManageStock=1 OR inventoryLink.ProductLinkId IS NOT NULL)
                     OR recipe.VersionId IS NULL AND p.ManageStock=0 AND inventoryLink.ProductLinkId IS NULL
                     AND (p.HasIngredients=1 OR p.IsCombo=1)
                     THEN 1 ELSE 0 END AS BIT),
           CAST(CASE WHEN componentProduct.IsActive=1 AND component.ManageStock=1 THEN 1 ELSE 0 END AS BIT)
    FROM requested
    JOIN dbo.Products p ON p.ProductId=requested.ProductId
    LEFT JOIN dbo.ProductLinks inventoryLink
      ON inventoryLink.TenantId=@TenantId
     AND inventoryLink.ChildProductId=p.ProductId
     AND inventoryLink.SharesInventory=1 AND inventoryLink.IsActive=1
    LEFT JOIN dbo.InventoryBalances balance
      ON balance.BusinessId=@BusinessId
     AND balance.WarehouseId=@WarehouseId
     AND balance.ProductId=COALESCE(inventoryLink.ParentProductId,p.ProductId)
    LEFT JOIN dbo.TaxProfiles tax ON tax.TaxProfileId=p.TaxProfileId AND tax.IsActive=1
    LEFT JOIN @ReservedRecipes reserved ON reserved.ProductId=p.ProductId
    OUTER APPLY (
        SELECT TOP(1) versionRow.ProductRecipeVersionId,versionRow.IsEnabled
        FROM catalog.ProductCompositionVersions versionRow
        WHERE versionRow.TenantId=@TenantId AND versionRow.ProductId=p.ProductId
          AND p.ManageStock=0 AND inventoryLink.ProductLinkId IS NULL
        ORDER BY versionRow.Version DESC
    ) latest
    CROSS APPLY (SELECT COALESCE(reserved.VersionId,
        CASE WHEN latest.IsEnabled=1 THEN latest.ProductRecipeVersionId END) VersionId) recipe
    OUTER APPLY (
        SELECT consumption.InventoryProductId,consumption.InventoryFactor,consumption.ManageStock
        FROM inventory.ProductConsumption(@TenantId,p.ProductId,0,recipe.VersionId) consumption
        WHERE recipe.VersionId IS NOT NULL AND consumption.IsComponent=1
    ) component
    LEFT JOIN dbo.Products componentProduct
      ON componentProduct.TenantId=@TenantId AND componentProduct.ProductId=component.InventoryProductId
    LEFT JOIN dbo.InventoryBalances componentBalance
      ON componentBalance.BusinessId=@BusinessId AND componentBalance.WarehouseId=@WarehouseId
     AND componentBalance.ProductId=component.InventoryProductId
    CROSS APPLY(
      SELECT TOP(1) pp.CostBasisAmount
      FROM dbo.ProductPrices pp
      WHERE pp.BusinessId=@BusinessId AND pp.ProductId=p.ProductId
        AND pp.IsActive=1 AND pp.ValidFrom<=SYSDATETIMEOFFSET()
        AND (pp.ValidUntil IS NULL OR pp.ValidUntil>SYSDATETIMEOFFSET())
      ORDER BY pp.ValidFrom DESC,pp.ProductPriceId) price
    WHERE p.TenantId=@TenantId
      AND p.IsActive=1
      ;
END
