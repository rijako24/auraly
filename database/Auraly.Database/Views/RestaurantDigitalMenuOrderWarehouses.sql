CREATE VIEW [sales].[RestaurantDigitalMenuOrderWarehouses]
AS
    SELECT business.BusinessId,business.TenantId,business.RestaurantOrdersWhatsAppNumber,
           source.WarehouseId,pending.WarehouseId AS OrdersWarehouseId
    FROM dbo.Businesses business
    JOIN dbo.Warehouses source
      ON source.BusinessId=business.BusinessId AND source.WarehouseId=business.OrderSalesWarehouseId
     AND source.IsActive=1 AND source.UseForSales=1 AND source.IsSystem=0
    JOIN dbo.Warehouses pending
      ON pending.BusinessId=business.BusinessId AND pending.Code=N'PED'
     AND pending.IsActive=1 AND pending.IsSystem=1
    WHERE business.IsActive=1 AND business.PointOfSaleMode=N'RestaurantBar'
      AND business.RestaurantOrdersWhatsAppNumber IS NOT NULL;
