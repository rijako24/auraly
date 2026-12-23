-- Corte acumulado desde RC105. El publicador conserva la transacción y el recibo de este post.
-- Los bloques históricos mantienen la semántica aprobada. Sus recibos previos se respetan en DEV.

-- RC106: Catálogo de modos de retención.
IF NOT EXISTS (
    SELECT 1 FROM sys.extended_properties
    WHERE class=0 AND major_id=0 AND minor_id=0 AND name LIKE N'Auraly.ReleaseSql.%'
      AND CONVERT(nvarchar(128),value) IN (N'0.1.1-rc106/post',N'0.1.1-rc107/post')
)
BEGIN
    -- El publicador de actualizaciones omite las semillas de aprovisionamiento.
    INSERT [reference].[Options]
        (OptionId,CatalogCode,Code,Label,IsActive,SortOrder,CreatedAt,UpdatedAt)
    SELECT source.OptionId,N'counterparty-withholding-mode',source.Code,source.Label,1,
           source.SortOrder,SYSUTCDATETIME(),SYSUTCDATETIME()
    FROM (VALUES
        ('65B00000-0000-0000-0000-000000000001',N'AboveBase',N'Supera la base',10),
        ('65B00000-0000-0000-0000-000000000002',N'Always',N'Permanente',20),
        ('65B00000-0000-0000-0000-000000000003',N'SelfWithholding',N'Autorretenedor',30),
        ('65B00000-0000-0000-0000-000000000004',N'NotApplicable',N'No aplica',40)
    ) source(OptionId,Code,Label,SortOrder)
    WHERE NOT EXISTS (
        SELECT 1 FROM [reference].[Options] existing WITH (UPDLOCK,HOLDLOCK)
        WHERE existing.CatalogCode=N'counterparty-withholding-mode' AND existing.Code=source.Code
    );
END;
GO

