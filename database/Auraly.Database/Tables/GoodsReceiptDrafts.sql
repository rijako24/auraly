CREATE TABLE [dbo].[GoodsReceiptDrafts]
(
    [GoodsReceiptDraftId] UNIQUEIDENTIFIER NOT NULL,
    [BusinessId] UNIQUEIDENTIFIER NOT NULL,
    [CostEditOfReceiptId] UNIQUEIDENTIFIER NULL,
    [BaseCostRevisionNumber] INT NULL,
    [WarehouseId] UNIQUEIDENTIFIER NULL,
    [CostCenterId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_GoodsReceiptDrafts_CostCenter] REFERENCES [dbo].[AccountingCostCenters]([CostCenterId]),
    [SupplierId] UNIQUEIDENTIFIER NULL,
    [PartySiteId] UNIQUEIDENTIFIER NULL,
    [PurchaseOrderId] UNIQUEIDENTIFIER NULL,
    [PurchaseOrderAmendment] INT NULL,
    [PurchaseEvidenceType] NVARCHAR(40) NULL,
    [SupplierInvoiceNumber] NVARCHAR(80) NULL,
    [SupplierInvoiceDate] DATETIMEOFFSET(7) NULL,
    [ReceivedAt] DATETIMEOFFSET(7) NOT NULL,
    [CreatesPayable] BIT NOT NULL,
    [DueDate] DATETIMEOFFSET(7) NULL,
    [CurrencyCode] CHAR(3) NOT NULL,
    [ExchangeRate] DECIMAL(19,8) NOT NULL CONSTRAINT [DF_GoodsReceiptDrafts_ExchangeRate] DEFAULT 1,
    [ExchangeRateDate] DATE NULL,
    [ExchangeRateSource] NVARCHAR(64) NOT NULL CONSTRAINT [DF_GoodsReceiptDrafts_ExchangeRateSource] DEFAULT N'FunctionalCurrency',
    [AdditionalCostsJson] NVARCHAR(MAX) NULL,
    [FinancialDiscountJson] NVARCHAR(MAX) NULL,
    [WithholdingConceptCode] NVARCHAR(32) NULL,
    [WithholdingAdjustmentsJson] NVARCHAR(MAX) NULL,
    [Notes] NVARCHAR(1000) NULL,
    [NetAmount] DECIMAL(19,4) NOT NULL,
    [TaxAmount] DECIMAL(19,4) NOT NULL,
    [GrandTotal] DECIMAL(19,4) NOT NULL,
    [CreatedByUserId] UNIQUEIDENTIFIER NOT NULL,
    [UpdatedByUserId] UNIQUEIDENTIFIER NOT NULL,
    [CreatedAt] DATETIMEOFFSET(7) NOT NULL,
    [UpdatedAt] DATETIMEOFFSET(7) NOT NULL,
    [RowVersion] ROWVERSION NOT NULL,
    [ReferencedCostsJson] NVARCHAR(MAX) NULL,
    CONSTRAINT [PK_GoodsReceiptDrafts] PRIMARY KEY CLUSTERED ([GoodsReceiptDraftId]),
    CONSTRAINT [FK_GoodsReceiptDrafts_Businesses] FOREIGN KEY ([BusinessId]) REFERENCES [dbo].[Businesses] ([BusinessId]),
    CONSTRAINT [FK_GoodsReceiptDrafts_CostEditReceipt] FOREIGN KEY ([CostEditOfReceiptId]) REFERENCES [dbo].[GoodsReceipts] ([GoodsReceiptId]),
    CONSTRAINT [FK_GoodsReceiptDrafts_Warehouses] FOREIGN KEY ([WarehouseId]) REFERENCES [dbo].[Warehouses] ([WarehouseId]),
    CONSTRAINT [FK_GoodsReceiptDrafts_Suppliers] FOREIGN KEY ([SupplierId]) REFERENCES [dbo].[Suppliers] ([SupplierId]),
    CONSTRAINT [FK_GoodsReceiptDrafts_PartySite] FOREIGN KEY ([PartySiteId]) REFERENCES [dbo].[PartySites] ([PartySiteId]),
    CONSTRAINT [FK_GoodsReceiptDrafts_PurchaseOrder] FOREIGN KEY ([PurchaseOrderId]) REFERENCES [purchasing].[PurchaseOrders] ([PurchaseOrderId]),
    CONSTRAINT [CK_GoodsReceiptDrafts_Amounts] CHECK ([NetAmount] >= 0 AND [TaxAmount] >= 0 AND [GrandTotal] = [NetAmount] + [TaxAmount]),
    CONSTRAINT [CK_GoodsReceiptDrafts_CostEdit] CHECK (([CostEditOfReceiptId] IS NULL AND [BaseCostRevisionNumber] IS NULL) OR ([CostEditOfReceiptId] IS NOT NULL AND [BaseCostRevisionNumber] IS NOT NULL AND [BaseCostRevisionNumber]>=0)),
    CONSTRAINT [CK_GoodsReceiptDrafts_Payable] CHECK (([CreatesPayable] = 0) OR ([DueDate] IS NOT NULL)),
    CONSTRAINT [CK_GoodsReceiptDrafts_PurchaseEvidenceType] CHECK ([PurchaseEvidenceType] IS NULL OR [PurchaseEvidenceType] IN
      (N'SupplierElectronicInvoice',N'BuyerElectronicSupportDocument',N'InternalReceiptVoucher',N'ForeignCommercialInvoice')),
    CONSTRAINT [CK_GoodsReceiptDrafts_ReferencedCostsJson] CHECK ([ReferencedCostsJson] IS NULL OR ISJSON([ReferencedCostsJson])=1),
    CONSTRAINT [CK_GoodsReceiptDrafts_AdditionalCostsJson] CHECK ([AdditionalCostsJson] IS NULL OR ISJSON([AdditionalCostsJson])=1),
    CONSTRAINT [CK_GoodsReceiptDrafts_FinancialDiscountJson] CHECK ([FinancialDiscountJson] IS NULL OR ISJSON([FinancialDiscountJson])=1),
    CONSTRAINT [CK_GoodsReceiptDrafts_WithholdingAdjustmentsJson] CHECK ([WithholdingAdjustmentsJson] IS NULL OR ISJSON([WithholdingAdjustmentsJson])=1)
);
GO
CREATE INDEX [IX_GoodsReceiptDrafts_Business_Updated]
    ON [dbo].[GoodsReceiptDrafts] ([BusinessId], [UpdatedAt] DESC)
    INCLUDE ([SupplierId], [WarehouseId], [GrandTotal]);
