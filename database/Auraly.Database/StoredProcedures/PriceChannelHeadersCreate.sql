CREATE PROCEDURE dbo.PriceChannelHeadersCreate @TenantId UNIQUEIDENTIFIER, @Headers NVARCHAR(MAX)
AS
BEGIN
    SET NOCOUNT ON;
    INSERT dbo.PriceChannels(PriceChannelId,TenantId,Code,Name,Strategy,Value,IsActive,CreatedAt,ScopeKind,IndependentBusinessId)
    SELECT Id,@TenantId,Code,Name,Strategy,Value,1,SYSDATETIMEOFFSET(),ScopeKind,IndependentBusinessId
    FROM OPENJSON(@Headers) WITH (
        Id UNIQUEIDENTIFIER,Code NVARCHAR(32),Name NVARCHAR(120),Strategy NVARCHAR(48),
        Value DECIMAL(19,6),ScopeKind VARCHAR(12),IndependentBusinessId UNIQUEIDENTIFIER);
END;
