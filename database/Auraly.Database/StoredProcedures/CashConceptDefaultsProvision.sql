CREATE PROCEDURE dbo.CashConceptDefaultsProvision @TenantId uniqueidentifier,@Now datetimeoffset(7)
AS
BEGIN
    SET NOCOUNT ON;
    -- The old site catalog is migrated separately. Never overlay a tenant's own setup.
    IF EXISTS(SELECT 1 FROM reference.FinancialConcepts WITH(UPDLOCK,HOLDLOCK)
              WHERE TenantId=@TenantId AND (CashBusinessId IS NOT NULL OR UseForCashMovements=1)) RETURN;
    INSERT reference.FinancialConcepts(FinancialConceptId,TenantId,Code,Name,AccountId,SideOptionId,
        UseForReceipts,UseForSupplierPayments,UseForVouchers,UseForCashMovements,IsActive,SortOrder,CreatedAt,UpdatedAt)
    SELECT NEWID(),@TenantId,t.Code,t.Name,a.AccountId,side.OptionId,0,0,0,1,1,t.SortOrder,@Now,@Now
    FROM (VALUES
      (N'OTHER_INCOME',N'Otros ingresos de caja',N'Credit',N'OtherIncome',10),
      (N'OWNER_CONTRIBUTION',N'Aporte del propietario',N'Credit',N'OwnerContributions',20),
      (N'OPERATING_EXPENSE',N'Gasto operativo',N'Debit',N'OperatingExpense',10),
      (N'CASH_TO_BANK',N'Consignación a banco',N'Debit',N'Bank',20),
      (N'OTHER_OUTFLOW',N'Otra salida de caja',N'Debit',N'OtherExpense',30)
    ) t(Code,Name,SideCode,Category,SortOrder)
    JOIN reference.Options side ON side.CatalogCode=N'accounting-balance-side' AND side.Code=t.SideCode
    CROSS APPLY accounting.ConfiguredPostingAccountIdentity(@TenantId,NULL,t.Category,CONVERT(date,SWITCHOFFSET(@Now,'-05:00'))) m
    CROSS APPLY accounting.CashConceptAccount(@TenantId,m.AccountId,side.OptionId) a
    WHERE NOT EXISTS(SELECT 1 FROM reference.FinancialConcepts c WHERE c.TenantId=@TenantId AND c.Code=t.Code);
END;
GO
