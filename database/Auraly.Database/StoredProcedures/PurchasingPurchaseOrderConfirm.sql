CREATE PROCEDURE [purchasing].[PurchaseOrderConfirm]
    @TenantId UNIQUEIDENTIFIER,
    @BusinessId UNIQUEIDENTIFIER,
    @UserId UNIQUEIDENTIFIER,
    @PurchaseOrderId UNIQUEIDENTIFIER,
    @CostCenterId UNIQUEIDENTIFIER,
    @WarehouseId UNIQUEIDENTIFIER,
    @SupplierId UNIQUEIDENTIFIER,
    @OrderedAt DATETIMEOFFSET(7),
    @ExpectedAt DATETIMEOFFSET(7) = NULL,
    @CurrencyCode CHAR(3),
    @Notes NVARCHAR(1000) = NULL,
    @NetAmount DECIMAL(19,4),
    @TaxAmount DECIMAL(19,4),
    @GrandTotal DECIMAL(19,4),
    @IdempotencyKey NVARCHAR(160),
    @PayloadHash BINARY(32),
    @DraftRowVersion VARBINARY(8) = NULL,
    @LinesJson NVARCHAR(MAX),
    @Now DATETIMEOFFSET(7),
    @AmendmentReason NVARCHAR(500) = NULL
