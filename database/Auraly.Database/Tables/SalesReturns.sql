CREATE TABLE [dbo].[SalesReturns]
(
    [ReturnId] UNIQUEIDENTIFIER NOT NULL,
    [BusinessId] UNIQUEIDENTIFIER NOT NULL,
    [WarehouseId] UNIQUEIDENTIFIER NULL,
    [WorkSessionId] UNIQUEIDENTIFIER NULL,
    [OriginalDocumentId] UNIQUEIDENTIFIER NOT NULL,
    [DocumentSeriesId] UNIQUEIDENTIFIER NOT NULL,
    [DocumentNumber] NVARCHAR(64) NOT NULL,
    [DocumentPrefix] NVARCHAR(8) NOT NULL,
    [DocumentSeriesCode] NVARCHAR(16) NOT NULL,
    [DocumentConsecutive] BIGINT NOT NULL,
    [IdempotencyKey] NVARCHAR(160) NOT NULL,
    [PayloadHash] BINARY(32) NOT NULL,
    [ReturnedAt] DATETIMEOFFSET(7) NOT NULL,
    [ReturnScopeCode] NVARCHAR(24) NOT NULL CONSTRAINT [DF_SalesReturns_ReturnScopeCode] DEFAULT(N'Partial'),
    [EconomicResolution] NVARCHAR(24) NOT NULL,
    [ReceivableReversalAmount] DECIMAL(19,4) NULL,
    [RefundMethodCode] NVARCHAR(32) NULL,
    [OriginalPaymentNumber] INT NULL,
    [OriginalDispatchPaymentId] UNIQUEIDENTIFIER NULL,
    [CardFranchiseCode] NVARCHAR(64) NULL,
    [ApprovalNumber] NVARCHAR(100) NULL,
    [BankAccountId] UNIQUEIDENTIFIER NULL,
    [RefundReference] NVARCHAR(160) NULL,
    [RefundNotes] NVARCHAR(500) NULL,
    [CorrectionCode] NVARCHAR(4) NOT NULL,
    [ReasonCode] NVARCHAR(32) NOT NULL,
    [ReasonDescription] NVARCHAR(300) NOT NULL,
    [Notes] NVARCHAR(1000) NULL,
    [CustomerId] UNIQUEIDENTIFIER NULL,
    [CustomerIdentification] NVARCHAR(64) NOT NULL,
    [UntaxedAmount] DECIMAL(19,4) NOT NULL,
    [TaxAmount] DECIMAL(19,4) NOT NULL,
    [TotalAmount] DECIMAL(19,4) NOT NULL,
    [Status] NVARCHAR(24) NOT NULL,
    [FiscalStatus] NVARCHAR(48) NULL,
    [CreatedByUserId] UNIQUEIDENTIFIER NOT NULL,
    [AcceptedAt] DATETIMEOFFSET(7) NOT NULL,
    [ProcessedAt] DATETIMEOFFSET(7) NULL,
    [RowVersion] ROWVERSION NOT NULL,
    CONSTRAINT [PK_SalesReturns] PRIMARY KEY CLUSTERED ([ReturnId]),
    CONSTRAINT [UQ_SalesReturns_Return_Original] UNIQUE ([ReturnId],[OriginalDocumentId]),
    CONSTRAINT [FK_SalesReturns_Businesses] FOREIGN KEY ([BusinessId]) REFERENCES [dbo].[Businesses] ([BusinessId]),
    CONSTRAINT [FK_SalesReturns_Warehouses] FOREIGN KEY ([WarehouseId]) REFERENCES [dbo].[Warehouses] ([WarehouseId]),
    CONSTRAINT [FK_SalesReturns_WorkSessions] FOREIGN KEY ([WorkSessionId]) REFERENCES [dbo].[WorkSessions] ([WorkSessionId]),
    CONSTRAINT [FK_SalesReturns_WorkSessionBusiness] FOREIGN KEY ([WorkSessionId],[BusinessId]) REFERENCES [dbo].[WorkSessions] ([WorkSessionId],[BusinessId]),
    CONSTRAINT [FK_SalesReturns_OriginalDocument] FOREIGN KEY ([OriginalDocumentId]) REFERENCES [dbo].[SalesDocuments] ([DocumentId]),
    CONSTRAINT [FK_SalesReturns_OriginalPayment] FOREIGN KEY ([OriginalDocumentId],[OriginalPaymentNumber]) REFERENCES [dbo].[SalesPayments] ([DocumentId],[PaymentNumber]),
    CONSTRAINT [FK_SalesReturns_DispatchPayment] FOREIGN KEY ([OriginalDispatchPaymentId]) REFERENCES dbo.DispatchDeliveryPayments(DispatchDeliveryPaymentId),
    CONSTRAINT [FK_SalesReturns_BankAccount] FOREIGN KEY ([BankAccountId]) REFERENCES [accounting].[BankAccounts] ([BankAccountId]),
    CONSTRAINT [FK_SalesReturns_DocumentSeries] FOREIGN KEY ([DocumentSeriesId]) REFERENCES [dbo].[DocumentSeries] ([DocumentSeriesId]),
    CONSTRAINT [FK_SalesReturns_Customers] FOREIGN KEY ([CustomerId]) REFERENCES [dbo].[Customers] ([CustomerId]),
    CONSTRAINT [FK_SalesReturns_CreatedBy] FOREIGN KEY ([CreatedByUserId]) REFERENCES [dbo].[AppUsers] ([UserId]),
    CONSTRAINT [UQ_SalesReturns_Business_Idempotency] UNIQUE ([BusinessId],[IdempotencyKey]),
    CONSTRAINT [UQ_SalesReturns_Number] UNIQUE ([BusinessId],[DocumentPrefix],[DocumentSeriesCode],[DocumentConsecutive]),
    CONSTRAINT [CK_SalesReturns_Resolution] CHECK
      (([EconomicResolution]=N'Refund'
          AND [RefundMethodCode] IN(N'Cash',N'Transfer',N'DebitCard',N'CreditCard')
          AND (([RefundMethodCode]=N'Cash' AND [BankAccountId] IS NULL AND [OriginalDispatchPaymentId] IS NULL)
               OR ([RefundMethodCode]=N'Transfer' AND [OriginalDispatchPaymentId] IS NULL
                   AND NOT ([OriginalPaymentNumber] IS NOT NULL AND [BankAccountId] IS NOT NULL))
               OR ([RefundMethodCode] IN(N'DebitCard',N'CreditCard')
                   AND (([OriginalPaymentNumber] IS NOT NULL AND [OriginalDispatchPaymentId] IS NULL)
                     OR ([OriginalPaymentNumber] IS NULL AND [OriginalDispatchPaymentId] IS NOT NULL)) AND [BankAccountId] IS NULL))
          AND (([RefundMethodCode] IN(N'DebitCard',N'CreditCard')
                AND ((NULLIF(LTRIM(RTRIM([CardFranchiseCode])),N'') IS NOT NULL
                      AND NULLIF(LTRIM(RTRIM([ApprovalNumber])),N'') IS NOT NULL)
                     OR ([CardFranchiseCode] IS NULL AND [ApprovalNumber] IS NULL)))
               OR ([RefundMethodCode] NOT IN(N'DebitCard',N'CreditCard')
                   AND [CardFranchiseCode] IS NULL AND [ApprovalNumber] IS NULL))) OR
       ([EconomicResolution]=N'CustomerCredit' AND [RefundMethodCode] IS NULL AND [OriginalDispatchPaymentId] IS NULL
          AND [OriginalPaymentNumber] IS NULL
          AND [CardFranchiseCode] IS NULL AND [ApprovalNumber] IS NULL AND [BankAccountId] IS NULL) OR
       ([EconomicResolution]=N'ReverseUncollected' AND [RefundMethodCode] IS NULL AND [OriginalDispatchPaymentId] IS NULL AND [WorkSessionId] IS NULL
          AND [OriginalPaymentNumber] IS NULL AND [CardFranchiseCode] IS NULL AND [ApprovalNumber] IS NULL
          AND [BankAccountId] IS NULL AND [RefundReference] IS NULL AND [RefundNotes] IS NULL)),
    CONSTRAINT [CK_SalesReturns_ReceivableReversal] CHECK
      ((EconomicResolution=N'ReverseUncollected' AND ReceivableReversalAmount IS NOT NULL
          AND ReceivableReversalAmount>=0 AND ReceivableReversalAmount<=TotalAmount)
       OR (EconomicResolution=N'Refund' AND ReceivableReversalAmount IS NOT NULL
          AND ReceivableReversalAmount>0 AND ReceivableReversalAmount<TotalAmount)
       OR (EconomicResolution<>N'ReverseUncollected' AND ReceivableReversalAmount IS NULL)),
    CONSTRAINT [CK_SalesReturns_ReturnScope] CHECK ([ReturnScopeCode] IN(N'FullCancellation',N'Partial')),
    CONSTRAINT [CK_SalesReturns_Correction] CHECK ([CorrectionCode] IN(N'1',N'3')),
    CONSTRAINT [CK_SalesReturns_Amounts] CHECK
      ([UntaxedAmount]>=0 AND [TaxAmount]>=0 AND [TotalAmount]>0),
    CONSTRAINT [CK_SalesReturns_Status] CHECK ([Status] IN (N'Accepted',N'Processed'))
);
GO
CREATE INDEX [IX_SalesReturns_Original_Status]
  ON [dbo].[SalesReturns] ([OriginalDocumentId],[Status],[AcceptedAt]);
