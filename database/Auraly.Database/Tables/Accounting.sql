CREATE TABLE [dbo].[AccountingConfigurationProfiles]
(
    [ProfileCode] NVARCHAR(32) NOT NULL,
    [Name] NVARCHAR(120) NOT NULL,
    [IsDefault] BIT NOT NULL CONSTRAINT [DF_AccountingConfigurationProfiles_IsDefault] DEFAULT (0),
    [IsActive] BIT NOT NULL CONSTRAINT [DF_AccountingConfigurationProfiles_IsActive] DEFAULT (1),
    CONSTRAINT [PK_AccountingConfigurationProfiles] PRIMARY KEY CLUSTERED ([ProfileCode])
);
GO
CREATE UNIQUE INDEX [UX_AccountingConfigurationProfiles_Default]
    ON [dbo].[AccountingConfigurationProfiles]([IsDefault]) WHERE [IsDefault]=1 AND [IsActive]=1;
GO

CREATE TABLE [dbo].[AccountingTenantSettings]
(
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [Status] NVARCHAR(16) NOT NULL,
    [FunctionalCurrencyCode] CHAR(3) NOT NULL CONSTRAINT [DF_AccountingTenantSettings_Currency] DEFAULT N'COP',
    [EffectiveFrom] DATE NULL,
    [OpeningBalanceMode] NVARCHAR(24) NULL,
    [ActivationRequestedAt] DATETIMEOFFSET(7) NULL,
    [ActivationRequestedByUserId] UNIQUEIDENTIFIER NULL,
    [ActivatedAt] DATETIMEOFFSET(7) NULL,
    [ActivatedByUserId] UNIQUEIDENTIFIER NULL,
    [UpdatedAt] DATETIMEOFFSET(7) NOT NULL,
    [RowVersion] ROWVERSION NOT NULL,
    CONSTRAINT [PK_AccountingTenantSettings] PRIMARY KEY CLUSTERED ([TenantId]),
    CONSTRAINT [FK_AccountingTenantSettings_Tenant] FOREIGN KEY ([TenantId]) REFERENCES [dbo].[Tenants]([TenantId]),
    CONSTRAINT [FK_AccountingTenantSettings_ActivatedBy] FOREIGN KEY ([ActivatedByUserId]) REFERENCES [dbo].[AppUsers]([UserId]),
    CONSTRAINT [FK_AccountingTenantSettings_ActivationRequestedBy] FOREIGN KEY ([ActivationRequestedByUserId]) REFERENCES [dbo].[AppUsers]([UserId]),
    CONSTRAINT [CK_AccountingTenantSettings_Status] CHECK ([Status] IN (N'Disabled',N'Configuring',N'Ready')),
    CONSTRAINT [CK_AccountingTenantSettings_Opening] CHECK ([OpeningBalanceMode] IS NULL OR [OpeningBalanceMode] IN (N'ZeroDeclared',N'ImportedAndApproved')),
    CONSTRAINT [CK_AccountingTenantSettings_Ready] CHECK
      (([Status]<>N'Ready' AND [EffectiveFrom] IS NULL AND [ActivatedAt] IS NULL AND [ActivatedByUserId] IS NULL)
       OR
       ([Status]=N'Configuring' AND [OpeningBalanceMode]=N'ImportedAndApproved'
        AND [EffectiveFrom] IS NOT NULL AND [ActivationRequestedAt] IS NOT NULL
        AND [ActivationRequestedByUserId] IS NOT NULL
        AND [ActivatedAt] IS NULL AND [ActivatedByUserId] IS NULL)
       OR
       ([Status]=N'Ready' AND [EffectiveFrom] IS NOT NULL AND [OpeningBalanceMode] IS NOT NULL
        AND [ActivatedAt] IS NOT NULL AND [ActivatedByUserId] IS NOT NULL))
);
GO

CREATE TABLE [dbo].[AccountingConfigurationProfileAccounts]
(
    [ProfileCode] NVARCHAR(32) NOT NULL,
    [Category] NVARCHAR(64) NOT NULL,
    [DisplayName] NVARCHAR(160) NOT NULL,
    [AccountCode] NVARCHAR(32) NULL,
    [AccountName] NVARCHAR(200) NULL,
    [AccountType] NVARCHAR(24) NOT NULL,
    [AllowsPosting] BIT NOT NULL CONSTRAINT [DF_AccountingConfigurationProfileAccounts_AllowsPosting] DEFAULT (1),
    [RequiresParty] BIT NOT NULL CONSTRAINT [DF_AccountingConfigurationProfileAccounts_RequiresParty] DEFAULT (0),
    [IsRequired] BIT NOT NULL CONSTRAINT [DF_AccountingConfigurationProfileAccounts_IsRequired] DEFAULT (1),
    [DisplayOrder] INT NOT NULL,
    [FinancialFunction] NVARCHAR(64) NULL,
    [BalanceSide] NVARCHAR(6) NULL,
    CONSTRAINT [PK_AccountingConfigurationProfileAccounts] PRIMARY KEY CLUSTERED ([ProfileCode],[Category]),
    CONSTRAINT [FK_AccountingConfigurationProfileAccounts_Profile] FOREIGN KEY ([ProfileCode]) REFERENCES [dbo].[AccountingConfigurationProfiles]([ProfileCode]),
    CONSTRAINT [CK_AccountingConfigurationProfileAccounts_Type] CHECK ([AccountType] IN (N'Asset',N'Liability',N'Equity',N'Revenue',N'Expense',N'Cost',N'ContraRevenue',N'OrderDebit',N'OrderCredit')),
    CONSTRAINT [CK_AccountingConfigurationProfileAccounts_Order] CHECK ([DisplayOrder]>0),
    CONSTRAINT [CK_AccountingConfigurationProfileAccounts_Semantics] CHECK (
      ([FinancialFunction] IS NULL AND [BalanceSide] IS NULL)
      OR ([FinancialFunction] IS NOT NULL AND [BalanceSide] IS NOT NULL AND [BalanceSide] IN(N'Debit',N'Credit'))),
    CONSTRAINT [CK_AccountingConfigurationProfileAccounts_DefaultAccount] CHECK (
      ([AccountCode] IS NULL AND [AccountName] IS NULL)
      OR ([AccountCode] IS NOT NULL AND [AccountName] IS NOT NULL))
);
GO

