-- ============================================================

-- Script: SeedDevBusiness

-- Para el negocio 22222222-2222-2222-2222-222222222222:

--   1. Aprovisiona el acceso inicial del tenant de demostración al crearlo

--   2. Crea adjuntos (indicaciones, tÃ©rminos)

--   3. Crea adjuntos de confirmaciÃ³n (BusinessAttachments) para messageSequences del agente


-- ============================================================



SET QUOTED_IDENTIFIER ON;

SET NOCOUNT ON;
SET XACT_ABORT ON;

IF LOWER(N'$(DeploymentEnvironment)') = N'prod'
BEGIN
    PRINT N'SeedDevBusiness: seed de demostración omitido en producción.';
    RETURN;
END;



DECLARE @BusinessId UNIQUEIDENTIFIER = '22222222-2222-2222-2222-222222222222';

DECLARE @TenantId UNIQUEIDENTIFIER;





DECLARE @AttachmentId UNIQUEIDENTIFIER = '8a1ec489-f1ba-4c7c-9576-382dfc9a55f1';

DECLARE @AttachmentId2 UNIQUEIDENTIFIER = '9b2fd590-a2cb-5d8d-a687-493efd0b66a2';



-- Crear tenant y negocio si no existen

BEGIN TRANSACTION;
SELECT @TenantId=TenantId FROM dbo.Businesses WHERE BusinessId=@BusinessId;
IF @TenantId IS NULL
    SELECT @TenantId=TenantId FROM dbo.Tenants WITH (UPDLOCK,HOLDLOCK) WHERE Email=N'admin2222@mimosbabyspa.com';
IF @TenantId IS NULL

BEGIN

    SET @TenantId = NEWID();

    INSERT INTO [dbo].[Tenants] ([TenantId], [Name], [Email], [IsActive], [CreatedAt])

    VALUES (@TenantId, N'Mimos Baby Spa 2222', N'admin2222@mimosbabyspa.com', 1, GETUTCDATE());

    DECLARE @DemoBusinessAdminRoleId UNIQUEIDENTIFIER=NEWID();
    EXEC dbo.TenantBootstrapAdministratorProvision @TenantId=@TenantId, @RoleId=@DemoBusinessAdminRoleId;

END

COMMIT TRANSACTION;



IF NOT EXISTS (SELECT 1 FROM [dbo].[Businesses] WHERE [BusinessId] = @BusinessId)

BEGIN

    INSERT INTO [dbo].[Businesses] ([BusinessId], [TenantId], [Name], [Description], [Address], [Phone], [Email], [Website], [IsActive], [CreatedAt])

    VALUES (@BusinessId, @TenantId, N'Mimos Baby Spa Principal', N'Negocio principal', N'Por definir', N'+57 300 000 0000', N'admin2222@mimosbabyspa.com', N'https://mimosbabyspa.com', 1, GETUTCDATE());

    PRINT N'Negocio 22222222 creado.';

END

ELSE

    SELECT @TenantId = [TenantId] FROM [dbo].[Businesses] WHERE [BusinessId] = @BusinessId;



-- ============================================================

-- 2. Adjuntos (BusinessAttachments)

-- ============================================================



IF NOT EXISTS (SELECT 1 FROM [dbo].[BusinessAttachments] WHERE [BusinessAttachmentId] = @AttachmentId)

BEGIN

    INSERT INTO [dbo].[BusinessAttachments] (BusinessAttachmentId, BusinessId, BlobPath, MediaType, Filename, Description, IsActive, CreatedAt)

    VALUES (@AttachmentId, @BusinessId, N'confirmations/indicaciones-para-tu-visita.pdf', N'document', N'Indicaciones-para-tu-visita.pdf', N'Indicaciones para la visita', 1, GETUTCDATE());

    PRINT N'Adjunto creado: indicaciones-para-tu-visita.pdf';

END



IF NOT EXISTS (SELECT 1 FROM [dbo].[BusinessAttachments] WHERE [BusinessId] = @BusinessId AND [BlobPath] = N'confirmations/terminos-y-condiciones.pdf')

BEGIN

    INSERT INTO [dbo].[BusinessAttachments] (BusinessAttachmentId, BusinessId, BlobPath, MediaType, Filename, Description, IsActive, CreatedAt)

    VALUES (@AttachmentId2, @BusinessId, N'confirmations/terminos-y-condiciones.pdf', N'document', N'Terminos-y-condiciones.pdf', N'TÃ©rminos y condiciones', 1, GETUTCDATE());

    PRINT N'Adjunto creado: terminos-y-condiciones.pdf';

END



PRINT N'Seed completado para negocio 22222222-2222-2222-2222-222222222222.';

GO
