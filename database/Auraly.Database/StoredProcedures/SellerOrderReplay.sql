CREATE PROCEDURE [dbo].[SellerOrderReplay]
    @BusinessId UNIQUEIDENTIFIER,
    @IdempotencyKey NVARCHAR(200),
    @PublicOrder BIT = 0
AS
BEGIN
    SET NOCOUNT ON;
    SELECT OrderId,ExternalDocumentNumber,Status,Total,ExternalStatus,
           PublicOrderWhatsAppNumber,Currency,PublicOrderRequestHash
    -- The caller holds the capture lock for this exact key. A scan can wait
    -- on an unrelated order while it is holding the site's numbering cursor.
    FROM dbo.Orders WITH(READCOMMITTEDLOCK, FORCESEEK(UX_Orders_BusinessId_IdempotencyKey (BusinessId, IdempotencyKey)))
    WHERE BusinessId=@BusinessId AND IdempotencyKey=@IdempotencyKey
      AND IdempotencyKey IS NOT NULL
      AND ((@PublicOrder=1 AND Source=3) OR (@PublicOrder=0 AND Source<>3));
END
