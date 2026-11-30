SET NOCOUNT ON;

DECLARE @PlatformPermissions TABLE(Module NVARCHAR(50), Action NVARCHAR(50), Resource NVARCHAR(100), Description NVARCHAR(500));
INSERT INTO @PlatformPermissions VALUES
(N'Tenants',N'Read',N'tenants.read',N'Ver empresas'),
(N'Tenants',N'Create',N'tenants.create',N'Crear empresas'),
(N'Tenants',N'WaiveProvisioningPayment',N'tenants.provisioning.payment.waive',N'Omitir el pago inicial al aprovisionar una empresa'),
(N'Tenants',N'Update',N'tenants.update',N'Actualizar datos de empresas'),
(N'Tenants',N'UpdateCapacity',N'tenants.capacity.update',N'Modificar cupos de usuarios y cajas'),
(N'Tenants',N'UpdateStatus',N'tenants.status.update',N'Activar o inactivar empresas'),
(N'Tenants',N'ReadDevices',N'tenants.devices.read',N'Consultar cajas enroladas de otras empresas'),
(N'Tenants',N'RevokeDevices',N'tenants.devices.revoke',N'Desenrolar cajas de otras empresas'),
(N'Tenants',N'ManageBillingPolicy',N'tenants.billing.policy.manage',N'Configurar la política global de cobranza'),
(N'Tenants',N'ConfirmManualBillingPayment',N'tenants.billing.payment.confirm_manual',N'Confirmar recaudos externos de suscripciones'),
(N'Platform',N'AssignPermissions',N'platform.permissions.assign',N'Delegar permisos de plataforma'),
(N'Platform',N'ReadFiscalCertificateExpiry',N'platform.fiscal_certificates.expiry.read',N'Ver alertas de vencimiento de certificados DIAN');

INSERT dbo.Permissions(PermissionId,Module,Action,Resource,Description,CreatedAt)
SELECT NEWID(),source.Module,source.Action,source.Resource,source.Description,SYSUTCDATETIME()
FROM @PlatformPermissions source
WHERE NOT EXISTS(SELECT 1 FROM dbo.Permissions existing WHERE existing.Resource=source.Resource);

UPDATE existing
SET Module=source.Module,Action=source.Action,Description=source.Description
FROM dbo.Permissions existing
JOIN @PlatformPermissions source ON source.Resource=existing.Resource;

GO
