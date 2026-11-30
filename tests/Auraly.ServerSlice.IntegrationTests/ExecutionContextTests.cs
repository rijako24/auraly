using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Auraly.Api;
using Microsoft.Extensions.DependencyInjection;
using Auraly.Contracts.Fiscal;
using Auraly.Contracts.Sales;
using Auraly.Contracts.WorkSessions;
using Auraly.Commerce.Accounting.Contracts;
using Auraly.Contracts.Payables;
using Auraly.Contracts.Receivables;
using Microsoft.Data.SqlClient;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed class ExecutionContextTests(ServerSliceFixture fixture)
{
    [Fact]
    public async Task Invoice_history_reads_the_authorized_selected_tenant_without_changing_POS_money_scope()
    {
        var tenantId = Guid.NewGuid(); var businessId = Guid.NewGuid(); var roleId = Guid.NewGuid();
        await SeedAdditionalMembership(tenantId, businessId, roleId);
        try
        {
            await using (var connection = new SqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var setup = new SqlCommand("""
                    INSERT dbo.RolePermissions(RolePermissionId,RoleId,PermissionId,AssignedAt)
                    SELECT NEWID(),@Role,PermissionId,SYSUTCDATETIME()
                    FROM dbo.Permissions WHERE Resource=N'sales.reprint';
                    """, connection);
                setup.Parameters.AddWithValue("@Role", roleId);
                await setup.ExecuteNonQueryAsync();
            }
            using var client = fixture.CreateAdminClientWithBusinessHeader(businessId, "sales.reprint");
            client.DefaultRequestHeaders.Add("X-Tenant-Id", tenantId.ToString("D"));
            using var history = await client.PostAsJsonAsync("/api/commerce/v1/pos/drafts/sales/search",
                new { context = new { businessId }, search = "", skip = 0, take = 20, dateRangeVersion = 2 });
            Assert.True(history.IsSuccessStatusCode, await history.Content.ReadAsStringAsync());
            using var historyJson = JsonDocument.Parse(await history.Content.ReadAsStringAsync());
            Assert.Equal(0, historyJson.RootElement.GetProperty("items").GetArrayLength());
            foreach (var option in new[] { "customers", "products" })
            {
                using var options = await client.PostAsJsonAsync($"/api/commerce/v1/pos/drafts/history/{option}/search",
                    new { context = new { businessId }, search = "", skip = 0, take = 20 });
                Assert.True(options.IsSuccessStatusCode, await options.Content.ReadAsStringAsync());
            }
            foreach (var action in new[] { "receipt", "reprint-audit" })
            {
                using var absent = await client.PostAsJsonAsync($"/api/commerce/v1/pos/drafts/sales/{Guid.NewGuid():D}/{action}",
                    new { businessId });
                Assert.Equal(HttpStatusCode.NotFound, absent.StatusCode);
            }
            // Exercise a real document as well: the identity can originate in
            // another tenant while the authorized administrative scope owns it.
            var sale=fixture.CreateUniqueValidRequest();
            using(var upload=fixture.CreateUploadMessage(sale))
            using(var accepted=await fixture.CreateClient().SendAsync(upload))
                Assert.True(accepted.IsSuccessStatusCode,await accepted.Content.ReadAsStringAsync());
            using(var selected=fixture.CreateAdminClient(tenantId,"sales.reprint"))
            {
                selected.DefaultRequestHeaders.Add("X-Tenant-Id",fixture.TenantId.ToString("D"));
                using var receipt=await selected.PostAsJsonAsync($"/api/commerce/v1/pos/drafts/sales/{sale.DocumentId:D}/receipt",
                    new {businessId=fixture.BusinessId});
                Assert.True(receipt.IsSuccessStatusCode,await receipt.Content.ReadAsStringAsync());
                var rendered=(await receipt.Content.ReadFromJsonAsync<OnlineSalesReceipt>())!;
                Assert.Equal(sale.DocumentId,rendered.DocumentId);
                Assert.Equal(sale.CommercialSnapshot.PayableAmount,rendered.PayableAmount);
                using var audit=await selected.PostAsJsonAsync($"/api/commerce/v1/pos/drafts/sales/{sale.DocumentId:D}/reprint-audit",
                    new {businessId=fixture.BusinessId});
                Assert.True(audit.IsSuccessStatusCode,await audit.Content.ReadAsStringAsync());
                await using var connection=new SqlConnection(fixture.ConnectionString);await connection.OpenAsync();
                await using var recorded=new SqlCommand("""
                    SELECT COUNT(*) FROM dbo.AuditLogs WHERE Action=N'Sales.Reprinted' AND TenantId=@Tenant
                      AND BusinessId=@Business AND EntityId=CONVERT(nvarchar(100),@Document) AND UserId=@User;
                    """,connection);
                recorded.Parameters.AddWithValue("@Tenant",fixture.TenantId);
                recorded.Parameters.AddWithValue("@Business",fixture.BusinessId);
                recorded.Parameters.AddWithValue("@Document",sale.DocumentId);
                recorded.Parameters.AddWithValue("@User",fixture.UserId);
                Assert.Equal(1,Convert.ToInt32(await recorded.ExecuteScalarAsync()));
            }
            using var money = await client.GetAsync("/api/commerce/v1/pos/settlement-configuration");
            Assert.Equal(HttpStatusCode.Forbidden, money.StatusCode);
            client.DefaultRequestHeaders.Remove("X-Tenant-Id");
            client.DefaultRequestHeaders.Add("X-Tenant-Id", Guid.NewGuid().ToString("D"));
            using var unrelated = await client.PostAsJsonAsync("/api/commerce/v1/pos/drafts/sales/search",
                new { context = new { businessId }, search = "", skip = 0, take = 20, dateRangeVersion = 2 });
            Assert.Equal(HttpStatusCode.Forbidden, unrelated.StatusCode);
        }
        finally { await DeleteAdditionalMembership(tenantId, businessId, roleId); }
    }

    [Theory]
    [InlineData(ReceivablesPermissionCodes.RegisterPayment, true)]
    [InlineData(PayablesPermissionCodes.RegisterPayment, true)]
    [InlineData(AccountingPermissionCodes.Read, true)]
    [InlineData(ReceivablesPermissionCodes.Read, false)]
    public async Task Administrative_payment_configuration_uses_the_authorized_selected_tenant_while_POS_keeps_identity_scope(
        string permission, bool allowed)
    {
        var tenantId = Guid.NewGuid(); var businessId = Guid.NewGuid(); var roleId = Guid.NewGuid();
        await SeedAdditionalMembership(tenantId, businessId, roleId);
        try
        {
            await using (var connection = new SqlConnection(fixture.ConnectionString))
            {
                await connection.OpenAsync();
                await using var setup = new SqlCommand("""
                    INSERT dbo.RolePermissions(RolePermissionId,RoleId,PermissionId,AssignedAt)
                    SELECT NEWID(),@RoleId,PermissionId,SYSUTCDATETIME()
                    FROM dbo.Permissions WHERE Resource=@Permission;
                    IF @@ROWCOUNT<>1 THROW 51999,'Expected one existing financial permission.',1;
                    """, connection);
                setup.Parameters.AddWithValue("@RoleId", roleId);
                setup.Parameters.AddWithValue("@Permission", permission);
                await setup.ExecuteNonQueryAsync();
            }
            using var client = fixture.CreateAdminClientWithBusinessHeader(businessId, permission);
            client.DefaultRequestHeaders.Add("X-Tenant-Id", tenantId.ToString("D"));
            using (var reads = new InventoryBalanceProcessingTests.CommandCounter(
                new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog,
                commandFilter: command => command.CommandText.Contains(
                    "SELECT TenantId FROM dbo.Tenants", StringComparison.Ordinal)))
            using (var response = await client.GetAsync("/api/commerce/v1/accounting/settlement-configuration"))
            {
                Assert.Equal(allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden, response.StatusCode);
                Assert.Equal(allowed ? 1 : 0, reads.Count);
                if (allowed)
                {
                    var configuration = (await response.Content.ReadFromJsonAsync<PosAccountingSettlementConfiguration>())!;
                    Assert.False(configuration.IsAccountingEnabled);
                    Assert.Empty(configuration.BankAccounts);
                    Assert.Equal(2, configuration.PaymentMethods!.ContractVersion);
                    Assert.Empty(configuration.PaymentMethods.Forms);
                }
            }
            using var pos = await client.GetAsync("/api/commerce/v1/pos/settlement-configuration");
            Assert.Equal(HttpStatusCode.Forbidden, pos.StatusCode);
            client.DefaultRequestHeaders.Remove("X-Tenant-Id");
            client.DefaultRequestHeaders.Add("X-Tenant-Id", Guid.NewGuid().ToString("D"));
            using var unrelated = await client.GetAsync("/api/commerce/v1/accounting/settlement-configuration");
            Assert.Equal(HttpStatusCode.Forbidden, unrelated.StatusCode);
        }
        finally { await DeleteAdditionalMembership(tenantId, businessId, roleId); }
    }

    [Theory]
    [InlineData("Pacific/Kiritimati", "Pacific/Kiritimati")]
    [InlineData("SA Pacific Standard Time", "America/Bogota")]
    public async Task Lists_only_tenants_and_businesses_assigned_through_roles(string configuredZone, string browserZone)
    {
        var tenantId = Guid.NewGuid();
        var businessId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        await SeedAdditionalMembership(tenantId, businessId, roleId, configuredZone);
        try
        {
            using var client = fixture.CreateAdminClient();
            client.DefaultRequestHeaders.Remove("X-Business-Id");
            var tenants = await client.GetFromJsonAsync<List<TenantOption>>(
                "/api/v1/execution-context/tenants");

            Assert.NotNull(tenants);
            Assert.Contains(tenants, item => item.TenantId == fixture.TenantId);
            Assert.Contains(tenants, item => item.TenantId == tenantId);

            client.DefaultRequestHeaders.Add("X-Tenant-Id", tenantId.ToString("D"));
            using var reads = new InventoryBalanceProcessingTests.CommandCounter(
                new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog,
                commandFilter: command => command.CommandText == "dbo.ExecutionBusinessesList");
            var businesses = await client.GetFromJsonAsync<List<BusinessOption>>(
                "/api/v1/execution-context/businesses");

            var selected = Assert.Single(businesses!);
            Assert.Equal(businessId, selected.BusinessId);
            Assert.Equal(tenantId, selected.TenantId);
            Assert.Equal(browserZone, selected.TimeZone);
            Assert.Equal(1, reads.Count);
        }
        finally
        {
            await DeleteAdditionalMembership(tenantId, businessId, roleId);
        }
    }

    [Fact]
    public async Task Order_warehouses_are_returned_for_authorized_sites_only()
    {
        var tenantId = Guid.NewGuid();
        var firstSite = Guid.NewGuid();
        var secondSite = Guid.NewGuid();
        var hiddenSite = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        var firstWarehouse = Guid.NewGuid();
        var secondWarehouse = Guid.NewGuid();
        await SeedAdditionalMembership(tenantId, firstSite, roleId);
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        async Task ExecuteAsync(string sql)
        {
            await using var command = new SqlCommand(sql, connection);
            command.Parameters.AddWithValue("@TenantId", tenantId);
            command.Parameters.AddWithValue("@First", firstSite);
            command.Parameters.AddWithValue("@Second", secondSite);
            command.Parameters.AddWithValue("@Hidden", hiddenSite);
            command.Parameters.AddWithValue("@User", fixture.UserId);
            command.Parameters.AddWithValue("@Role", roleId);
            command.Parameters.AddWithValue("@FirstWarehouse", firstWarehouse);
            command.Parameters.AddWithValue("@SecondWarehouse", secondWarehouse);
            await command.ExecuteNonQueryAsync();
        }
        try
        {
            await ExecuteAsync("""
                INSERT dbo.Businesses(BusinessId,TenantId,Name,Description,Address,Phone,Email,Website)
                VALUES(@Second,@TenantId,N'Sede dos',N'',N'',N'',N'',N''),
                      (@Hidden,@TenantId,N'Sede tres',N'',N'',N'',N'',N'');
                INSERT dbo.Warehouses(WarehouseId,BusinessId,Code,Name,AllowNegativeStockSales,CreatedAt)
                VALUES(@FirstWarehouse,@First,N'VEN',N'Venta uno',0,SYSUTCDATETIME()),
                      (@SecondWarehouse,@Second,N'VEN',N'Venta dos',1,SYSUTCDATETIME());
                UPDATE dbo.Businesses SET OrderSalesWarehouseId=@FirstWarehouse WHERE BusinessId=@First;
                UPDATE dbo.Businesses SET OrderSalesWarehouseId=@SecondWarehouse WHERE BusinessId=@Second;
                """);
            using var client = fixture.CreateAdminClient();
            client.DefaultRequestHeaders.Remove("X-Business-Id");
            client.DefaultRequestHeaders.Add("X-Tenant-Id", tenantId.ToString("D"));
            const string url = "/api/v1/execution-context/businesses";
            var only = Assert.Single((await client.GetFromJsonAsync<List<BusinessOption>>(url))!);
            Assert.Equal(firstSite, only.BusinessId);
            Assert.Equal(firstWarehouse, only.OrderSalesWarehouse?.WarehouseId);

            await ExecuteAsync("""
                INSERT dbo.UserRoles(UserRoleId,UserId,RoleId,BusinessId,AssignedAt)
                VALUES(NEWID(),@User,@Role,@Second,SYSUTCDATETIME());
                """);
            var assigned = (await client.GetFromJsonAsync<List<BusinessOption>>(url))!;
            Assert.Equal(2, assigned.Count);
            Assert.Contains(assigned, business => business.BusinessId == firstSite && business.OrderSalesWarehouse?.WarehouseId == firstWarehouse);
            Assert.Contains(assigned, business => business.BusinessId == secondSite
                && business.OrderSalesWarehouse?.WarehouseId == secondWarehouse
                && business.OrderSalesWarehouse.AllowsNegativeStockSales);
            Assert.DoesNotContain(assigned, business => business.BusinessId == hiddenSite);
        }
        finally
        {
            await ExecuteAsync("""
                DELETE dbo.UserRoles WHERE RoleId=@Role AND BusinessId=@Second;
                UPDATE dbo.Businesses SET OrderSalesWarehouseId=NULL WHERE BusinessId IN (@First,@Second);
                DELETE dbo.Warehouses WHERE WarehouseId IN (@FirstWarehouse,@SecondWarehouse);
                DELETE dbo.Businesses WHERE BusinessId IN (@Second,@Hidden);
                """);
            await DeleteAdditionalMembership(tenantId, firstSite, roleId);
        }
    }

    [Fact]
    public async Task Allows_reading_work_sessions_in_an_assigned_selected_tenant()
    {
        var tenantId = Guid.NewGuid();
        var businessId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        await SeedCrossTenantWorkSessionScope(tenantId, businessId, warehouseId, roleId);
        try
        {
            using var client = fixture.CreateAdminClientWithBusinessHeader(
                businessId, "work-sessions.read");
            client.DefaultRequestHeaders.Add("X-Tenant-Id", tenantId.ToString("D"));

            using var response = await client.GetAsync(
                "/api/commerce/v1/work-sessions/current");

            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

            // Reading an assigned company's sessions does not authorize opening
            // a money session outside the immutable company of this login.
            using var opening = await client.PostAsJsonAsync(
                "/api/commerce/v1/work-sessions/current", new OpenWorkSessionRequest(businessId));
            Assert.Equal(HttpStatusCode.Forbidden, opening.StatusCode);

            await using var connection = new SqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using var count = new SqlCommand(
                "SELECT COUNT(*) FROM dbo.WorkSessions WHERE BusinessId=@BusinessId;",
                connection);
            count.Parameters.AddWithValue("@BusinessId", businessId);
            Assert.Equal(0, Convert.ToInt32(await count.ExecuteScalarAsync()));
        }
        finally
        {
            await DeleteCrossTenantWorkSessionScope(tenantId, businessId, roleId);
        }
    }
    [Fact]
    public async Task Legacy_manual_fiscal_configuration_endpoints_are_not_exposed()
    {
        var businessId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        await SeedFiscalConfigurationScope(businessId, roleId);
        try
        {
            using var client = fixture.CreateAdminClientWithBusinessHeader(
                businessId,
                FiscalPermissionCodes.ConfigurationRead,
                FiscalPermissionCodes.ConfigurationManage);
            client.DefaultRequestHeaders.Add("X-Tenant-Id", fixture.TenantId.ToString("D"));
            using var numberingResponse = await client.PutAsJsonAsync(
                $"/api/commerce/v1/fiscal/numbering?businessId={businessId:D}",
                new { initialConsecutive = 250 });
            using var resolutionResponse = await client.PutAsJsonAsync(
                $"/api/commerce/v1/fiscal/configuration?businessId={businessId:D}",
                new { authorizationNumber = "legacy" });

            Assert.Equal(HttpStatusCode.NotFound, numberingResponse.StatusCode);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, resolutionResponse.StatusCode);
        }
        finally
        {
            await DeleteFiscalConfigurationScope(businessId, roleId);
        }
    }
    [Fact]
    public async Task Rejects_a_tenant_without_membership()
    {
        using var client = fixture.CreateAdminClient();
        client.DefaultRequestHeaders.Add("X-Tenant-Id", Guid.NewGuid().ToString("D"));

        using var response = await client.GetAsync(
            "/api/v1/execution-context/businesses");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Rejects_a_business_that_belongs_to_a_different_selected_tenant()
    {
        var otherTenantId = Guid.NewGuid();
        var otherBusinessId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        await SeedAdditionalMembership(otherTenantId, otherBusinessId, roleId);
        try
        {
            using var client = fixture.CreateAdminClientWithBusinessHeader(otherBusinessId);
            client.DefaultRequestHeaders.Add(
                "X-Tenant-Id", fixture.TenantId.ToString("D"));

            using var response = await client.GetAsync(
                "/api/v1/execution-context/businesses");

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
        finally
        {
            await DeleteAdditionalMembership(otherTenantId, otherBusinessId, roleId);
        }
    }

    [Fact]
    public async Task Business_owned_domain_roots_have_a_database_foreign_key_to_businesses()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            """
            DECLARE @Expected TABLE(SchemaName SYSNAME NOT NULL,TableName SYSNAME NOT NULL);
            INSERT @Expected(SchemaName,TableName) VALUES
              (N'dbo',N'Warehouses'),
              (N'dbo',N'Orders'),
              (N'dbo',N'SalesDocuments'),
              (N'dbo',N'AccountingEntries'),
              (N'payroll',N'Runs');

            SELECT CONCAT(expected.SchemaName,N'.',expected.TableName)
            FROM @Expected expected
            WHERE NOT EXISTS
            (
                SELECT 1
                FROM sys.foreign_keys fk
                INNER JOIN sys.tables parentTable
                    ON parentTable.object_id=fk.parent_object_id
                INNER JOIN sys.schemas parentSchema
                    ON parentSchema.schema_id=parentTable.schema_id
                INNER JOIN sys.tables referencedTable
                    ON referencedTable.object_id=fk.referenced_object_id
                INNER JOIN sys.schemas referencedSchema
                    ON referencedSchema.schema_id=referencedTable.schema_id
                WHERE parentSchema.name=expected.SchemaName
                  AND parentTable.name=expected.TableName
                  AND referencedSchema.name=N'dbo'
                  AND referencedTable.name=N'Businesses'
            );
            """, connection);

        var missing = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            missing.Add(reader.GetString(0));

        Assert.Empty(missing);
    }

    [Fact]
    public async Task Production_context_resolves_permissions_from_persisted_roles_only()
    {
        var directory = fixture.Services.GetRequiredService<SqlExecutionContextDirectory>();

        var access = await directory.ResolveAccessAsync(
            fixture.UserId,
            fixture.TenantId,
            fixture.BusinessId,
            CancellationToken.None);

        Assert.True(access.IsAllowed);
        Assert.DoesNotContain("forged.permission", access.Permissions);
    }

    private async Task SeedAdditionalMembership(
        Guid tenantId,
        Guid businessId,
        Guid roleId, string timeZone = "America/Bogota")
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            """
            INSERT dbo.Tenants(TenantId,Name,Email,IsActive,CreatedAt)
            VALUES(@TenantId,N'Tenant adicional',@Email,1,SYSUTCDATETIME());
            INSERT dbo.Businesses
              (BusinessId,TenantId,Name,Description,Address,Phone,Email,Website,IsActive,CreatedAt,TimeZone)
            VALUES
              (@BusinessId,@TenantId,N'Negocio adicional',N'Prueba',N'Bogotá',N'3000000000',
               @BusinessEmail,N'https://auraly.test',1,SYSUTCDATETIME(),@TimeZone);
            INSERT dbo.AppRoles
              (RoleId,TenantId,Name,NormalizedName,Description,IsActive,IsSystemRole,CreatedAt)
            VALUES
              (@RoleId,@TenantId,N'Operador',N'OPERADOR',N'Acceso de prueba',1,0,SYSUTCDATETIME());
            INSERT dbo.UserRoles(UserRoleId,UserId,RoleId,BusinessId,AssignedAt)
            VALUES(NEWID(),@UserId,@RoleId,@BusinessId,SYSUTCDATETIME());
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@RoleId", roleId);
        command.Parameters.AddWithValue("@UserId", fixture.UserId);
        command.Parameters.AddWithValue("@Email", $"tenant-{tenantId:N}@auraly.test");
        command.Parameters.AddWithValue("@BusinessEmail", $"business-{businessId:N}@auraly.test");
        command.Parameters.AddWithValue("@TimeZone", timeZone);
        await command.ExecuteNonQueryAsync();
    }

    private async Task DeleteAdditionalMembership(
        Guid tenantId,
        Guid businessId,
        Guid roleId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            """
            DELETE dbo.UserRoles WHERE UserId=@UserId AND RoleId=@RoleId;
            DELETE dbo.AppRoles WHERE RoleId=@RoleId;
            DELETE dbo.Businesses WHERE BusinessId=@BusinessId;
            DELETE dbo.Tenants WHERE TenantId=@TenantId;
            """, connection);
        command.Parameters.AddWithValue("@UserId", fixture.UserId);
        command.Parameters.AddWithValue("@RoleId", roleId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        await command.ExecuteNonQueryAsync();
    }

    private async Task SeedCrossTenantWorkSessionScope(
        Guid tenantId,
        Guid businessId,
        Guid warehouseId,
        Guid roleId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            """
            UPDATE dbo.WorkSessions SET Status=N'Closed',ClosedAt=SYSDATETIMEOFFSET() WHERE UserId=@UserId AND Status=N'Open';
            INSERT dbo.Tenants(TenantId,Name,Email,IsActive,CreatedAt)
            VALUES(@TenantId,N'Tenant POS',@Email,1,SYSUTCDATETIME());
            INSERT dbo.Businesses
              (BusinessId,TenantId,Name,Description,Address,Phone,Email,Website,IsActive,CreatedAt)
            VALUES
              (@BusinessId,@TenantId,N'Sede POS',N'Prueba',N'Bogotá',N'3000000000',
               @BusinessEmail,N'https://auraly.test',1,SYSUTCDATETIME());
            INSERT dbo.Warehouses
              (WarehouseId,BusinessId,Code,Name,AllowNegativeStockSales,IsActive,CreatedAt)
            VALUES
              (@WarehouseId,@BusinessId,N'PRINCIPAL',N'Bodega principal',1,1,SYSUTCDATETIME());
            INSERT dbo.AppRoles
              (RoleId,TenantId,Name,NormalizedName,Description,IsActive,IsSystemRole,CreatedAt)
            VALUES
              (@RoleId,@TenantId,N'Cajero',N'CAJERO',N'Acceso POS',1,0,SYSUTCDATETIME());
            INSERT dbo.UserRoles(UserRoleId,UserId,RoleId,BusinessId,AssignedAt)
            VALUES(NEWID(),@UserId,@RoleId,@BusinessId,SYSUTCDATETIME());
            INSERT dbo.RolePermissions(RolePermissionId,RoleId,PermissionId,AssignedAt)
            SELECT NEWID(),@RoleId,PermissionId,SYSUTCDATETIME()
            FROM dbo.Permissions
            WHERE Resource=N'work-sessions.read';
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@WarehouseId", warehouseId);
        command.Parameters.AddWithValue("@RoleId", roleId);
        command.Parameters.AddWithValue("@UserId", fixture.UserId);
        command.Parameters.AddWithValue("@Email", $"tenant-{tenantId:N}@auraly.test");
        command.Parameters.AddWithValue("@BusinessEmail", $"business-{businessId:N}@auraly.test");
        await command.ExecuteNonQueryAsync();
    }

    private async Task DeleteCrossTenantWorkSessionScope(
        Guid tenantId,
        Guid businessId,
        Guid roleId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            """
            DELETE dbo.WorkSessions WHERE UserId=@UserId AND BusinessId=@BusinessId;
            UPDATE dbo.WorkSessions SET Status=N'Open',ClosedAt=NULL WHERE WorkSessionId=@FixtureWorkSessionId;
            DELETE dbo.UserRoles WHERE UserId=@UserId AND RoleId=@RoleId;
            DELETE dbo.AppRoles WHERE RoleId=@RoleId;
            DELETE dbo.Warehouses WHERE BusinessId=@BusinessId;
            DELETE dbo.Businesses WHERE BusinessId=@BusinessId;
            DELETE dbo.Tenants WHERE TenantId=@TenantId;
            """, connection);
        command.Parameters.AddWithValue("@UserId", fixture.UserId);
        command.Parameters.AddWithValue("@RoleId", roleId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@FixtureWorkSessionId", fixture.WorkSessionId);
        await command.ExecuteNonQueryAsync();
    }
    private async Task SeedFiscalConfigurationScope(Guid businessId, Guid roleId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            """
            INSERT dbo.Businesses
              (BusinessId,TenantId,Name,Description,Address,Phone,Email,Website,IsActive,CreatedAt)
            VALUES
              (@BusinessId,@TenantId,N'Sede fiscal',N'Prueba',N'Bogotá',N'3000000000',
               @BusinessEmail,N'https://auraly.test',1,SYSUTCDATETIME());
            INSERT dbo.AppRoles
              (RoleId,TenantId,Name,NormalizedName,Description,IsActive,IsSystemRole,CreatedAt)
            VALUES
              (@RoleId,@TenantId,N'Fiscal',N'FISCAL',N'Configuración fiscal',1,0,SYSUTCDATETIME());
            INSERT dbo.UserRoles(UserRoleId,UserId,RoleId,BusinessId,AssignedAt)
            VALUES(NEWID(),@UserId,@RoleId,@BusinessId,SYSUTCDATETIME());
            INSERT dbo.RolePermissions(RolePermissionId,RoleId,PermissionId,AssignedAt)
            SELECT NEWID(),@RoleId,PermissionId,SYSUTCDATETIME()
            FROM dbo.Permissions
            WHERE Resource IN (N'fiscal.configuration.read',N'fiscal.configuration.manage');
            """, connection);
        command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@RoleId", roleId);
        command.Parameters.AddWithValue("@UserId", fixture.UserId);
        command.Parameters.AddWithValue("@BusinessEmail", $"fiscal-{businessId:N}@auraly.test");
        await command.ExecuteNonQueryAsync();
    }

    private async Task DeleteFiscalConfigurationScope(Guid businessId, Guid roleId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            """
            DELETE dbo.SalesDocuments WHERE BusinessId=@BusinessId;
            DELETE dbo.DocumentSeries WHERE BusinessId=@BusinessId;
            DELETE dbo.Warehouses WHERE BusinessId=@BusinessId;
            DELETE c FROM dbo.FiscalSeriesCursors c
            JOIN dbo.FiscalSeries s ON s.SeriesId=c.SeriesId
            WHERE s.BusinessId=@BusinessId;
            DELETE dbo.FiscalSeries WHERE BusinessId=@BusinessId;
            DELETE dbo.FiscalAuthorizations WHERE BusinessId=@BusinessId;
            DELETE dbo.UserRoles WHERE UserId=@UserId AND RoleId=@RoleId;
            DELETE dbo.AppRoles WHERE RoleId=@RoleId;
            DELETE dbo.Businesses WHERE BusinessId=@BusinessId;
            """, connection);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@RoleId", roleId);
        command.Parameters.AddWithValue("@UserId", fixture.UserId);
        await command.ExecuteNonQueryAsync();
    }
    private sealed record TenantOption(Guid TenantId, string Name);
    private sealed record BusinessOption(Guid BusinessId, Guid TenantId, string Name, string TimeZone,
        Auraly.Platform.Domain.Repositories.BusinessOrderWarehouse? OrderSalesWarehouse);
}
