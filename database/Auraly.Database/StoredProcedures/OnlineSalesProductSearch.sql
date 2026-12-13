CREATE PROCEDURE [dbo].[OnlineSalesProductSearch]
    @TenantId UNIQUEIDENTIFIER,
    @BusinessId UNIQUEIDENTIFIER,
    @WarehouseId UNIQUEIDENTIFIER,
    @WorkSessionId UNIQUEIDENTIFIER,
    @UserId UNIQUEIDENTIFIER,
    @CustomerId UNIQUEIDENTIFIER = NULL,
    @Search NVARCHAR(250),
    @Contains NVARCHAR(252),
    @Prefix NVARCHAR(251),
    @Skip INT,
    @Take INT,
    @RestaurantAccountId UNIQUEIDENTIFIER = NULL,
    @ProductId UNIQUEIDENTIFIER = NULL,
    @CategoryId UNIQUEIDENTIFIER = NULL,
    @FamilyProductId UNIQUEIDENTIFIER = NULL,
    @RestaurantDirectAccess BIT = 0
AS
BEGIN
    SET NOCOUNT ON;

    SELECT b.BusinessId,w.WarehouseId,
           COALESCE(s.WorkSessionId,account.AccountId),w.AllowNegativeStockSales
    FROM dbo.Businesses b
    JOIN dbo.Warehouses w
      ON w.WarehouseId=@WarehouseId AND w.BusinessId=b.BusinessId
     AND w.IsActive=1 AND w.UseForSales=1
    LEFT JOIN dbo.WorkSessions s
      ON @RestaurantAccountId IS NULL
     AND s.WorkSessionId=@WorkSessionId AND s.BusinessId=b.BusinessId
     AND s.TenantId=@TenantId AND s.UserId=@UserId AND s.Status=N'Open' AND s.Kind=N'Normal'
    LEFT JOIN sales.RestaurantAccounts account
      ON @RestaurantAccountId IS NOT NULL
     AND account.AccountId=@RestaurantAccountId AND account.BusinessId=b.BusinessId
     AND account.TenantId=@TenantId AND account.WarehouseId=w.WarehouseId
     AND account.Status=N'Open'
     AND EXISTS(
       SELECT 1 FROM dbo.AppUsers [user]
       WHERE [user].UserId=@UserId AND [user].TenantId=@TenantId
         AND [user].IsActive=1
         AND (@RestaurantDirectAccess=1 OR EXISTS(
           SELECT 1 FROM parties.Waiters waiter
           WHERE waiter.TenantId=[user].TenantId
             AND waiter.PartyId=[user].PartyId AND waiter.IsActive=1)))
    WHERE b.TenantId=@TenantId AND b.BusinessId=@BusinessId AND b.IsActive=1
      AND ((@RestaurantAccountId IS NULL AND s.WorkSessionId IS NOT NULL)
           OR (@RestaurantAccountId IS NOT NULL AND account.AccountId IS NOT NULL));

    DECLARE @FamilyRoot UNIQUEIDENTIFIER;
    SELECT @FamilyRoot=COALESCE(link.ParentProductId,product.ProductId)
    FROM dbo.Products product LEFT JOIN dbo.ProductLinks link
      ON link.TenantId=@TenantId AND link.ChildProductId=product.ProductId AND link.IsActive=1
    WHERE product.ProductId=@FamilyProductId AND product.TenantId=@TenantId;

    DECLARE @Candidates TABLE(
      SortOrder INT NOT NULL PRIMARY KEY,ProductId UNIQUEIDENTIFIER NOT NULL,
      ProductCode NVARCHAR(64) NOT NULL,Reference NVARCHAR(120) NULL,Name NVARCHAR(250) NOT NULL,
      UnitCode NVARCHAR(24) NOT NULL,TaxCode NVARCHAR(16) NOT NULL,TaxRate DECIMAL(9,4) NOT NULL,
      UnitPrice DECIMAL(19,4) NOT NULL,CurrencyCode NVARCHAR(3) NOT NULL,
      IsActive BIT NOT NULL,IsWeighable BIT NOT NULL,AllowsFractionalSale BIT NOT NULL,
      CategoryName NVARCHAR(150) NULL,ProductCategoryId UNIQUEIDENTIFIER NULL,
      ProductBrandId UNIQUEIDENTIFIER NULL,AverageUnitCost DECIMAL(19,6) NOT NULL,
      LatestUnitCost DECIMAL(19,6) NOT NULL,TargetMarginPercent DECIMAL(9,6) NULL);

    DECLARE @PageProducts TABLE(
      SortOrder INT NOT NULL PRIMARY KEY,ProductId UNIQUEIDENTIFIER NOT NULL,
      ProductPriceId UNIQUEIDENTIFIER NOT NULL);
    DECLARE @CategoryFilter TABLE(ProductCategoryId UNIQUEIDENTIFIER NOT NULL PRIMARY KEY);
    IF @CategoryId IS NOT NULL
    BEGIN
      ;WITH CategoryTree AS (
        SELECT ProductCategoryId FROM dbo.ProductCategories
        WHERE TenantId=@TenantId AND ProductCategoryId=@CategoryId AND IsActive=1
        UNION ALL
        SELECT child.ProductCategoryId FROM dbo.ProductCategories child
        JOIN CategoryTree parent ON child.ParentProductCategoryId=parent.ProductCategoryId
        WHERE child.TenantId=@TenantId AND child.IsActive=1
      )
      INSERT @CategoryFilter SELECT ProductCategoryId FROM CategoryTree OPTION(MAXRECURSION 4);
    END;
    ;WITH Ranked AS(
      SELECT ROW_NUMBER() OVER(ORDER BY CASE
               WHEN p.ProductCode=@Search OR p.Sku=@Search OR p.Reference=@Search OR EXISTS(
                 SELECT 1 FROM dbo.ProductBarcodes exactBarcode
                 WHERE exactBarcode.ProductId=p.ProductId AND exactBarcode.TenantId=@TenantId
                   AND exactBarcode.IsActive=1 AND exactBarcode.Barcode=@Search) THEN 0 ELSE 1 END,
               p.Name,p.ProductId) SortOrder,
             p.ProductId,price.ProductPriceId
      FROM dbo.Products p
      JOIN dbo.ProductPrices price
        ON price.BusinessId=@BusinessId AND price.ProductId=p.ProductId AND price.IsActive=1
       AND (price.Amount>0 OR p.IsGenericProduct=1)
       AND price.ValidFrom<=SYSDATETIMEOFFSET()
       AND (price.ValidUntil IS NULL OR price.ValidUntil>SYSDATETIMEOFFSET())
      WHERE p.TenantId=@TenantId
        AND (@FamilyProductId IS NULL OR (@FamilyRoot IS NOT NULL AND
          (p.ProductId=@FamilyRoot OR EXISTS(SELECT 1 FROM dbo.ProductLinks family
            WHERE family.TenantId=@TenantId AND family.ParentProductId=@FamilyRoot
              AND family.ChildProductId=p.ProductId AND family.IsActive=1)))) AND p.IsActive=1 AND p.IsIngredient=0
        AND (@ProductId IS NULL OR p.ProductId=@ProductId)
        AND (@CategoryId IS NULL OR p.ProductCategoryId IN(SELECT ProductCategoryId FROM @CategoryFilter))
        AND(@Search=N'' OR p.Name LIKE @Contains OR p.ProductCode LIKE @Prefix
          OR p.Sku LIKE @Prefix OR p.Reference LIKE @Prefix
          OR EXISTS(SELECT 1 FROM dbo.ProductBarcodes barcode
            WHERE barcode.ProductId=p.ProductId AND barcode.TenantId=@TenantId
              AND barcode.IsActive=1 AND barcode.Barcode LIKE @Prefix)
          OR EXISTS(SELECT 1 FROM dbo.ProductIdentifiers identifier
            WHERE identifier.ProductId=p.ProductId AND identifier.TenantId=@TenantId
              AND identifier.IsActive=1 AND identifier.Value LIKE @Prefix)))
    INSERT @PageProducts
    SELECT SortOrder,ProductId,ProductPriceId
    FROM Ranked WHERE SortOrder>@Skip AND SortOrder<=@Skip+@Take;

    -- UX_ProductPrices_Active guarantees one published price per business/product.
    -- Enrich only this materialized page, never the entire eligible catalog.
    INSERT @Candidates
    SELECT page.SortOrder,p.ProductId,COALESCE(NULLIF(p.ProductCode,N''),NULLIF(p.Sku,N''),N''),
           p.Reference,p.Name,COALESCE(NULLIF(p.BaseUnitCode,N''),N'EA'),
           COALESCE(t.DianTaxCode,N'01'),COALESCE(t.Rate,0),
           price.Amount,price.CurrencyCode,p.IsActive,p.IsWeighable,p.AllowsFractionalSale,
           p.CategoryName,p.ProductCategoryId,p.ProductBrandId,
           COALESCE(price.CostBasisAmount,0),
           COALESCE(latest.LatestUnitCost,price.CostBasisAmount,NULLIF(balance.AverageUnitCost,0),0),
           COALESCE(price.TargetMarginPercent,price.EffectiveMarginPercent)
    FROM @PageProducts page
    JOIN dbo.Products p ON p.ProductId=page.ProductId AND p.TenantId=@TenantId
    JOIN dbo.ProductPrices price ON price.ProductPriceId=page.ProductPriceId
    LEFT JOIN dbo.TaxProfiles t ON t.TaxProfileId=p.TaxProfileId AND t.TenantId=@TenantId AND t.IsActive=1
    LEFT JOIN dbo.InventoryBalances balance
      ON balance.BusinessId=@BusinessId AND balance.WarehouseId=@WarehouseId AND balance.ProductId=p.ProductId
    OUTER APPLY(SELECT TOP(1) cost.LatestUnitCost FROM dbo.SupplierProductLatestCosts cost
      WHERE cost.BusinessId=@BusinessId AND cost.ProductId=p.ProductId
      ORDER BY cost.ObservedAt DESC,cost.SupplierId) latest;

    ;WITH Ancestors AS(
      SELECT candidate.ProductId RootProductId,category.ProductCategoryId,category.ParentProductCategoryId
      FROM @Candidates candidate
      JOIN dbo.ProductCategories category ON category.ProductCategoryId=candidate.ProductCategoryId
      WHERE category.TenantId=@TenantId
      UNION ALL
      SELECT child.RootProductId,parent.ProductCategoryId,parent.ParentProductCategoryId
      FROM Ancestors child JOIN dbo.ProductCategories parent
        ON parent.ProductCategoryId=child.ParentProductCategoryId
      WHERE parent.TenantId=@TenantId)
    SELECT candidate.*,
           COALESCE((SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),ancestor.ProductCategoryId),N',')
             FROM Ancestors ancestor WHERE ancestor.RootProductId=candidate.ProductId),N'') AncestorIds,
           presentation.ImageUrl,
           (SELECT presentation.* FOR JSON PATH,WITHOUT_ARRAY_WRAPPER) PresentationJson
    FROM @Candidates candidate
    OUTER APPLY catalog.ProductPresentation(@TenantId,candidate.ProductId) presentation
    ORDER BY candidate.SortOrder;

    DECLARE @SelectedPriceChannelId UNIQUEIDENTIFIER;
    IF @RestaurantAccountId IS NOT NULL
        SELECT @SelectedPriceChannelId=account.PriceChannelId
        FROM sales.RestaurantAccounts account
        WHERE account.AccountId=@RestaurantAccountId AND account.TenantId=@TenantId
          AND account.BusinessId=@BusinessId AND account.Status=N'Open';
    ELSE
        SELECT @SelectedPriceChannelId=SelectedPriceChannelId
        FROM dbo.SalesDrafts
        WHERE WorkSessionId=@WorkSessionId AND BusinessId=@BusinessId AND UserId=@UserId
          AND WarehouseId=@WarehouseId AND Status=N'Active';
    IF @RestaurantAccountId IS NULL AND @SelectedPriceChannelId IS NULL
    SELECT @SelectedPriceChannelId=CASE
      WHEN(setting.ValidFrom IS NULL OR setting.ValidFrom<=SYSDATETIMEOFFSET())
       AND(setting.ValidUntil IS NULL OR setting.ValidUntil>SYSDATETIMEOFFSET())
      THEN setting.PriceChannelId END
    FROM dbo.Customers customer
    LEFT JOIN dbo.CustomerPricingSettings setting ON setting.CustomerId=customer.CustomerId
    WHERE customer.CustomerId=@CustomerId AND customer.TenantId=@TenantId AND customer.IsActive=1;
    IF @SelectedPriceChannelId IS NOT NULL AND NOT EXISTS (
        SELECT 1 FROM dbo.EffectivePriceChannelBusinesses
        WHERE PriceChannelId=@SelectedPriceChannelId AND BusinessId=@BusinessId AND TenantId=@TenantId)
        SET @SelectedPriceChannelId=NULL;
    SELECT @SelectedPriceChannelId;

    SELECT PriceChannelId,Strategy,Value FROM dbo.PriceChannels
    WHERE IsActive=1 AND PriceChannelId=@SelectedPriceChannelId
      AND TenantId=@TenantId;

    SELECT item.PriceChannelId,item.ProductId,item.MinimumQuantity,item.Amount,item.CurrencyCode
    FROM dbo.PriceChannelItems item
    JOIN @Candidates candidate ON candidate.ProductId=item.ProductId
    JOIN dbo.PriceChannels channelValue ON channelValue.PriceChannelId=item.PriceChannelId
    WHERE channelValue.TenantId=@TenantId AND channelValue.IsActive=1 AND item.IsActive=1
      AND item.PriceChannelId=@SelectedPriceChannelId;

    SELECT exclusion.PriceChannelId,exclusion.ProductId,
           exclusion.ProductCategoryId,exclusion.ProductBrandId
    FROM dbo.PriceChannelExclusions exclusion
    JOIN dbo.PriceChannels channelValue ON channelValue.PriceChannelId=exclusion.PriceChannelId
    WHERE channelValue.TenantId=@TenantId AND channelValue.IsActive=1
      AND exclusion.PriceChannelId=@SelectedPriceChannelId
      AND(exclusion.ProductId IS NULL OR EXISTS(
        SELECT 1 FROM @Candidates candidate WHERE candidate.ProductId=exclusion.ProductId));

    SELECT tenant.AllowPromotionChannelCombination
    FROM dbo.Businesses business JOIN dbo.Tenants tenant ON tenant.TenantId=business.TenantId
    WHERE business.BusinessId=@BusinessId;

    SELECT promotion.PromotionId,promotion.Name,promotion.Priority,promotion.IsCombinable,
           promotion.CouponCode,promotion.CreatedAt,
           COALESCE((SELECT CONVERT(INT,c.ItemType) ItemType,c.ProductId,c.ServiceId,
             c.ProductCategoryId,c.ServiceCategoryId,c.MinQuantity MinimumQuantity,c.MinSubtotal MinimumSubtotal
             FROM dbo.PromotionConditions c WHERE c.PromotionId=promotion.PromotionId
             ORDER BY c.PromotionConditionId FOR JSON PATH),N'[]'),
           COALESCE((SELECT CONVERT(INT,b.BenefitType) BenefitType,CONVERT(INT,b.TargetItemType) TargetItemType,
             b.ProductId,b.ServiceId,b.ProductCategoryId,b.ServiceCategoryId,b.DiscountPercentage,
             b.DiscountAmount,b.FixedUnitPrice,b.AppliesToQuantity
             FROM dbo.PromotionBenefits b WHERE b.PromotionId=promotion.PromotionId
             ORDER BY b.PromotionBenefitId FOR JSON PATH),N'[]')
    FROM dbo.Promotions promotion
    JOIN dbo.Businesses targetBusiness ON targetBusiness.BusinessId=@BusinessId
    WHERE promotion.TenantId=targetBusiness.TenantId
      AND(promotion.AppliesToAllBusinesses=1 OR EXISTS(
        SELECT 1 FROM pricing.PromotionBusinessScopes scope
        WHERE scope.PromotionId=promotion.PromotionId AND scope.BusinessId=@BusinessId))
      AND promotion.IsActive=1
      AND(promotion.StartsAtUtc IS NULL OR promotion.StartsAtUtc<=SYSUTCDATETIME())
      AND(promotion.EndsAtUtc IS NULL OR promotion.EndsAtUtc>=SYSUTCDATETIME())
    ORDER BY promotion.Priority DESC,promotion.CreatedAt,promotion.PromotionId;
END
