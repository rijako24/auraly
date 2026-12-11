CREATE VIEW dbo.EffectivePriceChannelBusinesses AS
SELECT channel.PriceChannelId, business.TenantId, business.BusinessId
FROM dbo.Businesses business
CROSS APPLY dbo.PriceChannelsForSitePolicy(
    business.TenantId,business.BusinessId,business.SharesProductPrices,business.IsActive) channel;
