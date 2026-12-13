-- Technical meaning of native accounting purposes. This is not
-- a PUC-code convention or a second account mapping. Both readiness and manual
-- capture consume the same rule; a configured account cannot contradict it.
CREATE FUNCTION accounting.PostingCategoryControlFunction(@Category nvarchar(128))
RETURNS TABLE
AS RETURN
(
    -- Ordinary tax, stock, revenue and expense purposes do not execute a
    -- portfolio/treasury function. Explicit control functions belong only to
    -- their declared native purposes. NULL enumerates the controls for the
    -- existing manual capture caller; it does not classify an account.
    SELECT COALESCE(@Category,meaning.Category) Category,
      COALESCE(meaning.FinancialFunction,N'General') FinancialFunction,
      CONVERT(bit,COALESCE(meaning.PortfolioControl,0)) PortfolioControl
    FROM (VALUES(0)) anchor(Value)
    LEFT JOIN (VALUES (N'AccountsReceivable',N'Receivable',1),(N'AccountsPayable',N'Payable',1),
      (N'Cash',N'Cash',0),(N'Bank',N'Bank',0),
      (N'DebitCardClearing',N'CardClearing',0),(N'CreditCardClearing',N'CardClearing',0),
      (N'CardClearing',N'CardClearing',0),
      (N'SupplierDebitCard',N'Bank',0),(N'SupplierCreditCard',N'CreditCardLiability',0),
      (N'SupplierCreditsReceivable',N'SupplierAdvance',1),(N'CustomerCreditsPayable',N'CustomerAdvance',1),
      (N'NetPayrollPayable',N'Payable',0),(N'EmployeeLoansReceivable',N'Receivable',0),
      (N'EmployeeShortagesReceivable',N'Receivable',0),
      -- A native inventory source remains capitalized even when its auxiliary
      -- also accepts manual unallocated costs. Eligibility for capitalization
      -- belongs to the original source/line, not this account flag alone.
      (N'Inventory',N'General',0),(N'Inventory',N'UnallocatedPurchaseCost',0))
      meaning(Category,FinancialFunction,PortfolioControl)
      ON @Category IS NULL OR meaning.Category=@Category
);
GO
