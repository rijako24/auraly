CREATE PROCEDURE [dbo].[SellerOrderReplay]
    @BusinessId UNIQUEIDENTIFIER,
    @IdempotencyKey NVARCHAR(200),
    @PublicOrder BIT = 0
AS
BEGIN
    SET NOCOUNT ON;
    SELECT OrderId,ExternalDocumentNumber,Status,Total,ExternalStatus,
           PublicOrderWhatsAppNumber,Currency,PublicOrderRequestHash
    FROM dbo.Orders WITH(READCOMMITTEDLOCK)
    WHERE BusinessId=@BusinessId AND IdempotencyKey=@IdempotencyKey
      AND ((@PublicOrder=1 AND Source=3) OR (@PublicOrder=0 AND Source<>3));
END
