CREATE PROCEDURE [dbo].[SellerOrderReplace]
    @OrderId UNIQUEIDENTIFIER,
    @BusinessId UNIQUEIDENTIFIER,
    @CustomerId UNIQUEIDENTIFIER,
    @PartySiteId UNIQUEIDENTIFIER,
    @CustomerName NVARCHAR(150),
    @CustomerIdentification NVARCHAR(80) = NULL,
    @CustomerEmail NVARCHAR(200) = NULL,
    @CustomerPhone NVARCHAR(50) = NULL,
    @CustomerAddress NVARCHAR(500) = NULL,
    @Notes NVARCHAR(MAX) = NULL,
    @Total DECIMAL(19,4),
    @ReservationTransferId UNIQUEIDENTIFIER,
    @Status INT,
    @ExternalStatus NVARCHAR(80),
    @RequiresStockReview BIT,
    @LinesJson NVARCHAR(MAX),
    @UserId UNIQUEIDENTIFIER,
    @WorkSessionId UNIQUEIDENTIFIER = NULL,
    @RequestedSellerId UNIQUEIDENTIFIER = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    DECLARE @IsPublic bit=0;
    SELECT @IsPublic=CASE WHEN Source=3 THEN 1 ELSE 0 END
    FROM dbo.Orders WITH(UPDLOCK,HOLDLOCK) WHERE OrderId=@OrderId AND BusinessId=@BusinessId;
    IF @RequestedSellerId IS NOT NULL AND NOT EXISTS(
      SELECT 1 FROM dbo.Orders currentOrder WHERE currentOrder.OrderId=@OrderId
        AND currentOrder.BusinessId=@BusinessId AND currentOrder.SellerId=@RequestedSellerId)
    BEGIN
      IF NOT EXISTS(SELECT 1 FROM dbo.CommerceSellers seller JOIN dbo.Parties party
          ON party.PartyId=seller.PartyId AND party.TenantId=seller.TenantId
          JOIN dbo.Businesses business ON business.TenantId=seller.TenantId AND business.BusinessId=@BusinessId
          WHERE seller.SellerId=@RequestedSellerId AND seller.IsActive=1 AND party.IsActive=1)
        THROW 51300,N'El vendedor no está activo en esta empresa.',1;
      IF EXISTS(SELECT 1 FROM dbo.Orders orders JOIN dbo.SalesRoutes route ON route.RouteId=orders.RouteId
          WHERE orders.OrderId=@OrderId AND orders.BusinessId=@BusinessId AND route.SellerId<>@RequestedSellerId)
        THROW 51300,N'El vendedor seleccionado debe coincidir con la ruta del pedido.',1;
    END;

    DECLARE @Subtotal DECIMAL(19,4), @DiscountTotal DECIMAL(19,4);
    SELECT @Subtotal=SUM(j.Quantity*j.UnitPrice),
           @DiscountTotal=SUM(j.DiscountAmount)
    FROM OPENJSON(@LinesJson) WITH(
        Quantity DECIMAL(19,6) '$.quantity',UnitPrice DECIMAL(19,4) '$.unitPrice',
        DiscountAmount DECIMAL(19,4) '$.discountAmount') j;

    UPDATE dbo.Orders
    SET SellerId=COALESCE(@RequestedSellerId,SellerId), CustomerId=@CustomerId,PartySiteId=@PartySiteId,
        CustomerNameSnapshot=CASE WHEN @IsPublic=1 THEN CustomerNameSnapshot ELSE @CustomerName END,
        CustomerDocumentSnapshot=CASE WHEN @IsPublic=1 THEN CustomerDocumentSnapshot ELSE @CustomerIdentification END,
        CustomerEmailSnapshot=CASE WHEN @IsPublic=1 THEN CustomerEmailSnapshot ELSE @CustomerEmail END,
        CustomerPhoneSnapshot=CASE WHEN @IsPublic=1 THEN CustomerPhoneSnapshot ELSE @CustomerPhone END,
        DeliveryAddressSnapshot=CASE WHEN @IsPublic=1 THEN DeliveryAddressSnapshot ELSE @CustomerAddress END,
        Notes=@Notes,Subtotal=@Subtotal,DiscountTotal=@DiscountTotal,Total=@Total,
        Status=@Status,ExternalStatus=@ExternalStatus,
        ReservationTransferId=@ReservationTransferId,
        ReleaseTransferId=NULL,
        RequiresStockReview=@RequiresStockReview,
        UpdatedAt=SYSUTCDATETIME()
    WHERE OrderId=@OrderId AND BusinessId=@BusinessId AND (Status IN(2,5) OR (@IsPublic=1 AND Status=4))
      AND NOT EXISTS(SELECT 1 FROM dbo.OrderInvoiceLinks link WHERE link.OrderId=@OrderId);
    IF @@ROWCOUNT <> 1 THROW 51303, 'No se pudo actualizar el pedido.', 1;

    IF @IsPublic=1
    BEGIN
        SELECT SourceOrderItemId,ProductId,Code,Name,UnitCode,Quantity,UnitPrice,DocumentUnitCost,
               IsGenericProductSnapshot,DiscountAmount,LineTotal,TaxAmount,RawPayloadJson,ParentPosition
        INTO #PublicUpdate
        FROM OPENJSON(@LinesJson) WITH(
            SourceOrderItemId uniqueidentifier '$.sourceOrderItemId',ProductId uniqueidentifier '$.productId',
            Code nvarchar(100) '$.code',Name nvarchar(250) '$.name',UnitCode nvarchar(24) '$.unitCode',
            Quantity decimal(19,6) '$.quantity',UnitPrice decimal(19,4) '$.unitPrice',DocumentUnitCost decimal(19,6) '$.documentUnitCost',
            IsGenericProductSnapshot bit '$.isGenericProductSnapshot',DiscountAmount decimal(19,4) '$.discountAmount',
            LineTotal decimal(19,4) '$.lineTotal',TaxAmount decimal(19,4) '$.taxAmount',
            RawPayloadJson nvarchar(max) '$.rawPayloadJson',ParentPosition int '$.parentPosition');
        IF NOT EXISTS(SELECT 1 FROM #PublicUpdate) THROW 51304,'El pedido requiere al menos un producto.',1;

        UPDATE item SET ProductNameSnapshot=changed.Name,UnitCodeSnapshot=changed.UnitCode,
            Quantity=changed.Quantity,UnitPrice=changed.UnitPrice,DocumentUnitCost=changed.DocumentUnitCost,
            IsGenericProductSnapshot=changed.IsGenericProductSnapshot,DiscountAmount=changed.DiscountAmount,
            TaxAmount=changed.TaxAmount,LineTotal=changed.LineTotal,UpdatedAt=SYSUTCDATETIME(),
            RawPayloadJson=JSON_MODIFY(changed.RawPayloadJson,'$.ParentLine',changed.ParentPosition)
        FROM dbo.OrderItems item
        JOIN #PublicUpdate changed ON changed.SourceOrderItemId=item.OrderItemId AND changed.ProductId=item.ProductId
        WHERE item.OrderId=@OrderId AND item.BusinessId=@BusinessId AND item.RemovedAt IS NULL;
        IF @@ROWCOUNT<>(SELECT COUNT(*) FROM #PublicUpdate WHERE SourceOrderItemId IS NOT NULL)
            THROW 51303,'Los renglones del pedido cambiaron. Vuelve a recuperarlo.',1;

        UPDATE item SET RemovedAt=SYSUTCDATETIME(),UpdatedAt=SYSUTCDATETIME()
        FROM dbo.OrderItems item
        WHERE item.OrderId=@OrderId AND item.BusinessId=@BusinessId AND item.RemovedAt IS NULL
          AND NOT EXISTS(SELECT 1 FROM #PublicUpdate changed WHERE changed.SourceOrderItemId=item.OrderItemId)
          AND EXISTS(SELECT 1 FROM sales.RestaurantCommandLines cooked
                     WHERE cooked.OrderId=@OrderId AND cooked.OrderItemId=item.OrderItemId);
        DELETE item FROM dbo.OrderItems item
        WHERE item.OrderId=@OrderId AND item.BusinessId=@BusinessId AND item.RemovedAt IS NULL
          AND NOT EXISTS(SELECT 1 FROM #PublicUpdate changed WHERE changed.SourceOrderItemId=item.OrderItemId);

        INSERT dbo.OrderItems(OrderItemId,OrderId,BusinessId,ProductId,Sku,ProductCodeSnapshot,ProductNameSnapshot,
            DescriptionSnapshot,UnitCodeSnapshot,Quantity,UnitPrice,DocumentUnitCost,IsGenericProductSnapshot,DiscountAmount,TaxAmount,LineTotal,RawPayloadJson,CreatedAt)
        SELECT NEWID(),@OrderId,@BusinessId,ProductId,Code,Code,Name,NULL,UnitCode,Quantity,UnitPrice,DocumentUnitCost,
               IsGenericProductSnapshot,DiscountAmount,TaxAmount,LineTotal,RawPayloadJson,SYSUTCDATETIME()
        FROM #PublicUpdate WHERE SourceOrderItemId IS NULL;
    END
    ELSE
    BEGIN
    DELETE dbo.OrderItems WHERE OrderId=@OrderId;
    INSERT dbo.OrderItems(OrderItemId,OrderId,BusinessId,ProductId,Sku,ProductCodeSnapshot,ProductNameSnapshot,
        DescriptionSnapshot,UnitCodeSnapshot,Quantity,UnitPrice,DocumentUnitCost,IsGenericProductSnapshot,DiscountAmount,TaxAmount,LineTotal,RawPayloadJson,CreatedAt)
    SELECT NEWID(),@OrderId,@BusinessId,j.ProductId,j.Code,j.Code,j.Name,j.Name,j.UnitCode,j.Quantity,j.UnitPrice,j.DocumentUnitCost,j.IsGenericProductSnapshot,j.DiscountAmount,j.TaxAmount,j.LineTotal,j.RawPayloadJson,SYSUTCDATETIME()
    FROM OPENJSON(@LinesJson) WITH(
        ProductId UNIQUEIDENTIFIER '$.productId',Code NVARCHAR(100) '$.code',Name NVARCHAR(250) '$.name',
        UnitCode NVARCHAR(24) '$.unitCode',Quantity DECIMAL(19,6) '$.quantity',UnitPrice DECIMAL(19,4) '$.unitPrice',DocumentUnitCost DECIMAL(19,6) '$.documentUnitCost',IsGenericProductSnapshot BIT '$.isGenericProductSnapshot',DiscountAmount DECIMAL(19,4) '$.discountAmount',
        LineTotal DECIMAL(19,4) '$.lineTotal',TaxAmount DECIMAL(19,4) '$.taxAmount',
        RawPayloadJson NVARCHAR(MAX) '$.rawPayloadJson') j;
    IF @@ROWCOUNT = 0 THROW 51304, 'El pedido requiere al menos un producto.', 1;
    END;

    IF @WorkSessionId IS NOT NULL
    BEGIN
        UPDATE dbo.OrderClaims
        SET ReleasedAt=COALESCE(ReleasedAt,SYSUTCDATETIME())
        WHERE OrderId=@OrderId AND BusinessId=@BusinessId
          AND WorkSessionId=@WorkSessionId AND UserId=@UserId
          AND ReleasedAt IS NULL;
    END
END
