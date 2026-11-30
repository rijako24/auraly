CREATE TABLE [sales].[RestaurantDigitalMenus]
(
    [BusinessId] UNIQUEIDENTIFIER NOT NULL,
    [TenantId] UNIQUEIDENTIFIER NOT NULL,
    [PublicCode] CHAR(32) NOT NULL,
    [MenuSourceBusinessId] UNIQUEIDENTIFIER NULL,
    [Title] NVARCHAR(100) NULL,
    [Introduction] NVARCHAR(500) NULL,
    [CoverMediaRef] NVARCHAR(128) NULL,
    [IsPublished] BIT NOT NULL CONSTRAINT [DF_RestaurantDigitalMenus_IsPublished] DEFAULT 0,
    [AcceptPickupOrders] BIT NOT NULL CONSTRAINT [DF_RestaurantDigitalMenus_AcceptPickupOrders] DEFAULT 0,
    [AcceptDeliveryOrders] BIT NOT NULL CONSTRAINT [DF_RestaurantDigitalMenus_AcceptDeliveryOrders] DEFAULT 0,
    [CreatedAt] DATETIMEOFFSET(7) NOT NULL,
    [UpdatedAt] DATETIMEOFFSET(7) NOT NULL,
    [RowVersion] ROWVERSION NOT NULL,
    CONSTRAINT [PK_RestaurantDigitalMenus] PRIMARY KEY ([BusinessId]),
    CONSTRAINT [UQ_RestaurantDigitalMenus_Business_Tenant] UNIQUE ([BusinessId],[TenantId]),
    CONSTRAINT [UQ_RestaurantDigitalMenus_PublicCode] UNIQUE ([PublicCode]),
    CONSTRAINT [FK_RestaurantDigitalMenus_Business] FOREIGN KEY ([BusinessId],[TenantId])
        REFERENCES [dbo].[Businesses] ([BusinessId],[TenantId]),
    CONSTRAINT [FK_RestaurantDigitalMenus_Source] FOREIGN KEY ([MenuSourceBusinessId],[TenantId])
        REFERENCES [sales].[RestaurantDigitalMenus] ([BusinessId],[TenantId]),
    CONSTRAINT [CK_RestaurantDigitalMenus_Content] CHECK (
        ([MenuSourceBusinessId] IS NULL AND [Title] IS NOT NULL AND LEN(TRIM([Title]))>0)
        OR ([MenuSourceBusinessId] IS NOT NULL AND [MenuSourceBusinessId]<>[BusinessId]
            AND [Title] IS NULL AND [Introduction] IS NULL AND [CoverMediaRef] IS NULL
            AND [AcceptPickupOrders]=0 AND [AcceptDeliveryOrders]=0))
);
GO
CREATE INDEX [IX_RestaurantDigitalMenus_Tenant_Source] ON [sales].[RestaurantDigitalMenus]
    ([TenantId],[MenuSourceBusinessId],[IsPublished]);
GO
