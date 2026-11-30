DECLARE @Permissions TABLE(
    Module NVARCHAR(50) NOT NULL,
    Action NVARCHAR(50) NOT NULL,
    Resource NVARCHAR(100) NOT NULL,
    Description NVARCHAR(500) NOT NULL);

INSERT @Permissions(Module,Action,Resource,Description)
VALUES
    (N'Sales',N'RemoveLine',N'sales.lines.remove',N'Retirar una línea de una venta en curso'),
    (N'Sales',N'RestartDraft',N'sales.drafts.restart',N'Reiniciar completamente una venta en curso'),
    (N'Sales',N'DeletePausedDraft',N'sales.drafts.paused.delete',N'Eliminar una venta pausada desde el punto de venta'),
    (N'POS',N'AuthorizeSensitiveAction',N'pos.approvals.authorize',N'Aprobar acciones sensibles solicitadas desde el punto de venta'),
    (N'POS',N'ReadApprovals',N'pos.approvals.read',N'Consultar solicitudes de aprobación del punto de venta'),
    (N'POS',N'ChangeSalesWorkspace',N'pos.workspace.change',N'Cambiar la sede y bodega activas de una caja en línea'),
    (N'POS',N'ManageApprovalCredential',N'pos.approvals.manage_credential',N'Crear, rotar o revocar la credencial secundaria de aprobación');

INSERT dbo.Permissions(PermissionId,Module,Action,Resource,Description,CreatedAt)
SELECT NEWID(),source.Module,source.Action,source.Resource,source.Description,SYSUTCDATETIME()
FROM @Permissions source
WHERE NOT EXISTS(
    SELECT 1 FROM dbo.Permissions existing WHERE existing.Resource=source.Resource);

GO