CREATE TABLE [dbo].[AccountingConfigurationProfilePaymentMethods]
(
    [ProfileCode] NVARCHAR(32) NOT NULL,
    [PaymentTypeId] UNIQUEIDENTIFIER NOT NULL,
    [AccountCategory] NVARCHAR(64) NOT NULL,
    [UseForSales] BIT NOT NULL,
    [UseForReceipts] BIT NOT NULL,
    [UseForSupplierPayments] BIT NOT NULL,
    [UseForPayroll] BIT NOT NULL,
    [UseForVouchers] BIT NOT NULL,
    [SortOrder] INT NOT NULL,
    CONSTRAINT [PK_AccountingConfigurationProfilePaymentMethods] PRIMARY KEY ([ProfileCode],[PaymentTypeId]),
    CONSTRAINT [FK_AccountingConfigurationProfilePaymentMethods_Type] FOREIGN KEY ([PaymentTypeId]) REFERENCES reference.Options(OptionId),
    CONSTRAINT [FK_AccountingConfigurationProfilePaymentMethods_Account] FOREIGN KEY ([ProfileCode],[AccountCategory])
      REFERENCES dbo.AccountingConfigurationProfileAccounts(ProfileCode,Category),
    CONSTRAINT [CK_AccountingConfigurationProfilePaymentMethods_Order] CHECK ([SortOrder]>=0)
);
GO

CREATE TABLE [dbo].[AccountingSourceCategoryMappings]
(
    [ProfileCode] NVARCHAR(32) NOT NULL,
    [SourceType] NVARCHAR(40) NOT NULL,
    [SourceCode] NVARCHAR(64) NOT NULL,
    [Category] NVARCHAR(64) NOT NULL,
    CONSTRAINT [PK_AccountingSourceCategoryMappings] PRIMARY KEY CLUSTERED ([ProfileCode],[SourceType],[SourceCode]),
    CONSTRAINT [FK_AccountingSourceCategoryMappings_Profile] FOREIGN KEY ([ProfileCode]) REFERENCES [dbo].[AccountingConfigurationProfiles]([ProfileCode]),
    CONSTRAINT [FK_AccountingSourceCategoryMappings_Category] FOREIGN KEY ([ProfileCode],[Category]) REFERENCES [dbo].[AccountingConfigurationProfileAccounts]([ProfileCode],[Category])
);
GO

CREATE TABLE [dbo].[AccountingConfigurationProfileExpenseConcepts]
(
    [ProfileCode] NVARCHAR(32) NOT NULL,
    [Code] NVARCHAR(32) NOT NULL,
    [Name] NVARCHAR(120) NOT NULL,
    [ExpenseAccountCategory] NVARCHAR(64) NOT NULL,
    [DisplayOrder] INT NOT NULL,
    [IsActive] BIT NOT NULL CONSTRAINT [DF_AccountingConfigurationProfileExpenseConcepts_IsActive] DEFAULT (1),
    CONSTRAINT [PK_AccountingConfigurationProfileExpenseConcepts] PRIMARY KEY CLUSTERED ([ProfileCode],[Code]),
    CONSTRAINT [FK_AccountingConfigurationProfileExpenseConcepts_Profile] FOREIGN KEY ([ProfileCode]) REFERENCES [dbo].[AccountingConfigurationProfiles]([ProfileCode]),
    CONSTRAINT [FK_AccountingConfigurationProfileExpenseConcepts_Account] FOREIGN KEY ([ProfileCode],[ExpenseAccountCategory]) REFERENCES [dbo].[AccountingConfigurationProfileAccounts]([ProfileCode],[Category]),
    CONSTRAINT [CK_AccountingConfigurationProfileExpenseConcepts_Order] CHECK ([DisplayOrder]>0)
);
GO

CREATE TABLE [dbo].[ReasonTemplates]
(
    [ProfileCode] NVARCHAR(32) NOT NULL,
    [ReasonType] NVARCHAR(64) NOT NULL,
    [Code] NVARCHAR(40) NOT NULL,
    [Name] NVARCHAR(160) NOT NULL,
    [Direction] NVARCHAR(8) NULL,
    [CounterpartAccountingCategory] NVARCHAR(64) NULL,
    [RequiresReference] BIT NOT NULL CONSTRAINT [DF_ReasonTemplates_RequiresReference] DEFAULT (0),
    [DisplayOrder] INT NOT NULL,
    [IsActive] BIT NOT NULL CONSTRAINT [DF_ReasonTemplates_IsActive] DEFAULT (1),
    CONSTRAINT [PK_ReasonTemplates] PRIMARY KEY CLUSTERED ([ProfileCode],[ReasonType],[Code]),
    CONSTRAINT [FK_ReasonTemplates_Profile] FOREIGN KEY ([ProfileCode]) REFERENCES [dbo].[AccountingConfigurationProfiles]([ProfileCode]),
    CONSTRAINT [CK_ReasonTemplates_Direction] CHECK ([Direction] IS NULL OR [Direction] IN (N'In',N'Out')),
    CONSTRAINT [CK_ReasonTemplates_Order] CHECK ([DisplayOrder]>0)
);
GO

