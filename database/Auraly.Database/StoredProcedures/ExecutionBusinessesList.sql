CREATE PROCEDURE [dbo].[ExecutionBusinessesList] @UserId UNIQUEIDENTIFIER,@TenantId UNIQUEIDENTIFIER AS
BEGIN
 SET NOCOUNT ON;
 DECLARE @CanReadAll bit=CASE WHEN EXISTS(SELECT 1 FROM dbo.AppUsers u JOIN dbo.Tenants identityTenant ON identityTenant.TenantId=u.TenantId AND identityTenant.TenantKey=N'@auraly' AND identityTenant.IsActive=1 JOIN dbo.UserRoles ur ON ur.UserId=u.UserId AND ur.BusinessId IS NULL JOIN dbo.AppRoles r ON r.RoleId=ur.RoleId AND r.IsActive=1 AND r.TenantId=identityTenant.TenantId JOIN dbo.RolePermissions rp ON rp.RoleId=r.RoleId JOIN dbo.Permissions p ON p.PermissionId=rp.PermissionId WHERE u.UserId=@UserId AND u.IsActive=1 AND p.Resource=N'tenants.read') THEN 1 ELSE 0 END;
 SELECT b.BusinessId,b.TenantId,b.Name,b.SharesProductPrices,b.TimeZone,
        w.WarehouseId,w.Code,w.Name,w.AllowNegativeStockSales
 FROM dbo.Businesses b
 LEFT JOIN dbo.Warehouses w ON w.BusinessId=b.BusinessId AND w.WarehouseId=b.OrderSalesWarehouseId
   AND w.IsActive=1 AND w.UseForSales=1 AND w.IsSystem=0
 WHERE b.TenantId=@TenantId AND b.IsActive=1 AND(@CanReadAll=1 OR EXISTS(SELECT 1 FROM dbo.UserRoles ur JOIN dbo.AppRoles r ON r.RoleId=ur.RoleId AND r.IsActive=1 WHERE ur.UserId=@UserId AND r.TenantId=@TenantId AND(ur.BusinessId IS NULL OR ur.BusinessId=b.BusinessId)))
 ORDER BY b.Name,b.BusinessId;
END
