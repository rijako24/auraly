-- The release owns the transaction and stops all writers before this phase.
IF COL_LENGTH(N'dbo.AccountingAccounts',N'ParentAccountId') IS NOT NULL
BEGIN
    EXEC sys.sp_executesql N'
        INSERT dbo.AuditLogs(TenantId,Action,EntityType,EntityId,OldValues)
        SELECT t.TenantId,N''AccountingAccount.PrefixCutover'',N''AccountingAccount'',N''0.1.1-rc88'',
           (SELECT a.AccountId,a.ParentAccountId,a.Code,a.AllowsPosting
            FROM dbo.AccountingAccounts a WHERE a.TenantId=t.TenantId
            ORDER BY a.Code FOR JSON PATH,INCLUDE_NULL_VALUES)
        FROM (SELECT DISTINCT TenantId FROM dbo.AccountingAccounts WITH(TABLOCKX,HOLDLOCK)) t;';
    DROP INDEX IF EXISTS IX_AccountingAccounts_Parent ON dbo.AccountingAccounts;
    ALTER TABLE dbo.AccountingAccounts DROP CONSTRAINT IF EXISTS FK_AccountingAccounts_Parent;
    ALTER TABLE dbo.AccountingAccounts DROP CONSTRAINT IF EXISTS CK_AccountingAccounts_Parent;
    ALTER TABLE dbo.AccountingAccounts DROP CONSTRAINT IF EXISTS CK_AccountingAccounts_Configuration;
    ALTER TABLE dbo.AccountingAccounts DROP COLUMN ParentAccountId;
    ALTER TABLE dbo.AccountingAccounts WITH CHECK ADD CONSTRAINT CK_AccountingAccounts_Configuration CHECK (
      (FinancialFunction IS NULL AND BalanceSide IS NULL AND BankAccountId IS NULL AND PaymentMethodOptionId IS NULL)
      OR (FinancialFunction IS NOT NULL AND BalanceSide IS NOT NULL));
END;
GO
