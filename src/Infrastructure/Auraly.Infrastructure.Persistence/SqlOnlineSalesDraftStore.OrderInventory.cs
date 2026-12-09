using Auraly.Contracts.Inventory;
using Auraly.Application.Inventory;
using Auraly.Application.Sales;
using Auraly.Application.Orders;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed partial class SqlOnlineSalesDraftStore
{
    public async Task<StoredOrderCancellation> CancelAsync(
        OrderActor actor,
        Guid orderId,
        Guid? workSessionId,
        string reason,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, cancellationToken);
        try
        {
            var result = await CancelOrderCoreAsync(
                connection,
                transaction,
                actor,
                orderId,
                workSessionId,
                reason,
                idempotencyKey,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            if (result.HasKitchenCorrections)
                await synchronization.DispatchPendingAsync(actor.TenantId, actor.BusinessId, CancellationToken.None);
            return result;
        }
        catch
        {
            if (transaction.Connection is not null)
                await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<StoredOrderCancellation> CancelOrderCoreAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        OrderActor actor,
        Guid orderId,
        Guid? workSessionId,
        string reason,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        const string orderSql = """
            SELECT o.Status,o.WarehouseId,
                   COALESCE(NULLIF(o.ExternalDocumentNumber,N''),
                            CONCAT(N'PED-',LEFT(CONVERT(nvarchar(36),o.OrderId),8))),
                   CASE WHEN link.OrderId IS NOT NULL OR claim.CheckoutDocumentId IS NOT NULL OR (o.Source=3 AND EXISTS(
                     SELECT 1 FROM dbo.OnlineSalesCheckoutReceipts receipt WHERE receipt.SourceOrderId=o.OrderId
                       AND receipt.BusinessId=o.BusinessId AND receipt.Status=N'Prepared')) THEN 1 ELSE 0 END,
                   claim.WorkSessionId,claim.UserId,o.Source
            FROM dbo.Orders o WITH(UPDLOCK,HOLDLOCK)
            INNER JOIN dbo.Businesses business
              ON business.BusinessId=o.BusinessId AND business.TenantId=@TenantId
            LEFT JOIN dbo.OrderInvoiceLinks link ON link.OrderId=o.OrderId
            OUTER APPLY (
              SELECT TOP(1) active.WorkSessionId,active.UserId,active.CheckoutDocumentId
              FROM dbo.OrderClaims active WITH(UPDLOCK,HOLDLOCK)
              WHERE active.OrderId=o.OrderId
                AND active.ReleasedAt IS NULL
                AND (active.ExpiresAt>@Now OR active.CheckoutDocumentId IS NOT NULL)
              ORDER BY active.ClaimedAt DESC
            ) claim
            WHERE o.OrderId=@OrderId AND o.BusinessId=@BusinessId;
            """;
        int status;
        Guid? warehouseId;
        string orderNumber;
        bool hasInvoice;
        Guid? claimedWorkSessionId;
        Guid? claimedUserId;
        int source;
        await using (var command = new SqlCommand(orderSql, connection, transaction))
        {
            command.Parameters.AddWithValue("@TenantId", actor.TenantId);
            command.Parameters.AddWithValue("@BusinessId", actor.BusinessId);
            command.Parameters.AddWithValue("@OrderId", orderId);
            command.Parameters.AddWithValue("@Now", time.GetUtcNow());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new OrderNotFoundException("El pedido no existe en esta sede.");
            status = reader.GetInt32(0);
            warehouseId = reader.IsDBNull(1) ? null : reader.GetGuid(1);
            orderNumber = reader.GetString(2);
            hasInvoice = reader.GetInt32(3) == 1;
            claimedWorkSessionId = reader.IsDBNull(4) ? null : reader.GetGuid(4);
            claimedUserId = reader.IsDBNull(5) ? null : reader.GetGuid(5);
            source = reader.GetInt32(6);
        }

        if (status == 6)
            return new(orderId, orderNumber, true);
        if (status is not (2 or 4 or 5 or 8) || hasInvoice)
            throw new OrderConflictException(
                "El pedido no se puede cancelar en su estado actual o ya está en emisión.");
        if (warehouseId is null)
            throw new OrderConflictException(
                "El pedido no tiene una bodega de venta asignada.");
        if (claimedWorkSessionId is not null &&
            (workSessionId != claimedWorkSessionId || claimedUserId != actor.UserId))
            throw new OrderConflictException(
                "El pedido está siendo usado en otra venta y no se puede eliminar.");

        var now = time.GetUtcNow();
        var hasKitchenCorrections = source == 3 && status is 2 or 4 &&
            await SqlRestaurantAccountStore.RequestOrderCommandCancellationsAsync(connection, transaction,
                new(actor.UserId, actor.TenantId, actor.BusinessId, actor.Permissions), orderId, reason, now, cancellationToken);

        if (status != 8)
            await ReleaseOrderInventoryCoreAsync(
            connection,
            transaction,
            new OnlineSalesUserIdentity(actor.UserId, actor.TenantId, actor.Permissions),
            orderId,
            actor.BusinessId,
            warehouseId.Value,
            cancellationToken);

        await using (var command = new SqlCommand("""
            UPDATE dbo.Orders
            SET Status=6,RequiresStockReview=0,ExternalStatus=N'Cancelled',UpdatedAt=@Now
            WHERE OrderId=@OrderId AND BusinessId=@BusinessId AND Status IN(2,4,5,8);
            IF @@ROWCOUNT<>1 THROW 51241,'The order could not be cancelled.',1;

            UPDATE dbo.OrderClaims
            SET ReleasedAt=COALESCE(ReleasedAt,@Now)
            WHERE OrderId=@OrderId AND ReleasedAt IS NULL;

            INSERT dbo.AuditLogs(
              AuditLogId,UserId,TenantId,BusinessId,Action,EntityType,EntityId,
              OldValues,NewValues,CorrelationId,Timestamp)
            VALUES(
              @AuditLogId,@UserId,@TenantId,@BusinessId,N'Order.Cancelled',N'Order',
              CONVERT(nvarchar(36),@OrderId),
              CONCAT(N'{"status":',@OldStatus,N'}'),
              CONCAT(N'{"status":6,"reason":"',STRING_ESCAPE(@Reason,'json'),N'"}'),
              @CorrelationId,@Now);
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("@AuditLogId", ids.NewId());
            command.Parameters.AddWithValue("@UserId", actor.UserId);
            command.Parameters.AddWithValue("@TenantId", actor.TenantId);
            command.Parameters.AddWithValue("@BusinessId", actor.BusinessId);
            command.Parameters.AddWithValue("@OrderId", orderId);
            command.Parameters.AddWithValue("@OldStatus", status);
            command.Parameters.AddWithValue("@Reason", reason);
            command.Parameters.AddWithValue("@CorrelationId", $"order-cancel:{idempotencyKey}");
            command.Parameters.AddWithValue("@Now", now);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        return new(orderId, orderNumber, false, hasKitchenCorrections);
    }

    private async Task ReleaseOrderInventoryCoreAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        OnlineSalesUserIdentity user,
        Guid orderId,
        Guid businessId,
        Guid destinationWarehouseId,
        CancellationToken cancellationToken)
    {

        const string orderSql = """
            SELECT OrdersWarehouseId,ReleaseTransferId,ReservationTransferId,ExternalStatus,
                   COALESCE(NULLIF(ExternalDocumentNumber,N''),
                            CONCAT(N'PED-',LEFT(CONVERT(nvarchar(36),OrderId),8)))
            FROM dbo.Orders WITH(UPDLOCK,HOLDLOCK)
            WHERE OrderId=@OrderId AND BusinessId=@BusinessId;
            """;
        Guid ordersWarehouseId; Guid? existingTransferId; Guid? reservationTransferId;
        string? externalStatus; string orderNumber;
        await using (var command = new SqlCommand(orderSql, connection, transaction))
        {
            command.Parameters.AddWithValue("@OrderId", orderId);
            command.Parameters.AddWithValue("@BusinessId", businessId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new OnlineSalesDraftValidationException("El pedido de origen no existe en este negocio.");
            // Legacy/imported orders may not own a PED reservation. They remain
            // recoverable, but there is no inventory movement to release.
            if (reader.IsDBNull(0)) return;
            ordersWarehouseId = reader.GetGuid(0);
            existingTransferId = reader.IsDBNull(1) ? null : reader.GetGuid(1);
            reservationTransferId = reader.IsDBNull(2) ? null : reader.GetGuid(2);
            externalStatus = reader.IsDBNull(3) ? null : reader.GetString(3);
            orderNumber = reader.GetString(4);
        }
        if (externalStatus == "InventoryReleasedForInvoice") return;
        if (existingTransferId is not null)
            throw new OnlineSalesDraftConcurrencyException("El traslado de salida del pedido quedó en un estado inconsistente.");

        var lines = await ReadOrderReservationReleaseLinesAsync(connection, transaction, orderId, businessId, cancellationToken);
        if (lines.Count == 0)
        {
            await MarkOrderInventoryReleasedAsync(connection, transaction, orderId, businessId,
                null, cancellationToken);
            return;
        }

        var transferId = ids.NewId();
        var identity = new InventoryUserIdentity(user.UserId, user.TenantId, businessId,
            new HashSet<string>(StringComparer.Ordinal)
            {
                InventoryPermissionCodes.DispatchTransfer,
                "inventory.system-warehouses.use"
            });
        try
        {
            var releaseKey = $"seller-order-release:{orderId:N}:" +
                (reservationTransferId?.ToString("N") ?? "legacy");
            await inventoryOperations.ConfirmSystemTransferAtomicallyAsync(identity,
                releaseKey,
                new DispatchWarehouseTransferRequest(transferId, businessId, ordersWarehouseId,
                    destinationWarehouseId, time.GetUtcNow(), "WAREHOUSE_TRANSFER",
                    $"Devolución de la reserva del pedido {orderNumber}", lines),
                connection, transaction, cancellationToken);
        }
        catch (InventoryValidationException exception)
        {
            throw new OnlineSalesDraftValidationException(exception.Message);
        }
        catch (InventoryConflictException exception)
        {
            throw new OnlineSalesDraftConcurrencyException(exception.Message);
        }
        await MarkOrderInventoryReleasedAsync(connection, transaction, orderId, businessId,
            transferId, cancellationToken);
    }

    internal static async Task<IReadOnlyList<WarehouseTransferLineRequest>> ReadOrderReservationReleaseLinesAsync(
        SqlConnection connection, SqlTransaction transaction, Guid orderId, Guid businessId, CancellationToken cancellationToken)
    {
        const string productsSql = """
            WITH released AS (
            SELECT item.ProductId,product.TenantId,reservation.RecipeVersionId,reservation.Quantity,
                   CASE WHEN correction.Quantity IS NULL THEN 0
                     WHEN correction.Quantity>reservation.Quantity THEN reservation.Quantity ELSE correction.Quantity END Held
            FROM dbo.OrderItems item WITH(UPDLOCK,HOLDLOCK)
            INNER JOIN dbo.Orders orders WITH(UPDLOCK,HOLDLOCK)
              ON orders.OrderId=item.OrderId AND orders.BusinessId=item.BusinessId
            INNER JOIN dbo.Products product WITH(UPDLOCK,HOLDLOCK)
              ON product.ProductId=item.ProductId
             AND product.TenantId=(SELECT TenantId FROM dbo.Businesses WHERE BusinessId=item.BusinessId)
            LEFT JOIN dbo.ProductLinks inventoryLink ON inventoryLink.TenantId=product.TenantId
             AND inventoryLink.ChildProductId=product.ProductId AND inventoryLink.IsActive=1 AND inventoryLink.SharesInventory=1
            LEFT JOIN sales.RestaurantCancellationRequests correction
              ON correction.OrderItemId=item.OrderItemId AND correction.OrderId=item.OrderId
             AND correction.BusinessId=item.BusinessId AND correction.Status=N'Requested'
            CROSS APPLY (SELECT CASE WHEN ISJSON(item.RawPayloadJson)=1 THEN item.RawPayloadJson END Payload) jsonRow
            CROSS APPLY (SELECT CASE WHEN orders.Source=3 THEN
                   TRY_CONVERT(uniqueidentifier,JSON_VALUE(jsonRow.Payload,'$.ReservedRecipeVersionId')) END RecipeVersionId,
                   COALESCE(TRY_CONVERT(decimal(19,6),JSON_VALUE(jsonRow.Payload,'$.ReservedQuantity')),
                     CASE WHEN orders.Status=2 AND product.ManageStock=1 THEN item.Quantity ELSE 0 END) Quantity) reservation
            WHERE item.OrderId=@OrderId AND item.BusinessId=@BusinessId AND item.RemovedAt IS NULL
              AND (product.ManageStock=1 OR inventoryLink.ProductLinkId IS NOT NULL OR orders.Source=3)
              AND reservation.Quantity>0
            ), stock AS (
                SELECT ProductId,Quantity-Held Quantity FROM released WHERE RecipeVersionId IS NULL
                UNION ALL
                SELECT component.InventoryProductId,
                    ROUND(CONVERT(decimal(19,6),component.InventoryFactor)*released.Quantity,6)-
                    ROUND(CONVERT(decimal(19,6),component.InventoryFactor)*released.Held,6)
                FROM released CROSS APPLY inventory.ProductConsumption(TenantId,ProductId,0,RecipeVersionId) component
                WHERE RecipeVersionId IS NOT NULL AND component.IsComponent=1
            )
            SELECT ProductId,CONVERT(decimal(19,6),SUM(Quantity)) FROM stock WHERE Quantity>0
            GROUP BY ProductId ORDER BY ProductId;
            """;
        var inventoryLines = new List<WarehouseTransferLineRequest>();
        await using (var command = new SqlCommand(productsSql, connection, transaction))
        {
            command.Parameters.AddWithValue("@BusinessId", businessId);
            command.Parameters.AddWithValue("@OrderId", orderId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                inventoryLines.Add(new(inventoryLines.Count + 1, reader.GetGuid(0), reader.GetDecimal(1)));
        }
        return inventoryLines;
    }

    private static async Task MarkOrderInventoryReleasedAsync(
        SqlConnection connection, SqlTransaction transaction, Guid orderId, Guid businessId,
        Guid? transferId, CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE dbo.Orders
            SET ReleaseTransferId=@TransferId,ExternalStatus=N'InventoryReleasedForInvoice',UpdatedAt=SYSUTCDATETIME()
            WHERE OrderId=@OrderId AND BusinessId=@BusinessId AND ReleaseTransferId IS NULL;
            IF @@ROWCOUNT<>1 THROW 51240,'The order inventory release could not be recorded.',1;
            """;
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@TransferId", (object?)transferId ?? DBNull.Value);
        command.Parameters.AddWithValue("@OrderId", orderId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
