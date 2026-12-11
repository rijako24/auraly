-- Decide ownership before changing the schema. An unassigned, ambiguous
-- channel aborts the whole upgrade, including the preceding DDL.
IF COL_LENGTH(N'dbo.PriceChannels',N'ScopeKind') IS NULL
BEGIN
    CREATE TABLE #ChannelScope (
        PriceChannelId UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
        ScopeKind VARCHAR(12) NOT NULL,
        IndependentBusinessId UNIQUEIDENTIFIER NULL
    );
    WITH Topology AS (
        SELECT TenantId, COUNT_BIG(*) SiteCount, SUM(CONVERT(BIGINT,SharesProductPrices)) SharedSites
        FROM dbo.Businesses WITH(HOLDLOCK)
        WHERE IsActive=1 GROUP BY TenantId
    )
    INSERT #ChannelScope
    SELECT c.PriceChannelId,
        CASE WHEN c.Strategy<>N'TieredProductPrice' THEN 'All'
             WHEN topology.SharedSites=topology.SiteCount THEN 'Shared' ELSE 'Independent' END,
        independent.BusinessId
    FROM dbo.PriceChannels c WITH(UPDLOCK,HOLDLOCK)
    LEFT JOIN Topology topology ON topology.TenantId=c.TenantId
    LEFT JOIN dbo.Businesses independent ON c.Strategy=N'TieredProductPrice'
      AND topology.SiteCount=1 AND topology.SharedSites=0
      AND independent.TenantId=c.TenantId AND independent.IsActive=1
    WHERE c.Strategy<>N'TieredProductPrice' OR topology.SiteCount=1 OR topology.SharedSites=topology.SiteCount;

    -- Explicit commercial decision for the 21 existing AURALY development channels.
    IF DB_NAME()=N'auraly-dev'
    INSERT #ChannelScope
    SELECT c.PriceChannelId,'Shared',NULL
    FROM dbo.PriceChannels c
    JOIN dbo.Tenants t ON t.TenantId=c.TenantId AND t.TenantKey=N'@auraly'
    WHERE c.Strategy=N'TieredProductPrice'
      AND (SELECT COUNT(*) FROM dbo.Businesses b WHERE b.TenantId=t.TenantId AND b.IsActive=1 AND b.SharesProductPrices=1)=2
      AND (SELECT COUNT(DISTINCT b.Name) FROM dbo.Businesses b WHERE b.TenantId=t.TenantId
           AND b.IsActive=1 AND b.SharesProductPrices=1 AND b.Name IN(N'AURALY',N'Tienda'))=2
      AND c.Code IN('CNL-045B8D48','CNL-0D625CE0','CNL-2DFEB4E7','CNL-302A5C69',
        'CNL-3F79B2DC','CNL-518A79D0','CNL-6BE40BB6','CNL-74844099','CNL-74D992D0',
        'CNL-7C50FCA2','CNL-87533558','CNL-A3370D50','CNL-AE415D0E','CNL-B5CAF810',
        'CNL-C1364D27','CNL-D3C4E6A0','CNL-D8057D19','CNL-F2CCB2A4','CNL-F660AE3B',
        'CNL-FEB00EC5','MOSTRADOR')
      AND NOT EXISTS(SELECT 1 FROM #ChannelScope s WHERE s.PriceChannelId=c.PriceChannelId);

    IF EXISTS(SELECT 1 FROM dbo.PriceChannels c WHERE NOT EXISTS(
        SELECT 1 FROM #ChannelScope s WHERE s.PriceChannelId=c.PriceChannelId))
        THROW 51005,N'Hay canales por cantidad sin una sede o un grupo de precios confirmado.',1;

    ALTER TABLE dbo.PriceChannels ADD ScopeKind VARCHAR(12) NULL, IndependentBusinessId UNIQUEIDENTIFIER NULL;
    EXEC(N'UPDATE c SET ScopeKind=s.ScopeKind,IndependentBusinessId=s.IndependentBusinessId
           FROM dbo.PriceChannels c JOIN #ChannelScope s ON s.PriceChannelId=c.PriceChannelId;');
    EXEC(N'ALTER TABLE dbo.PriceChannels ALTER COLUMN ScopeKind VARCHAR(12) NOT NULL;');
    DROP TABLE #ChannelScope;
END;