GO
CREATE INDEX [IX_SalesReturns_Business_Returned]
  ON [dbo].[SalesReturns] ([BusinessId],[ReturnedAt],[ReturnId]);
GO

CREATE INDEX [IX_SalesReturns_WorkSession_Business]
  ON [dbo].[SalesReturns] ([WorkSessionId],[BusinessId])
  INCLUDE ([Status],[DocumentNumber],[RefundMethodCode],[TotalAmount]);
GO

CREATE INDEX IX_SalesReturns_DispatchPayment ON dbo.SalesReturns(OriginalDispatchPaymentId)
  INCLUDE(TotalAmount,EconomicResolution) WHERE OriginalDispatchPaymentId IS NOT NULL;
GO

CREATE TABLE [dbo].[SalesReturnLines]
(
    [ReturnId] UNIQUEIDENTIFIER NOT NULL,
    [OriginalDocumentId] UNIQUEIDENTIFIER NOT NULL,
    [LineNumber] INT NOT NULL,
    [OriginalLineNumber] INT NOT NULL,
    [ProductId] UNIQUEIDENTIFIER NOT NULL,
    [DescriptionSnapshot] NVARCHAR(300) NOT NULL,
    [Quantity] DECIMAL(19,6) NOT NULL,
    [UnitPrice] DECIMAL(19,4) NOT NULL,
    [DiscountAmount] DECIMAL(19,4) NOT NULL,
    [TaxCode] NVARCHAR(16) NOT NULL,
    [TaxRate] DECIMAL(9,6) NOT NULL,
    [UntaxedAmount] DECIMAL(19,4) NOT NULL,
    [TaxAmount] DECIMAL(19,4) NOT NULL,
    [LineTotal] DECIMAL(19,4) NOT NULL,
    [RecognizedUnitCost] DECIMAL(19,6) NOT NULL,
    [InventoryDisposition] NVARCHAR(24) NOT NULL,
    CONSTRAINT [PK_SalesReturnLines] PRIMARY KEY CLUSTERED ([ReturnId],[LineNumber]),
    CONSTRAINT [UQ_SalesReturnLines_OriginalLine] UNIQUE ([ReturnId],[OriginalLineNumber]),
    CONSTRAINT [FK_SalesReturnLines_Return] FOREIGN KEY ([ReturnId],[OriginalDocumentId])
      REFERENCES [dbo].[SalesReturns] ([ReturnId],[OriginalDocumentId]),
    CONSTRAINT [FK_SalesReturnLines_OriginalLine] FOREIGN KEY ([OriginalDocumentId],[OriginalLineNumber])
      REFERENCES [dbo].[SalesDocumentLines] ([DocumentId],[LineNumber]),
    CONSTRAINT [FK_SalesReturnLines_Products] FOREIGN KEY ([ProductId]) REFERENCES [dbo].[Products] ([ProductId]),
    CONSTRAINT [CK_SalesReturnLines_Values] CHECK
      ([LineNumber]>0 AND [OriginalLineNumber]>0 AND [UnitPrice]>=0 AND
       (([InventoryDisposition]=N'ValueAdjustment' AND [Quantity]=0 AND [RecognizedUnitCost]=0)
        OR ([InventoryDisposition]<>N'ValueAdjustment' AND [Quantity]>0)) AND
       [DiscountAmount]>=0 AND [TaxRate]>=0 AND [UntaxedAmount]>=0 AND [TaxAmount]>=0 AND
       [LineTotal]>0 AND [RecognizedUnitCost]>=0),
    CONSTRAINT [CK_SalesReturnLines_Disposition] CHECK
      ([InventoryDisposition] IN (N'Sellable',N'Inspection',N'Damaged',N'NotReturned',N'ValueAdjustment'))
);
GO
CREATE INDEX [IX_SalesReturnLines_Original]
  ON [dbo].[SalesReturnLines] ([OriginalDocumentId],[OriginalLineNumber])
  INCLUDE ([Quantity],[DiscountAmount],[UntaxedAmount],[TaxAmount],[LineTotal]);