-- RC108: Afiliaciones de nómina y funciones financieras del PUC.
IF NOT EXISTS (
    SELECT 1 FROM sys.extended_properties
    WHERE class=0 AND major_id=0 AND minor_id=0 AND name LIKE N'Auraly.ReleaseSql.%'
      AND CONVERT(nvarchar(128),value) IN (N'0.1.1-rc108/post')
)
BEGIN
    -- El publicador de actualizaciones omite las semillas de aprovisionamiento.
    INSERT [reference].[Options]
        (OptionId,CatalogCode,Code,Label,IsActive,SortOrder,CreatedAt,UpdatedAt)
    SELECT source.OptionId,N'counterparty-withholding-mode',source.Code,source.Label,1,
           source.SortOrder,SYSUTCDATETIME(),SYSUTCDATETIME()
    FROM (VALUES
        ('65B00000-0000-0000-0000-000000000001',N'AboveBase',N'Supera la base',10),
        ('65B00000-0000-0000-0000-000000000002',N'Always',N'Permanente',20),
        ('65B00000-0000-0000-0000-000000000003',N'SelfWithholding',N'Autorretenedor',30),
        ('65B00000-0000-0000-0000-000000000004',N'NotApplicable',N'No aplica',40)
    ) source(OptionId,Code,Label,SortOrder)
    WHERE NOT EXISTS (
        SELECT 1 FROM [reference].[Options] existing WITH (UPDLOCK,HOLDLOCK)
        WHERE existing.CatalogCode=N'counterparty-withholding-mode' AND existing.Code=source.Code
    );

    -- Publish payroll affiliations already recorded by each tenant, without changing contracts.
    DECLARE @PayrollCatalogLoadedAt datetimeoffset(7)=SYSUTCDATETIME();
    INSERT payroll.Institutions(TenantId,Kind,PartyId,IsActive,UpdatedAt)
    SELECT DISTINCT employment.TenantId, affiliation.Kind, affiliation.PartyId, 1, @PayrollCatalogLoadedAt
    FROM payroll.Employments employment
    CROSS APPLY(VALUES(N'Health',employment.HealthPartyId),(N'Pension',employment.PensionPartyId),
        (N'Severance',employment.SeverancePartyId),(N'Risk',employment.RiskPartyId),
        (N'Compensation',employment.CompensationPartyId)) affiliation(Kind,PartyId)
    JOIN dbo.Parties party ON party.TenantId=employment.TenantId AND party.PartyId=affiliation.PartyId
    WHERE party.PartyType=N'Organization' AND NOT EXISTS(
        SELECT 1 FROM payroll.Institutions existing WITH(UPDLOCK,HOLDLOCK)
        WHERE existing.TenantId=employment.TenantId AND existing.Kind=affiliation.Kind AND existing.PartyId=affiliation.PartyId);

    -- Transfer legacy financial controls to the PUC before publishing the new writers.
    -- The release runner owns the transaction. Rows with an ambiguous purpose abort it.
    DECLARE @Required TABLE (TenantId uniqueidentifier NOT NULL, AccountId uniqueidentifier NOT NULL,
        FinancialFunction nvarchar(64) NOT NULL, BankAccountId uniqueidentifier NULL);

    INSERT @Required
    SELECT m.TenantId,m.AccountId,allowed.FinancialFunction,NULL
    FROM dbo.AccountingAccountMappings m
    CROSS APPLY accounting.PostingCategoryControlFunction(m.Category) allowed
    WHERE allowed.FinancialFunction NOT IN(N'General',N'UnallocatedPurchaseCost');

    INSERT @Required
    SELECT a.TenantId,a.AccountId,N'Payable',NULL
    FROM dbo.AccountingAccounts a WHERE a.OpensSupplierPayable=1;

    INSERT @Required
    SELECT DISTINCT form.TenantId,form.AccountId,allowed.FinancialFunction,
        CASE WHEN method.Code=N'Transfer' THEN form.BankAccountId END
    FROM reference.PaymentMethods form
    JOIN reference.Options method ON method.OptionId=form.PaymentTypeId AND method.CatalogCode=N'payment-method'
    CROSS APPLY (VALUES(N'PosPaymentMethod',form.UseForSales),
        (N'CustomerPaymentMethod',form.UseForReceipts),(N'SupplierPaymentMethod',form.UseForSupplierPayments),
        (N'CustomerPaymentMethod',form.UseForPayroll)) useCase(SourceType,Enabled)
    CROSS APPLY accounting.PaymentPostingCategory(useCase.SourceType,method.Code) category
    CROSS APPLY accounting.PostingCategoryControlFunction(category.Category) allowed
    WHERE form.IsActive=1 AND form.AccountId IS NOT NULL AND useCase.Enabled=1
        AND allowed.FinancialFunction<>N'General';

    DECLARE @Resolved TABLE (TenantId uniqueidentifier NOT NULL, AccountId uniqueidentifier NOT NULL PRIMARY KEY,
        FinancialFunction nvarchar(64) NOT NULL, BankAccountId uniqueidentifier NULL,
        Functions int NOT NULL, Banks int NOT NULL);

    INSERT @Resolved
    SELECT TenantId,AccountId,MAX(FinancialFunction),
        CONVERT(uniqueidentifier,MAX(CONVERT(char(36),BankAccountId))),
        COUNT(DISTINCT FinancialFunction),COUNT(DISTINCT BankAccountId)
    FROM @Required GROUP BY TenantId,AccountId;

    DECLARE @Issue nvarchar(2048);
    SELECT TOP(1) @Issue=CONCAT(N'Revisa el auxiliar ',a.Code,N' de la empresa ',a.TenantId,
        N'. Sus asignaciones, naturaleza o vínculos bancarios tienen funciones incompatibles.')
    FROM @Resolved r JOIN dbo.AccountingAccounts a ON a.AccountId=r.AccountId AND a.TenantId=r.TenantId
    WHERE r.Functions<>1 OR r.Banks>1 OR a.AllowsPosting=0
        OR a.FinancialFunction NOT IN(N'General',r.FinancialFunction)
        OR (r.BankAccountId IS NOT NULL AND a.BankAccountId<>r.BankAccountId)
        OR (r.FinancialFunction IN(N'Cash',N'Bank',N'CardClearing',N'SupplierAdvance',N'Receivable')
            AND (a.AccountType<>N'Asset' OR a.BalanceSide<>N'Debit'))
        OR (r.FinancialFunction IN(N'CreditCardLiability',N'CustomerAdvance',N'Payable')
            AND (a.AccountType<>N'Liability' OR a.BalanceSide<>N'Credit'))
        OR (r.FinancialFunction=N'Bank' AND a.RequiresParty=1)
        OR EXISTS (SELECT 1 FROM dbo.AccountingAccountMappings m
            WHERE m.TenantId=a.TenantId AND m.AccountId=a.AccountId AND NOT EXISTS(
                SELECT 1 FROM accounting.PostingCategoryControlFunction(m.Category) allowed
                WHERE allowed.FinancialFunction=r.FinancialFunction))
    ORDER BY a.TenantId,a.Code;
    IF @Issue IS NOT NULL THROW 51411,@Issue,1;

    -- Payroll owns net pay and employee loans. Cash shortages open an actual receivable.
    -- A deliberately shared commercial account needs an explicit accounting decision.
    DECLARE @PayrollAccounts TABLE (AccountId uniqueidentifier PRIMARY KEY);
    INSERT @PayrollAccounts
    SELECT DISTINCT a.AccountId
    FROM dbo.AccountingAccounts a JOIN dbo.AccountingAccountMappings m ON m.AccountId=a.AccountId AND m.TenantId=a.TenantId
    WHERE (a.FinancialFunction=N'Payable' AND m.Category=N'NetPayrollPayable')
       OR (a.FinancialFunction=N'Receivable' AND m.Category=N'EmployeeLoansReceivable');

    SELECT TOP(1) @Issue=CONCAT(N'El auxiliar de nómina ',a.Code,N' de la empresa ',a.TenantId,
        N' también controla cartera comercial. Se requiere revisar sus vínculos antes de migrar.')
    FROM @PayrollAccounts p JOIN dbo.AccountingAccounts a ON a.AccountId=p.AccountId
    WHERE EXISTS (SELECT 1 FROM @Resolved r WHERE r.AccountId=a.AccountId)
       OR EXISTS (SELECT 1 FROM dbo.AccountingEntryLines l JOIN dbo.Payables b
           ON b.OpeningEntryId=l.EntryId AND b.OpeningEntryLineNumber=l.LineNumber
           WHERE l.AccountId=a.AccountId)
       OR EXISTS (SELECT 1 FROM dbo.AccountingEntryLines l JOIN dbo.Receivables b
           ON b.OpeningEntryId=l.EntryId AND b.OpeningEntryLineNumber=l.LineNumber
           WHERE l.AccountId=a.AccountId)
    ORDER BY a.TenantId,a.Code;
    IF @Issue IS NOT NULL THROW 51411,@Issue,1;

    -- Record the function visible in existing draft captures once, before conversion.
    UPDATE line SET AccountFunctionAtSave=COALESCE(a.FinancialFunction,N'General')
    FROM accounting.VoucherDraftLines line
    JOIN accounting.VoucherDrafts draft ON draft.DocumentId=line.DocumentId AND draft.SentAt IS NULL
    JOIN dbo.AccountingAccounts a ON a.AccountId=line.AccountId AND a.TenantId=draft.TenantId
    WHERE line.AccountFunctionAtSave IS NULL
      AND (EXISTS (SELECT 1 FROM @Resolved r WHERE r.AccountId=a.AccountId)
        OR EXISTS (SELECT 1 FROM @PayrollAccounts p WHERE p.AccountId=a.AccountId));

    UPDATE a SET FinancialFunction=N'General'
    FROM dbo.AccountingAccounts a JOIN @PayrollAccounts p ON p.AccountId=a.AccountId;

    UPDATE dbo.AccountingConfigurationProfileAccounts SET FinancialFunction=N'General'
    WHERE Category IN(N'NetPayrollPayable',N'EmployeeLoansReceivable')
      AND FinancialFunction IN(N'Payable',N'Receivable');

    UPDATE a SET FinancialFunction=r.FinancialFunction,
        BalanceSide=CASE WHEN a.AccountType=N'Asset' THEN N'Debit' ELSE N'Credit' END,
        RequiresParty=CASE WHEN r.FinancialFunction IN(N'Payable',N'Receivable',N'SupplierAdvance',N'CustomerAdvance')
            THEN 1 ELSE a.RequiresParty END,
        BankAccountId=COALESCE(a.BankAccountId,r.BankAccountId),
        OpensSupplierPayable=0
    FROM dbo.AccountingAccounts a JOIN @Resolved r ON r.AccountId=a.AccountId AND r.TenantId=a.TenantId
    WHERE a.OpensSupplierPayable=1 OR a.FinancialFunction IS NULL OR a.FinancialFunction<>r.FinancialFunction
        OR (a.BankAccountId IS NULL AND r.BankAccountId IS NOT NULL);

    -- The application has no runtime callers for either implicit classifier.
    DROP PROCEDURE IF EXISTS accounting.BindPostingControl;
    DROP FUNCTION IF EXISTS accounting.InitialPostingControl;