GO
CREATE UNIQUE INDEX [UX_GoodsReceiptDrafts_CostEditReceipt]
    ON [dbo].[GoodsReceiptDrafts] ([BusinessId], [CostEditOfReceiptId])
    WHERE [CostEditOfReceiptId] IS NOT NULL;
GO
CREATE INDEX [IX_GoodsReceiptDrafts_PurchaseOrder]
    ON [dbo].[GoodsReceiptDrafts] ([PurchaseOrderId],[BusinessId])
    WHERE [PurchaseOrderId] IS NOT NULL;
GO

CREATE TABLE [dbo].[GoodsReceiptDraftLines]
(
    [GoodsReceiptDraftId] UNIQUEIDENTIFIER NOT NULL,
    [LineNumber] INT NOT NULL,
    [ProductId] UNIQUEIDENTIFIER NOT NULL,
    [PurchaseOrderLineId] UNIQUEIDENTIFIER NULL,
    [OverReceiptReason] NVARCHAR(500) NULL,
    [DescriptionSnapshot] NVARCHAR(250) NOT NULL,
    [Quantity] DECIMAL(19,6) NOT NULL,
    [PresentationNameSnapshot] NVARCHAR(80) NOT NULL CONSTRAINT [DF_GoodsReceiptDraftLines_PresentationName] DEFAULT N'Unidad',
    [PresentationQuantity] DECIMAL(19,6) NOT NULL CONSTRAINT [DF_GoodsReceiptDraftLines_PresentationQuantity] DEFAULT 1,
    [UnitsPerPresentation] DECIMAL(19,6) NOT NULL CONSTRAINT [DF_GoodsReceiptDraftLines_UnitsPerPresentation] DEFAULT 1,
    [UnitCost] DECIMAL(19,6) NOT NULL,
    [DiscountAmount] DECIMAL(19,4) NOT NULL,
    [TaxCode] NVARCHAR(32) NOT NULL,
    [TaxRate] DECIMAL(9,6) NOT NULL,
    [TaxTreatment] NVARCHAR(32) NOT NULL,
    [NetAmount] DECIMAL(19,4) NOT NULL,
    [TaxAmount] DECIMAL(19,4) NOT NULL,
    [LineTotal] DECIMAL(19,4) NOT NULL,
    [TotalGrossWeightKg] DECIMAL(19,6) NULL,
    [TotalVolumeM3] DECIMAL(19,6) NULL,
    [CommercialDiscountPercent] DECIMAL(9,6) NULL,
    CONSTRAINT [PK_GoodsReceiptDraftLines] PRIMARY KEY CLUSTERED ([GoodsReceiptDraftId], [LineNumber]),
    CONSTRAINT [FK_GoodsReceiptDraftLines_Drafts] FOREIGN KEY ([GoodsReceiptDraftId]) REFERENCES [dbo].[GoodsReceiptDrafts] ([GoodsReceiptDraftId]) ON DELETE CASCADE,
    CONSTRAINT [FK_GoodsReceiptDraftLines_Products] FOREIGN KEY ([ProductId]) REFERENCES [dbo].[Products] ([ProductId]),
    CONSTRAINT [FK_GoodsReceiptDraftLines_PurchaseOrderLine] FOREIGN KEY ([PurchaseOrderLineId]) REFERENCES [purchasing].[PurchaseOrderLines] ([LineId]),
    CONSTRAINT [CK_GoodsReceiptDraftLines_Quantity] CHECK ([Quantity] > 0),
    CONSTRAINT [CK_GoodsReceiptDraftLines_Costs] CHECK ([UnitCost] >= 0 AND [DiscountAmount] >= 0),
    CONSTRAINT [CK_GoodsReceiptDraftLines_CommercialDiscount] CHECK ([CommercialDiscountPercent] IS NULL OR [CommercialDiscountPercent] BETWEEN 0 AND 100),
    CONSTRAINT [CK_GoodsReceiptDraftLines_Tax] CHECK ([TaxRate] BETWEEN 0 AND 100),
    CONSTRAINT [CK_GoodsReceiptDraftLines_Treatment] CHECK ([TaxTreatment] IN (N'DeductibleInputVat',N'CapitalizedCost',N'NotApplicable')),
    CONSTRAINT [CK_GoodsReceiptDraftLines_Presentation] CHECK ([PresentationQuantity] > 0 AND [UnitsPerPresentation] > 0 AND [Quantity] = [PresentationQuantity] * [UnitsPerPresentation]),
    CONSTRAINT [CK_GoodsReceiptDraftLines_Amounts] CHECK ([NetAmount] >= 0 AND [TaxAmount] >= 0 AND [LineTotal] = [NetAmount] + [TaxAmount])
);
GO
CREATE INDEX [IX_GoodsReceiptDraftLines_Product]
    ON [dbo].[GoodsReceiptDraftLines] ([ProductId], [GoodsReceiptDraftId]);
GO
