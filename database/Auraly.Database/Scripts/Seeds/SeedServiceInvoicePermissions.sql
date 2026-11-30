SET NOCOUNT ON;

DECLARE @ServiceInvoicePermissions TABLE
(
    [Action] NVARCHAR(50) NOT NULL,
    [Resource] NVARCHAR(100) NOT NULL,
    [Description] NVARCHAR(500) NOT NULL
);
INSERT @ServiceInvoicePermissions VALUES
    (N'Read',N'service-invoices.read',N'Consultar facturas y servicios facturables'),
    (N'Create',N'service-invoices.create',N'Crear facturas de servicios'),
    (N'OverridePrice',N'service-invoices.price.override',N'Modificar el precio de un servicio al facturar'),
    (N'Discount',N'service-invoices.discount',N'Aplicar descuentos a servicios'),
    (N'Issue',N'service-invoices.issue',N'Emitir facturas electrónicas de servicios'),
    (N'Print',N'service-invoices.print',N'Imprimir facturas de servicios');

INSERT dbo.Permissions(PermissionId,Module,Action,Resource,Description,CreatedAt)
SELECT NEWID(),N'ServiceInvoices',value.Action,value.Resource,value.Description,SYSUTCDATETIME()
FROM @ServiceInvoicePermissions value
WHERE NOT EXISTS(
    SELECT 1 FROM dbo.Permissions currentValue
    WHERE currentValue.Resource=value.Resource);
GO
