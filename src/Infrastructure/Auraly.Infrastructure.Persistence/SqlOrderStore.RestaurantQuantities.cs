using System.Data;
using System.Text.Json;
using Auraly.Application.Orders;
using Auraly.BuildingBlocks.Domain.Money;
using Auraly.Contracts.Inventory;
using Auraly.Contracts.Orders;
using Auraly.Domain.Inventory;
using Auraly.Domain.Orders;
using Auraly.Platform.Domain.Enums;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed partial class SqlOrderStore
{
    public async Task<OrderDetail> UpdateRestaurantOrderQuantitiesAsync(
        OrderActor actor, Guid orderId, byte[] expectedVersion,
        IReadOnlyList<RestaurantOrderQuantity> changes, CancellationToken ct)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var now = time.GetUtcNow();
        var (order, lines) = await ReadRestaurantOrderForAcceptanceAsync(actor, orderId, now, connection, transaction, ct, editing: true);
        var accepted = order.IsRestaurantSite && order.Status is (int)OrderStatus.Confirmed or (int)OrderStatus.Synced;
        if ((!accepted && order.Status is not ((int)OrderStatus.PendingRestaurantAcceptance or (int)OrderStatus.SyncFailed)) ||
            order.HasInvoice || order.HasActiveCheckout || !order.Version.AsSpan().SequenceEqual(expectedVersion))
            throw new OrderConflictException("El pedido cambió. Abre el detalle actualizado.");
        if (accepted && !order.HasAvailableWarehouses)
            throw new OrderConflictException("La bodega de origen o de pedidos dejó de estar disponible.");

        var linesById = lines.ToDictionary(line => line.Demand.LineId);
        var requested = changes.ToDictionary(change => change.OrderItemId, change => change.Quantity);
        if (requested.Keys.Any(id => !linesById.ContainsKey(id)))
            throw new OrderValidationException("Revisa los productos de este pedido.");

        var deletedParents = lines.Where(line => line.ParentPosition is null && line.Position.HasValue &&
            requested.GetValueOrDefault(line.Demand.LineId, line.Demand.Quantity) == 0m)
            .Select(line => line.Position!.Value).ToHashSet();
        var commanded = accepted && requested.Any(change => change.Value < linesById[change.Key].Demand.Quantity)
            ? await ReadCommandedOrderQuantitiesAsync(connection, transaction, actor.BusinessId, orderId, ct) : [];
        var updates = new List<RestaurantQuantityUpdate>();
        var returns = new List<InventoryDemandLine>();
        var reserves = new List<InventoryDemandLine>();
        foreach (var line in lines)
        {
            var before = line.Demand.Quantity;
            var quantity = line.ParentPosition is int parent && deletedParents.Contains(parent)
                ? 0m : requested.GetValueOrDefault(line.Demand.LineId, before);
            if (quantity == before)
                continue;
            if (quantity < before && quantity < commanded.GetValueOrDefault(line.Demand.LineId))
                throw new OrderConflictException($"{line.Name} ya se envió a cocina. No se puede reducir su cantidad ni devolver la reserva desde el pedido.");
            if (quantity > 0m && (!line.IsAvailable ||
                (!line.AllowsFractional && quantity != decimal.Truncate(quantity))))
                throw new OrderValidationException("El producto no está disponible o requiere una cantidad entera.");

            var retainedReservation = accepted && line.Demand.ManagesStock ? quantity : Math.Min(line.ReservedQuantity, quantity);
            var reservationDelta = retainedReservation - line.ReservedQuantity;
            if (reservationDelta < 0)
                returns.Add(line.Demand with { Quantity = -reservationDelta });
            else if (reservationDelta > 0)
                reserves.Add(line.Demand with { Quantity = reservationDelta });
            var discount = MonetaryRounding.RoundLineAmount(line.Discount * quantity / before);
            var total = MonetaryRounding.RoundLineAmount(line.UnitPrice * quantity - discount);
            updates.Add(new(line.Demand.LineId, quantity, retainedReservation, discount, total,
                MonetaryRounding.IncludedTaxForLine(total, line.TaxRate)));
        }
        if (updates.Count == lines.Count && updates.All(line => line.Quantity == 0m))
            throw new OrderValidationException("Conserva al menos un producto o elimina el pedido desde Pedidos.");

        if (reserves.Count > 0 && !order.AllowsNegativeStock)
        {
            var available = lines.GroupBy(line => line.Demand.InventoryProductId)
                .ToDictionary(group => group.Key, group => group.First().OnHand);
            foreach (var returned in InventoryDemandResolver.Resolve(returns))
                available[returned.InventoryProductId] += returned.RequiredInventoryQuantity;
            var shortage = InventoryDemandResolver.AllocateWholeLines(reserves, available)
                .FirstOrDefault(allocation => !allocation.CanReserve);
            if (shortage is not null)
            {
                var name = linesById[shortage.Line.LineId].Name;
                var availableQuantity = InventoryDemandResolver.InProductUnits(shortage.AvailableInventoryQuantity, shortage.Line.InventoryFactor);
                throw new OrderConflictException($"{name}: necesitas reservar {shortage.Line.Quantity:0.###} adicionales y hay {availableQuantity:0.###} disponibles. El pedido conserva su reserva anterior.");
            }
        }

        if (updates.Count > 0)
        {
            async Task TransferAsync(IReadOnlyList<InventoryDemandLine> items, Guid source, Guid destination,
                string action, string label)
            {
                if (items.Count == 0) return;
                var transferLines = items.GroupBy(line => line.ProductId).Select((group, index) =>
                    new WarehouseTransferLineRequest(index + 1, group.Key, group.Sum(line => line.Quantity))).ToArray();
                await TransferRestaurantOrderStockAsync(actor,
                    $"restaurant-menu-quantity-edit-{action}:{orderId:N}:{Convert.ToHexString(order.Version)}",
                    new DispatchWarehouseTransferRequest(ids.NewId(), actor.BusinessId, source,
                        destination, now, "WAREHOUSE_TRANSFER", $"{label} del pedido {order.Number}", transferLines),
                    connection, transaction, ct);
            }
            await TransferAsync(returns, order.OrdersWarehouseId, order.WarehouseId, "return", "Devolución de reserva");
            await TransferAsync(reserves, order.WarehouseId, order.OrdersWarehouseId, "reserve", "Ajuste de reserva");
            await SaveRestaurantQuantitiesAsync(actor, orderId, updates, now, connection, transaction, ct);
        }
        var detail = await ReadOrderDetailAsync(actor, orderId, connection, transaction, ct)
            ?? throw new OrderNotFoundException("El pedido no existe en esta sede.");
        await transaction.CommitAsync(ct);
        return detail;
    }

    private static async Task<Dictionary<Guid, decimal>> ReadCommandedOrderQuantitiesAsync(
        SqlConnection connection, SqlTransaction transaction, Guid businessId, Guid orderId, CancellationToken ct)
    {
        await using var command = new SqlCommand("""
            SELECT line.OrderItemId,SUM(line.Quantity)
            FROM sales.RestaurantCommandLines line
            JOIN sales.RestaurantCommandCards card ON card.CardId=line.CardId AND card.BusinessId=@BusinessId
            WHERE line.OrderId=@OrderId AND line.OrderItemId IS NOT NULL AND card.State<>N'Cancelled'
            GROUP BY line.OrderItemId;
            """, connection, transaction);
        command.Parameters.AddRange([P("@BusinessId", businessId), P("@OrderId", orderId)]);
        var quantities = new Dictionary<Guid, decimal>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) quantities.Add(reader.GetGuid(0), reader.GetDecimal(1));
        return quantities;
    }

    private async Task SaveRestaurantQuantitiesAsync(OrderActor actor, Guid orderId,
        IReadOnlyList<RestaurantQuantityUpdate> updates, DateTimeOffset now,
        SqlConnection connection, SqlTransaction transaction, CancellationToken ct)
    {
        const string sql = """
            DECLARE @Changes TABLE(OrderItemId uniqueidentifier PRIMARY KEY,Quantity decimal(19,6),
                ReservedQuantity decimal(19,6),DiscountAmount decimal(18,2),LineTotal decimal(18,2),TaxAmount decimal(18,2));
            INSERT @Changes
            SELECT OrderItemId,Quantity,ReservedQuantity,DiscountAmount,LineTotal,TaxAmount
            FROM OPENJSON(@Updates) WITH(OrderItemId uniqueidentifier,Quantity decimal(19,6),
                ReservedQuantity decimal(19,6),DiscountAmount decimal(18,2),LineTotal decimal(18,2),TaxAmount decimal(18,2));

            UPDATE item
            SET Quantity=changed.Quantity,DiscountAmount=changed.DiscountAmount,LineTotal=changed.LineTotal,
                TaxAmount=changed.TaxAmount,UpdatedAt=@Now,
                RawPayloadJson=JSON_MODIFY(item.RawPayloadJson,'$.ReservedQuantity',changed.ReservedQuantity)
            FROM dbo.OrderItems item
            JOIN @Changes changed ON changed.OrderItemId=item.OrderItemId AND changed.Quantity>0
            WHERE item.BusinessId=@BusinessId AND item.OrderId=@OrderId;

            UPDATE item SET RemovedAt=@Now,UpdatedAt=@Now
            FROM dbo.OrderItems item
            JOIN @Changes changed ON changed.OrderItemId=item.OrderItemId AND changed.Quantity=0
            WHERE item.BusinessId=@BusinessId AND item.OrderId=@OrderId AND item.RemovedAt IS NULL
              AND EXISTS(SELECT 1 FROM sales.RestaurantCommandLines commandLine
                         WHERE commandLine.OrderId=@OrderId AND commandLine.OrderItemId=item.OrderItemId);

            DELETE item FROM dbo.OrderItems item
            JOIN @Changes changed ON changed.OrderItemId=item.OrderItemId AND changed.Quantity=0
            WHERE item.BusinessId=@BusinessId AND item.OrderId=@OrderId AND item.RemovedAt IS NULL;

            UPDATE dbo.Orders
            SET Subtotal=totals.Subtotal,DiscountTotal=totals.DiscountTotal,Total=totals.Total,UpdatedAt=@Now
            FROM dbo.Orders orders
            CROSS APPLY (
                SELECT SUM(CONVERT(decimal(19,4),Quantity*UnitPrice)) Subtotal,
                       SUM(DiscountAmount) DiscountTotal,SUM(LineTotal) Total
                FROM dbo.OrderItems item
                WHERE item.BusinessId=orders.BusinessId AND item.OrderId=orders.OrderId AND item.RemovedAt IS NULL
            ) totals
            WHERE orders.BusinessId=@BusinessId AND orders.OrderId=@OrderId;

            INSERT dbo.AuditLogs (AuditLogId,UserId,TenantId,BusinessId,Action,EntityType,EntityId,Timestamp)
            VALUES(@AuditId,@UserId,@TenantId,@BusinessId,N'Order.RestaurantQuantitiesUpdated',N'Order',CONVERT(nvarchar(100),@OrderId),@Now);
            """;
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddRange([
            P("@OrderId", orderId), P("@BusinessId", actor.BusinessId), P("@TenantId", actor.TenantId),
            P("@UserId", actor.UserId), P("@AuditId", ids.NewId()), P("@Now", now.UtcDateTime),
            P("@Updates", JsonSerializer.Serialize(updates))
        ]);
        await command.ExecuteNonQueryAsync(ct);
    }

    private sealed record RestaurantQuantityUpdate(Guid OrderItemId, decimal Quantity, decimal ReservedQuantity,
        decimal DiscountAmount, decimal LineTotal, decimal TaxAmount);
}
