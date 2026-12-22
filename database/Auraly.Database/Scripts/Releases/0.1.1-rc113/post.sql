DECLARE @Category nvarchar(128)=N'PurchaseReturnValuationDifference';
DECLARE @DisplayName nvarchar(160)=N'Diferencia de valoración en devolución de proveedor';
DECLARE @AccountCode nvarchar(32)=N'52959504';
DECLARE @Now datetimeoffset=SYSDATETIMEOFFSET();
EXEC reporting.PayrollContributionReportDefaults;
EXEC payroll.InstitutionsProvision;

INSERT reference.Options(OptionId,CatalogCode,Code,Label,IsActive,SortOrder,CreatedAt,UpdatedAt)
SELECT '73000000-0000-0000-0000-000000000025',N'accounting-document-type',N'PayrollContributionPayment',
       N'Egreso de aportes de nómina',1,201,@Now,@Now
WHERE NOT EXISTS(SELECT 1 FROM reference.Options
    WHERE CatalogCode=N'accounting-document-type' AND Code=N'PayrollContributionPayment');

INSERT dbo.AccountingConfigurationProfileAccounts
  (ProfileCode,Category,DisplayName,AccountCode,AccountName,AccountType,AllowsPosting,
   RequiresParty,IsRequired,DisplayOrder,FinancialFunction,BalanceSide)
SELECT profile.ProfileCode,N'SupplierCommercialDiscount',N'Descuento comercial en nota crédito de proveedor',
  NULL,NULL,N'Expense',1,0,0,67,N'General',N'Debit'
FROM dbo.AccountingConfigurationProfiles profile
WHERE profile.ProfileCode=N'AURALY_CO'
  AND NOT EXISTS(SELECT 1 FROM dbo.AccountingConfigurationProfileAccounts existing
    WHERE existing.ProfileCode=profile.ProfileCode AND existing.Category=N'SupplierCommercialDiscount');

INSERT dbo.AccountingConfigurationProfileAccounts
  (ProfileCode,Category,DisplayName,AccountCode,AccountName,AccountType,AllowsPosting,
   RequiresParty,IsRequired,DisplayOrder,FinancialFunction,BalanceSide)
SELECT profile.ProfileCode,@Category,@DisplayName,@AccountCode,@DisplayName,N'Expense',1,0,0,66,N'General',N'Debit'
FROM dbo.AccountingConfigurationProfiles profile
WHERE profile.ProfileCode=N'AURALY_CO'
  AND NOT EXISTS(SELECT 1 FROM dbo.AccountingConfigurationProfileAccounts existing
    WHERE existing.ProfileCode=profile.ProfileCode AND existing.Category=@Category);

INSERT dbo.AccountingAccounts
  (AccountId,TenantId,Code,Name,AccountType,AllowsPosting,RequiresParty,IsActive,CreatedAt,FinancialFunction,BalanceSide)
SELECT NEWID(),tenant.TenantId,definition.AccountCode,definition.AccountName,definition.AccountType,
  definition.AllowsPosting,definition.RequiresParty,1,@Now,definition.FinancialFunction,definition.BalanceSide
FROM dbo.Tenants tenant
CROSS APPLY accounting.DefaultAccountDefinitions(N'AURALY_CO') definition
WHERE tenant.IsActive=1 AND definition.Category=@Category
  AND NOT EXISTS(SELECT 1 FROM dbo.AccountingAccounts existing
    WHERE existing.TenantId=tenant.TenantId AND existing.Code=definition.AccountCode);

INSERT dbo.AccountingAccountMappings(MappingId,TenantId,BusinessId,Category,AccountId,EffectiveFrom,EffectiveTo,CreatedAt)
SELECT NEWID(),tenant.TenantId,NULL,@Category,account.AccountId,CONVERT(date,'20000101'),NULL,@Now
FROM dbo.Tenants tenant
JOIN dbo.AccountingAccounts account ON account.TenantId=tenant.TenantId
  AND account.Code=@AccountCode AND account.Name=@DisplayName
CROSS APPLY accounting.PostingAccountEligibility(tenant.TenantId,@Category,account.AccountId) eligible
WHERE tenant.IsActive=1
  AND NOT EXISTS(SELECT 1 FROM dbo.AccountingAccountMappings existing
    WHERE existing.TenantId=tenant.TenantId AND existing.BusinessId IS NULL AND existing.Category=@Category);