GO

CREATE TABLE [dbo].[SalesReturnCharges]
(
    [ReturnId] UNIQUEIDENTIFIER NOT NULL,
    [OriginalDocumentId] UNIQUEIDENTIFIER NOT NULL,
    [AppliedChargeId] UNIQUEIDENTIFIER NOT NULL,
    [ChargeId] UNIQUEIDENTIFIER NOT NULL,
    [Code] NVARCHAR(32) NOT NULL,
    [Name] NVARCHAR(120) NOT NULL,
    [Amount] DECIMAL(19,4) NOT NULL,
    [InvoicedAmount] DECIMAL(19,4) NOT NULL,
    [ExpenseAmount] DECIMAL(19,4) NOT NULL,
    [InvoicedUntaxedAmount] DECIMAL(19,4) NOT NULL,
    [InvoicedTaxAmount] DECIMAL(19,4) NOT NULL,
    [TaxCode] NVARCHAR(16) NOT NULL,
    [TaxRate] DECIMAL(9,6) NOT NULL,
    [SupplierUntaxedAmount] DECIMAL(19,4) NOT NULL,
    [SupplierVatAmount] DECIMAL(19,4) NOT NULL,
    [SupplierId] UNIQUEIDENTIFIER NOT NULL,
    [ExpenseAccountId] UNIQUEIDENTIFIER NOT NULL,
    [CostCenterId] UNIQUEIDENTIFIER NULL,
    CONSTRAINT [PK_SalesReturnCharges] PRIMARY KEY ([ReturnId],[AppliedChargeId]),
    CONSTRAINT [UQ_SalesReturnCharges_Applied] UNIQUE ([AppliedChargeId]),
    CONSTRAINT [FK_SalesReturnCharges_Return] FOREIGN KEY ([ReturnId],[OriginalDocumentId]) REFERENCES [dbo].[SalesReturns] ([ReturnId],[OriginalDocumentId]),
    CONSTRAINT [FK_SalesReturnCharges_Supplier] FOREIGN KEY ([SupplierId]) REFERENCES [dbo].[Suppliers] ([SupplierId]),
    CONSTRAINT [FK_SalesReturnCharges_ExpenseAccount] FOREIGN KEY ([ExpenseAccountId]) REFERENCES [dbo].[AccountingAccounts] ([AccountId]),
    CONSTRAINT [FK_SalesReturnCharges_CostCenter] FOREIGN KEY ([CostCenterId]) REFERENCES [dbo].[AccountingCostCenters] ([CostCenterId]),
    CONSTRAINT [CK_SalesReturnCharges_Amounts] CHECK ([Amount]>0 AND [InvoicedAmount]>=0 AND [ExpenseAmount]>=0 AND [Amount]=[InvoicedAmount]+[ExpenseAmount] AND [InvoicedAmount]=[InvoicedUntaxedAmount]+[InvoicedTaxAmount] AND [Amount]=[SupplierUntaxedAmount]+[SupplierVatAmount] AND [TaxRate] BETWEEN 0 AND 100)
);
GO

