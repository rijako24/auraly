SET NOCOUNT ON;
DECLARE @InventoryPermissions TABLE([Action] NVARCHAR(50) NOT NULL,[Resource] NVARCHAR(100) NOT NULL,[Description] NVARCHAR(500) NOT NULL);
INSERT @InventoryPermissions VALUES
(N'Read',N'inventory.read',N'Consultar existencias y kárdex de inventario'),
(N'ReadCosts',N'inventory.costs.read',N'Consultar costos y valorización del inventario'),
(N'Manage',N'inventory.warehouses.manage',N'Crear, editar, activar y desactivar bodegas'),
(N'Manage',N'inventory.reasons.manage',N'Crear, editar, activar y desactivar motivos de inventario'),
(N'Manage',N'inventory.physical-counts.manage',N'Crear, coordinar y cerrar inventarios físicos'),
(N'Capture',N'inventory.physical-counts.capture',N'Capturar preconteos y conteos de inventarios físicos'),
(N'Confirm',N'inventory.counts.confirm',N'Ver y confirmar documentos de conteo físico'),
(N'Confirm',N'inventory.adjustments.confirm',N'Ver, crear y confirmar movimientos de mercancía'),
(N'Dispatch',N'inventory.transfers.dispatch',N'Ver, crear y confirmar salidas de traslados entre bodegas'),
(N'Receive',N'inventory.transfers.receive',N'Ver traslados y confirmar su recepción en la bodega destino'),
(N'Resolve',N'inventory.transfers.resolve-difference',N'Ver traslados y resolver diferencias definitivas de recepción'),
(N'Confirm',N'inventory.conversions.confirm',N'Ver, crear y confirmar conversiones de productos'),
(N'Confirm',N'inventory.production.confirm',N'Ver, crear y confirmar producción de productos con receta'),
(N'Confirm',N'inventory.damages.confirm',N'Ver, crear y confirmar averías de inventario');
INSERT dbo.Permissions(PermissionId,[Module],[Action],[Resource],[Description],CreatedAt)
SELECT NEWID(),N'Inventory',p.Action,p.Resource,p.Description,SYSUTCDATETIME()
FROM @InventoryPermissions p WHERE NOT EXISTS(SELECT 1 FROM dbo.Permissions x WHERE x.Resource=p.Resource);
UPDATE permission SET [Description]=catalog.[Description]
FROM dbo.Permissions permission JOIN @InventoryPermissions catalog ON catalog.Resource=permission.Resource
WHERE permission.[Description]<>catalog.[Description] OR permission.[Description] IS NULL;
GO
