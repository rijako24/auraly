-- Confirma que el modelo publicado contiene la resolución de acceso delegada.
-- Los roles y sus asignaciones se administran desde Identidad.
IF OBJECT_DEFINITION(OBJECT_ID(N'dbo.ExecutionAccessResolve', N'P')) LIKE N'%@PlatformTenantId%'
   AND OBJECT_DEFINITION(OBJECT_ID(N'dbo.ExecutionBusinessesPermissionCheck', N'P')) LIKE N'%@PlatformTenantId%'
    RETURN;

THROW 51491, N'El esquema publicado no contiene la resolución de acceso de plataforma de este release.', 1;