CREATE TABLE [dbo].[SalesReturnChargeFinancialEffects]
(
    [ReturnId] UNIQUEIDENTIFIER NOT NULL,
    [AppliedChargeId] UNIQUEIDENTIFIER NOT NULL,
    [PayableId] UNIQUEIDENTIFIER NOT NULL,
    [PayableCreditAmount] DECIMAL(19,4) NOT NULL,
    [SupplierCreditAmount] DECIMAL(19,4) NOT NULL,
    [CreatedAt] DATETIMEOFFSET(7) NOT NULL,
    CONSTRAINT [PK_SalesReturnChargeFinancialEffects] PRIMARY KEY ([ReturnId],[AppliedChargeId]),
    CONSTRAINT [FK_SalesReturnChargeFinancialEffects_Charge] FOREIGN KEY ([ReturnId],[AppliedChargeId]) REFERENCES [dbo].[SalesReturnCharges] ([ReturnId],[AppliedChargeId]),
    CONSTRAINT [FK_SalesReturnChargeFinancialEffects_Payable] FOREIGN KEY ([PayableId]) REFERENCES [dbo].[Payables] ([PayableId]),
    CONSTRAINT [CK_SalesReturnChargeFinancialEffects_Amounts] CHECK ([PayableCreditAmount]>=0 AND [SupplierCreditAmount]>=0 AND [PayableCreditAmount]+[SupplierCreditAmount]>0)
);
GO

