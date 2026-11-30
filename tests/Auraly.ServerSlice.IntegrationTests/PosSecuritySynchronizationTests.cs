using System.Net.Http.Json;
using Auraly.Platform.Application.Identity.DTOs;
using Microsoft.Data.SqlClient;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed class PosSecuritySynchronizationTests(ServerSliceFixture fixture)
{
    [Fact]
    public async Task User_and_role_changes_enqueue_the_security_stream_for_the_tenant_business()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var grant = new SqlCommand("""
            INSERT dbo.RolePermissions(RolePermissionId,RoleId,PermissionId,AssignedAt)
            SELECT NEWID(),@RoleId,p.PermissionId,SYSUTCDATETIME()
            FROM dbo.Permissions p WHERE p.Resource=N'users.assign_role'
              AND NOT EXISTS(SELECT 1 FROM dbo.RolePermissions rp
                  WHERE rp.RoleId=@RoleId AND rp.PermissionId=p.PermissionId);
            """, connection);
        grant.Parameters.AddWithValue("@RoleId", fixture.RoleId);
        await grant.ExecuteNonQueryAsync();

        using var client = fixture.CreateAdminClient(
            "users.update",
            "users.assign_role",
            "roles.create",
            "roles.update");

        await ClearSecurityNotificationsAsync();
        using var userResponse = await client.PutAsJsonAsync(
            $"/api/v1/users/{fixture.UserId:D}",
            new UpdateUserRequest("Cajero sincronizado", null, null, null));
        userResponse.EnsureSuccessStatusCode();
        Assert.True(await CountSecurityNotificationsAsync() > 0);

        using var createResponse = await client.PostAsJsonAsync(
            "/api/v1/roles",
            new CreateRoleRequest(
                fixture.TenantId,
                $"Rol sincronizado {Guid.NewGuid():N}",
                "Regresión del stream Security"));
        createResponse.EnsureSuccessStatusCode();
        var role = await createResponse.Content.ReadFromJsonAsync<RoleDto>();
        Assert.NotNull(role);

        using var assignResponse = await client.PostAsJsonAsync(
            $"/api/v1/users/{fixture.UserId:D}/roles",
            new { roleId = role.RoleId, businessId = fixture.BusinessId });
        assignResponse.EnsureSuccessStatusCode();

        await ClearSecurityNotificationsAsync();
        using var roleResponse = await client.PutAsJsonAsync(
            $"/api/v1/roles/{role.RoleId:D}",
            new UpdateRoleRequest(role.Name, "Cambio que debe llegar al login local"));
        roleResponse.EnsureSuccessStatusCode();
        Assert.True(await CountSecurityNotificationsAsync() > 0);
    }

    private async Task ClearSecurityNotificationsAsync()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            DELETE dbo.PosSynchronizationOutboxMessages
            WHERE BusinessId=@BusinessId AND Stream=N'Security';
            """, connection);
        command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<int> CountSecurityNotificationsAsync()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT COUNT(*) FROM dbo.PosSynchronizationOutboxMessages
            WHERE BusinessId=@BusinessId AND Stream=N'Security';
            """, connection);
        command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }
}
