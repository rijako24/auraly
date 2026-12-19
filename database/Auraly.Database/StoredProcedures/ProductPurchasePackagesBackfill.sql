CREATE PROCEDURE dbo.ProductPurchasePackagesBackfill
AS
BEGIN
    SET NOCOUNT ON;

    IF @@TRANCOUNT=0 OR ISNULL(IS_MEMBER(N'db_owner'),0)<>1
        THROW 51484,N'La migración de empaques requiere la transacción del publicador.',1;

    -- Keep supplier values for rollback. New captures resolve the package only from Products.
    -- A factor of one is the base unit. Competing or unrecognised packs require a choice in the product.
    DECLARE @MovedPurchasePackages TABLE (Code NVARCHAR(64) NULL);
    ;WITH LegacyPackages AS
    (
        SELECT supplierProduct.TenantId,supplierProduct.ProductId,
               optionRow.Code,supplierProduct.UnitsPerPresentation
        FROM dbo.SupplierProducts supplierProduct
        JOIN dbo.Suppliers supplier ON supplier.TenantId=supplierProduct.TenantId
          AND supplier.SupplierId=supplierProduct.SupplierId AND supplier.IsActive=1
        JOIN dbo.Products product ON product.TenantId=supplierProduct.TenantId
          AND product.ProductId=supplierProduct.ProductId AND product.UnitsPerPurchasePackage IS NULL
          AND product.IsGenericProduct=0
        LEFT JOIN reference.Options optionRow ON optionRow.CatalogCode=N'purchase-presentation'
          AND optionRow.Code=LTRIM(RTRIM(supplierProduct.PurchasePresentationName)) AND optionRow.IsActive=1
        WHERE supplierProduct.IsActive=1 AND supplierProduct.UnitsPerPresentation<>1
        GROUP BY supplierProduct.TenantId,supplierProduct.ProductId,optionRow.Code,supplierProduct.UnitsPerPresentation
    ), Resolved AS
    (
        SELECT TenantId,ProductId,
               CASE WHEN COUNT(*)=1 THEN MAX(Code) END AS Code,
               CASE WHEN COUNT(*)=1 AND MAX(Code) IS NOT NULL THEN MAX(UnitsPerPresentation) ELSE 1 END AS Units
        FROM LegacyPackages
        GROUP BY TenantId,ProductId
    )
    UPDATE product SET PurchasePackageCode=resolved.Code,UnitsPerPurchasePackage=resolved.Units
    OUTPUT inserted.PurchasePackageCode INTO @MovedPurchasePackages(Code)
    FROM dbo.Products product
    JOIN Resolved resolved ON resolved.TenantId=product.TenantId AND resolved.ProductId=product.ProductId
    WHERE product.UnitsPerPurchasePackage IS NULL;
    DECLARE @UnresolvedPurchasePackages INT=(SELECT COUNT(*) FROM @MovedPurchasePackages WHERE Code IS NULL);
    IF @UnresolvedPurchasePackages>0
        PRINT CONCAT(N'Empaques pendientes de revisar en la ficha de producto: ',@UnresolvedPurchasePackages,N'.');
END;
