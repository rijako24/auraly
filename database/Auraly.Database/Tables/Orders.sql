CREATE TABLE [dbo].[Orders] (
    [OrderId] UNIQUEIDENTIFIER NOT NULL PRIMARY KEY DEFAULT NEWID(),
    [BusinessId] UNIQUEIDENTIFIER NOT NULL,
    [AgentId] UNIQUEIDENTIFIER NULL,
    [ConversationId] UNIQUEIDENTIFIER NULL,
    [IntegrationConnectionId] UNIQUEIDENTIFIER NULL,
    [CommerceWarehouseCode] NVARCHAR(100) NULL,
    [PaymentTransactionId] UNIQUEIDENTIFIER NULL,
    [CustomerId] UNIQUEIDENTIFIER NULL,
    [WarehouseId] UNIQUEIDENTIFIER NULL,
    [CostCenterId] UNIQUEIDENTIFIER NULL CONSTRAINT [FK_Orders_CostCenter] REFERENCES [dbo].[AccountingCostCenters]([CostCenterId]),
    [OrdersWarehouseId] UNIQUEIDENTIFIER NULL,
    [ReservationTransferId] UNIQUEIDENTIFIER NULL,
    [ReleaseTransferId] UNIQUEIDENTIFIER NULL,
    [SellerId] UNIQUEIDENTIFIER NULL,
    [RouteId] UNIQUEIDENTIFIER NULL,
    [RouteStopId] UNIQUEIDENTIFIER NULL,
    [PartySiteId] UNIQUEIDENTIFIER NULL,
    [CapturedByUserId] UNIQUEIDENTIFIER NULL,
    [CapturedOffline] BIT NOT NULL CONSTRAINT [DF_Orders_CapturedOffline] DEFAULT (0),
    [RequiresStockReview] BIT NOT NULL CONSTRAINT [DF_Orders_RequiresStockReview] DEFAULT (0),
    [Source] INT NOT NULL DEFAULT 0,
    [FulfillmentMode] INT NOT NULL DEFAULT 0,
    [Status] INT NOT NULL DEFAULT 0,
    [CustomerNameSnapshot] NVARCHAR(150) NULL,
    [CustomerEmailSnapshot] NVARCHAR(200) NULL,
    [CustomerPhoneSnapshot] NVARCHAR(50) NULL,
    [CustomerDocumentSnapshot] NVARCHAR(80) NULL,
    [DeliveryAddressSnapshot] NVARCHAR(500) NULL,
    [Notes] NVARCHAR(MAX) NULL,
    [Currency] NVARCHAR(10) NOT NULL DEFAULT N'COP',
    [Subtotal] DECIMAL(18, 2) NOT NULL DEFAULT 0,
    [DiscountTotal] DECIMAL(18, 2) NOT NULL DEFAULT 0,
    [TaxTotal] DECIMAL(18, 2) NOT NULL DEFAULT 0,

    [Total] DECIMAL(18, 2) NOT NULL DEFAULT 0,
    [CustomerConfirmed] BIT NOT NULL DEFAULT 0,
    [ExternalOrderId] NVARCHAR(300) NULL,
    [ExternalDocumentNumber] NVARCHAR(300) NULL,
    [ExternalStatus] NVARCHAR(100) NULL,
    [IdempotencyKey] NVARCHAR(200) NULL,
    [CustomAttributesJson] NVARCHAR(MAX) NULL,
    [RestaurantOrderMode] VARCHAR(8) NULL,
    [PublicOrderRequestHash] BINARY(32) NULL,
    [PublicOrderWhatsAppNumber] VARCHAR(16) NULL,
    [CreatedAt] DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
    [UpdatedAt] DATETIME2 NULL,
    [RowVersion] ROWVERSION NOT NULL,
    CONSTRAINT [FK_Orders_Businesses] FOREIGN KEY ([BusinessId])
        REFERENCES [dbo].[Businesses] ([BusinessId])
        ON DELETE NO ACTION,
    CONSTRAINT [FK_Orders_Agents] FOREIGN KEY ([AgentId])
        REFERENCES [dbo].[Agents] ([AgentId])
        ON DELETE SET NULL,
    CONSTRAINT [FK_Orders_Conversations] FOREIGN KEY ([ConversationId])
        REFERENCES [dbo].[Conversations] ([ConversationId])
        ON DELETE SET NULL,
    CONSTRAINT [FK_Orders_IntegrationConnections] FOREIGN KEY ([IntegrationConnectionId])
        REFERENCES [dbo].[IntegrationConnections] ([IntegrationConnectionId])
        ON DELETE NO ACTION,
    CONSTRAINT [FK_Orders_PaymentTransactions] FOREIGN KEY ([PaymentTransactionId])
        REFERENCES [dbo].[PaymentTransactions] ([PaymentTransactionId])
        ON DELETE NO ACTION,
    CONSTRAINT [FK_Orders_Customers] FOREIGN KEY ([CustomerId])
        REFERENCES [dbo].[Customers] ([CustomerId])
        ON DELETE NO ACTION,
    CONSTRAINT [FK_Orders_Warehouses] FOREIGN KEY ([WarehouseId]) REFERENCES [dbo].[Warehouses] ([WarehouseId]),
    CONSTRAINT [FK_Orders_OrdersWarehouse] FOREIGN KEY ([OrdersWarehouseId]) REFERENCES [dbo].[Warehouses] ([WarehouseId]),
    CONSTRAINT [FK_Orders_ReleaseTransfer] FOREIGN KEY ([ReleaseTransferId]) REFERENCES [dbo].[InventoryOperations] ([InventoryOperationId]),
    CONSTRAINT [FK_Orders_Seller] FOREIGN KEY ([SellerId]) REFERENCES [dbo].[CommerceSellers] ([SellerId]),
    CONSTRAINT [FK_Orders_Route] FOREIGN KEY ([RouteId]) REFERENCES [dbo].[SalesRoutes] ([RouteId]),
    CONSTRAINT [FK_Orders_RouteStop] FOREIGN KEY ([RouteStopId]) REFERENCES [dbo].[SalesRouteStops] ([RouteStopId]),
    CONSTRAINT [FK_Orders_PartySite] FOREIGN KEY ([PartySiteId]) REFERENCES [dbo].[PartySites] ([PartySiteId]),
    CONSTRAINT [FK_Orders_CapturedBy] FOREIGN KEY ([CapturedByUserId]) REFERENCES [dbo].[AppUsers] ([UserId]),
    CONSTRAINT [CK_Orders_Source] CHECK ([Source] IN (0, 1, 2, 3)),
    CONSTRAINT [CK_Orders_FulfillmentMode] CHECK ([FulfillmentMode] IN (0, 1)),
    CONSTRAINT [UQ_Orders_Business_Id] UNIQUE ([BusinessId],[OrderId]),
    CONSTRAINT [CK_Orders_Status] CHECK ([Status] IN (0, 1, 2, 3, 4, 5, 6, 7, 8, 91)),
    CONSTRAINT [CK_Orders_PublicRestaurantOrder] CHECK (
        ([Source] = 3 AND [RestaurantOrderMode] IS NOT NULL AND [RestaurantOrderMode] IN ('Pickup', 'Delivery')
         AND [PublicOrderRequestHash] IS NOT NULL AND [PublicOrderWhatsAppNumber] IS NOT NULL
         AND [IdempotencyKey] IS NOT NULL AND [WarehouseId] IS NOT NULL AND [OrdersWarehouseId] IS NOT NULL)
        OR ([Source] <> 3 AND [Status] <> 8 AND [RestaurantOrderMode] IS NULL
            AND [PublicOrderRequestHash] IS NULL AND [PublicOrderWhatsAppNumber] IS NULL)),
    CONSTRAINT [CK_Orders_CustomerSitePair] CHECK (
        ([CustomerId] IS NULL AND [PartySiteId] IS NULL)
        OR ([CustomerId] IS NOT NULL AND [PartySiteId] IS NOT NULL))
);

