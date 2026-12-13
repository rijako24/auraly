IF NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE Resource=N'sales.price_channels.select')
BEGIN
    DECLARE @ChannelPermission uniqueidentifier=NEWID();
    INSERT dbo.Permissions(PermissionId,Module,Action,Resource,Description,CreatedAt)
    VALUES(@ChannelPermission,N'Sales',N'SelectPriceChannel',N'sales.price_channels.select',
           N'Seleccionar o quitar canal de precios en Venta directa y Tienda',SYSUTCDATETIME());
    INSERT dbo.RolePermissions(RolePermissionId,RoleId,PermissionId,AssignedAt)
    SELECT NEWID(),RoleId,@ChannelPermission,SYSUTCDATETIME()
    FROM dbo.AppRoles
    WHERE TenantId IS NOT NULL AND (NormalizedName=N'ADMINISTRATIVE'
        OR (NormalizedName=N'ADMINISTRATOR' AND IsSystemRole=1));
END;
GO