CREATE TABLE dbo.SalesServiceReturnLines
(
    ReturnId UNIQUEIDENTIFIER NOT NULL,
    OriginalDocumentId UNIQUEIDENTIFIER NOT NULL,
    LineNumber INT NOT NULL,
    OriginalLineNumber INT NOT NULL,
    BillableServiceId UNIQUEIDENTIFIER NOT NULL,
    ServiceCode NVARCHAR(48) NOT NULL,
    DescriptionSnapshot NVARCHAR(500) NOT NULL,
    Quantity DECIMAL(19,6) NOT NULL,
    UnitPrice DECIMAL(19,4) NOT NULL,
    DiscountAmount DECIMAL(19,4) NOT NULL,
    TaxCode NVARCHAR(16) NOT NULL,
    TaxRate DECIMAL(9,6) NOT NULL,
    UntaxedAmount DECIMAL(19,4) NOT NULL,
    TaxAmount DECIMAL(19,4) NOT NULL,
    LineTotal DECIMAL(19,4) NOT NULL,
    CONSTRAINT PK_SalesServiceReturnLines PRIMARY KEY(ReturnId,LineNumber),
    CONSTRAINT UQ_SalesServiceReturnLines_OriginalLine UNIQUE(ReturnId,OriginalLineNumber),
    CONSTRAINT FK_SalesServiceReturnLines_Return FOREIGN KEY(ReturnId,OriginalDocumentId) REFERENCES dbo.SalesReturns(ReturnId,OriginalDocumentId),
    CONSTRAINT FK_SalesServiceReturnLines_OriginalLine FOREIGN KEY(OriginalDocumentId,OriginalLineNumber) REFERENCES sales.SalesDocumentServiceLines(DocumentId,LineNumber),
    CONSTRAINT FK_SalesServiceReturnLines_Service FOREIGN KEY(BillableServiceId) REFERENCES billing.BillableServices(BillableServiceId),
    CONSTRAINT CK_SalesServiceReturnLines_Values CHECK(LineNumber>0 AND OriginalLineNumber>0 AND Quantity>0 AND UnitPrice>=0 AND DiscountAmount>=0 AND TaxRate BETWEEN 0 AND 100 AND UntaxedAmount>=0 AND TaxAmount>=0 AND LineTotal>0)
);
GO

