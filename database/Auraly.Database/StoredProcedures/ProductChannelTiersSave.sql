CREATE PROCEDURE dbo.ProductChannelTiersSave
    @TenantId UNIQUEIDENTIFIER,@BusinessId UNIQUEIDENTIFIER,@UserId UNIQUEIDENTIFIER,
    @ProductId UNIQUEIDENTIFIER,@Rows NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM dbo.Products WHERE TenantId=@TenantId AND ProductId=@ProductId
                   AND IsActive=1 AND IsIngredient=0 AND IsGenericProduct=0)
        THROW 51005,N'El producto no admite escalas de precio.',1;
    DECLARE @Edits TABLE (
        ChannelId UNIQUEIDENTIFIER,NewName NVARCHAR(120),Qty DECIMAL(19,6),Amount DECIMAL(19,4),
        TargetMarginPercent DECIMAL(9,6),AutoUpdatePrice BIT,OriginalId UNIQUEIDENTIFIER,
        OriginalVersion VARCHAR(16),Remove BIT);
    INSERT @Edits SELECT ChannelId,TRIM(NewChannelName),MinimumQuantity,Amount,
        TargetMarginPercent,AutoUpdatePrice,OriginalItemId,OriginalVersion,Remove
    FROM OPENJSON(@Rows) WITH(ChannelId UNIQUEIDENTIFIER,NewChannelName NVARCHAR(120),
        MinimumQuantity DECIMAL(19,6),Amount DECIMAL(19,4),TargetMarginPercent DECIMAL(9,6),
        AutoUpdatePrice BIT,OriginalItemId UNIQUEIDENTIFIER,OriginalVersion VARCHAR(16),Remove BIT);
    DECLARE @Shared BIT=(SELECT SharesProductPrices FROM dbo.Businesses WITH(HOLDLOCK)
        WHERE TenantId=@TenantId AND BusinessId=@BusinessId AND IsActive=1);
    IF @Shared IS NULL THROW 51021,N'La sede ya no está activa.',1;

    DECLARE @New TABLE(Name NVARCHAR(120) PRIMARY KEY,ChannelId UNIQUEIDENTIFIER,NeedsInsert BIT);
    INSERT @New SELECT DISTINCT NewName,NULL,0 FROM @Edits WHERE ChannelId IS NULL;
    IF EXISTS(SELECT n.Name FROM @New n JOIN dbo.PriceChannels c WITH(UPDLOCK,HOLDLOCK)
        ON c.TenantId=@TenantId AND c.Name=n.Name GROUP BY n.Name HAVING COUNT(*)>1)
        THROW 51007,N'Hay varios canales con ese nombre. Selecciona el canal existente.',1;
    UPDATE n SET ChannelId=COALESCE(c.PriceChannelId,NEWID()),NeedsInsert=IIF(c.PriceChannelId IS NULL,1,0)
    FROM @New n LEFT JOIN dbo.PriceChannels c WITH(UPDLOCK,HOLDLOCK) ON c.TenantId=@TenantId AND c.Name=n.Name;

    DECLARE @Headers NVARCHAR(MAX)=(SELECT ChannelId Id,CONCAT('CNL-',LEFT(REPLACE(CONVERT(VARCHAR(36),ChannelId),'-',''),8)) Code,
        Name,N'TieredProductPrice' Strategy,IIF(@Shared=1,'Shared','Independent') ScopeKind,
        CASE WHEN @Shared=0 THEN @BusinessId END IndependentBusinessId FROM @New WHERE NeedsInsert=1 FOR JSON PATH);
    IF EXISTS(SELECT 1 FROM @New WHERE NeedsInsert=1)
        EXEC dbo.PriceChannelHeadersCreate @TenantId,@Headers;
    UPDATE e SET ChannelId=n.ChannelId FROM @Edits e JOIN @New n ON n.Name=e.NewName WHERE e.ChannelId IS NULL;

    IF EXISTS(SELECT 1 FROM @Edits e WHERE NOT EXISTS(
        SELECT 1 FROM dbo.EffectivePriceChannelBusinesses s JOIN dbo.PriceChannels c ON c.PriceChannelId=s.PriceChannelId
        WHERE s.PriceChannelId=e.ChannelId AND s.BusinessId=@BusinessId AND s.TenantId=@TenantId
          AND c.IsActive=1 AND c.Strategy=N'TieredProductPrice'))
        THROW 51021,N'El canal no aplica a esta sede.',1;
    DECLARE @Sites TABLE(BusinessId UNIQUEIDENTIFIER PRIMARY KEY);
    INSERT @Sites SELECT DISTINCT s.BusinessId FROM @Edits e JOIN dbo.EffectivePriceChannelBusinesses s ON s.PriceChannelId=e.ChannelId;
    DECLARE @Ids NVARCHAR(MAX)=(SELECT CONCAT('[',STRING_AGG(CONCAT('"',CONVERT(varchar(max),BusinessId),'"'),','),']') FROM @Sites);
    DECLARE @Permission TABLE(AllowedCount INT);
    INSERT @Permission EXEC dbo.ExecutionBusinessesPermissionCheck @UserId,@TenantId,@Ids,N'pricing.segments.manage';
    IF (SELECT AllowedCount FROM @Permission)<>(SELECT COUNT(*) FROM @Sites)
        THROW 51021,N'Necesitas permiso para administrar canales en todas las sedes del grupo.',1;

    IF EXISTS(SELECT 1 FROM @Edits e WHERE e.OriginalId IS NOT NULL AND NOT EXISTS(
        SELECT 1 FROM dbo.PriceChannelItems i WITH(UPDLOCK,HOLDLOCK) WHERE i.PriceChannelItemId=e.OriginalId
        AND i.PriceChannelId=e.ChannelId AND i.ProductId=@ProductId AND i.IsActive=1 AND i.RowVersion=TRY_CONVERT(BINARY(8),e.OriginalVersion,2)))
        THROW 51007,N'Una escala cambió. Vuelve a abrir el producto.',1;
    DECLARE @Add NVARCHAR(MAX)=(SELECT ChannelId PriceChannelId,@ProductId ProductId,Qty MinimumQuantity,Amount,
        TargetMarginPercent,AutoUpdatePrice FROM @Edits WHERE Remove=0 FOR JSON PATH);
    DECLARE @Retire NVARCHAR(MAX)=(SELECT e.ChannelId PriceChannelId,@ProductId ProductId,i.MinimumQuantity,
        e.OriginalId ExpectedId,e.OriginalVersion ExpectedVersion FROM @Edits e
        JOIN dbo.PriceChannelItems i ON i.PriceChannelItemId=e.OriginalId FOR JSON PATH);
    EXEC dbo.PriceSegmentItemSave @Id=NULL,@BusinessId=@BusinessId,@NewItemsJson=@Add,@RetiredItemsJson=@Retire;
    -- Channel administration uses the header rowversion as its aggregate version.
    UPDATE channel SET Name=channel.Name
    FROM dbo.PriceChannels channel
    WHERE channel.TenantId=@TenantId AND EXISTS(SELECT 1 FROM @Edits e WHERE e.ChannelId=channel.PriceChannelId);
    EXEC dbo.PosPricingConfigurationEnqueue @Ids;
END;
