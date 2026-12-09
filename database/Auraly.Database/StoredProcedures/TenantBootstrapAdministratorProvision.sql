CREATE PROCEDURE [dbo].[TenantBootstrapAdministratorProvision]
    @TenantId UNIQUEIDENTIFIER,
    @RoleId UNIQUEIDENTIFIER,
    @PasswordHash NVARCHAR(500) = NULL,
    @Email NVARCHAR(320) = NULL
AS
BEGIN
    SET NOCOUNT ON;

    IF @@TRANCOUNT = 0
        THROW 51002, 'Initial administrator provisioning requires the tenant creation transaction.', 1;

    DECLARE @IsPlatform bit = CASE WHEN EXISTS (
        SELECT 1 FROM dbo.Tenants WHERE TenantId=@TenantId AND TenantKey=N'@auraly'
    ) THEN 1 ELSE 0 END;

    INSERT dbo.AppRoles(RoleId,TenantId,Name,NormalizedName,Description,IsActive,IsSystemRole,CreatedAt)
    VALUES(@RoleId,@TenantId,
           CASE WHEN @IsPlatform=1 THEN N'Administrador de plataforma' ELSE N'Administrador' END,
           N'ADMINISTRATOR',
           CASE WHEN @IsPlatform=1 THEN N'Administración integral y delegable de la plataforma Auraly.'
                ELSE N'Administración completa de la empresa y todas sus sedes.' END,
           1,1,SYSUTCDATETIME());

    INSERT dbo.RolePermissions(RolePermissionId,RoleId,PermissionId,AssignedAt)
    SELECT NEWID(),@RoleId,PermissionId,SYSUTCDATETIME()
    FROM dbo.Permissions
    WHERE (@IsPlatform=1 OR (Resource NOT LIKE N'tenants.%' AND Resource NOT LIKE N'platform.%'))
      AND Resource NOT LIKE N'agents.%'
      AND Resource NOT LIKE N'conversations.%'
      AND Resource NOT LIKE N'leads.%'
      AND Resource NOT LIKE N'campaigns.%'
      AND Resource<>N'orders.recovery.release'
      AND Resource NOT LIKE N'reservations.%';

    IF @PasswordHash IS NOT NULL
    BEGIN
        DECLARE @UserId uniqueidentifier=NEWID();
        INSERT dbo.AppUsers(UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,
                            PasswordHash,FirstName,LastName,AccessFailedCount,EmailConfirmed,IsActive,CreatedAt)
        VALUES(@UserId,@TenantId,N'admin',N'ADMIN',@Email,UPPER(@Email),
               @PasswordHash,N'Administrador',N'Dev',0,1,1,SYSUTCDATETIME());
        INSERT dbo.UserRoles(UserRoleId,UserId,RoleId,BusinessId,AssignedAt)
        VALUES(NEWID(),@UserId,@RoleId,NULL,SYSUTCDATETIME());
    END;
END;
