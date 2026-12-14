using System.Data;
using System.Text.Json;
using Auraly.Commerce.Accounting.Application;
using Auraly.Commerce.Accounting.Contracts;
using Microsoft.Data.SqlClient;

namespace Auraly.Commerce.Accounting.Infrastructure;

public sealed partial class SqlAccountingStore
{
    public async Task<AccountingCostCenterPage> ListCostCentersAsync(
        AccountingUserIdentity user, AccountingCostCenterQuery query, CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        // Application validates the closed order contract; identifiers never come
        // from SQL parameters or unvalidated client text.
        var order = query.SortBy == "name" ? "Name" : "Code";
        var direction = query.SortDirection == "desc" ? "DESC" : "ASC";
        await using var command = new SqlCommand($"""
            SELECT COUNT(*) FROM dbo.AccountingCostCenters
            WHERE TenantId=@TenantId AND (@Active IS NULL OR IsActive=@Active)
              AND (@Id IS NULL OR CostCenterId=@Id)
              AND (@Ids IS NULL OR CostCenterId IN(SELECT CONVERT(uniqueidentifier,[value]) FROM OPENJSON(@Ids)))
              AND (@Search IS NULL OR Code LIKE @Search OR Name LIKE @Search);
            SELECT CostCenterId,TenantId,Code,Name,IsActive,RowVersion
            FROM dbo.AccountingCostCenters
            WHERE TenantId=@TenantId AND (@Active IS NULL OR IsActive=@Active)
              AND (@Id IS NULL OR CostCenterId=@Id)
              AND (@Ids IS NULL OR CostCenterId IN(SELECT CONVERT(uniqueidentifier,[value]) FROM OPENJSON(@Ids)))
              AND (@Search IS NULL OR Code LIKE @Search OR Name LIKE @Search)
            ORDER BY {order} {direction},CostCenterId
            OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY OPTION(RECOMPILE);
            """, connection);
        command.Parameters.AddWithValue("@TenantId", user.TenantId);
        command.Parameters.Add("@Active", SqlDbType.Bit).Value = (object?)query.IsActive ?? DBNull.Value;
        command.Parameters.Add("@Id", SqlDbType.UniqueIdentifier).Value = (object?)query.CostCenterId ?? DBNull.Value;
        command.Parameters.Add("@Ids", SqlDbType.NVarChar, -1).Value = query.Ids is null ? DBNull.Value : JsonSerializer.Serialize(query.Ids);
        command.Parameters.Add("@Search", SqlDbType.NVarChar, 322).Value = string.IsNullOrWhiteSpace(query.Search)
            ? DBNull.Value : "%" + query.Search + "%";
        command.Parameters.AddWithValue("@Skip", checked((query.Page - 1) * query.PageSize));
        command.Parameters.AddWithValue("@Take", query.PageSize);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var count = reader.GetInt32(0);
        await reader.NextResultAsync(cancellationToken);
        var rows = new List<AccountingCostCenterView>();
        while (await reader.ReadAsync(cancellationToken)) rows.Add(ReadCostCenter(reader));
        return new(rows, query.Page, query.PageSize, count);
    }

