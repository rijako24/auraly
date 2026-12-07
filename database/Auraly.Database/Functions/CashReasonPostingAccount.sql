CREATE FUNCTION accounting.CashReasonPostingAccount(
    @TenantId uniqueidentifier,@BusinessId uniqueidentifier,@OccurredOn date,
    @Category nvarchar(64),@ExplicitAccountId uniqueidentifier)
RETURNS TABLE
AS RETURN
(
    SELECT account.AccountId,account.Code,account.Name
    FROM (VALUES(0)) input(Value)
    OUTER APPLY accounting.ConfiguredPostingAccountIdentity(
        @TenantId,@BusinessId,CASE WHEN @ExplicitAccountId IS NULL THEN @Category END,@OccurredOn) configured
    OUTER APPLY accounting.PostingAccountEligibility(@TenantId,@Category,configured.AccountId) eligible
    OUTER APPLY accounting.ConfiguredPostingAccountIdentity(
        @TenantId,@BusinessId,CASE WHEN @ExplicitAccountId IS NOT NULL THEN N'Cash' END,@OccurredOn) drawer
    JOIN dbo.AccountingAccounts account
      ON account.AccountId=COALESCE(@ExplicitAccountId,eligible.AccountId)
     AND account.TenantId=@TenantId AND account.IsActive=1 AND account.AllowsPosting=1
    WHERE account.RequiresParty=0
      AND (@ExplicitAccountId IS NULL OR (
        (account.FinancialFunction IS NULL OR account.FinancialFunction=N'General')
        AND (drawer.AccountId IS NULL OR account.AccountId<>drawer.AccountId)))
);
GO
