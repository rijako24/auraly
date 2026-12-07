-- Keep existing line rows and relationships in place. DacFx otherwise rebuilds
-- this table to replace the clustered key while adding the durable LineId.
SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET QUOTED_IDENTIFIER ON;
SET NUMERIC_ROUNDABORT OFF;
GO
IF COL_LENGTH(N'sales.RestaurantCommandLines', N'LineId') IS NULL
BEGIN
    ALTER TABLE sales.RestaurantCommandLines ADD LineId UNIQUEIDENTIFIER NOT NULL
        CONSTRAINT DF_RestaurantCommandLines_LineId DEFAULT NEWSEQUENTIALID();
    ALTER TABLE sales.RestaurantCommandLines DROP CONSTRAINT PK_RestaurantCommandLines;
    ALTER TABLE sales.RestaurantCommandLines DROP CONSTRAINT UQ_RestaurantCommandLines_Addition;
    ALTER TABLE sales.RestaurantCommandLines ALTER COLUMN AccountId UNIQUEIDENTIFIER NULL;
    ALTER TABLE sales.RestaurantCommandLines ALTER COLUMN AdditionId UNIQUEIDENTIFIER NULL;
    CREATE UNIQUE INDEX UX_RestaurantCommandLines_Addition ON sales.RestaurantCommandLines(AdditionId)
        WHERE AdditionId IS NOT NULL;
END;
GO
IF NOT EXISTS (SELECT 1 FROM sys.key_constraints
    WHERE parent_object_id=OBJECT_ID(N'sales.RestaurantCommandLines') AND type='PK')
    ALTER TABLE sales.RestaurantCommandLines ADD CONSTRAINT PK_RestaurantCommandLines
        PRIMARY KEY (CardId,LineId);

GO
IF COL_LENGTH(N'dbo.Businesses', N'OrderSalesWarehouseId') IS NULL
    ALTER TABLE dbo.Businesses ADD OrderSalesWarehouseId UNIQUEIDENTIFIER NULL;
GO
-- Transfer only an unambiguous sales warehouse to the branch configuration.
;WITH Candidates AS (
    SELECT warehouse.BusinessId, MIN(warehouse.WarehouseId) WarehouseId
    FROM dbo.Warehouses warehouse
    WHERE warehouse.IsActive=1 AND warehouse.UseForSales=1 AND warehouse.IsSystem=0
    GROUP BY warehouse.BusinessId HAVING COUNT(*)=1
)
UPDATE business SET OrderSalesWarehouseId=candidate.WarehouseId
FROM dbo.Businesses business
JOIN dbo.Tenants tenant ON tenant.TenantId=business.TenantId AND tenant.IsActive=1
JOIN Candidates candidate ON candidate.BusinessId=business.BusinessId
WHERE business.IsActive=1 AND business.OrderSalesWarehouseId IS NULL
  AND EXISTS (SELECT 1 FROM dbo.SalesRoutes route WHERE route.BusinessId=business.BusinessId AND route.IsActive=1);

IF EXISTS (
    SELECT 1 FROM dbo.Businesses business
    JOIN dbo.Tenants tenant ON tenant.TenantId=business.TenantId AND tenant.IsActive=1
    LEFT JOIN dbo.Warehouses warehouse ON warehouse.BusinessId=business.BusinessId
        AND warehouse.WarehouseId=business.OrderSalesWarehouseId
        AND warehouse.IsActive=1 AND warehouse.UseForSales=1 AND warehouse.IsSystem=0
    WHERE business.IsActive=1 AND warehouse.WarehouseId IS NULL
      AND EXISTS (SELECT 1 FROM dbo.SalesRoutes route WHERE route.BusinessId=business.BusinessId AND route.IsActive=1))
    THROW 51494, N'Hay sedes activas con rutas sin una bodega de venta válida configurada.', 1;
