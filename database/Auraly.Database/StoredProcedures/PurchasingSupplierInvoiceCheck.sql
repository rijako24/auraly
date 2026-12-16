CREATE PROCEDURE [purchasing].[SupplierInvoiceCheck]
    @BusinessId UNIQUEIDENTIFIER, @ClaimsJson NVARCHAR(MAX), @ReceiptId UNIQUEIDENTIFIER=NULL
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Claims TABLE(SupplierId UNIQUEIDENTIFIER,InvoiceNumber NVARCHAR(80));
    INSERT @Claims SELECT SupplierId,InvoiceNumber
    FROM OPENJSON(@ClaimsJson) WITH(SupplierId UNIQUEIDENTIFIER,InvoiceNumber NVARCHAR(80))
    WHERE InvoiceNumber IS NOT NULL;
    IF NOT EXISTS(SELECT 1 FROM @Claims) RETURN;

    IF EXISTS(SELECT 1 FROM @Claims GROUP BY SupplierId,InvoiceNumber HAVING COUNT(*)>1)
      OR EXISTS(SELECT 1 FROM @Claims input JOIN dbo.GoodsReceipts receipt WITH(UPDLOCK,HOLDLOCK)
        ON receipt.BusinessId=@BusinessId AND receipt.SupplierId=input.SupplierId
        AND receipt.SupplierInvoiceNumber=input.InvoiceNumber
        WHERE @ReceiptId IS NULL OR @ReceiptId<>receipt.GoodsReceiptId)
      OR EXISTS(SELECT 1 FROM @Claims input JOIN dbo.GoodsReceipts receipt WITH(UPDLOCK,HOLDLOCK)
        ON receipt.BusinessId=@BusinessId AND receipt.SupplierId=input.SupplierId
        AND receipt.ReservedSupplierInvoiceNumber=input.InvoiceNumber
        WHERE @ReceiptId IS NULL OR @ReceiptId<>receipt.GoodsReceiptId)
      OR EXISTS(SELECT 1 FROM @Claims input JOIN dbo.Expenses expense WITH(UPDLOCK,HOLDLOCK)
        ON expense.BusinessId=@BusinessId AND expense.SupplierId=input.SupplierId
        AND expense.SupplierDocumentNumber=input.InvoiceNumber)
      OR EXISTS(SELECT 1 FROM @Claims input JOIN purchasing.GoodsReceiptCostDocuments cost WITH(UPDLOCK,HOLDLOCK)
        ON cost.SupplierId=input.SupplierId AND cost.DocumentNumber=input.InvoiceNumber
        AND cost.SourceEntryId IS NULL)
        THROW 51748,N'La factura del proveedor ya está registrada o reservada en otro documento.',1;
END;
