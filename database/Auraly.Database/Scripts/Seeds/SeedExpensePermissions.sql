SET NOCOUNT ON;
DECLARE @ExpensePermissions TABLE([Action] NVARCHAR(50),[Resource] NVARCHAR(100),[Description] NVARCHAR(500));
INSERT @ExpensePermissions VALUES
 (N'Read',N'expenses.read',N'Consultar gastos y sus reportes'),
 (N'Create',N'expenses.create',N'Registrar y confirmar gastos'),
 (N'Configure',N'expenses.configure',N'Configurar conceptos y cuentas de gasto'),
 (N'Cancel',N'expenses.cancel',N'Anular gastos confirmados');
INSERT dbo.Permissions(PermissionId,Module,Action,Resource,Description,CreatedAt)
SELECT NEWID(),N'Expenses',p.Action,p.Resource,p.Description,SYSUTCDATETIME()
FROM @ExpensePermissions p WHERE NOT EXISTS(SELECT 1 FROM dbo.Permissions x WHERE x.Resource=p.Resource);
GO
