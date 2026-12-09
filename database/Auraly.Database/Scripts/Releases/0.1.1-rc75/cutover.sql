-- RC50 has no place to store an explicit warehouse. Only a unique existing
-- sales warehouse can be carried over automatically for an active route.
IF COL_LENGTH(N'dbo.Businesses', N'OrderSalesWarehouseId') IS NULL
   AND EXISTS (
       SELECT 1
       FROM dbo.Businesses business
       JOIN dbo.Tenants tenant ON tenant.TenantId=business.TenantId AND tenant.IsActive=1
       LEFT JOIN dbo.Warehouses warehouse ON warehouse.BusinessId=business.BusinessId
           AND warehouse.IsActive=1 AND warehouse.UseForSales=1 AND warehouse.IsSystem=0
       WHERE business.IsActive=1 AND EXISTS (SELECT 1 FROM dbo.SalesRoutes route
           WHERE route.BusinessId=business.BusinessId AND route.IsActive=1)
       GROUP BY business.BusinessId
       HAVING COUNT(warehouse.WarehouseId)<>1)
    THROW 51494, N'Hay sedes activas con rutas cuya bodega de venta debe definirse explícitamente antes del corte.', 1;

IF EXISTS (
    SELECT 1 FROM sales.RestaurantCommandCards card
    JOIN sales.RestaurantCommandRounds round ON round.BusinessId=card.BusinessId AND round.RoundId=card.RoundId
    WHERE card.AccountId IS NOT NULL AND (round.AccountId IS NULL OR round.AccountId<>card.AccountId))
    THROW 51495, N'El historial contiene tarjetas de comanda con una cuenta distinta a la de la ronda.', 1;
