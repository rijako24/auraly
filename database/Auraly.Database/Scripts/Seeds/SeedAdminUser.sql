SET NOCOUNT ON;
SET XACT_ABORT ON;

IF LOWER(N'$(DeploymentEnvironment)') = N'prod'
BEGIN
    PRINT N'SeedAdminUser: seed de demostración omitido en producción.';
    RETURN;
END;

-- Aprovisionamiento inicial del tenant histórico de prueba.
-- Los despliegues sobre una plataforma existente no recrean este tenant.
IF EXISTS (SELECT 1 FROM dbo.Tenants WHERE TenantKey=N'@auraly')
    RETURN;

BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT 1 FROM dbo.Tenants WITH (UPDLOCK,HOLDLOCK)
    WHERE Email=N'admin@mimosbabyspa.com')
BEGIN
    DECLARE @DemoAdminTenantId UNIQUEIDENTIFIER=NEWID();
    DECLARE @DemoAdminRoleId UNIQUEIDENTIFIER=NEWID();
    DECLARE @DemoAdminPasswordHash NVARCHAR(500)=NULLIF(N'$(BootstrapAdminPasswordHash)',N'');

    INSERT dbo.Tenants(TenantId,Name,Email,IsActive,CreatedAt)
    VALUES(@DemoAdminTenantId,N'Mimos Baby Spa',N'admin@mimosbabyspa.com',1,SYSUTCDATETIME());

    EXEC dbo.TenantBootstrapAdministratorProvision
        @TenantId=@DemoAdminTenantId, @RoleId=@DemoAdminRoleId, @PasswordHash=@DemoAdminPasswordHash,
        @Email=N'admin@mimosbabyspa.com';
END;
COMMIT TRANSACTION;
GO
