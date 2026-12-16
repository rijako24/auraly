CREATE PROCEDURE [purchasing].[GoodsReceiptRevisionLinesCheck]
    @ReceiptId UNIQUEIDENTIFIER, @TenantId UNIQUEIDENTIFIER, @SupplierId UNIQUEIDENTIFIER,
    @Requested NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    SELECT TOP(1) input.LineNumber
    FROM OPENJSON(@Requested) WITH(LineNumber int,ProductId uniqueidentifier,
      UnitsPerPresentation decimal(19,6),PurchaseOrderLineId uniqueidentifier,
      TaxCode nvarchar(32),TaxRate decimal(9,6),TaxTreatment nvarchar(32)) input
    LEFT JOIN dbo.GoodsReceiptLines line ON line.GoodsReceiptId=@ReceiptId AND line.LineNumber=input.LineNumber
    WHERE (line.LineNumber IS NOT NULL AND (line.IsRemoved=1 OR line.ProductId<>input.ProductId
      OR line.UnitsPerPresentation<>input.UnitsPerPresentation OR line.TaxCode<>input.TaxCode
      OR line.TaxRate<>input.TaxRate OR line.TaxTreatment<>input.TaxTreatment
      OR EXISTS(SELECT line.PurchaseOrderLineId EXCEPT SELECT input.PurchaseOrderLineId)))
      OR (line.LineNumber IS NULL AND (input.PurchaseOrderLineId IS NOT NULL OR NOT EXISTS(
        SELECT 1 FROM dbo.Products product WITH(HOLDLOCK)
        JOIN dbo.SupplierProducts supplierProduct WITH(HOLDLOCK) ON supplierProduct.TenantId=product.TenantId
          AND supplierProduct.ProductId=product.ProductId AND supplierProduct.SupplierId=@SupplierId
          AND supplierProduct.IsActive=1
        WHERE product.ProductId=input.ProductId AND product.TenantId=@TenantId AND product.IsActive=1)))
    ORDER BY input.LineNumber;
END;