CREATE TABLE [dbo].[SalesReturnSettlements]
(
    [ReturnId] UNIQUEIDENTIFIER NOT NULL,
    [SettlementNumber] INT NOT NULL,
    [SettlementType] NVARCHAR(24) NOT NULL,
    [MethodCode] NVARCHAR(32) NULL,
    [OriginalDocumentId] UNIQUEIDENTIFIER NOT NULL,
    [OriginalPaymentNumber] INT NULL,
    [OriginalDispatchPaymentId] UNIQUEIDENTIFIER NULL,
    [Amount] DECIMAL(19,4) NOT NULL,
    [Reference] NVARCHAR(160) NULL,
    [CardFranchiseCode] NVARCHAR(64) NULL,
    [ApprovalNumber] NVARCHAR(100) NULL,
    [BankAccountId] UNIQUEIDENTIFIER NULL,
    [Notes] NVARCHAR(500) NULL,
    [OccurredAt] DATETIMEOFFSET(7) NOT NULL,
    CONSTRAINT [PK_SalesReturnSettlements] PRIMARY KEY CLUSTERED ([ReturnId],[SettlementNumber]),
    CONSTRAINT [FK_SalesReturnSettlements_Return] FOREIGN KEY ([ReturnId]) REFERENCES [dbo].[SalesReturns] ([ReturnId]),
    CONSTRAINT [FK_SalesReturnSettlements_ReturnOriginal] FOREIGN KEY ([ReturnId],[OriginalDocumentId])
      REFERENCES [dbo].[SalesReturns] ([ReturnId],[OriginalDocumentId]),
    CONSTRAINT [FK_SalesReturnSettlements_OriginalPayment] FOREIGN KEY ([OriginalDocumentId],[OriginalPaymentNumber])
      REFERENCES [dbo].[SalesPayments] ([DocumentId],[PaymentNumber]),
    CONSTRAINT [FK_SalesReturnSettlements_DispatchPayment] FOREIGN KEY ([OriginalDispatchPaymentId]) REFERENCES dbo.DispatchDeliveryPayments(DispatchDeliveryPaymentId),
    CONSTRAINT [FK_SalesReturnSettlements_BankAccount] FOREIGN KEY ([BankAccountId]) REFERENCES [accounting].[BankAccounts] ([BankAccountId]),
    CONSTRAINT [CK_SalesReturnSettlements_Type] CHECK
      (([SettlementType]=N'Refund' AND [MethodCode] IN(N'Cash',N'Transfer',N'DebitCard',N'CreditCard')
          AND (([MethodCode]=N'Cash' AND [BankAccountId] IS NULL AND [OriginalDispatchPaymentId] IS NULL)
               OR ([MethodCode]=N'Transfer' AND [OriginalDispatchPaymentId] IS NULL
                   AND NOT ([OriginalPaymentNumber] IS NOT NULL AND [BankAccountId] IS NOT NULL))
               OR ([MethodCode] IN(N'DebitCard',N'CreditCard')
                   AND (([OriginalPaymentNumber] IS NOT NULL AND [OriginalDispatchPaymentId] IS NULL)
                     OR ([OriginalPaymentNumber] IS NULL AND [OriginalDispatchPaymentId] IS NOT NULL)) AND [BankAccountId] IS NULL))
          AND (([MethodCode] IN(N'DebitCard',N'CreditCard')
                AND ((NULLIF(LTRIM(RTRIM([CardFranchiseCode])),N'') IS NOT NULL
                      AND NULLIF(LTRIM(RTRIM([ApprovalNumber])),N'') IS NOT NULL)
                     OR ([CardFranchiseCode] IS NULL AND [ApprovalNumber] IS NULL)))
               OR ([MethodCode] NOT IN(N'DebitCard',N'CreditCard')
                   AND [CardFranchiseCode] IS NULL AND [ApprovalNumber] IS NULL))) OR
       ([SettlementType]=N'CustomerCredit' AND [MethodCode] IS NULL AND [OriginalDispatchPaymentId] IS NULL AND [OriginalPaymentNumber] IS NULL
          AND [CardFranchiseCode] IS NULL AND [ApprovalNumber] IS NULL AND [BankAccountId] IS NULL) OR
       ([SettlementType]=N'ReverseUncollected' AND [MethodCode] IS NULL AND [OriginalDispatchPaymentId] IS NULL AND [OriginalPaymentNumber] IS NOT NULL
          AND [CardFranchiseCode] IS NULL AND [ApprovalNumber] IS NULL AND [BankAccountId] IS NULL)),
    CONSTRAINT [CK_SalesReturnSettlements_Amount] CHECK ([Amount]>0)
);
GO

CREATE INDEX [IX_SalesReturnSettlements_OriginalPayment]
  ON [dbo].[SalesReturnSettlements] ([OriginalDocumentId],[OriginalPaymentNumber])
  INCLUDE ([SettlementType],[Amount]);
GO

