-- Shared first-use protection for a change of purpose or promotion to a parent.
-- A form being reactivated may refer to its own previously unused auxiliary.
CREATE FUNCTION accounting.UnusedPostingAccount(@TenantId uniqueidentifier,@AccountId uniqueidentifier,@Form uniqueidentifier)
RETURNS TABLE
AS RETURN
(
    SELECT a.AccountId
    FROM dbo.AccountingAccounts a
    WHERE a.TenantId=@TenantId AND a.AccountId=@AccountId AND a.IsActive=1 AND a.AllowsPosting=1
      AND a.ConfigurationLockedAt IS NULL AND a.BankAccountId IS NULL AND a.PaymentMethodOptionId IS NULL
      AND (a.FinancialFunction IS NULL OR a.FinancialFunction=N'General')
      AND NOT EXISTS(SELECT 1 FROM [dbo].[AccountingAccounts] WHERE [ParentAccountId]=@AccountId)
      AND NOT EXISTS(SELECT 1 FROM [dbo].[BusinessReasons] WHERE [CounterpartAccountId]=@AccountId)
      AND NOT EXISTS(SELECT 1 FROM [dbo].[AccountingOpeningBalanceLines] WHERE [AccountId]=@AccountId)
      AND NOT EXISTS(SELECT 1 FROM [dbo].[AccountingAccountMappings] WHERE [AccountId]=@AccountId)
      AND NOT EXISTS(SELECT 1 FROM [dbo].[AccountingEntryLines] WHERE [AccountId]=@AccountId)
      AND NOT EXISTS(SELECT 1 FROM [accounting].[VoucherDrafts] WHERE [CounterpartAccountId]=@AccountId)
      AND NOT EXISTS(SELECT 1 FROM [accounting].[VoucherDraftLines] WHERE [AccountId]=@AccountId)
      AND NOT EXISTS(SELECT 1 FROM [accounting].[BankAccounts] WHERE [AccountingAccountId]=@AccountId)
      AND NOT EXISTS(SELECT 1 FROM [accounting].[BankAccounts] WHERE [HistoricalAccountingAccountId]=@AccountId)
      AND NOT EXISTS(SELECT 1 FROM [compliance].[ComplianceConceptMappings] WHERE [AccountId]=@AccountId)
      AND NOT EXISTS(SELECT 1 FROM [dbo].[DocumentWithholdingLines] WHERE [AccountId]=@AccountId)
      AND NOT EXISTS(SELECT 1 FROM [dbo].[ExpenseConcepts] WHERE [ExpenseAccountId]=@AccountId)
      AND NOT EXISTS(SELECT 1 FROM reference.FinancialConcepts WHERE AccountId=@AccountId)
      AND NOT EXISTS(SELECT 1 FROM [sales].[InvoiceChargeVersions] WHERE [ExpenseAccountId]=@AccountId)
      AND NOT EXISTS(SELECT 1 FROM [dbo].[SupplierPaymentTenders] WHERE [AccountId]=@AccountId)
      AND NOT EXISTS(SELECT 1 FROM [reference].[PaymentMethods] WHERE [AccountId]=@AccountId AND (@Form IS NULL OR PaymentMethodId<>@Form))
      AND NOT EXISTS(SELECT 1 FROM [payroll].[PaymentBatches] WHERE [AccountId]=@AccountId)
      AND NOT EXISTS(SELECT 1 FROM payroll.ProfileAccountMappings WHERE DebitAccountId=@AccountId)
      AND NOT EXISTS(SELECT 1 FROM payroll.ProfileAccountMappings WHERE CreditAccountId=@AccountId)
      AND NOT EXISTS(SELECT 1 FROM [dbo].[CustomerPaymentTenders] WHERE [AccountId]=@AccountId)
      AND NOT EXISTS(SELECT 1 FROM [dbo].[SalesDocuments] WHERE [CreditAccountId]=@AccountId)
      AND NOT EXISTS(SELECT 1 FROM [dbo].[SalesPayments] WHERE [AccountId]=@AccountId)
      AND NOT EXISTS(SELECT 1 FROM [dbo].[SalesReturnCharges] WHERE [ExpenseAccountId]=@AccountId)
      AND NOT EXISTS(SELECT 1 FROM [dbo].[WithholdingRules] WHERE [DefaultAccountId]=@AccountId)
);
GO
