using System.Data;
using System.Text.Json;
using Auraly.Application.Sales;
using Auraly.Contracts.Sales;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed partial class SqlRestaurantAccountStore
{
    public async Task<SendRestaurantPendingResult> SendPendingAsync(
        RestaurantAccountActor actor, Guid accountId,
        SendRestaurantPendingRequest request, DateTimeOffset now,
        CancellationToken ct)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection
            .BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var replay = await FindRoundAsync(connection, transaction, actor,
            request.OperationId, ct);
        if (replay is { } previousRound)
        {
            ValidateReplay(previousRound, actor, accountId, request);
            var existing = previousRound.ResultJson is { } json
                ? JsonSerializer.Deserialize<SendRestaurantPendingResult>(json)
                : null;
            if (existing is null)
                throw new InvalidDataException("El recibo de envío no está disponible.");
            await transaction.CommitAsync(ct);
            return existing;
        }

        var account = await FindAsync(connection, transaction, actor, accountId,
            true, ct) ?? throw new RestaurantAccountConflictException(
                "La cuenta ya no está disponible para enviar comandas.");
        if (account.Status != "Open" || account.Version != request.ExpectedVersion)
            throw new RestaurantAccountConflictException(
                "La cuenta cambió. Revisa los pendientes antes de enviar.");

        var roundId = Guid.NewGuid();
        await PersistRoundAsync(connection, transaction, actor, accountId, null,
            roundId, request.OperationId, request.ExpectedVersion, request.AdditionId, request.CostCenterId, now, ct);
        var result = await ReadResultAsync(connection, transaction, actor,
            accountId, roundId, ct);
        await SaveReceiptAsync(connection, transaction, actor, roundId,
            result, ct);
        await transaction.CommitAsync(ct);
        // The round is already committed. A cancelled HTTP request must not
        // turn a successful send into a misleading failure for the waiter.
        await synchronization.DispatchPendingAsync(actor.TenantId,
            actor.BusinessId, CancellationToken.None);
        return result;
    }

    internal static Task SendOrderToKitchenAsync(SqlConnection connection,
        SqlTransaction transaction, RestaurantAccountActor actor, Guid orderId,
        DateTimeOffset now, CancellationToken ct) =>
        PersistRoundAsync(connection, transaction, actor, null, orderId,
            Guid.NewGuid(), Guid.NewGuid(), null, null, null, now, ct);

    internal static async Task<bool> RequestOrderCommandCancellationsAsync(SqlConnection connection, SqlTransaction transaction,
        RestaurantAccountActor actor, Guid orderId, string reason, DateTimeOffset now, CancellationToken ct)
    {
        await using var command = new SqlCommand("""
            DECLARE @Created TABLE(CancellationId uniqueidentifier PRIMARY KEY);
            INSERT sales.RestaurantCancellationRequests
              (CancellationId,TenantId,BusinessId,OrderId,OrderItemId,CardId,Quantity,
               Explanation,Status,RequestedByUserId,RequestedAt)
            OUTPUT inserted.CancellationId INTO @Created
            SELECT NEWID(),@TenantId,@BusinessId,@OrderId,line.OrderItemId,card.CardId,line.Quantity,
                   @Explanation,N'Requested',@UserId,@Now
            FROM sales.RestaurantCommandCards card WITH(UPDLOCK,HOLDLOCK)
            JOIN sales.RestaurantCommandLines line ON line.CardId=card.CardId AND line.OrderId=card.OrderId
            WHERE card.TenantId=@TenantId AND card.BusinessId=@BusinessId AND card.OrderId=@OrderId
              AND card.State<>N'Cancelled';
            SELECT TOP(1) CancellationId FROM @Created ORDER BY CancellationId;
            """, connection, transaction);
        AddScope(command, actor);
        command.Parameters.AddWithValue("@OrderId", orderId);
        command.Parameters.AddWithValue("@UserId", actor.UserId);
        command.Parameters.AddWithValue("@Explanation", reason);
        command.Parameters.AddWithValue("@Now", now);
        if (await command.ExecuteScalarAsync(ct) is not Guid cancellationId) return false;
        await NotifyCancellationAsync(connection, transaction, actor, cancellationId, now, ct);
        return true;
    }

    private static async Task PersistRoundAsync(
        SqlConnection connection, SqlTransaction transaction,
        RestaurantAccountActor actor, Guid? accountId, Guid? orderId,
        Guid roundId, Guid operationId, long? expectedVersion, Guid? additionId, Guid? costCenterId,
        DateTimeOffset now, CancellationToken ct)
    {
        const string sql = """
            DECLARE @Label nvarchar(32);
            IF @AccountId IS NOT NULL
                SELECT @Label=restaurantTable.Code
                FROM sales.RestaurantAccounts account
                JOIN sales.RestaurantTables restaurantTable
                  ON restaurantTable.BusinessId=account.BusinessId AND restaurantTable.TableId=account.TableId
                WHERE account.BusinessId=@BusinessId AND account.AccountId=@AccountId;
            ELSE
                SELECT @Label=ExternalDocumentNumber FROM dbo.Orders
                WHERE BusinessId=@BusinessId AND OrderId=@OrderId AND Source=3;

            SELECT input.AdditionId,input.OrderItemId,input.Quantity,input.PreparationNote,input.AddedByUserId,
                   input.AddedByName,input.AddedAt,COALESCE(route.ShortName,input.ProductName) ProductName,
                   route.ProductId RoutedProductId,station.StationId,station.Name StationName,station.Kind,configuration.ConfigurationId
            INTO #PendingCommandLines
            FROM (
                SELECT addition.AdditionId,CAST(NULL AS uniqueidentifier) OrderItemId,
                       addition.ProductId,addition.Quantity,addition.Description ProductName,
                       addition.PreparationNote,addition.AddedByUserId,addition.AddedByName,addition.AddedAt
                FROM sales.RestaurantAccountAdditions addition WITH(UPDLOCK,HOLDLOCK)
                WHERE addition.BusinessId=@BusinessId AND addition.TenantId=@TenantId
                  AND addition.AccountId=@AccountId AND addition.Status=N'Pending'
                  AND (@AdditionId IS NULL OR addition.AdditionId=@AdditionId)
                UNION ALL
                SELECT NULL,item.OrderItemId,item.ProductId,item.Quantity,item.ProductNameSnapshot,
                       CONVERT(nvarchar(500),item.DescriptionSnapshot),@UserId,
                       COALESCE(NULLIF(TRIM(CONCAT(actor.FirstName,N' ',actor.LastName)),N''),actor.Username),
                       TODATETIMEOFFSET(item.CreatedAt,'+00:00')
                FROM dbo.OrderItems item
                JOIN dbo.AppUsers actor ON actor.UserId=@UserId AND actor.TenantId=@TenantId
                WHERE item.BusinessId=@BusinessId AND item.OrderId=@OrderId AND item.RemovedAt IS NULL
            ) input
            LEFT JOIN sales.RestaurantProductRoutes route
              ON route.BusinessId=@BusinessId AND route.ProductId=input.ProductId
            LEFT JOIN sales.RestaurantStations station
              ON station.BusinessId=route.BusinessId AND station.StationId=route.StationId AND station.IsActive=1
            LEFT JOIN sales.RestaurantCommandConfigurations configuration
              ON configuration.BusinessId=station.BusinessId AND configuration.StationId=station.StationId AND configuration.IsActive=1;

            IF @Label IS NULL OR NOT EXISTS(SELECT 1 FROM #PendingCommandLines)
                THROW 51084,N'No hay productos pendientes para enviar.',1;
            IF EXISTS(SELECT 1 FROM #PendingCommandLines WHERE ConfigurationId IS NULL
                        AND (@AccountId IS NOT NULL OR RoutedProductId IS NOT NULL))
                THROW 51085,N'Hay productos sin estación o comanda activa. Corrige su destino antes de enviar.',1;
            DELETE FROM #PendingCommandLines WHERE RoutedProductId IS NULL;
            IF NOT EXISTS(SELECT 1 FROM #PendingCommandLines) RETURN;

            IF @AccountId IS NOT NULL AND NOT EXISTS (
                SELECT 1 FROM dbo.AccountingCostCenters
                WHERE TenantId=@TenantId AND CostCenterId=@Center AND IsActive=1)
                THROW 51086,N'Configura un centro de costo activo en el punto de venta antes de enviar la comanda.',1;

            INSERT sales.RestaurantCommandRounds
              (RoundId,TenantId,BusinessId,AccountId,OrderId,OperationId,
               ExpectedAccountVersion,SelectedAdditionId,SentByUserId,
               ConnectedUserId,SentAt,CostCenterId)
            VALUES(@RoundId,@TenantId,@BusinessId,@AccountId,@OrderId,@OperationId,
                   @ExpectedVersion,@AdditionId,@UserId,@ConnectedUserId,@Now,@Center);

            INSERT sales.RestaurantCommandCards
              (CardId,TenantId,BusinessId,RoundId,AccountId,OrderId,StationId,
               ConfigurationId,StationName,TableCode,State,ReceivedAt,UpdatedAt)
            SELECT NEWID(),@TenantId,@BusinessId,@RoundId,@AccountId,@OrderId,
                   StationId,ConfigurationId,StationName,@Label,
                   CASE WHEN Kind=N'Pickup' THEN N'ToDeliver'
                        ELSE N'Pending' END,@Now,@Now
            FROM #PendingCommandLines GROUP BY StationId,ConfigurationId,StationName,Kind;

            INSERT sales.RestaurantCommandLines
              (CardId,AdditionId,AccountId,OrderItemId,OrderId,Quantity,ProductName,PreparationNote,
               AddedByUserId,AddedByName,AddedAt)
            SELECT card.CardId,input.AdditionId,@AccountId,input.OrderItemId,@OrderId,
                   input.Quantity,input.ProductName,input.PreparationNote,
                   input.AddedByUserId,input.AddedByName,input.AddedAt
            FROM #PendingCommandLines input
            JOIN sales.RestaurantCommandCards card
              ON card.RoundId=@RoundId AND card.BusinessId=@BusinessId
             AND card.StationId=input.StationId;

            INSERT sales.RestaurantCommandPrintJobs
              (CardId,TenantId,BusinessId,DeviceId,ProfileKey,
               State,CreatedAt,UpdatedAt)
            SELECT card.CardId,@TenantId,@BusinessId,
                   configuration.PrinterDeviceId,configuration.PrinterProfileKey,
                   N'Pending',@Now,@Now
            FROM sales.RestaurantCommandCards card
            JOIN sales.RestaurantCommandConfigurations configuration
              ON configuration.ConfigurationId=card.ConfigurationId
             AND configuration.BusinessId=card.BusinessId
            WHERE card.RoundId=@RoundId AND card.BusinessId=@BusinessId
              AND configuration.Mode IN (N'Physical',N'Both');

            UPDATE addition
            SET Status=N'Sent',UpdatedAt=@Now,
                ManageStockAtSend=product.ManageStock,
                ProductRecipeVersionId=CASE WHEN product.ManageStock=0 THEN (
                  SELECT TOP(1) versionRow.ProductRecipeVersionId
                  FROM catalog.ProductCompositionVersions versionRow
                  WHERE versionRow.TenantId=addition.TenantId
                    AND versionRow.ProductId=addition.ProductId
                    AND versionRow.IsEnabled=1
                    AND versionRow.[Version]=(
                      SELECT MAX(latest.[Version])
                      FROM catalog.ProductCompositionVersions latest
                      WHERE latest.TenantId=versionRow.TenantId
                        AND latest.ProductId=versionRow.ProductId)
                  ) ELSE NULL END
            FROM sales.RestaurantAccountAdditions addition
            JOIN dbo.Products product ON product.TenantId=addition.TenantId
              AND product.ProductId=addition.ProductId
            WHERE addition.TenantId=@TenantId AND addition.BusinessId=@BusinessId
              AND addition.AccountId=@AccountId AND addition.Status=N'Pending'
              AND (@AdditionId IS NULL OR addition.AdditionId=@AdditionId);

            UPDATE sales.RestaurantAccounts
            SET Version=Version+1,UpdatedAt=@Now
            WHERE AccountId=@AccountId AND TenantId=@TenantId
              AND BusinessId=@BusinessId AND Version=@ExpectedVersion
              AND Status=N'Open';
            IF @AccountId IS NOT NULL AND @@ROWCOUNT<>1
              THROW 51082,N'La cuenta cambió durante el envío.',1;

            INSERT dbo.AuditLogs
              (AuditLogId,UserId,TenantId,BusinessId,Action,
               EntityType,EntityId,NewValues,CorrelationId,Timestamp)
            VALUES(NEWID(),@UserId,@TenantId,@BusinessId,
                   N'RestaurantCommandSent',CASE WHEN @OrderId IS NULL THEN N'RestaurantAccount' ELSE N'Order' END,
                   CONVERT(NVARCHAR(100),COALESCE(@OrderId,@AccountId)),@Audit,
                   CONVERT(NVARCHAR(100),@OperationId),@AuditTime);

            DECLARE @Cursor BIGINT;
            SELECT @Cursor=ISNULL(MAX(AvailableThroughCursor),0)+1
            FROM dbo.PosSynchronizationOutboxMessages WITH(UPDLOCK,HOLDLOCK)
            WHERE BusinessId=@BusinessId AND Stream=N'RestaurantCommands';
            INSERT dbo.PosSynchronizationOutboxMessages
              (NotificationId,BusinessId,Stream,AvailableThroughCursor,
               OccurredAt,EntityType,EntityId,ChangeKind)
            VALUES(NEWID(),@BusinessId,N'RestaurantCommands',@Cursor,
                   @Now,N'RestaurantCommandRound',@RoundId,N'Upsert');

            SELECT @Cursor=ISNULL(MAX(AvailableThroughCursor),0)
            FROM dbo.PosSynchronizationOutboxMessages WITH(UPDLOCK,HOLDLOCK)
            WHERE BusinessId=@BusinessId AND Stream=N'RestaurantCommandPrint';
            INSERT dbo.PosSynchronizationOutboxMessages
              (NotificationId,BusinessId,Stream,AvailableThroughCursor,
               OccurredAt,EntityType,EntityId,ChangeKind,TargetDeviceId)
            SELECT NEWID(),@BusinessId,N'RestaurantCommandPrint',
                   @Cursor+ROW_NUMBER() OVER(ORDER BY job.CardId),
                   @Now,N'RestaurantCommandPrintJob',job.CardId,N'Upsert',
                   job.DeviceId
            FROM sales.RestaurantCommandPrintJobs job
            JOIN sales.RestaurantCommandCards card ON card.CardId=job.CardId
            WHERE card.RoundId=@RoundId AND job.BusinessId=@BusinessId;
            """;
        await using var command = new SqlCommand(sql, connection, transaction);
        AddScope(command, actor);
        command.Parameters.Add("@AccountId", SqlDbType.UniqueIdentifier).Value = (object?)accountId ?? DBNull.Value;
        command.Parameters.Add("@OrderId", SqlDbType.UniqueIdentifier).Value = (object?)orderId ?? DBNull.Value;
        command.Parameters.AddWithValue("@RoundId", roundId);
        command.Parameters.AddWithValue("@OperationId", operationId);
        command.Parameters.Add("@Center", SqlDbType.UniqueIdentifier).Value = (object?)costCenterId ?? DBNull.Value;
        command.Parameters.Add("@ExpectedVersion", SqlDbType.BigInt).Value = (object?)expectedVersion ?? DBNull.Value;
        command.Parameters.AddWithValue("@UserId", actor.UserId);
        command.Parameters.Add("@ConnectedUserId", SqlDbType.UniqueIdentifier)
            .Value = (object?)actor.ConnectedUserId ?? DBNull.Value;
        command.Parameters.Add("@AdditionId", SqlDbType.UniqueIdentifier)
            .Value = (object?)additionId ?? DBNull.Value;
        command.Parameters.Add("@Now", SqlDbType.DateTimeOffset).Value = now;
        command.Parameters.Add("@AuditTime", SqlDbType.DateTime2).Value = now.UtcDateTime;
        command.Parameters.Add("@Audit", SqlDbType.NVarChar, -1).Value =
            JsonSerializer.Serialize(new { RoundId = roundId,
                AdditionId = additionId, actor.ConnectedUserId,
                actor.CredentialVerified,
                AccountVersion = expectedVersion + 1 });
        try { await command.ExecuteNonQueryAsync(ct); }
        catch (SqlException error) when (error.Number == 51082)
        { throw new RestaurantAccountConflictException(
            "La cuenta cambió durante el envío. Revisa los pendientes."); }
        catch (SqlException error) when (error.Number == 51086)
        { throw new RestaurantAccountValidationException(error.Message); }
        catch (SqlException error) when (error.Number is 51084 or 51085)
        { throw new RestaurantAccountConflictException(error.Message); }
    }

    private static async Task<RoundIdentity?> FindRoundAsync(
        SqlConnection connection, SqlTransaction transaction,
        RestaurantAccountActor actor, Guid operationId, CancellationToken ct)
    {
        const string sql = """
            SELECT RoundId,AccountId,ExpectedAccountVersion,SelectedAdditionId,
                   SentByUserId,ConnectedUserId,ResultJson,CostCenterId
            FROM sales.RestaurantCommandRounds WITH(UPDLOCK,HOLDLOCK)
            WHERE BusinessId=@BusinessId AND TenantId=@TenantId
              AND OperationId=@OperationId AND AccountId IS NOT NULL;
            """;
        await using var command = new SqlCommand(sql, connection, transaction);
        AddScope(command, actor);
        command.Parameters.AddWithValue("@OperationId", operationId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetInt64(2),
            reader.IsDBNull(3) ? null : reader.GetGuid(3), reader.GetGuid(4),
            reader.IsDBNull(5) ? null : reader.GetGuid(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetGuid(7)) : null;
    }

    private static void ValidateReplay(RoundIdentity round,
        RestaurantAccountActor actor, Guid accountId,
        SendRestaurantPendingRequest request)
    {
        if (round.AccountId != accountId ||
            round.ExpectedVersion != request.ExpectedVersion ||
            round.SelectedAdditionId != request.AdditionId ||
            round.CostCenterId != request.CostCenterId ||
            round.SentByUserId != actor.UserId ||
            round.ConnectedUserId != actor.ConnectedUserId)
            throw new RestaurantAccountConflictException(
                "La identidad de envío ya corresponde a otra comanda.");
    }

    private static async Task<SendRestaurantPendingResult> ReadResultAsync(
        SqlConnection connection, SqlTransaction transaction,
        RestaurantAccountActor actor, Guid accountId, Guid roundId,
        CancellationToken ct)
    {
        var draft = await LoadDraftAsync(connection, transaction, actor,
            accountId, ct) ?? throw new RestaurantAccountConflictException(
                "La cuenta ya no está disponible.");
        const string sql = """
            SELECT card.CardId,card.StationId,card.StationName,card.State,
                   COUNT(line.AdditionId)
            FROM sales.RestaurantCommandCards card
            JOIN sales.RestaurantCommandLines line ON line.CardId=card.CardId
            WHERE card.TenantId=@TenantId AND card.BusinessId=@BusinessId
              AND card.RoundId=@RoundId AND card.AccountId=@AccountId
            GROUP BY card.CardId,card.StationId,card.StationName,card.State
            ORDER BY card.StationName,card.CardId;
            """;
        await using var command = new SqlCommand(sql, connection, transaction);
        AddScope(command, actor);
        command.Parameters.AddWithValue("@RoundId", roundId);
        command.Parameters.AddWithValue("@AccountId", accountId);
        var cards = new List<RestaurantCommandCardSummary>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            cards.Add(new(reader.GetGuid(0), reader.GetGuid(1),
                reader.GetString(2), reader.GetString(3), reader.GetInt32(4)));
        if (cards.Count == 0)
            throw new InvalidDataException("El envío no creó tarjetas de comanda.");
        return new(roundId, draft, cards);
    }

    private static async Task SaveReceiptAsync(SqlConnection connection,
        SqlTransaction transaction, RestaurantAccountActor actor,
        Guid roundId, SendRestaurantPendingResult result,
        CancellationToken ct)
    {
        await using var command = new SqlCommand("""
            UPDATE sales.RestaurantCommandRounds
            SET ResultJson=@Receipt
            WHERE RoundId=@RoundId AND TenantId=@TenantId
              AND BusinessId=@BusinessId AND ResultJson IS NULL;
            """, connection, transaction);
        AddScope(command, actor);
        command.Parameters.AddWithValue("@RoundId", roundId);
        command.Parameters.Add("@Receipt", SqlDbType.NVarChar, -1)
            .Value = JsonSerializer.Serialize(result);
        if (await command.ExecuteNonQueryAsync(ct) != 1)
            throw new InvalidDataException("El recibo de envío no se pudo confirmar.");
    }

    private sealed record RoundIdentity(Guid RoundId, Guid AccountId,
        long ExpectedVersion, Guid? SelectedAdditionId,
        Guid SentByUserId, Guid? ConnectedUserId, string? ResultJson, Guid? CostCenterId);
}