CREATE TABLE [dbo].[AccountingAccounts]
(
    [AccountId] UNIQUEIDENTIFIER NOT NULL,
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [Code] NVARCHAR(32) NOT NULL,
    [Name] NVARCHAR(200) NOT NULL,
    [AccountType] NVARCHAR(24) NOT NULL,
    [AllowsPosting] BIT NOT NULL,
    [RequiresParty] BIT NOT NULL,
    [IsActive] BIT NOT NULL CONSTRAINT [DF_AccountingAccounts_IsActive] DEFAULT (1),
    [CreatedAt] DATETIMEOFFSET(7) NOT NULL,
    [RowVersion] ROWVERSION NOT NULL,
    [ParentAccountId] UNIQUEIDENTIFIER NULL,
    [FinancialFunction] NVARCHAR(64) NULL,
    [FunctionCatalog] NVARCHAR(64) NOT NULL CONSTRAINT [DF_AccountingAccounts_FunctionCatalog] DEFAULT N'accounting-financial-function',
    [BalanceSide] NVARCHAR(6) NULL,
    -- Original association retained only as historical evidence for reviewed rollback.
    -- Current PUC availability belongs to the tenant, independently of this value.
    [LegacyBusinessId] UNIQUEIDENTIFIER NULL,
    [BankAccountId] UNIQUEIDENTIFIER NULL,
    [PaymentMethodOptionId] UNIQUEIDENTIFIER NULL REFERENCES [reference].[Options]([OptionId]),
    [ConfigurationLockedAt] DATETIMEOFFSET(7) NULL,
    CONSTRAINT [FK_AccountingAccounts_Parent] FOREIGN KEY ([TenantId],[ParentAccountId]) REFERENCES [dbo].[AccountingAccounts]([TenantId],[AccountId]),
    CONSTRAINT [FK_AccountingAccounts_LegacyBusiness] FOREIGN KEY ([LegacyBusinessId],[TenantId]) REFERENCES [dbo].[Businesses]([BusinessId],[TenantId]),
    CONSTRAINT [FK_AccountingAccounts_Bank] FOREIGN KEY ([TenantId],[BankAccountId]) REFERENCES [accounting].[BankAccounts]([TenantId],[BankAccountId]),
    CONSTRAINT [CK_AccountingAccounts_BalanceSide] CHECK ([BalanceSide] IN(N'Debit',N'Credit')),
    CONSTRAINT [FK_AccountingAccounts_Function] FOREIGN KEY ([FunctionCatalog],[FinancialFunction]) REFERENCES [reference].[Options]([CatalogCode],[Code]),
    CONSTRAINT [CK_AccountingAccounts_FunctionCatalog] CHECK ([FunctionCatalog]=N'accounting-financial-function'),
    CONSTRAINT [CK_AccountingAccounts_Configuration] CHECK (
      ([FinancialFunction] IS NULL AND [BalanceSide] IS NULL AND [ParentAccountId] IS NULL
        AND [BankAccountId] IS NULL AND [PaymentMethodOptionId] IS NULL)
      OR ([FinancialFunction] IS NOT NULL AND [BalanceSide] IS NOT NULL)),
    CONSTRAINT [CK_AccountingAccounts_ControlParty] CHECK (
      [FinancialFunction] NOT IN(N'Receivable',N'Payable',N'SupplierAdvance',N'CustomerAdvance') OR [RequiresParty]=1),
    CONSTRAINT [CK_AccountingAccounts_UnallocatedPurchaseCost] CHECK (
      [FinancialFunction]<>N'UnallocatedPurchaseCost' OR
      ([AccountType]=N'Asset' AND [BalanceSide]=N'Debit' AND [AllowsPosting]=1
        AND [BankAccountId] IS NULL AND [PaymentMethodOptionId] IS NULL)),
    CONSTRAINT [CK_AccountingAccounts_Parent] CHECK ([ParentAccountId]<>[AccountId]),
    CONSTRAINT [PK_AccountingAccounts] PRIMARY KEY CLUSTERED ([AccountId]),
    CONSTRAINT [UQ_AccountingAccounts_Tenant_Account] UNIQUE ([TenantId],[AccountId]),
    CONSTRAINT [UQ_AccountingAccounts_Tenant_Code] UNIQUE ([TenantId],[Code]),
    CONSTRAINT [FK_AccountingAccounts_Tenants] FOREIGN KEY ([TenantId]) REFERENCES [dbo].[Tenants]([TenantId]),
    CONSTRAINT [CK_AccountingAccounts_Type] CHECK ([AccountType] IN (N'Asset',N'Liability',N'Equity',N'Revenue',N'Expense',N'Cost',N'ContraRevenue',N'OrderDebit',N'OrderCredit'))
);
GO

CREATE INDEX [IX_AccountingAccounts_Parent] ON [dbo].[AccountingAccounts]([TenantId],[ParentAccountId]) WHERE [ParentAccountId] IS NOT NULL;
GO
-- Preserve the historical FK access path and its deployed identity through
-- the column rename. New shared accounts have no historical association.
CREATE INDEX [IX_AccountingAccounts_Business] ON [dbo].[AccountingAccounts]([TenantId],[LegacyBusinessId]) WHERE [LegacyBusinessId] IS NOT NULL;
GO
CREATE INDEX [IX_AccountingAccounts_BankDimensions] ON [dbo].[AccountingAccounts]([TenantId],[BankAccountId],[PaymentMethodOptionId]) INCLUDE([Code],[FinancialFunction],[IsActive]);
GO
CREATE INDEX [IX_AccountingAccounts_PaymentMethod] ON [dbo].[AccountingAccounts]([TenantId],[PaymentMethodOptionId]) WHERE [PaymentMethodOptionId] IS NOT NULL;
GO

CREATE TABLE [dbo].[AccountingCostCenters]
(
    [CostCenterId] UNIQUEIDENTIFIER NOT NULL,
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [LegacyBusinessId] UNIQUEIDENTIFIER NULL,
    [Code] NVARCHAR(32) NOT NULL,
    [Name] NVARCHAR(160) NOT NULL,
    [ParentCostCenterId] UNIQUEIDENTIFIER NULL,
    [IsDefault] BIT NOT NULL CONSTRAINT [DF_AccountingCostCenters_IsDefault] DEFAULT (0),
    [IsActive] BIT NOT NULL CONSTRAINT [DF_AccountingCostCenters_IsActive] DEFAULT (1),
    [CreatedAt] DATETIMEOFFSET(7) NOT NULL,
    [RowVersion] ROWVERSION NOT NULL,
    CONSTRAINT [PK_AccountingCostCenters] PRIMARY KEY CLUSTERED ([CostCenterId]),
    CONSTRAINT [UQ_AccountingCostCenters_Tenant_Center] UNIQUE ([TenantId],[CostCenterId]),
    CONSTRAINT [UQ_AccountingCostCenters_Tenant_Code] UNIQUE ([TenantId],[Code]),
    CONSTRAINT [FK_AccountingCostCenters_Tenant] FOREIGN KEY ([TenantId]) REFERENCES [dbo].[Tenants]([TenantId]),
    CONSTRAINT [FK_AccountingCostCenters_LegacyBusiness] FOREIGN KEY ([LegacyBusinessId],[TenantId]) REFERENCES [dbo].[Businesses]([BusinessId],[TenantId]),
    CONSTRAINT [FK_AccountingCostCenters_Parent] FOREIGN KEY ([TenantId],[ParentCostCenterId]) REFERENCES [dbo].[AccountingCostCenters]([TenantId],[CostCenterId])
);
GO
CREATE UNIQUE INDEX [UX_AccountingCostCenters_Tenant_Default]
    ON [dbo].[AccountingCostCenters]([TenantId]) WHERE [IsDefault]=1 AND [IsActive]=1;
GO

