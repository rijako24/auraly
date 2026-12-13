-- A category is assigned by the operation, never inferred from a PUC code or name.
CREATE FUNCTION accounting.InitialPostingControl(
    @TenantId uniqueidentifier,@AccountId uniqueidentifier,@Category nvarchar(128),
    @BankId uniqueidentifier,@Form uniqueidentifier)
RETURNS TABLE
AS RETURN
(
    SELECT a.AccountId,c.FinancialFunction,
      CASE WHEN a.AccountType=N'Asset' THEN N'Debit' ELSE N'Credit' END BalanceSide
    FROM dbo.AccountingAccounts a
    JOIN accounting.UnusedPostingAccount(@TenantId,@AccountId,@Form) unused ON unused.AccountId=a.AccountId
    CROSS JOIN accounting.PostingCategoryControlFunction(@Category) c
    JOIN reference.Options purpose ON purpose.CatalogCode=N'accounting-financial-function'
      AND purpose.Code=c.FinancialFunction AND purpose.IsActive=1
    WHERE a.TenantId=@TenantId AND a.AccountId=@AccountId AND @Category IS NOT NULL
      AND ((a.AccountType=N'Asset' AND (a.BalanceSide IS NULL OR a.BalanceSide=N'Debit')
            AND c.FinancialFunction IN(N'Receivable',N'SupplierAdvance',N'Cash',N'Bank',N'CardClearing'))
        OR (a.AccountType=N'Liability' AND (a.BalanceSide IS NULL OR a.BalanceSide=N'Credit')
            AND c.FinancialFunction IN(N'Payable',N'CustomerAdvance')))
      AND (c.FinancialFunction NOT IN(N'Receivable',N'SupplierAdvance',N'Payable',N'CustomerAdvance') OR a.RequiresParty=1)
      AND ((c.FinancialFunction=N'Bank' AND a.RequiresParty=0 AND EXISTS(
             SELECT 1 FROM accounting.BankAccounts bank
             WHERE bank.TenantId=@TenantId AND bank.BankAccountId=@BankId AND bank.IsActive=1))
        OR (c.FinancialFunction<>N'Bank' AND @BankId IS NULL))
);
GO
