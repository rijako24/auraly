CREATE PROCEDURE dbo.PosPricingConfigurationEnqueue @BusinessIdsJson NVARCHAR(MAX) AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @Target TABLE(BusinessId UNIQUEIDENTIFIER NOT NULL PRIMARY KEY);
    INSERT @Target SELECT DISTINCT TRY_CONVERT(UNIQUEIDENTIFIER,[value])
    FROM OPENJSON(@BusinessIdsJson);
    INSERT dbo.PosSynchronizationOutboxMessages(
      NotificationId,BusinessId,Stream,AvailableThroughCursor,OccurredAt)
    SELECT NEWID(),target.BusinessId,N'Configuration',ISNULL(latest.CursorValue,0)+1,SYSDATETIMEOFFSET()
    FROM @Target target
    OUTER APPLY(
      SELECT MAX(AvailableThroughCursor) CursorValue
      FROM dbo.PosSynchronizationOutboxMessages WITH(UPDLOCK,HOLDLOCK)
      WHERE BusinessId=target.BusinessId AND Stream=N'Configuration') latest;
END;
