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
IF NOT EXISTS (SELECT 1 FROM sys.extended_properties WHERE class=0 AND major_id=0 AND minor_id=0
    AND name LIKE N'Auraly.ReleaseSql.%'
    AND CONVERT(nvarchar(128),value) IN (N'0.1.1-rc64/post',N'0.1.1-rc65/post',N'0.1.1-rc66/post',N'0.1.1-rc67/post',
        N'0.1.1-rc68/post',N'0.1.1-rc69/post',N'0.1.1-rc70/post',N'0.1.1-rc73/post',
        N'0.1.1-rc74/post',N'0.1.1-rc75/post'))
BEGIN
    UPDATE tenant SET MaximumBusinesses=siteUsage.ActiveSites
    FROM dbo.Tenants tenant
    JOIN (SELECT TenantId,COUNT(*) AS ActiveSites FROM dbo.Businesses WHERE IsActive=1 GROUP BY TenantId) siteUsage
      ON siteUsage.TenantId=tenant.TenantId
    WHERE tenant.MaximumBusinesses<siteUsage.ActiveSites;
END;
GO

-- Complete existing unconfigured reasons without changing valid account assignments.
DECLARE @Now datetimeoffset(7)=SYSUTCDATETIME(),@Today date=CONVERT(date,SYSUTCDATETIME());
DECLARE @ChangedBusinesses table(BusinessId uniqueidentifier NOT NULL);
DECLARE @PendingReasons table(
    ReasonId uniqueidentifier PRIMARY KEY,TenantId uniqueidentifier NOT NULL,
    BusinessId uniqueidentifier NOT NULL,OccurredOn date NOT NULL,DefaultCategory nvarchar(64) NOT NULL,
    SuggestedAccountId uniqueidentifier NULL);

INSERT @PendingReasons(ReasonId,TenantId,BusinessId,OccurredOn,DefaultCategory,SuggestedAccountId)
SELECT reason.ReasonId,tenant.TenantId,business.BusinessId,dateOfMapping.OccurredOn,category.Code,suggestedAccount.AccountId
FROM dbo.BusinessReasons reason
JOIN dbo.Businesses business ON business.BusinessId=reason.BusinessId AND business.IsActive=1
JOIN dbo.Tenants tenant ON tenant.TenantId=business.TenantId AND tenant.IsActive=1
LEFT JOIN dbo.AccountingTenantSettings settings ON settings.TenantId=tenant.TenantId
CROSS APPLY (VALUES (CASE WHEN settings.EffectiveFrom>@Today THEN settings.EffectiveFrom ELSE @Today END)) dateOfMapping(OccurredOn)
CROSS APPLY (VALUES (CASE reason.ReasonType WHEN N'CashIn' THEN N'OtherIncome' WHEN N'CashOut' THEN N'OtherExpense' END)) category(Code)
OUTER APPLY accounting.CashReasonPostingAccount(tenant.TenantId,business.BusinessId,dateOfMapping.OccurredOn,
    reason.CounterpartAccountingCategory,reason.CounterpartAccountId) existingAccount
OUTER APPLY accounting.CashReasonPostingAccount(tenant.TenantId,business.BusinessId,dateOfMapping.OccurredOn,
    category.Code,NULL) suggestedMapping
OUTER APPLY accounting.CashReasonPostingAccount(tenant.TenantId,business.BusinessId,dateOfMapping.OccurredOn,
    NULL,suggestedMapping.AccountId) suggestedAccount
WHERE reason.ReasonType IN(N'CashIn',N'CashOut') AND reason.CounterpartAccountId IS NULL
  AND existingAccount.AccountId IS NULL;

DECLARE @DefaultAccounts table(TenantId uniqueidentifier NOT NULL,Category nvarchar(64) NOT NULL,
    Code nvarchar(32) NOT NULL,Name nvarchar(200) NOT NULL,AccountType nvarchar(24) NOT NULL,
    FinancialFunction nvarchar(32) NULL,BalanceSide nvarchar(8) NULL,PRIMARY KEY(TenantId,Category));
INSERT @DefaultAccounts(TenantId,Category,Code,Name,AccountType,FinancialFunction,BalanceSide)
SELECT DISTINCT pending.TenantId,definition.Category,definition.AccountCode,definition.AccountName,
    definition.AccountType,definition.FinancialFunction,definition.BalanceSide
FROM @PendingReasons pending
JOIN dbo.AccountingConfigurationProfiles profile ON profile.IsDefault=1 AND profile.IsActive=1
CROSS APPLY accounting.DefaultAccountDefinitions(profile.ProfileCode) definition
WHERE pending.SuggestedAccountId IS NULL AND definition.Category=pending.DefaultCategory
  AND definition.AllowsPosting=1 AND definition.RequiresParty=0;

-- Provision just the required auxiliary from the existing PUC profile.
;WITH accountToCreate AS (
    SELECT *,ROW_NUMBER() OVER(PARTITION BY TenantId,Code ORDER BY Category) AS DuplicateCode
    FROM @DefaultAccounts)
INSERT dbo.AccountingAccounts(AccountId,TenantId,Code,Name,AccountType,AllowsPosting,RequiresParty,IsActive,
    CreatedAt,FinancialFunction,BalanceSide)
