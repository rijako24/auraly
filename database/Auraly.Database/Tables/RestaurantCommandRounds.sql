CREATE TABLE [sales].[RestaurantCommandRounds]
(
    [RoundId] UNIQUEIDENTIFIER NOT NULL,
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [BusinessId] UNIQUEIDENTIFIER NOT NULL,
    [AccountId] UNIQUEIDENTIFIER NULL,
    [OrderId] UNIQUEIDENTIFIER NULL,
    [CostCenterId] UNIQUEIDENTIFIER NULL,
    [OperationId] UNIQUEIDENTIFIER NOT NULL,
    [ExpectedAccountVersion] BIGINT NULL,
    [SelectedAdditionId] UNIQUEIDENTIFIER NULL,
    [SentByUserId] UNIQUEIDENTIFIER NOT NULL,
    [ConnectedUserId] UNIQUEIDENTIFIER NULL,
    [SentAt] DATETIMEOFFSET(7) NOT NULL,
    [ResultJson] NVARCHAR(MAX) NULL,
    CONSTRAINT [PK_RestaurantCommandRounds] PRIMARY KEY ([RoundId]),
    CONSTRAINT [UQ_RestaurantCommandRounds_Business_Id] UNIQUE ([BusinessId],[RoundId]),
    CONSTRAINT [UQ_RestaurantCommandRounds_AccountOrigin] UNIQUE ([BusinessId],[RoundId],[AccountId]),
    CONSTRAINT [UQ_RestaurantCommandRounds_OrderOrigin] UNIQUE ([BusinessId],[RoundId],[OrderId]),
    CONSTRAINT [UQ_RestaurantCommandRounds_Operation] UNIQUE ([BusinessId],[OperationId]),
    CONSTRAINT [FK_RestaurantCommandRounds_Account] FOREIGN KEY ([BusinessId],[AccountId])
        REFERENCES [sales].[RestaurantAccounts] ([BusinessId],[AccountId]),
    CONSTRAINT [FK_RestaurantCommandRounds_Order] FOREIGN KEY ([BusinessId],[OrderId])
        REFERENCES [dbo].[Orders] ([BusinessId],[OrderId]),
    CONSTRAINT [FK_RestaurantCommandRounds_CostCenter] FOREIGN KEY ([TenantId],[CostCenterId])
        REFERENCES [dbo].[AccountingCostCenters] ([TenantId],[CostCenterId]),
    CONSTRAINT [FK_RestaurantCommandRounds_Business] FOREIGN KEY ([BusinessId],[TenantId])
        REFERENCES [dbo].[Businesses] ([BusinessId],[TenantId]),
    CONSTRAINT [FK_RestaurantCommandRounds_Sender] FOREIGN KEY ([SentByUserId],[TenantId])
        REFERENCES [dbo].[AppUsers] ([UserId],[TenantId]),
    CONSTRAINT [FK_RestaurantCommandRounds_Connected] FOREIGN KEY ([ConnectedUserId],[TenantId])
        REFERENCES [dbo].[AppUsers] ([UserId],[TenantId]),
    CONSTRAINT [CK_RestaurantCommandRounds_Origin] CHECK (
        ([AccountId] IS NOT NULL AND [OrderId] IS NULL AND [ExpectedAccountVersion] IS NOT NULL AND [ExpectedAccountVersion]>0)
        OR ([AccountId] IS NULL AND [OrderId] IS NOT NULL AND [ExpectedAccountVersion] IS NULL AND [SelectedAdditionId] IS NULL))
);
GO
CREATE INDEX [IX_RestaurantCommandRounds_Account]
    ON [sales].[RestaurantCommandRounds] ([AccountId],[SentAt] DESC);
GO
CREATE UNIQUE INDEX [UX_RestaurantCommandRounds_Order] ON [sales].[RestaurantCommandRounds] ([OrderId])
    WHERE [OrderId] IS NOT NULL;
