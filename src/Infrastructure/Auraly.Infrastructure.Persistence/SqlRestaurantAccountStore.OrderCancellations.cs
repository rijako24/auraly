using System.Data;
using Auraly.Application.DocumentProcessing;
using Auraly.Application.Inventory;
using Auraly.Application.Sales;
using Auraly.Contracts.Inventory;
using Auraly.Contracts.Sales;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed partial class SqlRestaurantAccountStore
{
    private static async Task<RestaurantAccount?> DemandCancellationOriginAsync(SqlConnection connection,
        SqlTransaction transaction, RestaurantAccountActor actor, RestaurantCancellation cancellation, CancellationToken ct)
    {
        if (cancellation.AccountId is Guid accountId)
        {
            var account = await FindAsync(connection, transaction, actor, accountId, true, ct);
            return account?.Status == "Open" ? account : throw new RestaurantAccountConflictException("La cuenta ya no está disponible.");
        }

        await using var command = new SqlCommand("""
            SELECT orders.OrderId FROM dbo.Orders orders WITH(UPDLOCK,HOLDLOCK)
            JOIN dbo.Businesses business ON business.BusinessId=orders.BusinessId AND business.TenantId=@TenantId
            WHERE orders.OrderId=@OrderId AND orders.BusinessId=@BusinessId AND orders.Source=3 AND orders.Status=6;
            """, connection, transaction);
        AddScope(command, actor);
        command.Parameters.AddWithValue("@OrderId", cancellation.OrderId!.Value);
        if (await command.ExecuteScalarAsync(ct) is not Guid)
            throw new RestaurantAccountConflictException("El pedido anulado ya no está disponible en esta sede.");
        return null;
    }

    private static async Task<OrderCancellationStock> ReadOrderCancellationStockAsync(SqlConnection connection,
        SqlTransaction? transaction, RestaurantAccountActor actor, RestaurantCancellation cancellation, CancellationToken ct)
    {
        await using var command = new SqlCommand("""
            SELECT orders.WarehouseId,orders.OrdersWarehouseId,orders.ExternalDocumentNumber,
                   product.ProductId,COALESCE(component.InventoryProductId,product.ProductId),
                   COALESCE(ingredient.Name,product.Name),COALESCE(component.InventoryFactor,1),
                   CAST(CASE WHEN recipe.VersionId IS NULL AND own.ManageStock=1 THEN 1 ELSE 0 END AS bit),
                   CAST(CASE WHEN recipe.VersionId IS NULL THEN 0 ELSE 1 END AS bit),
                   CASE WHEN item.RemovedAt IS NOT NULL THEN 0
                        WHEN recipe.VersionId IS NOT NULL AND frozen.VersionId IS NULL THEN 0
                        WHEN reserved.Quantity>@Quantity THEN @Quantity ELSE reserved.Quantity END,orders.CostCenterId
            FROM dbo.Orders orders
            JOIN dbo.Businesses business ON business.BusinessId=orders.BusinessId AND business.TenantId=@TenantId
            JOIN dbo.OrderItems item ON item.OrderId=orders.OrderId AND item.BusinessId=orders.BusinessId
            JOIN sales.RestaurantCommandCards card ON card.OrderId=orders.OrderId AND card.CardId=@CardId
            JOIN dbo.Products product ON product.TenantId=@TenantId AND product.ProductId=item.ProductId
            CROSS APPLY (SELECT COALESCE(TRY_CONVERT(decimal(19,6),JSON_VALUE(item.RawPayloadJson,'$.ReservedQuantity')),0) Quantity) reserved
            CROSS APPLY (SELECT TRY_CONVERT(uniqueidentifier,JSON_VALUE(item.RawPayloadJson,'$.ReservedRecipeVersionId')) VersionId) frozen
            OUTER APPLY (
                SELECT TOP(1) v.ProductRecipeVersionId,v.IsEnabled
                FROM catalog.ProductCompositionVersions v
                WHERE v.TenantId=@TenantId AND v.ProductId=product.ProductId AND v.PublishedAt<=card.ReceivedAt
                  AND frozen.VersionId IS NULL AND reserved.Quantity=0 AND product.ManageStock=0
                ORDER BY v.Version DESC
            ) historical
            CROSS APPLY (SELECT COALESCE(frozen.VersionId,
                CASE WHEN historical.IsEnabled=1 THEN historical.ProductRecipeVersionId END) VersionId) recipe
            OUTER APPLY inventory.ProductConsumption(@TenantId,product.ProductId,product.ManageStock,NULL) own
            OUTER APPLY (
                SELECT c.InventoryProductId,c.InventoryFactor
                FROM inventory.ProductConsumption(@TenantId,product.ProductId,0,recipe.VersionId) c WHERE c.IsComponent=1
            ) component
            LEFT JOIN dbo.Products ingredient ON ingredient.TenantId=@TenantId AND ingredient.ProductId=component.InventoryProductId
            WHERE orders.BusinessId=@BusinessId AND orders.OrderId=@OrderId AND orders.Source=3 AND orders.Status=6
              AND item.OrderItemId=@OrderItemId;
            """, connection, transaction);
        AddScope(command, actor);
        command.Parameters.AddWithValue("@OrderId", cancellation.OrderId!.Value);
        command.Parameters.AddWithValue("@OrderItemId", cancellation.OrderItemId!.Value);
        command.Parameters.AddWithValue("@CardId", cancellation.CardId);
        command.Parameters.AddWithValue("@Quantity", cancellation.Quantity);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new RestaurantAccountConflictException("El producto del pedido ya no está disponible en esta sede.");

        var managesOwnStock = reader.GetBoolean(7);
        var usesRecipe = reader.GetBoolean(8);
        var items = new List<OrderCancellationStockItem>();
        var stock = new OrderCancellationStock(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
            reader.IsDBNull(10) ? null : reader.GetGuid(10), managesOwnStock, items);
        do
        {
            if (usesRecipe && reader.GetGuid(3) == reader.GetGuid(4))
                throw new RestaurantAccountConflictException("La receta registrada en la comanda no está disponible.");
            if (!managesOwnStock && !usesRecipe) continue;
            var rate = reader.GetDecimal(6);
            var expected = decimal.Round(rate * cancellation.Quantity, 6, MidpointRounding.AwayFromZero);
            var reserved = decimal.Round(rate * reader.GetDecimal(9), 6, MidpointRounding.AwayFromZero);
            if (expected > 0m) items.Add(new(new(reader.GetGuid(4), reader.GetString(5), expected), reserved));
        } while (await reader.ReadAsync(ct));
        return stock;
    }

    private async Task ResolveOrderCommandStockAsync(SqlConnection connection, SqlTransaction transaction,
        RestaurantAccountActor actor, RestaurantCancellation cancellation, List<DocumentProcessingSignal> losses,
        DateTimeOffset now, CancellationToken ct)
    {
        var stock = await ReadOrderCancellationStockAsync(connection, transaction, actor, cancellation, ct);
        var consumed = (cancellation.ConsumedComponents ?? []).ToDictionary(component => component.ProductId, component => component.Quantity);
        var returned = stock.Items.Select(item => (item.Expected.ProductId,
                Quantity: item.Reserved - consumed.GetValueOrDefault(item.Expected.ProductId)))
            .Where(item => item.Quantity > 0m)
            .Select((item, index) => new WarehouseTransferLineRequest(index + 1, item.ProductId, item.Quantity)).ToArray();
        if (consumed.Keys.Any(productId => stock.Items.All(item => item.Expected.ProductId != productId)))
            throw new RestaurantAccountConflictException("Cambió la composición de la comanda. Revisa los productos antes de aprobar.");
        var reservedLoss = stock.Items.Select(item => new RestaurantCancellationConsumption(item.Expected.ProductId,
            Math.Min(item.Reserved, consumed.GetValueOrDefault(item.Expected.ProductId)))).Where(item => item.Quantity > 0m).ToArray();
        var originLoss = stock.Items.Select(item => new RestaurantCancellationConsumption(item.Expected.ProductId,
            consumed.GetValueOrDefault(item.Expected.ProductId) - item.Reserved)).Where(item => item.Quantity > 0m).ToArray();

        try
        {
            if (returned.Length > 0)
            {
                var identity = new InventoryUserIdentity(actor.UserId, actor.TenantId, actor.BusinessId,
                    new HashSet<string>(StringComparer.Ordinal) { InventoryPermissionCodes.DispatchTransfer, "inventory.system-warehouses.use" });
                await inventoryOperations.ConfirmSystemTransferAtomicallyAsync(identity, $"restaurant-cancellation-return:{cancellation.CancellationId:N}",
                    new(Guid.NewGuid(), actor.BusinessId, stock.OrdersWarehouseId, stock.SourceWarehouseId, now,
                        "WAREHOUSE_TRANSFER", $"Devolución por anulación del pedido {stock.OrderNumber}", returned), connection, transaction, ct);
            }
            await RegisterCancellationLossAsync(connection, transaction, actor,
                cancellation with { ConsumedComponents = reservedLoss }, stock.OrdersWarehouseId, stock.CostCenterId, losses, now, ct, allowOrdersWarehouse: true);
            await RegisterCancellationLossAsync(connection, transaction, actor,
                cancellation with { ConsumedComponents = originLoss }, stock.SourceWarehouseId, stock.CostCenterId, losses, now, ct);
        }
        catch (Exception error) when (error is InventoryValidationException or InventoryConflictException)
        {
            throw new RestaurantAccountConflictException($"No se pudo resolver el inventario de la comanda: {error.Message}");
        }
    }

    private static async Task CloseCancelledOrderCommandAsync(SqlConnection connection, SqlTransaction transaction,
        RestaurantAccountActor actor, Guid cardId, DateTimeOffset now, CancellationToken ct)
    {
        await using var command = new SqlCommand("""
            UPDATE sales.RestaurantCommandCards SET State=N'Cancelled',UpdatedAt=@Now
            WHERE CardId=@CardId AND BusinessId=@BusinessId AND TenantId=@TenantId AND OrderId IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM sales.RestaurantCancellationRequests cancellation
                WHERE cancellation.CardId=@CardId AND cancellation.Status IN (N'Requested',N'Confirmed'));
            """, connection, transaction);
        AddScope(command, actor);
        command.Parameters.AddWithValue("@CardId", cardId);
        command.Parameters.AddWithValue("@Now", now);
        await command.ExecuteNonQueryAsync(ct);
    }

    private sealed record OrderCancellationStock(Guid SourceWarehouseId, Guid OrdersWarehouseId, string OrderNumber,
        Guid? CostCenterId, bool ManagesOwnStock, IReadOnlyList<OrderCancellationStockItem> Items);

    private sealed record OrderCancellationStockItem(RestaurantCancellationComponentOption Expected, decimal Reserved);
}