CREATE TABLE [dbo].[AccountingCostCenterAssignments]
(
    [AssignmentId] UNIQUEIDENTIFIER NOT NULL,
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [BusinessId] UNIQUEIDENTIFIER NOT NULL,
    [CostCenterId] UNIQUEIDENTIFIER NOT NULL,
    [OperationKind] NVARCHAR(32) NOT NULL,
    [LegacyWarehouseId] UNIQUEIDENTIFIER NULL,
    [IsActive] BIT NOT NULL CONSTRAINT [DF_AccountingCostCenterAssignments_IsActive] DEFAULT (1),
    [CreatedAt] DATETIMEOFFSET(7) NOT NULL,
    [UpdatedAt] DATETIMEOFFSET(7) NOT NULL,
    [RowVersion] ROWVERSION NOT NULL,
    CONSTRAINT [PK_AccountingCostCenterAssignments] PRIMARY KEY ([AssignmentId]),
    CONSTRAINT [UQ_AccountingCostCenterAssignments_Rule] UNIQUE ([BusinessId],[OperationKind]),
    CONSTRAINT [FK_AccountingCostCenterAssignments_Tenant] FOREIGN KEY ([TenantId]) REFERENCES [dbo].[Tenants]([TenantId]),
    CONSTRAINT [FK_AccountingCostCenterAssignments_Business] FOREIGN KEY ([BusinessId],[TenantId]) REFERENCES [dbo].[Businesses]([BusinessId],[TenantId]),
    CONSTRAINT [FK_AccountingCostCenterAssignments_Center] FOREIGN KEY ([TenantId],[CostCenterId]) REFERENCES [dbo].[AccountingCostCenters]([TenantId],[CostCenterId]),
    CONSTRAINT [FK_AccountingCostCenterAssignments_LegacyWarehouse] FOREIGN KEY ([BusinessId],[LegacyWarehouseId]) REFERENCES [dbo].[Warehouses]([BusinessId],[WarehouseId]),
    CONSTRAINT [CK_AccountingCostCenterAssignments_NoWarehouse] CHECK ([LegacyWarehouseId] IS NULL),
    CONSTRAINT [CK_AccountingCostCenterAssignments_Kind] CHECK ([OperationKind] IN (N'All',N'Sales',N'Purchasing',N'Expenses',N'Inventory'))
);
GO

CREATE TABLE [dbo].[BusinessReasons]
(
    [ReasonId] UNIQUEIDENTIFIER NOT NULL,
    [BusinessId] UNIQUEIDENTIFIER NOT NULL,
    [ReasonType] NVARCHAR(64) NOT NULL,
    [Code] NVARCHAR(40) NOT NULL,
    [Name] NVARCHAR(160) NOT NULL,
    [Direction] NVARCHAR(8) NULL,
    [CounterpartAccountingCategory] NVARCHAR(64) NULL,
    [CounterpartAccountId] UNIQUEIDENTIFIER NULL,
    [DefaultCostCenterId] UNIQUEIDENTIFIER NULL,
    [RequiresReference] BIT NOT NULL CONSTRAINT [DF_BusinessReasons_RequiresReference] DEFAULT (0),
    [IsSystem] BIT NOT NULL CONSTRAINT [DF_BusinessReasons_IsSystem] DEFAULT (0),
    [IsActive] BIT NOT NULL CONSTRAINT [DF_BusinessReasons_IsActive] DEFAULT (1),
    [DisplayOrder] INT NOT NULL CONSTRAINT [DF_BusinessReasons_DisplayOrder] DEFAULT (0),
    [CreatedAt] DATETIMEOFFSET(7) NOT NULL,
    [UpdatedAt] DATETIMEOFFSET(7) NOT NULL,
    [RowVersion] ROWVERSION NOT NULL,
    CONSTRAINT [PK_BusinessReasons] PRIMARY KEY CLUSTERED ([ReasonId]),
    CONSTRAINT [UQ_BusinessReasons_Business_Reason] UNIQUE ([BusinessId],[ReasonId]),
    CONSTRAINT [UQ_BusinessReasons_Business_Type_Code] UNIQUE ([BusinessId],[ReasonType],[Code]),
    CONSTRAINT [FK_BusinessReasons_Businesses] FOREIGN KEY ([BusinessId]) REFERENCES [dbo].[Businesses]([BusinessId]),
    CONSTRAINT [FK_BusinessReasons_CostCenters] FOREIGN KEY ([DefaultCostCenterId]) REFERENCES [dbo].[AccountingCostCenters]([CostCenterId]),
    CONSTRAINT [FK_BusinessReasons_CounterpartAccount] FOREIGN KEY ([CounterpartAccountId]) REFERENCES [dbo].[AccountingAccounts]([AccountId]),
    CONSTRAINT [CK_BusinessReasons_CashCounterpartAccount] CHECK ([CounterpartAccountId] IS NULL OR [ReasonType] IN(N'CashIn',N'CashOut')),
    CONSTRAINT [CK_BusinessReasons_Direction] CHECK ([Direction] IS NULL OR [Direction] IN (N'In',N'Out')),
    CONSTRAINT [CK_BusinessReasons_Order] CHECK ([DisplayOrder] BETWEEN 0 AND 9999)
);
GO
CREATE INDEX [IX_BusinessReasons_Business_Type_Active]
    ON [dbo].[BusinessReasons]([BusinessId],[ReasonType],[IsActive],[DisplayOrder])
    INCLUDE([Code],[Name],[Direction],[CounterpartAccountingCategory],[DefaultCostCenterId],[RequiresReference]);
GO

CREATE TABLE [dbo].[AccountingPeriods]
(
    [PeriodId] UNIQUEIDENTIFIER NOT NULL,
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [Name] NVARCHAR(80) NOT NULL,
    [StartsOn] DATE NOT NULL,
    [EndsOn] DATE NOT NULL,
    [Status] NVARCHAR(16) NOT NULL,
    [CreatedAt] DATETIMEOFFSET(7) NOT NULL,
    [ClosedAt] DATETIMEOFFSET(7) NULL,
    [ClosedByUserId] UNIQUEIDENTIFIER NULL,
    [RowVersion] ROWVERSION NOT NULL,
    CONSTRAINT [PK_AccountingPeriods] PRIMARY KEY CLUSTERED ([PeriodId]),
    CONSTRAINT [UQ_AccountingPeriods_Tenant_Period] UNIQUE ([TenantId],[PeriodId]),
    CONSTRAINT [UQ_AccountingPeriods_Tenant_Range] UNIQUE ([TenantId],[StartsOn],[EndsOn]),
    CONSTRAINT [FK_AccountingPeriods_Tenants] FOREIGN KEY ([TenantId]) REFERENCES [dbo].[Tenants]([TenantId]),
    CONSTRAINT [FK_AccountingPeriods_ClosedBy] FOREIGN KEY ([ClosedByUserId]) REFERENCES [dbo].[AppUsers]([UserId]),
    CONSTRAINT [CK_AccountingPeriods_Range] CHECK ([EndsOn]>=[StartsOn]),
    CONSTRAINT [CK_AccountingPeriods_Status] CHECK ([Status] IN (N'Open',N'Closed'))
);
GO
CREATE INDEX [IX_AccountingPeriods_Tenant_Status_Dates]
    ON [dbo].[AccountingPeriods]([TenantId],[Status],[StartsOn],[EndsOn]);
GO

