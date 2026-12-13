IF NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE Resource=N'sales.price_channels.select')
BEGIN
    INSERT dbo.Permissions(PermissionId,Module,Action,Resource,Description,CreatedAt)
    VALUES(NEWID(),N'Sales',N'SelectPriceChannel',N'sales.price_channels.select',
           N'Seleccionar o quitar canal de precios en Venta directa y Tienda',SYSUTCDATETIME());
END;
GO
