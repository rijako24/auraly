using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Auraly.Platform.Application.Common.DTOs;
using Auraly.Platform.Application.Identity.DTOs;
using Auraly.Platform.Domain.Repositories;
using Microsoft.Data.SqlClient;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed class RestaurantConfigurationTests(ServerSliceFixture fixture)
{
    [Theory]
    [InlineData("RestaurantBar")]
    [InlineData("Store")]
    public async Task Existing_business_is_direct_sale_and_old_updates_preserve_its_explicit_mode(string mode)
    {
        var businessId = await CreateBusinessAsync();
        using var client = fixture.CreateAdminClient("businesses.read", "businesses.update");
        var original = await client.GetFromJsonAsync<BusinessDto>($"/api/v1/businesses/{businessId}");
        Assert.Equal("DirectSale", original!.PointOfSaleMode);

        using var change = await client.PutAsJsonAsync($"/api/v1/businesses/{businessId}",
            new { pointOfSaleMode = mode });
        Assert.Equal(HttpStatusCode.OK, change.StatusCode);
        Assert.Equal(mode, (await change.Content.ReadFromJsonAsync<BusinessDto>())!.PointOfSaleMode);

        using var legacyUpdate = await client.PutAsJsonAsync($"/api/v1/businesses/{businessId}",
            new { name = "Sede actualizada" });
        Assert.Equal(HttpStatusCode.OK, legacyUpdate.StatusCode);
        Assert.Equal(mode, (await legacyUpdate.Content.ReadFromJsonAsync<BusinessDto>())!.PointOfSaleMode);
        var unchanged = await client.GetFromJsonAsync<BusinessDto>($"/api/v1/businesses/{fixture.BusinessId}");
        Assert.Equal("DirectSale", unchanged!.PointOfSaleMode);
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT COUNT(*) FROM dbo.PosSynchronizationOutboxMessages
            WHERE BusinessId=@Business AND Stream=N'Configuration';
            """, connection);
        command.Parameters.AddWithValue("@Business", businessId);
        Assert.Equal(1, Convert.ToInt32(await command.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task Waiter_access_options_are_per_business_and_reject_unverified_exclusivity()
    {
        var businessId = await CreateBusinessAsync();
        using var client = fixture.CreateAdminClient("businesses.read", "businesses.update");
        using var mode = await client.PutAsJsonAsync($"/api/v1/businesses/{businessId}",
            new { pointOfSaleMode = "RestaurantBar", restaurantRequireWaiterCredential = false });
        Assert.Equal(HttpStatusCode.OK, mode.StatusCode);
        Assert.False((await mode.Content.ReadFromJsonAsync<BusinessDto>())!.RestaurantRequireWaiterCredential);

        using var rejected = await client.PutAsJsonAsync($"/api/v1/businesses/{businessId}",
            new { restaurantRestrictTableToWaiter = true });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.False((await client.GetFromJsonAsync<BusinessDto>($"/api/v1/businesses/{businessId}"))!
            .RestaurantRestrictTableToWaiter);

        using var enabled = await client.PutAsJsonAsync($"/api/v1/businesses/{businessId}",
            new { restaurantRequireWaiterCredential = true, restaurantRestrictTableToWaiter = true });
        Assert.Equal(HttpStatusCode.OK, enabled.StatusCode);
        var saved = await enabled.Content.ReadFromJsonAsync<BusinessDto>();
        Assert.True(saved!.RestaurantRequireWaiterCredential);
        Assert.True(saved.RestaurantRestrictTableToWaiter);
        Assert.True((await client.GetFromJsonAsync<BusinessDto>($"/api/v1/businesses/{businessId}"))!
            .RestaurantRestrictTableToWaiter);
        Assert.False((await client.GetFromJsonAsync<BusinessDto>($"/api/v1/businesses/{fixture.BusinessId}"))!
            .RestaurantRestrictTableToWaiter);
    }

    [Fact]
    public async Task New_restaurant_persists_credential_optional_choice_instead_of_database_default()
    {
        using var client = fixture.CreateAdminClient("businesses.create", "businesses.read");
        using var created = await client.PostAsJsonAsync("/api/v1/businesses", new
        {
            name = "Restaurante sin clave",
            description = "",
            address = "Calle 1",
            phone = "1234567",
            email = "test@example.com",
            website = "",
            priceSourceBusinessId = fixture.BusinessId,
            pointOfSaleMode = "RestaurantBar",
            restaurantRequireWaiterCredential = false,
            restaurantRestrictTableToWaiter = false,
            restaurantOrdersWhatsAppNumber = "+573000000001"
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var business = await created.Content.ReadFromJsonAsync<BusinessDto>();
        Assert.False(business!.RestaurantRequireWaiterCredential);
        var reloaded = await client.GetFromJsonAsync<BusinessDto>($"/api/v1/businesses/{business.BusinessId}");
        Assert.False(reloaded!.RestaurantRequireWaiterCredential);
        Assert.Equal("+573000000001", reloaded.RestaurantOrdersWhatsAppNumber);
    }

    [Fact]
    public async Task Restaurant_order_number_is_scoped_to_the_site_and_can_be_cleared()
    {
        var businessId = await CreateBusinessAsync(grantAdminAccess: true);
        var url = $"/api/v1/businesses/{businessId}";
        using var client = fixture.CreateAdminClient("businesses.read", "businesses.update");
        const string number = "+573000000002";
        using var wrongMode = await client.PutAsJsonAsync(url, new { restaurantOrdersWhatsAppNumber = number });
        Assert.Equal(HttpStatusCode.BadRequest, wrongMode.StatusCode);

        using var saved = await client.PutAsJsonAsync(url, new
        {
            pointOfSaleMode = "RestaurantBar",
            restaurantOrdersWhatsAppNumber = number
        });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(number, (await saved.Content.ReadFromJsonAsync<BusinessDto>())!.RestaurantOrdersWhatsAppNumber);

        using var legacy = await client.PutAsJsonAsync(url, new { name = "Restaurante actualizado" });
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
        Assert.Equal(number, (await client.GetFromJsonAsync<BusinessDto>(url))!.RestaurantOrdersWhatsAppNumber);
        Assert.Null((await client.GetFromJsonAsync<BusinessDto>($"/api/v1/businesses/{fixture.BusinessId}"))!
            .RestaurantOrdersWhatsAppNumber);

        using var waiter = fixture.CreateAdminClient("restaurant.attend");
        using var forbidden = await waiter.PutAsJsonAsync(url, new { restaurantOrdersWhatsAppNumber = "" });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var cleared = await client.PutAsJsonAsync(url, new { restaurantOrdersWhatsAppNumber = "" });
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        Assert.Null((await client.GetFromJsonAsync<BusinessDto>(url))!.RestaurantOrdersWhatsAppNumber);

        using var restored = await client.PutAsJsonAsync(url, new { restaurantOrdersWhatsAppNumber = number });
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        using var modeChanged = await client.PutAsJsonAsync(url, new { pointOfSaleMode = "DirectSale" });
        Assert.Equal(HttpStatusCode.OK, modeChanged.StatusCode);
        Assert.Equal(number, (await modeChanged.Content.ReadFromJsonAsync<BusinessDto>())!.RestaurantOrdersWhatsAppNumber);
    }

    [Fact]
    public async Task Order_sales_warehouse_options_and_saves_use_the_same_site_and_eligibility()
    {
        var businessId = await CreateBusinessAsync(grantAdminAccess: true);
        var otherBusinessId = await CreateBusinessAsync();
        var eligible = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        var system = Guid.NewGuid();
        var inactive = Guid.NewGuid();
        var noSales = Guid.NewGuid();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            INSERT dbo.Warehouses(WarehouseId,BusinessId,Code,Name,AllowNegativeStockSales,
                                  IsSystem,UseForSales,IsActive,CreatedAt)
            VALUES(@Eligible,@Site,N'VEN',N'Venta local',0,0,1,1,SYSUTCDATETIME()),
                  (@Foreign,@OtherSite,N'VEN',N'Venta ajena',0,0,1,1,SYSUTCDATETIME()),
                  (@System,@Site,N'PED',N'Reservas',0,1,1,1,SYSUTCDATETIME()),
                  (@Inactive,@Site,N'INA',N'Inactiva',0,0,1,0,SYSUTCDATETIME()),
                  (@NoSales,@Site,N'ALM',N'Almacén',0,0,0,1,SYSUTCDATETIME());
            """, connection);
        command.Parameters.AddWithValue("@Site", businessId);
        command.Parameters.AddWithValue("@OtherSite", otherBusinessId);
        command.Parameters.AddWithValue("@Eligible", eligible);
        command.Parameters.AddWithValue("@Foreign", foreign);
        command.Parameters.AddWithValue("@System", system);
        command.Parameters.AddWithValue("@Inactive", inactive);
        command.Parameters.AddWithValue("@NoSales", noSales);
        await command.ExecuteNonQueryAsync();

        using var client = fixture.CreateAdminClient("businesses.read", "businesses.update");
        var url = $"/api/v1/businesses/{businessId}";
        using var inaccessible = await client.GetAsync($"/api/v1/businesses/{otherBusinessId}/order-sales-warehouses");
        Assert.Equal(HttpStatusCode.Forbidden, inaccessible.StatusCode);
        var options = await client.GetFromJsonAsync<PagedResponse<BusinessOrderWarehouse>>($"{url}/order-sales-warehouses");
        Assert.Equal(eligible, Assert.Single(options!.Items).WarehouseId);
        Assert.Equal(1, options.TotalCount);
        foreach (var invalid in new[] { foreign, system, inactive, noSales })
        {
            using var rejected = await client.PutAsJsonAsync(url, new { orderCostCenterId = fixture.BusinessId, orderSalesWarehouseId = invalid });
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }

        using var saved = await client.PutAsJsonAsync(url, new { orderCostCenterId = fixture.BusinessId, orderSalesWarehouseId = eligible });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal(eligible, (await saved.Content.ReadFromJsonAsync<BusinessDto>())!.OrderSalesWarehouseId);
        Assert.Equal(eligible, (await client.GetFromJsonAsync<BusinessDto>(url))!.OrderSalesWarehouseId);
        using var cleared = await client.PutAsJsonAsync(url, new { clearOrderSalesWarehouse = true });
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
        Assert.Null((await cleared.Content.ReadFromJsonAsync<BusinessDto>())!.OrderSalesWarehouseId);
    }

    [Fact]
    public async Task Mode_change_requires_business_permission_and_cannot_cross_tenants()
    {
        var businessId = await CreateBusinessAsync();
        using var waiter = fixture.CreateAdminClient("restaurant.attend");
        using var forbidden = await waiter.PutAsJsonAsync($"/api/v1/businesses/{businessId}",
            new { pointOfSaleMode = "RestaurantBar" });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var foreignBusiness = new SqlCommand(
            "SELECT TOP(1) BusinessId FROM dbo.Businesses WHERE TenantId<>@TenantId ORDER BY BusinessId;", connection);
        foreignBusiness.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        var foreignBusinessId = Assert.IsType<Guid>(await foreignBusiness.ExecuteScalarAsync());
        using var authorized = fixture.CreateAdminClient("businesses.update");
        using var missing = await authorized.PutAsJsonAsync($"/api/v1/businesses/{foreignBusinessId}",
            new { pointOfSaleMode = "RestaurantBar" });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("restaurantbar")]
    [InlineData("")]
    public async Task Invalid_mode_is_rejected_without_changing_the_business(string mode)
    {
        var businessId = await CreateBusinessAsync();
        using var client = fixture.CreateAdminClient("businesses.update", "businesses.read");
        using var response = await client.PutAsJsonAsync($"/api/v1/businesses/{businessId}",
            new { pointOfSaleMode = mode });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("DirectSale", (await client.GetFromJsonAsync<BusinessDto>(
            $"/api/v1/businesses/{businessId}"))!.PointOfSaleMode);
    }

    [Fact]
    public async Task Additive_column_backfills_every_existing_business_and_seed_reruns_preserve_choices()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        // Simulate the previous schema with real historical rows, entirely inside
        // a rolled-back DDL transaction in the isolated local fixture database.
        var schema = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(),
            "database", "Auraly.Database", "Tables", "Businesses.sql"));
        var column = schema.Split('\n').Single(line => line.TrimStart().StartsWith("[PointOfSaleMode]"))
            .Trim().TrimEnd(',');
        await ExecuteAsync(connection, transaction, """
            ALTER TABLE dbo.Businesses DROP CONSTRAINT CK_Businesses_PointOfSaleMode;
            ALTER TABLE dbo.Businesses DROP CONSTRAINT DF_Businesses_PointOfSaleMode;
            ALTER TABLE dbo.Businesses DROP COLUMN PointOfSaleMode;
            """ + $"\nALTER TABLE dbo.Businesses ADD {column};");
        Assert.Equal(0, await ScalarAsync(connection, transaction,
            "SELECT COUNT(*) FROM dbo.Businesses WHERE PointOfSaleMode IS NULL OR PointOfSaleMode<>N'DirectSale';"));
        await ExecuteAsync(connection, transaction,
            "UPDATE dbo.Businesses SET PointOfSaleMode=N'RestaurantBar' WHERE BusinessId=@BusinessId;",
            new SqlParameter("@BusinessId", fixture.BusinessId));
        await RunSeedAsync(connection, transaction);
        await RunSeedAsync(connection, transaction);
        Assert.Equal(1, await ScalarAsync(connection, transaction,
            "SELECT COUNT(*) FROM dbo.Businesses WHERE BusinessId=@BusinessId AND PointOfSaleMode=N'RestaurantBar';",
            new SqlParameter("@BusinessId", fixture.BusinessId)));
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task Waiter_template_has_no_financial_permission_and_reruns_preserve_customization()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await ExecuteAsync(connection, transaction, "EXEC dbo.RestaurantWaiterRoleEnsure @TenantId=@TenantId;",
            new SqlParameter("@TenantId", fixture.TenantId));
        Assert.Equal(1, await ScalarAsync(connection, transaction, """
            SELECT COUNT(*) FROM dbo.RolePermissions assignment
            JOIN dbo.AppRoles role ON role.RoleId=assignment.RoleId
            JOIN dbo.Permissions permission ON permission.PermissionId=assignment.PermissionId
            WHERE role.TenantId=@TenantId AND role.NormalizedName=N'WAITER'
              AND permission.Resource=N'restaurant.attend';
            """, new SqlParameter("@TenantId", fixture.TenantId)));
        Assert.Equal(0, await ScalarAsync(connection, transaction, """
            SELECT COUNT(*) FROM dbo.RolePermissions assignment
            JOIN dbo.AppRoles role ON role.RoleId=assignment.RoleId
            JOIN dbo.Permissions permission ON permission.PermissionId=assignment.PermissionId
            WHERE role.TenantId=@TenantId AND role.NormalizedName=N'WAITER'
              AND permission.Resource<>N'restaurant.attend';
            """, new SqlParameter("@TenantId", fixture.TenantId)));
        var assignmentsBefore = await ScalarAsync(connection, transaction, "SELECT COUNT(*) FROM dbo.UserRoles;");
        await ExecuteAsync(connection, transaction, """
            DELETE assignment FROM dbo.RolePermissions assignment
            JOIN dbo.AppRoles role ON role.RoleId=assignment.RoleId
            WHERE role.TenantId=@TenantId AND role.NormalizedName=N'WAITER';
            UPDATE dbo.AppRoles SET Name=N'Atención personalizada',IsActive=0
            WHERE TenantId=@TenantId AND NormalizedName=N'WAITER';
            """, new SqlParameter("@TenantId", fixture.TenantId));
        await RunSeedAsync(connection, transaction);
        Assert.Equal(0, await ScalarAsync(connection, transaction, """
            SELECT COUNT(*) FROM dbo.RolePermissions assignment
            JOIN dbo.AppRoles role ON role.RoleId=assignment.RoleId
            WHERE role.TenantId=@TenantId AND role.NormalizedName=N'WAITER';
            """, new SqlParameter("@TenantId", fixture.TenantId)));
        Assert.Equal(1, await ScalarAsync(connection, transaction, """
            SELECT COUNT(*) FROM dbo.AppRoles WHERE TenantId=@TenantId
            AND NormalizedName=N'WAITER' AND Name=N'Atención personalizada' AND IsActive=0;
            """, new SqlParameter("@TenantId", fixture.TenantId)));
        Assert.Equal(assignmentsBefore, await ScalarAsync(connection, transaction, "SELECT COUNT(*) FROM dbo.UserRoles;"));
        await transaction.RollbackAsync();
    }

    private async Task<Guid> CreateBusinessAsync(bool grantAdminAccess = false)
    {
        var id = Guid.NewGuid();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            INSERT dbo.Businesses(BusinessId,TenantId,Name,Description,Address,Phone,Email,Website)
            VALUES(@Id,@TenantId,N'Sede modo POS',N'',N'',N'',N'',N'');
            IF @GrantAdminAccess=1
                INSERT dbo.UserRoles(UserRoleId,UserId,RoleId,BusinessId,AssignedAt)
                VALUES(NEWID(),@UserId,@RoleId,@Id,SYSUTCDATETIME());
            """, connection);
        command.Parameters.AddWithValue("@Id", id);
        command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        command.Parameters.AddWithValue("@GrantAdminAccess", grantAdminAccess);
        command.Parameters.AddWithValue("@UserId", fixture.UserId);
        command.Parameters.AddWithValue("@RoleId", fixture.RoleId);
        await command.ExecuteNonQueryAsync();
        return id;
    }

    private static async Task RunSeedAsync(SqlConnection connection, SqlTransaction transaction)
    {
        var script = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "database", "Auraly.Database",
            "Scripts", "Seeds", "SeedRestaurantConfiguration.sql"));
        foreach (var batch in Regex.Split(script, @"^GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            if (!string.IsNullOrWhiteSpace(batch)) await ExecuteAsync(connection, transaction, batch);
    }

    private static async Task ExecuteAsync(SqlConnection connection, SqlTransaction transaction,
        string sql, params SqlParameter[] parameters)
    {
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<int> ScalarAsync(SqlConnection connection, SqlTransaction transaction,
        string sql, params SqlParameter[] parameters)
    {
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddRange(parameters);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (Directory.Exists(Path.Combine(directory.FullName, "database", "Auraly.Database"))) return directory.FullName;
        throw new DirectoryNotFoundException("Repository root was not found.");
    }
}
