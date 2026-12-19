-- Supports direct upgrades from rc99 and environments that already ran rc102.
EXEC dbo.ProductPurchasePackagesBackfill;
GO
-- The definitions may be absent when rc104 was skipped.
INSERT dbo.Permissions(PermissionId,Module,Action,Resource,Description,CreatedAt)
SELECT NEWID(),permission.Module,permission.Action,permission.Resource,permission.Description,SYSUTCDATETIME()
FROM (VALUES
  (N'Accounting',N'Correct',N'accounting.manual.correct-journal',N'Corregir comprobantes y aplicaciones de recibos contabilizados'),
  (N'Purchasing',N'Edit',N'purchasing.purchase-orders.edit-confirmed',N'Editar órdenes de compra confirmadas')
) permission(Module,Action,Resource,Description)
WHERE NOT EXISTS(SELECT 1 FROM dbo.Permissions existing WITH(UPDLOCK,HOLDLOCK) WHERE existing.Resource=permission.Resource);
GO
EXEC dbo.AdministrativeDocumentEditingGrantsApply;