CREATE TABLE [dbo].[CustomerCredits]
(
    [CustomerCreditId] UNIQUEIDENTIFIER NOT NULL,
    [BusinessId] UNIQUEIDENTIFIER NOT NULL,
    [CustomerId] UNIQUEIDENTIFIER NULL,
    [SourceReturnId] UNIQUEIDENTIFIER NULL,
    [OriginalAmount] DECIMAL(19,4) NOT NULL,
    [AvailableAmount] DECIMAL(19,4) NOT NULL,
    [Status] NVARCHAR(16) NOT NULL,
    [CreatedAt] DATETIMEOFFSET(7) NOT NULL,
    [RowVersion] ROWVERSION NOT NULL,
    [PartyId] UNIQUEIDENTIFIER NULL,
    [PartySiteId] UNIQUEIDENTIFIER NULL,
    [SourceDocumentId] UNIQUEIDENTIFIER NULL,
    [SourceDocumentType] NVARCHAR(64) NULL,
    [SourceLineId] UNIQUEIDENTIFIER NULL,
    [CreditNature] NVARCHAR(16) NULL,
    [CurrencyCode] CHAR(3) NULL,
    [OpeningEntryId] UNIQUEIDENTIFIER NULL,
    [OpeningEntryLineNumber] INT NULL,
    CONSTRAINT [PK_CustomerCredits] PRIMARY KEY CLUSTERED ([CustomerCreditId]),
    CONSTRAINT [FK_CustomerCredits_Businesses] FOREIGN KEY ([BusinessId]) REFERENCES [dbo].[Businesses] ([BusinessId]),
    CONSTRAINT [FK_CustomerCredits_Customers] FOREIGN KEY ([CustomerId]) REFERENCES [dbo].[Customers] ([CustomerId]),
    CONSTRAINT [FK_CustomerCredits_Return] FOREIGN KEY ([SourceReturnId]) REFERENCES [dbo].[SalesReturns] ([ReturnId]),
    CONSTRAINT [FK_CustomerCredits_Party] FOREIGN KEY ([PartyId]) REFERENCES [dbo].[Parties]([PartyId]),
    CONSTRAINT [FK_CustomerCredits_Site] FOREIGN KEY ([PartySiteId]) REFERENCES [dbo].[PartySites]([PartySiteId]),
    CONSTRAINT [FK_CustomerCredits_OpeningEntryLine] FOREIGN KEY ([OpeningEntryId],[OpeningEntryLineNumber]) REFERENCES [dbo].[AccountingEntryLines]([EntryId],[LineNumber]),
    CONSTRAINT [CK_CustomerCredits_OpeningEntryLine] CHECK (([OpeningEntryId] IS NULL AND [OpeningEntryLineNumber] IS NULL)
      OR ([OpeningEntryId] IS NOT NULL AND [OpeningEntryLineNumber] IS NOT NULL)),
    CONSTRAINT [CK_CustomerCredits_Nature] CHECK ([CreditNature] IN(N'Credit',N'Advance')),
    CONSTRAINT [CK_CustomerCredits_Party] CHECK (([CustomerId] IS NOT NULL AND [PartyId] IS NULL)
      OR ([CustomerId] IS NULL AND [PartyId] IS NOT NULL AND [PartySiteId] IS NULL AND [SourceReturnId] IS NULL)),
    CONSTRAINT [CK_CustomerCredits_Source] CHECK (
      ([SourceReturnId] IS NOT NULL AND [SourceDocumentId] IS NULL AND [SourceDocumentType] IS NULL AND [SourceLineId] IS NULL)
      OR ([SourceReturnId] IS NULL AND [SourceDocumentId] IS NOT NULL AND [SourceDocumentType] IS NOT NULL
        AND [SourceDocumentType] IN(N'ManualAccountingVoucher',N'AccountingOpeningBalance') AND [SourceLineId] IS NOT NULL
        AND [SourceLineId]<>'00000000-0000-0000-0000-000000000000')),
    CONSTRAINT [CK_CustomerCredits_Amounts] CHECK
      ([OriginalAmount]>0 AND [AvailableAmount]>=0 AND [AvailableAmount]<=[OriginalAmount]),
    CONSTRAINT [CK_CustomerCredits_Status] CHECK ([Status] IN (N'Open',N'Applied',N'Exhausted'))
);
GO
CREATE INDEX [IX_CustomerCredits_Business_Customer_Status]
  ON [dbo].[CustomerCredits] ([BusinessId],[CustomerId],[Status]);
