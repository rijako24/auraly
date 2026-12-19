CREATE PROCEDURE dbo.AdministrativeDocumentEditingGrantsApply
AS
BEGIN
    SET NOCOUNT ON;

    IF @@TRANCOUNT=0 OR ISNULL(IS_MEMBER(N'db_owner'),0)<>1
        THROW 51482,N'La migración de permisos requiere la transacción del publicador de base de datos.',1;

    DECLARE @EditingPermissions TABLE (PermissionId UNIQUEIDENTIFIER PRIMARY KEY);
    INSERT @EditingPermissions (PermissionId)
    SELECT PermissionId FROM dbo.Permissions
    WHERE Resource IN(N'accounting.manual.correct-journal',N'purchasing.purchase-orders.edit-confirmed');

    IF (SELECT COUNT(*) FROM @EditingPermissions)<>2
        THROW 51483,N'El catálogo debe tener los dos permisos de edición antes de actualizar los roles.',1;

    DECLARE @NewGrants TABLE (RoleId UNIQUEIDENTIFIER,PermissionId UNIQUEIDENTIFIER);
    INSERT dbo.RolePermissions(RoleId,PermissionId)
    OUTPUT inserted.RoleId,inserted.PermissionId INTO @NewGrants(RoleId,PermissionId)
    SELECT role.RoleId,permission.PermissionId
    FROM dbo.AppRoles role
    CROSS JOIN @EditingPermissions permission
    WHERE role.TenantId IS NOT NULL AND role.IsActive=1
      AND (role.NormalizedName=N'ADMINISTRATIVE'
           OR (role.NormalizedName=N'ADMINISTRATOR' AND role.IsSystemRole=1))
      AND NOT EXISTS(SELECT 1 FROM dbo.RolePermissions existing WITH(UPDLOCK,HOLDLOCK)
          WHERE existing.RoleId=role.RoleId AND existing.PermissionId=permission.PermissionId);

    INSERT dbo.AuditLogs(TenantId,Action,EntityType,EntityId,NewValues)
    SELECT role.TenantId,N'AdministrativeDocumentEditingGrantAdded',N'AppRole',CONVERT(NVARCHAR(36),grantValue.RoleId),
           CONCAT(N'{"resource":"',STRING_ESCAPE(permission.Resource,'json'),N'"}')
    FROM @NewGrants grantValue
    JOIN dbo.AppRoles role ON role.RoleId=grantValue.RoleId
    JOIN dbo.Permissions permission ON permission.PermissionId=grantValue.PermissionId;
END;
