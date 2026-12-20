CREATE FUNCTION accounting.PostingCategoryControlFunction(@Category nvarchar(128))
RETURNS TABLE
AS RETURN
(
    -- Allowed PUC functions for an automatic category. Payroll owns its obligations.
    SELECT COALESCE(meaning.FinancialFunction,N'General') FinancialFunction
    FROM (VALUES(0)) anchor(Value)
    LEFT JOIN (VALUES (N'AccountsReceivable',N'Receivable'),(N'EmployeeShortagesReceivable',N'Receivable'),
      (N'AccountsPayable',N'Payable'),
      (N'Cash',N'Cash'),(N'Bank',N'Bank'),
      (N'DebitCardClearing',N'CardClearing'),(N'CreditCardClearing',N'CardClearing'),
      (N'CardClearing',N'CardClearing'),
      (N'SupplierDebitCard',N'Bank'),(N'SupplierCreditCard',N'CreditCardLiability'),
      (N'SupplierCreditsReceivable',N'SupplierAdvance'),(N'CustomerCreditsPayable',N'CustomerAdvance'),
      -- A native inventory source remains capitalized even when its auxiliary
      -- also accepts manual unallocated costs. Eligibility for capitalization
      -- belongs to the original source/line, not this account flag alone.
      (N'Inventory',N'General'),(N'Inventory',N'UnallocatedPurchaseCost'))
      meaning(Category,FinancialFunction)
      ON meaning.Category=@Category
);
GO
