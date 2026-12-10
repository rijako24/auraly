using System.Data;
using System.Text.Json;
using Auraly.Application.Inventory;
using Auraly.Application.Orders;
using Auraly.Application.Sales;
using Auraly.Contracts.Inventory;
using Auraly.Contracts.Orders;
using Auraly.Domain.Inventory;
using Auraly.Domain.Orders;
using Auraly.Platform.Domain.Enums;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed partial class SqlOrderStore
{
    public async Task<RestaurantOrderAcceptance> AcceptRestaurantOrderAsync(
        OrderActor actor, Guid orderId, byte[] expectedVersion, CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);
        var (order, lines) = await ReadRestaurantOrderForAcceptanceAsync(
            actor, orderId, time.GetUtcNow(), connection, transaction, cancellationToken);
        var inReview = order.Status == (int)OrderStatus.SyncFailed;
        var hasExpectedVersion = order.Version.AsSpan().SequenceEqual(expectedVersion);
        if (order.Status is (int)OrderStatus.Confirmed or (int)OrderStatus.Synced ||
            (inReview && !hasExpectedVersion))
        {
            await transaction.CommitAsync(cancellationToken);
            return new(orderId, OrderRules.CanonicalStatus(order.DisplayStatus, order.HasInvoice,
                order.ProcessingStatus, order.JobStatus), OrderRules.CanInvoice(order.Status, true, order.HasInvoice),
                lines.Select(line => new RestaurantOrderReservation(line.Demand.LineId, line.ReservedQuantity)).ToArray(),
                inReview ? Convert.ToBase64String(order.Version) : null,
                inReview ? DescribeOrderStock(lines) : null,
                !inReview && order.IsRestaurantSite && !order.HasInvoice ? Convert.ToBase64String(order.Version) : null);
        }
        if ((!inReview && order.Status != (int)OrderStatus.PendingRestaurantAcceptance) || order.HasInvoice || !hasExpectedVersion)
            throw new OrderConflictException("El pedido cambió. Abre el detalle actualizado.");
        if (!order.HasAvailableWarehouses || lines.Count == 0 || lines.Any(line => !line.IsAvailable))
            throw new OrderConflictException("La bodega de origen o algún producto del pedido dejó de estar disponible.");

        var available = RestaurantStockAvailable(lines);
        var unreserved = lines.SelectMany(line => line.ReservationDelta(line.Demand.Quantity, line.ReservedQuantity)).ToArray();
        var reservable = order.AllowsNegativeStock ? unreserved : InventoryDemandResolver.AllocateWholeLines(unreserved, available)
            .Where(value => value.CanReserve).Select(value => value.Line).ToArray();
        var selected = reservable.Select(value => value.LineId).ToHashSet();
        var reservationsByItem = lines.Where(line => selected.Contains(line.Demand.LineId))
            .ToDictionary(line => line.Demand.LineId, line => line.Demand.Quantity - line.ReservedQuantity);
        var needsReview = unreserved.Length != reservable.Length;
        var reservations = lines.Select(line => new RestaurantOrderReservation(
            line.Demand.LineId, line.ReservedQuantity + reservationsByItem.GetValueOrDefault(line.Demand.LineId))).ToArray();
        if (inReview && needsReview && reservable.Length == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return new(orderId, "InReview", false, reservations, Convert.ToBase64String(order.Version),
                DescribeOrderStock(lines));
        }
        Guid? transferId = null;
        if (reservable.Length > 0)
        {
            var transferLines = reservable.GroupBy(value => value.ProductId)
                .Select((group, index) => new WarehouseTransferLineRequest(
                    index + 1, group.Key, group.Sum(value => value.Quantity))).ToArray();
            transferId = ids.NewId();
            var key = $"restaurant-menu-reservation:{orderId:N}:{Convert.ToHexString(order.Version)}";
            await TransferRestaurantOrderStockAsync(actor, key,
                new DispatchWarehouseTransferRequest(transferId.Value, actor.BusinessId, order.WarehouseId,
                    order.OrdersWarehouseId, time.GetUtcNow(), "WAREHOUSE_TRANSFER",
                    $"Reserva del pedido {order.Number}", transferLines),
                connection, transaction, cancellationToken);
        }

        var now = time.GetUtcNow();
        if (!needsReview)
        {
            try
            {
                await SqlRestaurantAccountStore.SendOrderToKitchenAsync(connection, transaction,
                    new(actor.UserId, actor.TenantId, actor.BusinessId, actor.Permissions), orderId,
                    now, cancellationToken);
            }
            catch (RestaurantAccountConflictException error)
            {
                throw new OrderConflictException(error.Message);
            }
        }
        const string saveSql = """
            DECLARE @Updated TABLE(Status int,RowVersion binary(8));
            UPDATE dbo.Orders
            SET Status=CASE WHEN @NeedsReview=1 THEN 5 ELSE 2 END,
                RequiresStockReview=@NeedsReview,ReservationTransferId=COALESCE(@TransferId,ReservationTransferId),
                ExternalStatus=@ExternalStatus,UpdatedAt=@Now
            OUTPUT inserted.Status,inserted.RowVersion INTO @Updated
            WHERE OrderId=@OrderId AND BusinessId=@BusinessId AND Status IN (5,8) AND RowVersion=@Version;
            IF @@ROWCOUNT<>1 THROW 51304,N'El pedido cambió. Abre el detalle actualizado.',1;

            UPDATE item
            SET RawPayloadJson=JSON_MODIFY(JSON_MODIFY(item.RawPayloadJson,'$.ReservedQuantity',reserved.ReservedQuantity),
                    '$.ReservedRecipeVersionId',reserved.RecipeVersionId),
                UpdatedAt=@Now
            FROM dbo.OrderItems item
            JOIN OPENJSON(@Reservations)
                WITH(OrderItemId uniqueidentifier,ReservedQuantity decimal(19,6),RecipeVersionId nvarchar(36)) reserved
              ON reserved.OrderItemId=item.OrderItemId
            WHERE item.BusinessId=@BusinessId AND item.OrderId=@OrderId;

            INSERT dbo.AuditLogs (AuditLogId,UserId,TenantId,BusinessId,Action,EntityType,EntityId,Timestamp)
            VALUES(@AuditId,@UserId,@TenantId,@BusinessId,N'Order.RestaurantAccepted',N'Order',CONVERT(nvarchar(100),@OrderId),@Now);
            SELECT CASE WHEN Status=2 THEN sales.RestaurantOrderKitchenStatus(@BusinessId,@OrderId) ELSE Status END,RowVersion FROM @Updated;
            """;
        await using var save = new SqlCommand(saveSql, connection, transaction);
        save.Parameters.AddRange([
            P("@OrderId", orderId), P("@BusinessId", actor.BusinessId), P("@TenantId", actor.TenantId),
            P("@UserId", actor.UserId), P("@AuditId", ids.NewId()),
            P("@NeedsReview", needsReview), P("@TransferId", transferId),
            P("@ExternalStatus", needsReview ? "StockReview" : transferId.HasValue ? "InventoryTransferProcessed" : "Confirmed"),
            P("@Now", now.UtcDateTime), P("@Version", expectedVersion),
            P("@Reservations", JsonSerializer.Serialize(lines.Zip(reservations, (line, reservation) => new
            {
                reservation.OrderItemId, reservation.ReservedQuantity, line.RecipeVersionId
            })))
        ]);
        int status;
        string version;
        try
        {
            await using var reader = await save.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new OrderConflictException("El pedido cambió. Abre el detalle actualizado.");
            status = reader.GetInt32(0);
            version = Convert.ToBase64String(reader.GetFieldValue<byte[]>(1));
        }
        catch (SqlException error) when (error.Number == 51304)
        {
            throw new OrderConflictException(error.Message);
        }
        await transaction.CommitAsync(cancellationToken);
        if (!needsReview)
            await synchronization.DispatchPendingAsync(actor.TenantId, actor.BusinessId, CancellationToken.None);
        return new(orderId, OrderRules.CanonicalStatus(status, false), !needsReview, reservations, needsReview ? version : null,
            needsReview ? DescribeOrderStock(lines, reservationsByItem) : null,
            !needsReview && order.IsRestaurantSite ? version : null);
    }

    private static async Task<(RestaurantOrderForAcceptance Order, IReadOnlyList<RestaurantOrderStock> Lines)> ReadRestaurantOrderForAcceptanceAsync(
        OrderActor actor, Guid orderId, DateTimeOffset now, SqlConnection connection, SqlTransaction transaction, CancellationToken ct,
        bool editing = false)
    {
        const string sql = """
            EXEC dbo.InventoryProcessingSequenceRequireCurrent @BusinessId,@RequireCurrent=0;
            SELECT orders.Status,orders.RowVersion,orders.WarehouseId,orders.OrdersWarehouseId,
                   orders.ExternalDocumentNumber,CAST(CASE WHEN link.OrderId IS NULL THEN 0 ELSE 1 END AS bit),
                   document.ProcessingStatus,job.Status,CAST(COALESCE(source.AllowNegativeStockSales,0) AS bit),
                   CAST(CASE WHEN source.WarehouseId IS NOT NULL AND pending.WarehouseId IS NOT NULL THEN 1 ELSE 0 END AS bit),
                   CASE WHEN orders.Status IN(2,4) AND link.OrderId IS NULL
                        THEN sales.RestaurantOrderKitchenStatus(orders.BusinessId,orders.OrderId) ELSE orders.Status END,
                   CAST(CASE WHEN business.IsActive=1 AND business.PointOfSaleMode=N'RestaurantBar' THEN 1 ELSE 0 END AS bit),
                   CAST(CASE WHEN @Editing=1 AND (EXISTS(SELECT 1 FROM dbo.OrderClaims claim WITH(UPDLOCK,HOLDLOCK)
                           WHERE claim.OrderId=orders.OrderId AND claim.ReleasedAt IS NULL
                             AND (claim.ExpiresAt>@Now OR claim.CheckoutDocumentId IS NOT NULL))
                        OR EXISTS(SELECT 1 FROM dbo.OnlineSalesCheckoutReceipts receipt
                           WHERE receipt.BusinessId=orders.BusinessId AND receipt.SourceOrderId=orders.OrderId AND receipt.Status=N'Prepared'))
                        THEN 1 ELSE 0 END AS bit)
            FROM dbo.Orders orders WITH(UPDLOCK,HOLDLOCK)
            JOIN dbo.Businesses business
              ON business.BusinessId=orders.BusinessId AND business.TenantId=@TenantId
            LEFT JOIN dbo.Warehouses source
              ON source.BusinessId=orders.BusinessId AND source.WarehouseId=orders.WarehouseId
             AND source.IsActive=1 AND source.UseForSales=1 AND source.IsSystem=0
            LEFT JOIN dbo.Warehouses pending
              ON pending.BusinessId=orders.BusinessId AND pending.WarehouseId=orders.OrdersWarehouseId
             AND pending.IsActive=1 AND pending.IsSystem=1 AND pending.Code=N'PED'
            LEFT JOIN dbo.OrderInvoiceLinks link ON link.OrderId=orders.OrderId
            LEFT JOIN dbo.SalesDocuments document ON document.DocumentId=link.DocumentId
            LEFT JOIN dbo.DocumentProcessingJobs job
              ON job.DocumentId=document.DocumentId AND job.DocumentType=document.DocumentType
            WHERE orders.OrderId=@OrderId AND orders.BusinessId=@BusinessId AND orders.Source=3;
            """ + "\n" + OrderStockLinesSql;
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddRange([
            P("@OrderId", orderId), P("@BusinessId", actor.BusinessId), P("@TenantId", actor.TenantId),
            P("@Now", now), P("@Editing", editing)
        ]);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new OrderNotFoundException("El pedido de restaurante no existe en esta sede.");
        var order = new RestaurantOrderForAcceptance(reader.GetInt32(0), reader.GetFieldValue<byte[]>(1),
            reader.GetGuid(2), reader.GetGuid(3), reader.GetString(4), reader.GetBoolean(5),
            NullableString(reader, 6), NullableString(reader, 7), reader.GetBoolean(8), reader.GetBoolean(9), reader.GetInt32(10),
            reader.GetBoolean(11), reader.GetBoolean(12));
        await reader.NextResultAsync(ct);
        return (order, await ReadOrderStockLinesAsync(reader, ct));
    }

    private const string OrderStockLinesSql = """
            SELECT item.OrderItemId,item.ProductId,item.Quantity,COALESCE(link.ParentProductId,item.ProductId),
                   COALESCE(link.InventoryFactor,1),COALESCE(balance.QuantityOnHand,0),
                   CAST(CASE WHEN product.ManageStock=1 OR link.ProductLinkId IS NOT NULL THEN 1 ELSE 0 END AS bit),
                   CAST(CASE WHEN product.ProductId IS NOT NULL AND product.IsActive=1 AND product.IsIngredient=0 THEN 1 ELSE 0 END AS bit),
                   COALESCE(TRY_CONVERT(decimal(19,6),JSON_VALUE(item.RawPayloadJson,'$.ReservedQuantity')),0),
                   CAST(COALESCE(product.AllowsFractionalSale,0) AS bit),
                   TRY_CONVERT(int,JSON_VALUE(item.RawPayloadJson,'$.LinePosition')),
                   TRY_CONVERT(int,JSON_VALUE(item.RawPayloadJson,'$.ParentLine')),
                   item.UnitPrice,item.DiscountAmount,
                   COALESCE(TRY_CONVERT(decimal(9,4),JSON_VALUE(item.RawPayloadJson,'$.TaxRate')),0),item.ProductNameSnapshot,
                   recipe.VersionId,ingredient.InventoryProductId,ingredient.InventoryFactor,COALESCE(componentBalance.QuantityOnHand,0),
                   CAST(CASE WHEN ingredientProduct.IsActive=1 AND ingredient.ManageStock=1 THEN 1 ELSE 0 END AS bit),
                   CAST(CASE WHEN recipe.VersionId IS NOT NULL AND (product.ManageStock=1 OR link.ProductLinkId IS NOT NULL) THEN 1 ELSE 0 END AS bit)
            FROM dbo.OrderItems item
            JOIN dbo.Orders orders ON orders.OrderId=item.OrderId AND orders.BusinessId=item.BusinessId
            LEFT JOIN dbo.Products product ON product.ProductId=item.ProductId AND product.TenantId=@TenantId
            LEFT JOIN dbo.ProductLinks link
              ON link.ChildProductId=product.ProductId AND link.TenantId=@TenantId
             AND link.IsActive=1 AND link.SharesInventory=1
            LEFT JOIN dbo.InventoryBalances balance
              ON balance.BusinessId=item.BusinessId AND balance.WarehouseId=orders.WarehouseId
             AND balance.ProductId=COALESCE(link.ParentProductId,item.ProductId)
            OUTER APPLY (
                SELECT TOP(1) v.ProductRecipeVersionId,v.IsEnabled
                FROM catalog.ProductCompositionVersions v
                WHERE v.TenantId=@TenantId AND v.ProductId=item.ProductId
                  AND orders.Status IN (5,8) AND product.ManageStock=0 AND link.ProductLinkId IS NULL
                ORDER BY v.Version DESC
            ) latest
            CROSS APPLY (SELECT COALESCE(
                TRY_CONVERT(uniqueidentifier,JSON_VALUE(item.RawPayloadJson,'$.ReservedRecipeVersionId')),
                CASE WHEN latest.IsEnabled=1 THEN latest.ProductRecipeVersionId END) VersionId) recipe
            OUTER APPLY (
                SELECT demand.InventoryProductId,demand.InventoryFactor,demand.ManageStock,demand.ComponentLineNumber
                FROM inventory.ProductConsumption(@TenantId,item.ProductId,0,recipe.VersionId) demand
                WHERE recipe.VersionId IS NOT NULL AND demand.IsComponent=1
            ) ingredient
            LEFT JOIN dbo.Products ingredientProduct
              ON ingredientProduct.TenantId=@TenantId AND ingredientProduct.ProductId=ingredient.InventoryProductId
            LEFT JOIN dbo.InventoryBalances componentBalance
              ON componentBalance.BusinessId=item.BusinessId AND componentBalance.WarehouseId=orders.WarehouseId
             AND componentBalance.ProductId=ingredient.InventoryProductId
            WHERE item.BusinessId=@BusinessId AND item.OrderId=@OrderId AND orders.Source IN(1,3) AND item.RemovedAt IS NULL
            ORDER BY TRY_CONVERT(int,JSON_VALUE(item.RawPayloadJson,'$.LinePosition')),item.OrderItemId,ingredient.ComponentLineNumber;
            """;

    private static async Task<IReadOnlyList<RestaurantOrderStock>> ReadOrderStockLinesAsync(
        SqlDataReader reader, CancellationToken ct)
    {
        var lines = new Dictionary<Guid, RestaurantOrderStock>();
        while (await reader.ReadAsync(ct))
        {
            var itemId = reader.GetGuid(0);
            var recipe = reader.IsDBNull(16) ? (Guid?)null : reader.GetGuid(16);
            var quantity = reader.GetDecimal(2);
            var isAvailable = reader.GetBoolean(7) && !reader.GetBoolean(21) &&
                (recipe is null || (!reader.IsDBNull(17) && reader.GetBoolean(20) &&
                    InventoryDemandResolver.RoundReservationQuantity(reader.GetDecimal(18),quantity) > 0m));
            if (!lines.TryGetValue(itemId, out var line))
            {
                var productId = reader.IsDBNull(1) ? Guid.Empty : reader.GetGuid(1);
                var inventoryProductId = reader.IsDBNull(3) ? Guid.Empty : reader.GetGuid(3);
                line = new(new InventoryDemandLine(itemId, productId, inventoryProductId,
                    reader.GetDecimal(4), quantity, reader.GetBoolean(6)), reader.GetDecimal(5),
                    isAvailable, reader.GetDecimal(8), reader.GetBoolean(9), reader.IsDBNull(10) ? null : reader.GetInt32(10),
                    reader.IsDBNull(11) ? null : reader.GetInt32(11), reader.GetDecimal(12), reader.GetDecimal(13),
                    reader.GetDecimal(14), reader.GetString(15), recipe, []);
                lines.Add(itemId, line);
            }
            if (!isAvailable && line.IsAvailable)
                lines[itemId] = line with { IsAvailable = false };
            if (!reader.IsDBNull(17))
                line.Components.Add(new(reader.GetGuid(17), reader.GetDecimal(18), reader.GetDecimal(19)));
        }
        return lines.Values.ToArray();
    }

    private static IReadOnlyList<RestaurantOrderStockIssue> DescribeOrderStock(
        IReadOnlyList<RestaurantOrderStock> lines, IReadOnlyDictionary<Guid, decimal>? reservedNow = null)
    {
        var available = RestaurantStockAvailable(lines);
        var pending = new List<InventoryDemandLine>();
        var remainingByItem = new Dictionary<Guid, decimal>();
        var unavailable = new List<RestaurantOrderStockIssue>();
        foreach (var line in lines)
        {
            var demand = line.Demand;
            var newlyReserved = reservedNow?.GetValueOrDefault(demand.LineId) ?? 0m;
            foreach (var reserved in line.ReservationDelta(line.ReservedQuantity + newlyReserved, line.ReservedQuantity))
                available[reserved.InventoryProductId] -= reserved.RequiredInventoryQuantity;
            var remaining = Math.Max(0m, demand.Quantity - line.ReservedQuantity - newlyReserved);
            if (!line.IsAvailable)
                unavailable.Add(new(demand.LineId, remaining, 0m, remaining, false));
            else if (remaining > 0)
            {
                remainingByItem.Add(demand.LineId, remaining);
                pending.AddRange(line.ReservationDelta(demand.Quantity, line.ReservedQuantity + newlyReserved));
            }
        }
        var review = InventoryDemandResolver.AllocateWholeLines(pending, available)
            .GroupBy(allocation => allocation.Line.LineId).Select(group =>
        {
            var remaining = remainingByItem[group.Key];
            var quantityAvailable = group.Min(allocation => Math.Max(0m,
                allocation.AvailableInventoryQuantity * remaining / allocation.RequiredInventoryQuantity));
            return new RestaurantOrderStockIssue(group.Key, remaining, quantityAvailable,
                Math.Max(0m, remaining - quantityAvailable), true);
        });
        return unavailable.Concat(review).ToArray();
    }

    private sealed record RestaurantOrderForAcceptance(
        int Status, byte[] Version, Guid WarehouseId, Guid OrdersWarehouseId, string Number,
        bool HasInvoice, string? ProcessingStatus, string? JobStatus, bool AllowsNegativeStock, bool HasAvailableWarehouses,
        int DisplayStatus, bool IsRestaurantSite, bool HasActiveCheckout);

    private sealed record RestaurantOrderStock(
        InventoryDemandLine Demand, decimal OnHand, bool IsAvailable, decimal ReservedQuantity,
        bool AllowsFractional, int? Position, int? ParentPosition, decimal UnitPrice, decimal Discount, decimal TaxRate, string Name,
        Guid? RecipeVersionId, List<RestaurantStockComponent> Components)
    {
        public bool ManagesStock => Demand.ManagesStock || RecipeVersionId is not null;

        public IEnumerable<InventoryDemandLine> ReservationDelta(decimal quantity, decimal reserved)
        {
            if (quantity <= reserved) yield break;
            if (RecipeVersionId is null)
            {
                if (Demand.ManagesStock) yield return Demand with { Quantity = quantity - reserved };
                yield break;
            }
            foreach (var component in Components)
            {
                var delta = InventoryDemandResolver.RoundReservationQuantity(component.Factor,quantity)
                    - InventoryDemandResolver.RoundReservationQuantity(component.Factor,reserved);
                if (delta > 0m)
                    yield return new(Demand.LineId, component.ProductId, component.ProductId, 1m, delta, true);
            }
        }
    }

    private sealed record RestaurantStockComponent(Guid ProductId, decimal Factor, decimal OnHand);

    private static Dictionary<Guid, decimal> RestaurantStockAvailable(IEnumerable<RestaurantOrderStock> lines) => lines
        .SelectMany(line => line.RecipeVersionId is not null ? line.Components :
            line.Demand.ManagesStock ? [new RestaurantStockComponent(line.Demand.InventoryProductId, line.Demand.InventoryFactor, line.OnHand)] : [])
        .GroupBy(component => component.ProductId)
        .ToDictionary(group => group.Key, group => group.First().OnHand);

    private async Task TransferRestaurantOrderStockAsync(OrderActor actor, string key,
        DispatchWarehouseTransferRequest request, SqlConnection connection, SqlTransaction transaction, CancellationToken ct)
    {
        var identity = new InventoryUserIdentity(actor.UserId, actor.TenantId, actor.BusinessId,
            new HashSet<string>([InventoryPermissionCodes.DispatchTransfer, "inventory.system-warehouses.use"],
                StringComparer.Ordinal));
        try
        {
            await inventory.ConfirmSystemTransferAtomicallyAsync(identity, key, request, connection, transaction, ct);
        }
        catch (InventoryValidationException error)
        {
            throw new OrderConflictException(error.Message);
        }
        catch (InventoryConflictException error)
        {
            throw new OrderConflictException(error.Message);
        }
    }
}
