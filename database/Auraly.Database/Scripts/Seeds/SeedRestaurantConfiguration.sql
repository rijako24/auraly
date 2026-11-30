SET NOCOUNT ON;
SET XACT_ABORT ON;
BEGIN TRANSACTION;

-- Insert-only: preserve labels and availability on reruns.
INSERT reference.Options
    (OptionId,CatalogCode,Code,Label,Description,IsActive,SortOrder,CreatedAt,UpdatedAt)
SELECT source.Id,N'point-of-sale-mode',source.Code,source.Label,source.Description,
       1,source.SortOrder,SYSUTCDATETIME(),SYSUTCDATETIME()
FROM (VALUES
    (CAST('1a900000-0000-0000-0000-000000000001' AS uniqueidentifier),N'DirectSale',N'Venta directa',N'Punto de venta comercial.',10),
    (CAST('1a900000-0000-0000-0000-000000000003' AS uniqueidentifier),N'Store',N'Tiendas',N'Venta directa con catálogo visual de productos y familias.',15),
    (CAST('1a900000-0000-0000-0000-000000000002' AS uniqueidentifier),N'RestaurantBar',N'Restaurante y bar',N'Atención por mesas y comandas.',20)
) source(Id,Code,Label,Description,SortOrder)
WHERE NOT EXISTS (
    SELECT 1 FROM reference.Options existing
    WHERE existing.CatalogCode=N'point-of-sale-mode' AND existing.Code=source.Code);

INSERT dbo.Permissions(PermissionId,Module,Action,Resource,Description,CreatedAt)
SELECT NEWID(),N'Restaurant',N'Attend',N'restaurant.attend',
       N'Atender mesas, tomar consumos, enviar comandas y generar precuentas sin facturar ni cobrar.',
       SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE Resource=N'restaurant.attend');

INSERT dbo.Permissions(PermissionId,Module,Action,Resource,Description,CreatedAt)
SELECT NEWID(),N'Restaurant',N'OpenWithoutWaiter',
       N'restaurant.tables.open_without_waiter',
       N'Abrir mesas sin seleccionar mesero; los productos agregados quedan a nombre del usuario conectado.',
       SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions
    WHERE Resource=N'restaurant.tables.open_without_waiter');

INSERT dbo.Permissions(PermissionId,Module,Action,Resource,Description,CreatedAt)
SELECT NEWID(),N'Restaurant',N'SelectPriceChannel',
       N'restaurant.price_channels.select',
       N'Seleccionar el canal de precios de una mesa antes de agregar productos.',
       SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions
    WHERE Resource=N'restaurant.price_channels.select');

INSERT dbo.Permissions(PermissionId,Module,Action,Resource,Description,CreatedAt)
SELECT NEWID(),N'Restaurant',N'ReadCommands',N'restaurant.commands.read',
       N'Consultar la pantalla de comandas de las estaciones.',SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE Resource=N'restaurant.commands.read');

INSERT dbo.Permissions(PermissionId,Module,Action,Resource,Description,CreatedAt)
SELECT NEWID(),N'Restaurant',N'ManageCommands',N'restaurant.commands.manage',
       N'Actualizar el estado de las comandas en cocina y barra.',SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE Resource=N'restaurant.commands.manage');

INSERT dbo.Permissions(PermissionId,Module,Action,Resource,Description,CreatedAt)
SELECT NEWID(),N'Restaurant',N'ApproveCancellations',N'restaurant.cancellations.approve',
       N'Aprobar o rechazar cancelaciones de productos enviados a comanda.',SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE Resource=N'restaurant.cancellations.approve');

INSERT dbo.Permissions(PermissionId,Module,Action,Resource,Description,CreatedAt)
SELECT NEWID(),N'Parties',source.Action,source.Resource,source.Description,SYSUTCDATETIME()
FROM (VALUES
    (N'CreateWaiter',N'parties.waiters.create',N'Agregar el rol comercial Mesero sin crear usuarios ni asignar acceso.'),
    (N'ConfigureWaiter',N'parties.waiters.configure',N'Configurar la ficha de Mesero compartida por todas las sedes del tenant.')
) source(Action,Resource,Description)
WHERE NOT EXISTS(SELECT 1 FROM dbo.Permissions existing WHERE existing.Resource=source.Resource);

INSERT reference.Options(OptionId,CatalogCode,Code,Label,Description,IsActive,SortOrder,CreatedAt,UpdatedAt)
SELECT source.Id,N'party-role',source.Code,source.Label,source.Description,1,
    source.SortOrder,SYSUTCDATETIME(),SYSUTCDATETIME()
FROM (VALUES
    (CAST('1a910000-0000-0000-0000-000000000001' AS uniqueidentifier),N'Customer',N'Cliente',N'Ventas, precios y cartera',10),
    (CAST('1a910000-0000-0000-0000-000000000002' AS uniqueidentifier),N'Supplier',N'Proveedor',N'Compras y cuentas por pagar',20),
    (CAST('1a910000-0000-0000-0000-000000000003' AS uniqueidentifier),N'Seller',N'Vendedor',N'Comisiones, rutas y atención comercial',30),
    (CAST('1a910000-0000-0000-0000-000000000004' AS uniqueidentifier),N'Carrier',N'Transportador',N'Despachos y transporte de mercancía',40),
    (CAST('1a910000-0000-0000-0000-000000000005' AS uniqueidentifier),N'Employee',N'Empleado',N'Servicios, disponibilidad y calendario',50),
    (CAST('1a910000-0000-0000-0000-000000000006' AS uniqueidentifier),N'User',N'Usuario',N'Acceso, contraseña y permisos del sistema',60),
    (CAST('1a910000-0000-0000-0000-000000000007' AS uniqueidentifier),N'Waiter',N'Mesero',N'Mesas, consumos y comandas. El usuario se vincula manualmente.',70)
) source(Id,Code,Label,Description,SortOrder)
WHERE NOT EXISTS(SELECT 1 FROM reference.Options existing
    WHERE existing.CatalogCode=N'party-role' AND existing.Code=source.Code);

COMMIT TRANSACTION;
GO
