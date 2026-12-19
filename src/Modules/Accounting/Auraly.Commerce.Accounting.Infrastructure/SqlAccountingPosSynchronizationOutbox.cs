using System.Data;
using System.Text.Json;
using Auraly.BuildingBlocks.Application.Synchronization;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Microsoft.Data.SqlClient;

namespace Auraly.Commerce.Accounting.Infrastructure;

internal static class SqlAccountingPosSynchronizationOutbox
{
    public static Task InsertPortfolioNoticesAsync(SqlConnection connection, SqlTransaction transaction,
        Guid businessId, IReadOnlyCollection<Guid> customerIds, IAuralyIdGenerator ids,
        DateTimeOffset occurredAt, CancellationToken cancellationToken, bool includeVoucher = false)
    {
        ArgumentNullException.ThrowIfNull(customerIds);
        var customers = customerIds.Distinct().ToArray();
        if (businessId == Guid.Empty || customers.Any(id => id == Guid.Empty))
            throw new ArgumentException("Synchronization requires a business and valid customer identities.");
        var rows = customers.Select(customerId =>
            new Notice(ids.NewId(), businessId, PosSynchronizationStreams.Customers, customerId)).ToList();
        if (includeVoucher)
            rows.Add(new Notice(ids.NewId(), businessId, PosSynchronizationStreams.ManualVouchers, null));
        return InsertAsync(connection, transaction, rows, occurredAt, cancellationToken);
    }

    public static async Task InsertTenantConfigurationAsync(SqlConnection connection, SqlTransaction transaction,
        Guid tenantId, IAuralyIdGenerator ids, DateTimeOffset occurredAt, CancellationToken cancellationToken)
    {
        var rows = new List<Notice>();
        await using (var command = new SqlCommand(
            "SELECT BusinessId FROM dbo.Businesses WHERE TenantId=@TenantId ORDER BY BusinessId;", connection, transaction))
        {
            command.Parameters.AddWithValue("@TenantId", tenantId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                rows.Add(new(ids.NewId(), reader.GetGuid(0), PosSynchronizationStreams.Configuration, null));
        }
        await InsertAsync(connection, transaction, rows, occurredAt, cancellationToken);
    }

    private sealed record Notice(Guid NotificationId, Guid BusinessId, string Stream, Guid? CustomerId);

    private static async Task InsertAsync(SqlConnection connection, SqlTransaction transaction,
        IReadOnlyCollection<Notice> rows, DateTimeOffset occurredAt, CancellationToken cancellationToken)
    {
        if (rows.Count == 0) return;
        // One cursor range per business and stream, one set insert, even when a
        // financial source changes several customers or a bank serves several sites.
        await using var command = new SqlCommand("""
            DECLARE @Input TABLE(NotificationId uniqueidentifier PRIMARY KEY,BusinessId uniqueidentifier,Stream nvarchar(32),CustomerId uniqueidentifier);
            INSERT @Input SELECT NotificationId,BusinessId,Stream,CustomerId FROM OPENJSON(@Rows)
              WITH(NotificationId uniqueidentifier,BusinessId uniqueidentifier,Stream nvarchar(32),CustomerId uniqueidentifier);
            IF EXISTS(SELECT 1 FROM @Input input WHERE input.CustomerId IS NOT NULL AND NOT EXISTS(
                SELECT 1 FROM dbo.Customers customer JOIN dbo.Businesses business ON business.TenantId=customer.TenantId
                WHERE customer.CustomerId=input.CustomerId AND business.BusinessId=input.BusinessId))
              THROW 51608,'A financial customer notification is outside its tenant.',1;
            DECLARE @Cursors TABLE(BusinessId uniqueidentifier,Stream nvarchar(32),FirstCursor bigint,
                PRIMARY KEY(BusinessId,Stream));
            INSERT @Cursors
            SELECT scope.BusinessId,scope.Stream,COALESCE(cursorValue.LastCursor,0)+1
            FROM (SELECT DISTINCT BusinessId,Stream FROM @Input) scope OUTER APPLY(
              SELECT MAX(AvailableThroughCursor) LastCursor
              FROM dbo.PosSynchronizationOutboxMessages WITH(UPDLOCK,HOLDLOCK)
              WHERE BusinessId=scope.BusinessId AND Stream=scope.Stream) cursorValue
            ORDER BY scope.BusinessId,scope.Stream OPTION(LOOP JOIN,FORCE ORDER,MAXDOP 1);
            INSERT dbo.PosSynchronizationOutboxMessages(
              NotificationId,BusinessId,Stream,AvailableThroughCursor,OccurredAt,EntityType,EntityId,ChangeKind)
            SELECT input.NotificationId,input.BusinessId,input.Stream,
              cursorValue.FirstCursor+ROW_NUMBER() OVER(PARTITION BY input.BusinessId,input.Stream ORDER BY input.CustomerId,input.NotificationId)-1,
              @Now,CASE WHEN input.CustomerId IS NOT NULL THEN N'Customer' END,input.CustomerId,
              CASE WHEN input.CustomerId IS NOT NULL THEN N'Upsert' END
            FROM @Input input JOIN @Cursors cursorValue ON cursorValue.BusinessId=input.BusinessId AND cursorValue.Stream=input.Stream;
            IF @@ROWCOUNT<>@Count THROW 51608,'The financial synchronization batch was not recorded atomically.',1;
            """, connection, transaction);
        command.Parameters.Add("@Rows", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(rows);
        command.Parameters.AddWithValue("@Now", occurredAt);
        command.Parameters.AddWithValue("@Count", rows.Count);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
