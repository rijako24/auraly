-- A database upgrading directly from rc102 also needs the permission definitions.
INSERT dbo.Permissions(PermissionId,Module,Action,Resource,Description,CreatedAt)
SELECT NEWID(),permission.Module,permission.Action,permission.Resource,permission.Description,SYSUTCDATETIME()
FROM (VALUES
  (N'Accounting',N'Correct',N'accounting.manual.correct-journal',N'Corregir comprobantes y aplicaciones de recibos contabilizados'),
  (N'Purchasing',N'Edit',N'purchasing.purchase-orders.edit-confirmed',N'Editar órdenes de compra confirmadas')
) permission(Module,Action,Resource,Description)
WHERE NOT EXISTS(SELECT 1 FROM dbo.Permissions existing WITH(UPDLOCK,HOLDLOCK) WHERE existing.Resource=permission.Resource);
GO
EXEC dbo.AdministrativeDocumentEditingGrantsApply;
