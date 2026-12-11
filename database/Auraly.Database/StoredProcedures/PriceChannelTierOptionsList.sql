CREATE PROCEDURE dbo.PriceChannelTierOptionsList
    @TenantId UNIQUEIDENTIFIER,
    @BusinessId UNIQUEIDENTIFIER,
    @Search NVARCHAR(120),
    @Skip INT
AS
BEGIN
    SET NOCOUNT ON;

    SELECT channel.PriceChannelId, channel.Name, COUNT(*) OVER () AS TotalCount
    FROM dbo.EffectivePriceChannelBusinesses scope
    JOIN dbo.PriceChannels channel ON channel.PriceChannelId = scope.PriceChannelId
    WHERE scope.BusinessId = @BusinessId AND scope.TenantId = @TenantId
      AND channel.Strategy = N'TieredProductPrice' AND channel.IsActive = 1
      AND (@Search = N'' OR CHARINDEX(@Search, channel.Name) > 0)
    ORDER BY channel.Name, channel.PriceChannelId
    OFFSET @Skip ROWS FETCH NEXT 25 ROWS ONLY;
END;