CREATE TABLE [dbo].[AccountingOpeningBalanceBatches]
(
    [BatchId] UNIQUEIDENTIFIER NOT NULL,
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [BusinessId] UNIQUEIDENTIFIER NOT NULL,
    [EffectiveOn] DATE NOT NULL,
    [CurrencyCode] CHAR(3) NOT NULL,
    [Description] NVARCHAR(300) NOT NULL,
    [Status] NVARCHAR(16) NOT NULL,
    [CreatedByUserId] UNIQUEIDENTIFIER NOT NULL,
    [CreatedAt] DATETIMEOFFSET(7) NOT NULL,
    [UpdatedByUserId] UNIQUEIDENTIFIER NOT NULL,
    [UpdatedAt] DATETIMEOFFSET(7) NOT NULL,
    [ApprovedByUserId] UNIQUEIDENTIFIER NULL,
    [ApprovedAt] DATETIMEOFFSET(7) NULL,
    [PostedAt] DATETIMEOFFSET(7) NULL,
    [RowVersion] ROWVERSION NOT NULL,
    CONSTRAINT [PK_AccountingOpeningBalanceBatches] PRIMARY KEY CLUSTERED ([BatchId]),
    CONSTRAINT [UQ_AccountingOpeningBalanceBatches_Business_Date] UNIQUE ([BusinessId],[EffectiveOn]),
    CONSTRAINT [FK_AccountingOpeningBalanceBatches_Tenant] FOREIGN KEY ([TenantId]) REFERENCES [dbo].[Tenants]([TenantId]),
    CONSTRAINT [FK_AccountingOpeningBalanceBatches_Business] FOREIGN KEY ([BusinessId]) REFERENCES [dbo].[Businesses]([BusinessId]),
    CONSTRAINT [FK_AccountingOpeningBalanceBatches_CreatedBy] FOREIGN KEY ([CreatedByUserId]) REFERENCES [dbo].[AppUsers]([UserId]),
    CONSTRAINT [FK_AccountingOpeningBalanceBatches_UpdatedBy] FOREIGN KEY ([UpdatedByUserId]) REFERENCES [dbo].[AppUsers]([UserId]),
    CONSTRAINT [FK_AccountingOpeningBalanceBatches_ApprovedBy] FOREIGN KEY ([ApprovedByUserId]) REFERENCES [dbo].[AppUsers]([UserId]),
    CONSTRAINT [CK_AccountingOpeningBalanceBatches_Currency] CHECK ([CurrencyCode]=N'COP'),
    CONSTRAINT [CK_AccountingOpeningBalanceBatches_Status] CHECK ([Status] IN (N'Draft',N'Approved',N'Posted')),
    CONSTRAINT [CK_AccountingOpeningBalanceBatches_Approval] CHECK
      (([Status]=N'Draft' AND [ApprovedByUserId] IS NULL AND [ApprovedAt] IS NULL AND [PostedAt] IS NULL)
       OR ([Status]=N'Approved' AND [ApprovedByUserId] IS NOT NULL AND [ApprovedAt] IS NOT NULL AND [PostedAt] IS NULL)
       OR ([Status]=N'Posted' AND [ApprovedByUserId] IS NOT NULL AND [ApprovedAt] IS NOT NULL AND [PostedAt] IS NOT NULL))
);
GO
CREATE INDEX [IX_AccountingOpeningBalanceBatches_Tenant_Status_Date]
    ON [dbo].[AccountingOpeningBalanceBatches]([TenantId],[Status],[EffectiveOn]) INCLUDE([BusinessId],[CurrencyCode]);
GO

