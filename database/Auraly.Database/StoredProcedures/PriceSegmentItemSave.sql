CREATE PROCEDURE [dbo].[PriceSegmentItemSave]
  @Id UNIQUEIDENTIFIER,@BusinessId UNIQUEIDENTIFIER,
  @ProductId UNIQUEIDENTIFIER=NULL,@MinimumQuantity DECIMAL(19,6)=NULL,@Amount DECIMAL(19,4)=NULL,
  @TargetMarginPercent DECIMAL(9,6)=NULL,@AutoUpdatePrice BIT=0,@NewItemsJson NVARCHAR(MAX)=NULL,
  @RetiredItemsJson NVARCHAR(MAX)=NULL AS
BEGIN
  SET NOCOUNT ON;
  DECLARE @TenantId UNIQUEIDENTIFIER=(SELECT TenantId FROM dbo.Businesses WHERE BusinessId=@BusinessId);
  IF @Id IS NOT NULL AND NOT EXISTS(SELECT 1 FROM dbo.PriceChannels WHERE PriceChannelId=@Id AND TenantId=@TenantId)
    THROW 51004,'Segment not found',1;

  DECLARE @Items TABLE(PriceChannelId UNIQUEIDENTIFIER NOT NULL,ProductId UNIQUEIDENTIFIER,MinimumQuantity DECIMAL(19,6),Amount DECIMAL(19,4),
    TargetMarginPercent DECIMAL(9,6),AutoUpdatePrice BIT);
  IF @NewItemsJson IS NULL
    INSERT @Items VALUES(@Id,@ProductId,@MinimumQuantity,@Amount,@TargetMarginPercent,@AutoUpdatePrice);
  ELSE
    INSERT @Items SELECT COALESCE(@Id,PriceChannelId),ProductId,MinimumQuantity,Amount,TargetMarginPercent,AutoUpdatePrice FROM OPENJSON(@NewItemsJson)
      WITH(PriceChannelId UNIQUEIDENTIFIER '$.PriceChannelId',ProductId UNIQUEIDENTIFIER '$.ProductId',MinimumQuantity DECIMAL(19,6) '$.MinimumQuantity',
        Amount DECIMAL(19,4) '$.Amount',TargetMarginPercent DECIMAL(9,6) '$.TargetMarginPercent',
        AutoUpdatePrice BIT '$.AutoUpdatePrice');

  IF EXISTS(SELECT 1 FROM @Items item WHERE NOT EXISTS(SELECT 1 FROM dbo.Products product
      WHERE product.ProductId=item.ProductId AND product.TenantId=@TenantId AND product.IsActive=1))
    THROW 51004,'Product not found',1;
  DECLARE @Retired TABLE(PriceChannelId UNIQUEIDENTIFIER NOT NULL,ProductId UNIQUEIDENTIFIER, MinimumQuantity DECIMAL(19,6),
    ExpectedId UNIQUEIDENTIFIER NULL,ExpectedVersion BINARY(8) NULL,
    PRIMARY KEY(PriceChannelId,ProductId,MinimumQuantity));
  IF @NewItemsJson IS NULL
    INSERT @Retired VALUES(@Id,@ProductId,@MinimumQuantity,NULL,NULL);
  ELSE IF @RetiredItemsJson IS NOT NULL
    INSERT @Retired SELECT COALESCE(@Id,PriceChannelId),ProductId,MinimumQuantity,ExpectedId,
          CONVERT(BINARY(8),ExpectedVersion,2) FROM OPENJSON(@RetiredItemsJson)
      WITH(PriceChannelId UNIQUEIDENTIFIER,ExpectedId UNIQUEIDENTIFIER,ExpectedVersion VARCHAR(16),ProductId UNIQUEIDENTIFIER '$.ProductId', MinimumQuantity DECIMAL(19,6) '$.MinimumQuantity');

  IF EXISTS(SELECT 1 FROM @Items WHERE Amount<=0 OR MinimumQuantity<=0)
    OR EXISTS(SELECT 1 FROM @Items GROUP BY PriceChannelId,ProductId,MinimumQuantity HAVING COUNT(*)>1)
    THROW 51005,N'Cada escala necesita una cantidad y un precio positivos, sin repetir.',1;
  IF EXISTS(SELECT 1 FROM (SELECT PriceChannelId FROM @Items UNION SELECT PriceChannelId FROM @Retired) changed
    WHERE NOT EXISTS(SELECT 1 FROM dbo.PriceChannels c WHERE c.PriceChannelId=changed.PriceChannelId
      AND c.TenantId=@TenantId AND c.Strategy=N'TieredProductPrice'))
    THROW 51004,'Segment not found',1;

  -- Product edits and single-tier writes must also invalidate an open channel editor.
  -- Channel create/settings already write the header in their transaction.
  IF @Id IS NULL OR @NewItemsJson IS NULL
    UPDATE channel SET Name=channel.Name
    FROM dbo.PriceChannels channel
    JOIN (SELECT PriceChannelId FROM @Items UNION SELECT PriceChannelId FROM @Retired) changed
      ON changed.PriceChannelId=channel.PriceChannelId
    WHERE channel.TenantId=@TenantId;

  UPDATE active SET IsActive=0
  FROM dbo.PriceChannelItems active
  JOIN @Retired retired ON retired.ProductId=active.ProductId AND retired.MinimumQuantity=active.MinimumQuantity
  WHERE active.PriceChannelId=retired.PriceChannelId AND active.IsActive=1
    AND (retired.ExpectedId IS NULL OR (active.PriceChannelItemId=retired.ExpectedId AND active.RowVersion=retired.ExpectedVersion));
  IF @RetiredItemsJson IS NOT NULL AND @@ROWCOUNT<>(SELECT COUNT(*) FROM @Retired)
    THROW 51007,N'Una escala ya cambió o fue retirada. Vuelve a abrir el canal antes de guardar.',1;

  IF @NewItemsJson IS NOT NULL AND EXISTS(SELECT 1 FROM dbo.PriceChannelItems active WITH(UPDLOCK,HOLDLOCK)
    JOIN @Items item ON item.ProductId=active.ProductId AND item.MinimumQuantity=active.MinimumQuantity
    WHERE active.PriceChannelId=item.PriceChannelId AND active.IsActive=1)
    THROW 51006,N'El canal ya tiene un precio para una de las cantidades seleccionadas. Revisa sus escalas antes de guardar.',1;

  DECLARE @Now DATETIMEOFFSET=SYSDATETIMEOFFSET();
  INSERT dbo.PriceChannelItems(PriceChannelItemId,PriceChannelId,ProductId,MinimumQuantity,Amount,
    TargetMarginPercent,AutoUpdatePrice,CurrencyCode,ValidFrom,IsActive,CreatedAt)
  SELECT NEWID(),PriceChannelId,ProductId,MinimumQuantity,Amount,TargetMarginPercent,AutoUpdatePrice,N'COP',@Now,1,@Now FROM @Items;
END
