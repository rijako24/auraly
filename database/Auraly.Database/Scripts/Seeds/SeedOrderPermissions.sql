SET NOCOUNT ON;

DECLARE @OrderPermissions TABLE
(
    [Module] NVARCHAR(50) NOT NULL,
    [Action] NVARCHAR(50) NOT NULL,
    [Resource] NVARCHAR(100) NOT NULL,
    [Description] NVARCHAR(500) NOT NULL
);

INSERT INTO @OrderPermissions ([Module],[Action],[Resource],[Description])
VALUES
    (N'Orders',N'Read',N'orders.read',N'Consultar pedidos del negocio'),
    (N'Orders',N'Create',N'orders.create',N'Crear pedidos comerciales y reservar sus existencias'),
    (N'Orders',N'Update',N'orders.update',N'Editar pedidos comerciales antes de facturarlos'),
    (N'Orders',N'Review',N'orders.review',N'Resolver faltantes de inventario en pedidos en revisión'),
    (N'Orders',N'Recover',N'orders.recover',N'Recuperar un pedido en la venta activa'),
    (N'Orders',N'ReleaseRecovery',N'orders.recovery.release',N'Liberar un pedido ocupado por una caja'),
    (N'Orders',N'Invoice',N'orders.invoice',N'Facturar uno o varios pedidos'),
    (N'Orders',N'Cancel',N'orders.cancel',N'Cancelar pedidos'),
    (N'Orders',N'OverridePricing',N'orders.override-pricing',N'Modificar valores comerciales de pedidos');

INSERT dbo.Permissions
    (PermissionId,Module,Action,Resource,Description,CreatedAt)
SELECT NEWID(),p.Module,p.Action,p.Resource,p.Description,SYSUTCDATETIME()
FROM @OrderPermissions p
WHERE NOT EXISTS (
    SELECT 1 FROM dbo.Permissions existing WHERE existing.Resource=p.Resource);
GO
