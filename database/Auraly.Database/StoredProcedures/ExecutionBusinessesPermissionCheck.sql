CREATE PROCEDURE dbo.ExecutionBusinessesPermissionCheck
    @UserId UNIQUEIDENTIFIER,
    @TenantId UNIQUEIDENTIFIER,
    @BusinessIdsJson NVARCHAR(MAX),
    @Permission NVARCHAR(200)
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @IdentityTenantId UNIQUEIDENTIFIER=(SELECT TenantId FROM dbo.AppUsers WHERE UserId=@UserId AND IsActive=1);
    IF @IdentityTenantId IS NULL
    BEGIN
        SELECT 0;
        RETURN;
    END;
    DECLARE @PlatformTenantId UNIQUEIDENTIFIER=(SELECT TenantId FROM dbo.Tenants WHERE TenantId=@IdentityTenantId AND TenantKey=N'@auraly' AND IsActive=1);
    DECLARE @CanReadAll BIT=CASE WHEN EXISTS(
      SELECT 1 FROM dbo.UserRoles userRole
      JOIN dbo.AppRoles roleValue ON roleValue.RoleId=userRole.RoleId AND roleValue.IsActive=1
        AND roleValue.TenantId=@PlatformTenantId
      JOIN dbo.RolePermissions rolePermission ON rolePermission.RoleId=roleValue.RoleId
      JOIN dbo.Permissions permissionValue ON permissionValue.PermissionId=rolePermission.PermissionId
      WHERE userRole.UserId=@UserId AND userRole.BusinessId IS NULL
        AND permissionValue.Resource=N'tenants.read') THEN 1 ELSE 0 END;
    SELECT COUNT(*) FROM OPENJSON(@BusinessIdsJson)
      WITH (BusinessId UNIQUEIDENTIFIER '$') requested
    JOIN dbo.Businesses businessValue
      ON businessValue.BusinessId=requested.BusinessId
     AND businessValue.TenantId=@TenantId AND businessValue.IsActive=1
    WHERE EXISTS(
      SELECT 1 FROM dbo.UserRoles userRole
      JOIN dbo.AppRoles roleValue ON roleValue.RoleId=userRole.RoleId AND roleValue.IsActive=1
      JOIN dbo.RolePermissions rolePermission ON rolePermission.RoleId=roleValue.RoleId
      JOIN dbo.Permissions permissionValue ON permissionValue.PermissionId=rolePermission.PermissionId
      LEFT JOIN dbo.Businesses roleBusiness ON roleBusiness.BusinessId=userRole.BusinessId
      WHERE userRole.UserId=@UserId AND permissionValue.Resource=@Permission
        AND (roleValue.TenantId=@PlatformTenantId
             OR (permissionValue.Resource NOT LIKE N'tenants.%' AND permissionValue.Resource NOT LIKE N'platform.%'))
        AND (roleValue.TenantId=@TenantId OR roleValue.TenantId IS NULL
             OR roleBusiness.TenantId=@TenantId
             OR (@CanReadAll=1 AND roleValue.TenantId=@PlatformTenantId AND userRole.BusinessId IS NULL))
        AND (userRole.BusinessId IS NULL OR userRole.BusinessId=businessValue.BusinessId));
END;
