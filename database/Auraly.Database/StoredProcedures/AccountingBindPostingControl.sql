-- Called only within the transaction that owns the assignment.
CREATE PROCEDURE accounting.BindPostingControl
    @TenantId uniqueidentifier,@AccountId uniqueidentifier,@Category nvarchar(128),
    @BankId uniqueidentifier=NULL,@Form uniqueidentifier=NULL
AS
BEGIN
    SET NOCOUNT ON;
    IF @@TRANCOUNT=0 THROW 51411,N'El vínculo requiere la transacción de configuración.',1;
    IF NOT EXISTS(SELECT 1 FROM dbo.AccountingAccounts WITH(UPDLOCK,HOLDLOCK)
        WHERE AccountId=@AccountId AND TenantId=@TenantId AND IsActive=1 AND AllowsPosting=1
          AND (FinancialFunction IS NULL OR FinancialFunction=N'General')) RETURN;
    UPDATE account SET FinancialFunction=control.FinancialFunction,
        BalanceSide=control.BalanceSide,BankAccountId=@BankId
    FROM dbo.AccountingAccounts account
    JOIN accounting.InitialPostingControl(@TenantId,@AccountId,@Category,@BankId,@Form) control
      ON account.AccountId=control.AccountId
    WHERE account.TenantId=@TenantId AND account.AccountId=@AccountId;
END;
GO
