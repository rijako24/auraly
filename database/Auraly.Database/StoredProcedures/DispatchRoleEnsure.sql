CREATE PROCEDURE dbo.DispatchRoleEnsure
    @TenantId UNIQUEIDENTIFIER = NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF @@TRANCOUNT=0 THROW 51000,N'La configuración del rol de despacho requiere la transacción del llamador.',1;

    DECLARE @Created TABLE (RoleId UNIQUEIDENTIFIER PRIMARY KEY);
    INSERT dbo.AppRoles (RoleId,TenantId,Name,NormalizedName,Description,IsActive,IsSystemRole,CreatedAt)
    OUTPUT inserted.RoleId INTO @Created
    SELECT NEWID(),tenant.TenantId,N'Despacho',N'DISPATCH',
           N'Gestión de pedidos, despachos y liquidación de recorridos.',1,0,SYSUTCDATETIME()
    FROM dbo.Tenants tenant
    WHERE tenant.IsActive=1 AND (@TenantId IS NULL OR tenant.TenantId=@TenantId)
      AND EXISTS(SELECT 1 FROM dbo.Businesses business WHERE business.TenantId=tenant.TenantId)
      AND NOT EXISTS(SELECT 1 FROM dbo.AppRoles role WITH(UPDLOCK,HOLDLOCK)
        WHERE role.TenantId=tenant.TenantId AND role.NormalizedName=N'DISPATCH');

    INSERT dbo.RolePermissions(RolePermissionId,RoleId,PermissionId,AssignedAt)
    SELECT NEWID(),role.RoleId,permission.PermissionId,SYSUTCDATETIME()
    FROM @Created role
    JOIN dbo.Permissions permission ON
      (permission.Module=N'Dispatching' AND permission.Resource<>N'dispatches.delivery.execute')
      OR permission.Resource IN(N'businesses.read',N'dashboard.read',
        N'orders.read',N'orders.update',N'orders.review',N'orders.recover',N'orders.invoice',
        N'sales.create',N'sales.reprint',N'sales.payments.correct',N'work-sessions.read',
        N'pos.inventory.availability.read',N'expenses.read',N'expenses.create',
        N'sales.returns.read',N'sales.returns.create',N'sales.returns.confirm');
END;
