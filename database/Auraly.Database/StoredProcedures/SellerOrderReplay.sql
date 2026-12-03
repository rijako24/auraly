CREATE PROCEDURE [dbo].[SellerOrderReplay]
    @BusinessId UNIQUEIDENTIFIER,
    @IdempotencyKey NVARCHAR(200),
    @PublicOrder BIT = 0
AS
BEGIN
    SET NOCOUNT ON;
    -- Serializa solo reintentos de la misma captura. Un rango vacío del índice
    -- de pedidos puede abarcar muchas claves distintas del mismo punto de venta.
    DECLARE @KeyHash varchar(64)=CONVERT(varchar(64),HASHBYTES('SHA2_256',UPPER(TRIM(@IdempotencyKey))),2);
    DECLARE @Resource nvarchar(255)=CONCAT(N'Auraly:OrderCapture:',@BusinessId,N':',@KeyHash);
    DECLARE @LockResult int;
    EXEC @LockResult=sys.sp_getapplock @Resource=@Resource,@LockMode=N'Exclusive',
      @LockOwner=N'Transaction',@LockTimeout=5000;
    IF @LockResult<0 THROW 51304,N'El pedido aún se está registrando. Inténtalo de nuevo.',1;

    SELECT OrderId,ExternalDocumentNumber,Status,Total,ExternalStatus,
           PublicOrderWhatsAppNumber,Currency,PublicOrderRequestHash
    FROM dbo.Orders WITH(READCOMMITTEDLOCK)
    WHERE BusinessId=@BusinessId AND IdempotencyKey=@IdempotencyKey
      AND ((@PublicOrder=1 AND Source=3) OR (@PublicOrder=0 AND Source<>3));
END
