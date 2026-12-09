using System.Data;
using Auraly.Application.Orders;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.BuildingBlocks.Application.Synchronization;
using Auraly.Contracts.Orders;
using Auraly.Domain.Orders;
using Microsoft.Data.SqlClient;
using System.Text.Json;
using OrderStatus = Auraly.Platform.Domain.Enums.OrderStatus;
using PaymentTransactionStatus = Auraly.Platform.Domain.Enums.PaymentTransactionStatus;

namespace Auraly.Infrastructure.Persistence;

public sealed partial class SqlOrderStore(
    SqlServerConnectionFactory connections,
    IAuralyIdGenerator ids,
    TimeProvider time,
    SqlInventoryOperationStore inventory,
    IPosSynchronizationOutboxDispatcher synchronization) : IOrderStore
{
    // CapturedByUserId is authoritative; legacy producers stored the same identity in attributes.
    private const string CreatorSql = "COALESCE(o.CapturedByUserId,TRY_CONVERT(uniqueidentifier,JSON_VALUE(CASE WHEN ISJSON(o.CustomAttributesJson)=1 THEN o.CustomAttributesJson END,'$.createdBy')))";
    private const string DisplayStatusSql = "CASE WHEN o.Source=3 AND o.Status IN(2,4) AND link.OrderId IS NULL THEN sales.RestaurantOrderKitchenStatus(o.BusinessId,o.OrderId) ELSE o.Status END";

    // Separate retry keys must not share the same serializable gap in the orders index.
    internal const string CaptureReplaySql = """
        DECLARE @KeyHash varchar(64)=CONVERT(varchar(64),HASHBYTES('SHA2_256',UPPER(TRIM(@IdempotencyKey))),2);
        DECLARE @CaptureResource nvarchar(255)=CONCAT(N'Auraly:OrderCapture:',@BusinessId,N':',@KeyHash);
        DECLARE @CaptureLockResult int;
        EXEC @CaptureLockResult=sys.sp_getapplock @Resource=@CaptureResource,@LockMode=N'Exclusive',
          @LockOwner=N'Transaction',@LockTimeout=5000;
        IF @CaptureLockResult<0 THROW 51304,N'El pedido aún se está registrando. Inténtalo de nuevo.',1;
        EXEC dbo.SellerOrderReplay @BusinessId,@IdempotencyKey,@PublicOrder;
        """;

    public static async Task<(Guid OrderId, string OrderNumber, int Status, decimal Total, string? ExternalStatus)?>
        ReadSellerCaptureReplayAsync(SqlConnection connection, SqlTransaction transaction, Guid businessId,
            string idempotencyKey, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand(CaptureReplaySql, connection, transaction);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.Add("@IdempotencyKey", SqlDbType.NVarChar, 200).Value = idempotencyKey.Trim();
        command.Parameters.AddWithValue("@PublicOrder", false);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return (reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.GetDecimal(3),
            reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    public async Task<OrderPage> PageAsync(
        OrderActor actor,
        OrderPageRequest request,
        CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);

        var filters = new List<string>
        {
            "o.BusinessId=@BusinessId",
            "b.TenantId=@TenantId"
        };
        var parameters = new List<SqlParameter>
        {
            P("@BusinessId", actor.BusinessId),
            P("@TenantId", actor.TenantId)
        };

        AddContains(filters, parameters, request.OrderNumber,
            "(o.ExternalDocumentNumber LIKE @OrderNumber OR CONVERT(nvarchar(36),o.OrderId) LIKE @OrderNumber)",
            "@OrderNumber");
        AddContains(filters, parameters, request.Customer,
            "(o.CustomerNameSnapshot LIKE @Customer OR o.CustomerDocumentSnapshot LIKE @Customer OR o.CustomerPhoneSnapshot LIKE @Customer)",
            "@Customer");
        if (request.CustomerId is not null)
        {
            filters.Add("o.CustomerId=@CustomerId");
            parameters.Add(P("@CustomerId", request.CustomerId.Value));
        }
        if (!string.IsNullOrWhiteSpace(request.Product))
        {
            filters.Add("""
                EXISTS (
                  SELECT 1
                  FROM dbo.OrderItems oi
                  WHERE oi.OrderId=o.OrderId AND oi.RemovedAt IS NULL
                    AND (oi.ProductNameSnapshot LIKE @Product
                      OR oi.ProductCodeSnapshot LIKE @Product
                      OR oi.Sku LIKE @Product))
                """);
            parameters.Add(P("@Product", $"%{EscapeLike(request.Product.Trim())}%"));
        }
        if (request.Source is not null)
        {
            filters.Add("o.Source=@Source");
            parameters.Add(P("@Source", request.Source.Value));
        }
        if (request.CreatedFrom is not null)
        {
            filters.Add("o.CreatedAt>=@CreatedFrom");
            parameters.Add(P("@CreatedFrom", request.CreatedFrom.Value.UtcDateTime));
        }
        if (request.CreatedTo is not null)
        {
            filters.Add("o.CreatedAt<@CreatedTo");
            parameters.Add(P("@CreatedTo", request.CreatedTo.Value.UtcDateTime));
        }
        if (request.HasPendingBalance is true)
            filters.Add("(o.PaymentTransactionId IS NULL OR ISNULL(pt.Status,-1)<>@ConfirmedPaymentStatus)");
        else if (request.HasPendingBalance is false)
            filters.Add("(o.PaymentTransactionId IS NOT NULL AND pt.Status=@ConfirmedPaymentStatus)");
        if(request.HasPendingBalance.HasValue)
            parameters.Add(P("@ConfirmedPaymentStatus",(int)PaymentTransactionStatus.Confirmed));

        if (request.WarehouseId is not null)
        {
            filters.Add("COALESCE(o.WarehouseId,TRY_CONVERT(uniqueidentifier,JSON_VALUE(CASE WHEN ISJSON(o.CustomAttributesJson)=1 THEN o.CustomAttributesJson END,'$.WarehouseId')))=@WarehouseId");
            parameters.Add(P("@WarehouseId", request.WarehouseId.Value));
        }
        if (request.RouteId is not null)
        {
            filters.Add("COALESCE(o.RouteId,TRY_CONVERT(uniqueidentifier,JSON_VALUE(CASE WHEN ISJSON(o.CustomAttributesJson)=1 THEN o.CustomAttributesJson END,'$.RouteId')))=@RouteId");
            parameters.Add(P("@RouteId", request.RouteId.Value));
        }
        if (request.SellerId is not null)
        {
            filters.Add("o.SellerId=@SellerId");
            parameters.Add(P("@SellerId", request.SellerId.Value));
        }
        if (request.OnlyCreatedByActor)
        {
            filters.Add($"{CreatorSql}=@CreatedByActor");
            parameters.Add(P("@CreatedByActor", actor.UserId));
        }

        if (request.CreatedByUserId is not null)
        {
            filters.Add($"{CreatorSql}=@CreatedByUserId");
            parameters.Add(P("@CreatedByUserId", request.CreatedByUserId.Value));
        }

        AddStatusFilter(filters, request.Status, request.Statuses);
        if (!request.IncludeClaimedByOthers)
        {
            filters.Add("""
                (claim.OrderClaimId IS NULL
                 OR (claim.UserId=@ActorUserId AND claim.WorkSessionId=COALESCE(@ActorWorkSessionId,claim.WorkSessionId)))
                """);
            parameters.Add(P("@ActorUserId", actor.UserId));
            parameters.Add(P("@ActorWorkSessionId", actor.WorkSessionId));
        }

        parameters.Add(P("@Now", time.GetUtcNow()));
        parameters.Add(P("@Offset", (request.Page - 1) * request.PageSize));
        parameters.Add(P("@Take", request.PageSize));
        // Count with the same predicates, then enrich only the selected page in one round trip.
        var fromSql = $"""
            FROM dbo.Orders o
            INNER JOIN dbo.Businesses b ON b.BusinessId=o.BusinessId
            LEFT JOIN dbo.PartySites site ON site.PartySiteId=o.PartySiteId
            LEFT JOIN dbo.PaymentTransactions pt
              ON pt.PaymentTransactionId=o.PaymentTransactionId AND pt.BusinessId=o.BusinessId
            LEFT JOIN dbo.OrderInvoiceLinks link ON link.OrderId=o.OrderId
            LEFT JOIN dbo.SalesDocuments document ON document.DocumentId=link.DocumentId
            LEFT JOIN dbo.DocumentProcessingJobs processingJob
              ON processingJob.DocumentId=document.DocumentId
             AND processingJob.DocumentType=document.DocumentType
            OUTER APPLY (
              SELECT TOP(1) c.OrderClaimId,c.WorkSessionId,c.DeviceId,c.UserId,c.ExpiresAt,c.GuardedCheckout
              FROM dbo.OrderClaims c
              WHERE c.OrderId=o.OrderId AND c.ReleasedAt IS NULL AND (c.ExpiresAt>@Now OR c.CheckoutDocumentId IS NOT NULL)
              ORDER BY c.ClaimedAt DESC
            ) claim
            """;
        var sql = $"""
            SELECT COUNT_BIG(1)
            {fromSql}
            WHERE {string.Join(" AND ", filters)};

            WITH Page AS (
              SELECT o.OrderId
              {fromSql}
              WHERE {string.Join(" AND ", filters)}
              ORDER BY o.CreatedAt DESC,o.OrderId DESC
              OFFSET @Offset ROWS FETCH NEXT @Take ROWS ONLY
            )
            SELECT
              o.OrderId,
              COALESCE(NULLIF(o.ExternalDocumentNumber,N''),CONCAT(N'PED-',LEFT(CONVERT(nvarchar(36),o.OrderId),8))) OrderNumber,
              o.Status,o.Source,o.CustomerNameSnapshot,o.CustomerDocumentSnapshot,
              o.CustomerPhoneSnapshot,o.Currency,o.Total,
              (SELECT COUNT_BIG(1) FROM dbo.OrderItems oi WHERE oi.OrderId=o.OrderId AND oi.RemovedAt IS NULL) LineCount,
              o.CreatedAt,o.CustomerConfirmed,link.DocumentId,
              document.ProcessingStatus,processingJob.Status,
              claim.OrderClaimId,claim.WorkSessionId,claim.DeviceId,claim.UserId,claim.ExpiresAt,
              o.CustomerId,o.PartySiteId,site.Name,
              {CreatorSql} CreatedByUserId,
              COALESCE(NULLIF(LTRIM(RTRIM(CONCAT(creator.FirstName,N' ',creator.LastName))),N''),creator.Username) CreatedByName,
              o.WarehouseId,{DisplayStatusSql},CASE WHEN o.Source=3 AND o.Status IN(5,8) THEN o.RowVersion END,
              o.RestaurantOrderMode,CASE WHEN o.RestaurantOrderMode IS NOT NULL THEN o.DeliveryAddressSnapshot END,claim.GuardedCheckout
            {fromSql}
            INNER JOIN Page selected ON selected.OrderId=o.OrderId
            LEFT JOIN dbo.AppUsers creator ON creator.UserId={CreatorSql} AND creator.TenantId=b.TenantId
            ORDER BY o.CreatedAt DESC,o.OrderId DESC;
            """;

        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(parameters.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var items = new List<OrderListItem>();
        await reader.ReadAsync(cancellationToken);
        var total = checked((int)reader.GetInt64(0));
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var hasInvoice = !reader.IsDBNull(12);
            var storedStatus = reader.GetInt32(2);
            var claim = ReadClaim(reader, 15, actor);
            items.Add(new OrderListItem(
                reader.GetGuid(0),
                reader.GetString(1),
                OrderRules.CanonicalStatus(
                    reader.GetInt32(26),
                    hasInvoice,
                    NullableString(reader, 13),
                    NullableString(reader, 14)),
                reader.GetInt32(3),
                NullableString(reader, 4),
                NullableString(reader, 5),
                NullableString(reader, 6),
                reader.GetString(7),
                reader.GetDecimal(8),
                checked((int)reader.GetInt64(9)),
                DateTime.SpecifyKind(reader.GetDateTime(10), DateTimeKind.Utc),
                OrderRules.CanInvoice(storedStatus, reader.GetBoolean(11), hasInvoice),
                hasInvoice ? reader.GetGuid(12) : null,
                claim,
                reader.IsDBNull(20) ? null : reader.GetGuid(20),
                reader.IsDBNull(21) ? null : reader.GetGuid(21),
                NullableString(reader, 22),
                reader.IsDBNull(23) ? null : reader.GetGuid(23),
                NullableString(reader, 24),
                reader.IsDBNull(25) ? null : reader.GetGuid(25),
                reader.IsDBNull(27) ? null : Convert.ToBase64String(reader.GetFieldValue<byte[]>(27)),
                RestaurantOrderMode: NullableString(reader, 28),
                DeliveryAddress: NullableString(reader, 29)));
        }

        return new OrderPage(
            items,
            request.Page,
            request.PageSize,
            total,
            request.Page * request.PageSize < total);
    }

    public async Task<OrderDetail?> GetAsync(
        OrderActor actor,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        return await ReadOrderDetailAsync(actor, orderId, connection, null, cancellationToken);
    }

    private async Task<OrderDetail?> ReadOrderDetailAsync(OrderActor actor, Guid orderId,
        SqlConnection connection, SqlTransaction? transaction, CancellationToken cancellationToken)
    {
        const string headerSql = $"""
            SELECT
              o.OrderId,o.BusinessId,
              COALESCE(NULLIF(o.ExternalDocumentNumber,N''),CONCAT(N'PED-',LEFT(CONVERT(nvarchar(36),o.OrderId),8))),
              o.Status,o.Source,o.CustomerId,o.CustomerNameSnapshot,o.CustomerDocumentSnapshot,
              o.CustomerPhoneSnapshot,o.CustomerEmailSnapshot,o.DeliveryAddressSnapshot,
              o.Notes,o.Currency,o.Subtotal,o.DiscountTotal,o.Total,
              o.PaymentTransactionId,
              pt.Status,
              o.CreatedAt,o.CustomerConfirmed,link.DocumentId,
              document.ProcessingStatus,processingJob.Status,
              claim.OrderClaimId,claim.WorkSessionId,claim.DeviceId,claim.UserId,claim.ExpiresAt,
              COALESCE(o.WarehouseId,TRY_CONVERT(uniqueidentifier,JSON_VALUE(CASE WHEN ISJSON(o.CustomAttributesJson)=1 THEN o.CustomAttributesJson END,'$.WarehouseId'))),
              o.PartySiteId,CAST(COALESCE(customer.RequiresElectronicInvoice,0) AS bit),o.RowVersion,o.SellerId,
              sellerParty.DisplayName,o.RestaurantOrderMode,{DisplayStatusSql},claim.GuardedCheckout,b.PointOfSaleMode
            FROM dbo.Orders o
            INNER JOIN dbo.Businesses b ON b.BusinessId=o.BusinessId
            LEFT JOIN dbo.Customers customer
              ON customer.CustomerId=o.CustomerId AND customer.TenantId=b.TenantId
            LEFT JOIN dbo.CommerceSellers selectedSeller ON selectedSeller.SellerId=o.SellerId AND selectedSeller.TenantId=b.TenantId
            LEFT JOIN dbo.Parties sellerParty ON sellerParty.PartyId=selectedSeller.PartyId AND sellerParty.TenantId=b.TenantId
            LEFT JOIN dbo.PaymentTransactions pt
              ON pt.PaymentTransactionId=o.PaymentTransactionId AND pt.BusinessId=o.BusinessId
            LEFT JOIN dbo.OrderInvoiceLinks link ON link.OrderId=o.OrderId
            LEFT JOIN dbo.SalesDocuments document ON document.DocumentId=link.DocumentId
            LEFT JOIN dbo.DocumentProcessingJobs processingJob
              ON processingJob.DocumentId=document.DocumentId
             AND processingJob.DocumentType=document.DocumentType
            OUTER APPLY (
              SELECT TOP(1) c.OrderClaimId,c.WorkSessionId,c.DeviceId,c.UserId,c.ExpiresAt,c.GuardedCheckout
              FROM dbo.OrderClaims c
              WHERE c.OrderId=o.OrderId AND c.ReleasedAt IS NULL AND (c.ExpiresAt>@Now OR c.CheckoutDocumentId IS NOT NULL)
              ORDER BY c.ClaimedAt DESC
            ) claim
            WHERE o.OrderId=@OrderId AND o.BusinessId=@BusinessId AND b.TenantId=@TenantId;
            """;
        await using var headerCommand = new SqlCommand(headerSql, connection, transaction);
        headerCommand.Parameters.AddRange([
            P("@OrderId", orderId), P("@BusinessId", actor.BusinessId),
            P("@TenantId", actor.TenantId), P("@Now", time.GetUtcNow())
        ]);
        await using var header = await headerCommand.ExecuteReaderAsync(cancellationToken);
        if (!await header.ReadAsync(cancellationToken))
            return null;

        var storedStatus = header.GetInt32(3);
        var hasInvoice = !header.IsDBNull(20);
        var claim = ReadClaim(header, 23, actor);
        var values = new
        {
            Id = header.GetGuid(0),
            BusinessId = header.GetGuid(1),
            Number = header.GetString(2),
            Status = OrderRules.CanonicalStatus(
                header.GetInt32(35),
                hasInvoice,
                NullableString(header, 21),
                NullableString(header, 22)),
            Source = header.GetInt32(4),
            CustomerId = header.IsDBNull(5) ? (Guid?)null : header.GetGuid(5),
            CustomerName = NullableString(header, 6),
            CustomerDocument = NullableString(header, 7),
            CustomerPhone = NullableString(header, 8),
            CustomerEmail = NullableString(header, 9),
            Address = NullableString(header, 10),
            Notes = NullableString(header, 11),
            Currency = header.GetString(12),
            Subtotal = header.GetDecimal(13),
            Discount = header.GetDecimal(14),
            Total = header.GetDecimal(15),
            PaymentId = header.IsDBNull(16) ? (Guid?)null : header.GetGuid(16),
            PaymentStatus = ReadPaymentStatus(header, 17),
            CreatedAt = DateTime.SpecifyKind(header.GetDateTime(18), DateTimeKind.Utc),
            Confirmed = header.GetBoolean(19),
            DocumentId = hasInvoice ? header.GetGuid(20) : (Guid?)null,
            WarehouseId = header.IsDBNull(28) ? (Guid?)null : header.GetGuid(28),
            PartySiteId = header.IsDBNull(29) ? (Guid?)null : header.GetGuid(29),
            RequiresElectronicInvoice = header.GetBoolean(30),
            SnapshotVersion = (byte[])header.GetValue(31),
            SellerId = header.IsDBNull(32) ? (Guid?)null : header.GetGuid(32),
            SellerName = NullableString(header,33),
            RestaurantOrderMode = NullableString(header,34),
            IsRestaurantSite = string.Equals(NullableString(header, 37), "RestaurantBar", StringComparison.Ordinal)
        };
        await header.CloseAsync();

        const string lineSql = """
            SELECT item.OrderItemId,item.ProductId,item.ProductCodeSnapshot,item.Sku,
                   item.ProductNameSnapshot,COALESCE(NULLIF(item.UnitCodeSnapshot,N''),N'EA'),
                   item.Quantity,item.UnitPrice,item.DiscountAmount,item.LineTotal,
                   COALESCE(balance.QuantityOnHand,0),CAST(COALESCE(product.ManageStock,0) AS bit),
                   COALESCE(NULLIF(JSON_VALUE(CASE WHEN ISJSON(item.RawPayloadJson)=1 THEN item.RawPayloadJson END,'$.PriceSource'),N''),N'Captured'),
                   COALESCE(TRY_CONVERT(DECIMAL(19,6),JSON_VALUE(
                     CASE WHEN ISJSON(item.RawPayloadJson)=1 THEN item.RawPayloadJson END,
                     '$.ReservedQuantity')),
                     CASE WHEN @StoredStatus=2 THEN item.Quantity ELSE 0 END),
                   item.DocumentUnitCost,item.TaxAmount,
                   COALESCE(NULLIF(JSON_VALUE(CASE WHEN ISJSON(item.RawPayloadJson)=1 THEN item.RawPayloadJson END,'$.TaxCode'),N''),tax.DianTaxCode,N'01'),
                   COALESCE(TRY_CONVERT(DECIMAL(9,4),JSON_VALUE(CASE WHEN ISJSON(item.RawPayloadJson)=1 THEN item.RawPayloadJson END,'$.TaxRate')),tax.Rate,0),
                   item.IsGenericProductSnapshot,
                   CASE WHEN @IsRestaurantOrder=1 THEN item.DescriptionSnapshot ELSE NULL END
            FROM dbo.OrderItems item
            LEFT JOIN dbo.Products product
              ON product.ProductId=item.ProductId AND product.TenantId=@TenantId
            LEFT JOIN dbo.TaxProfiles tax
              ON tax.TaxProfileId=product.TaxProfileId AND tax.IsActive=1
            LEFT JOIN dbo.InventoryBalances balance
              ON balance.BusinessId=item.BusinessId AND balance.WarehouseId=@WarehouseId
             AND balance.ProductId=item.ProductId
            WHERE item.OrderId=@OrderId AND item.BusinessId=@BusinessId AND item.RemovedAt IS NULL
            ORDER BY COALESCE(TRY_CONVERT(INT,JSON_VALUE(
                       CASE WHEN ISJSON(item.RawPayloadJson)=1 THEN item.RawPayloadJson END,
                       '$.LinePosition')),2147483647),item.CreatedAt,item.OrderItemId;
            """;
        var hasRestaurantStockReview = values.RestaurantOrderMode is not null && values.Status == "InReview";
        await using var lineCommand = new SqlCommand(
            hasRestaurantStockReview ? lineSql + "\n" + RestaurantStockLinesSql : lineSql, connection, transaction);
        lineCommand.Parameters.AddRange([
            P("@OrderId", orderId), P("@BusinessId", actor.BusinessId),
            P("@TenantId", actor.TenantId), P("@WarehouseId", values.WarehouseId),
            P("@StoredStatus", storedStatus), P("@IsRestaurantOrder", values.RestaurantOrderMode is not null)
        ]);
        await using var lineReader = await lineCommand.ExecuteReaderAsync(cancellationToken);
        var lines = new List<OrderLine>();
        while (await lineReader.ReadAsync(cancellationToken))
        {
            lines.Add(new OrderLine(
                lineReader.GetGuid(0),
                lineReader.IsDBNull(1) ? null : lineReader.GetGuid(1),
                NullableString(lineReader, 2),
                NullableString(lineReader, 3),
                lineReader.GetString(4),
                lineReader.GetString(5),
                lineReader.GetDecimal(6),
                lineReader.GetDecimal(7),
                lineReader.GetDecimal(8),
                lineReader.GetDecimal(9),
                lineReader.GetDecimal(14),
                lineReader.GetDecimal(10),
                lineReader.GetBoolean(11),
                lineReader.GetString(12),
                lineReader.GetDecimal(13),
                lineReader.GetDecimal(15),
                lineReader.GetString(16),
                lineReader.GetDecimal(17),
                lineReader.GetBoolean(18),
                NullableString(lineReader, 19)));
        }

        var stockReview = hasRestaurantStockReview && await lineReader.NextResultAsync(cancellationToken)
            ? DescribeRestaurantOrderStock(await ReadRestaurantStockLinesAsync(lineReader, cancellationToken)) : null;
        return new OrderDetail(
            values.Id, values.BusinessId, values.Number, values.Status, values.Source,
            values.CustomerId,
            values.CustomerName, values.CustomerDocument, values.CustomerPhone,
            values.CustomerEmail, values.Address, values.Notes, values.Currency,
            values.Subtotal, values.Discount, values.Total, values.PaymentId,
            values.PaymentStatus, values.CreatedAt,
            OrderRules.CanInvoice(storedStatus, values.Confirmed, hasInvoice),
            values.DocumentId, claim, lines, values.WarehouseId, values.PartySiteId,
            values.RequiresElectronicInvoice, values.SnapshotVersion, values.SellerId, values.SellerName,
            values.RestaurantOrderMode, stockReview)
        {
            QuantityEditVersion = values is { Source: 3, IsRestaurantSite: true } && claim is null && !hasInvoice &&
                storedStatus is (int)OrderStatus.Confirmed or (int)OrderStatus.Synced
                ? Convert.ToBase64String(values.SnapshotVersion) : null
        };
    }

    public async Task<IReadOnlyDictionary<Guid, OrderDetail>> GetBatchAsync(
        OrderActor actor,
        IReadOnlyCollection<Guid> orderIds,
        CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        const string sql = """
            DECLARE @Selected TABLE(OrderId uniqueidentifier NOT NULL PRIMARY KEY);
            INSERT @Selected(OrderId)
            SELECT DISTINCT TRY_CONVERT(uniqueidentifier,[value])
            FROM OPENJSON(@OrderIds)
            WHERE TRY_CONVERT(uniqueidentifier,[value]) IS NOT NULL;

            SELECT
              o.OrderId,o.BusinessId,
              COALESCE(NULLIF(o.ExternalDocumentNumber,N''),CONCAT(N'PED-',LEFT(CONVERT(nvarchar(36),o.OrderId),8))),
              o.Status,o.Source,o.CustomerId,o.CustomerNameSnapshot,o.CustomerDocumentSnapshot,
              o.CustomerPhoneSnapshot,o.CustomerEmailSnapshot,o.DeliveryAddressSnapshot,
              o.Notes,o.Currency,o.Subtotal,o.DiscountTotal,o.Total,
              o.PaymentTransactionId,
              pt.Status,
              o.CreatedAt,o.CustomerConfirmed,link.DocumentId,
              document.ProcessingStatus,processingJob.Status,
              claim.OrderClaimId,claim.WorkSessionId,claim.DeviceId,claim.UserId,claim.ExpiresAt,
              COALESCE(o.WarehouseId,TRY_CONVERT(uniqueidentifier,JSON_VALUE(CASE WHEN ISJSON(o.CustomAttributesJson)=1 THEN o.CustomAttributesJson END,'$.WarehouseId'))),
              o.PartySiteId,CAST(COALESCE(customer.RequiresElectronicInvoice,0) AS bit),o.RowVersion,o.SellerId,sellerParty.DisplayName,claim.GuardedCheckout
            FROM @Selected selected
            INNER JOIN dbo.Orders o ON o.OrderId=selected.OrderId
            INNER JOIN dbo.Businesses b ON b.BusinessId=o.BusinessId
            LEFT JOIN dbo.Customers customer
              ON customer.CustomerId=o.CustomerId AND customer.TenantId=b.TenantId
            LEFT JOIN dbo.CommerceSellers selectedSeller ON selectedSeller.SellerId=o.SellerId AND selectedSeller.TenantId=b.TenantId
            LEFT JOIN dbo.Parties sellerParty ON sellerParty.PartyId=selectedSeller.PartyId AND sellerParty.TenantId=b.TenantId
            LEFT JOIN dbo.PaymentTransactions pt ON pt.PaymentTransactionId=o.PaymentTransactionId AND pt.BusinessId=o.BusinessId
            LEFT JOIN dbo.OrderInvoiceLinks link ON link.OrderId=o.OrderId
            LEFT JOIN dbo.SalesDocuments document ON document.DocumentId=link.DocumentId
            LEFT JOIN dbo.DocumentProcessingJobs processingJob
              ON processingJob.DocumentId=document.DocumentId
             AND processingJob.DocumentType=document.DocumentType
            OUTER APPLY (
              SELECT TOP(1) c.OrderClaimId,c.WorkSessionId,c.DeviceId,c.UserId,c.ExpiresAt,c.GuardedCheckout
              FROM dbo.OrderClaims c
              WHERE c.OrderId=o.OrderId AND c.ReleasedAt IS NULL AND (c.ExpiresAt>@Now OR c.CheckoutDocumentId IS NOT NULL)
              ORDER BY c.ClaimedAt DESC
            ) claim
            WHERE o.BusinessId=@BusinessId AND b.TenantId=@TenantId;

            SELECT item.OrderId,item.OrderItemId,item.ProductId,item.ProductCodeSnapshot,item.Sku,
                   item.ProductNameSnapshot,COALESCE(NULLIF(item.UnitCodeSnapshot,N''),N'EA'),
                   item.Quantity,item.UnitPrice,item.DiscountAmount,item.LineTotal,
                   COALESCE(balance.QuantityOnHand,0),CAST(COALESCE(product.ManageStock,0) AS bit),
                   COALESCE(NULLIF(JSON_VALUE(CASE WHEN ISJSON(item.RawPayloadJson)=1 THEN item.RawPayloadJson END,'$.PriceSource'),N''),N'Captured'),
                   COALESCE(TRY_CONVERT(DECIMAL(19,6),JSON_VALUE(
                     CASE WHEN ISJSON(item.RawPayloadJson)=1 THEN item.RawPayloadJson END,
                     '$.ReservedQuantity')),
                     CASE WHEN o.Status=2 THEN item.Quantity ELSE 0 END),
                   item.DocumentUnitCost,item.TaxAmount,
                   COALESCE(NULLIF(JSON_VALUE(CASE WHEN ISJSON(item.RawPayloadJson)=1 THEN item.RawPayloadJson END,'$.TaxCode'),N''),tax.DianTaxCode,N'01'),
                   COALESCE(TRY_CONVERT(DECIMAL(9,4),JSON_VALUE(CASE WHEN ISJSON(item.RawPayloadJson)=1 THEN item.RawPayloadJson END,'$.TaxRate')),tax.Rate,0),
                   item.IsGenericProductSnapshot
            FROM @Selected selected
            INNER JOIN dbo.Orders o ON o.OrderId=selected.OrderId
            INNER JOIN dbo.Businesses b ON b.BusinessId=o.BusinessId AND b.TenantId=@TenantId
            INNER JOIN dbo.OrderItems item
              ON item.OrderId=o.OrderId AND item.BusinessId=o.BusinessId AND item.RemovedAt IS NULL
            LEFT JOIN dbo.Products product
              ON product.ProductId=item.ProductId AND product.TenantId=@TenantId
            LEFT JOIN dbo.TaxProfiles tax
              ON tax.TaxProfileId=product.TaxProfileId AND tax.IsActive=1
            LEFT JOIN dbo.InventoryBalances balance
              ON balance.BusinessId=item.BusinessId
             AND balance.WarehouseId=COALESCE(o.WarehouseId,TRY_CONVERT(uniqueidentifier,JSON_VALUE(CASE WHEN ISJSON(o.CustomAttributesJson)=1 THEN o.CustomAttributesJson END,'$.WarehouseId')))
             AND balance.ProductId=item.ProductId
            WHERE o.BusinessId=@BusinessId
            ORDER BY item.OrderId,
              COALESCE(TRY_CONVERT(INT,JSON_VALUE(
                CASE WHEN ISJSON(item.RawPayloadJson)=1 THEN item.RawPayloadJson END,
                '$.LinePosition')),2147483647),item.CreatedAt,item.OrderItemId;
            """;
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange([
            P("@OrderIds", JsonSerializer.Serialize(orderIds)),
            P("@BusinessId", actor.BusinessId),
            P("@TenantId", actor.TenantId),
            P("@Now", time.GetUtcNow())
        ]);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var headers = new Dictionary<Guid, BatchOrderHeader>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var storedStatus = reader.GetInt32(3);
            var hasInvoice = !reader.IsDBNull(20);
            var id = reader.GetGuid(0);
            headers.Add(id, new BatchOrderHeader(
                id,
                reader.GetGuid(1),
                reader.GetString(2),
                storedStatus,
                OrderRules.CanonicalStatus(
                    storedStatus,
                    hasInvoice,
                    NullableString(reader, 21),
                    NullableString(reader, 22)),
                reader.GetInt32(4),
                reader.IsDBNull(5) ? null : reader.GetGuid(5),
                NullableString(reader, 6),
                NullableString(reader, 7),
                NullableString(reader, 8),
                NullableString(reader, 9),
                NullableString(reader, 10),
                NullableString(reader, 11),
                reader.GetString(12),
                reader.GetDecimal(13),
                reader.GetDecimal(14),
                reader.GetDecimal(15),
                reader.IsDBNull(16) ? null : reader.GetGuid(16),
                ReadPaymentStatus(reader, 17),
                DateTime.SpecifyKind(reader.GetDateTime(18), DateTimeKind.Utc),
                reader.GetBoolean(19),
                hasInvoice ? reader.GetGuid(20) : null,
                ReadClaim(reader, 23, actor),
                reader.IsDBNull(28) ? null : reader.GetGuid(28),
                reader.IsDBNull(29) ? null : reader.GetGuid(29),
                reader.GetBoolean(30),
                (byte[])reader.GetValue(31), reader.IsDBNull(32)?null:reader.GetGuid(32), NullableString(reader,33)));
        }

        var lines = headers.Keys.ToDictionary(id => id, _ => new List<OrderLine>());
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var orderId = reader.GetGuid(0);
            if (!lines.TryGetValue(orderId, out var orderLines))
                continue;
            orderLines.Add(new OrderLine(
                reader.GetGuid(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                NullableString(reader, 3),
                NullableString(reader, 4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetDecimal(7),
                reader.GetDecimal(8),
                reader.GetDecimal(9),
                reader.GetDecimal(10),
                reader.GetDecimal(15),
                reader.GetDecimal(11),
                reader.GetBoolean(12),
                reader.GetString(13),
                reader.GetDecimal(14),
                reader.GetDecimal(16),
                reader.GetString(17),
                reader.GetDecimal(18),
                reader.GetBoolean(19)));
        }

        return headers.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.ToDetail(lines[pair.Key]));
    }

    public async Task<IReadOnlyList<OrderPrintDocument>> GetPrintBatchAsync(
        OrderActor actor,
        IReadOnlyCollection<Guid> orderIds,
        CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        const string sql = """
            DECLARE @Selected TABLE(
              Sequence int NOT NULL,
              OrderId uniqueidentifier NOT NULL PRIMARY KEY);

            INSERT @Selected(Sequence,OrderId)
            SELECT CONVERT(int,[key]),TRY_CONVERT(uniqueidentifier,[value])
            FROM OPENJSON(@OrderIds)
            WHERE TRY_CONVERT(uniqueidentifier,[value]) IS NOT NULL;

            SELECT selected.Sequence,o.OrderId,o.BusinessId,
                   COALESCE(NULLIF(o.ExternalDocumentNumber,N''),CONCAT(N'PED-',LEFT(CONVERT(nvarchar(36),o.OrderId),8))),
                   o.CreatedAt,o.CustomerNameSnapshot,o.CustomerDocumentSnapshot,o.Currency,o.Total,
                   o.CustomerPhoneSnapshot,o.DeliveryAddressSnapshot
            FROM @Selected selected
            INNER JOIN dbo.Orders o ON o.OrderId=selected.OrderId
            INNER JOIN dbo.Businesses business
              ON business.BusinessId=o.BusinessId AND business.TenantId=@TenantId
            WHERE o.BusinessId=@BusinessId
            ORDER BY selected.Sequence;

            SELECT selected.Sequence,item.OrderId,item.ProductCodeSnapshot,
                   item.ProductNameSnapshot,item.Quantity,item.UnitPrice,
                   item.DiscountAmount,item.LineTotal
            FROM @Selected selected
            INNER JOIN dbo.OrderItems item ON item.OrderId=selected.OrderId AND item.RemovedAt IS NULL
            INNER JOIN dbo.Orders o
              ON o.OrderId=item.OrderId AND o.BusinessId=item.BusinessId
            INNER JOIN dbo.Businesses business
              ON business.BusinessId=o.BusinessId AND business.TenantId=@TenantId
            WHERE o.BusinessId=@BusinessId
            ORDER BY selected.Sequence,
                     COALESCE(TRY_CONVERT(INT,JSON_VALUE(
                       CASE WHEN ISJSON(item.RawPayloadJson)=1 THEN item.RawPayloadJson END,
                       '$.LinePosition')),2147483647),
                     item.CreatedAt,item.OrderItemId;
            """;
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange([
            P("@OrderIds", JsonSerializer.Serialize(orderIds)),
            P("@BusinessId", actor.BusinessId),
            P("@TenantId", actor.TenantId)
        ]);

        var headers = new Dictionary<Guid, OrderPrintHeader>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var orderId = reader.GetGuid(1);
            headers.Add(orderId, new OrderPrintHeader(
                reader.GetInt32(0),
                orderId,
                reader.GetGuid(2),
                reader.GetString(3),
                DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc),
                NullableString(reader, 5),
                NullableString(reader, 6),
                reader.GetString(7),
                reader.GetDecimal(8),
                [],
                NullableString(reader, 9),
                NullableString(reader, 10)));
        }

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!headers.TryGetValue(reader.GetGuid(1), out var header)) continue;
            header.Lines.Add(new OrderPrintLine(
                NullableString(reader, 2),
                reader.GetString(3),
                reader.GetDecimal(4),
                reader.GetDecimal(5),
                reader.GetDecimal(6),
                reader.GetDecimal(7)));
        }

        return headers.Values
            .OrderBy(header => header.Sequence)
            .Select(header => new OrderPrintDocument(
                header.OrderId,
                header.BusinessId,
                header.OrderNumber,
                header.CreatedAt,
                header.CustomerName,
                header.CustomerIdentification,
                header.Currency,
                header.Total,
                header.Lines,
                header.CustomerPhone,
                header.DeliveryAddress))
            .ToArray();
    }

    public async Task<OrderClaimSummary> ClaimAsync(
        OrderActor actor,
        Guid orderId,
        Guid workSessionId,
        int leaseMinutes,
        bool releaseOtherClaims,
        CancellationToken cancellationToken,
        bool guardedCheckout = false)
    {
        var now = time.GetUtcNow();
        var expires = now.AddMinutes(leaseMinutes);
        var claimId = ids.NewId();
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var transaction =
            (SqlTransaction)await connection.BeginTransactionAsync(
                IsolationLevel.Serializable, cancellationToken);
        const string sql = """
            DECLARE @Status int,@Confirmed bit,@HasInvoice bit,
                    @ExistingClaimId uniqueidentifier,@OwnerWorkSession uniqueidentifier,
                    @OwnerDevice uniqueidentifier,@OwnerUser uniqueidentifier,@ExistingGuarded bit,
                    @CheckoutDocumentId uniqueidentifier;
            SELECT @Status=o.Status,@Confirmed=o.CustomerConfirmed,
                   @HasInvoice=CASE WHEN link.OrderId IS NULL THEN 0 ELSE 1 END
            FROM dbo.Orders o WITH(UPDLOCK,HOLDLOCK)
            INNER JOIN dbo.Businesses b ON b.BusinessId=o.BusinessId AND b.TenantId=@TenantId
            INNER JOIN dbo.WorkSessions ws
              ON ws.WorkSessionId=@WorkSessionId AND ws.BusinessId=o.BusinessId
             AND ws.TenantId=@TenantId AND ws.UserId=@UserId AND ws.Status=N'Open' AND ws.Kind=N'Normal'
             AND (@GuardedCheckout=0 OR ws.DeviceId=@DeviceId)
            LEFT JOIN dbo.OrderInvoiceLinks link ON link.OrderId=o.OrderId
            WHERE o.OrderId=@OrderId AND o.BusinessId=@BusinessId;

            IF @Status IS NULL
                SELECT 0 ResultCode,CAST(NULL AS uniqueidentifier) OrderClaimId,
                       CAST(NULL AS uniqueidentifier) DeviceId;
            ELSE IF NOT ((@Status IN(2,4) AND @Confirmed=1 AND @HasInvoice=0)
                         OR (@Status=5 AND @CanEditReview=1)) OR EXISTS(
                    SELECT 1 FROM dbo.OnlineSalesCheckoutReceipts WHERE BusinessId=@BusinessId
                      AND SourceOrderId=@OrderId AND Status=N'Prepared')
                SELECT 1 ResultCode,CAST(NULL AS uniqueidentifier) OrderClaimId,
                       CAST(NULL AS uniqueidentifier) DeviceId;
            ELSE
            BEGIN
                UPDATE dbo.OrderClaims
                SET ReleasedAt=@Now
                WHERE OrderId=@OrderId AND ReleasedAt IS NULL AND CheckoutDocumentId IS NULL
                  AND (ExpiresAt<=@Now OR NOT EXISTS(
                    SELECT 1 FROM dbo.WorkSessions ownerSession
                    WHERE ownerSession.WorkSessionId=dbo.OrderClaims.WorkSessionId
                      AND ownerSession.Status=N'Open'));

                SELECT TOP(1) @ExistingClaimId=OrderClaimId,
                       @OwnerWorkSession=WorkSessionId,@OwnerDevice=DeviceId,@OwnerUser=UserId,
                       @ExistingGuarded=GuardedCheckout,@CheckoutDocumentId=CheckoutDocumentId
                FROM dbo.OrderClaims WITH(UPDLOCK,HOLDLOCK)
                WHERE OrderId=@OrderId AND ReleasedAt IS NULL;

                IF @ExistingClaimId IS NOT NULL
                   AND (@OwnerWorkSession<>@WorkSessionId OR @OwnerUser<>@UserId OR @CheckoutDocumentId IS NOT NULL
                        OR ISNULL(@OwnerDevice,'00000000-0000-0000-0000-000000000000')<>ISNULL(@DeviceId,'00000000-0000-0000-0000-000000000000'))
                    SELECT 2 ResultCode,@ExistingClaimId OrderClaimId,@OwnerDevice DeviceId;
                ELSE
                BEGIN
                    IF @ExistingClaimId IS NULL
                    BEGIN
                        INSERT dbo.OrderClaims(
                          OrderClaimId,BusinessId,WarehouseId,OrderId,WorkSessionId,
                          DeviceId,UserId,ClaimedAt,ExpiresAt,GuardedCheckout)
                        SELECT @ClaimId,@BusinessId,
                          COALESCE(o.WarehouseId,TRY_CONVERT(uniqueidentifier,JSON_VALUE(
                            CASE WHEN ISJSON(o.CustomAttributesJson)=1 THEN o.CustomAttributesJson END,
                            '$.WarehouseId'))),
                          @OrderId,@WorkSessionId,@DeviceId,@UserId,@Now,@ExpiresAt,@GuardedCheckout
                        FROM dbo.Orders o
                        WHERE o.OrderId=@OrderId AND o.BusinessId=@BusinessId;
                        SET @ExistingClaimId=@ClaimId;
                        SET @OwnerDevice=@DeviceId;
                        SET @ExistingGuarded=@GuardedCheckout;
                    END
                    ELSE
                        UPDATE dbo.OrderClaims SET ExpiresAt=@ExpiresAt
                        WHERE OrderClaimId=@ExistingClaimId;
                    IF @ReleaseOtherClaims=1
                        UPDATE dbo.OrderClaims
                        SET ReleasedAt=@Now
                        WHERE BusinessId=@BusinessId AND WorkSessionId=@WorkSessionId
                          AND UserId=@UserId AND OrderId<>@OrderId AND ReleasedAt IS NULL AND CheckoutDocumentId IS NULL;
                    SELECT 3 ResultCode,@ExistingClaimId OrderClaimId,@OwnerDevice DeviceId,@ExistingGuarded GuardedCheckout;
                END
            END;
            """;
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddRange([
            P("@ClaimId", claimId), P("@BusinessId", actor.BusinessId),
            P("@TenantId", actor.TenantId), P("@OrderId", orderId),
            P("@WorkSessionId", workSessionId), P("@DeviceId", actor.DeviceId),
            P("@UserId", actor.UserId), P("@Now", now), P("@ExpiresAt", expires),
            P("@ReleaseOtherClaims", releaseOtherClaims),
            P("@GuardedCheckout", guardedCheckout && actor.DeviceId.HasValue),
            P("@CanEditReview", actor.Permissions.Contains(OrderPermissionCodes.Update) ||
                actor.Permissions.Contains(OrderPermissionCodes.Review))
        ]);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("The order claim operation returned no result.");
        var resultCode = reader.GetInt32(0);
        var effectiveClaimId = resultCode == 3 ? reader.GetGuid(1) : Guid.Empty;
        var ownerDevice = resultCode == 3 && !reader.IsDBNull(2)
            ? reader.GetGuid(2)
            : (Guid?)null;
        var ownerGuarded = resultCode == 3 && reader.GetBoolean(3);
        await reader.CloseAsync();
        if (resultCode != 3)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            if (resultCode == 0)
                throw new OrderNotFoundException(
                    "El pedido o la sesión no pertenecen a esta sede.");
            if (resultCode == 1)
                throw new OrderConflictException(
                    "El pedido no está disponible para facturar o corregir.");
            throw new OrderConflictException(
                "El pedido está siendo preparado en otra sesión.");
        }
        await transaction.CommitAsync(cancellationToken);
        return new OrderClaimSummary(
            effectiveClaimId, workSessionId, ownerDevice, actor.UserId, expires, true, ownerGuarded);
    }

    public async Task ReleaseClaimAsync(
        OrderActor actor,
        Guid orderId,
        Guid workSessionId,
        bool onlyIfUnused,
        CancellationToken cancellationToken,
        Guid? claimId = null,
        Guid? unissuedCheckoutDocumentId = null)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);
        await using var command = new SqlCommand("""
            DECLARE @InUse bit=0,@Released bit=0,@ScopedOrder uniqueidentifier;
            IF @OnlyIfUnused=1
                SELECT @InUse=CASE WHEN SourceOrderId=@OrderId THEN 1 ELSE 0 END
                FROM dbo.SalesDrafts WITH(UPDLOCK,HOLDLOCK)
                WHERE BusinessId=@BusinessId AND WorkSessionId=@WorkSessionId
                  AND UserId=@UserId AND Status=N'Active';
            IF @UnissuedDocumentId IS NOT NULL
                SELECT @ScopedOrder=OrderId FROM dbo.Orders WITH(UPDLOCK,HOLDLOCK)
                WHERE OrderId=@OrderId AND BusinessId=@BusinessId;
            IF @InUse=0
            BEGIN
                UPDATE dbo.OrderClaims
                SET ReleasedAt=@Now
                WHERE OrderId=@OrderId AND BusinessId=@BusinessId
                  AND WorkSessionId=@WorkSessionId AND UserId=@UserId
                  AND ReleasedAt IS NULL AND (@ClaimId IS NULL OR OrderClaimId=@ClaimId)
                  AND (CheckoutDocumentId IS NULL OR (
                       DeviceId=@DeviceId AND CheckoutDocumentId=@UnissuedDocumentId
                       AND (GuardedCheckout=0 OR @ClaimId IS NOT NULL)
                       AND NOT EXISTS(SELECT 1 FROM dbo.OrderInvoiceLinks WHERE OrderId=@OrderId)));
                IF @@ROWCOUNT=1 SET @Released=1;
            END;
            IF @Released=0 AND @ScopedOrder IS NOT NULL AND @UnissuedDocumentId IS NOT NULL AND EXISTS(
                SELECT 1 FROM dbo.OrderClaims claim
                WHERE claim.OrderId=@OrderId AND claim.BusinessId=@BusinessId AND claim.DeviceId=@DeviceId
                  AND claim.WorkSessionId=@WorkSessionId AND claim.UserId=@UserId AND claim.ReleasedAt IS NOT NULL
                  AND ((claim.OrderClaimId=@ClaimId AND claim.CheckoutDocumentId IS NULL)
                       OR (claim.CheckoutDocumentId=@UnissuedDocumentId
                           AND (claim.OrderClaimId=@ClaimId OR claim.GuardedCheckout=0 AND @ClaimId IS NULL))))
                SET @Released=1;
            SELECT @Released;
            """, connection, transaction);
        command.Parameters.AddRange([
                P("@Now", time.GetUtcNow()), P("@OrderId", orderId),
                P("@BusinessId", actor.BusinessId), P("@WorkSessionId", workSessionId),
                P("@UserId", actor.UserId), P("@OnlyIfUnused", onlyIfUnused), P("@DeviceId", actor.DeviceId),
                P("@ClaimId", claimId), P("@UnissuedDocumentId", unissuedCheckoutDocumentId)
            ]);
        var released = await command.ExecuteScalarAsync(cancellationToken) is true;
        if (!released && !onlyIfUnused)
            throw new OrderConflictException(
                "No existe una recuperación activa del pedido para esta sesión.");
        await transaction.CommitAsync(cancellationToken);
    }

    internal static Task ReleaseOtherClaimsAsync(SqlConnection connection,
        SqlTransaction? transaction, Guid businessId, Guid workSessionId,
        Guid userId, Guid retainedOrderId, DateTimeOffset now,
        CancellationToken cancellationToken) =>
        ExecuteAsync(connection, transaction, """
            UPDATE dbo.OrderClaims
            SET ReleasedAt=@Now
            WHERE BusinessId=@BusinessId
              AND WorkSessionId=@WorkSessionId AND UserId=@UserId
              AND OrderId<>@RetainedOrderId AND ReleasedAt IS NULL AND CheckoutDocumentId IS NULL;
            """,
            [
                P("@Now", now), P("@BusinessId", businessId),
                P("@WorkSessionId", workSessionId), P("@UserId", userId),
                P("@RetainedOrderId", retainedOrderId)
            ],
            cancellationToken);

    public async Task<OrderEmissionRetry> PrepareEmissionRetryAsync(
        OrderActor actor,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);
        try
        {
            Guid documentId;
            Guid jobId;
            string documentType;
            string jobStatus;
            long processingSequence;
            long lastCompletedSequence;
            await using (var read = new SqlCommand("""
                SELECT link.DocumentId,document.DocumentType,job.JobId,job.Status,
                       job.ProcessingSequence,processingCursor.LastCompletedSequence
                FROM dbo.Orders orderRow WITH(UPDLOCK,HOLDLOCK)
                INNER JOIN dbo.Businesses business ON business.BusinessId=orderRow.BusinessId
                INNER JOIN dbo.OrderInvoiceLinks link WITH(UPDLOCK,HOLDLOCK)
                  ON link.OrderId=orderRow.OrderId AND link.BusinessId=orderRow.BusinessId
                INNER JOIN dbo.SalesDocuments document WITH(UPDLOCK,HOLDLOCK)
                  ON document.DocumentId=link.DocumentId AND document.BusinessId=orderRow.BusinessId
                INNER JOIN dbo.DocumentProcessingJobs job WITH(UPDLOCK,HOLDLOCK)
                  ON job.DocumentId=document.DocumentId AND job.DocumentType=document.DocumentType
                INNER JOIN dbo.BusinessProcessingCursors processingCursor WITH(UPDLOCK,HOLDLOCK)
                  ON processingCursor.BusinessId=orderRow.BusinessId
                WHERE orderRow.OrderId=@OrderId AND orderRow.BusinessId=@BusinessId
                  AND business.TenantId=@TenantId;
                """, connection, transaction))
            {
                read.Parameters.AddRange([
                    P("@OrderId", orderId), P("@BusinessId", actor.BusinessId),
                    P("@TenantId", actor.TenantId)
                ]);
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                    throw new OrderNotFoundException(
                        "El pedido no tiene una emisión recuperable en esta sede.");
                documentId = reader.GetGuid(0);
                documentType = reader.GetString(1);
                jobId = reader.GetGuid(2);
                jobStatus = reader.GetString(3);
                processingSequence = reader.GetInt64(4);
                lastCompletedSequence = reader.GetInt64(5);
            }

            var isDeadLettered = string.Equals(
                jobStatus, "DeadLettered", StringComparison.Ordinal);
            var isPendingBehindCursor = string.Equals(
                    jobStatus, "Pending", StringComparison.Ordinal) &&
                processingSequence <= lastCompletedSequence;
            if (!isDeadLettered && !isPendingBehindCursor)
                throw new OrderConflictException(
                    "La emisión no está detenida y no requiere recuperación manual.");

            var now = time.GetUtcNow();
            var targetSequence = processingSequence;
            if (processingSequence <= lastCompletedSequence)
            {
                await using var allocate = new SqlCommand("""
                    DECLARE @MaximumJobSequence BIGINT=(
                      SELECT ISNULL(MAX(ProcessingSequence),0)
                      FROM dbo.DocumentProcessingJobs WITH(UPDLOCK,HOLDLOCK)
                      WHERE BusinessId=@BusinessId);
                    UPDATE dbo.BusinessProcessingCursors WITH(UPDLOCK,HOLDLOCK)
                    SET LastAssignedSequence=
                          CASE WHEN LastAssignedSequence>@MaximumJobSequence
                               THEN LastAssignedSequence+1 ELSE @MaximumJobSequence+1 END,
                        UpdatedAt=@Now
                    OUTPUT inserted.LastAssignedSequence
                    WHERE BusinessId=@BusinessId;
                    """, connection, transaction);
                allocate.Parameters.AddRange([
                    P("@Now", now), P("@BusinessId", actor.BusinessId)
                ]);
                targetSequence = Convert.ToInt64(
                    await allocate.ExecuteScalarAsync(cancellationToken));
            }

            await using (var update = new SqlCommand("""
                UPDATE dbo.DocumentProcessingJobs
                SET ProcessingSequence=@Sequence,Status=N'Pending',AttemptCount=0,
                    AvailableAt=@Now,StartedAt=NULL,CompletedAt=NULL,
                    LeaseOwner=NULL,LeaseExpiresAt=NULL,LastError=NULL
                WHERE JobId=@JobId AND BusinessId=@BusinessId
                  AND (Status=N'DeadLettered' OR
                       (Status=N'Pending' AND ProcessingSequence<=@LastCompletedSequence));

                UPDATE dbo.SalesDocuments
                SET ProcessingStatus=N'Received'
                WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId
                  AND ProcessingStatus<>N'Completed';
                """, connection, transaction))
            {
                update.Parameters.AddRange([
                    P("@Sequence", targetSequence), P("@LastCompletedSequence", lastCompletedSequence),
                    P("@Now", now), P("@JobId", jobId),
                    P("@DocumentId", documentId), P("@BusinessId", actor.BusinessId)
                ]);
                if (await update.ExecuteNonQueryAsync(cancellationToken) != 2)
                    throw new DBConcurrencyException(
                        "La emisión cambió mientras se preparaba su recuperación.");
            }

            await transaction.CommitAsync(cancellationToken);
            return new OrderEmissionRetry(jobId, actor.BusinessId, documentId, documentType);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private static void AddStatusFilter(
        ICollection<string> filters,
        string? status,
        string? statuses)
    {
        if (string.IsNullOrWhiteSpace(statuses))
        {
            if (!string.IsNullOrWhiteSpace(status))
                filters.Add(StatusPredicate(status.Trim().ToUpperInvariant(), exactAvailable: false) ?? "1=0");
            return;
        }

        if (statuses.Length > 512)
        {
            filters.Add("1=0");
            return;
        }

        var selected = statuses.ToUpperInvariant().Split(',', StringSplitOptions.TrimEntries).ToHashSet();
        var includeAllKitchen = selected.Contains("RESTAURANTPREPARING") && selected.Contains("RESTAURANTREADYFORDELIVERY");
        if (includeAllKitchen)
        {
            selected.Remove("RESTAURANTPREPARING");
            selected.Remove("RESTAURANTREADYFORDELIVERY");
        }

        var predicates = selected.Select(value => StatusPredicate(value, exactAvailable: true)).ToList();
        if (predicates.Any(predicate => predicate is null))
        {
            filters.Add("1=0");
            return;
        }
        if (includeAllKitchen)
            predicates.Add("link.OrderId IS NULL AND o.Source=3 AND o.Status IN(2,4)");
        filters.Add($"({string.Join(" OR ", predicates.Select(predicate => $"({predicate})"))})");
    }

    private static string? StatusPredicate(string status, bool exactAvailable) => status switch
    {
        "INVOICED" => "link.OrderId IS NOT NULL AND document.ProcessingStatus=N'Completed'",
        "PROCESSINGEMISSION" => "link.OrderId IS NOT NULL AND ISNULL(document.ProcessingStatus,N'')<>N'Completed' AND ISNULL(processingJob.Status,N'')<>N'DeadLettered'",
        "EMISSIONFAILED" => "link.OrderId IS NOT NULL AND processingJob.Status=N'DeadLettered'",
        "AVAILABLE" when exactAvailable => "link.OrderId IS NULL AND o.CustomerConfirmed=1 AND o.Status IN(2,4) AND o.Source<>3",
        "AVAILABLE" => "link.OrderId IS NULL AND o.CustomerConfirmed=1 AND o.Status IN(2,4)",
        "INREVIEW" => "link.OrderId IS NULL AND o.Status=5",
        "CANCELLED" => "link.OrderId IS NULL AND o.Status=6",
        "AWAITINGPAYMENT" => "link.OrderId IS NULL AND o.Status=7",
        "EXPIRED" => "link.OrderId IS NULL AND o.Status=91",
        "PENDING" => "link.OrderId IS NULL AND o.Status NOT IN(2,4,5,6,7,8,91)",
        "PENDINGRESTAURANTACCEPTANCE" => "link.OrderId IS NULL AND o.Status=8 AND o.Source=3",
        "RESTAURANTPREPARING" => "o.Source=3 AND o.Status IN(2,4) AND link.OrderId IS NULL AND sales.RestaurantOrderKitchenStatus(o.BusinessId,o.OrderId)=9",
        "RESTAURANTREADYFORDELIVERY" => "o.Source=3 AND o.Status IN(2,4) AND link.OrderId IS NULL AND sales.RestaurantOrderKitchenStatus(o.BusinessId,o.OrderId)=10",
        _ => null,
    };

    private static OrderClaimSummary? ReadClaim(
        SqlDataReader reader,
        int start,
        OrderActor actor)
    {
        if (reader.IsDBNull(start))
            return null;
        var workSessionId = reader.GetGuid(start + 1);
        var deviceId = reader.IsDBNull(start + 2)
            ? (Guid?)null
            : reader.GetGuid(start + 2);
        var userId = reader.GetGuid(start + 3);
        return new OrderClaimSummary(
            reader.GetGuid(start),
            workSessionId,
            deviceId,
            userId,
            reader.GetDateTimeOffset(start + 4),
            actor.WorkSessionId is not null &&
            userId == actor.UserId &&
            actor.WorkSessionId == workSessionId,
            reader.GetBoolean(reader.GetOrdinal("GuardedCheckout")));
    }

    private static void AddContains(
        ICollection<string> filters,
        ICollection<SqlParameter> parameters,
        string? value,
        string predicate,
        string parameter)
    {
        if (string.IsNullOrWhiteSpace(value))
            return;
        filters.Add(predicate);
        parameters.Add(P(parameter, $"%{EscapeLike(value.Trim())}%"));
    }

    private static string EscapeLike(string value) =>
        value.Replace("[", "[[]", StringComparison.Ordinal)
            .Replace("%", "[%]", StringComparison.Ordinal)
            .Replace("_", "[_]", StringComparison.Ordinal);

    private static string? ReadPaymentStatus(SqlDataReader reader,int ordinal)
    {
        if(reader.IsDBNull(ordinal))return null;
        var status=(PaymentTransactionStatus)reader.GetInt32(ordinal);
        if(!Enum.IsDefined(status))throw new InvalidDataException("El estado almacenado del pago del pedido no es válido.");
        return status.ToString();
    }

    private static string? NullableString(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private sealed record OrderPrintHeader(
        int Sequence,
        Guid OrderId,
        Guid BusinessId,
        string OrderNumber,
        DateTimeOffset CreatedAt,
        string? CustomerName,
        string? CustomerIdentification,
        string Currency,
        decimal Total,
        List<OrderPrintLine> Lines,
        string? CustomerPhone,
        string? DeliveryAddress);

    private static async Task<int> ExecuteAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        string sql,
        SqlParameter[] parameters,
        CancellationToken ct)
    {
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddRange(parameters);
        return await command.ExecuteNonQueryAsync(ct);
    }

    private static SqlParameter P(string name, object? value) =>
        new(name, value ?? DBNull.Value);

    private sealed record BatchOrderHeader(
        Guid Id,
        Guid BusinessId,
        string Number,
        int StoredStatus,
        string Status,
        int Source,
        Guid? CustomerId,
        string? CustomerName,
        string? CustomerDocument,
        string? CustomerPhone,
        string? CustomerEmail,
        string? Address,
        string? Notes,
        string Currency,
        decimal Subtotal,
        decimal Discount,
        decimal Total,
        Guid? PaymentId,
        string? PaymentStatus,
        DateTime CreatedAt,
        bool Confirmed,
        Guid? DocumentId,
        OrderClaimSummary? Claim,
        Guid? WarehouseId,
        Guid? PartySiteId,
        bool CustomerRequiresElectronicInvoice,
        byte[] SnapshotVersion, Guid? SellerId, string? SellerName)
    {
        public OrderDetail ToDetail(IReadOnlyList<OrderLine> lines) => new(
            Id, BusinessId, Number, Status, Source, CustomerId,
            CustomerName, CustomerDocument, CustomerPhone, CustomerEmail,
            Address, Notes, Currency, Subtotal, Discount, Total, PaymentId,
            PaymentStatus, CreatedAt,
            OrderRules.CanInvoice(StoredStatus, Confirmed, DocumentId is not null),
            DocumentId, Claim, lines, WarehouseId, PartySiteId,
            CustomerRequiresElectronicInvoice, SnapshotVersion, SellerId, SellerName);
    }
}
