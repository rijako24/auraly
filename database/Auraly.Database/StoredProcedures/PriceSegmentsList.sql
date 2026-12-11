CREATE PROCEDURE [dbo].[PriceSegmentsList] @BusinessId UNIQUEIDENTIFIER AS
BEGIN SET NOCOUNT ON;
 SELECT c.PriceChannelId,c.Code,c.Name,c.IsActive,c.CreatedAt,
   (SELECT COUNT(*) FROM dbo.PriceChannelItems i WHERE i.PriceChannelId=c.PriceChannelId AND i.IsActive=1),
   (SELECT COUNT(*) FROM dbo.CustomerPricingSettings s JOIN dbo.Customers customer ON customer.CustomerId=s.CustomerId
    WHERE customer.TenantId=c.TenantId AND customer.IsActive=1 AND s.PriceChannelId=c.PriceChannelId
      AND s.ValidFrom<=SYSDATETIMEOFFSET() AND(s.ValidUntil IS NULL OR s.ValidUntil>SYSDATETIMEOFFSET())),
   c.Strategy,c.Value,c.ScopeKind,
   (SELECT STRING_AGG(CONVERT(varchar(max),scope.BusinessId),',') FROM dbo.EffectivePriceChannelBusinesses scope
    WHERE scope.PriceChannelId=c.PriceChannelId),c.RowVersion
 FROM dbo.PriceChannels c
 JOIN dbo.EffectivePriceChannelBusinesses businessValue ON businessValue.PriceChannelId=c.PriceChannelId
 WHERE businessValue.BusinessId=@BusinessId
 ORDER BY c.Name;
END