    public async Task<AccountingCostCenterView> CreateCostCenterAsync(
        AccountingUserIdentity user, CreateCostCenterRequest request, CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            await using var command = new SqlCommand("""
                INSERT dbo.AccountingCostCenters(CostCenterId,TenantId,Code,Name,IsActive,CreatedAt)
                OUTPUT inserted.CostCenterId,inserted.TenantId,inserted.Code,inserted.Name,
                  inserted.IsActive,inserted.RowVersion
                VALUES(@Id,@Tenant,@Code,@Name,1,@Now);
                """, connection, transaction);
            command.Parameters.AddWithValue("@Id", request.CostCenterId);
            command.Parameters.AddWithValue("@Tenant", user.TenantId);
            command.Parameters.AddWithValue("@Code", request.Code);
            command.Parameters.AddWithValue("@Name", request.Name);
            command.Parameters.AddWithValue("@Now", timeProvider.GetUtcNow());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            var saved = ReadCostCenter(reader);
            await reader.DisposeAsync();
            await transaction.CommitAsync(cancellationToken);
            return saved;
        }
        catch (SqlException error) when (error.Number is 2601 or 2627)
        {
            throw new AccountingConflictException("El código ya existe en esta empresa.");
        }
    }

    public async Task<AccountingCostCenterView> SetCostCenterStatusAsync(
        AccountingUserIdentity user, Guid costCenterId, SetAccountingCostCenterStatusRequest request,
        CancellationToken cancellationToken)
    {
        // The status contract carries no editable metadata. Read only this ID;
        // the caller's version is still checked atomically by the same writer.
        var page = await ListCostCentersAsync(user, new(CostCenterId: costCenterId, PageSize: 1), cancellationToken);
        var current = page.Items.SingleOrDefault()
            ?? throw new AccountingValidationException("El centro no pertenece a esta empresa.");
        return await UpdateCostCenterAsync(user, costCenterId, new(current.Code, current.Name,
            request.IsActive, request.RowVersion ?? ""), cancellationToken);
    }

    public async Task<AccountingCostCenterView> UpdateCostCenterAsync(
        AccountingUserIdentity user, Guid costCenterId, UpdateCostCenterRequest request, CancellationToken cancellationToken)
    {
        var version = RequiredRecordVersion(request.RowVersion);
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            await using var command = new SqlCommand("""
                IF NOT EXISTS(SELECT 1 FROM dbo.AccountingCostCenters WITH(UPDLOCK,HOLDLOCK)
                  WHERE TenantId=@Tenant AND CostCenterId=@Id AND RowVersion=@Version)
                  THROW 51415,N'El centro cambió o no pertenece a esta empresa. Actualiza la lista.',1;
                IF @Active=0 AND (
                  EXISTS(SELECT 1 FROM dbo.Businesses WHERE TenantId=@Tenant AND OrderCostCenterId=@Id)
                  OR EXISTS(SELECT 1 FROM dbo.PosEnrollmentSessions WHERE TenantId=@Tenant AND CostCenterId=@Id
                     AND RedeemedAt IS NULL AND ExpiresAt>SYSDATETIMEOFFSET()))
                  THROW 51413,N'El centro sigue vinculado a pedidos de una sede o a una caja en configuración.',1;
                UPDATE dbo.AccountingCostCenters SET Code=@Code,Name=@Name,IsActive=@Active WHERE TenantId=@Tenant AND CostCenterId=@Id;
                SELECT CostCenterId,TenantId,Code,Name,IsActive,RowVersion
                FROM dbo.AccountingCostCenters WHERE TenantId=@Tenant AND CostCenterId=@Id;
                """, connection, transaction);
            command.Parameters.AddWithValue("@Tenant", user.TenantId);
            command.Parameters.AddWithValue("@Id", costCenterId);
            command.Parameters.Add("@Version", SqlDbType.Timestamp).Value = version;
            command.Parameters.AddWithValue("@Code", request.Code);
            command.Parameters.AddWithValue("@Name", request.Name);
            command.Parameters.AddWithValue("@Active", request.IsActive);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            var saved = ReadCostCenter(reader);
            await reader.DisposeAsync();
            await transaction.CommitAsync(cancellationToken);
            return saved;
        }
        catch (SqlException error) when (error.Number is 2601 or 2627 or 51415)
        {
            throw new AccountingConflictException(error.Number == 51415 ? error.Message : "El código ya existe en esta empresa.");
        }
        catch (SqlException error) when (error.Number is 51413)
        {
            throw new AccountingValidationException(error.Message);
        }
    }

    private static AccountingCostCenterView ReadCostCenter(SqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
        reader.GetBoolean(4), Convert.ToBase64String((byte[])reader[5]));
}
