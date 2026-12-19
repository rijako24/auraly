using Microsoft.Data.SqlClient;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed class AdministrativeEditingPermissionUpgradeTests(ServerSliceFixture fixture)
{
    [Fact]
    public async Task Migration_adds_only_missing_grants_and_audits_them_once()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        Assert.StartsWith("AuralyServerSlice_", connection.Database);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var command = new SqlCommand("""
            CREATE TABLE #Roles(RoleId uniqueidentifier PRIMARY KEY, TenantId uniqueidentifier,
                Code nvarchar(100), Active bit, SystemRole bit, ReceivesGrants bit);
            """, connection, transaction);
        await command.ExecuteNonQueryAsync();

        command.CommandText = """
            INSERT dbo.Tenants(TenantId,Name,Email)
            SELECT TenantId,N'Prueba de permisos de edición',CONCAT(TenantId,N'@example.invalid')
            FROM (VALUES(@FirstTenant),(@SecondTenant),(@ThirdTenant)) tenants(TenantId);

            INSERT #Roles VALUES
                (NEWID(),@FirstTenant,N'ADMINISTRATOR',1,1,1),
                (NEWID(),@FirstTenant,N'ADMINISTRATIVE',1,0,1),
                (NEWID(),@FirstTenant,N'CASHIER',1,0,0),
                (NEWID(),@SecondTenant,N'ADMINISTRATOR',1,1,1),
                (NEWID(),@SecondTenant,N'ADMINISTRATIVE',0,0,0),
                (NEWID(),@ThirdTenant,N'ADMINISTRATOR',1,0,0),
                (NEWID(),NULL,N'ADMINISTRATIVE',1,0,0);
            INSERT dbo.AppRoles(RoleId,TenantId,Name,NormalizedName,IsActive,IsSystemRole)
            SELECT RoleId,TenantId,Code,Code,Active,SystemRole FROM #Roles;

            INSERT dbo.RolePermissions(RoleId,PermissionId)
            SELECT role.RoleId,permission.PermissionId
            FROM #Roles role CROSS JOIN dbo.Permissions permission
            WHERE role.TenantId=@FirstTenant AND role.Code=N'ADMINISTRATOR'
              AND permission.Resource IN(N'accounting.manual.send',N'accounting.manual.correct-journal');
            """;
        command.Parameters.AddWithValue("@FirstTenant", Guid.NewGuid());
        command.Parameters.AddWithValue("@SecondTenant", Guid.NewGuid());
        command.Parameters.AddWithValue("@ThirdTenant", Guid.NewGuid());
        await command.ExecuteNonQueryAsync();

        for (var pass = 0; pass < 2; pass++)
            await fixture.ApplyReleaseScriptAsync("0.1.1-rc105", "post.sql", connection, transaction);

        command.CommandText = """
            SELECT role.ReceivesGrants,permission.Resource,COUNT(*)
            FROM #Roles role
            JOIN dbo.RolePermissions grantValue ON grantValue.RoleId=role.RoleId
            JOIN dbo.Permissions permission ON permission.PermissionId=grantValue.PermissionId
            GROUP BY role.ReceivesGrants,permission.Resource
            ORDER BY permission.Resource;

            SELECT JSON_VALUE(log.NewValues,'$.resource'),COUNT(*)
            FROM dbo.AuditLogs log
            JOIN #Roles role ON log.EntityId=CONVERT(nvarchar(36),role.RoleId) AND log.TenantId=role.TenantId
            WHERE log.Action=N'AdministrativeDocumentEditingGrantAdded'
            GROUP BY JSON_VALUE(log.NewValues,'$.resource')
            ORDER BY JSON_VALUE(log.NewValues,'$.resource');
            """;
        await using var reader = await command.ExecuteReaderAsync();
        var grants = new List<(bool, string, int)>();
        while (await reader.ReadAsync())
            grants.Add((reader.GetBoolean(0), reader.GetString(1), reader.GetInt32(2)));
        Assert.Equal([(true, "accounting.manual.correct-journal", 3), (true, "accounting.manual.send", 1),
            (true, "purchasing.purchase-orders.edit-confirmed", 3)], grants);

        Assert.True(await reader.NextResultAsync());
        var audit = new List<(string, int)>();
        while (await reader.ReadAsync())
            audit.Add((reader.GetString(0), reader.GetInt32(1)));
        Assert.Equal([("accounting.manual.correct-journal", 2), ("purchasing.purchase-orders.edit-confirmed", 3)], audit);
    }
}
