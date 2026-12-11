CREATE FUNCTION dbo.PriceChannelsForSitePolicy(
    @TenantId UNIQUEIDENTIFIER, @BusinessId UNIQUEIDENTIFIER, @Shared BIT, @Active BIT
) RETURNS TABLE AS RETURN (
    SELECT channel.PriceChannelId
    FROM dbo.PriceChannels channel
    WHERE channel.TenantId=@TenantId AND @Active=1 AND (
channel.ScopeKind='All'
   OR (channel.ScopeKind='Shared' AND @Shared=1)
   OR (channel.ScopeKind='Independent' AND @BusinessId=channel.IndependentBusinessId
       AND @Shared=0)
   OR (channel.ScopeKind='Selected' AND EXISTS (
       SELECT 1 FROM dbo.PriceChannelBusinesses selection
       WHERE selection.PriceChannelId=channel.PriceChannelId AND selection.BusinessId=@BusinessId))
    )
);
