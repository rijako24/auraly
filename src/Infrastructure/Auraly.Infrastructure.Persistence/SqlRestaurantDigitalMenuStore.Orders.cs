using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Auraly.Application.Sales;
using Auraly.BuildingBlocks.Domain.Money;
using Auraly.Contracts.Sales;
using Auraly.Platform.Domain.Enums;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed partial class SqlRestaurantDigitalMenuStore
{
    public async Task<PublicRestaurantQuote> QuoteOrderAsync(
        string publicCode, PublicRestaurantQuoteRequest request, CancellationToken ct)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Snapshot, ct);
        var scope = await ReadPublicOrderScopeAsync(connection, transaction, publicCode, null, ct);
        DemandOrdering(scope, request.Mode);
        var priced = await PricePublicOrderAsync(connection, transaction, scope, request.Mode, request.Lines, ct);
        await transaction.CommitAsync(ct);
        return priced.Quote;
    }

    public async Task<PublicRestaurantOrderResult> CreateOrderAsync(
        string publicCode, PublicRestaurantOrderRequest request, CancellationToken ct)
    {
        var key = $"restaurant-menu:{request.IdempotencyKey:N}";
        var payloadHash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request));
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        PublicOrderScope scope;
        try { scope = await ReadPublicOrderScopeAsync(connection, transaction, publicCode, key, ct); }
        catch (SqlException error) when (error.Number is 51304 or 51730)
        { throw new RestaurantAccountConflictException(error.Message); }
        if (scope.Receipt is { } receipt)
        {
            if (scope.RequestHash is null || !CryptographicOperations.FixedTimeEquals(scope.RequestHash, payloadHash))
                throw new RestaurantAccountConflictException("La clave de envío ya corresponde a otro pedido.");
            await transaction.CommitAsync(ct);
            return new(receipt, null);
        }

        DemandOrdering(scope, request.Mode);
        var priced = await PricePublicOrderAsync(connection, transaction, scope, request.Mode, request.Lines, ct);
        if (!string.Equals(priced.Quote.Version, request.QuoteVersion, StringComparison.OrdinalIgnoreCase))
        {
            await transaction.CommitAsync(ct);
            return new(null, priced.Quote);
        }

        var orderId = ids.NewId();
        string number;
        try
        {
            number = (await SqlOperationalDocumentAllocator.AllocateOrderNumberAsync(connection, transaction,
                scope.TenantId, scope.BusinessId, time.GetUtcNow(), ct)).FullNumber;
        }
        catch (SqlException error) when (error.Number is 51730 or 51731)
        {
            throw new RestaurantAccountConflictException(error.Message);
        }
        await using var save = new SqlCommand("dbo.SellerOrderCreate", connection, transaction)
        {
            CommandType = CommandType.StoredProcedure
        };
        save.Parameters.AddWithValue("@OrderId", orderId);
        save.Parameters.AddWithValue("@BusinessId", scope.BusinessId);
        save.Parameters.AddWithValue("@WarehouseId", scope.WarehouseId!.Value);
        save.Parameters.AddWithValue("@OrdersWarehouseId", scope.OrdersWarehouseId!.Value);
        save.Parameters.AddWithValue("@CustomerId", DBNull.Value);
        save.Parameters.AddWithValue("@CapturedByUserId", DBNull.Value);
        save.Parameters.AddWithValue("@ReservationTransferId", DBNull.Value);
        save.Parameters.AddWithValue("@CapturedOffline", false);
        save.Parameters.AddWithValue("@RequiresStockReview", false);
        save.Parameters.AddWithValue("@Status", (int)OrderStatus.PendingRestaurantAcceptance);
        save.Parameters.AddWithValue("@CustomerName", request.Name);
        save.Parameters.AddWithValue("@Phone", request.Phone);
        save.Parameters.Add("@Address", SqlDbType.NVarChar, 500).Value = (object?)request.Address ?? DBNull.Value;
        save.Parameters.AddWithValue("@RestaurantOrderMode", request.Mode.ToString());
        save.Parameters.Add("@PublicOrderRequestHash", SqlDbType.Binary, 32).Value = payloadHash;
        save.Parameters.AddWithValue("@PublicOrderWhatsAppNumber", scope.WhatsApp!);
        save.Parameters.AddWithValue("@Currency", priced.Quote.Currency);
        save.Parameters.AddWithValue("@Total", priced.Quote.Total);
        save.Parameters.AddWithValue("@Number", number);
        save.Parameters.AddWithValue("@ExternalStatus", nameof(OrderStatus.PendingRestaurantAcceptance));
        save.Parameters.AddWithValue("@IdempotencyKey", key);
        save.Parameters.Add("@LinesJson", SqlDbType.NVarChar, -1).Value =
            JsonSerializer.Serialize(priced.Lines, OrderCaptureJson);
        await save.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return new(new(orderId, scope.TenantId, scope.BusinessId, number, scope.WhatsApp!,
            priced.Quote.Currency, priced.Quote.Total), null);
    }

    private static async Task<PublicOrderScope> ReadPublicOrderScopeAsync(
        SqlConnection connection, SqlTransaction transaction, string publicCode, string? key, CancellationToken ct)
    {
        // A committed receipt is retrievable even when the menu is now paused or unpublished.
        // The scope comes from the menu code in both cases and never from a public request body.
        await using var command = new SqlCommand($"""
            DECLARE @BusinessId uniqueidentifier;
            IF @Key IS NOT NULL
            BEGIN
              SELECT @BusinessId=BusinessId FROM sales.RestaurantDigitalMenus WITH(READCOMMITTEDLOCK)
              WHERE PublicCode=@Code;
              IF @BusinessId IS NOT NULL
              BEGIN
                {SqlOperationalDocumentAllocator.LockOrderSeriesScopeSql}
              END
            END;

            SELECT menu.TenantId,menu.BusinessId,menu.IsPublished,menu.AcceptPickupOrders,menu.AcceptDeliveryOrders,
                   scope.WarehouseId,scope.OrdersWarehouseId,scope.RestaurantOrdersWhatsAppNumber,menu.ContentBusinessId
            FROM sales.RestaurantDigitalMenuSites menu
            LEFT JOIN sales.RestaurantDigitalMenuOrderWarehouses scope
              ON scope.BusinessId=menu.BusinessId AND scope.TenantId=menu.TenantId
            WHERE menu.PublicCode=@Code;

            IF @Key IS NOT NULL AND @BusinessId IS NOT NULL
            BEGIN
              DECLARE @IdempotencyKey nvarchar(200)=@Key, @PublicOrder bit=1;
              {SqlOrderStore.CaptureReplaySql}
            END;
            """, connection, transaction);
        command.Parameters.Add("@Code", SqlDbType.Char, 32).Value = publicCode;
        command.Parameters.Add("@Key", SqlDbType.NVarChar, 200).Value = (object?)key ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new RestaurantAccountConflictException("Este menú no recibe pedidos en este momento.");
        var scope = new PublicOrderScope(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(8),
            reader.GetBoolean(2), reader.GetBoolean(3), reader.GetBoolean(4),
            reader.IsDBNull(5) ? null : reader.GetGuid(5), reader.IsDBNull(6) ? null : reader.GetGuid(6),
            reader.IsDBNull(7) ? null : reader.GetString(7));
        if (key is not null && await reader.NextResultAsync(ct) && await reader.ReadAsync(ct))
            return scope with
            {
                Receipt = new(reader.GetGuid(0), scope.TenantId, scope.BusinessId, reader.GetString(1),
                    reader.GetString(5), reader.GetString(6), reader.GetDecimal(3)),
                RequestHash = reader.GetFieldValue<byte[]>(7)
            };
        return scope;
    }

    private static void DemandOrdering(PublicOrderScope scope, RestaurantOrderMode mode)
    {
        var acceptsMode = mode == RestaurantOrderMode.Pickup ? scope.AcceptPickup : scope.AcceptDelivery;
        if (!scope.IsPublished || !acceptsMode || scope.WarehouseId is null ||
            scope.OrdersWarehouseId is null || scope.WhatsApp is null)
            throw new RestaurantAccountConflictException("La modalidad elegida no está disponible en esta sede.");
    }

    private static async Task<PricedPublicOrder> PricePublicOrderAsync(
        SqlConnection connection, SqlTransaction transaction, PublicOrderScope scope,
        RestaurantOrderMode mode, IReadOnlyList<PublicRestaurantOrderLine> lines, CancellationToken ct)
    {
        var products = await ReadPublicOrderProductsAsync(connection, transaction, scope,
            lines.SelectMany(line => (line.Options ?? []).Select(option => option.ProductId).Prepend(line.ProductId))
                .Distinct().ToArray(), ct);
        var pricedLines = ExpandOrderOptions(lines, products);
        if (pricedLines.Any(line => !products.TryGetValue(line.ProductId, out var product) ||
            (!product.AllowsFractional && line.Quantity != decimal.Truncate(line.Quantity))))
            throw new RestaurantAccountConflictException("Algunos productos o cantidades ya no están disponibles. Actualiza la carta.");
        var priceRequests = pricedLines.Select((line, index) => new CommercePriceRequest(
            index.ToString(CultureInfo.InvariantCulture), line.ProductId, line.Quantity)).ToArray();
        IReadOnlyDictionary<string, CommercePriceResolution> prices;
        try
        {
            prices = await SqlOnlineSalesDraftStore.ResolveCommercePricesAsync(
                connection, transaction, scope.BusinessId, scope.WarehouseId!.Value, null, priceRequests, ct);
        }
        catch (OnlineSalesDraftValidationException error)
        {
            throw new RestaurantAccountConflictException(error.Message);
        }

        var currencies = prices.Values.Select(price => price.CurrencyCode).Distinct(StringComparer.Ordinal).ToArray();
        if (currencies.Length != 1)
            throw new RestaurantAccountValidationException("El pedido requiere productos de una sola moneda.");
        var quoteLines = new PublicRestaurantQuoteLine[pricedLines.Count];
        var storedLines = new PublicOrderStoredLine[pricedLines.Count];
        for (var index = 0; index < pricedLines.Count; index++)
        {
            var line = pricedLines[index];
            var product = products[line.ProductId];
            var price = prices[priceRequests[index].Key];
            var unitPrice = MonetaryRounding.CeilingLineUnitPrice(price.UnitPrice);
            var lineTotal = MonetaryRounding.RoundLineAmount(unitPrice * line.Quantity);
            quoteLines[index] = new(line.ProductId, product.Name, line.Quantity, unitPrice, lineTotal, line.Note, line.ParentLine);
            storedLines[index] = new(line.ProductId, product.Code, product.Name, line.Note, product.Unit,
                line.Quantity, unitPrice, product.UnitCost, false, 0m,
                MonetaryRounding.IncludedTaxForLine(lineTotal, product.TaxRate),
                lineTotal, JsonSerializer.Serialize(new { price.PriceSource, product.TaxRate,
                    product.TaxCode, LinePosition = index + 1, line.ParentLine, ReservedQuantity = 0m }));
        }

        var version = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { scope.BusinessId, Mode = mode, Currency = currencies[0], Lines = quoteLines })));
        return new(new(version, currencies[0], quoteLines.Sum(line => line.LineTotal), quoteLines), storedLines);
    }

    private static List<PublicOrderInputLine> ExpandOrderOptions(IReadOnlyList<PublicRestaurantOrderLine> lines,
        IReadOnlyDictionary<Guid, PublicOrderProduct> products)
    {
        var result = new List<PublicOrderInputLine>();
        foreach (var line in lines)
        {
            if (!products.TryGetValue(line.ProductId, out var product) || !product.IsOnMenu)
                throw new RestaurantAccountConflictException("Hay productos que ya no están disponibles. Actualiza la carta.");
            var choices = (line.Options ?? []).ToLookup(option => option.GroupId);
            if (choices.Any(choice => !product.Groups.Any(group => group.GroupId == choice.Key)) ||
                product.Groups.Any(group => choices[group.GroupId].Count() < group.Minimum ||
                    choices[group.GroupId].Count() > group.Maximum || choices[group.GroupId].Any(choice =>
                        !group.ProductIds.Contains(choice.ProductId) || !products.TryGetValue(choice.ProductId, out var selected) ||
                        selected.Groups.Any(nested => nested.Minimum > 0))))
                throw new RestaurantAccountConflictException($"Revisa los adicionales de {product.Name}. Su selección cambió o está incompleta.");
            var parent = result.Count + 1;
            result.Add(new(line.ProductId, line.Quantity, line.Note));
            foreach (var option in line.Options ?? [])
                result.Add(new(option.ProductId, line.Quantity * (option.Quantity ?? 1),
                    $"Adicional de {product.Name} (renglón {parent})", parent));
        }
        if (result.Count > 40 || result.Sum(line => line.Quantity) > 200)
            throw new RestaurantAccountValidationException("El pedido incluye demasiados productos o adicionales. Reduce la cantidad y vuelve a revisar.");
        return result;
    }

    private static async Task<Dictionary<Guid, PublicOrderProduct>> ReadPublicOrderProductsAsync(
        SqlConnection connection, SqlTransaction transaction, PublicOrderScope scope,
        Guid[] productIds, CancellationToken ct)
    {
        const string sql = """
            SELECT product.ProductId,COALESCE(NULLIF(product.ProductCode,N''),product.Sku,N''),
                   product.Name,COALESCE(product.BaseUnitCode,N'EA'),price.CostBasisAmount,
                   COALESCE(tax.Rate,0),COALESCE(tax.DianTaxCode,N'01'),product.AllowsFractionalSale,selected.OptionGroupsJson,
                   CAST(CASE WHEN selected.ProductId IS NOT NULL AND category.ProductCategoryId IS NOT NULL THEN 1 ELSE 0 END AS bit)
            FROM OPENJSON(@Products) requested
            JOIN dbo.Products product
              ON product.ProductId=TRY_CONVERT(uniqueidentifier,requested.value) AND product.TenantId=@TenantId
             AND product.IsActive=1 AND product.IsIngredient=0 AND product.IsGenericProduct=0 AND product.IsWeighable=0
            LEFT JOIN sales.RestaurantDigitalMenuProducts selected
              ON selected.BusinessId=@ContentBusinessId AND selected.TenantId=@TenantId AND selected.ProductId=product.ProductId
            LEFT JOIN dbo.ProductCategories category
              ON category.ProductCategoryId=product.ProductCategoryId AND category.TenantId=product.TenantId
             AND category.IsActive=1 AND category.IsBrowsable=1
            CROSS APPLY(SELECT TOP(1) COALESCE(currentPrice.CostBasisAmount,0) AS CostBasisAmount,currentPrice.Amount
              FROM dbo.ProductPrices currentPrice
              WHERE currentPrice.BusinessId=@BusinessId AND currentPrice.ProductId=product.ProductId
                AND currentPrice.IsActive=1 AND currentPrice.ValidFrom<=SYSDATETIMEOFFSET()
                AND (currentPrice.ValidUntil IS NULL OR currentPrice.ValidUntil>SYSDATETIMEOFFSET())
              ORDER BY currentPrice.ValidFrom DESC,currentPrice.ProductPriceId) price
            LEFT JOIN dbo.TaxProfiles tax ON tax.TaxProfileId=product.TaxProfileId AND tax.IsActive=1
            WHERE price.Amount>0;
            """;
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@BusinessId", scope.BusinessId);
        command.Parameters.AddWithValue("@ContentBusinessId", scope.ContentBusinessId);
        command.Parameters.AddWithValue("@TenantId", scope.TenantId);
        command.Parameters.Add("@Products", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(productIds);
        var products = new Dictionary<Guid, PublicOrderProduct>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            products.Add(reader.GetGuid(0), new(reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetDecimal(4), reader.GetDecimal(5), reader.GetString(6), reader.GetBoolean(7),
                reader.IsDBNull(8) ? [] : JsonSerializer.Deserialize<RestaurantMenuOptionGroup[]>(reader.GetString(8))!,
                reader.GetBoolean(9)));
        return products;
    }

    private sealed record PublicOrderScope(
        Guid TenantId, Guid BusinessId, Guid ContentBusinessId, bool IsPublished, bool AcceptPickup, bool AcceptDelivery,
        Guid? WarehouseId, Guid? OrdersWarehouseId, string? WhatsApp,
        PublicRestaurantOrderReceipt? Receipt = null, byte[]? RequestHash = null);

    private sealed record PublicOrderProduct(
        string Code, string Name, string Unit, decimal UnitCost, decimal TaxRate, string TaxCode, bool AllowsFractional,
        IReadOnlyList<RestaurantMenuOptionGroup> Groups, bool IsOnMenu);

    private sealed record PublicOrderInputLine(Guid ProductId, decimal Quantity, string? Note, int? ParentLine = null);

    private sealed record PricedPublicOrder(PublicRestaurantQuote Quote, IReadOnlyList<PublicOrderStoredLine> Lines);

    private static readonly JsonSerializerOptions OrderCaptureJson = new(JsonSerializerDefaults.Web);

    private sealed record PublicOrderStoredLine(
        Guid ProductId, string Code, string Name, string? Description, string UnitCode,
        decimal Quantity, decimal UnitPrice, decimal DocumentUnitCost, bool IsGenericProductSnapshot,
        decimal DiscountAmount, decimal TaxAmount, decimal LineTotal, string RawPayloadJson);
}
