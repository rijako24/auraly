-- Comprobación del contrato de la serie de pedidos después del DACPAC.
IF COL_LENGTH(N'dbo.DocumentSeries', N'OrderSeriesTenantId') IS NULL
   OR NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.DocumentSeries')
       AND name=N'UX_DocumentSeries_OrderSeriesBusiness' AND is_unique=1 AND is_disabled=0)
   OR NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.DocumentSeries')
       AND name=N'UX_DocumentSeries_OrderSeriesTenantCode' AND is_unique=1 AND is_disabled=0)
   OR NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID(N'dbo.DocumentSeries')
       AND name=N'FK_DocumentSeries_OrderSeriesBusiness' AND is_disabled=0)
    THROW 51492, N'El esquema publicado no contiene la serie de pedidos por sede.', 1;

IF OBJECT_DEFINITION(OBJECT_ID(N'billing.TenantDianQuotaSnapshot',N'IF')) NOT LIKE N'%QuotaPeriodStart%'
   OR OBJECT_ID(N'billing.TenantDianQuotaSnapshot',N'IF') IS NULL
   OR NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.FiscalDocumentProcesses')
       AND name=N'IX_FiscalDocumentProcesses_QuotaRecovery' AND is_disabled=0)
    THROW 51493, N'El esquema publicado no contiene la renovación mensual y reanudación del cupo DIAN.', 1;

-- Las empresas existentes conservan sus sedes activas al comenzar a aplicar cupos.
UPDATE tenant SET MaximumBusinesses=siteUsage.ActiveSites
FROM dbo.Tenants tenant
JOIN (SELECT TenantId,COUNT(*) AS ActiveSites FROM dbo.Businesses WHERE IsActive=1 GROUP BY TenantId) siteUsage
  ON siteUsage.TenantId=tenant.TenantId
WHERE tenant.MaximumBusinesses<siteUsage.ActiveSites;
