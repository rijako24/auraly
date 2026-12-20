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
