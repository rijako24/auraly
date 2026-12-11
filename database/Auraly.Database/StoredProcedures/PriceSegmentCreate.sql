CREATE PROCEDURE [dbo].[PriceSegmentCreate] @Id UNIQUEIDENTIFIER,@BusinessId UNIQUEIDENTIFIER,@Code NVARCHAR(32),@Name NVARCHAR(120),@Strategy NVARCHAR(48),@Value DECIMAL(19,6)=NULL,@ItemsJson NVARCHAR(MAX)=N'[]',@ExclusionsJson NVARCHAR(MAX)=N'[]',
 @SavedVersion BINARY(8)=NULL OUTPUT,
    @ScopeKind VARCHAR(12),@IndependentBusinessId UNIQUEIDENTIFIER=NULL,@SelectedBusinessIds NVARCHAR(MAX)=NULL AS
BEGIN SET NOCOUNT ON;
 DECLARE @TenantId UNIQUEIDENTIFIER=(SELECT TenantId FROM dbo.Businesses WHERE BusinessId=@BusinessId);
 IF @TenantId IS NULL THROW 51004,'Business not found',1;
 DECLARE @Headers NVARCHAR(MAX)=(SELECT @Id Id,@Code Code,@Name Name,@Strategy Strategy,
     @Value Value,@ScopeKind ScopeKind,@IndependentBusinessId IndependentBusinessId FOR JSON PATH);
 EXEC dbo.PriceChannelHeadersCreate @TenantId,@Headers;
 IF @ScopeKind='Selected'
    INSERT dbo.PriceChannelBusinesses(PriceChannelId,BusinessId,TenantId)
    SELECT @Id,CONVERT(UNIQUEIDENTIFIER,[value]),@TenantId FROM OPENJSON(@SelectedBusinessIds);

 IF EXISTS(SELECT 1 FROM OPENJSON(@ItemsJson))
    EXEC dbo.PriceSegmentItemSave @Id=@Id,@BusinessId=@BusinessId,@NewItemsJson=@ItemsJson;

 DECLARE @Exclusions TABLE(ScopeType NVARCHAR(16) NOT NULL,ScopeId UNIQUEIDENTIFIER NOT NULL);
 INSERT @Exclusions SELECT ScopeType,ScopeId FROM OPENJSON(@ExclusionsJson)
   WITH(ScopeType NVARCHAR(16) '$.ScopeType',ScopeId UNIQUEIDENTIFIER '$.ScopeId');
 IF EXISTS(SELECT 1 FROM @Exclusions WHERE ScopeType NOT IN(N'Product',N'Category',N'Brand'))
    OR EXISTS(SELECT ScopeType,ScopeId FROM @Exclusions GROUP BY ScopeType,ScopeId HAVING COUNT(*)>1)
    OR EXISTS(SELECT 1 FROM @Exclusions exclusionValue
       WHERE (ScopeType=N'Product' AND NOT EXISTS(SELECT 1 FROM dbo.Products WHERE ProductId=exclusionValue.ScopeId AND TenantId=@TenantId AND IsActive=1))
          OR (ScopeType=N'Category' AND NOT EXISTS(SELECT 1 FROM dbo.ProductCategories WHERE ProductCategoryId=exclusionValue.ScopeId AND TenantId=@TenantId AND IsActive=1))
          OR (ScopeType=N'Brand' AND NOT EXISTS(SELECT 1 FROM dbo.ProductBrands WHERE ProductBrandId=exclusionValue.ScopeId AND TenantId=@TenantId AND IsActive=1)))
    THROW 51005,'Invalid price channel exclusion.',1;
 INSERT dbo.PriceChannelExclusions(PriceChannelExclusionId,PriceChannelId,ScopeType,ProductId,ProductCategoryId,ProductBrandId,CreatedAt)
 SELECT NEWID(),@Id,ScopeType,
        CASE WHEN ScopeType=N'Product' THEN ScopeId END,
        CASE WHEN ScopeType=N'Category' THEN ScopeId END,
        CASE WHEN ScopeType=N'Brand' THEN ScopeId END,SYSDATETIMEOFFSET()
 FROM @Exclusions;
    SELECT @SavedVersion=RowVersion FROM dbo.PriceChannels WHERE PriceChannelId=@Id;
END