CREATE TABLE [dbo].[AccountingOpeningBalanceLines]
(
    [BatchId] UNIQUEIDENTIFIER NOT NULL,
    [LineNumber] INT NOT NULL,
    [AccountId] UNIQUEIDENTIFIER NOT NULL,
    [PartyId] UNIQUEIDENTIFIER NULL,
    [CostCenterId] UNIQUEIDENTIFIER NULL,
    [Description] NVARCHAR(300) NOT NULL,
    [Debit] DECIMAL(19,4) NOT NULL,
    [Credit] DECIMAL(19,4) NOT NULL,
    [LineId] UNIQUEIDENTIFIER NULL,
    [ExistingPayableId] UNIQUEIDENTIFIER NULL,
    [ExistingReceivableId] UNIQUEIDENTIFIER NULL,
    [ExistingSupplierCreditId] UNIQUEIDENTIFIER NULL,
    [ExistingCustomerCreditId] UNIQUEIDENTIFIER NULL,
    [OpeningDocumentNumber] NVARCHAR(80) NULL,
    [OpeningIssuedOn] DATE NULL,
    [OpeningDueOn] DATE NULL,
    [OpeningPartySiteId] UNIQUEIDENTIFIER NULL,
    [OpeningAdvanceReference] NVARCHAR(80) NULL,
    [OpeningAdvanceOn] DATE NULL,
    [OpeningAdvancePartySiteId] UNIQUEIDENTIFIER NULL,
    CONSTRAINT [PK_AccountingOpeningBalanceLines] PRIMARY KEY CLUSTERED ([BatchId],[LineNumber]),
    CONSTRAINT [FK_AccountingOpeningBalanceLines_Batch] FOREIGN KEY ([BatchId]) REFERENCES [dbo].[AccountingOpeningBalanceBatches]([BatchId]),
    CONSTRAINT [FK_AccountingOpeningBalanceLines_Account] FOREIGN KEY ([AccountId]) REFERENCES [dbo].[AccountingAccounts]([AccountId]),
    CONSTRAINT [FK_AccountingOpeningBalanceLines_Party] FOREIGN KEY ([PartyId]) REFERENCES [dbo].[Parties]([PartyId]),
    CONSTRAINT [FK_AccountingOpeningBalanceLines_CostCenter] FOREIGN KEY ([CostCenterId]) REFERENCES [dbo].[AccountingCostCenters]([CostCenterId]),
    CONSTRAINT [FK_AccountingOpeningBalanceLines_ExistingPayable] FOREIGN KEY ([ExistingPayableId]) REFERENCES [dbo].[Payables]([PayableId]),
    CONSTRAINT [FK_AccountingOpeningBalanceLines_ExistingReceivable] FOREIGN KEY ([ExistingReceivableId]) REFERENCES [dbo].[Receivables]([ReceivableId]),
    CONSTRAINT [FK_AccountingOpeningBalanceLines_SupplierCredit] FOREIGN KEY ([ExistingSupplierCreditId]) REFERENCES [dbo].[SupplierCredits]([SupplierCreditId]),
    CONSTRAINT [FK_AccountingOpeningBalanceLines_CustomerCredit] FOREIGN KEY ([ExistingCustomerCreditId]) REFERENCES [dbo].[CustomerCredits]([CustomerCreditId]),
    CONSTRAINT [CK_AccountingOpeningBalanceLines_ExistingPosition] CHECK (
      (CASE WHEN [ExistingPayableId] IS NULL THEN 0 ELSE 1 END
       +CASE WHEN [ExistingReceivableId] IS NULL THEN 0 ELSE 1 END
       +CASE WHEN [ExistingSupplierCreditId] IS NULL THEN 0 ELSE 1 END
       +CASE WHEN [ExistingCustomerCreditId] IS NULL THEN 0 ELSE 1 END)<=1
      AND (([ExistingPayableId] IS NULL AND [ExistingReceivableId] IS NULL
        AND [ExistingSupplierCreditId] IS NULL AND [ExistingCustomerCreditId] IS NULL) OR [LineId] IS NOT NULL)),
    CONSTRAINT [FK_AccountingOpeningBalanceLines_OpeningSite] FOREIGN KEY ([OpeningPartySiteId]) REFERENCES [dbo].[PartySites]([PartySiteId]),
    CONSTRAINT [CK_AccountingOpeningBalanceLines_OpeningInvoice] CHECK (
      ([OpeningDocumentNumber] IS NULL AND [OpeningIssuedOn] IS NULL AND [OpeningDueOn] IS NULL AND [OpeningPartySiteId] IS NULL)
      OR ([OpeningDocumentNumber] IS NOT NULL AND LEN(LTRIM(RTRIM([OpeningDocumentNumber])))>0
        AND [OpeningIssuedOn] IS NOT NULL AND [OpeningDueOn] IS NOT NULL AND [OpeningDueOn]>=[OpeningIssuedOn]
        AND [OpeningPartySiteId] IS NOT NULL AND [PartyId] IS NOT NULL AND [LineId] IS NOT NULL
        AND [ExistingPayableId] IS NULL AND [ExistingReceivableId] IS NULL
        AND [ExistingSupplierCreditId] IS NULL AND [ExistingCustomerCreditId] IS NULL AND [OpeningAdvanceReference] IS NULL)),
    CONSTRAINT [FK_AccountingOpeningBalanceLines_AdvanceSite] FOREIGN KEY ([OpeningAdvancePartySiteId]) REFERENCES [dbo].[PartySites]([PartySiteId]),
    CONSTRAINT [CK_AccountingOpeningBalanceLines_Advance] CHECK (
      ([OpeningAdvanceReference] IS NULL AND [OpeningAdvanceOn] IS NULL AND [OpeningAdvancePartySiteId] IS NULL)
      OR ([OpeningAdvanceReference] IS NOT NULL AND LEN(LTRIM(RTRIM([OpeningAdvanceReference])))>0
        AND [OpeningAdvanceOn] IS NOT NULL AND [OpeningAdvancePartySiteId] IS NOT NULL
        AND [PartyId] IS NOT NULL AND [LineId] IS NOT NULL AND [OpeningDocumentNumber] IS NULL
        AND [ExistingPayableId] IS NULL AND [ExistingReceivableId] IS NULL
        AND [ExistingSupplierCreditId] IS NULL AND [ExistingCustomerCreditId] IS NULL)),
    CONSTRAINT [CK_AccountingOpeningBalanceLines_LineId] CHECK ([LineId] IS NULL OR [LineId]<>'00000000-0000-0000-0000-000000000000'),
    CONSTRAINT [CK_AccountingOpeningBalanceLines_Number] CHECK ([LineNumber]>0),
    CONSTRAINT [CK_AccountingOpeningBalanceLines_Side] CHECK (([Debit]>0 AND [Credit]=0) OR ([Credit]>0 AND [Debit]=0))
);
GO
CREATE INDEX [IX_AccountingOpeningBalanceLines_Account]
    ON [dbo].[AccountingOpeningBalanceLines]([AccountId],[BatchId]) INCLUDE([Debit],[Credit],[PartyId],[CostCenterId]);
GO
CREATE UNIQUE INDEX [UX_AccountingOpeningBalanceLines_LineId]
    ON [dbo].[AccountingOpeningBalanceLines]([BatchId],[LineId]) WHERE [LineId] IS NOT NULL;
GO
CREATE UNIQUE INDEX [UX_AccountingOpeningBalanceLines_Payable]
    ON [dbo].[AccountingOpeningBalanceLines]([BatchId],[ExistingPayableId]) WHERE [ExistingPayableId] IS NOT NULL;
GO
CREATE UNIQUE INDEX [UX_AccountingOpeningBalanceLines_Receivable]
    ON [dbo].[AccountingOpeningBalanceLines]([BatchId],[ExistingReceivableId]) WHERE [ExistingReceivableId] IS NOT NULL;
GO

CREATE UNIQUE INDEX [UX_AccountingOpeningBalanceLines_SupplierCredit]
    ON [dbo].[AccountingOpeningBalanceLines]([BatchId],[ExistingSupplierCreditId]) WHERE [ExistingSupplierCreditId] IS NOT NULL;
GO
CREATE UNIQUE INDEX [UX_AccountingOpeningBalanceLines_CustomerCredit]
    ON [dbo].[AccountingOpeningBalanceLines]([BatchId],[ExistingCustomerCreditId]) WHERE [ExistingCustomerCreditId] IS NOT NULL;
GO

CREATE TABLE [dbo].[AccountingAccountMappings]
(
    [MappingId] UNIQUEIDENTIFIER NOT NULL,
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [BusinessId] UNIQUEIDENTIFIER NULL,
    [Category] NVARCHAR(64) NOT NULL,
    [AccountId] UNIQUEIDENTIFIER NOT NULL,
    [EffectiveFrom] DATE NOT NULL,
    [EffectiveTo] DATE NULL,
    [CreatedAt] DATETIMEOFFSET(7) NOT NULL,
    [RowVersion] ROWVERSION NOT NULL,
    CONSTRAINT [PK_AccountingAccountMappings] PRIMARY KEY CLUSTERED ([MappingId]),
    CONSTRAINT [FK_AccountingAccountMappings_Tenants] FOREIGN KEY ([TenantId]) REFERENCES [dbo].[Tenants]([TenantId]),
    CONSTRAINT [FK_AccountingAccountMappings_Businesses] FOREIGN KEY ([BusinessId]) REFERENCES [dbo].[Businesses]([BusinessId]),
    CONSTRAINT [FK_AccountingAccountMappings_Accounts] FOREIGN KEY ([TenantId],[AccountId]) REFERENCES [dbo].[AccountingAccounts]([TenantId],[AccountId]),
    CONSTRAINT [CK_AccountingAccountMappings_Range] CHECK ([EffectiveTo] IS NULL OR [EffectiveTo]>=[EffectiveFrom])
);
GO
CREATE UNIQUE INDEX [UX_AccountingAccountMappings_Tenant_Default]
    ON [dbo].[AccountingAccountMappings]([TenantId],[Category],[EffectiveFrom]) WHERE [BusinessId] IS NULL;
