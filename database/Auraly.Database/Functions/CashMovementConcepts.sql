-- A drawer has no third party. Its counterpart is a general auxiliary
-- or a deposit to a bank, never the drawer itself.
CREATE FUNCTION accounting.CashConceptAccount(
    @TenantId uniqueidentifier,@AccountId uniqueidentifier,@SideOptionId uniqueidentifier)
RETURNS TABLE AS RETURN
(
    SELECT a.AccountId,a.Code,a.Name,CASE WHEN side.Code=N'Credit' THEN N'In' ELSE N'Out' END Direction
    FROM dbo.AccountingAccounts a
    JOIN reference.Options side ON side.OptionId=@SideOptionId AND side.IsActive=1
      AND side.CatalogCode=N'accounting-balance-side' AND side.Code IN(N'Debit',N'Credit')
    WHERE a.AccountId=@AccountId AND a.TenantId=@TenantId
      AND a.IsActive=1 AND a.AllowsPosting=1 AND a.RequiresParty=0
      AND (a.FinancialFunction IS NULL OR a.FinancialFunction=N'General'
        OR (a.FinancialFunction=N'Bank' AND side.Code=N'Debit'))
);
GO

CREATE FUNCTION accounting.CashMovementConcepts(
    @TenantId uniqueidentifier,@BusinessId uniqueidentifier,@On date)
RETURNS TABLE AS RETURN
(
    SELECT c.FinancialConceptId,c.Code,c.Name,c.SortOrder,c.CashRequiresReference,
           a.Direction,a.AccountId,a.Code AccountCode,a.Name AccountName
    FROM reference.FinancialConcepts c
    JOIN dbo.Businesses b ON b.TenantId=c.TenantId AND b.BusinessId=@BusinessId AND b.IsActive=1
    CROSS APPLY accounting.CashConceptAccount(c.TenantId,c.AccountId,c.SideOptionId) a
    CROSS APPLY accounting.ConfiguredPostingAccountIdentity(c.TenantId,b.BusinessId,N'Cash',@On) drawer
    CROSS APPLY accounting.PostingAccountEligibility(c.TenantId,N'Cash',drawer.AccountId) cash
    WHERE c.TenantId=@TenantId AND c.UseForCashMovements=1 AND c.IsActive=1
      AND (c.CashBusinessId IS NULL OR c.CashBusinessId=@BusinessId)
      AND cash.AccountId<>c.AccountId
);
GO
