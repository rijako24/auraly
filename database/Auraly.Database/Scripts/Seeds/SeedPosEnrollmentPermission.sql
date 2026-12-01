SET NOCOUNT ON;

IF NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE Resource=N'pos.devices.enroll')
BEGIN
    INSERT dbo.Permissions
        (PermissionId,Module,Action,Resource,Description,CreatedAt)
    VALUES
        (NEWID(),N'POS',N'EnrollDevice',N'pos.devices.enroll',
         N'Autorizar el enrolamiento offline de una caja',SYSUTCDATETIME());
END;
GO
