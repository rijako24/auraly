CREATE TABLE [sales].[RestaurantCommandLines]
(
    [CardId] UNIQUEIDENTIFIER NOT NULL,
    [LineId] UNIQUEIDENTIFIER NOT NULL CONSTRAINT [DF_RestaurantCommandLines_LineId] DEFAULT NEWSEQUENTIALID(),
    [AdditionId] UNIQUEIDENTIFIER NULL,
    [AccountId] UNIQUEIDENTIFIER NULL,
    [OrderItemId] UNIQUEIDENTIFIER NULL,
    [OrderId] UNIQUEIDENTIFIER NULL,
    [Quantity] DECIMAL(18,4) NOT NULL,
    [ProductName] NVARCHAR(250) NOT NULL,
    [PreparationNote] NVARCHAR(500) NULL,
    [AddedByUserId] UNIQUEIDENTIFIER NOT NULL,
    [AddedByName] NVARCHAR(201) NOT NULL,
    [AddedAt] DATETIMEOFFSET(7) NOT NULL,
    CONSTRAINT [PK_RestaurantCommandLines] PRIMARY KEY ([CardId],[LineId]),
    CONSTRAINT [FK_RestaurantCommandLines_Card] FOREIGN KEY ([CardId],[AccountId])
        REFERENCES [sales].[RestaurantCommandCards] ([CardId],[AccountId]),
    CONSTRAINT [FK_RestaurantCommandLines_Addition] FOREIGN KEY ([AccountId],[AdditionId])
        REFERENCES [sales].[RestaurantAccountAdditions] ([AccountId],[AdditionId]),
    CONSTRAINT [FK_RestaurantCommandLines_OrderCard] FOREIGN KEY ([CardId],[OrderId])
        REFERENCES [sales].[RestaurantCommandCards] ([CardId],[OrderId]),
    CONSTRAINT [FK_RestaurantCommandLines_OrderItem] FOREIGN KEY ([OrderId],[OrderItemId])
        REFERENCES [dbo].[OrderItems] ([OrderId],[OrderItemId]),
    CONSTRAINT [CK_RestaurantCommandLines_Origin] CHECK (
        ([AccountId] IS NOT NULL AND [AdditionId] IS NOT NULL AND [OrderId] IS NULL AND [OrderItemId] IS NULL)
        OR ([AccountId] IS NULL AND [AdditionId] IS NULL AND [OrderId] IS NOT NULL AND [OrderItemId] IS NOT NULL)),
    CONSTRAINT [CK_RestaurantCommandLines_Quantity] CHECK ([Quantity]>0)
);
GO
CREATE UNIQUE INDEX [UX_RestaurantCommandLines_Addition] ON [sales].[RestaurantCommandLines] ([AdditionId])
    WHERE [AdditionId] IS NOT NULL;
GO
CREATE UNIQUE INDEX [UX_RestaurantCommandLines_OrderItem] ON [sales].[RestaurantCommandLines] ([OrderItemId])
    WHERE [OrderItemId] IS NOT NULL;
