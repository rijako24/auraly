CREATE TABLE [dbo].[DocumentSeries]
(
    [DocumentSeriesId] UNIQUEIDENTIFIER NOT NULL,
    [BusinessId] UNIQUEIDENTIFIER NOT NULL,
    [DeviceId] UNIQUEIDENTIFIER NULL,
    [DocumentType] NVARCHAR(32) NOT NULL,
    [Prefix] NVARCHAR(8) NOT NULL,
    [SeriesCode] NVARCHAR(16) NOT NULL,
    [Padding] TINYINT NOT NULL,
    [RangeStart] BIGINT NOT NULL,
    [RangeEnd] BIGINT NOT NULL,
    [IsOfflineCapable] BIT NOT NULL,
    [IsActive] BIT NOT NULL,
    [CreatedAt] DATETIMEOFFSET(7) NOT NULL,
    [OrderSeriesTenantId] UNIQUEIDENTIFIER NULL,
    CONSTRAINT [PK_DocumentSeries] PRIMARY KEY CLUSTERED ([DocumentSeriesId]),
    CONSTRAINT [FK_DocumentSeries_Businesses] FOREIGN KEY ([BusinessId])
        REFERENCES [dbo].[Businesses] ([BusinessId]),
    CONSTRAINT [FK_DocumentSeries_EnrolledDevices] FOREIGN KEY ([DeviceId])
        REFERENCES [dbo].[EnrolledDevices] ([DeviceId]),
    CONSTRAINT [FK_DocumentSeries_OrderSeriesBusiness] FOREIGN KEY ([BusinessId], [OrderSeriesTenantId])
        REFERENCES [dbo].[Businesses] ([BusinessId], [TenantId]),
    CONSTRAINT [UQ_DocumentSeries_Business_Type_Code]
        UNIQUE ([BusinessId], [DocumentType], [Prefix], [SeriesCode]),
    CONSTRAINT [CK_DocumentSeries_Emitter] CHECK (
        ([OrderSeriesTenantId] IS NULL AND [DocumentType]<>N'SalesOrder' AND (
            ([DeviceId] IS NULL AND [IsOfflineCapable]=0 AND ([IsActive]=0 OR [SeriesCode]=N'00'))
            OR ([DeviceId] IS NOT NULL AND [SeriesCode]<>N'00' AND [IsOfflineCapable]=1)))
        OR ([OrderSeriesTenantId] IS NOT NULL AND [DocumentType]=N'SalesOrder' AND [Prefix]=N'PED'
            AND [DeviceId] IS NULL AND [IsOfflineCapable]=0 AND [SeriesCode]<>N'00'
            AND LEN([SeriesCode]) BETWEEN 2 AND 8 AND DATALENGTH([SeriesCode])=2*LEN([SeriesCode])
            AND [SeriesCode] COLLATE Latin1_General_100_BIN2 NOT LIKE N'%[^0-9]%'
            AND (LEN([SeriesCode])=2 OR LEFT([SeriesCode],1)<>N'0'))),
    CONSTRAINT [CK_DocumentSeries_Padding] CHECK ([Padding] = 8),
    CONSTRAINT [CK_DocumentSeries_Range] CHECK ([RangeStart] > 0 AND [RangeEnd] >= [RangeStart] AND [RangeEnd] <= 99999999)
);
GO

CREATE INDEX [IX_DocumentSeries_Business_Type_Active]
    ON [dbo].[DocumentSeries] ([BusinessId], [DocumentType], [IsActive]);
GO

CREATE INDEX [IX_DocumentSeries_Device_Type]
    ON [dbo].[DocumentSeries] ([DeviceId], [DocumentType])
    WHERE [DeviceId] IS NOT NULL;
GO

CREATE UNIQUE INDEX [UX_DocumentSeries_OrderSeriesBusiness]
    ON [dbo].[DocumentSeries] ([BusinessId])
    INCLUDE ([OrderSeriesTenantId])
    WHERE [OrderSeriesTenantId] IS NOT NULL;
GO

CREATE UNIQUE INDEX [UX_DocumentSeries_OrderSeriesTenantCode]
    ON [dbo].[DocumentSeries] ([OrderSeriesTenantId], [SeriesCode])
    WHERE [OrderSeriesTenantId] IS NOT NULL;
GO