GO
CREATE UNIQUE INDEX [UX_AccountingAccountMappings_Business]
    ON [dbo].[AccountingAccountMappings]([BusinessId],[Category],[EffectiveFrom]) WHERE [BusinessId] IS NOT NULL;
GO

CREATE TABLE [dbo].[AccountingVoucherCursors]
(
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [LastAssignedNumber] BIGINT NOT NULL,
    [UpdatedAt] DATETIMEOFFSET(7) NOT NULL,
    [RowVersion] ROWVERSION NOT NULL,
    CONSTRAINT [PK_AccountingVoucherCursors] PRIMARY KEY CLUSTERED ([TenantId]),
    CONSTRAINT [FK_AccountingVoucherCursors_Tenants] FOREIGN KEY ([TenantId]) REFERENCES [dbo].[Tenants]([TenantId]),
    CONSTRAINT [CK_AccountingVoucherCursors_Value] CHECK ([LastAssignedNumber]>=0)
);
GO

CREATE TABLE [dbo].[AccountingPostingJobs]
(
    [AccountingPostingJobId] UNIQUEIDENTIFIER NOT NULL,
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [BusinessId] UNIQUEIDENTIFIER NOT NULL,
    [SourceDocumentId] UNIQUEIDENTIFIER NOT NULL,
    [SourceDocumentType] NVARCHAR(64) NOT NULL,
    [SourcePayloadHash] BINARY(32) NOT NULL,
    [OccurredAt] DATETIMEOFFSET(7) NOT NULL,
    [AccountingEntryRequired] BIT NOT NULL CONSTRAINT [DF_AccountingPostingJobs_AccountingEntryRequired] DEFAULT (1),
    [Status] NVARCHAR(40) NOT NULL,
    [AttemptCount] INT NOT NULL CONSTRAINT [DF_AccountingPostingJobs_Attempts] DEFAULT (0),
    [ExplicitRetryAttempt] INT NULL,
    [IsExplicitRetryQueued] AS CONVERT(BIT, CASE WHEN [ExplicitRetryAttempt]=[AttemptCount]
      AND ([Status]=N'AccountingPendingConfiguration' OR [Status]=N'Pending') THEN 1 ELSE 0 END),
    [LastErrorCode] NVARCHAR(80) NULL,
    [LastErrorMessage] NVARCHAR(1000) NULL,
    [CreatedAt] DATETIMEOFFSET(7) NOT NULL,
    [LastAttemptAt] DATETIMEOFFSET(7) NULL,
    [CompletedAt] DATETIMEOFFSET(7) NULL,
    [ResolvedCostCenterId] UNIQUEIDENTIFIER NULL,
    [RowVersion] ROWVERSION NOT NULL,
    -- Bank attribution actually used by a completed journal. Historical accepted
    -- metadata is preserved; pending attempts never use it as configuration.
    [ResolvedBankAccountsJson] NVARCHAR(MAX) NULL,
    -- Category/account bindings actually used by a completed journal. Historical
    -- snapshots remain evidence only, never configuration for pending attempts.
    [ResolvedAccountMappingsJson] NVARCHAR(MAX) NULL,
    -- Result of the completed manual posting, identified by source line.
    -- Contains only the form/account actually used, never configuration to replay.
    [AppliedPaymentMethodsJson] NVARCHAR(MAX) NULL,
    CONSTRAINT [PK_AccountingPostingJobs] PRIMARY KEY CLUSTERED ([AccountingPostingJobId]),
    CONSTRAINT [UQ_AccountingPostingJobs_Source] UNIQUE ([SourceDocumentId],[SourceDocumentType]),
    CONSTRAINT [UQ_AccountingPostingJobs_Scope_Source_Job] UNIQUE
      ([TenantId],[BusinessId],[SourceDocumentId],[SourceDocumentType],[AccountingPostingJobId]),
    CONSTRAINT [FK_AccountingPostingJobs_Tenants] FOREIGN KEY ([TenantId]) REFERENCES [dbo].[Tenants]([TenantId]),
    CONSTRAINT [FK_AccountingPostingJobs_Businesses] FOREIGN KEY ([BusinessId]) REFERENCES [dbo].[Businesses]([BusinessId]),
    CONSTRAINT [FK_AccountingPostingJobs_ResolvedCostCenter] FOREIGN KEY ([TenantId],[ResolvedCostCenterId]) REFERENCES [dbo].[AccountingCostCenters]([TenantId],[CostCenterId]),
    CONSTRAINT [CK_AccountingPostingJobs_BankAccounts] CHECK ([ResolvedBankAccountsJson] IS NULL OR
      (ISJSON([ResolvedBankAccountsJson])=1 AND LEFT(LTRIM([ResolvedBankAccountsJson]),1)=N'[')),
    CONSTRAINT [CK_AccountingPostingJobs_AccountMappings] CHECK ([ResolvedAccountMappingsJson] IS NULL OR
      (ISJSON([ResolvedAccountMappingsJson])=1 AND LEFT(LTRIM([ResolvedAccountMappingsJson]),1)=N'[')),
    CONSTRAINT [CK_AccountingPostingJobs_Status] CHECK ([Status] IN (N'Pending',N'AccountingPendingConfiguration',N'CommercialEffectsApplied',N'Posted')),
    CONSTRAINT [CK_AccountingPostingJobs_AppliedPaymentMethods] CHECK ([AppliedPaymentMethodsJson] IS NULL OR
      ([Status] IN(N'CommercialEffectsApplied',N'Posted') AND ISJSON([AppliedPaymentMethodsJson])=1
        AND LEFT(LTRIM([AppliedPaymentMethodsJson]),1)=N'[')),
    CONSTRAINT [CK_AccountingPostingJobs_Attempts] CHECK ([AttemptCount]>=0)
);
GO
CREATE INDEX [IX_AccountingPostingJobs_Tenant_Status_Date]
    ON [dbo].[AccountingPostingJobs]([TenantId],[Status],[OccurredAt]) INCLUDE([BusinessId],[SourceDocumentId],[SourceDocumentType]);
GO
CREATE INDEX [IX_AccountingPostingJobs_Scope_Date]
    ON [dbo].[AccountingPostingJobs]([TenantId],[BusinessId],[OccurredAt] DESC,[SourceDocumentId],[SourceDocumentType])
    INCLUDE([Status]);
GO

