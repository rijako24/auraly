using System.Net;
using System.Net.Http.Json;
using Auraly.Platform.Application.Identity.DTOs;
using Microsoft.Data.SqlClient;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed class PlatformAdministrationAuthorizationTests(ServerSliceFixture fixture)
{
    private static readonly Guid AuralyTenantId = Guid.Parse("A0A10000-0000-0000-0000-000000000000");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Assignments_use_the_same_site_limits_on_create_and_edit(bool companyWide)
    {
        var tenantId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        var actorRoleId = Guid.NewGuid();
        var operatorRoleId = Guid.NewGuid();
        var platformRoleId = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var seed = connection.CreateCommand();
        seed.CommandText = """
            INSERT dbo.Tenants(TenantId,TenantKey,Name,Email,IsActive,MaximumUsers,MaximumEnrolledDevices,CreatedAt)
            VALUES(@Tenant,CONCAT(N'@scope-',LEFT(CONVERT(NVARCHAR(36),@Tenant),8)),N'Acceso por sede',CONCAT(@Tenant,N'@test.example'),1,10,1,SYSUTCDATETIME());
            INSERT dbo.Businesses(BusinessId,TenantId,Name,Description,Address,Phone,Email,Website)
            VALUES(@First,@Tenant,N'Primera',N'',N'',N'',N'',N''),
                  (@Second,@Tenant,N'Segunda',N'',N'',N'',N'',N''),
                  (@Third,@Tenant,N'Tercera',N'',N'',N'',N'',N'');
            INSERT dbo.AppUsers(UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,FirstName,LastName,IsActive,EmailConfirmed,CreatedAt)
            VALUES(@Actor,@Tenant,N'admin',N'ADMIN',N'admin@test.example',N'ADMIN@TEST.EXAMPLE',N'Admin',N'Prueba',1,1,SYSUTCDATETIME());
            INSERT dbo.AppRoles(RoleId,TenantId,Name,NormalizedName,Description,IsActive,IsSystemRole,CreatedAt)
            VALUES(@ActorRole,@Tenant,N'Administrador',N'ADMINISTRADOR',N'',1,0,SYSUTCDATETIME()),
                  (@OperatorRole,@Tenant,N'Operador',N'OPERADOR',N'',1,0,SYSUTCDATETIME()),
                  (@PlatformRole,@Tenant,N'Operador',N'OPERADOR-PLATAFORMA',N'',1,0,SYSUTCDATETIME());
            INSERT dbo.RolePermissions(RolePermissionId,RoleId,PermissionId,AssignedAt)
            SELECT NEWID(),@ActorRole,PermissionId,SYSUTCDATETIME() FROM dbo.Permissions
            WHERE Resource IN(N'users.read',N'users.create',N'users.update',N'users.assign_role',N'users.remove_role',N'roles.read');
            INSERT dbo.RolePermissions(RolePermissionId,RoleId,PermissionId,AssignedAt)
            SELECT NEWID(),@OperatorRole,PermissionId,SYSUTCDATETIME() FROM dbo.Permissions WHERE Resource=N'users.read';
            INSERT dbo.RolePermissions(RolePermissionId,RoleId,PermissionId,AssignedAt)
            SELECT NEWID(),@PlatformRole,PermissionId,SYSUTCDATETIME() FROM dbo.Permissions WHERE Resource=N'platform.permissions.assign';
            IF @CompanyWide=1
              INSERT dbo.UserRoles(UserRoleId,UserId,RoleId,BusinessId,AssignedAt)
              VALUES(NEWID(),@Actor,@ActorRole,NULL,SYSUTCDATETIME());
            ELSE
              INSERT dbo.UserRoles(UserRoleId,UserId,RoleId,BusinessId,AssignedAt)
              VALUES(NEWID(),@Actor,@ActorRole,@First,SYSUTCDATETIME()),(NEWID(),@Actor,@ActorRole,@Second,SYSUTCDATETIME());
            """;
        seed.Parameters.AddWithValue("@Tenant", tenantId);
        seed.Parameters.AddWithValue("@Actor", actorId);
        seed.Parameters.AddWithValue("@ActorRole", actorRoleId);
        seed.Parameters.AddWithValue("@OperatorRole", operatorRoleId);
        seed.Parameters.AddWithValue("@PlatformRole", platformRoleId);
        seed.Parameters.AddWithValue("@First", first);
        seed.Parameters.AddWithValue("@Second", second);
        seed.Parameters.AddWithValue("@Third", third);
        seed.Parameters.AddWithValue("@CompanyWide", companyWide);
        await seed.ExecuteNonQueryAsync();

        using var client = fixture.CreateTenantUserClient(tenantId, actorId,
            "users.read", "users.create", "users.update", "users.assign_role", "users.remove_role", "roles.read");
        client.DefaultRequestHeaders.Add("X-Business-Id", first.ToString("D"));
        var draft = new CreateUserRequest("delegado", "delegado@test.example", "Auraly-Test-2026!",
            "Cuenta", "Delegada", null, Roles: [new(operatorRoleId, first)]);
        var authorizedSites = companyWide ? new[] { first, second, third } : [first, second];
        var createOptions = (await client.GetFromJsonAsync<UserAccessRoleOption[]>("/api/v1/users/access-role-options"))!;
        var available = Assert.Single(createOptions, role => role.RoleId == operatorRoleId);
        Assert.Equal(authorizedSites.Order(), available.CreateAt.Order());
        var platform = Assert.Single(createOptions, role => role.RoleId == platformRoleId);
        Assert.Equal(available.Name, platform.Name);
        Assert.False(available.IsPlatform);
        Assert.True(platform.IsPlatform);
        Assert.Empty(platform.CreateAt);

        if (!companyWide)
        {
            using var unauthorizedCreate = await client.PostAsJsonAsync("/api/v1/users",
                draft with { Roles = [new(operatorRoleId, first), new(operatorRoleId, third)] });
            Assert.Equal(HttpStatusCode.Forbidden, unauthorizedCreate.StatusCode);
            using var globalCreate = await client.PostAsJsonAsync("/api/v1/users", draft with { Roles = [new(operatorRoleId)] });
            Assert.Equal(HttpStatusCode.Forbidden, globalCreate.StatusCode);
        }

        using var created = await client.PostAsJsonAsync("/api/v1/users", draft);
        created.EnsureSuccessStatusCode();
        var account = (await created.Content.ReadFromJsonAsync<UserDto>())!;
        Assert.Equal(first, Assert.Single(account.Roles).BusinessId);
        var endpoint = $"/api/v1/users/{account.UserId:D}/roles";
        var editOptions = (await client.GetFromJsonAsync<UserAccessRoleOption[]>(
            $"/api/v1/users/access-role-options?userId={account.UserId:D}"))!;
        var editRole = Assert.Single(editOptions, role => role.RoleId == operatorRoleId);
        Assert.Equal(authorizedSites.Order(), editRole.AssignAt.Order());
        Assert.Equal(authorizedSites.Order(), editRole.RemoveAt.Order());
        Assert.Equal(companyWide, editRole.CanRemoveTenantWide);
        Assert.Empty(Assert.Single(editOptions, role => role.RoleId == platformRoleId).AssignAt);
        using (var rejectedBatch = await client.PutAsJsonAsync(endpoint,
            new UpdateUserRoleAssignmentsRequest([new(platformRoleId, first)], [new(operatorRoleId, first)])))
            Assert.Equal(HttpStatusCode.Forbidden, rejectedBatch.StatusCode);
        var unchanged = (await client.GetFromJsonAsync<UserDto>($"/api/v1/users/{account.UserId:D}"))!;
        Assert.Equal(account.Roles, unchanged.Roles);

        if (!companyWide)
        {
            using var unauthorizedUpdate = await client.PutAsJsonAsync(endpoint,
                new UpdateUserRoleAssignmentsRequest([new(operatorRoleId, third)], [new(operatorRoleId, first)]));
            Assert.Equal(HttpStatusCode.Forbidden, unauthorizedUpdate.StatusCode);
            using var legacyGlobal = await client.PostAsJsonAsync(endpoint, new AssignRoleRequest(operatorRoleId));
            Assert.Equal(HttpStatusCode.Forbidden, legacyGlobal.StatusCode);
        }

        var expected = companyWide ? third : second;
        var change = new UpdateUserRoleAssignmentsRequest([new(operatorRoleId, expected)], [new(operatorRoleId, first)]);
        using var updated = await client.PutAsJsonAsync(endpoint, change);
        updated.EnsureSuccessStatusCode();
        var grants = (await updated.Content.ReadFromJsonAsync<UserDto>())!.Roles;
        var grant = Assert.Single(grants);
        Assert.Equal(expected, grant.BusinessId);
        Assert.Equal(companyWide ? "Tercera" : "Segunda", grant.BusinessName);
        using var replay = await client.PutAsJsonAsync(endpoint, change);
        replay.EnsureSuccessStatusCode();
        Assert.Equal(grant, Assert.Single((await replay.Content.ReadFromJsonAsync<UserDto>())!.Roles));
    }

    [Fact]
    public async Task Platform_administration_is_delegable_inside_auraly_and_denied_without_explicit_permissions()
    {
        var rootUserId = Guid.NewGuid();
        var customerTenantId = Guid.NewGuid();
        var customerUserId = Guid.NewGuid();
        var customerRoleId = Guid.NewGuid();
        await SeedActorsAsync(rootUserId, customerTenantId, customerUserId, customerRoleId);

        var rootPermissions = new[]
        {
            "permissions.read", "roles.read", "roles.create", "roles.assign_permissions",
            "users.read", "users.create", "users.update", "users.delete", "users.assign_role",
            "tenants.read", "tenants.capacity.update", "tenants.status.update",
            "tenants.devices.read",
            "tenants.devices.revoke", "platform.permissions.assign",
            "platform.fiscal_certificates.expiry.read"
        };
        using var root = fixture.CreateTenantUserClient(AuralyTenantId, rootUserId, rootPermissions);

        var permissions = await GetPermissionsAsync(root);
        var restrictedResources = new[] { "users.read", "users.update", "users.delete", "roles.assign_permissions" };
        var restrictedRole = await CreateRoleAsync(root, "Soporte sin acceso de plataforma");
        await AssignPermissionsAsync(root, restrictedRole.RoleId, PermissionIds(permissions, restrictedResources), HttpStatusCode.NoContent);
        var restrictedUser = await CreateUserAsync(root, "restricted");
        await AssignRoleAsync(root, restrictedUser.UserId, restrictedRole.RoleId);

        using var restricted = fixture.CreateTenantUserClient(AuralyTenantId, restrictedUser.UserId, restrictedResources);
        using var crossTenantUsers = await restricted.GetAsync($"/api/v1/users?tenantId={fixture.TenantId:D}&page=1&pageSize=10");
        Assert.Equal(HttpStatusCode.Forbidden, crossTenantUsers.StatusCode);

        using var crossTenantUpdate = await restricted.PutAsJsonAsync($"/api/v1/users/{fixture.UserId:D}", new { firstName = "No autorizado" });
        Assert.Equal(HttpStatusCode.Forbidden, crossTenantUpdate.StatusCode);

        using var userWithoutManagement = fixture.CreateTenantUserClient(
            AuralyTenantId, rootUserId);
        using var forbiddenSameTenantCredentialReset = await userWithoutManagement.PostAsJsonAsync(
            $"/api/v1/users/{restrictedUser.UserId:D}/reset-password",
            new { password = "Nueva-Clave-Segura-2026!" });
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenSameTenantCredentialReset.StatusCode);

        using var allowedSameTenantCredentialReset = await restricted.PostAsJsonAsync(
            $"/api/v1/users/{restrictedUser.UserId:D}/reset-password",
            new { password = "Nueva-Clave-Segura-2026!" });
        Assert.Equal(HttpStatusCode.NoContent, allowedSameTenantCredentialReset.StatusCode);

        using var crossTenantDevices = await restricted.GetAsync($"/api/v1/tenants/{fixture.TenantId:D}/devices");
        Assert.Equal(HttpStatusCode.Forbidden, crossTenantDevices.StatusCode);

        using var crossTenantCapacity = await restricted.PutAsJsonAsync($"/api/v1/tenants/{fixture.TenantId:D}", new { maximumUsers = 513, maximumBusinesses = 3 });
        Assert.Equal(HttpStatusCode.Forbidden, crossTenantCapacity.StatusCode);

        var forbiddenEscalation = PermissionIds(permissions, restrictedResources.Append("tenants.read"));
        await AssignPermissionsAsync(restricted, restrictedRole.RoleId, forbiddenEscalation, HttpStatusCode.Forbidden);

        var delegatedRole = await CreateRoleAsync(root, "Consulta multitenant delegada");
        var delegatedResources = new[] { "users.read", "tenants.read" };
        await AssignPermissionsAsync(root, delegatedRole.RoleId, PermissionIds(permissions, delegatedResources), HttpStatusCode.NoContent);
        var delegatedUser = await CreateUserAsync(root, "delegated", delegatedRole.RoleId);
        Assert.Contains(delegatedUser.Roles, assignment => assignment.RoleId == delegatedRole.RoleId);

        using var delegated = fixture.CreateTenantUserClient(AuralyTenantId, delegatedUser.UserId, delegatedResources);
        delegated.DefaultRequestHeaders.Add("X-Tenant-Id", fixture.TenantId.ToString("D"));
        using var allowedUsers = await delegated.GetAsync($"/api/v1/users?tenantId={fixture.TenantId:D}&page=1&pageSize=10");
        Assert.Equal(HttpStatusCode.OK, allowedUsers.StatusCode);

        using var rootInCustomerTenant = fixture.CreateTenantUserClient(
            AuralyTenantId, rootUserId, rootPermissions);
        rootInCustomerTenant.DefaultRequestHeaders.Add(
            "X-Tenant-Id", customerTenantId.ToString("D"));
        using var allowedCrossTenantReset = await rootInCustomerTenant.PostAsJsonAsync(
            $"/api/v1/users/{customerUserId:D}/reset-password",
            new { password = "Nueva-Clave-Segura-2026!" });
        Assert.Equal(HttpStatusCode.NoContent, allowedCrossTenantReset.StatusCode);

        var customerOperatorRoleId = await CreateCustomerOperatorRoleAsync(customerTenantId);
        var createdCustomerUser = await CreateUserAsync(
            rootInCustomerTenant,
            "cross-tenant-created",
            customerOperatorRoleId);
        Assert.Equal(customerTenantId, createdCustomerUser.TenantId);
        Assert.Contains(
            createdCustomerUser.Roles,
            assignment => assignment.RoleId == customerOperatorRoleId);

        using var allowedDevices = await root.GetAsync($"/api/v1/tenants/{fixture.TenantId:D}/devices");
        Assert.Equal(HttpStatusCode.OK, allowedDevices.StatusCode);
        using var allowedCertificateAlerts = await root.GetAsync(
            "/api/v1/tenants/fiscal-certificate-expiry-alerts");
        Assert.Equal(HttpStatusCode.OK, allowedCertificateAlerts.StatusCode);
        using var allowedCapacity = await root.PutAsJsonAsync($"/api/v1/tenants/{fixture.TenantId:D}", new { maximumUsers = 513 });
        var allowedCapacityBody = await allowedCapacity.Content.ReadAsStringAsync();
        Assert.True(allowedCapacity.StatusCode == HttpStatusCode.OK,
            $"Expected OK, got {allowedCapacity.StatusCode}: {allowedCapacityBody}");
        await VerifyBusinessCapacityAsync(root);

        using var customer = fixture.CreateTenantUserClient(
            customerTenantId,
            customerUserId,
            "roles.assign_permissions",
            "platform.permissions.assign",
            "tenants.read",
            "platform.fiscal_certificates.expiry.read");
        using var forbiddenCertificateAlerts = await customer.GetAsync(
            "/api/v1/tenants/fiscal-certificate-expiry-alerts");
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenCertificateAlerts.StatusCode);
        using var customerCrossTenant = fixture.CreateTenantUserClient(
            customerTenantId, customerUserId, "users.read", "tenants.read");
        customerCrossTenant.DefaultRequestHeaders.Add(
            "X-Tenant-Id", AuralyTenantId.ToString("D"));
        using var forbiddenCustomerCrossTenantUsers = await customerCrossTenant.GetAsync(
            $"/api/v1/users?tenantId={AuralyTenantId:D}&page=1&pageSize=10");
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenCustomerCrossTenantUsers.StatusCode);

        using var customerProfile = fixture.CreateTenantUserClient(
            customerTenantId, customerUserId, "tenant.profile.read", "tenant.profile.update");
        using var ownProfile = await customerProfile.GetAsync(
            $"/api/v1/tenants/{customerTenantId:D}");
        Assert.Equal(HttpStatusCode.OK, ownProfile.StatusCode);
        using var ownSubscription = await customerProfile.GetAsync(
            $"/api/v1/tenants/{customerTenantId:D}/subscription");
        Assert.Equal(HttpStatusCode.NoContent, ownSubscription.StatusCode);
        using var foreignProfile = await customerProfile.GetAsync(
            $"/api/v1/tenants/{fixture.TenantId:D}");
        Assert.Equal(HttpStatusCode.Forbidden, foreignProfile.StatusCode);
        using var ownIdentityUpdate = await customerProfile.PutAsJsonAsync(
            $"/api/v1/tenants/{customerTenantId:D}",
            new { name = "Empresa cliente actualizada", email = "empresa-actualizada@customer.test" });
        Assert.Equal(HttpStatusCode.OK, ownIdentityUpdate.StatusCode);
        using var forbiddenOwnCapacityUpdate = await customerProfile.PutAsJsonAsync(
            $"/api/v1/tenants/{customerTenantId:D}", new { maximumUsers = 25 });
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenOwnCapacityUpdate.StatusCode);
        using var forbiddenOwnPricingPolicyUpdate = await customerProfile.PutAsJsonAsync(
            $"/api/v1/tenants/{customerTenantId:D}",
            new { inventoryCostBasis = "WeightedAverageCost" });
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenOwnPricingPolicyUpdate.StatusCode);
        using var forbiddenForeignIdentityUpdate = await customerProfile.PutAsJsonAsync(
            $"/api/v1/tenants/{fixture.TenantId:D}", new { name = "No autorizado" });
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenForeignIdentityUpdate.StatusCode);
        using var forbiddenForeignLogoUpdate = await UploadLogoAsync(
            customerProfile, fixture.TenantId);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenForeignLogoUpdate.StatusCode);
        using var customerWithoutProfilePermission = fixture.CreateTenantUserClient(
            customerTenantId, customerUserId);
        using var forbiddenOwnLogoUpdate = await UploadLogoAsync(
            customerWithoutProfilePermission, customerTenantId);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenOwnLogoUpdate.StatusCode);

        await AssignPermissionsAsync(
            customer,
            customerRoleId,
            PermissionIds(permissions, ["roles.assign_permissions", "platform.permissions.assign", "tenants.read"]),
            HttpStatusCode.Forbidden);
    }

    private async Task VerifyBusinessCapacityAsync(HttpClient platform)
    {
        var tenantPath = $"/api/v1/tenants/{fixture.TenantId:D}";
        const string businessesPath = "/api/v1/businesses";
        var initial = (await platform.GetFromJsonAsync<TenantDto>(tenantPath))!;
        using var operatorClient = fixture.CreateAdminClient("businesses.create", "businesses.delete");
        using var readOnly = fixture.CreateAdminClient("businesses.read");
        using var deniedPreview = await readOnly.GetAsync(
            $"{businessesPath}/{fixture.BusinessId:D}/price-channel-impact?shared=false&active=false");
        Assert.Equal(HttpStatusCode.Forbidden, deniedPreview.StatusCode);
        BusinessDto? createdBusiness = null;
        try
        {
            using var selfIncrease = await operatorClient.PutAsJsonAsync(tenantPath, new { maximumBusinesses = initial.MaximumBusinesses + 1 });
            Assert.Equal(HttpStatusCode.Forbidden, selfIncrease.StatusCode);
            var limit = initial.ActiveBusinessCount + 1;
            using var capacity = await platform.PutAsJsonAsync(tenantPath, new { maximumBusinesses = limit });
            Assert.True(capacity.IsSuccessStatusCode, await capacity.Content.ReadAsStringAsync());
            Assert.Equal(limit, (await capacity.Content.ReadFromJsonAsync<TenantDto>())!.MaximumBusinesses);

            using var underUse = await platform.PutAsJsonAsync(tenantPath, new { maximumBusinesses = 0 });
            Assert.Equal(HttpStatusCode.BadRequest, underUse.StatusCode);
            var attempt = Guid.NewGuid().ToString("N");
            var posts = await Task.WhenAll(Enumerable.Range(1, 2).Select(i =>
                operatorClient.PostAsJsonAsync(businessesPath, new { name = $"Cupo {attempt} {i}", priceSourceBusinessId = fixture.BusinessId })));
            try
            {
                var created = Assert.Single(posts, response => response.StatusCode == HttpStatusCode.Created);
                createdBusiness = (await created.Content.ReadFromJsonAsync<BusinessDto>())!;
                Assert.Single(posts, response => response.StatusCode == HttpStatusCode.Conflict);
                using var reduction = await platform.PutAsJsonAsync(tenantPath, new { maximumBusinesses = limit - 1 });
                Assert.Equal(HttpStatusCode.Conflict, reduction.StatusCode);
                Assert.Equal(limit, (await platform.GetFromJsonAsync<TenantDto>(tenantPath))!.ActiveBusinessCount);
            }
            finally
            {
                foreach (var response in posts) response.Dispose();
            }
        }
        finally
        {
            if (createdBusiness is not null)
            {
                var path = $"{businessesPath}/{createdBusiness.BusinessId:D}";
                var impact = await operatorClient.GetFromJsonAsync<BusinessPriceChannelImpact>(
                    $"{path}/price-channel-impact?shared={createdBusiness.SharesProductPrices}&active=false");
                var confirmation = impact!.Confirmation is null ? "" : $"?priceChannelConfirmation={impact.Confirmation}";
                using var removed = await operatorClient.DeleteAsync(path + confirmation);
                removed.EnsureSuccessStatusCode();
            }
            using var restored = await platform.PutAsJsonAsync(tenantPath, new { maximumBusinesses = initial.MaximumBusinesses });
            restored.EnsureSuccessStatusCode();
        }
    }

    private async Task SeedActorsAsync(Guid rootUserId, Guid customerTenantId, Guid customerUserId, Guid customerRoleId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DECLARE @AuralyRoleId UNIQUEIDENTIFIER=(SELECT RoleId FROM dbo.AppRoles WHERE TenantId=@AuralyTenantId AND NormalizedName=N'ADMINISTRATOR');
            IF @AuralyRoleId IS NULL THROW 51000,N'No existe el rol administrador del tenant @auraly.',1;
            INSERT dbo.AppUsers(UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,FirstName,LastName,IsActive,EmailConfirmed,CreatedAt)
            VALUES(@RootUserId,@AuralyTenantId,CONCAT(N'root-',@RootUserId),UPPER(CONCAT(N'root-',@RootUserId)),CONCAT(@RootUserId,N'@auraly.test'),UPPER(CONCAT(@RootUserId,N'@auraly.test')),N'Root',N'Auraly',1,1,SYSUTCDATETIME());
            INSERT dbo.UserRoles(UserRoleId,UserId,RoleId,BusinessId,AssignedAt) VALUES(NEWID(),@RootUserId,@AuralyRoleId,NULL,SYSUTCDATETIME());

            INSERT dbo.Tenants(TenantId,TenantKey,Name,Email,IsActive,MaximumUsers,MaximumEnrolledDevices,CreatedAt)
            VALUES(@CustomerTenantId,CONCAT(N'@customer-',LEFT(REPLACE(CONVERT(NVARCHAR(36),@CustomerTenantId),N'-',N''),12)),N'Cliente sin autoridad',CONCAT(@CustomerTenantId,N'@customer.test'),1,10,1,SYSUTCDATETIME());
            INSERT dbo.AppUsers(UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,FirstName,LastName,IsActive,EmailConfirmed,CreatedAt)
            VALUES(@CustomerUserId,@CustomerTenantId,N'customer-admin',N'CUSTOMER-ADMIN',CONCAT(@CustomerUserId,N'@customer.test'),UPPER(CONCAT(@CustomerUserId,N'@customer.test')),N'Admin',N'Cliente',1,1,SYSUTCDATETIME());
            INSERT dbo.AppRoles(RoleId,TenantId,Name,NormalizedName,Description,IsActive,IsSystemRole,CreatedAt)
            VALUES(@CustomerRoleId,@CustomerTenantId,N'Administrador cliente',N'CUSTOMER PLATFORM ATTEMPT',N'No puede recibir autoridad de plataforma',1,0,SYSUTCDATETIME());
            INSERT dbo.UserRoles(UserRoleId,UserId,RoleId,BusinessId,AssignedAt) VALUES(NEWID(),@CustomerUserId,@CustomerRoleId,NULL,SYSUTCDATETIME());
            INSERT dbo.RolePermissions(RolePermissionId,RoleId,PermissionId,AssignedAt)
            SELECT NEWID(),@CustomerRoleId,PermissionId,SYSUTCDATETIME() FROM dbo.Permissions
            WHERE Resource IN(N'roles.assign_permissions',N'platform.permissions.assign',N'tenants.read');
            """;
        command.Parameters.AddWithValue("@AuralyTenantId", AuralyTenantId);
        command.Parameters.AddWithValue("@RootUserId", rootUserId);
        command.Parameters.AddWithValue("@CustomerTenantId", customerTenantId);
        command.Parameters.AddWithValue("@CustomerUserId", customerUserId);
        command.Parameters.AddWithValue("@CustomerRoleId", customerRoleId);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<IReadOnlyList<PermissionDto>> GetPermissionsAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/v1/permissions");
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<IReadOnlyList<PermissionDto>>() ?? throw new InvalidOperationException("Empty permission catalog.");
    }

    private async Task<Guid> CreateCustomerOperatorRoleAsync(Guid tenantId)
    {
        var roleId = Guid.NewGuid();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT dbo.AppRoles(
              RoleId,TenantId,Name,NormalizedName,Description,IsActive,IsSystemRole,CreatedAt)
            VALUES(
              @RoleId,@TenantId,N'Operador creado por soporte',@NormalizedName,
              N'Rol ordinario del tenant seleccionado',1,0,SYSUTCDATETIME());
            """;
        command.Parameters.AddWithValue("@RoleId", roleId);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@NormalizedName", $"CROSS TENANT OPERATOR {roleId:N}".ToUpperInvariant());
        await command.ExecuteNonQueryAsync();
        return roleId;
    }

    private static IReadOnlyList<Guid> PermissionIds(IReadOnlyList<PermissionDto> catalog, IEnumerable<string> resources)
    {
        var requested = resources.ToArray();
        var ids = catalog.Where(item => requested.Contains(item.Resource, StringComparer.Ordinal)).Select(item => item.PermissionId).ToArray();
        Assert.Equal(requested.Length, ids.Length);
        return ids;
    }

    private static async Task<RoleDto> CreateRoleAsync(HttpClient client, string name)
    {
        using var response = await client.PostAsJsonAsync("/api/v1/roles", new { tenantId = AuralyTenantId, name = $"{name} {Guid.NewGuid():N}", description = "Regresión multitenant" });
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<RoleDto>() ?? throw new InvalidOperationException("Empty role response.");
    }

    private static async Task<HttpResponseMessage> UploadLogoAsync(HttpClient client, Guid tenantId)
    {
        using var content = new MultipartFormDataContent();
        var image = new ByteArrayContent([0x89, 0x50, 0x4e, 0x47]);
        image.Headers.ContentType = new("image/png");
        content.Add(image, "file", "logo.png");
        return await client.PostAsync($"/api/v1/tenants/{tenantId:D}/logo", content);
    }

    private static async Task<UserDto> CreateUserAsync(HttpClient client, string prefix, Guid? roleId = null)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var roles = roleId.HasValue
            ? new[] { new { roleId = roleId.Value, businessId = (Guid?)null } }
            : [];
        using var response = await client.PostAsJsonAsync("/api/v1/users", new { username = $"{prefix}-{suffix}", email = $"{prefix}-{suffix}@auraly.test", password = "Auraly-Test-2026!", firstName = "Prueba", lastName = prefix, phoneNumber = (string?)null, roles });
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<UserDto>() ?? throw new InvalidOperationException("Empty user response.");
    }

    private static async Task AssignRoleAsync(HttpClient client, Guid userId, Guid roleId)
    {
        using var response = await client.PostAsJsonAsync($"/api/v1/users/{userId:D}/roles", new { roleId, businessId = (Guid?)null });
        response.EnsureSuccessStatusCode();
    }

    private static async Task AssignPermissionsAsync(HttpClient client, Guid roleId, IReadOnlyList<Guid> permissionIds, HttpStatusCode expected)
    {
        using var response = await client.PostAsJsonAsync($"/api/v1/roles/{roleId:D}/permissions", new { permissionIds });
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"Expected {expected}, got {response.StatusCode}: {body}");
    }
}
