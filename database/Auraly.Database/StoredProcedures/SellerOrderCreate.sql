CREATE PROCEDURE [dbo].[SellerOrderCreate]
    @OrderId UNIQUEIDENTIFIER,
    @BusinessId UNIQUEIDENTIFIER,
    @CustomerId UNIQUEIDENTIFIER,
    @WarehouseId UNIQUEIDENTIFIER,
    @OrdersWarehouseId UNIQUEIDENTIFIER,
    @ReservationTransferId UNIQUEIDENTIFIER,
    @RouteId UNIQUEIDENTIFIER = NULL,
    @RouteStopId UNIQUEIDENTIFIER = NULL,
    @PartySiteId UNIQUEIDENTIFIER = NULL,
    @CapturedByUserId UNIQUEIDENTIFIER,
    @CapturedOffline BIT,
    @RequiresStockReview BIT,
    @Status INT,
    @CustomerName NVARCHAR(200),
    @Email NVARCHAR(254) = NULL,
    @Phone NVARCHAR(50) = NULL,
    @Identification NVARCHAR(80) = NULL,
    @Address NVARCHAR(500),
    @Notes NVARCHAR(MAX) = NULL,
    @Total DECIMAL(19,4),
    @Number NVARCHAR(300),
    @ExternalStatus NVARCHAR(100),
    @IdempotencyKey NVARCHAR(200),
    @LinesJson NVARCHAR(MAX),
    @RequestedSellerId UNIQUEIDENTIFIER = NULL,
    @RestaurantOrderMode VARCHAR(8) = NULL,
    @PublicOrderRequestHash BINARY(32) = NULL,
    @PublicOrderWhatsAppNumber VARCHAR(16) = NULL,
    @Currency NVARCHAR(10) = N'COP'
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @TenantId UNIQUEIDENTIFIER=(SELECT TenantId FROM dbo.Businesses WHERE BusinessId=@BusinessId AND IsActive=1);
    SET XACT_ABORT ON;

    DECLARE @SellerId UNIQUEIDENTIFIER=(
      SELECT seller.SellerId
      FROM dbo.AppUsers appUser
      INNER JOIN dbo.CommerceSellers seller
        ON seller.PartyId=appUser.PartyId AND seller.TenantId=@TenantId AND seller.IsActive=1
      WHERE appUser.UserId=@CapturedByUserId);
    IF @RouteId IS NOT NULL
    BEGIN
      DECLARE @RouteSellerId UNIQUEIDENTIFIER=(
        SELECT route.SellerId
        FROM dbo.SalesRoutes route
        WHERE route.RouteId=@RouteId AND route.BusinessId=@BusinessId AND route.IsActive=1);
      IF @RouteSellerId IS NULL
        THROW 51300,'La ruta seleccionada no está activa en este negocio.',1;
      IF @SellerId IS NOT NULL AND @SellerId<>@RouteSellerId
        THROW 51300,'La ruta no pertenece al vendedor autenticado.',1;
      SET @SellerId=@RouteSellerId;
    END;
    IF @RequestedSellerId IS NOT NULL
    BEGIN
      IF NOT EXISTS(SELECT 1 FROM dbo.CommerceSellers seller JOIN dbo.Parties party
          ON party.PartyId=seller.PartyId AND party.TenantId=seller.TenantId
          WHERE seller.SellerId=@RequestedSellerId AND seller.TenantId=@TenantId AND seller.IsActive=1 AND party.IsActive=1)
        THROW 51300,N'El vendedor no está activo en esta empresa.',1;
      IF @RouteId IS NOT NULL AND @RequestedSellerId<>@SellerId
        THROW 51300,N'El vendedor seleccionado debe coincidir con la ruta del pedido.',1;
      SET @SellerId=@RequestedSellerId;
    END;
    IF @RestaurantOrderMode IS NULL AND NOT EXISTS(
      SELECT 1
      FROM dbo.Customers customer
      INNER JOIN dbo.PartySites site
        ON site.PartyId=customer.PartyId AND site.PartySiteId=@PartySiteId AND site.IsActive=1
      WHERE customer.CustomerId=@CustomerId AND customer.TenantId=@TenantId
        AND customer.IsActive=1)
      THROW 51300,'La sede del pedido no pertenece al cliente seleccionado.',1;
    IF @RestaurantOrderMode IS NOT NULL AND (
        @CustomerId IS NOT NULL OR @PartySiteId IS NOT NULL OR @CapturedByUserId IS NOT NULL
        OR @RouteId IS NOT NULL OR @RouteStopId IS NOT NULL OR @SellerId IS NOT NULL
        OR @ReservationTransferId IS NOT NULL OR @Status<>8)
      THROW 51300,N'El pedido público debe quedar pendiente de aceptación.',1;
    IF @RouteStopId IS NOT NULL AND NOT EXISTS(
      SELECT 1 FROM dbo.SalesRouteStops stop
      WHERE stop.RouteStopId=@RouteStopId AND stop.RouteId=@RouteId
        AND stop.CustomerId=@CustomerId AND stop.PartySiteId=@PartySiteId AND stop.IsActive=1)
      THROW 51300,'La parada no corresponde a la ruta, cliente y sede seleccionados.',1;

    DECLARE @Subtotal DECIMAL(19,4), @DiscountTotal DECIMAL(19,4);
    SELECT @Subtotal=SUM(j.Quantity*j.UnitPrice),@DiscountTotal=SUM(j.DiscountAmount)
    FROM OPENJSON(@LinesJson) WITH(
      Quantity DECIMAL(19,6) '$.quantity',UnitPrice DECIMAL(19,4) '$.unitPrice',
      DiscountAmount DECIMAL(19,4) '$.discountAmount') j;

    DECLARE @OrderCostCenterId uniqueidentifier=(
        SELECT c.CostCenterId FROM dbo.Businesses b WITH(HOLDLOCK)
        JOIN dbo.AccountingCostCenters c WITH(HOLDLOCK)
          ON c.TenantId=b.TenantId AND c.CostCenterId=b.OrderCostCenterId AND c.IsActive=1
        WHERE b.BusinessId=@BusinessId AND b.TenantId=@TenantId AND b.IsActive=1);
    IF @OrderCostCenterId IS NULL
        THROW 51300,N'Configura el centro de costo de pedidos en la sede.',1;

    INSERT dbo.Orders(OrderId,BusinessId,CostCenterId,CustomerId,WarehouseId,OrdersWarehouseId,ReservationTransferId,
        SellerId,RouteId,RouteStopId,PartySiteId,CapturedByUserId,CapturedOffline,RequiresStockReview,
        Source,FulfillmentMode,Status,CustomerNameSnapshot,
        CustomerEmailSnapshot,CustomerPhoneSnapshot,CustomerDocumentSnapshot,DeliveryAddressSnapshot,Notes,
        Currency,Subtotal,DiscountTotal,TaxTotal,Total,CustomerConfirmed,ExternalDocumentNumber,ExternalStatus,
        IdempotencyKey,RestaurantOrderMode,PublicOrderRequestHash,PublicOrderWhatsAppNumber,CreatedAt,UpdatedAt)
    VALUES(@OrderId,@BusinessId,@OrderCostCenterId,@CustomerId,@WarehouseId,@OrdersWarehouseId,@ReservationTransferId,
        @SellerId,@RouteId,@RouteStopId,@PartySiteId,@CapturedByUserId,@CapturedOffline,@RequiresStockReview,
        CASE WHEN @RestaurantOrderMode IS NULL THEN 1 ELSE 3 END,0,@Status,@CustomerName,@Email,@Phone,@Identification,@Address,@Notes,
        @Currency,@Subtotal,@DiscountTotal,0,@Total,1,@Number,@ExternalStatus,@IdempotencyKey,
        @RestaurantOrderMode,@PublicOrderRequestHash,@PublicOrderWhatsAppNumber,SYSUTCDATETIME(),SYSUTCDATETIME());

    INSERT dbo.OrderItems(OrderItemId,OrderId,BusinessId,ProductId,Sku,ProductCodeSnapshot,ProductNameSnapshot,
        DescriptionSnapshot,UnitCodeSnapshot,Quantity,UnitPrice,DocumentUnitCost,IsGenericProductSnapshot,DiscountAmount,TaxAmount,LineTotal,RawPayloadJson,CreatedAt)
    SELECT NEWID(),@OrderId,@BusinessId,j.ProductId,j.Code,j.Code,j.Name,
        CASE WHEN @RestaurantOrderMode IS NULL THEN j.Name ELSE j.Description END,
        j.UnitCode,j.Quantity,j.UnitPrice,j.DocumentUnitCost,j.IsGenericProductSnapshot,j.DiscountAmount,j.TaxAmount,j.LineTotal,j.RawPayloadJson,SYSUTCDATETIME()
    FROM OPENJSON(@LinesJson) WITH(
        ProductId UNIQUEIDENTIFIER '$.productId',
        Code NVARCHAR(100) '$.code',
        Name NVARCHAR(250) '$.name',
        Description NVARCHAR(250) '$.description',
        UnitCode NVARCHAR(24) '$.unitCode',
        Quantity DECIMAL(19,6) '$.quantity',
        UnitPrice DECIMAL(19,4) '$.unitPrice',
        DocumentUnitCost DECIMAL(19,6) '$.documentUnitCost',
        IsGenericProductSnapshot BIT '$.isGenericProductSnapshot',
        DiscountAmount DECIMAL(19,4) '$.discountAmount',
        TaxAmount DECIMAL(19,4) '$.taxAmount',
        LineTotal DECIMAL(19,4) '$.lineTotal',
        RawPayloadJson NVARCHAR(MAX) '$.rawPayloadJson') j;

    IF @@ROWCOUNT = 0 THROW 51301, 'El pedido requiere al menos un producto.', 1;
END