CREATE TABLE [dbo].[AccountingEntries]
(
    [EntryId] UNIQUEIDENTIFIER NOT NULL,
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [BusinessId] UNIQUEIDENTIFIER NOT NULL,
    [PeriodId] UNIQUEIDENTIFIER NOT NULL,
    [SourceDocumentId] UNIQUEIDENTIFIER NOT NULL,
    [SourceDocumentType] NVARCHAR(64) NOT NULL,
    [EntryNumber] NVARCHAR(24) NOT NULL,
    [OccurredAt] DATETIMEOFFSET(7) NOT NULL,
    [PostedAt] DATETIMEOFFSET(7) NOT NULL,
    [Description] NVARCHAR(500) NOT NULL,
    [DebitTotal] DECIMAL(19,4) NOT NULL,
    [CreditTotal] DECIMAL(19,4) NOT NULL,
    [SourcePayloadHash] BINARY(32) NOT NULL,
    [RuleVersion] SMALLINT NOT NULL,
    [RowVersion] ROWVERSION NOT NULL,
    CONSTRAINT [PK_AccountingEntries] PRIMARY KEY CLUSTERED ([EntryId]),
    CONSTRAINT [UQ_AccountingEntries_Source] UNIQUE ([SourceDocumentId],[SourceDocumentType]),
    CONSTRAINT [UQ_AccountingEntries_Tenant_Number] UNIQUE ([TenantId],[EntryNumber]),
    CONSTRAINT [FK_AccountingEntries_Tenants] FOREIGN KEY ([TenantId]) REFERENCES [dbo].[Tenants]([TenantId]),
    CONSTRAINT [FK_AccountingEntries_Businesses] FOREIGN KEY ([BusinessId]) REFERENCES [dbo].[Businesses]([BusinessId]),
    CONSTRAINT [FK_AccountingEntries_Periods] FOREIGN KEY ([TenantId],[PeriodId]) REFERENCES [dbo].[AccountingPeriods]([TenantId],[PeriodId]),
    CONSTRAINT [FK_AccountingEntries_PostingJob] FOREIGN KEY ([SourceDocumentId],[SourceDocumentType]) REFERENCES [dbo].[AccountingPostingJobs]([SourceDocumentId],[SourceDocumentType]),
    CONSTRAINT [CK_AccountingEntries_Balanced] CHECK ([DebitTotal]>0 AND [DebitTotal]=[CreditTotal]),
    CONSTRAINT [CK_AccountingEntries_RuleVersion] CHECK ([RuleVersion]>0)
);
GO
CREATE INDEX [IX_AccountingEntries_Tenant_Date]
    ON [dbo].[AccountingEntries]([TenantId],[OccurredAt],[EntryId]) INCLUDE([BusinessId],[EntryNumber],[DebitTotal],[CreditTotal]);
GO
-- Bank reconciliation resolves entry identity after selecting the scoped bank
-- lines. Cover its cutoff and ordering metadata without reading the wide
-- clustered entry once per bank movement.
CREATE INDEX [IX_AccountingEntries_Tenant_Entry_BankBook]
    ON [dbo].[AccountingEntries]([TenantId],[EntryId])
    INCLUDE([OccurredAt],[EntryNumber],[BusinessId],[SourceDocumentType],[SourceDocumentId]);
GO

CREATE TABLE [dbo].[AccountingEntryLines]
(
    [EntryId] UNIQUEIDENTIFIER NOT NULL,
    [LineNumber] INT NOT NULL,
    [AccountId] UNIQUEIDENTIFIER NOT NULL,
    [PartyId] UNIQUEIDENTIFIER NULL,
    [PartyIdentificationSnapshot] NVARCHAR(80) NULL,
    [PartyNameSnapshot] NVARCHAR(240) NULL,
    [CostCenterId] UNIQUEIDENTIFIER NULL,
    [CostCenterCodeSnapshot] NVARCHAR(32) NULL,
    [CostCenterNameSnapshot] NVARCHAR(160) NULL,
    [Description] NVARCHAR(500) NOT NULL,
    [Debit] DECIMAL(19,4) NOT NULL,
    [Credit] DECIMAL(19,4) NOT NULL,
    -- Frozen with the journal line. Historical lines remain unknown, not zero.
    [BaseAmount] DECIMAL(19,4) NULL,
    [SourceLineId] UNIQUEIDENTIFIER NULL,
    [BankAccountId] UNIQUEIDENTIFIER NULL,
    CONSTRAINT [CK_AccountingEntryLines_SourceIdentity] CHECK ([SourceLineId] IS NULL OR [SourceLineId]<>'00000000-0000-0000-0000-000000000000'),
    CONSTRAINT [PK_AccountingEntryLines] PRIMARY KEY CLUSTERED ([EntryId],[LineNumber]),
    CONSTRAINT [FK_AccountingEntryLines_Entry] FOREIGN KEY ([EntryId]) REFERENCES [dbo].[AccountingEntries]([EntryId]),
    CONSTRAINT [FK_AccountingEntryLines_Account] FOREIGN KEY ([AccountId]) REFERENCES [dbo].[AccountingAccounts]([AccountId]),
    CONSTRAINT [FK_AccountingEntryLines_Party] FOREIGN KEY ([PartyId]) REFERENCES [dbo].[Parties]([PartyId]),
    CONSTRAINT [FK_AccountingEntryLines_CostCenter] FOREIGN KEY ([CostCenterId]) REFERENCES [dbo].[AccountingCostCenters]([CostCenterId]),
    CONSTRAINT [FK_AccountingEntryLines_Bank] FOREIGN KEY ([BankAccountId]) REFERENCES [accounting].[BankAccounts]([BankAccountId]),
    CONSTRAINT [CK_AccountingEntryLines_Number] CHECK ([LineNumber]>0),
    CONSTRAINT [CK_AccountingEntryLines_Side] CHECK (([Debit]>0 AND [Credit]=0) OR ([Credit]>0 AND [Debit]=0))
);
GO
CREATE INDEX [IX_AccountingEntryLines_Account_Entry]
    ON [dbo].[AccountingEntryLines]([AccountId],[EntryId]) INCLUDE([Debit],[Credit],[PartyId],[CostCenterId],[BaseAmount],[BankAccountId]);
GO
CREATE INDEX IX_AccountingEntryLines_Bank_Entry ON dbo.AccountingEntryLines(BankAccountId,EntryId)
    INCLUDE(AccountId,Debit,Credit) WHERE BankAccountId IS NOT NULL;
GO
CREATE INDEX IX_AccountingEntryLines_Account_Bank ON dbo.AccountingEntryLines(AccountId,BankAccountId)
    WHERE BankAccountId IS NOT NULL;
GO
CREATE INDEX [IX_AccountingEntryLines_Party_Entry]
    ON [dbo].[AccountingEntryLines]([PartyId],[EntryId]) WHERE [PartyId] IS NOT NULL;
GO
CREATE UNIQUE INDEX [UX_AccountingEntryLines_SourceLine]
    ON [dbo].[AccountingEntryLines]([EntryId],[SourceLineId]) WHERE [SourceLineId] IS NOT NULL;
GO
