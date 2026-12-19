CREATE TABLE [dbo].[PosSynchronizationOutboxMessages]
(
    [NotificationId] UNIQUEIDENTIFIER NOT NULL,
    [BusinessId] UNIQUEIDENTIFIER NOT NULL,
    [Stream] NVARCHAR(32) NOT NULL,
    [AvailableThroughCursor] BIGINT NOT NULL,
    [OccurredAt] DATETIMEOFFSET(7) NOT NULL,
    [EntityType] NVARCHAR(32) NULL,
    [EntityId] UNIQUEIDENTIFIER NULL,
    [ChangeKind] NVARCHAR(16) NULL,
    [TargetDeviceId] UNIQUEIDENTIFIER NULL,
    [PublishedAt] DATETIMEOFFSET(7) NULL,
    [AttemptCount] INT NOT NULL CONSTRAINT [DF_PosSynchronizationOutboxMessages_AttemptCount] DEFAULT (0),
    [LastAttemptAt] DATETIMEOFFSET(7) NULL,
    [LastError] NVARCHAR(1000) NULL,
    [RowVersion] ROWVERSION NOT NULL,
    CONSTRAINT [PK_PosSynchronizationOutboxMessages]
        PRIMARY KEY CLUSTERED ([NotificationId]),
    CONSTRAINT [FK_PosSynchronizationOutboxMessages_Business]
        FOREIGN KEY ([BusinessId]) REFERENCES [dbo].[Businesses] ([BusinessId]),
    CONSTRAINT [UQ_PosSynchronizationOutboxMessages_StreamCursor]
        UNIQUE ([BusinessId], [Stream], [AvailableThroughCursor]),
    CONSTRAINT [CK_PosSynchronizationOutboxMessages_Stream]
        CHECK ([Stream] IN
            (N'Catalog', N'Customers', N'Sellers', N'Security', N'FiscalStatus', N'FiscalProvisioning', N'Approvals', N'Configuration', N'DeviceEnrollment', N'RestaurantCommands', N'RestaurantCommandPrint', N'OrderClaims', N'GoodsReceipts', N'ManualVouchers')),
    CONSTRAINT [CK_PosSynchronizationOutboxMessages_Cursor]
        CHECK ([AvailableThroughCursor] >= 0),
    CONSTRAINT [CK_PosSynchronizationOutboxMessages_ChangeKind]
        CHECK ([ChangeKind] IS NULL OR [ChangeKind] IN (N'Upsert',N'Tombstone'))
);
GO

CREATE INDEX [IX_PosSynchronizationOutboxMessages_Pending]
    ON [dbo].[PosSynchronizationOutboxMessages]
        ([BusinessId], [Stream], [PublishedAt], [AvailableThroughCursor]);
GO

CREATE INDEX [IX_PosSynchronizationOutboxMessages_Changes]
    ON [dbo].[PosSynchronizationOutboxMessages]
        ([BusinessId], [Stream], [AvailableThroughCursor])
    INCLUDE ([EntityType], [EntityId], [ChangeKind]);
GO