SELECT NEWID(),definition.TenantId,definition.Code,definition.Name,definition.AccountType,1,0,1,
    @Now,definition.FinancialFunction,definition.BalanceSide
FROM accountToCreate definition
WHERE definition.DuplicateCode=1 AND NOT EXISTS (
    SELECT 1 FROM dbo.AccountingAccounts account WITH(UPDLOCK,HOLDLOCK)
    WHERE account.TenantId=definition.TenantId AND account.Code=definition.Code);

UPDATE reason SET CounterpartAccountId=provisionalAccount.AccountId,UpdatedAt=@Now
OUTPUT inserted.BusinessId INTO @ChangedBusinesses
FROM @PendingReasons pending
JOIN dbo.BusinessReasons reason ON reason.ReasonId=pending.ReasonId AND reason.BusinessId=pending.BusinessId
LEFT JOIN @DefaultAccounts definition ON definition.TenantId=pending.TenantId AND definition.Category=pending.DefaultCategory
LEFT JOIN dbo.AccountingAccounts profileAccount ON profileAccount.TenantId=pending.TenantId
    AND profileAccount.Code=definition.Code AND (profileAccount.AccountType=definition.AccountType
        OR definition.AccountType=N'Expense' AND profileAccount.AccountType=N'Cost')
CROSS APPLY accounting.CashReasonPostingAccount(pending.TenantId,pending.BusinessId,pending.OccurredOn,
    NULL,COALESCE(pending.SuggestedAccountId,profileAccount.AccountId)) provisionalAccount
WHERE reason.CounterpartAccountId IS NULL;

IF EXISTS (
    SELECT 1 FROM dbo.AccountingTenantSettings settings
    JOIN dbo.Tenants tenant ON tenant.TenantId=settings.TenantId AND tenant.IsActive=1
    JOIN dbo.Businesses business ON business.TenantId=tenant.TenantId AND business.IsActive=1
    JOIN dbo.BusinessReasons reason ON reason.BusinessId=business.BusinessId AND reason.IsActive=1
    OUTER APPLY accounting.CashReasonPostingAccount(tenant.TenantId,business.BusinessId,
        CASE WHEN settings.EffectiveFrom>@Today THEN settings.EffectiveFrom ELSE @Today END,
        reason.CounterpartAccountingCategory,reason.CounterpartAccountId) account
    WHERE (settings.Status=N'Ready' OR (settings.Status=N'Configuring' AND settings.EffectiveFrom IS NOT NULL))
      AND reason.ReasonType IN(N'CashIn',N'CashOut')
      AND account.AccountId IS NULL)
  THROW 51843,N'Hay motivos activos sin una contrapartida válida del PUC y sin cuenta provisional aplicable. Revisa Maestros > Motivos > Caja.',1;

INSERT dbo.PosSynchronizationOutboxMessages(NotificationId,BusinessId,Stream,AvailableThroughCursor,OccurredAt)
SELECT NEWID(),business.BusinessId,N'Configuration',COALESCE(cursorValue.LastCursor,0)+1,@Now
FROM (SELECT DISTINCT BusinessId FROM @ChangedBusinesses) business
OUTER APPLY (
    SELECT MAX(AvailableThroughCursor) LastCursor FROM dbo.PosSynchronizationOutboxMessages WITH(UPDLOCK,HOLDLOCK)
    WHERE BusinessId=business.BusinessId AND Stream=N'Configuration') cursorValue
ORDER BY business.BusinessId OPTION(LOOP JOIN,FORCE ORDER,MAXDOP 1);

GO

-- Register the new capability without changing any effective role grants.
IF COL_LENGTH(N'dbo.SalesDrafts',N'OrderRecoveryClaimId') IS NULL
    THROW 51844,N'El esquema publicado no contiene la recuperación del borrador de venta.',1;

INSERT dbo.Permissions(PermissionId,Module,Action,Resource,Description,CreatedAt)
SELECT NEWID(),N'Orders',N'ReleaseRecovery',N'orders.recovery.release',
       N'Liberar un pedido ocupado por una caja',SYSUTCDATETIME()
WHERE NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE Resource=N'orders.recovery.release');

GO

IF COL_LENGTH(N'sales.RestaurantCancellationRequests',N'OrderItemId') IS NULL
   OR OBJECT_ID(N'sales.FK_RestaurantCancellationRequests_OrderItem',N'F') IS NULL
   OR OBJECT_ID(N'sales.CK_RestaurantCancellationRequests_Origin',N'C') IS NULL
   OR NOT EXISTS (SELECT 1 FROM sys.indexes
                  WHERE object_id=OBJECT_ID(N'sales.RestaurantCancellationRequests')
                    AND name=N'UX_RestaurantCancellationRequests_OrderItem' AND is_unique=1)
    THROW 51496, N'El esquema de anulación de comandas de pedidos está incompleto.', 1;

IF OBJECT_ID(N'inventory.OrderReservedInventory',N'IF') IS NULL
   OR OBJECT_ID(N'inventory.OrderReservedRecipeVersion',N'IF') IS NULL
    THROW 51496, N'Las consultas de reserva de inventario de pedidos no están instaladas.', 1;
