using Microsoft.Data.SqlClient;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed class PermissionStartupTests(ServerSliceFixture fixture)
{
    [Fact]
    public async Task Starting_the_api_preserves_existing_role_grants()
    {
        var roleId = Guid.NewGuid();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using (var customize = new SqlCommand("""
            INSERT dbo.AppRoles(RoleId,TenantId,Name,NormalizedName,Description,IsActive,IsSystemRole,CreatedAt)
            VALUES(@RoleId,@TenantId,N'Administrador personalizado',N'TENANTADMINISTRATOR',N'Acceso elegido por la empresa',1,1,SYSUTCDATETIME());
            INSERT dbo.RolePermissions(RolePermissionId,RoleId,PermissionId,AssignedAt)
            SELECT NEWID(),@RoleId,PermissionId,SYSUTCDATETIME() FROM dbo.Permissions WHERE Resource=N'dashboard.read';
            """, connection))
        {
            customize.Parameters.AddWithValue("@RoleId", roleId);
            customize.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            await customize.ExecuteNonQueryAsync();
        }

        try
        {
            await using var host = fixture.CreateFreshHost();
            using var client = host.CreateClient();
            using var health = await client.GetAsync("/health");
            health.EnsureSuccessStatusCode();

            await using var grants = new SqlCommand("""
                SELECT permission.Resource
                FROM dbo.RolePermissions grantValue
                JOIN dbo.Permissions permission ON permission.PermissionId=grantValue.PermissionId
                WHERE grantValue.RoleId=@RoleId;
                SELECT COUNT(*) FROM dbo.Permissions WHERE Resource IN (N'products.read',N'products.update');
                """, connection);
            grants.Parameters.AddWithValue("@RoleId", roleId);
            await using var rows = await grants.ExecuteReaderAsync();
            var resources = new List<string>();
            while (await rows.ReadAsync()) resources.Add(rows.GetString(0));
            Assert.Equal(new[] { "dashboard.read" }, resources);
            Assert.True(await rows.NextResultAsync());
            Assert.True(await rows.ReadAsync());
            Assert.Equal(2, rows.GetInt32(0));
        }
        finally
        {
            await using var cleanup = new SqlCommand("""
                DELETE dbo.RolePermissions WHERE RoleId=@RoleId;
                DELETE dbo.AppRoles WHERE RoleId=@RoleId;
                """, connection);
            cleanup.Parameters.AddWithValue("@RoleId", roleId);
            await cleanup.ExecuteNonQueryAsync();
        }
    }
}
