using System.Net;
using System.Net.Http.Json;
using Auraly.Commerce.Accounting.Contracts;
using Auraly.Contracts.Authorization;
using Auraly.Contracts.Organization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Auraly.Application.WorkSessions;
using Auraly.Pos.Edge.Host;
using Auraly.Pos.Edge.Infrastructure;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed class PosEnrollmentApiTests(ServerSliceFixture fixture)
{
    [Theory]
    [InlineData("Store")]
    [InlineData("RestaurantBar")]
    public async Task Web_only_modes_cannot_authorize_an_offline_register(string mode)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("UPDATE dbo.Businesses SET PointOfSaleMode=@Mode WHERE BusinessId=@Business", connection);
        command.Parameters.AddWithValue("@Mode", mode);
        command.Parameters.AddWithValue("@Business", fixture.BusinessId);
        await command.ExecuteNonQueryAsync();
        try
        {
            using var client = fixture.CreateAdminClient(CommercePermissionCodes.EnrolledDevicesEnroll);
            using var response = await client.PostAsJsonAsync("/api/commerce/v1/pos/enrollments",
                new CreatePosEnrollmentRequest(fixture.BusinessId, fixture.WarehouseId, "No enrolar modo web", fixture.BusinessId));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("solo en la web", await response.Content.ReadAsStringAsync());
        }
        finally
        {
            command.Parameters["@Mode"].Value = "DirectSale";
            await command.ExecuteNonQueryAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Authorized_user_enrolls_and_same_installation_can_recover_a_lost_response(bool additionalCostCenter)
    {
        await PrepareInitialCashierAsync();
        using var client = fixture.CreateAdminClient(
            CommercePermissionCodes.EnrolledDevicesEnroll,
            CommercePermissionCodes.SalesCreate);

        Guid? costCenterId=fixture.BusinessId;
        if(additionalCostCenter)
        {
            costCenterId=Guid.NewGuid();
            using var configuration=fixture.CreateAdminClient(AccountingPermissionCodes.Configure);
            using var center=await configuration.PostAsJsonAsync("/api/commerce/v1/accounting/cost-centers",
                new CreateCostCenterRequest(costCenterId.Value,fixture.TenantId,"ENROLL-"+costCenterId.Value.ToString("N")[..12],"Caja enrolada"));
            Assert.True(center.IsSuccessStatusCode,await center.Content.ReadAsStringAsync());
        }
        using var authorizationResponse = await client.PostAsJsonAsync(
            "/api/commerce/v1/pos/enrollments",
            new CreatePosEnrollmentRequest(
                fixture.BusinessId,
                fixture.WarehouseId,
                "Equipo recepción",costCenterId));
        authorizationResponse.EnsureSuccessStatusCode();
        var authorization =
            await authorizationResponse.Content.ReadFromJsonAsync<PosEnrollmentAuthorization>();
        Assert.NotNull(authorization);
        Assert.Equal(fixture.BusinessId, authorization.Workspace.BusinessId);
        Assert.Equal(fixture.WarehouseId, authorization.Workspace.WarehouseId);
        Assert.Equal(costCenterId,authorization.Workspace.CostCenterId);
        Assert.True(authorization.ExpiresAt > DateTimeOffset.UtcNow);

        var redeemRequest = new RedeemPosEnrollmentRequest(
            authorization.EnrollmentSessionId,
            authorization.RedemptionCode,
            "WORKSTATION-01");
        using var redeemResponse = await client.PostAsJsonAsync(
            "/api/pos/v1/enrollments/redeem",
            redeemRequest);
        Assert.True(redeemResponse.IsSuccessStatusCode,
            await redeemResponse.Content.ReadAsStringAsync());
        var package =
            await redeemResponse.Content.ReadFromJsonAsync<PosEnrollmentPackage>();
        Assert.NotNull(package);
        Assert.NotEqual(Guid.Empty, package.DeviceId);
        Assert.Equal(fixture.BusinessId, package.BusinessId);
        Assert.False(string.IsNullOrWhiteSpace(package.CompanyName));
        Assert.NotNull(package.BusinessAddress);
        Assert.NotNull(package.BusinessPhone);
        Assert.Equal(fixture.WarehouseId, package.WarehouseId);
        Assert.Equal(costCenterId,package.CostCenterId);
        Assert.Matches("^(?!00)\\d{2}$", package.DocumentSeries.SeriesCode);
        Assert.NotEmpty(package.DeviceSecret);
        Assert.False(package.ReusesDevice);
        Assert.NotNull(package.InitialWorkSessions);
        Assert.NotNull(package.OfflineLeaseTrustedPublicKeys);
        Assert.Equal(
            fixture.OfflineLeasePublicKeyPem,
            package.OfflineLeaseTrustedPublicKeys![ServerSliceFixture.OfflineLeaseKeyId]);
        Assert.Null(package.FiscalSeries);
        Assert.NotEqual(Guid.Empty, package.DocumentSeries.SeriesId);
        Assert.NotNull(package.InitialOfflineAccess);
        Assert.Equal(package.InitialUserId, package.InitialOfflineAccess!.User.UserId);
        Assert.Contains(
            CommercePermissionCodes.SalesCreate,
            package.InitialOfflineAccess.User.Permissions);
        Assert.NotNull(package.InitialIdentitySnapshot);
        Assert.Contains(
            package.InitialIdentitySnapshot!.Users,
            user => user.UserId == package.InitialUserId);

        using var repeated = await client.PostAsJsonAsync(
            "/api/pos/v1/enrollments/redeem",
            redeemRequest);
        repeated.EnsureSuccessStatusCode();
        var recovered = await repeated.Content.ReadFromJsonAsync<PosEnrollmentPackage>();
        Assert.NotNull(recovered);
        Assert.Equal(package.DeviceId, recovered.DeviceId);
        Assert.Equal(package.DocumentSeries.SeriesId, recovered.DocumentSeries.SeriesId);
        Assert.False(recovered.ReusesDevice);
        Assert.NotEqual(package.DeviceSecret, recovered.DeviceSecret);

        using var deviceClient = fixture.CreateClient();
        using (var brandingRequest = DeviceRequest(
                   "/api/pos/v1/branding/print", recovered))
        using (var branding = await deviceClient.SendAsync(brandingRequest))
        {
            branding.EnsureSuccessStatusCode();
            var payload = await branding.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            Assert.Equal(fixture.TenantId,
                payload.GetProperty("tenantId").GetGuid());
            Assert.NotNull(branding.Headers.ETag);
            using var unchangedRequest = DeviceRequest(
                "/api/pos/v1/branding/print", recovered);
            unchangedRequest.Headers.IfNoneMatch.Add(branding.Headers.ETag);
            using var unchanged = await deviceClient.SendAsync(unchangedRequest);
            Assert.Equal(HttpStatusCode.NotModified, unchanged.StatusCode);
        }

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT COUNT(*),MAX(CASE WHEN CredentialHash IS NOT NULL THEN 1 ELSE 0 END)
            FROM dbo.EnrolledDevices
            WHERE DeviceId=@DeviceId AND TenantId=@TenantId;
            """, connection);
        command.Parameters.AddWithValue("@DeviceId", package.DeviceId);
        command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1, reader.GetInt32(0));
        Assert.Equal(1, reader.GetInt32(1));
    }

    [Fact]
    public async Task Reenrollment_recovers_device_identity_from_local_numbering_when_package_was_lost()
    {
        using var client = fixture.CreateAdminClient(
            CommercePermissionCodes.EnrolledDevicesEnroll);

        using var firstAuthorizationResponse = await client.PostAsJsonAsync(
            "/api/commerce/v1/pos/enrollments",
            new CreatePosEnrollmentRequest(
                fixture.BusinessId, fixture.WarehouseId, "Equipo reconfigurable", fixture.BusinessId));
        firstAuthorizationResponse.EnsureSuccessStatusCode();
        var firstAuthorization = await firstAuthorizationResponse.Content
            .ReadFromJsonAsync<PosEnrollmentAuthorization>();
        Assert.NotNull(firstAuthorization);
        using var firstRedeemResponse = await client.PostAsJsonAsync(
            "/api/pos/v1/enrollments/redeem",
            new RedeemPosEnrollmentRequest(
                firstAuthorization.EnrollmentSessionId,
                firstAuthorization.RedemptionCode,
                "WORKSTATION-REENROLL"));
        firstRedeemResponse.EnsureSuccessStatusCode();
        var firstPackage = await firstRedeemResponse.Content
            .ReadFromJsonAsync<PosEnrollmentPackage>();
        Assert.NotNull(firstPackage);

        var openSessionId = Guid.NewGuid();
        var openedAt = DateTimeOffset.UtcNow.AddHours(-1);
        await using (var seed = new SqlConnection(fixture.ConnectionString))
        {
            await seed.OpenAsync();
            await using var insert = new SqlCommand("""
                INSERT dbo.WorkSessions(WorkSessionId,TenantId,BusinessId,UserId,DeviceId,OpenedAt,LastActivityAt,Status)
                VALUES(@Session,@Tenant,@Business,@User,@Device,@Opened,@Opened,N'Open');
                """, seed);
            insert.Parameters.AddWithValue("@Session", openSessionId);
            insert.Parameters.AddWithValue("@Tenant", fixture.TenantId);
            insert.Parameters.AddWithValue("@Business", fixture.BusinessId);
            insert.Parameters.AddWithValue("@User", fixture.UserId);
            insert.Parameters.AddWithValue("@Device", firstPackage.DeviceId);
            insert.Parameters.AddWithValue("@Opened", openedAt);
            await insert.ExecuteNonQueryAsync();
        }

        using var secondClient = fixture.CreateAdminClient(
            CommercePermissionCodes.EnrolledDevicesEnroll);
        using var secondAuthorizationResponse = await secondClient.PostAsJsonAsync(
            "/api/commerce/v1/pos/enrollments",
            new CreatePosEnrollmentRequest(
                fixture.BusinessId, fixture.WarehouseId, "Equipo reconfigurable", fixture.BusinessId));
        secondAuthorizationResponse.EnsureSuccessStatusCode();
        var secondAuthorization = await secondAuthorizationResponse.Content
            .ReadFromJsonAsync<PosEnrollmentAuthorization>();
        Assert.NotNull(secondAuthorization);
        using var secondRedeemResponse = await secondClient.PostAsJsonAsync(
            "/api/pos/v1/enrollments/redeem",
            new RedeemPosEnrollmentRequest(
                secondAuthorization.EnrollmentSessionId,
                secondAuthorization.RedemptionCode,
                "WORKSTATION-REENROLL",
                firstPackage.DeviceId));
        secondRedeemResponse.EnsureSuccessStatusCode();
        var secondPackage = await secondRedeemResponse.Content
            .ReadFromJsonAsync<PosEnrollmentPackage>();
        Assert.NotNull(secondPackage);
        Assert.True(secondPackage.ReusesDevice);
        var restored = Assert.Single(secondPackage.InitialWorkSessions!);
        Assert.Equal(openSessionId, restored.WorkSessionId);
        Assert.Equal(fixture.UserId, restored.UserId);
        Assert.Equal(openedAt, restored.OpenedAt);
        using (var scope = fixture.CreateScope())
        {
            var sessions = scope.ServiceProvider.GetRequiredService<IWorkSessionStore>();
            Assert.Empty(await sessions.ReadOpenForEnrollmentAsync(
                Guid.NewGuid(), fixture.BusinessId, firstPackage.DeviceId, default));
            Assert.Empty(await sessions.ReadOpenForEnrollmentAsync(
                fixture.TenantId, Guid.NewGuid(), firstPackage.DeviceId, default));
        }
        Assert.Equal(firstPackage.DeviceId, secondPackage.DeviceId);
        Assert.Equal(firstPackage.DocumentSeries.SeriesId, secondPackage.DocumentSeries.SeriesId);
        Assert.Equal(firstPackage.DocumentSeries.SeriesCode, secondPackage.DocumentSeries.SeriesCode);
        Assert.NotEqual(firstPackage.DeviceSecret, secondPackage.DeviceSecret);

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT
              (SELECT COUNT(*) FROM dbo.DocumentSeries
               WHERE DeviceId=@DeviceId AND DocumentType=N'SalesInvoice'),
              (SELECT COUNT(*) FROM dbo.DocumentSeriesCursors
               WHERE DocumentSeriesId=@SeriesId),
              (SELECT COUNT(*) FROM dbo.EnrolledDevices
               WHERE DeviceId=@DeviceId AND IsActive=1);
            """, connection);
        command.Parameters.AddWithValue("@DeviceId", firstPackage.DeviceId);
        command.Parameters.AddWithValue("@SeriesId", firstPackage.DocumentSeries.SeriesId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1, reader.GetInt32(0));
        Assert.Equal(1, reader.GetInt32(1));
        Assert.Equal(1, reader.GetInt32(2));
    }

    [Fact]
    public async Task New_installation_on_same_machine_gets_its_own_device_and_does_not_rotate_old_credentials()
    {
        using var client = fixture.CreateAdminClient(
            CommercePermissionCodes.EnrolledDevicesEnroll);
        var installationId = $"{Environment.MachineName}:{Environment.UserName}";
        var first = await EnrollAsync(client, installationId);
        using var secondClient = fixture.CreateAdminClient(
            CommercePermissionCodes.EnrolledDevicesEnroll);
        var directory = Path.Combine(Path.GetTempPath(), $"auraly-fresh-enrollment-{Guid.NewGuid():N}");
        var databasePath = Path.Combine(directory, "auraly-pos.db");
        PosEnrollmentPackage second;
        try
        {
            using var authorizationResponse = await secondClient.PostAsJsonAsync(
                "/api/commerce/v1/pos/enrollments",
                new CreatePosEnrollmentRequest(
                    fixture.BusinessId, fixture.WarehouseId, "Otra instalación en el mismo PC", fixture.BusinessId));
            authorizationResponse.EnsureSuccessStatusCode();
            var authorization = await authorizationResponse.Content
                .ReadFromJsonAsync<PosEnrollmentAuthorization>();
            Assert.NotNull(authorization);
            var store = new PosEdgeEnrollmentStore(
                Path.Combine(directory, "enrollment.protected"),
                Path.Combine(directory, "keys"), databasePath);
            var edge = new PosEdgeEnrollmentClient(
                secondClient, store, new PosLocalDeviceIdentityRecovery(databasePath));

            Assert.False(File.Exists(databasePath));
            var result = await edge.RedeemAsync(new LocalPosEnrollmentRequest(
                authorization.EnrollmentSessionId, authorization.RedemptionCode));
            Assert.True(result.RestartRequired);
            second = store.Load()!;
            Assert.False(second.ReusesDevice);
            store.ResetLocalStorageIfRequired(databasePath);
            await PosStorageBootstrap.InitializeAsync(databasePath);
            Assert.True(File.Exists(databasePath));
            Assert.False(store.LoadResultForEnrollment(authorization.EnrollmentSessionId)!.RestartRequired);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }

        Assert.NotEqual(first.DeviceId, second.DeviceId);
        Assert.NotEqual(first.DocumentSeries.SeriesId, second.DocumentSeries.SeriesId);
        Assert.NotEqual(first.DocumentSeries.SeriesCode, second.DocumentSeries.SeriesCode);
        Assert.False(second.ReusesDevice);
        using var oldSync = DeviceRequest(
            $"/api/pos/v1/identity/snapshot?businessId={fixture.BusinessId:D}",
            first);
        using var verificationClient = fixture.CreateAdminClient(
            CommercePermissionCodes.EnrolledDevicesEnroll);
        using var oldSyncResponse = await verificationClient.SendAsync(oldSync);
        Assert.Equal(HttpStatusCode.OK, oldSyncResponse.StatusCode);
    }

    [Fact]
    public async Task Existing_device_can_reenroll_with_local_numbering_when_capacity_is_full()
    {
        var original = await ReadDeviceCapacityAsync();
        using var firstClient = fixture.CreateAdminClient(
            CommercePermissionCodes.EnrolledDevicesEnroll);
        var first = await EnrollAsync(firstClient, "WORKSTATION-FULL-CAPACITY");
        var activeCount = (await ReadDeviceCapacityAsync()).ActiveDevices;
        await SetDeviceCapacityAsync(activeCount);
        try
        {
            using var secondClient = fixture.CreateAdminClient(
                CommercePermissionCodes.EnrolledDevicesEnroll);
            using var authorizationResponse = await secondClient.PostAsJsonAsync(
                "/api/commerce/v1/pos/enrollments",
                new CreatePosEnrollmentRequest(
                    fixture.BusinessId, fixture.WarehouseId, "Caja existente", fixture.BusinessId));
            authorizationResponse.EnsureSuccessStatusCode();
            var authorization = await authorizationResponse.Content
                .ReadFromJsonAsync<PosEnrollmentAuthorization>();
            Assert.NotNull(authorization);
            using var redeemResponse = await secondClient.PostAsJsonAsync(
                "/api/pos/v1/enrollments/redeem",
                new RedeemPosEnrollmentRequest(
                    authorization.EnrollmentSessionId,
                    authorization.RedemptionCode,
                    "WORKSTATION-FULL-CAPACITY",
                    first.DeviceId));
            redeemResponse.EnsureSuccessStatusCode();
            var reused = await redeemResponse.Content
                .ReadFromJsonAsync<PosEnrollmentPackage>();
            Assert.NotNull(reused);
            Assert.True(reused.ReusesDevice);
            Assert.Equal(first.DeviceId, reused.DeviceId);
            Assert.Equal(first.DocumentSeries.SeriesId, reused.DocumentSeries.SeriesId);
            Assert.Equal(activeCount, (await ReadDeviceCapacityAsync()).ActiveDevices);
        }
        finally
        {
            await SetDeviceCapacityAsync(original.MaximumDevices);
        }
    }

    [Fact]
    public async Task Unenrolled_workstation_can_enroll_again_with_a_new_active_identity()
    {
        const string installationId = "WORKSTATION-AFTER-UNENROLL";
        using var client = fixture.CreateUserClient(
            Guid.NewGuid(),
            CommercePermissionCodes.EnrolledDevicesEnroll);

        var first = await EnrollAsync(client, installationId);
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new SqlCommand("""
                UPDATE dbo.EnrolledDevices SET IsActive=0 WHERE DeviceId=@DeviceId;
                UPDATE dbo.DocumentSeries SET IsActive=0 WHERE DeviceId=@DeviceId;
                """, connection);
            command.Parameters.AddWithValue("@DeviceId", first.DeviceId);
            await command.ExecuteNonQueryAsync();
        }

        var second = await EnrollAsync(client, installationId);

        Assert.NotEqual(first.DeviceId, second.DeviceId);
        Assert.NotEqual(first.DeviceSecret, second.DeviceSecret);
        using var oldSync = DeviceRequest(
            $"/api/pos/v1/identity/snapshot?businessId={fixture.BusinessId:D}",
            first);
        using var oldSyncResponse = await client.SendAsync(oldSync);
        Assert.Equal(HttpStatusCode.Unauthorized, oldSyncResponse.StatusCode);
        using var newSync = DeviceRequest(
            $"/api/pos/v1/identity/snapshot?businessId={fixture.BusinessId:D}",
            second);
        using var newSyncResponse = await client.SendAsync(newSync);
        Assert.Equal(HttpStatusCode.OK, newSyncResponse.StatusCode);
        await using var verification = new SqlConnection(fixture.ConnectionString);
        await verification.OpenAsync();
        await using var verify = new SqlCommand("""
            SELECT
              (SELECT COUNT(*) FROM dbo.EnrolledDevices
               WHERE DeviceId=@OldDeviceId AND IsActive=0),
              (SELECT COUNT(*) FROM dbo.EnrolledDevices
               WHERE DeviceId=@NewDeviceId AND IsActive=1);
            """, verification);
        verify.Parameters.AddWithValue("@OldDeviceId", first.DeviceId);
        verify.Parameters.AddWithValue("@NewDeviceId", second.DeviceId);
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1, reader.GetInt32(0));
        Assert.Equal(1, reader.GetInt32(1));
    }
    [Fact]
    public async Task New_device_enrollment_never_exceeds_tenant_capacity()
    {
        var original = await ReadDeviceCapacityAsync();
        await SetDeviceCapacityAsync(original.ActiveDevices + 1);
        try
        {
            using var client = fixture.CreateAdminClient(
                CommercePermissionCodes.EnrolledDevicesEnroll);
            using var authorizationResponse = await client.PostAsJsonAsync(
                "/api/commerce/v1/pos/enrollments",
                new CreatePosEnrollmentRequest(
                    fixture.BusinessId,
                    fixture.WarehouseId,
                    "Equipo sobre cupo", fixture.BusinessId));
            authorizationResponse.EnsureSuccessStatusCode();
            var authorization = await authorizationResponse.Content
                .ReadFromJsonAsync<PosEnrollmentAuthorization>();
            Assert.NotNull(authorization);

            // Another workstation can consume the last slot between preflight and redeem.
            // Redemption must keep the transactional capacity check as the final authority.
            await SetDeviceCapacityAsync(original.ActiveDevices);

            using var redeemResponse = await client.PostAsJsonAsync(
                "/api/pos/v1/enrollments/redeem",
                new RedeemPosEnrollmentRequest(
                    authorization.EnrollmentSessionId,
                    authorization.RedemptionCode,
                    "WORKSTATION-OVER-CAPACITY"));

            Assert.Equal(HttpStatusCode.Conflict, redeemResponse.StatusCode);
            Assert.Equal(original.ActiveDevices, (await ReadDeviceCapacityAsync()).ActiveDevices);
        }
        finally
        {
            await SetDeviceCapacityAsync(original.MaximumDevices);
        }
    }
    [Fact]
    public async Task User_without_enrollment_permission_must_present_supervisor_approval()
    {
        using var client = fixture.CreateAdminClient(
            CommercePermissionCodes.SalesCreate);
        using var response = await client.PostAsJsonAsync(
            "/api/commerce/v1/pos/enrollments",
            new CreatePosEnrollmentRequest(
                fixture.BusinessId,
                fixture.WarehouseId,
                "Equipo no autorizado", fixture.BusinessId));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(
            "identificador de operación",
            await response.Content.ReadAsStringAsync(),
            StringComparison.OrdinalIgnoreCase);
    }

    private async Task<DeviceCapacityState> ReadDeviceCapacityAsync()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT t.MaximumEnrolledDevices,
                   (SELECT COUNT(*) FROM dbo.EnrolledDevices d
                    WHERE d.TenantId=t.TenantId AND d.IsActive=1)
            FROM dbo.Tenants t
            WHERE t.TenantId=@TenantId;
            """, connection);
        command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new DeviceCapacityState(reader.GetInt32(0), reader.GetInt32(1));
    }

    private async Task SetDeviceCapacityAsync(int maximumDevices)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            "UPDATE dbo.Tenants SET MaximumEnrolledDevices=@MaximumDevices WHERE TenantId=@TenantId;",
            connection);
        command.Parameters.AddWithValue("@MaximumDevices", maximumDevices);
        command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }
    private async Task PrepareInitialCashierAsync()
    {
        var verifier = PosOfflinePasswordHasher.Hash(
            "Integration-Cashier-Password-1",
            DateTimeOffset.UtcNow);
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            IF NOT EXISTS(
                SELECT 1
                FROM dbo.RolePermissions rolePermission
                JOIN dbo.Permissions permission
                  ON permission.PermissionId=rolePermission.PermissionId
                WHERE rolePermission.RoleId=@RoleId AND permission.Resource=@SalesCreate)
              INSERT dbo.RolePermissions(RolePermissionId,RoleId,PermissionId,AssignedAt)
              SELECT NEWID(),@RoleId,PermissionId,SYSDATETIMEOFFSET()
              FROM dbo.Permissions WHERE Resource=@SalesCreate;
            UPDATE dbo.AppUsers
            SET PosOfflinePasswordSalt=@Salt,
                PosOfflinePasswordHash=@Hash,
                PosOfflinePasswordIterations=@Iterations,
                PosOfflinePasswordChangedAt=@ChangedAt
            WHERE UserId=@UserId AND TenantId=@TenantId;
            """, connection);
        command.Parameters.AddWithValue("@RoleId", fixture.RoleId);
        command.Parameters.AddWithValue("@SalesCreate", CommercePermissionCodes.SalesCreate);
        command.Parameters.AddWithValue("@UserId", fixture.UserId);
        command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        command.Parameters.Add("@Salt", System.Data.SqlDbType.VarBinary, 16).Value = verifier.Salt;
        command.Parameters.Add("@Hash", System.Data.SqlDbType.VarBinary, 32).Value = verifier.Hash;
        command.Parameters.AddWithValue("@Iterations", verifier.Iterations);
        command.Parameters.AddWithValue("@ChangedAt", verifier.ChangedAt);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<PosEnrollmentPackage> EnrollAsync(
        HttpClient client,
        string installationId)
    {
        using var authorizationResponse = await client.PostAsJsonAsync(
            "/api/commerce/v1/pos/enrollments",
            new CreatePosEnrollmentRequest(
                fixture.BusinessId, fixture.WarehouseId, "Equipo re-enrollable", fixture.BusinessId));
        authorizationResponse.EnsureSuccessStatusCode();
        var authorization = await authorizationResponse.Content
            .ReadFromJsonAsync<PosEnrollmentAuthorization>();
        Assert.NotNull(authorization);
        using var redeemResponse = await client.PostAsJsonAsync(
            "/api/pos/v1/enrollments/redeem",
            new RedeemPosEnrollmentRequest(
                authorization.EnrollmentSessionId,
                authorization.RedemptionCode,
                installationId));
        redeemResponse.EnsureSuccessStatusCode();
        return (await redeemResponse.Content
            .ReadFromJsonAsync<PosEnrollmentPackage>())!;
    }

    private static HttpRequestMessage DeviceRequest(
        string path,
        PosEnrollmentPackage enrollment)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(
            "X-Auraly-Device-Id", enrollment.DeviceId.ToString("D"));
        request.Headers.Add("X-Auraly-Device-Secret", enrollment.DeviceSecret);
        return request;
    }

    private sealed record DeviceCapacityState(int MaximumDevices, int ActiveDevices);
}