AS
BEGIN
    SET NOCOUNT ON;

    IF NOT EXISTS(SELECT 1 FROM dbo.Businesses WHERE BusinessId=@BusinessId AND TenantId=@TenantId)
        THROW 51200,'Business is outside the tenant.',1;

    DECLARE @ExistingId UNIQUEIDENTIFIER,@ExistingNumber NVARCHAR(40),@ExistingStatus NVARCHAR(24),
        @ExistingHash BINARY(32),@ExistingVersion BINARY(8),@DocumentNumber NVARCHAR(40),
        @Previous NVARCHAR(MAX),@PreviousAmendmentHash VARCHAR(64),@EditBlock NVARCHAR(200);
    SELECT @ExistingId=PurchaseOrderId,@ExistingNumber=DocumentNumber,@ExistingStatus=Status,
        @ExistingHash=PayloadHash,@ExistingVersion=RowVersion
    FROM purchasing.PurchaseOrders WITH(UPDLOCK,HOLDLOCK)
    WHERE BusinessId=@BusinessId AND
        (PurchaseOrderId=@PurchaseOrderId OR (@AmendmentReason IS NULL AND IdempotencyKey=@IdempotencyKey));
    IF @AmendmentReason IS NOT NULL
    BEGIN
        IF @ExistingId IS NULL THROW 51200,N'No se encontró la orden de compra.',1;
        SELECT @PreviousAmendmentHash=JSON_VALUE(NewValues,'$.RequestHash')
        FROM dbo.AuditLogs
        WHERE CorrelationId=@IdempotencyKey AND BusinessId=@BusinessId AND TenantId=@TenantId
          AND EntityType=N'PurchaseOrder' AND EntityId=CONVERT(nvarchar(36),@PurchaseOrderId)
          AND Action=N'AmendPurchaseOrder';
        IF @PreviousAmendmentHash IS NOT NULL
        BEGIN
            IF @PreviousAmendmentHash<>CONVERT(varchar(64),@PayloadHash,2)
                THROW 51207,N'La solicitud de edición ya se usó con datos distintos.',1;
            SELECT @ExistingId PurchaseOrderId,@ExistingNumber DocumentNumber,@ExistingStatus Status,CONVERT(bit,1) Replayed;
            RETURN;
        END;
        SELECT @EditBlock=Reason FROM purchasing.OrderEditBlock(@BusinessId,@PurchaseOrderId,@ExistingStatus);
        IF @EditBlock IS NOT NULL THROW 51204,@EditBlock,1;
        IF @DraftRowVersion IS NULL OR @ExistingVersion<>@DraftRowVersion
            THROW 51204,N'La orden cambió en otra sesión. Vuelve a abrirla para editar.',1;
        SELECT @Previous=(SELECT o.WarehouseId,o.CostCenterId,o.SupplierId,o.OrderedAt,o.ExpectedAt,
            o.CurrencyCode,o.Notes,o.NetAmount,o.TaxAmount,o.GrandTotal,o.AmendmentNumber,
            JSON_QUERY((SELECT l.* FROM purchasing.PurchaseOrderLines l
                WHERE l.PurchaseOrderId=o.PurchaseOrderId ORDER BY l.LineNumber FOR JSON PATH)) Lines
            FROM purchasing.PurchaseOrders o WHERE o.PurchaseOrderId=@ExistingId
            FOR JSON PATH, INCLUDE_NULL_VALUES, WITHOUT_ARRAY_WRAPPER);
    END
    ELSE IF @ExistingId IS NOT NULL
    BEGIN
        IF @ExistingHash<>@PayloadHash THROW 51207,'The purchase-order idempotency key was reused with another payload.',1;
        SELECT @ExistingId PurchaseOrderId,@ExistingNumber DocumentNumber,@ExistingStatus Status,CONVERT(bit,1) Replayed;
        RETURN;
    END;

    IF NOT EXISTS(SELECT 1 FROM dbo.AccountingCostCenters WITH(HOLDLOCK)
                  WHERE TenantId=@TenantId AND CostCenterId=@CostCenterId AND IsActive=1)
        THROW 51201,N'Selecciona un centro de costo activo de la empresa.',1;
    IF NOT EXISTS(SELECT 1 FROM dbo.Warehouses WHERE WarehouseId=@WarehouseId AND BusinessId=@BusinessId AND IsActive=1 AND IsSystem=0 AND UseForGoodsReceipts=1)
        THROW 51201,'Warehouse is invalid.',1;
    IF NOT EXISTS(SELECT 1 FROM dbo.Suppliers WHERE SupplierId=@SupplierId AND TenantId=@TenantId AND IsActive=1)
        THROW 51202,'Supplier is invalid.',1;
    IF EXISTS
    (
        SELECT 1 FROM OPENJSON(@LinesJson) WITH(ProductId uniqueidentifier '$.ProductId') input
        WHERE NOT EXISTS(
            SELECT 1 FROM dbo.Products p
            JOIN dbo.SupplierProducts sp ON sp.TenantId=p.TenantId AND sp.ProductId=p.ProductId
              AND sp.SupplierId=@SupplierId AND sp.IsActive=1
            WHERE p.ProductId=input.ProductId AND p.IsActive=1 AND p.TenantId=@TenantId)
    ) THROW 51202,'Cada producto debe estar activo y asociado con el proveedor antes de confirmar la orden.',1;

    IF @AmendmentReason IS NULL
    BEGIN
        DECLARE @SeriesId UNIQUEIDENTIFIER,@Prefix NVARCHAR(8),@SeriesCode NVARCHAR(16),@Padding TINYINT,@RangeEnd BIGINT,@Consecutive BIGINT;
        SELECT TOP(1) @SeriesId=ds.DocumentSeriesId,@Prefix=ds.Prefix,@SeriesCode=ds.SeriesCode,@Padding=ds.Padding,
            @RangeEnd=ds.RangeEnd,@Consecutive=COALESCE(seriesCursor.NextConsecutive,ds.RangeStart)
        FROM dbo.DocumentSeries ds WITH(UPDLOCK,HOLDLOCK)
        LEFT JOIN dbo.DocumentSeriesCursors seriesCursor WITH(UPDLOCK,HOLDLOCK) ON seriesCursor.DocumentSeriesId=ds.DocumentSeriesId
        WHERE ds.BusinessId=@BusinessId AND ds.DocumentType=N'PurchaseOrder' AND ds.DeviceId IS NULL AND ds.IsActive=1
        ORDER BY ds.DocumentSeriesId;
        IF @SeriesId IS NULL THROW 51208,'La serie de órdenes de compra no está activa.',1;
        IF @Consecutive>@RangeEnd THROW 51208,'La numeración de órdenes de compra se agotó.',1;
        SET @Prefix=UPPER(LTRIM(RTRIM(@Prefix)));
        SET @SeriesCode=UPPER(LTRIM(RTRIM(@SeriesCode)));
        IF @Prefix<>N'OCP' OR @Padding<>8 OR NULLIF(@SeriesCode,N'') IS NULL
            THROW 51208,'La serie de órdenes de compra no cumple la numeración canónica.',1;
        SET @DocumentNumber=CONCAT(@Prefix,@SeriesCode,N'-',RIGHT(REPLICATE('0',@Padding)+CONVERT(varchar(20),@Consecutive),@Padding));

        MERGE dbo.DocumentSeriesCursors WITH(HOLDLOCK) AS target
        USING(SELECT @SeriesId DocumentSeriesId) source ON target.DocumentSeriesId=source.DocumentSeriesId
        WHEN MATCHED THEN UPDATE SET NextConsecutive=@Consecutive+1,UpdatedAt=@Now
        WHEN NOT MATCHED THEN INSERT(DocumentSeriesId,NextConsecutive,UpdatedAt) VALUES(@SeriesId,@Consecutive+1,@Now);

        INSERT purchasing.PurchaseOrders
            (PurchaseOrderId,BusinessId,CostCenterId,WarehouseId,SupplierId,DocumentSeriesId,DocumentNumber,DocumentPrefix,
             DocumentSeriesCode,DocumentConsecutive,IdempotencyKey,PayloadHash,OrderedAt,ExpectedAt,CurrencyCode,
             Notes,NetAmount,TaxAmount,GrandTotal,Status,ConfirmedByUserId,ConfirmedAt,UpdatedAt)
        VALUES(@PurchaseOrderId,@BusinessId,@CostCenterId,@WarehouseId,@SupplierId,@SeriesId,@DocumentNumber,@Prefix,@SeriesCode,
            @Consecutive,@IdempotencyKey,@PayloadHash,@OrderedAt,@ExpectedAt,@CurrencyCode,@Notes,@NetAmount,@TaxAmount,
            @GrandTotal,N'Open',@UserId,@Now,@Now);

    END
    ELSE
    BEGIN
        SET @DocumentNumber=@ExistingNumber;
        UPDATE purchasing.PurchaseOrders
        SET WarehouseId=@WarehouseId,CostCenterId=@CostCenterId,SupplierId=@SupplierId,
            OrderedAt=@OrderedAt,ExpectedAt=@ExpectedAt,CurrencyCode=@CurrencyCode,Notes=@Notes,
            NetAmount=@NetAmount,TaxAmount=@TaxAmount,GrandTotal=@GrandTotal,
            AmendmentNumber=AmendmentNumber+1,UpdatedAt=@Now
        WHERE PurchaseOrderId=@PurchaseOrderId AND BusinessId=@BusinessId;
        DELETE purchasing.PurchaseOrderLines WHERE PurchaseOrderId=@PurchaseOrderId;
    END;

    INSERT purchasing.PurchaseOrderLines
        (PurchaseOrderId,LineId,LineNumber,ProductId,DescriptionSnapshot,OrderedQuantity,
         PresentationNameSnapshot,PresentationQuantity,UnitsPerPresentation,UnitCost,DiscountAmount,
         TaxCode,TaxRate,TaxTreatment,NetAmount,TaxAmount,LineTotal)
    SELECT @PurchaseOrderId,LineId,LineNumber,ProductId,Description,OrderedQuantity,PresentationName,
        PresentationQuantity,UnitsPerPresentation,UnitCost,DiscountAmount,TaxCode,TaxRate,
        TaxTreatment,NetAmount,TaxAmount,LineTotal
    FROM OPENJSON(@LinesJson) WITH
    (
        LineId uniqueidentifier '$.LineId',LineNumber int '$.LineNumber',ProductId uniqueidentifier '$.ProductId',
        Description nvarchar(250) '$.Description',OrderedQuantity decimal(19,6) '$.OrderedQuantity',
        PresentationName nvarchar(80) '$.PresentationName',PresentationQuantity decimal(19,6) '$.PresentationQuantity',
        UnitsPerPresentation decimal(19,6) '$.UnitsPerPresentation',UnitCost decimal(19,6) '$.UnitCost',
        DiscountAmount decimal(19,4) '$.DiscountAmount',TaxCode nvarchar(32) '$.TaxCode',TaxRate decimal(9,6) '$.TaxRate',
        TaxTreatment nvarchar(32) '$.TaxTreatment',NetAmount decimal(19,4) '$.NetAmount',
        TaxAmount decimal(19,4) '$.TaxAmount',LineTotal decimal(19,4) '$.LineTotal'
    );

    IF @AmendmentReason IS NULL
        DELETE purchasing.PurchaseOrderDrafts WHERE PurchaseOrderId=@PurchaseOrderId AND BusinessId=@BusinessId;
    ELSE
        INSERT dbo.AuditLogs(UserId,TenantId,BusinessId,Action,EntityType,EntityId,CorrelationId,OldValues,NewValues,[Timestamp])
        SELECT @UserId,@TenantId,@BusinessId,N'AmendPurchaseOrder',N'PurchaseOrder',
            CONVERT(nvarchar(36),@PurchaseOrderId),@IdempotencyKey,@Previous,
            (SELECT @AmendmentReason Reason,CONVERT(varchar(64),@PayloadHash,2) RequestHash,
                o.WarehouseId,o.CostCenterId,o.SupplierId,o.OrderedAt,o.ExpectedAt,o.CurrencyCode,o.Notes,
                o.NetAmount,o.TaxAmount,o.GrandTotal,o.AmendmentNumber,JSON_QUERY(@LinesJson) Lines
             FROM purchasing.PurchaseOrders o WHERE o.PurchaseOrderId=@PurchaseOrderId
             FOR JSON PATH, INCLUDE_NULL_VALUES, WITHOUT_ARRAY_WRAPPER),CONVERT(datetime2,@Now);
    SELECT @PurchaseOrderId PurchaseOrderId,@DocumentNumber DocumentNumber,N'Open' Status,CONVERT(bit,0) Replayed;
END;
