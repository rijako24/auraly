using Auraly.BuildingBlocks.Domain.Documents;
using Auraly.BuildingBlocks.Infrastructure.Persistence;
using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed class SqlOperationalDocumentAllocator : IOperationalDocumentNumberAllocator
{
    // Public checkout holds this before reading its serializable quote so different
    // captures cannot carry competing shared locks into the same series allocation.
    internal const string LockOrderSeriesScopeSql = """
        DECLARE @OrderScopeResult int, @OrderScopeResource nvarchar(255)=CONCAT(N'Auraly:OrderSeriesScope:',@BusinessId);
        EXEC @OrderScopeResult=sys.sp_getapplock @Resource=@OrderScopeResource,@LockMode=N'Exclusive',
          @LockOwner=N'Transaction',@LockTimeout=5000;
        IF @OrderScopeResult<0 THROW 51730,N'No se pudo asignar la serie de pedidos de la sede. Inténtalo de nuevo.',1;
        """;

    Task<AuralyDocumentNumberAssignment> IOperationalDocumentNumberAllocator.AllocateAsync(
        DbConnection connection, DbTransaction transaction, Guid businessId, string documentType,
        DateTimeOffset now, CancellationToken cancellationToken) =>
        AllocateNumberAsync((SqlConnection)connection, (SqlTransaction)transaction,
            businessId, documentType, now, cancellationToken);

    public static async Task<AuralyDocumentNumberAssignment> AllocateNumberAsync(SqlConnection connection,
        SqlTransaction transaction, Guid businessId, string documentType, DateTimeOffset now, CancellationToken ct) =>
        (await AllocateNumbersAsync(connection, transaction, businessId, documentType, 1, now, ct))[0];

    public static async Task<IReadOnlyList<AuralyDocumentNumberAssignment>> AllocateNumbersAsync(
        SqlConnection connection, SqlTransaction transaction, Guid businessId, string documentType,
        int count, DateTimeOffset now, CancellationToken ct) =>
        await AllocateNumbersCoreAsync(connection, transaction, null, businessId, documentType,
            count, true, now, ct);

    public static async Task<AuralyDocumentNumberAssignment> AllocateOrderNumberAsync(
        SqlConnection connection, SqlTransaction transaction, Guid tenantId, Guid businessId,
        DateTimeOffset now, CancellationToken ct) =>
        (await AllocateNumbersCoreAsync(connection, transaction, tenantId, businessId,
            AuralyDocumentTypes.SalesOrder, 1, true, now, ct))[0];

    // Financial captures require a configured series. They share cursor locking,
    // range checks and formatting with other documents without provisioning one.
    public static async Task<AuralyDocumentNumberAssignment> AllocateExistingNumberAsync(
        SqlConnection connection, SqlTransaction transaction, Guid tenantId, Guid businessId,
        string documentType, DateTimeOffset now, CancellationToken ct) =>
        (await AllocateNumbersCoreAsync(connection, transaction, tenantId, businessId, documentType,
            1, false, now, ct))[0];

    private static async Task<IReadOnlyList<AuralyDocumentNumberAssignment>> AllocateNumbersCoreAsync(
        SqlConnection connection, SqlTransaction transaction, Guid? tenantId, Guid businessId,
        string documentType, int count, bool provisionSeries, DateTimeOffset now, CancellationToken ct)
    {
        if (count is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(count));
        await using var command = new SqlCommand($"""
            IF @IsSalesOrder=1
            BEGIN
              IF @TenantId IS NULL THROW 51730,N'La serie de pedidos requiere la sede y su empresa.',1;
              {LockOrderSeriesScopeSql}
              IF @ProvisionSeries=1 AND NOT EXISTS(SELECT 1 FROM dbo.DocumentSeries WITH(READCOMMITTEDLOCK)
                WHERE BusinessId=@BusinessId AND OrderSeriesTenantId=@TenantId)
              BEGIN
                DECLARE @LockResult int, @Resource nvarchar(255)=CONCAT(N'Auraly:OrderSeries:',@TenantId);
                EXEC @LockResult=sys.sp_getapplock @Resource=@Resource,@LockMode=N'Exclusive',
                  @LockOwner=N'Transaction',@LockTimeout=5000;
                IF @LockResult<0 THROW 51730,N'No se pudo asignar la serie de pedidos de la sede. Inténtalo de nuevo.',1;

                IF NOT EXISTS(SELECT 1 FROM dbo.DocumentSeries WITH(READCOMMITTEDLOCK)
                  WHERE BusinessId=@BusinessId AND OrderSeriesTenantId=@TenantId)
                BEGIN
                  DECLARE @NextSiteCode int;
                  SELECT @NextSiteCode=ISNULL(MAX(TRY_CONVERT(int,SeriesCode)),0)+1
                  FROM dbo.DocumentSeries WHERE OrderSeriesTenantId=@TenantId;
                  IF @NextSiteCode>99999999 THROW 51731,N'Se agotaron los códigos de sede para pedidos.',1;
                  INSERT dbo.DocumentSeries(DocumentSeriesId,BusinessId,DeviceId,DocumentType,Prefix,SeriesCode,
                    Padding,RangeStart,RangeEnd,IsOfflineCapable,IsActive,CreatedAt,OrderSeriesTenantId)
                  SELECT NEWID(),BusinessId,NULL,@Type,@Prefix,
                    CASE WHEN @NextSiteCode<10 THEN CONCAT(N'0',@NextSiteCode) ELSE CONVERT(nvarchar(8),@NextSiteCode) END,
                    8,1,99999999,0,1,@Now,TenantId
                  FROM dbo.Businesses WHERE BusinessId=@BusinessId AND TenantId=@TenantId;
                END
              END
            END
            ELSE IF @ProvisionSeries=1 AND NOT EXISTS(SELECT 1 FROM dbo.DocumentSeries WITH(UPDLOCK,HOLDLOCK)
              WHERE BusinessId=@BusinessId AND DocumentType=@Type AND DeviceId IS NULL AND IsActive=1)
              INSERT dbo.DocumentSeries(DocumentSeriesId,BusinessId,DeviceId,DocumentType,Prefix,SeriesCode,
                Padding,RangeStart,RangeEnd,IsOfflineCapable,IsActive,CreatedAt)
              VALUES(NEWID(),@BusinessId,NULL,@Type,@Prefix,N'00',8,1,99999999,0,1,@Now);
            DECLARE @Id uniqueidentifier,@SeriesCode nvarchar(8),@ActualPrefix nvarchar(8),
              @Padding tinyint,@Start bigint,@End bigint;
            SELECT TOP(1) @Id=ds.DocumentSeriesId,@SeriesCode=ds.SeriesCode,@ActualPrefix=ds.Prefix,
              @Padding=ds.Padding,@Start=COALESCE(c.NextConsecutive,ds.RangeStart),@End=ds.RangeEnd
            FROM dbo.DocumentSeries ds WITH(UPDLOCK,HOLDLOCK)
            JOIN dbo.Businesses business ON business.BusinessId=ds.BusinessId
              AND (@TenantId IS NULL OR business.TenantId=@TenantId)
            LEFT JOIN dbo.DocumentSeriesCursors c WITH(UPDLOCK,HOLDLOCK) ON c.DocumentSeriesId=ds.DocumentSeriesId
            WHERE ds.BusinessId=@BusinessId AND ds.DocumentType=@Type AND ds.DeviceId IS NULL AND ds.IsActive=1
              AND (@IsSalesOrder=0 OR ds.OrderSeriesTenantId=@TenantId)
            ORDER BY ds.DocumentSeriesId;
            IF @Id IS NULL THROW 51730,N'No existe una serie activa para el documento.',1;
            IF @Start>@End-@Count+1 THROW 51731,N'La numeración del documento está agotada.',1;
            UPDATE dbo.DocumentSeriesCursors SET NextConsecutive=@Start+@Count,UpdatedAt=@Now WHERE DocumentSeriesId=@Id;
            IF @@ROWCOUNT=0 INSERT dbo.DocumentSeriesCursors(DocumentSeriesId,NextConsecutive,UpdatedAt)
              VALUES(@Id,@Start+@Count,@Now);
            SELECT @Id,@ActualPrefix,@SeriesCode,@Padding,@Start;
            """, connection, transaction);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.Add("@TenantId", System.Data.SqlDbType.UniqueIdentifier).Value = (object?)tenantId ?? DBNull.Value;
        command.Parameters.AddWithValue("@ProvisionSeries", provisionSeries);
        command.Parameters.AddWithValue("@Type", documentType);
        command.Parameters.AddWithValue("@IsSalesOrder", documentType == AuralyDocumentTypes.SalesOrder);
        command.Parameters.AddWithValue("@Prefix", AuralyDocumentTypes.DefaultPrefix(documentType));
        command.Parameters.AddWithValue("@Count", count);
        command.Parameters.AddWithValue("@Now", now);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Document numbering was not allocated.");
        var seriesId = reader.GetGuid(0); var prefix = reader.GetString(1); var seriesCode = reader.GetString(2);
        var padding = reader.GetByte(3); var start = reader.GetInt64(4);
        return Enumerable.Range(0, count).Select(offset => AuralyDocumentNumberAssignment.Create(
            seriesId, documentType, prefix, seriesCode, start + offset, padding)).ToArray();
    }

    public static async Task<long> AllocateSequenceAsync(SqlConnection connection, SqlTransaction transaction,
        Guid businessId, DateTimeOffset now, CancellationToken ct)
    {
        await using var command = new SqlCommand("""
            IF NOT EXISTS(SELECT 1 FROM dbo.BusinessProcessingCursors WITH(UPDLOCK,HOLDLOCK) WHERE BusinessId=@BusinessId)
              INSERT dbo.BusinessProcessingCursors(BusinessId,LastAssignedSequence,LastCompletedSequence,UpdatedAt) VALUES(@BusinessId,0,0,@Now);
            UPDATE dbo.BusinessProcessingCursors WITH(UPDLOCK,HOLDLOCK)
              SET LastAssignedSequence=LastAssignedSequence+1,UpdatedAt=@Now
              OUTPUT inserted.LastAssignedSequence WHERE BusinessId=@BusinessId;
            """, connection, transaction);
        command.Parameters.AddWithValue("@BusinessId", businessId); command.Parameters.AddWithValue("@Now", now);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct));
    }
}
