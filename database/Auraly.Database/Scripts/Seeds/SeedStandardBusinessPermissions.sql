SET NOCOUNT ON;

INSERT dbo.Permissions(PermissionId,Module,Action,Resource,Description,CreatedAt)
SELECT NEWID(),source.Module,source.Action,source.Resource,source.Description,SYSUTCDATETIME()
FROM (VALUES
  (N'TenantProfile',N'Read',N'tenant.profile.read',N'Ver la información y el plan de la empresa propia'),
  (N'TenantProfile',N'Update',N'tenant.profile.update',N'Actualizar la identidad de la empresa propia'),
  (N'POS',N'CreateCustomer',N'pos.customer.create',N'Crear y seleccionar clientes desde el punto de venta'),
  (N'POS',N'ReadInventoryAvailability',N'pos.inventory.availability.read',N'Consultar existencias desde el punto de venta'),
  (N'POS',N'CollectReceivable',N'pos.receivables.payments.create',N'Registrar abonos a cartera desde punto de venta'),
  (N'POS',N'PaySupplier',N'pos.payables.payments.create',N'Registrar pagos a proveedores desde punto de venta'),
  (N'Sales',N'CorrectPaymentMethods',N'sales.payments.correct',N'Corregir medios de pago de comprobantes y recaudos en caja y despachos'),
  (N'Sales',N'ChangePrice',N'sales.change-price',N'Cambiar costo permitido, margen, descuento o precio de una línea de venta'),
  (N'Sales',N'ReadCostAndMargin',N'sales.lines.cost-margin.read',N'Ver costo y margen en la edición de líneas de venta'),
  (N'Sales',N'ChangeDescription',N'sales.lines.change-description',N'Editar la descripción de una línea de venta'),
  (N'Sales',N'ProratedDiscount',N'sales.lines.prorated-discount',N'Aplicar un descuento general prorrateado entre las líneas de una venta'),
  (N'Sales',N'SellBelowCost',N'sales.below-cost',N'Confirmar ventas cuyo neto queda por debajo del costo')
) source(Module,Action,Resource,Description)
WHERE NOT EXISTS(SELECT 1 FROM dbo.Permissions existing WHERE existing.Resource=source.Resource);

GO

-- Conceder solo al crear el permiso. Un cambio de roles posterior se respeta.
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