GO
CREATE UNIQUE INDEX [UQ_CustomerCredits_SourceReturn] ON [dbo].[CustomerCredits]([SourceReturnId]) WHERE [SourceReturnId] IS NOT NULL;
GO
CREATE UNIQUE INDEX [UX_CustomerCredits_SourceDocument] ON [dbo].[CustomerCredits]([SourceDocumentId],[SourceDocumentType],[SourceLineId]) WHERE [SourceDocumentId] IS NOT NULL;
GO
CREATE INDEX [IX_CustomerCredits_Business_Party] ON [dbo].[CustomerCredits]([BusinessId],[PartyId],[Status]) WHERE [PartyId] IS NOT NULL;
GO

CREATE TABLE [dbo].[CustomerCreditTransactions]
(
    [CustomerCreditTransactionId] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
    [CustomerCreditId] UNIQUEIDENTIFIER NOT NULL REFERENCES [dbo].[CustomerCredits]([CustomerCreditId]),
    [TransactionType] NVARCHAR(24) NOT NULL,
    [Amount] DECIMAL(19,4) NOT NULL,
    [SourceDocumentId] UNIQUEIDENTIFIER NOT NULL,
    [SourceDocumentType] NVARCHAR(64) NOT NULL,
    [SourceLineId] UNIQUEIDENTIFIER NULL,
    [AppliedPositionTransactionId] UNIQUEIDENTIFIER NULL REFERENCES [dbo].[ReceivableTransactions]([ReceivableTransactionId]),
    [ReversesTransactionId] UNIQUEIDENTIFIER NULL REFERENCES [dbo].[CustomerCreditTransactions]([CustomerCreditTransactionId]),
    [OccurredAt] DATETIMEOFFSET(7) NOT NULL,
    [CreatedAt] DATETIMEOFFSET(7) NOT NULL,
    CONSTRAINT [FK_CustomerCreditTransactions_SourceJob] FOREIGN KEY ([SourceDocumentId],[SourceDocumentType])
      REFERENCES [dbo].[AccountingPostingJobs]([SourceDocumentId],[SourceDocumentType]),
    CONSTRAINT [UQ_CustomerCreditTransactions_Source] UNIQUE ([CustomerCreditId],[SourceDocumentId],[SourceDocumentType],[SourceLineId],[TransactionType],[AppliedPositionTransactionId]),
    CONSTRAINT [CK_CustomerCreditTransactions_Type] CHECK (([TransactionType]=N'Opening' AND [AppliedPositionTransactionId] IS NULL AND [ReversesTransactionId] IS NULL)
      OR ([TransactionType]=N'Application' AND [AppliedPositionTransactionId] IS NOT NULL AND [ReversesTransactionId] IS NULL AND [SourceLineId] IS NOT NULL AND [SourceDocumentType]=N'ManualAccountingVoucher')
      OR ([TransactionType]=N'Unapplication' AND [AppliedPositionTransactionId] IS NOT NULL AND [ReversesTransactionId] IS NOT NULL AND [SourceLineId] IS NOT NULL AND [SourceDocumentType]=N'ManualAccountingVoucher')),
    CONSTRAINT [CK_CustomerCreditTransactions_Amount] CHECK ([Amount]>0),
    CONSTRAINT [CK_CustomerCreditTransactions_Line] CHECK ([SourceLineId] IS NULL OR [SourceLineId]<>'00000000-0000-0000-0000-000000000000')
);
GO
CREATE UNIQUE INDEX [UX_CustomerCreditTransactions_Opening] ON [dbo].[CustomerCreditTransactions]([CustomerCreditId]) WHERE [TransactionType]=N'Opening';
GO
CREATE UNIQUE INDEX [UX_CustomerCreditTransactions_PositionTransaction] ON [dbo].[CustomerCreditTransactions]([AppliedPositionTransactionId]) WHERE [AppliedPositionTransactionId] IS NOT NULL;
GO
CREATE INDEX [IX_CustomerCreditTransactions_Source] ON [dbo].[CustomerCreditTransactions]([SourceDocumentId],[SourceDocumentType]) INCLUDE([CustomerCreditId],[Amount],[SourceLineId]);
GO
