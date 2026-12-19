CREATE TABLE [dbo].[WithholdingRules]
(
    [RuleId] UNIQUEIDENTIFIER NOT NULL,
    [Version] INT NOT NULL,
    [BusinessId] UNIQUEIDENTIFIER NOT NULL,
    [Code] NVARCHAR(32) NOT NULL,
    [Name] NVARCHAR(120) NOT NULL,
    [Kind] NVARCHAR(32) NOT NULL,
    [Direction] NVARCHAR(16) NOT NULL,
    [Moment] NVARCHAR(16) NOT NULL,
    [BaseKind] NVARCHAR(32) NOT NULL,
    [ConceptCode] NVARCHAR(32) NULL,
    [JurisdictionCode] NVARCHAR(16) NULL,
    [Rate] DECIMAL(9,6) NOT NULL,
    [MinimumBase] DECIMAL(19,4) NOT NULL,
    [RequiredResponsibilities] NVARCHAR(1000) NOT NULL,
    [EffectiveFrom] DATE NOT NULL,
    [EffectiveTo] DATE NULL,
    [IsActive] BIT NOT NULL,
    [AppliesAutomatically] BIT NOT NULL CONSTRAINT [DF_WithholdingRules_AppliesAutomatically] DEFAULT (1),
    [SaleAccountId] UNIQUEIDENTIFIER NULL,
    [DefaultAccountId] UNIQUEIDENTIFIER NULL,
    [CreatedAt] DATETIMEOFFSET(7) NOT NULL,
    [CreatedByUserId] UNIQUEIDENTIFIER NOT NULL,
    CONSTRAINT [PK_WithholdingRules] PRIMARY KEY ([RuleId], [Version]),
    CONSTRAINT [FK_WithholdingRules_Businesses] FOREIGN KEY ([BusinessId]) REFERENCES [dbo].[Businesses] ([BusinessId]),
    CONSTRAINT [FK_WithholdingRules_Users] FOREIGN KEY ([CreatedByUserId]) REFERENCES [dbo].[AppUsers] ([UserId]),
    CONSTRAINT [FK_WithholdingRules_SaleAccount] FOREIGN KEY ([SaleAccountId]) REFERENCES [dbo].[AccountingAccounts] ([AccountId]),
    CONSTRAINT [FK_WithholdingRules_Account] FOREIGN KEY ([DefaultAccountId]) REFERENCES [dbo].[AccountingAccounts] ([AccountId]),
    CONSTRAINT [UQ_WithholdingRules_Business_Code_Version] UNIQUE ([BusinessId], [Code], [Version]),
    CONSTRAINT [CK_WithholdingRules_Version] CHECK ([Version] > 0),
    CONSTRAINT [CK_WithholdingRules_Kind] CHECK ([Kind] IN (N'IncomeTax',N'Vat',N'IndustryCommerce')),
    CONSTRAINT [CK_WithholdingRules_Direction] CHECK ([Direction] IN (N'Purchase',N'Sale')),
    CONSTRAINT [CK_WithholdingRules_Moment] CHECK ([Moment] IN (N'Accrual',N'Payment')),
    CONSTRAINT [CK_WithholdingRules_Base] CHECK ([BaseKind] IN (N'TaxExclusiveAmount',N'VatAmount')),
    CONSTRAINT [CK_WithholdingRules_Rate] CHECK ([Rate] > 0 AND [Rate] <= 100),
    CONSTRAINT [CK_WithholdingRules_Minimum] CHECK ([MinimumBase] >= 0),
    CONSTRAINT [CK_WithholdingRules_Effective] CHECK ([EffectiveTo] IS NULL OR [EffectiveTo] >= [EffectiveFrom]),
    CONSTRAINT [CK_WithholdingRules_VatBase] CHECK (
      ([Kind]=N'Vat' AND [BaseKind]=N'VatAmount') OR
      ([Kind]<>N'Vat' AND [BaseKind]=N'TaxExclusiveAmount')),
    CONSTRAINT [CK_WithholdingRules_IcaJurisdiction] CHECK ([Kind]<>N'IndustryCommerce' OR [JurisdictionCode] IS NOT NULL),
    CONSTRAINT [CK_WithholdingRules_AutomationAccount] CHECK (
      ([AppliesAutomatically]=1 AND [DefaultAccountId] IS NULL) OR
      ([AppliesAutomatically]=0 AND ([DefaultAccountId] IS NOT NULL OR [SaleAccountId] IS NOT NULL)))
);
GO

CREATE TABLE [dbo].[CounterpartyTaxProfiles]
(
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [CounterpartyId] UNIQUEIDENTIFIER NOT NULL,
    [AppliesWithholding] BIT NOT NULL CONSTRAINT [DF_CounterpartyTaxProfiles_AppliesWithholding] DEFAULT (0),
    [Responsibilities] NVARCHAR(1000) NOT NULL,
    [JurisdictionCode] NVARCHAR(16) NULL,
    [UpdatedAt] DATETIMEOFFSET(7) NOT NULL,
    [UpdatedByUserId] UNIQUEIDENTIFIER NOT NULL,
    [RowVersion] ROWVERSION NOT NULL,
    CONSTRAINT [PK_CounterpartyTaxProfiles] PRIMARY KEY ([TenantId],[CounterpartyId]),
    CONSTRAINT [FK_CounterpartyTaxProfiles_Tenants] FOREIGN KEY ([TenantId]) REFERENCES [dbo].[Tenants] ([TenantId]),
    CONSTRAINT [FK_CounterpartyTaxProfiles_Users] FOREIGN KEY ([UpdatedByUserId]) REFERENCES [dbo].[AppUsers] ([UserId])
);
GO

-- The RUT is company-wide. A chosen rate and its auxiliary belong to the issuing site.
CREATE TABLE [dbo].[CounterpartyWithholdings]
(
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [CounterpartyId] UNIQUEIDENTIFIER NOT NULL,
    [BusinessId] UNIQUEIDENTIFIER NOT NULL REFERENCES [dbo].[Businesses]([BusinessId]),
    [Kind] NVARCHAR(32) NOT NULL,
    [Mode] NVARCHAR(32) NOT NULL,
    [RuleId] UNIQUEIDENTIFIER NULL,
    CONSTRAINT [PK_CounterpartyWithholdings] PRIMARY KEY ([TenantId],[CounterpartyId],[BusinessId],[Kind]),
    CONSTRAINT [FK_CounterpartyWithholdings_Profile] FOREIGN KEY ([TenantId],[CounterpartyId])
      REFERENCES [dbo].[CounterpartyTaxProfiles]([TenantId],[CounterpartyId]),
    CONSTRAINT [CK_CounterpartyWithholdings_Kind] CHECK ([Kind] IN (N'IncomeTax',N'Vat',N'IndustryCommerce')),
    CONSTRAINT [CK_CounterpartyWithholdings_Mode] CHECK (
      ([Mode] IN(N'AboveBase',N'Always') AND [RuleId] IS NOT NULL)
      OR ([Mode] IN(N'NotApplicable',N'SelfWithholding') AND [RuleId] IS NULL))
);
GO
