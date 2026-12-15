CREATE PROCEDURE [dbo].[ExecutionAccessResolve] @UserId UNIQUEIDENTIFIER,@TenantId UNIQUEIDENTIFIER,@BusinessId UNIQUEIDENTIFIER=NULL AS
BEGIN
 SET NOCOUNT ON;
 DECLARE @IdentityTenantId UNIQUEIDENTIFIER=(SELECT TenantId FROM dbo.AppUsers WHERE UserId=@UserId AND IsActive=1);
 DECLARE @PlatformTenantId UNIQUEIDENTIFIER=(SELECT TenantId FROM dbo.Tenants WHERE TenantId=@IdentityTenantId AND TenantKey=N'@auraly' AND IsActive=1);
 DECLARE @CanReadAll bit=CASE WHEN EXISTS(
     SELECT 1 FROM dbo.UserRoles ur
     JOIN dbo.AppRoles r ON r.RoleId=ur.RoleId AND r.IsActive=1 AND r.TenantId=@PlatformTenantId
     JOIN dbo.RolePermissions rp ON rp.RoleId=r.RoleId
     JOIN dbo.Permissions p ON p.PermissionId=rp.PermissionId
     WHERE ur.UserId=@UserId AND ur.BusinessId IS NULL AND p.Resource=N'tenants.read') THEN 1 ELSE 0 END;
 IF @IdentityTenantId IS NULL OR NOT EXISTS(SELECT 1 FROM dbo.Tenants WHERE TenantId=@TenantId AND IsActive=1) OR(@BusinessId IS NOT NULL AND NOT EXISTS(SELECT 1 FROM dbo.Businesses WHERE BusinessId=@BusinessId AND TenantId=@TenantId AND IsActive=1)) OR(@CanReadAll=0 AND NOT EXISTS(SELECT 1 FROM dbo.UserRoles ur JOIN dbo.AppRoles r ON r.RoleId=ur.RoleId AND r.IsActive=1 LEFT JOIN dbo.Businesses b ON b.BusinessId=ur.BusinessId WHERE ur.UserId=@UserId AND(r.TenantId=@TenantId OR b.TenantId=@TenantId) AND(@BusinessId IS NULL OR ur.BusinessId IS NULL OR ur.BusinessId=@BusinessId))) RETURN;
 ;WITH ApplicableRoles AS(
     SELECT DISTINCT r.RoleId,r.Name,r.TenantId,r.NormalizedName,r.IsSystemRole
     FROM dbo.UserRoles ur JOIN dbo.AppRoles r ON r.RoleId=ur.RoleId AND r.IsActive=1
     WHERE ur.UserId=@UserId AND (
         (r.TenantId=@TenantId AND (@BusinessId IS NULL OR ur.BusinessId IS NULL OR ur.BusinessId=@BusinessId))
         OR r.TenantId IS NULL
         OR (@CanReadAll=1 AND r.TenantId=@PlatformTenantId AND ur.BusinessId IS NULL))
 ), ApplicablePermissions AS(
     SELECT DISTINCT p.Resource
     FROM ApplicableRoles ar
     JOIN dbo.RolePermissions rp ON rp.RoleId=ar.RoleId
     JOIN dbo.Permissions p ON p.PermissionId=rp.PermissionId
     WHERE p.Resource<>N'orders.recovery.release'
       AND (ar.TenantId=@PlatformTenantId
         OR (p.Resource NOT LIKE N'tenants.%' AND p.Resource NOT LIKE N'platform.%'))
 )
 SELECT N'Role',Name FROM ApplicableRoles
 UNION ALL
 SELECT N'Permission',Resource FROM ApplicablePermissions
 UNION ALL
 -- An existing scoped administrative role supplies this fixed capability.
 SELECT N'Permission',p.Resource
 FROM dbo.Permissions p
 WHERE @BusinessId IS NOT NULL AND p.Resource=N'orders.recovery.release'
   AND EXISTS (SELECT 1 FROM ApplicablePermissions WHERE Resource=N'orders.read')
   AND EXISTS (
       SELECT 1 FROM ApplicableRoles
       WHERE (NormalizedName=N'ADMINISTRATOR' AND IsSystemRole=1
                AND (TenantId=@TenantId OR TenantId=@PlatformTenantId))
          OR (NormalizedName IN(N'ADMINISTRATIVE',N'DISPATCH') AND TenantId=@TenantId))
 ORDER BY 1,2;
END
