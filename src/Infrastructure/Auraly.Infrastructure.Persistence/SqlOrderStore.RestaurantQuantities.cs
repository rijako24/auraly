using System.Data;
using System.Text.Json;
using Auraly.Application.Orders;
using Auraly.BuildingBlocks.Domain.Money;
using Auraly.Contracts.Inventory;
using Auraly.Contracts.Orders;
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
        var (order, lines) = await ReadRestaurantOrderForAcceptanceAsync(actor, orderId, connection, transaction, ct);
        if (order.Status is not ((int)OrderStatus.PendingRestaurantAcceptance or (int)OrderStatus.SyncFailed) ||
            order.HasInvoice || !order.Version.AsSpan().SequenceEqual(expectedVersion))
            throw new OrderConflictException("El pedido cambió. Abre el detalle actualizado.");

        var linesById = lines.ToDictionary(line => line.Demand.LineId);
        var requested = changes.ToDictionary(change => change.OrderItemId, change => change.Quantity);
        if (requested.Keys.Any(id => !linesById.ContainsKey(id)))
            throw new OrderValidationException("Revisa los productos de este pedido.");

        var deletedParents = lines.Where(line => line.ParentPosition is null && line.Position.HasValue &&
            requested.GetValueOrDefault(line.Demand.LineId, line.Demand.Quantity) == 0m)
            .Select(line => line.Position!.Value).ToHashSet();
        var updates = new List<RestaurantQuantityUpdate>();
        var returns = new Dictionary<Guid, decimal>();
        foreach (var line in lines)
        {
            var before = line.Demand.Quantity;
            var quantity = line.ParentPosition is int parent && deletedParents.Contains(parent)
                ? 0m : requested.GetValueOrDefault(line.Demand.LineId, before);
            if (quantity == before)
                continue;
            if (quantity > 0m && (!line.IsAvailable ||
                (!line.AllowsFractional && quantity != decimal.Truncate(quantity))))
                throw new OrderValidationException("El producto no está disponible o requiere una cantidad entera.");

            var retainedReservation = Math.Min(line.ReservedQuantity, quantity);
            if (retainedReservation < line.ReservedQuantity)
                returns[line.Demand.ProductId] = returns.GetValueOrDefault(line.Demand.ProductId) +
                    line.ReservedQuantity - retainedReservation;
            var discount = MonetaryRounding.RoundLineAmount(line.Discount * quantity / before);
            var total = MonetaryRounding.RoundLineAmount(line.UnitPrice * quantity - discount);
            updates.Add(new(line.Demand.LineId, quantity, retainedReservation, discount, total,
                MonetaryRounding.IncludedTaxForLine(total, line.TaxRate)));
        }
        if (updates.Count == lines.Count && updates.All(line => line.Quantity == 0m))
            throw new OrderValidationException("Conserva al menos un producto o elimina el pedido desde Pedidos.");

        if (updates.Count > 0)
        {
            var now = time.GetUtcNow();
            if (returns.Count > 0)
            {
                var transferLines = returns.Select((line, index) =>
                    new WarehouseTransferLineRequest(index + 1, line.Key, line.Value)).ToArray();
                await TransferRestaurantOrderStockAsync(actor,
                    $"restaurant-menu-quantity-edit:{orderId:N}:{Convert.ToHexString(order.Version)}",
                    new DispatchWarehouseTransferRequest(ids.NewId(), actor.BusinessId, order.OrdersWarehouseId,
                        order.WarehouseId, now, "WAREHOUSE_TRANSFER", $"Ajuste de reserva del pedido {order.Number}", transferLines),
                    connection, transaction, ct);
            }
            await SaveRestaurantQuantitiesAsync(actor, orderId, updates, now, connection, transaction, ct);
        }
        var detail = await ReadOrderDetailAsync(actor, orderId, connection, transaction, ct)
            ?? throw new OrderNotFoundException("El pedido no existe en esta sede.");
        await transaction.CommitAsync(ct);
        return detail;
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

            DELETE item FROM dbo.OrderItems item
            JOIN @Changes changed ON changed.OrderItemId=item.OrderItemId AND changed.Quantity=0
            WHERE item.BusinessId=@BusinessId AND item.OrderId=@OrderId;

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