GO

CREATE INDEX [IX_Orders_BusinessId] ON [dbo].[Orders] ([BusinessId]);
GO
CREATE INDEX [IX_Orders_ConversationId_Status] ON [dbo].[Orders] ([ConversationId], [Status]);
GO
CREATE INDEX [IX_Orders_BusinessId_CreatedAt] ON [dbo].[Orders] ([BusinessId], [CreatedAt]);
GO
CREATE INDEX [IX_Orders_BusinessId_Seller_CreatedAt]
    ON [dbo].[Orders] ([BusinessId], [SellerId], [CreatedAt] DESC)
    INCLUDE ([CustomerId], [RouteId], [Status], [Total])
    WHERE [SellerId] IS NOT NULL;
GO
CREATE INDEX [IX_Orders_BusinessId_Route_CreatedAt]
    ON [dbo].[Orders] ([BusinessId], [RouteId], [CreatedAt] DESC)
    INCLUDE ([SellerId], [CustomerId], [RouteStopId], [Status], [Total])
    WHERE [RouteId] IS NOT NULL;
GO
CREATE INDEX [IX_Orders_BusinessId_Status] ON [dbo].[Orders] ([BusinessId], [Status]);
GO
CREATE INDEX [IX_Orders_BusinessId_CustomerId] ON [dbo].[Orders] ([BusinessId], [CustomerId])
    WHERE [CustomerId] IS NOT NULL;
GO
CREATE INDEX [IX_Orders_BusinessId_ExternalOrderId] ON [dbo].[Orders] ([BusinessId], [ExternalOrderId]);
GO
CREATE UNIQUE INDEX [UX_Orders_PaymentTransactionId]
    ON [dbo].[Orders] ([PaymentTransactionId])
    WHERE [PaymentTransactionId] IS NOT NULL;
GO
CREATE UNIQUE INDEX [UX_Orders_BusinessId_IdempotencyKey]
    ON [dbo].[Orders] ([BusinessId], [IdempotencyKey])
    WHERE [IdempotencyKey] IS NOT NULL;
GO
CREATE UNIQUE INDEX [UX_Orders_BusinessId_ReleaseTransfer]
    ON [dbo].[Orders] ([BusinessId], [ReleaseTransferId])
    WHERE [ReleaseTransferId] IS NOT NULL;
GO

