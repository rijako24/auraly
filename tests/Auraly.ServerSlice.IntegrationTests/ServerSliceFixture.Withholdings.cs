using Microsoft.Data.SqlClient;

namespace Auraly.ServerSlice.IntegrationTests;

public sealed partial class ServerSliceFixture
{
    public async Task<Guid> WithholdingAccountAsync(string code = "236570", bool sale = false)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT TOP (1) AccountId FROM dbo.AccountingAccounts
            WHERE TenantId=@TenantId AND IsActive=1 AND AllowsPosting=1 AND AccountType=@Type
            ORDER BY CASE WHEN Code=@Code THEN 0 WHEN Code LIKE @Prefix THEN 1 ELSE 2 END,Code;
            """, connection);
        command.Parameters.AddWithValue("@TenantId", TenantId);
        command.Parameters.AddWithValue("@Type", sale ? "Asset" : "Liability");
        command.Parameters.AddWithValue("@Code", code);
        command.Parameters.AddWithValue("@Prefix", sale ? "1355%" : "236%");
        return (Guid)(await command.ExecuteScalarAsync() ?? throw new InvalidOperationException("Missing test withholding account."));
    }
}
