-- Before this release active quantity channels were visible to every site of their tenant.
-- Refresh only sites that lost channels, including boxes that reconnect after deployment.
DECLARE @AffectedSites NVARCHAR(MAX);
SELECT @AffectedSites=CONCAT('[',STRING_AGG(CONCAT('"',CONVERT(VARCHAR(MAX),site.BusinessId),'"'),','),']')
FROM dbo.Businesses site
WHERE site.IsActive=1 AND EXISTS (
    SELECT 1 FROM dbo.PriceChannels channel
    WHERE channel.TenantId=site.TenantId AND channel.Strategy=N'TieredProductPrice' AND channel.IsActive=1
      AND NOT EXISTS (SELECT 1 FROM dbo.EffectivePriceChannelBusinesses effective
                      WHERE effective.PriceChannelId=channel.PriceChannelId AND effective.BusinessId=site.BusinessId)
);
IF @AffectedSites<>N'[]'
    EXEC dbo.PosPricingConfigurationEnqueue @AffectedSites;
