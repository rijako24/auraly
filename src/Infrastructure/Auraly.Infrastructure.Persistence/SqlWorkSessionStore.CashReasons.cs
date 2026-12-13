using Auraly.Application.WorkSessions;
using Auraly.Contracts.WorkSessions;
using Auraly.Domain.WorkSessions;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed partial class SqlWorkSessionStore
{
    public async Task<IReadOnlyList<CashMovementReasonView>> ListCashReasonsAsync(
        WorkSessionIdentity identity, Guid businessId, string? direction,
        CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("""
            SELECT FinancialConceptId,Code,Name,Direction,AccountCode,AccountName,CashRequiresReference,AccountId
            FROM accounting.CashMovementConcepts(@Tenant,@Business,@Today)
            WHERE @Direction IS NULL OR Direction=@Direction
            ORDER BY Direction,SortOrder,Name,FinancialConceptId;
            """, connection);
        command.Parameters.AddWithValue("@Tenant", identity.TenantId);
        command.Parameters.AddWithValue("@Business", businessId);
        command.Parameters.AddWithValue("@Today", timeProvider.GetUtcNow().ToOffset(TimeSpan.FromHours(-5)).Date);
        command.Parameters.AddWithValue("@Direction", (object?)direction ?? DBNull.Value);
        var values = new List<CashMovementReasonView>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            values.Add(new(reader.GetGuid(0), businessId, reader.GetString(1), reader.GetString(2),
                reader.GetString(3), null, reader.GetString(4), reader.GetString(5), true,
                reader.GetBoolean(6), true, reader.GetGuid(7), reader.GetGuid(7), true));
        return values;
    }

    public async Task<CashMovementReasonDefinition?> FindCashReasonAsync(
        WorkSessionIdentity identity, Guid businessId, Guid reasonId, Guid documentId,
        CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("""
            -- A retry uses the accepted snapshot even after the concept has been disabled.
            SELECT TOP (1) Code,Name,Direction,CashRequiresReference,AccountId FROM (
              SELECT 0 Priority,c.Code,d.ConceptName Name,d.Direction,c.CashRequiresReference,
                     d.CounterpartAccountId AccountId
              FROM dbo.CashMovementDocuments d
              JOIN reference.FinancialConcepts c ON c.FinancialConceptId=d.ReasonId AND c.TenantId=@Tenant
              WHERE d.BusinessId=@Business AND d.DocumentId=@Document AND d.ReasonId=@Concept
                AND d.ConfirmedByUserId=@User
              UNION ALL
              SELECT 1,Code,Name,Direction,CashRequiresReference,AccountId
              FROM accounting.CashMovementConcepts(@Tenant,@Business,@Today)
              WHERE FinancialConceptId=@Concept
            ) choices ORDER BY Priority;
            """, connection);
        command.Parameters.AddWithValue("@Tenant", identity.TenantId);
        command.Parameters.AddWithValue("@Business", businessId);
        command.Parameters.AddWithValue("@Today", timeProvider.GetUtcNow().ToOffset(TimeSpan.FromHours(-5)).Date);
        command.Parameters.AddWithValue("@Concept", reasonId);
        command.Parameters.AddWithValue("@Document", documentId);
        command.Parameters.AddWithValue("@User", identity.UserId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return CashMovementReasonDefinition.Create(reasonId, businessId, reader.GetString(0), reader.GetString(1),
            Enum.Parse<CashMovementDirection>(reader.GetString(2)), null, reader.GetBoolean(3), true, reader.GetGuid(4));
    }
}