END;
GO

-- RC113: Entidades de aportes, catálogo de egresos y notas crédito de compra.
IF NOT EXISTS (
    SELECT 1 FROM sys.extended_properties
    WHERE class=0 AND major_id=0 AND minor_id=0 AND name LIKE N'Auraly.ReleaseSql.%'
      AND CONVERT(nvarchar(128),value) IN (N'0.1.1-rc113/post')
)
BEGIN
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
END;
GO

-- RC118: Validación del esquema de revisiones de comprobante.
IF COL_LENGTH(N'dbo.AccountingSourceDocuments', N'VoucherRevisionRootId') IS NULL
    OR COL_LENGTH(N'dbo.AccountingSourceDocuments', N'VoucherRevisionNumber') IS NULL
    OR NOT EXISTS (
        SELECT 1
        FROM sys.indexes
        WHERE object_id = OBJECT_ID(N'dbo.AccountingSourceDocuments')
          AND name = N'UX_AccountingSourceDocuments_VoucherRevision'
          AND is_unique = 1
          AND is_disabled = 0
    )
    THROW 51000, N'El esquema publicado no contiene el control de revisiones de comprobantes.', 1;
GO

-- RC120: Validación del libro histórico de aportes.
DECLARE @ContributionLedger nvarchar(max)=OBJECT_DEFINITION(OBJECT_ID(N'payroll.ContributionLedger'));
IF @ContributionLedger IS NULL
    OR CHARINDEX(N'WHEN fact.ConceptIndex>=0',@ContributionLedger)=0
    OR CHARINDEX(N'WHEN fact.EmployeeIndex>=0',@ContributionLedger)=0
    THROW 51000,N'El libro de aportes debe admitir fuentes históricas con índices ausentes.',1;
GO
