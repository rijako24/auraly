CREATE PROCEDURE [dbo].[SellerOrderContextGet]
    @TenantId UNIQUEIDENTIFIER,
    @BusinessId UNIQUEIDENTIFIER,
    @CustomerId UNIQUEIDENTIFIER,
    @SiteId UNIQUEIDENTIFIER = NULL,
    @WarehouseId UNIQUEIDENTIFIER = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SELECT COALESCE(p.DisplayName,p.LegalName,CONCAT(p.FirstName,N' ',p.LastName)),p.Identification,email.Value,
           COALESCE(NULLIF(LTRIM(RTRIM(site.Phone)),N''),phone.Value),
           COALESCE(site.AddressLine,N''),orders.WarehouseId,site.PartySiteId,
           CAST(COALESCE(sourceWarehouse.AllowNegativeStockSales,0) AS BIT),
           CAST(CASE WHEN business.OrderSalesWarehouseId=sourceWarehouse.WarehouseId
             AND sourceWarehouse.UseForSales=1 AND sourceWarehouse.IsSystem=0 THEN 1 ELSE 0 END AS BIT)
    FROM dbo.Customers customer INNER JOIN dbo.Parties p ON p.PartyId=customer.PartyId
    OUTER APPLY(SELECT TOP(1) contact.Value FROM dbo.PartyContacts contact WHERE contact.PartyId=p.PartyId AND contact.ContactType=N'Email' AND contact.IsActive=1 ORDER BY contact.IsPrimary DESC,contact.CreatedAt) email
    OUTER APPLY(SELECT TOP(1) contact.Value FROM dbo.PartyContacts contact WHERE contact.PartyId=p.PartyId AND contact.ContactType=N'Phone' AND contact.IsActive=1 ORDER BY contact.IsPrimary DESC,contact.CreatedAt) phone
    INNER JOIN dbo.PartySites site
      ON site.PartyId=p.PartyId AND site.PartySiteId=@SiteId AND site.IsActive=1
    CROSS APPLY(SELECT TOP(1) WarehouseId FROM dbo.Warehouses WHERE BusinessId=@BusinessId AND Code=N'PED' AND IsActive=1 ORDER BY CreatedAt) orders
    LEFT JOIN dbo.Warehouses sourceWarehouse
      ON sourceWarehouse.WarehouseId=@WarehouseId
     AND sourceWarehouse.BusinessId=@BusinessId
     AND sourceWarehouse.IsActive=1
    INNER JOIN dbo.Businesses business ON business.BusinessId=@BusinessId AND business.TenantId=customer.TenantId
    WHERE customer.CustomerId=@CustomerId AND customer.TenantId=@TenantId AND customer.IsActive=1;
END
