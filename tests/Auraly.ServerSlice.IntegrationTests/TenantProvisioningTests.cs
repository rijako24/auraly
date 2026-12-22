using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Auraly.Contracts.Authentication;
using Auraly.Contracts.Authorization;
using Auraly.Contracts.Catalog;
using Auraly.Contracts.Orders;
using Auraly.Contracts.Sales;
using Microsoft.Data.SqlClient;
using Auraly.Contracts.Tenants;
using Auraly.Contracts.TenantBilling;
using Auraly.Platform.Application.Identity.Services;
using Microsoft.Extensions.DependencyInjection;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.BuildingBlocks.Infrastructure.Identifiers;
using Auraly.BuildingBlocks.Infrastructure.Persistence;
using Auraly.Contracts.Fiscal;
using Auraly.Fiscal.Core;
using Auraly.Infrastructure.Persistence;
using Auraly.Platform.Application.Identity.DTOs;
using Auraly.Platform.Domain.Entities;
using Auraly.Platform.Domain.Enums;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed class TenantProvisioningTests(ServerSliceFixture fixture)
{
    private static readonly Guid AuralyTenantId =
        Guid.Parse("A0A10000-0000-0000-0000-000000000000");
    private const string Password = "Auraly-New-Tenant-2026!";

    [Fact]
    public async Task Platform_subscription_pages_are_stable_and_preserve_missing_subscription_rows()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var tenants = Enumerable.Range(0, 3).Select(index => new {
            TenantId = Guid.NewGuid(), TenantKey = $"@page-{suffix}-{index}",
            Name = $"Empresa paginada {suffix}", Email = $"page-{suffix}-{index}@auraly.test"
        }).ToArray();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        try
        {
            await using (var seed = new SqlCommand("""
                INSERT dbo.Tenants(TenantId,TenantKey,Name,Email)
                SELECT TenantId,TenantKey,Name,Email FROM OPENJSON(@Tenants)
                WITH(TenantId uniqueidentifier,TenantKey nvarchar(100),Name nvarchar(200),Email nvarchar(254));
                """, connection))
            {
                seed.Parameters.AddWithValue("@Tenants", JsonSerializer.Serialize(tenants));
                await seed.ExecuteNonQueryAsync();
            }
            using var scope = fixture.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<ITenantCommercialSubscriptionStore>();
            var seen = new HashSet<Guid>();
            for (var page = 1; page <= 2; page++)
            {
                using var activity = new Activity("platform-subscription-page").Start();
                using var counter = new InventoryBalanceProcessingTests.CommandCounter(connection.Database, activity.TraceId);
                var result = await store.ListPlatformAsync(page, 2, suffix, "Missing", default);
                Assert.Equal(1, counter.Count);
                Assert.Equal(3, result.TotalCount);
                Assert.Equal(page == 1 ? 2 : 1, result.Items.Count);
                foreach (var item in result.Items)
                {
                    Assert.True(seen.Add(item.TenantId));
                    Assert.Null(item.SubscriptionId);
                    Assert.Equal(0, item.DianDocumentsUsed);
                }
            }
            Assert.True(tenants.Select(tenant => tenant.TenantId).ToHashSet().SetEquals(seen));
        }
        finally
        {
            await using var cleanup = new SqlCommand("""
                DELETE tenant FROM dbo.Tenants tenant JOIN OPENJSON(@Ids) requested
                  ON tenant.TenantId=CONVERT(uniqueidentifier,requested.value);
                """, connection);
            cleanup.Parameters.AddWithValue("@Ids", JsonSerializer.Serialize(tenants.Select(tenant => tenant.TenantId)));
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Platform_subscription_list_includes_tenants_pending_commercial_assignment()
    {
        var tenantId = Guid.NewGuid();
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var email = $"legacy-{suffix}@auraly.test";
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new SqlCommand("""
                INSERT dbo.Tenants
                  (TenantId,TenantKey,Name,Email,IsActive,MaximumUsers,MaximumEnrolledDevices,CreatedAt)
                VALUES(@TenantId,@TenantKey,@Name,@Email,1,5,1,SYSUTCDATETIME());
                """, connection);
            command.Parameters.AddWithValue("@TenantId", tenantId);
            command.Parameters.AddWithValue("@TenantKey", $"@legacy-{suffix}");
            command.Parameters.AddWithValue("@Name", $"Empresa histórica {suffix}");
            command.Parameters.AddWithValue("@Email", email);
            await command.ExecuteNonQueryAsync();
        }

        using var admin = fixture.CreateAdminClient("tenants.read");
        var page = await admin.GetFromJsonAsync<PlatformTenantSubscriptionPageDto>(
            $"/api/v1/tenants/subscriptions?search={Uri.EscapeDataString(email)}");

        Assert.NotNull(page);
        var item = Assert.Single(page.Items);
        Assert.Equal(tenantId, item.TenantId);
        Assert.Null(item.SubscriptionId);
        Assert.Null(item.PlanCode);
        Assert.Null(item.Status);
    }

    [Theory]
    [InlineData(false, "Transfer", "42")]
    [InlineData(true, "Transfer", "42")]
    [InlineData(false, "Cash", "10")]
    [InlineData(false, "DebitCard", "49")]
    [InlineData(false, "CreditCard", "48")]
    public async Task Paid_renewal_creates_one_shared_service_invoice_and_no_operational_work(
        bool newerPeriodAlreadyPaid, string paymentMethod, string expectedFiscalMeans)
    {
        await UseCanonicalAuralyBillingBusinessAsync();
        var geography = await ReadGeographyAsync();
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var nit = $"89{Random.Shared.Next(10000000, 99999999)}";
        var request = new ProvisionTenantRequest(
            Guid.NewGuid(), $"Suscriptor {suffix} SAS", $"Suscriptor {suffix}",
            "Organization", "NIT",
            nit, TenantProvisioningRequestValidator.CalculateNitVerificationDigit(nit).ToString(),
            geography.CountryId, geography.DivisionId, geography.CityId,
            "Calle 10", "3001234567", $"billing-{suffix}@auraly.test", "R-99-PN",
            "Sede principal", "Calle 10", "3001234567", $"site-{suffix}@auraly.test",
            "America/Bogota", "LatestReceiptCost", $"owner-{suffix}@auraly.test", 1, 1);
        using var admin = fixture.CreateAdminClient(
            "tenants.create", "tenants.update", "tenants.provisioning.payment.waive");
        using var response = await admin.PostAsJsonAsync("/api/v1/tenants", Waived(request));
        var responseBody = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode,
            $"Expected tenant provisioning success, got {response.StatusCode}: {responseBody}");
        var tenant = (await response.Content.ReadFromJsonAsync<ProvisionTenantResult>())!;

        TenantRenewalOrderDto order;
        using (var scope = fixture.CreateScope())
        {
            order = await scope.ServiceProvider.GetRequiredService<TenantRenewalOrderService>()
                .ReviseAsync(tenant.TenantId, fixture.UserId,
                    new("starter", "Monthly", 0, 0, 0, 3), default);
        }
        var paymentId = Guid.NewGuid();
        var reference = $"TS-{order.RenewalOrderId:N}";
        var cents = checked((long)(order.Quote.PayableAmountCop * 100m));
        Guid billingBusinessId;
        using (var scope = fixture.CreateScope())
        {
            var checkout = scope.ServiceProvider.GetRequiredService<ITenantSubscriptionCheckoutStore>();
            billingBusinessId = await checkout.GetBillingBusinessIdAsync(default);
            await checkout.CreatePaymentAsync(tenant.TenantId, paymentId,
                order.RenewalOrderId, reference, cents,
                DateTimeOffset.UtcNow.AddHours(1), 1, default);
        }
        var fiscal = await ConfigurePlatformBillingFiscalAsync(billingBusinessId);
        if (paymentMethod != "Transfer")
        {
            // Preserve the checkout contract and freeze the approved method
            // before confirmation, as the manual-payment adapter does.
            await using var capture = new SqlConnection(fixture.ConnectionString);
            await capture.OpenAsync();
            await using var method = new SqlCommand("""
                UPDATE dbo.PaymentTransactions SET CheckoutSnapshotJson=JSON_MODIFY(
                    COALESCE(CheckoutSnapshotJson,N'{}'),'$.paymentMethodCode',@Method)
                WHERE PaymentTransactionId=@PaymentId AND Status=@Created;
                """, capture);
            method.Parameters.AddWithValue("@Method", paymentMethod);
            method.Parameters.AddWithValue("@PaymentId", paymentId);
            method.Parameters.AddWithValue("@Created", (int)PaymentTransactionStatus.Created);
            Assert.Equal(1, await method.ExecuteNonQueryAsync());
        }
        await ConfirmPaymentAsync(paymentId, $"wompi-renewal-{paymentId:N}");
        var payment = new PaymentTransaction
        {
            PaymentTransactionId = paymentId,
            BusinessId = billingBusinessId,
            PaymentReferenceId = reference,
            ProviderTransactionId = $"wompi-renewal-{paymentId:N}",
            AmountInCents = cents,
            Currency = "COP",
            Status = PaymentTransactionStatus.Confirmed,
            CheckoutKind = CheckoutKind.TenantSubscription,
            SubjectType = "TenantSubscription",
            SubjectId = order.RenewalOrderId
        };
        var technicalKeys = new FixedFiscalTechnicalKeyProvider(fiscal);
        var settlement = new SqlTenantSubscriptionSettlementService(
            new SqlServerConnectionFactory(new AuralySqlConnectionSource(fixture.ConnectionString)),
            new Uuid7AuralyIdGenerator(TimeProvider.System), TimeProvider.System,
            technicalKeys);

        if (newerPeriodAlreadyPaid)
        {
            await using var arrange = new SqlConnection(fixture.ConnectionString);
            await arrange.OpenAsync();
            await using var update = new SqlCommand("""
                UPDATE billing.TenantSubscriptions SET CurrentPeriodStart=DATEADD(month,1,@End),
                  CurrentPeriodEnd=DATEADD(month,2,@End),DianDocumentMonthlyLimit=7777,BillingAnchorDay=25
                WHERE TenantId=@Tenant;
                UPDATE dbo.Tenants SET IsActive=0 WHERE TenantId=@Tenant;
                """,arrange);
            update.Parameters.AddWithValue("@End",order.TargetPeriodEnd);
            update.Parameters.AddWithValue("@Tenant",tenant.TenantId);
            await update.ExecuteNonQueryAsync();
        }

        var first = await settlement.SettleAsync(payment, default);
        TenantSubscriptionSettlementResult replay;
        int replayQueries;
        using (var counter = new InventoryBalanceProcessingTests.CommandCounter(
            new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog))
        {
            replay = await settlement.SettleAsync(payment, default);
            replayQueries = counter.Count;
        }

        Assert.Equal(first.DocumentId, replay.DocumentId);
        Assert.True(replay.IsReplay);
        Assert.Equal(1, technicalKeys.ResolutionCount);
        Assert.Equal(1, replayQueries);
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT
              (SELECT COUNT(*) FROM dbo.SalesDocuments WHERE DocumentId=@DocumentId AND DocumentType=N'ServiceInvoice' AND WarehouseId IS NULL AND DeviceId IS NULL),
              (SELECT COUNT(*) FROM sales.SalesDocumentServiceLines WHERE DocumentId=@DocumentId),
              (SELECT COUNT(*) FROM dbo.SalesDocumentLines WHERE DocumentId=@DocumentId),
              (SELECT COUNT(*) FROM dbo.DocumentProcessingJobs WHERE DocumentId=@DocumentId),
              (SELECT COUNT(*) FROM dbo.InventoryMovements WHERE DocumentId=@DocumentId),
              (SELECT COUNT(*) FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@DocumentId),
              (SELECT COUNT(*) FROM reporting.SalesReportingJobs WHERE SourceDocumentId=@DocumentId),
              (SELECT COUNT(*) FROM dbo.FiscalDocumentProcesses WHERE DocumentId=@DocumentId),
              (SELECT DianDocumentMonthlyLimit FROM billing.TenantSubscriptions WHERE TenantId=@TenantId),
              (SELECT CurrentPeriodEnd FROM billing.TenantSubscriptions WHERE TenantId=@TenantId),
              (SELECT IsActive FROM dbo.Tenants WHERE TenantId=@TenantId),
              (SELECT BillingAnchorDay FROM billing.TenantSubscriptions WHERE TenantId=@TenantId);
            """, connection);
        command.Parameters.AddWithValue("@DocumentId", first.DocumentId);
        command.Parameters.AddWithValue("@TenantId", tenant.TenantId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1, reader.GetInt32(0));
        Assert.Equal(2, reader.GetInt32(1));
        Assert.Equal(0, reader.GetInt32(2));
        Assert.Equal(0, reader.GetInt32(3));
        Assert.Equal(0, reader.GetInt32(4));
        Assert.Equal(1, reader.GetInt32(5));
        Assert.Equal(1, reader.GetInt32(6));
        Assert.Equal(1, reader.GetInt32(7));
        Assert.Equal(newerPeriodAlreadyPaid ? 7_777 : 3_100, reader.GetInt32(8));
        Assert.Equal(newerPeriodAlreadyPaid ? order.TargetPeriodEnd.AddMonths(2) : order.TargetPeriodEnd,
            reader.GetFieldValue<DateTimeOffset>(9));
        Assert.Equal(!newerPeriodAlreadyPaid,reader.GetBoolean(10));
        if (newerPeriodAlreadyPaid) Assert.Equal(25,reader.GetByte(11));
        await reader.DisposeAsync();
        await using (var snapshotQuery = new SqlCommand("""
            SELECT SnapshotJson FROM sales.SalesDocumentServiceFiscalSnapshots WHERE DocumentId=@DocumentId;
            """, connection))
        {
            snapshotQuery.Parameters.AddWithValue("@DocumentId", first.DocumentId);
            var snapshot = ServiceInvoiceSnapshotSerializer.Deserialize((string)(await snapshotQuery.ExecuteScalarAsync())!);
            Assert.Equal(paymentMethod, snapshot.Payment.MethodCode);
            Assert.Equal(expectedFiscalMeans, snapshot.UblSnapshot.PaymentMeansCode);
        }
        try
        {
            // A completed result is still scoped to the exact frozen payment.
            foreach (var changedReference in new[] { reference.ToLowerInvariant(), reference + " " })
            {
                payment.PaymentReferenceId = changedReference;
                var rejected = await Assert.ThrowsAsync<SqlException>(() => settlement.SettleAsync(payment, default));
                Assert.Equal(51090, rejected.Number);
            }
            payment.PaymentReferenceId = reference;
            payment.AmountInCents = cents + 1;
            var changedAmount = await Assert.ThrowsAsync<SqlException>(() => settlement.SettleAsync(payment, default));
            Assert.Equal(51090, changedAmount.Number);
            payment.AmountInCents = cents;
            payment.PaymentReferenceId = new string('x', 201);
            await Assert.ThrowsAsync<InvalidOperationException>(() => settlement.SettleAsync(payment, default));
        }
        finally
        {
            payment.PaymentReferenceId = reference;
            payment.AmountInCents = cents;
        }
        Assert.Equal(1, technicalKeys.ResolutionCount);
        if (!newerPeriodAlreadyPaid)
        {
            // The initial waived annual term is already paid/authorized. Paying
            // next year's renewal must preserve months not yet consumed in it.
            var unusedPaidMonth = order.TargetPeriodStart.AddMonths(-10);
            await using var quota = new SqlCommand("""
                SELECT HasQuota FROM billing.TenantDianQuotaSnapshot(@TenantId,@At);
                BEGIN TRANSACTION;
                DECLARE @BusinessId uniqueidentifier,@Reserved bit,@Reason nvarchar(32);
                SELECT @BusinessId=BusinessId FROM dbo.Businesses WHERE TenantId=@TenantId;
                IF @@ROWCOUNT<>1 THROW 51099,N'The fixture requires one subscriber business.',1;
                EXEC dbo.TenantDianDocumentQuotaReserve @BusinessId=@BusinessId,
                    @DocumentId=@DocumentId,@DocumentKind=N'Invoice',@Now=@At,
                    @Reserved=@Reserved OUTPUT,@FailureReason=@Reason OUTPUT;
                SELECT @Reserved,@Reason;
                COMMIT TRANSACTION;
                SELECT COUNT(*),SUM(DianDocumentsUsed) FROM billing.TenantSubscriptionUsagePeriods
                WHERE TenantSubscriptionId=(SELECT TenantSubscriptionId FROM billing.TenantSubscriptions
                    WHERE TenantId=@TenantId);
                """, connection);
            quota.Parameters.AddWithValue("@TenantId", tenant.TenantId);
            quota.Parameters.AddWithValue("@At", unusedPaidMonth);
            quota.Parameters.AddWithValue("@DocumentId", Guid.NewGuid());
            await using var quotaReader = await quota.ExecuteReaderAsync();
            Assert.True(await quotaReader.ReadAsync());
            var hadQuota = quotaReader.GetBoolean(0);
            Assert.True(await quotaReader.NextResultAsync());
            Assert.True(await quotaReader.ReadAsync());
            var reserved = quotaReader.GetBoolean(0);
            var reason = quotaReader.IsDBNull(1) ? null : quotaReader.GetString(1);
            Assert.True(await quotaReader.NextResultAsync());
            Assert.True(await quotaReader.ReadAsync());
            var periods = quotaReader.GetInt32(0);
            var documentsUsed = quotaReader.GetInt32(1);
            await quotaReader.DisposeAsync();
            Assert.True(hadQuota, "An early renewal lost an unused month of the paid annual term.");
            Assert.True(reserved);
            Assert.Null(reason);
            Assert.Equal(13, periods); // Twelve paid old months and the new paid term's first month.
            Assert.Equal(1, documentsUsed);
        }
    }

    [Fact]
    public async Task Publishing_dev_and_prod_preserves_edited_roles_and_revoked_user_assignments()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        Assert.StartsWith("AuralyServerSlice_", connection.Database);
        var tenantId = Guid.NewGuid();
        await using var createSnapshot = new SqlCommand(
            "SELECT TOP (0) * INTO #OriginalTechnicalAssignment FROM dbo.UserRoles;", connection);
        await createSnapshot.ExecuteNonQueryAsync();

        await using var prepare = new SqlCommand("""
            DECLARE @TenantKey nvarchar(50)=CONCAT(N'@acl-',CONVERT(nvarchar(36),@TenantId));
            DECLARE @UserId uniqueidentifier=NEWID(), @CashierRoleId uniqueidentifier=NEWID(),
                    @SellerRoleId uniqueidentifier=NEWID();
            INSERT dbo.Tenants(TenantId,TenantKey,Name,Email,IsActive,CreatedAt)
            VALUES(@TenantId,@TenantKey,N'Preservación de acceso',N'access-replay@auraly.test',1,SYSUTCDATETIME());
            INSERT dbo.AppUsers(UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,
                               FirstName,LastName,IsActive,CreatedAt)
            VALUES(@UserId,@TenantId,N'usuario',N'USUARIO',N'access-user@auraly.test',N'ACCESS-USER@AURALY.TEST',
                   N'Usuario',N'Prueba',1,SYSUTCDATETIME());
            INSERT dbo.AppRoles(RoleId,TenantId,Name,NormalizedName,Description,IsActive,IsSystemRole,CreatedAt)
            VALUES(@CashierRoleId,@TenantId,N'Caja personalizada',N'CASHIER',N'Configurado en Usuarios',0,0,SYSUTCDATETIME()),
                  (@SellerRoleId,@TenantId,N'Vendedor personalizado',N'SELLER',N'Permisos propios',1,0,SYSUTCDATETIME());

            IF NOT EXISTS (SELECT 1 FROM dbo.Permissions WHERE Resource=N'sales.void')
                INSERT dbo.Permissions(PermissionId,Module,Action,Resource)
                VALUES(NEWID(),N'Sales',N'Void',N'sales.void');

            INSERT dbo.RolePermissions(RolePermissionId,RoleId,PermissionId)
            SELECT NEWID(),@SellerRoleId,PermissionId FROM dbo.Permissions
            WHERE Resource IN (N'orders.read',N'sales.void',N'work-sessions.read');
            INSERT dbo.UserRoles(UserRoleId,UserId,RoleId)
            VALUES(NEWID(),@UserId,@SellerRoleId);

            INSERT #OriginalTechnicalAssignment
            SELECT assignment.*
            FROM dbo.UserRoles assignment
            JOIN dbo.AppUsers userValue ON userValue.UserId=assignment.UserId
            JOIN dbo.Tenants tenant ON tenant.TenantId=userValue.TenantId
            WHERE tenant.TenantKey=N'@auraly' AND userValue.NormalizedEmail=N'ADMIN@AURALY.AI';
            DELETE assignment FROM dbo.UserRoles assignment
            JOIN #OriginalTechnicalAssignment original ON original.UserRoleId=assignment.UserRoleId;
            SELECT COUNT(*) FROM #OriginalTechnicalAssignment;
            """, connection);
        prepare.Parameters.AddWithValue("@TenantId", tenantId);
        Assert.Equal(1, Convert.ToInt32(await prepare.ExecuteScalarAsync()));

        try
        {
            var original = await SnapshotAsync();
            foreach (var environment in new[] { "dev", "prod" })
            {
                await fixture.ReapplySchemaAsync(environment);
                Assert.Equal(original, await SnapshotAsync());
            }
        }
        finally
        {
            await using var restore = new SqlCommand("""
                INSERT dbo.UserRoles(UserRoleId,UserId,RoleId,BusinessId,AssignedAt,AssignedByUserId)
                SELECT original.UserRoleId,original.UserId,original.RoleId,original.BusinessId,
                       original.AssignedAt,original.AssignedByUserId
                FROM #OriginalTechnicalAssignment original
                WHERE NOT EXISTS (SELECT 1 FROM dbo.UserRoles existing
                                  WHERE existing.UserId=original.UserId AND existing.RoleId=original.RoleId
                                    AND existing.BusinessId IS NULL);
                """, connection);
            await restore.ExecuteNonQueryAsync();
        }

        async Task<string> SnapshotAsync()
        {
            await using var command = new SqlCommand("""
                SELECT
                  (SELECT role.* FROM dbo.AppRoles role
                   JOIN dbo.Tenants tenant ON tenant.TenantId=role.TenantId
                   WHERE tenant.TenantId=@TenantId OR tenant.TenantKey=N'@auraly'
                   ORDER BY role.RoleId FOR JSON PATH, INCLUDE_NULL_VALUES) AS Roles,
                  (SELECT assignment.* FROM dbo.RolePermissions assignment
                   JOIN dbo.AppRoles role ON role.RoleId=assignment.RoleId
                   JOIN dbo.Tenants tenant ON tenant.TenantId=role.TenantId
                   WHERE tenant.TenantId=@TenantId OR tenant.TenantKey=N'@auraly'
                   ORDER BY assignment.RolePermissionId FOR JSON PATH, INCLUDE_NULL_VALUES) AS Permissions,
                  (SELECT assignment.* FROM dbo.UserRoles assignment
                   JOIN dbo.AppUsers userValue ON userValue.UserId=assignment.UserId
                   JOIN dbo.Tenants tenant ON tenant.TenantId=userValue.TenantId
                   WHERE tenant.TenantId=@TenantId OR tenant.TenantKey=N'@auraly'
                   ORDER BY assignment.UserRoleId FOR JSON PATH, INCLUDE_NULL_VALUES) AS Assignments
                FOR JSON PATH, WITHOUT_ARRAY_WRAPPER;
                """, connection);
            command.Parameters.AddWithValue("@TenantId", tenantId);
            var result = new System.Text.StringBuilder();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) result.Append(reader.GetString(0));
            return result.ToString();
        }
    }

    [Fact]
    public async Task Occupied_order_release_comes_only_from_administrative_roles_in_the_selected_site()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var prepare = new SqlCommand("""
            DECLARE @Tenant uniqueidentifier=NEWID(), @OtherTenant uniqueidentifier=NEWID(),
                    @Site uniqueidentifier=NEWID(), @OtherSite uniqueidentifier=NEWID(),
                    @ForeignSite uniqueidentifier=NEWID(), @Admin uniqueidentifier=NEWID(),
                    @Administrative uniqueidentifier=NEWID(), @Cashier uniqueidentifier=NEWID(),
                    @Supervisor uniqueidentifier=NEWID(), @Custom uniqueidentifier=NEWID(),
                    @AdminUser uniqueidentifier=NEWID(), @StaffUser uniqueidentifier=NEWID(),
                    @CashierUser uniqueidentifier=NEWID(), @SupervisorUser uniqueidentifier=NEWID(),
                    @CustomUser uniqueidentifier=NEWID();

            INSERT dbo.Tenants(TenantId,Name,Email) VALUES
                (@Tenant,N'Prueba permisos de Pedidos',CONCAT(@Tenant,N'@auraly.test')),
                (@OtherTenant,N'Prueba aislamiento Pedidos',CONCAT(@OtherTenant,N'@auraly.test'));
            INSERT dbo.Businesses(BusinessId,TenantId,Name,Description,Address,Phone,Email,Website) VALUES
                (@Site,@Tenant,N'Sede autorizada',N'',N'',N'',N'',N''),
                (@OtherSite,@Tenant,N'Sede sin rol administrativo',N'',N'',N'',N'',N''),
                (@ForeignSite,@OtherTenant,N'Otra empresa',N'',N'',N'',N'',N'');
            INSERT dbo.AppRoles(RoleId,TenantId,Name,NormalizedName,IsSystemRole) VALUES
                (@Admin,@Tenant,N'Administrador',N'ADMINISTRATOR',1),
                (@Administrative,@Tenant,N'Administración personalizada',N'ADMINISTRATIVE',0),
                (@Cashier,@Tenant,N'Cajero',N'CASHIER',0),
                (@Supervisor,@Tenant,N'Supervisor',N'SUPERVISOR',0),
                (@Custom,@Tenant,N'Administrativo',N'ADMINISTRATIVO',0);
            INSERT dbo.AppUsers(UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,FirstName,LastName)
            SELECT value.Id,@Tenant,value.Label,UPPER(value.Label),CONCAT(value.Id,N'@auraly.test'),
                CONCAT(value.Id,N'@AURALY.TEST'),N'Usuario',N'Prueba'
            FROM (VALUES (@AdminUser,N'admin'),(@StaffUser,N'staff'),(@CashierUser,N'cashier'),
                         (@SupervisorUser,N'supervisor'),(@CustomUser,N'custom')) value(Id,Label);
            INSERT dbo.RolePermissions(RoleId,PermissionId)
            SELECT roleValue.RoleId,permission.PermissionId
            FROM (VALUES (@Admin),(@Administrative),(@Cashier),(@Supervisor),(@Custom)) roleValue(RoleId)
            CROSS JOIN dbo.Permissions permission
            WHERE permission.Resource=@Read;
            INSERT dbo.RolePermissions(RoleId,PermissionId)
            SELECT @Custom,PermissionId FROM dbo.Permissions WHERE Resource=@Release;
            INSERT dbo.UserRoles(UserId,RoleId,BusinessId) VALUES
                (@AdminUser,@Admin,NULL),(@StaffUser,@Administrative,@Site),
                (@StaffUser,@Cashier,@OtherSite),(@CashierUser,@Cashier,@Site),
                (@SupervisorUser,@Supervisor,@Site),(@CustomUser,@Custom,@Site);
            SELECT @Tenant,@OtherTenant,@Site,@OtherSite,@ForeignSite,
                   @AdminUser,@StaffUser,@CashierUser,@SupervisorUser,@CustomUser,@Administrative;
            """, connection, transaction);
        prepare.Parameters.AddWithValue("@Read", OrderPermissionCodes.Read);
        prepare.Parameters.AddWithValue("@Release", OrderPermissionCodes.ReleaseRecovery);
        Guid[] scope = new Guid[11];
        await using (var reader = await prepare.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());
            for (var index = 0; index < scope.Length; index++) scope[index] = reader.GetGuid(index);
        }

        Assert.True(await CanRelease(scope[5], scope[0], scope[2]));
        Assert.True(await CanRelease(scope[5], scope[0], scope[3]));
        Assert.True(await CanRelease(scope[6], scope[0], scope[2]));
        Assert.False(await CanRelease(scope[6], scope[0], scope[3]));
        Assert.False(await CanRelease(scope[6], scope[0], null));
        Assert.False(await CanRelease(scope[5], scope[1], scope[4]));
        foreach (var userId in scope[7..10])
            Assert.False(await CanRelease(userId, scope[0], scope[2]));

        await using var removeRead = new SqlCommand("""
            DELETE grantValue FROM dbo.RolePermissions grantValue
            JOIN dbo.Permissions permission ON permission.PermissionId=grantValue.PermissionId
            WHERE grantValue.RoleId=@RoleId AND permission.Resource=@Read;
            """, connection, transaction);
        removeRead.Parameters.AddWithValue("@RoleId", scope[10]);
        removeRead.Parameters.AddWithValue("@Read", OrderPermissionCodes.Read);
        Assert.Equal(1, await removeRead.ExecuteNonQueryAsync());
        Assert.False(await CanRelease(scope[6], scope[0], scope[2]));

        async Task<bool> CanRelease(Guid userId, Guid tenantId, Guid? businessId)
        {
            await using var query = new SqlCommand("dbo.ExecutionAccessResolve", connection, transaction)
            {
                CommandType = System.Data.CommandType.StoredProcedure
            };
            query.Parameters.AddWithValue("@UserId", userId);
            query.Parameters.AddWithValue("@TenantId", tenantId);
            query.Parameters.Add("@BusinessId", System.Data.SqlDbType.UniqueIdentifier).Value =
                (object?)businessId ?? DBNull.Value;
            await using var reader = await query.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                if (reader.GetString(0) == "Permission" && reader.GetString(1) == OrderPermissionCodes.ReleaseRecovery)
                    return true;
            return false;
        }
    }

    [Fact]
    public async Task Platform_tenant_navigation_does_not_grant_permissions_removed_from_the_role()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var change = new SqlCommand("""
            DECLARE @UserId uniqueidentifier;
            SELECT @UserId=userValue.UserId FROM dbo.AppUsers userValue
            JOIN dbo.Tenants tenant ON tenant.TenantId=userValue.TenantId
            WHERE tenant.TenantKey=N'@auraly' AND userValue.NormalizedEmail=N'ADMIN@AURALY.AI';
            DELETE grantValue FROM dbo.RolePermissions grantValue
            JOIN dbo.UserRoles assignment ON assignment.RoleId=grantValue.RoleId AND assignment.UserId=@UserId
            JOIN dbo.Permissions permission ON permission.PermissionId=grantValue.PermissionId
            WHERE permission.Resource=N'businesses.update';
            IF @@ROWCOUNT<>1 THROW 51123,'Expected the initial platform grant.',1;

            DECLARE @ActualAccess TABLE(Kind nvarchar(50), Code nvarchar(200));
            INSERT @ActualAccess EXEC dbo.ExecutionAccessResolve
                @UserId=@UserId,@TenantId=@TenantId,@BusinessId=@BusinessId;
            SELECT Kind,Code FROM @ActualAccess;

            EXEC dbo.ExecutionBusinessesPermissionCheck
                @UserId=@UserId,@TenantId=@TenantId,@BusinessIdsJson=@Businesses,
                @Permission=N'businesses.update';
            """, connection, transaction);
        change.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        change.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        change.Parameters.AddWithValue("@Businesses", JsonSerializer.Serialize(new[] { fixture.BusinessId }));
        await using (var reader = await change.ExecuteReaderAsync())
        {
            var permissions = new List<string>();
            while (await reader.ReadAsync())
                if (reader.GetString(0) == "Permission") permissions.Add(reader.GetString(1));
            Assert.Contains("tenants.read", permissions);
            Assert.DoesNotContain("businesses.update", permissions);
            Assert.True(await reader.NextResultAsync());
            Assert.True(await reader.ReadAsync());
            Assert.Equal(0, reader.GetInt32(0));
        }
        await transaction.RollbackAsync();
    }

    [Fact]
    public async Task Provision_and_accept_invitation_creates_a_complete_usable_tenant()
    {
        var geography = await ReadGeographyAsync();
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var email = $"admin-{suffix}@auraly.test";
        var nit = $"90{Random.Shared.Next(10000000, 99999999)}";
        var request = new ProvisionTenantRequest(
            Guid.NewGuid(), $"Empresa {suffix} SAS", $"Empresa {suffix}",
            "Organization", "NIT",
            nit, TenantProvisioningRequestValidator.CalculateNitVerificationDigit(nit).ToString(),
            geography.CountryId, geography.DivisionId, geography.CityId,
            "Calle 1 # 2-3", "3001234567", $"empresa-{suffix}@auraly.test", "R-99-PN",
            "Sede principal", "Calle 1 # 2-3", "3001234567", $"sede-{suffix}@auraly.test",
            "America/Bogota", "LatestReceiptCost", email, 10, 3);

        var platformUserId = await CreatePlatformAdministratorAsync();
        using var admin = fixture.CreateTenantUserClient(
            AuralyTenantId, platformUserId,
            "tenants.create", "tenants.update", "tenants.read", "users.create",
            "tenants.provisioning.payment.waive");
        using var created = await admin.PostAsJsonAsync("/api/v1/tenants", Waived(request));
        var creationBody = await created.Content.ReadAsStringAsync();
        Assert.True(created.StatusCode == HttpStatusCode.Created, $"Expected Created but received {created.StatusCode}: {creationBody}");
        var result = await created.Content.ReadFromJsonAsync<ProvisionTenantResult>();
        Assert.NotNull(result);

        Assert.Null(result!.AdministratorUserId);
        var state = await ReadProvisionedStateAsync(result.TenantId, null);
        Assert.Equal(1, state.Businesses);
        Assert.Equal(2, state.Warehouses);
        Assert.True(state.InventoryReasons >= 12);
        Assert.Equal(4, state.ProductUnits);
        Assert.Equal(1, state.DefaultCustomers);
        Assert.Equal(64, state.AccountingAccounts);
        Assert.Equal(64, state.AccountingMappings);
        Assert.Equal(1, await CountGeneralCashAccountsAsync(result.TenantId));
        Assert.Equal(0, state.UnmappedPosPaymentMethods);
        Assert.Equal(1, state.OpenAccountingPeriods);
        Assert.Equal(1, state.SiteCostCenters);
        Assert.Equal(1, state.AccountingVoucherCursors);
        Assert.Equal("Configuring", await ReadAccountingStatusAsync(result.TenantId));
        Assert.Equal(6, state.Roles);
        await using(var roleConnection=new SqlConnection(fixture.ConnectionString))
        {
            await roleConnection.OpenAsync();
            await using var forbiddenRoles=new SqlCommand("""
                SELECT COUNT(*) FROM dbo.RolePermissions assigned JOIN dbo.AppRoles role ON role.RoleId=assigned.RoleId
                JOIN dbo.Permissions permission ON permission.PermissionId=assigned.PermissionId
                WHERE role.TenantId=@Tenant AND role.NormalizedName IN(N'ADMINISTRATOR',N'ADMINISTRATIVE')
                  AND permission.Resource LIKE N'platform.%';
                """,roleConnection);forbiddenRoles.Parameters.AddWithValue("@Tenant",result.TenantId);
            Assert.Equal(0,Convert.ToInt32(await forbiddenRoles.ExecuteScalarAsync()));
        }

        foreach(var role in new[]{"ADMINISTRATOR","ADMINISTRATIVE"})
            Assert.True(await RoleHasPermissionAsync(result.TenantId,role,CommercePermissionCodes.SalesCorrectPaymentMethods));
        foreach(var role in new[]{"CASHIER","SUPERVISOR","ACCOUNTANT","SELLER"})
            Assert.False(await RoleHasPermissionAsync(result.TenantId,role,CommercePermissionCodes.SalesCorrectPaymentMethods));
        foreach (var role in new[] { "ADMINISTRATOR", "ADMINISTRATIVE", "WAITER" })
            foreach (var permission in new[] {
                "restaurant.attend", "restaurant.commands.read", "restaurant.commands.manage" })
                Assert.False(await RoleHasPermissionAsync(result.TenantId, role, permission));
        Assert.Equal(3, state.OnlineSalesDocumentSeries);
        Assert.Equal(14, await CountDefaultDocumentSeriesAsync(
            result.TenantId, result.BusinessId));
        Assert.False(await RoleHasPermissionAsync(
            result.TenantId, "SUPERVISOR", "pos.approvals.receive_notifications"));
        Assert.False(await RoleHasPermissionAsync(
            result.TenantId, "SUPERVISOR", CommercePermissionCodes.PosApprovalsAuthorize));
        Assert.True(await RoleHasPermissionAsync(
            result.TenantId, "ADMINISTRATOR", CommercePermissionCodes.PosApprovalsAuthorize));
        Assert.False(await RoleHasPermissionAsync(
            result.TenantId, "CASHIER", "pos.approvals.receive_notifications"));
        Assert.False(await RoleHasPermissionAsync(
            result.TenantId, "CASHIER", "pos.synchronization.events.read"));
        Assert.True(await RoleHasPermissionAsync(
            result.TenantId, "CASHIER", "pos.inventory.availability.read"));
        Assert.False(await RoleHasPermissionAsync(
            result.TenantId, "CASHIER", "sales.lines.change-description"));
        Assert.False(await RoleHasPermissionAsync(
            result.TenantId, "SUPERVISOR", CommercePermissionCodes.SalesChangePrice));
        Assert.False(await RoleHasPermissionAsync(
            result.TenantId, "SUPERVISOR", CommercePermissionCodes.SalesReadCostAndMargin));
        Assert.True(await RoleHasPermissionAsync(
            result.TenantId, "ADMINISTRATOR", CommercePermissionCodes.SalesChangeDescription));
        Assert.True(await RoleHasPermissionAsync(
            result.TenantId, "ADMINISTRATOR", CommercePermissionCodes.SalesChangePrice));
        Assert.True(await RoleHasPermissionAsync(
            result.TenantId, "ADMINISTRATOR", CommercePermissionCodes.SalesReadCostAndMargin));
        Assert.True(await RoleHasPermissionAsync(
            result.TenantId, "ADMINISTRATOR", CommercePermissionCodes.SalesProratedDiscount));
        Assert.True(await RoleHasPermissionAsync(
            result.TenantId, "CASHIER", OrderPermissionCodes.Review));
        Assert.True(await RoleHasPermissionAsync(
            result.TenantId, "CASHIER", OrderPermissionCodes.Create));
        Assert.True(await RoleHasPermissionAsync(
            result.TenantId, "CASHIER", OrderPermissionCodes.Update));
        Assert.True(await RoleHasPermissionAsync(
            result.TenantId, "CASHIER", OrderPermissionCodes.Invoice));
        Assert.True(await RoleHasPermissionAsync(
            result.TenantId, "CASHIER", CommercePermissionCodes.SalesCreate));
        Assert.True(await RoleHasPermissionAsync(
            result.TenantId, "CASHIER", "pos.receivables.payments.create"));
        Assert.True(await RoleHasPermissionAsync(
            result.TenantId, "CASHIER", "pos.payables.payments.create"));
        foreach (var permission in new[] { "receivables.read", "receivables.payments.create",
                     "payables.read", "payables.payments.create" })
            Assert.False(await RoleHasPermissionAsync(result.TenantId, "CASHIER", permission));
        Assert.True(await RoleHasPermissionAsync(
            result.TenantId, "CASHIER", "work-sessions.read"));
        Assert.True(await RoleHasPermissionAsync(
            result.TenantId, "SELLER", OrderPermissionCodes.Create));
        Assert.True(await RoleHasPermissionAsync(
            result.TenantId, "SELLER", OrderPermissionCodes.Review));
        Assert.True(await RoleHasPermissionAsync(
            result.TenantId, "SELLER", OrderPermissionCodes.Update));
        foreach (var permission in new[] { "tenant.profile.read", "tenant.profile.update" })
        {
            Assert.True(await RoleHasPermissionAsync(
                result.TenantId, "ADMINISTRATOR", permission));
            foreach (var role in new[] { "ADMINISTRATIVE", "CASHIER", "SELLER", "ACCOUNTANT" })
                Assert.False(await RoleHasPermissionAsync(
                    result.TenantId, role, permission),
                    $"The provisioned {role} role must not receive '{permission}' by default.");
        }
        foreach (var role in new[] { "ADMINISTRATOR", "ADMINISTRATIVE" })
        {
            Assert.True(await RoleHasPermissionAsync(
                result.TenantId, role, OrderPermissionCodes.Create));
            Assert.True(await RoleHasPermissionAsync(
                result.TenantId, role, OrderPermissionCodes.Update));
            Assert.True(await RoleHasPermissionAsync(
                result.TenantId, role, OrderPermissionCodes.Review));
        }
        Assert.False(await RoleHasPermissionAsync(
            result.TenantId, "CASHIER", "inventory.read"));
        Assert.False(await RoleHasPermissionAsync(
            result.TenantId, "CASHIER", "fiscal.configuration.read"));
        Assert.True(await RoleHasPermissionAsync(
            result.TenantId, "ADMINISTRATOR", "fiscal.documents.read"));
        Assert.True(await RoleHasPermissionAsync(
            result.TenantId, "ADMINISTRATOR", "fiscal.retry"));
        Assert.False(await RoleHasPermissionAsync(
            result.TenantId, "CASHIER", "fiscal.documents.read"));
        foreach (var permission in new[]
                 {
                     "sales.drafts.paused.delete",
                     "work-sessions.close-with-paused-sales"
                 })
        {
            Assert.False(await RoleHasPermissionAsync(
                result.TenantId, "CASHIER", permission));
            Assert.True(await RoleHasPermissionAsync(
                result.TenantId, "ADMINISTRATOR", permission));
        }
        foreach (var permission in new[]
                 {
                     "agents.read", "agents.update", "conversations.read",
                     "leads.read", "campaigns.read", "reservations.read"
                 })
        {
            Assert.False(await RoleHasPermissionAsync(
                result.TenantId, "ADMINISTRATOR", permission));
            Assert.False(await RoleHasPermissionAsync(
                result.TenantId, "ADMINISTRATIVE", permission));
        }
        foreach (var permission in new[]
                 {
                     "users.read", "users.create", "users.update", "users.delete",
                     "users.assign_role", "users.remove_role", "roles.read",
                     "roles.create", "roles.update", "roles.delete", "roles.assign_permissions",
                     "security.users.link-party"
                 })
            Assert.True(await RoleHasPermissionAsync(
                result.TenantId, "ADMINISTRATIVE", permission),
                $"The provisioned administrative role is missing '{permission}'.");
        foreach (var permission in new[]
                 {
                     "accounting.configure", "accounting.manual.create",
                     "fiscal.manual-support.send",
                     "payroll.approve", "payroll.pay", "payables.payments.create",
                     "receivables.payments.create", "expenses.create",
                     "commerce.taxation.withholdings.manage",
                     "inventory.reasons.manage", "work-sessions.differences.read"
                 })
            Assert.True(await RoleHasPermissionAsync(
                result.TenantId, "ACCOUNTANT", permission),
                $"The provisioned accountant role is missing '{permission}'.");
        Assert.False(await RoleHasPermissionAsync(
            result.TenantId, "ACCOUNTANT", "users.assign_role"));
        Assert.False(await RoleHasPermissionAsync(
            result.TenantId, "ACCOUNTANT", "inventory.adjustments.confirm"));
        Assert.False(await RoleHasPermissionAsync(
            result.TenantId, "ADMINISTRATOR", CommercePermissionCodes.OrdersReleaseRecovery));
        Assert.False(await RoleHasPermissionAsync(
            result.TenantId, "ADMINISTRATIVE", CommercePermissionCodes.OrdersReleaseRecovery));
        Assert.Equal(0, await MissingAdministratorPermissionsAsync(result.TenantId));
        Assert.Equal(0, await AccountantPermissionMismatchAsync(result.TenantId));
        Assert.Equal(0, state.UserRoles);
        Assert.Equal(0, await CountTenantUsersAsync(result.TenantId));
        Assert.Equal(new ProvisionedPrincipals(0, 1, 1, 0, 86, 91),
            await ReadProvisionedPrincipalsAsync(result.TenantId));
        Assert.Null(state.UserActive);
        Assert.Null(state.PasswordHash);
        Assert.Equal("Pending", state.InvitationStatus);
        var commercial = await ReadCommercialSubscriptionAsync(result.TenantId);
        Assert.Equal("business", commercial.PlanCode);
        Assert.Equal("Annual", commercial.BillingPeriod);
        Assert.Equal("Active", commercial.Status);
        Assert.Equal(8, commercial.FullUsers);
        Assert.Equal(0, commercial.SellerUsers);
        Assert.Equal(3, commercial.PosDevices);
        Assert.Equal(1_500, commercial.DianDocuments);
        Assert.Equal(30, commercial.PayrollEmployees);
        Assert.Equal(1, commercial.UsagePeriods);

        using var attemptedKeyChange = await admin.PutAsJsonAsync(
            $"/api/v1/tenants/{result.TenantId:D}",
            new { tenantKey = $"@changed-{suffix}" });
        Assert.Equal(HttpStatusCode.OK, attemptedKeyChange.StatusCode);
        var unchangedTenant = await attemptedKeyChange.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(result.TenantKey, unchangedTenant.GetProperty("tenantKey").GetString());

        var naturalIdentification = $"10{Random.Shared.NextInt64(10000000, 99999999)}";
        using (var updated = await admin.PutAsJsonAsync(
                   $"/api/v1/tenants/{result.TenantId:D}",
                   new
                   {
                       Name = $"Persona {suffix}",
                       LegalName = $"Persona Natural {suffix}",
                       Nit = naturalIdentification,
                       VerificationDigit = (string?)null,
                       EntityType = "NaturalPerson",
                       IdentificationTypeCode = "CC"
                   }))
        {
            updated.EnsureSuccessStatusCode();
            var value = await updated.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("NaturalPerson", value.GetProperty("entityType").GetString());
            Assert.Equal("CC", value.GetProperty("identificationTypeCode").GetString());
            Assert.Equal(naturalIdentification, value.GetProperty("nit").GetString());
            Assert.Equal(JsonValueKind.Null, value.GetProperty("verificationDigit").ValueKind);
        }

        var configurationNoticesBefore = await CountTenantConfigurationNoticesAsync(result.TenantId);
        string brandingVersionBefore;
        using (var scope = fixture.CreateScope())
            brandingVersionBefore = (await scope.ServiceProvider.GetRequiredService<
                Auraly.Platform.Application.Identity.Interfaces.ITenantService>()
                .GetConditionalPrintBrandingAsync(result.TenantId, null)).ETag;

        using (var logo = new MultipartFormDataContent())
        using (var image = new ByteArrayContent([0x89, 0x50, 0x4E, 0x47]))
        {
            image.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
            logo.Add(image, "file", "marca.png");
            using var uploaded = await admin.PostAsync(
                $"/api/v1/tenants/{result.TenantId:D}/logo", logo);
            uploaded.EnsureSuccessStatusCode();
            var value = await uploaded.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Contains("tenant-branding", value.GetProperty("logoUrl").GetString());
        }

        using (var scope = fixture.CreateScope())
        {
            var tenantService = scope.ServiceProvider.GetRequiredService<
                Auraly.Platform.Application.Identity.Interfaces.ITenantService>();
            var printBranding = await tenantService.GetPrintBrandingAsync(result.TenantId);
            Assert.Equal("data:image/png;base64,AQID", printBranding.LogoUrl);
            Assert.Equal(result.TenantId, printBranding.TenantId);
            var version = await tenantService.GetConditionalPrintBrandingAsync(result.TenantId, null);
            Assert.NotEqual(brandingVersionBefore, version.ETag);
            Assert.Null((await tenantService.GetConditionalPrintBrandingAsync(
                result.TenantId, version.ETag)).Branding);
        }
        Assert.True(await CountTenantConfigurationNoticesAsync(result.TenantId)
            > configurationNoticesBefore);

        using (var first = await admin.GetAsync("/api/v1/tenants/branding/print"))
        {
            first.EnsureSuccessStatusCode();
            // The platform administrator is authenticated in its own tenant;
            // the endpoint must not expose the newly provisioned tenant's logo.
            Assert.Null(
                (await first.Content.ReadFromJsonAsync<JsonElement>())
                    .GetProperty("logoUrl").GetString());
            using var conditional = new HttpRequestMessage(
                HttpMethod.Get, "/api/v1/tenants/branding/print");
            conditional.Headers.IfNoneMatch.ParseAdd(first.Headers.ETag!.ToString());
            using var unchanged = await admin.SendAsync(conditional);
            Assert.Equal(System.Net.HttpStatusCode.NotModified, unchanged.StatusCode);
            Assert.Equal(first.Headers.ETag, unchanged.Headers.ETag);
        }

        var token = await ReadInvitationTokenAsync(result.TenantId);
        var invitationWindow = await ReadInvitationWindowAsync(result.TenantId);
        Assert.Equal(TimeSpan.FromDays(3), invitationWindow.ExpiresAt - invitationWindow.CreatedAt);
        var username = $"admin-{suffix}";
        using var publicClient = fixture.CreateClient();
        await ExpireInvitationAsync(result.TenantId);
        using (var expired = await publicClient.PostAsJsonAsync(
                   "/api/v1/auth/invitations/accept",
                   new AcceptTenantInvitationRequest(
                       token, "CC", $"10{Random.Shared.Next(10000000, 99999999)}",
                       "Administrador", suffix, username, "3007654321", "Calle 1 # 2-3",
                       Password, Password)))
        {
            Assert.Equal(HttpStatusCode.Gone, expired.StatusCode);
            Assert.Contains("expiró", await expired.Content.ReadAsStringAsync(),
                StringComparison.OrdinalIgnoreCase);
        }
        admin.DefaultRequestHeaders.Add("X-Tenant-Id", result.TenantId.ToString("D"));
        using (var resent = await admin.PostAsync(
                   $"/api/v1/tenants/{result.TenantId:D}/administrator-invitation/resend",
                   null))
        {
            resent.EnsureSuccessStatusCode();
            var value = await resent.Content.ReadFromJsonAsync<ResendTenantInvitationResult>();
            Assert.NotNull(value);
            Assert.Equal(email, value!.DeliveryEmail);
            Assert.True(value.ExpiresAt >= DateTimeOffset.UtcNow.AddDays(3).AddMinutes(-1));
            Assert.Equal("Pending", value.Status);
        }
        Assert.Equal(token, await ReadInvitationTokenAsync(result.TenantId));
        Assert.Equal(2, await CountInvitationDeliveriesAsync(result.TenantId));
        using var accepted = await publicClient.PostAsJsonAsync(
            "/api/v1/auth/invitations/accept",
            new AcceptTenantInvitationRequest(
                token, "CC", $"10{Random.Shared.Next(10000000, 99999999)}",
                "Administrador", suffix, username, "3007654321", "Calle 1 # 2-3",
                Password, Password));
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);

        var acceptedResult = await accepted.Content.ReadFromJsonAsync<AcceptTenantInvitationResult>();
        Assert.NotNull(acceptedResult);
        Assert.Equal(username, acceptedResult!.Username);
        Assert.Equal(result.TenantKey, acceptedResult.TenantKey);
        var acceptedState = await ReadProvisionedStateAsync(result.TenantId, acceptedResult!.UserId);
        Assert.True(acceptedState.UserActive);
        Assert.NotNull(acceptedState.PasswordHash);
        Assert.Equal("Accepted", acceptedState.InvitationStatus);
        Assert.Equal(1, await CountTenantUsersAsync(result.TenantId));
        Assert.Equal(new ProvisionedPrincipals(1, 1, 1, 0, 87, 91),
            await ReadProvisionedPrincipalsAsync(result.TenantId));

        using (var scope = fixture.CreateScope())
        {
            var renewal = scope.ServiceProvider.GetRequiredService<TenantRenewalOrderService>();
            var firstOrder = await renewal.ReviseAsync(
                result.TenantId, acceptedResult.UserId,
                new TenantQuoteRequest("business", "Annual", 0, 0, 0, 0), default);
            Assert.Equal(1, firstOrder.Revision);
            Assert.Equal("Draft", firstOrder.Status);
            Assert.Equal(8, firstOrder.Quote.FullUserLimit);
            Assert.Equal(1, firstOrder.Usage.FullUsers);

            var revisedOrder = await renewal.ReviseAsync(
                result.TenantId, acceptedResult.UserId,
                new TenantQuoteRequest("corporate", "Annual", 1, 1, 1, 1, 1), default);
            Assert.Equal(2, revisedOrder.Revision);
            Assert.Equal("corporate", revisedOrder.Quote.PlanCode);
            Assert.Equal(13, revisedOrder.Quote.FullUserLimit);
            Assert.Equal(6, revisedOrder.Quote.PosDeviceLimit);
            Assert.Equal(4_000, revisedOrder.Quote.DianDocumentMonthlyLimit);
            Assert.Equal(110, revisedOrder.Quote.PayrollEmployeeLimit);
            Assert.Equal(1, await CountCurrentRenewalOrdersAsync(result.TenantId));
            Assert.Equal(0, await CountRenewalOrderSideEffectsAsync(result.TenantId));

            await AddActiveUsersAsync(result.TenantId, 3);
            var invalidReduction = () => renewal.ReviseAsync(
                result.TenantId, acceptedResult.UserId,
                new TenantQuoteRequest("essential", "Monthly", 0, 0, 0, 0), default);
            var reductionError = await Assert.ThrowsAsync<ArgumentException>(invalidReduction);
            Assert.Contains("usuarios completos", reductionError.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(2, (await renewal.GetCurrentAsync(result.TenantId, default))!.Revision);
        }

        using var reused = await publicClient.PostAsJsonAsync(
            "/api/v1/auth/invitations/accept",
            new AcceptTenantInvitationRequest(
                token, "CC", $"10{Random.Shared.Next(10000000, 99999999)}",
                "Administrador", suffix, username, "3007654321", "Calle 1 # 2-3",
                Password, Password));
        Assert.Equal(HttpStatusCode.Conflict, reused.StatusCode);

        using var resendAccepted = await admin.PostAsync(
            $"/api/v1/tenants/{result.TenantId:D}/administrator-invitation/resend",
            null);
        var resendAcceptedBody = await resendAccepted.Content.ReadAsStringAsync();
        Assert.True(
            resendAccepted.StatusCode == HttpStatusCode.Conflict,
            $"Expected Conflict but received {resendAccepted.StatusCode}: {resendAcceptedBody}");

        using var loginRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login")
        {
            Content = JsonContent.Create(new AuthenticationLoginRequest(username, result.TenantKey, Password))
        };
        loginRequest.Headers.Add(AuthenticationDefaults.ClientIdHeader, Guid.NewGuid().ToString("D"));
        using var login = await publicClient.SendAsync(loginRequest);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var authentication = await login.Content.ReadFromJsonAsync<AuthenticationResponse>();
        Assert.NotNull(authentication);
        Assert.Equal(result.TenantId, authentication!.User.TenantId);
        Assert.Equal(acceptedResult.UserId, authentication.User.UserId);
        Assert.Contains("Administrador", authentication.User.Roles);
        Assert.DoesNotContain(authentication.User.Permissions, permission =>
            permission.StartsWith("tenants.", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(authentication.User.Permissions, permission =>
            permission.StartsWith("platform.", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("agents.read", authentication.User.Permissions);
        Assert.DoesNotContain("reservations.read", authentication.User.Permissions);
        Assert.DoesNotContain(CommercePermissionCodes.OrdersReleaseRecovery, authentication.User.Permissions);
        Assert.Equal(
            await TenantAdministratorPermissionCountAsync(),
            authentication.User.Permissions.Count);
    }

    [Fact]
    public async Task Administrator_activation_reuses_an_existing_customer_party_in_the_same_tenant()
    {
        var geography = await ReadGeographyAsync();
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var nit = $"9{Random.Shared.NextInt64(100000000, 999999999)}";
        var invitationEmail = $"kevin-{suffix}@auraly.test";
        var identification = $"10{Random.Shared.NextInt64(100000000, 999999999)}";
        var request = new ProvisionTenantRequest(
            Guid.NewGuid(), $"Migrada {suffix} SAS", $"Migrada {suffix}",
            "Organization", "NIT", nit,
            TenantProvisioningRequestValidator.CalculateNitVerificationDigit(nit).ToString(),
            geography.CountryId, geography.DivisionId, geography.CityId,
            "Calle empresa", "3001234567", $"empresa-{suffix}@auraly.test", "R-99-PN",
            "Sede principal", "Calle empresa", "3001234567", $"sede-{suffix}@auraly.test",
            "America/Bogota", "LatestReceiptCost", invitationEmail, 10, 3);
        using var admin = fixture.CreateAdminClient(
            "tenants.create", "tenants.update", "tenants.provisioning.payment.waive");
        using var provisioned = await admin.PostAsJsonAsync("/api/v1/tenants", Waived(request));
        provisioned.EnsureSuccessStatusCode();
        var tenant = await provisioned.Content.ReadFromJsonAsync<ProvisionTenantResult>()
            ?? throw new InvalidOperationException("Tenant provisioning response is missing.");
        var token = await ReadInvitationTokenAsync(tenant.TenantId);
        var existingPartyId = Guid.NewGuid();

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new SqlCommand("""
                INSERT dbo.Parties
                  (PartyId,TenantId,PartyType,IdentificationCountryId,IdentificationTypeCode,
                   Identification,NormalizedIdentification,DisplayName,FirstName,LastName,
                   CompletionStatus,IsActive,CreatedBy,CreatedAt)
                VALUES(@PartyId,@TenantId,N'NaturalPerson',@CountryId,N'CC',@Identification,
                       @Identification,N'Kevin cliente migrado',N'Kevin',N'Cliente',N'Complete',1,@ActorId,@Now);
                INSERT dbo.PartyContacts
                  (PartyContactId,PartyId,ContactType,Value,NormalizedValue,IsPrimary,IsActive,CreatedAt)
                VALUES(NEWID(),@PartyId,N'Email',N'correo-anterior@auraly.test',N'CORREO-ANTERIOR@AURALY.TEST',1,1,@Now);
                INSERT dbo.PartySites
                  (PartySiteId,PartyId,Code,Name,CountryId,AdministrativeDivisionId,CityId,
                   AddressLine,IsPrimary,IsActive,CreatedBy,CreatedAt)
                VALUES(NEWID(),@PartyId,N'PRINCIPAL',N'Principal',@CountryId,@DivisionId,@CityId,
                       N'Dirección anterior',1,1,@ActorId,@Now);
                INSERT dbo.Customers
                  (CustomerId,PartyId,TenantId,RequiresElectronicInvoice,IsActive,CreatedBy,CreatedAt)
                VALUES(NEWID(),@PartyId,@TenantId,0,1,@ActorId,@Now);
                """, connection);
            command.Parameters.AddWithValue("@PartyId", existingPartyId);
            command.Parameters.AddWithValue("@TenantId", tenant.TenantId);
            command.Parameters.AddWithValue("@CountryId", geography.CountryId);
            command.Parameters.AddWithValue("@DivisionId", geography.DivisionId);
            command.Parameters.AddWithValue("@CityId", geography.CityId);
            command.Parameters.AddWithValue("@Identification", identification);
            command.Parameters.AddWithValue("@BusinessId", tenant.BusinessId);
            command.Parameters.AddWithValue("@ActorId", fixture.UserId);
            command.Parameters.AddWithValue("@Now", DateTimeOffset.UtcNow);
            await command.ExecuteNonQueryAsync();
        }

        using var publicClient = fixture.CreateClient();
        using var accepted = await publicClient.PostAsJsonAsync(
            "/api/v1/auth/invitations/accept",
            new AcceptTenantInvitationRequest(
                token, "CC", identification, "Kevin", "Ramírez",
                $"kevin-{suffix}", "3007654321", "Calle nueva # 1-2",
                Password, Password));
        var acceptedBody = await accepted.Content.ReadAsStringAsync();
        Assert.True(accepted.StatusCode == HttpStatusCode.OK,
            $"Expected OK but received {accepted.StatusCode}: {acceptedBody}");
        var receipt = JsonSerializer.Deserialize<AcceptTenantInvitationResult>(
            acceptedBody, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException("Invitation acceptance response is missing.");

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new SqlCommand("""
                SELECT
                  (SELECT COUNT(*) FROM dbo.Parties WHERE TenantId=@TenantId AND NormalizedIdentification=@Identification),
                  (SELECT PartyId FROM dbo.AppUsers WHERE UserId=@UserId),
                  (SELECT COUNT(*) FROM dbo.Customers WHERE PartyId=@PartyId AND TenantId=@TenantId AND IsActive=1),
                  (SELECT COUNT(*) FROM dbo.UserRoles ur JOIN dbo.AppRoles r ON r.RoleId=ur.RoleId
                   WHERE ur.UserId=@UserId AND r.NormalizedName=N'ADMINISTRATOR'),
                  (SELECT COUNT(*) FROM dbo.PartyContacts WHERE PartyId=@PartyId AND ContactType=N'Email'
                   AND NormalizedValue=@Email AND IsPrimary=1 AND IsActive=1),
                  (SELECT COUNT(*) FROM dbo.PartySites WHERE PartyId=@PartyId AND AddressLine=N'Calle nueva # 1-2'
                   AND IsPrimary=1 AND IsActive=1);
                """, connection);
            command.Parameters.AddWithValue("@TenantId", tenant.TenantId);
            command.Parameters.AddWithValue("@Identification", identification);
            command.Parameters.AddWithValue("@UserId", receipt.UserId);
            command.Parameters.AddWithValue("@PartyId", existingPartyId);
            command.Parameters.AddWithValue("@BusinessId", tenant.BusinessId);
            command.Parameters.AddWithValue("@Email", invitationEmail.ToUpperInvariant());
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(1, reader.GetInt32(0));
            Assert.Equal(existingPartyId, reader.GetGuid(1));
            Assert.Equal(1, reader.GetInt32(2));
            Assert.Equal(1, reader.GetInt32(3));
            Assert.Equal(1, reader.GetInt32(4));
            Assert.Equal(1, reader.GetInt32(5));
        }
    }

    [Fact]
    public async Task Administrator_email_and_identification_are_unique_per_tenant()
    {
        var geography = await ReadGeographyAsync();
        var sharedEmail = $"shared-admin-{Guid.NewGuid():N}@auraly.test";
        var sharedIdentification = $"10{Random.Shared.NextInt64(100000000, 999999999)}";
        using var admin = fixture.CreateAdminClient("tenants.create", "tenants.update", "tenants.provisioning.payment.waive");

        async Task<(ProvisionTenantResult Result, string Token)> ProvisionAsync(string suffix)
        {
            var nit = $"9{Random.Shared.NextInt64(100000000, 999999999)}";
            var request = new ProvisionTenantRequest(
                Guid.NewGuid(), $"Empresa {suffix} SAS", $"Empresa {suffix}",
                "Organization", "NIT",
                nit, TenantProvisioningRequestValidator.CalculateNitVerificationDigit(nit).ToString(),
                geography.CountryId, geography.DivisionId, geography.CityId,
                "Calle 1 # 2-3", "3001234567", $"empresa-{suffix}@auraly.test", "R-99-PN",
                "Sede principal", "Calle 1 # 2-3", "3001234567", $"sede-{suffix}@auraly.test",
                "America/Bogota", "LatestReceiptCost", sharedEmail, 10, 3);
            using var response = await admin.PostAsJsonAsync("/api/v1/tenants", Waived(request));
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(
                response.StatusCode == HttpStatusCode.Created,
                $"Expected Created but received {response.StatusCode}: {body}");
            var result = await response.Content.ReadFromJsonAsync<ProvisionTenantResult>();
            Assert.NotNull(result);
            return (result!, await ReadInvitationTokenAsync(result!.TenantId));
        }

        var first = await ProvisionAsync($"one-{Guid.NewGuid():N}"[..14]);
        var second = await ProvisionAsync($"two-{Guid.NewGuid():N}"[..14]);
        Assert.NotEqual(first.Result.TenantId, second.Result.TenantId);

        using var publicClient = fixture.CreateClient();
        async Task<AcceptTenantInvitationResult> AcceptAsync(string token, string lastName)
        {
            using var response = await publicClient.PostAsJsonAsync(
                "/api/v1/auth/invitations/accept",
                new AcceptTenantInvitationRequest(
                    token, "CC", sharedIdentification, "Administrador", lastName,
                    "shared-admin", "3007654321", "Calle 1 # 2-3", Password, Password));
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(
                response.StatusCode == HttpStatusCode.OK,
                $"Expected OK but received {response.StatusCode}: {body}");
            return await response.Content.ReadFromJsonAsync<AcceptTenantInvitationResult>()
                ?? throw new InvalidOperationException("Invitation acceptance response is missing.");
        }

        var firstAccepted = await AcceptAsync(first.Token, "Primer tenant");
        var secondAccepted = await AcceptAsync(second.Token, "Segundo tenant");
        Assert.True((await ReadProvisionedStateAsync(
            first.Result.TenantId, firstAccepted.UserId)).UserActive);
        Assert.True((await ReadProvisionedStateAsync(
            second.Result.TenantId, secondAccepted.UserId)).UserActive);
    }

    private static WaivedTenantProvisioningRequest Waived(ProvisionTenantRequest request) =>
        new(request, new TenantQuoteRequest("business", "Annual", 0, 0, 0, 0));

    [Fact]
    public async Task Adding_restaurant_business_provisions_reasons_and_preserves_existing_role_permissions()
    {
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var roles = new SqlCommand("""
                INSERT dbo.AppRoles
                    (RoleId,TenantId,Name,NormalizedName,Description,IsActive,IsSystemRole,CreatedAt)
                SELECT NEWID(),@TenantId,valuesToAdd.Name,valuesToAdd.NormalizedName,
                    N'Rol de prueba',1,1,SYSUTCDATETIME()
                FROM (VALUES
                    (N'Administrador',N'ADMINISTRATOR'),
                    (N'Administrativo',N'ADMINISTRATIVE')) valuesToAdd(Name,NormalizedName)
                WHERE NOT EXISTS(
                    SELECT 1 FROM dbo.AppRoles existing
                    WHERE existing.TenantId=@TenantId
                      AND existing.NormalizedName=valuesToAdd.NormalizedName);
                """, connection);
            roles.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            await roles.ExecuteNonQueryAsync();
        }
        var roleState = await ReadRoleStateAsync();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        using var admin = fixture.CreateAdminClient("businesses.create");
        using var response = await admin.PostAsJsonAsync(
            "/api/v1/businesses",
            new CreateBusinessRequest(
                $"Restaurante {suffix}", null, null, null, null, null,
                PriceSourceBusinessId: fixture.BusinessId,
                PointOfSaleMode: "RestaurantBar"));
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created,
            $"Expected Created but received {response.StatusCode}: {body}");
        var created = (await response.Content.ReadFromJsonAsync<BusinessCreatedResponse>())!;
        Assert.NotEqual(Guid.Empty, created.BusinessId);
        Assert.Equal(roleState, await ReadRoleStateAsync());

        await using var reasonConnection = new SqlConnection(fixture.ConnectionString);
        await reasonConnection.OpenAsync();
        await using var reasons = new SqlCommand("""
            SELECT COUNT(*) FROM dbo.BusinessReasons
            WHERE BusinessId=@BusinessId AND ReasonType=N'RestaurantCancellation' AND IsActive=1;
            """, reasonConnection);
        reasons.Parameters.AddWithValue("@BusinessId", created.BusinessId);
        Assert.True(Convert.ToInt32(await reasons.ExecuteScalarAsync()) > 0);

        async Task<string> ReadRoleStateAsync()
        {
            await using var connection = new SqlConnection(fixture.ConnectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand("""
                SELECT CONVERT(varchar(64), HASHBYTES('SHA2_256', CONCAT(
                    (SELECT role.* FROM dbo.AppRoles role WHERE role.TenantId=@TenantId
                     ORDER BY role.RoleId FOR JSON PATH, INCLUDE_NULL_VALUES),
                    (SELECT grantValue.* FROM dbo.RolePermissions grantValue
                     JOIN dbo.AppRoles role ON role.RoleId=grantValue.RoleId AND role.TenantId=@TenantId
                     ORDER BY grantValue.RolePermissionId FOR JSON PATH, INCLUDE_NULL_VALUES))), 2);
                """, connection);
            command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            return (string)(await command.ExecuteScalarAsync())!;
        }
    }

    [Fact]
    public async Task Creating_any_later_business_provisions_all_warehouses_and_prices_in_both_directions()
    {
        var existingProductPrice = await ReadProductPriceAsync(
            fixture.BusinessId,
            fixture.ProductId);
        var suffix = Guid.NewGuid().ToString("N")[..8];
        using var admin = fixture.CreateAdminClient("businesses.create");
        using var response = await admin.PostAsJsonAsync(
            "/api/v1/businesses",
            new
            {
                Name = $"Sede norte {suffix}",
                Description = "Segunda sede",
                Address = "Carrera 2 # 3-4",
                Phone = "3000000000",
                Email = $"norte-{suffix}@auraly.test",
                TimeZone = "America/Bogota",
                PriceSourceBusinessId = fixture.BusinessId
            });
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.Created,
            $"Expected Created but received {response.StatusCode}: {body}");
        var business = await response.Content.ReadFromJsonAsync<BusinessCreatedResponse>();
        Assert.NotNull(business);
        Assert.Equal(4, await CountDefaultWarehousesAsync(fixture.TenantId, business!.BusinessId));
        Assert.Equal(existingProductPrice, await ReadProductPriceAsync(
            business.BusinessId,
            fixture.ProductId));
        Assert.Equal(4, await CountProductBalancesAsync(
            business.BusinessId,
            fixture.ProductId));
        Assert.Equal(1, await CountSiteCostCentersAsync(fixture.TenantId, business.BusinessId));
        Assert.Equal(3, await CountOnlineSalesDocumentSeriesAsync(fixture.TenantId, business.BusinessId));
        Assert.Equal(14, await CountDefaultDocumentSeriesAsync(
            fixture.TenantId, business.BusinessId));

        var selectedSourcePrice = existingProductPrice + 1_237m;
        await ExecuteAsync(
            """
            UPDATE dbo.ProductPrices
            SET Amount=@Amount,PreparedAmount=@Amount
            WHERE BusinessId=@BusinessId AND ProductId=@ProductId AND IsActive=1;
            """,
            new SqlParameter("@Amount", selectedSourcePrice),
            new SqlParameter("@BusinessId", business.BusinessId),
            new SqlParameter("@ProductId", fixture.ProductId));
        using var selectedSourceResponse = await admin.PostAsJsonAsync(
            "/api/v1/businesses",
            new
            {
                Name = $"Sede copia {suffix}",
                Description = "Copia una única sede origen",
                Address = "Carrera 5 # 6-7",
                Phone = "3000000001",
                Email = $"copia-{suffix}@auraly.test",
                TimeZone = "America/Bogota",
                PriceSourceBusinessId = business.BusinessId
            });
        var selectedSourceBody = await selectedSourceResponse.Content.ReadAsStringAsync();
        Assert.True(
            selectedSourceResponse.StatusCode == HttpStatusCode.Created,
            $"Expected Created but received {selectedSourceResponse.StatusCode}: {selectedSourceBody}");
        var copiedBusiness = await selectedSourceResponse.Content.ReadFromJsonAsync<BusinessCreatedResponse>();
        Assert.NotNull(copiedBusiness);
        Assert.Equal(selectedSourcePrice, await ReadProductPriceAsync(
            copiedBusiness!.BusinessId,
            fixture.ProductId));

        await ExecuteAsync(
            """
            IF NOT EXISTS (SELECT 1 FROM dbo.TaxProfiles WHERE TaxProfileId=@TaxProfileId)
              INSERT dbo.TaxProfiles(
                  TaxProfileId,TenantId,Code,Name,Rate,IsActive,CreatedAt)
              VALUES(@TaxProfileId,@TenantId,N'VAT19',N'IVA 19%',19,1,SYSDATETIMEOFFSET());
            """,
            new SqlParameter("@TaxProfileId", fixture.TaxProfileId),
            new SqlParameter("@TenantId", fixture.TenantId));
        var productPrice = 27_350m;
        var productCode = $"MULTI-{Guid.NewGuid():N}";
        using var catalog = fixture.CreateAdminClient(
            CatalogPermissionCodes.Create,
            CatalogPermissionCodes.ManagePrices,
            CatalogPermissionCodes.ManageCosts);
        using var productResponse = await catalog.PostAsJsonAsync(
            "/api/commerce/v1/products",
            new SaveProductRequest(
                fixture.BusinessId,
                productCode,
                productCode,
                $"Producto multisede {suffix}",
                null,
                "EA",
                fixture.TaxProfileId,
                true,
                false,
                [],
                [],
                [new ProductPriceInput(productPrice, CostBasisAmount: 20_000m,
                    TargetMarginPercent: 20m, InputMode: "SalePrice")],
                [new SupplierCostInput(
                    fixture.SupplierId,
                    "900999001",
                    "Proveedor E2E",
                    null,
                    20_000m)],
                null,
                fixture.TaxProfileId));
        var productBody = await productResponse.Content.ReadAsStringAsync();
        Assert.True(productResponse.StatusCode == HttpStatusCode.Created,
            $"Expected Created but received {productResponse.StatusCode}: {productBody}");
        var product = await productResponse.Content.ReadFromJsonAsync<ProductDetail>();
        Assert.NotNull(product);
        Assert.Equal(0, await CountActiveBusinessesWithoutPriceAsync(
            fixture.TenantId,
            product!.ProductId,
            productPrice));
        Assert.Equal(4, await CountProductBalancesAsync(
            business.BusinessId,
            product.ProductId));
    }

    [Fact]
    public async Task Creating_a_business_rejects_a_price_source_outside_the_authenticated_tenant_atomically()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var before = await CountBusinessesAsync(fixture.TenantId);
        using var admin = fixture.CreateAdminClient("businesses.create");
        using var response = await admin.PostAsJsonAsync(
            "/api/v1/businesses",
            new CreateBusinessRequest(
                $"Sede rechazada {suffix}", null, null, null,
                $"rechazada-{suffix}@auraly.test", null,
                PriceSourceBusinessId: Guid.NewGuid()));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(before, await CountBusinessesAsync(fixture.TenantId));
        Assert.Contains("sede activa del mismo tenant", await response.Content.ReadAsStringAsync(),
            StringComparison.OrdinalIgnoreCase);
    }

    private async Task<(Guid CountryId, Guid DivisionId, Guid CityId)> ReadGeographyAsync()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT TOP(1) c.CountryId,d.AdministrativeDivisionId,ci.CityId
            FROM dbo.Countries c
            INNER JOIN dbo.AdministrativeDivisions d ON d.CountryId=c.CountryId AND d.IsActive=1
            INNER JOIN dbo.Cities ci ON ci.AdministrativeDivisionId=d.AdministrativeDivisionId AND ci.IsActive=1
            WHERE c.IsActive=1 ORDER BY c.Name,d.Name,ci.Name;
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2));
    }

    private async Task<ProvisionedState> ReadProvisionedStateAsync(Guid tenantId, Guid? userId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT
              (SELECT COUNT(*) FROM dbo.Businesses WHERE TenantId=@TenantId),
              (SELECT COUNT(*) FROM dbo.Warehouses w INNER JOIN dbo.Businesses b ON b.BusinessId=w.BusinessId WHERE b.TenantId=@TenantId AND w.Code IN(N'VEN',N'PED')),
              (SELECT COUNT(*) FROM dbo.BusinessReasons r INNER JOIN dbo.Businesses b ON b.BusinessId=r.BusinessId WHERE b.TenantId=@TenantId),
              (SELECT COUNT(*) FROM dbo.ProductUnits u WHERE u.TenantId=@TenantId),
              (SELECT COUNT(*) FROM dbo.Customers c INNER JOIN dbo.Parties p ON p.PartyId=c.PartyId WHERE p.TenantId=@TenantId AND p.DisplayName=N'Consumidor final'),
              (SELECT COUNT(*) FROM dbo.AccountingAccounts WHERE TenantId=@TenantId),
              (SELECT COUNT(*) FROM dbo.AccountingAccountMappings WHERE TenantId=@TenantId AND BusinessId IS NULL),
              (SELECT COUNT(*) FROM dbo.AccountingPeriods WHERE TenantId=@TenantId AND Status=N'Open'),
              (SELECT COUNT(*) FROM dbo.AccountingCostCenters c WHERE c.TenantId=@TenantId AND EXISTS(SELECT 1 FROM dbo.Businesses b WHERE b.TenantId=c.TenantId AND b.BusinessId=c.CostCenterId AND b.Name=c.Name) AND c.IsActive=1),
              (SELECT COUNT(*) FROM dbo.AccountingVoucherCursors WHERE TenantId=@TenantId),
              (SELECT COUNT(*) FROM reference.Options optionValue
                 WHERE optionValue.CatalogCode=N'payment-method' AND optionValue.IsActive=1
                   AND optionValue.Code<>N'PendingCollection'
                 AND NOT EXISTS(
                   SELECT 1
                   FROM dbo.AccountingConfigurationProfiles profile
                   INNER JOIN dbo.AccountingSourceCategoryMappings sourceMapping
                     ON sourceMapping.ProfileCode=profile.ProfileCode
                    AND sourceMapping.SourceType=N'PosPaymentMethod'
                    AND sourceMapping.SourceCode=optionValue.Code
                   INNER JOIN dbo.AccountingAccountMappings accountMapping
                     ON accountMapping.TenantId=@TenantId
                    AND accountMapping.Category=sourceMapping.Category
                    AND accountMapping.EffectiveTo IS NULL
                   WHERE profile.IsDefault=1 AND profile.IsActive=1)),
              (SELECT COUNT(*) FROM dbo.AppRoles WHERE TenantId=@TenantId AND NormalizedName IN(N'CASHIER',N'SUPERVISOR',N'SELLER',N'ADMINISTRATIVE',N'ACCOUNTANT',N'ADMINISTRATOR',N'WAITER')),
              (SELECT COUNT(*) FROM dbo.DocumentSeries ds INNER JOIN dbo.Businesses b ON b.BusinessId=ds.BusinessId WHERE b.TenantId=@TenantId AND ds.DocumentType IN(N'SalesInvoice',N'SalesReceipt',N'SalesDebitNote') AND ds.DeviceId IS NULL AND ds.SeriesCode=N'00' AND ds.IsActive=1),
              (SELECT COUNT(*) FROM dbo.UserRoles WHERE UserId=@UserId),
              (SELECT IsActive FROM dbo.AppUsers WHERE TenantId=@TenantId AND UserId=@UserId),
              (SELECT PasswordHash FROM dbo.AppUsers WHERE TenantId=@TenantId AND UserId=@UserId),
              (SELECT TOP(1) Status FROM dbo.TenantUserInvitations WHERE TenantId=@TenantId ORDER BY CreatedAt DESC);
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@UserId", userId.HasValue ? userId.Value : DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new ProvisionedState(
            reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3),
            reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6), reader.GetInt32(7),
            reader.GetInt32(8), reader.GetInt32(9), reader.GetInt32(10), reader.GetInt32(11),
            reader.GetInt32(12), reader.GetInt32(13), reader.IsDBNull(14) ? null : reader.GetBoolean(14),
            reader.IsDBNull(15) ? null : reader.GetString(15), reader.GetString(16));
    }

    private async Task<string> ReadInvitationTokenAsync(Guid tenantId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT TOP(1) Payload FROM dbo.TenantProvisioningOutboxMessages
            WHERE TenantId=@TenantId AND Type=N'TenantAdministratorInvitation' ORDER BY OccurredAt DESC;
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        var payload = (string?)await command.ExecuteScalarAsync();
        Assert.False(string.IsNullOrWhiteSpace(payload));
        using var json = JsonDocument.Parse(payload!);
        return json.RootElement.GetProperty("activationToken").GetString()
            ?? throw new InvalidOperationException("Invitation token is missing.");
    }

    private async Task<(DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt)>
        ReadInvitationWindowAsync(Guid tenantId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT TOP(1) CreatedAt,ExpiresAt
            FROM dbo.TenantUserInvitations
            WHERE TenantId=@TenantId ORDER BY CreatedAt DESC;
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetFieldValue<DateTimeOffset>(0),
            reader.GetFieldValue<DateTimeOffset>(1));
    }

    private async Task ExpireInvitationAsync(Guid tenantId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            UPDATE dbo.TenantUserInvitations
            SET ExpiresAt=DATEADD(minute,-1,SYSDATETIMEOFFSET())
            WHERE TenantId=@TenantId AND Status=N'Pending';
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private async Task<int> CountInvitationDeliveriesAsync(Guid tenantId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT COUNT(*) FROM dbo.TenantProvisioningOutboxMessages
            WHERE TenantId=@TenantId AND Type=N'TenantAdministratorInvitation';
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task<int> CountGeneralCashAccountsAsync(Guid tenantId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT COUNT(*)
            FROM dbo.AccountingAccounts account
            INNER JOIN dbo.AccountingAccountMappings mapping
              ON mapping.TenantId=account.TenantId
             AND mapping.AccountId=account.AccountId
             AND mapping.BusinessId IS NULL
             AND mapping.Category=N'Cash'
             AND mapping.EffectiveTo IS NULL
            WHERE account.TenantId=@TenantId
              AND account.Code=N'110505'
              AND account.Name=N'Caja general'
              AND account.IsActive=1
              AND account.AllowsPosting=1;
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task<string> ReadAccountingStatusAsync(Guid tenantId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            "SELECT Status FROM dbo.AccountingTenantSettings WHERE TenantId=@TenantId;",
            connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        return (string)(await command.ExecuteScalarAsync()
            ?? throw new InvalidOperationException("Accounting settings were not provisioned."));
    }

    private async Task<int> CountTenantUsersAsync(Guid tenantId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            "SELECT COUNT(*) FROM dbo.AppUsers WHERE TenantId=@TenantId;", connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task<ProvisionedPrincipals> ReadProvisionedPrincipalsAsync(Guid tenantId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT
              (SELECT COUNT(*) FROM dbo.AppUsers WHERE TenantId=@TenantId),
              (SELECT COUNT(*) FROM dbo.Customers customerValue
               JOIN dbo.Parties partyValue ON partyValue.PartyId=customerValue.PartyId
               WHERE partyValue.TenantId=@TenantId
                 AND partyValue.DisplayName=N'Consumidor final'),
              (SELECT COUNT(*) FROM dbo.Suppliers supplierValue
               WHERE supplierValue.TenantId=@TenantId
                 AND supplierValue.Identification=N'OCASIONAL'
                 AND supplierValue.Name=N'Gasto ocasional / sin proveedor'),
              (SELECT COUNT(*) FROM dbo.Employees employeeValue
               WHERE employeeValue.TenantId=@TenantId),
              (SELECT COUNT(*) FROM dbo.Parties WHERE TenantId=@TenantId),
              (SELECT COUNT(*) FROM payroll.Institutions institution
               JOIN dbo.Parties partyValue ON partyValue.PartyId=institution.PartyId
                  AND partyValue.TenantId=institution.TenantId
               WHERE institution.TenantId=@TenantId AND institution.IsActive=1
                 AND partyValue.IsActive=1 AND partyValue.PartyType=N'Organization'
                 AND partyValue.IdentificationTypeCode=N'NIT'
                 AND NULLIF(partyValue.NormalizedIdentification,N'') IS NOT NULL
                 AND NULLIF(partyValue.VerificationDigit,N'') IS NOT NULL);
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new ProvisionedPrincipals(
            reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2),
            reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5));
    }

    private async Task<CommercialSubscriptionState> ReadCommercialSubscriptionAsync(Guid tenantId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT serviceValue.Code,subscription.BillingPeriod,subscription.Status,
                   subscription.FullUserLimit,subscription.SellerUserLimit,
                   subscription.PosDeviceLimit,subscription.DianDocumentMonthlyLimit,
                   subscription.PayrollEmployeeLimit,
                   (SELECT COUNT(*) FROM billing.TenantSubscriptionUsagePeriods periodValue
                    WHERE periodValue.TenantSubscriptionId=subscription.TenantSubscriptionId)
            FROM billing.TenantSubscriptions subscription
            INNER JOIN billing.TenantCommercialPlans planValue
              ON planValue.TenantCommercialPlanId=subscription.TenantCommercialPlanId
            INNER JOIN billing.BillableServices serviceValue
              ON serviceValue.BillableServiceId=planValue.BillableServiceId
            WHERE subscription.TenantId=@TenantId;
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new CommercialSubscriptionState(
            reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3),
            reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6), reader.GetInt32(7),
            reader.GetInt32(8));
    }


    private async Task<decimal> ReadProductPriceAsync(Guid businessId, Guid productId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT Amount
            FROM dbo.ProductPrices
            WHERE BusinessId=@BusinessId AND ProductId=@ProductId AND IsActive=1;
            """, connection);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@ProductId", productId);
        return Convert.ToDecimal(await command.ExecuteScalarAsync());
    }

    private async Task<int> CountTenantConfigurationNoticesAsync(Guid tenantId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT COUNT(*) FROM dbo.PosSynchronizationOutboxMessages notification
            JOIN dbo.Businesses business ON business.BusinessId=notification.BusinessId
            WHERE business.TenantId=@TenantId AND notification.Stream=N'Configuration';
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task<int> CountActiveBusinessesWithoutPriceAsync(
        Guid tenantId,
        Guid productId,
        decimal expectedPrice)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT COUNT(*)
            FROM dbo.Businesses business
            WHERE business.TenantId=@TenantId AND business.IsActive=1
              AND NOT EXISTS (
                SELECT 1
                FROM dbo.ProductPrices price
                WHERE price.BusinessId=business.BusinessId
                  AND price.ProductId=@ProductId
                  AND price.IsActive=1
                  AND price.Amount=@ExpectedPrice);
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@ProductId", productId);
        command.Parameters.AddWithValue("@ExpectedPrice", expectedPrice);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task<int> CountProductBalancesAsync(Guid businessId, Guid productId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT COUNT(*)
            FROM dbo.InventoryBalances balance
            INNER JOIN dbo.Warehouses warehouse
              ON warehouse.BusinessId=balance.BusinessId
             AND warehouse.WarehouseId=balance.WarehouseId
            INNER JOIN dbo.ProductPrices price
              ON price.BusinessId=balance.BusinessId
             AND price.ProductId=balance.ProductId
             AND price.IsActive=1
            WHERE balance.BusinessId=@BusinessId AND balance.ProductId=@ProductId
              AND warehouse.Code IN(N'VEN',N'PED',N'AVE',N'TRA')
              AND balance.QuantityOnHand=0
              AND balance.AverageUnitCost=price.CostBasisAmount
              AND balance.InventoryValue=0;
            """, connection);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@ProductId", productId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task<int> CountBusinessesAsync(Guid tenantId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(
            "SELECT COUNT(*) FROM dbo.Businesses WHERE TenantId=@TenantId;",
            connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task ExecuteAsync(string sql, params SqlParameter[] parameters)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<int> CountDefaultWarehousesAsync(Guid tenantId, Guid businessId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT COUNT(*)
            FROM dbo.Warehouses w
            INNER JOIN dbo.Businesses b ON b.BusinessId=w.BusinessId
            WHERE b.TenantId=@TenantId AND b.BusinessId=@BusinessId
              AND w.Code IN(N'VEN',N'PED',N'AVE',N'TRA') AND w.IsActive=1;
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task<int> CountSiteCostCentersAsync(Guid tenantId, Guid businessId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT COUNT(*)
            FROM dbo.AccountingCostCenters c
            INNER JOIN dbo.Businesses b ON b.TenantId=c.TenantId AND b.BusinessId=@BusinessId
            WHERE b.TenantId=@TenantId AND b.BusinessId=@BusinessId
              AND c.CostCenterId=b.BusinessId AND c.Name=b.Name AND c.IsActive=1;
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task<int> CountOnlineSalesDocumentSeriesAsync(Guid tenantId, Guid businessId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT COUNT(*)
            FROM dbo.DocumentSeries ds
            INNER JOIN dbo.Businesses b ON b.BusinessId=ds.BusinessId
            WHERE b.TenantId=@TenantId AND b.BusinessId=@BusinessId
              AND ds.DocumentType IN(N'SalesInvoice',N'SalesReceipt',N'SalesDebitNote')
              AND ds.DeviceId IS NULL AND ds.SeriesCode=N'00' AND ds.IsActive=1;
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task<int> CountDefaultDocumentSeriesAsync(
        Guid tenantId,
        Guid businessId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT COUNT(*)
            FROM dbo.DocumentSeries series
            INNER JOIN dbo.Businesses business
              ON business.BusinessId=series.BusinessId
            WHERE business.TenantId=@TenantId
              AND series.BusinessId=@BusinessId
              AND series.DeviceId IS NULL
              AND series.SeriesCode=N'00'
              AND series.IsActive=1
              AND series.DocumentType IN(
                N'SalesInvoice',N'SalesReceipt',N'SalesDebitNote',
                N'GoodsReceipt',N'PurchaseOrder',N'SalesReturn',N'PurchaseReturn',
                N'ReceivablePayment',N'PayablePayment',N'StockCount',
                N'InventoryAdjustment',N'WarehouseTransfer',N'ProductConversion',N'Damage');
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task<bool> RoleHasPermissionAsync(
        Guid tenantId,
        string normalizedRoleName,
        string resource)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT COUNT(*)
            FROM dbo.AppRoles roleValue
            INNER JOIN dbo.RolePermissions assignment ON assignment.RoleId=roleValue.RoleId
            INNER JOIN dbo.Permissions permissionValue ON permissionValue.PermissionId=assignment.PermissionId
            WHERE roleValue.TenantId=@TenantId
              AND roleValue.NormalizedName=@RoleName
              AND permissionValue.Resource=@Resource;
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@RoleName", normalizedRoleName);
        command.Parameters.AddWithValue("@Resource", resource);
        return Convert.ToInt32(await command.ExecuteScalarAsync()) == 1;
    }

    private async Task<int> MissingAdministratorPermissionsAsync(Guid tenantId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT COUNT(*)
            FROM dbo.Permissions permissionValue
            WHERE permissionValue.Resource NOT LIKE N'tenants.%'
              AND permissionValue.Resource NOT LIKE N'platform.%'
              AND permissionValue.Resource NOT LIKE N'agents.%'
              AND permissionValue.Resource NOT LIKE N'conversations.%'
              AND permissionValue.Resource NOT LIKE N'leads.%'
              AND permissionValue.Resource NOT LIKE N'campaigns.%'
              AND permissionValue.Resource NOT LIKE N'reservations.%'
              AND permissionValue.Resource NOT LIKE N'restaurant.%'
              AND permissionValue.Resource<>@ScopedOrderRelease
              AND NOT EXISTS(
                SELECT 1
                FROM dbo.AppRoles roleValue
                INNER JOIN dbo.RolePermissions assignment
                  ON assignment.RoleId=roleValue.RoleId
                 AND assignment.PermissionId=permissionValue.PermissionId
                WHERE roleValue.TenantId=@TenantId
                  AND roleValue.NormalizedName=N'ADMINISTRATOR');
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@ScopedOrderRelease", CommercePermissionCodes.OrdersReleaseRecovery);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task<int> AccountantPermissionMismatchAsync(Guid tenantId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            WITH Expected AS
            (
              SELECT PermissionId
              FROM dbo.Permissions
              WHERE Resource LIKE N'accounting.%'
                 OR Resource LIKE N'payroll.%'
                 OR Resource LIKE N'payables.%'
                 OR Resource LIKE N'receivables.%'
                 OR Resource LIKE N'expenses.%'
                 OR Resource LIKE N'commerce.taxation.%'
                 OR Resource LIKE N'fiscal.configuration.%'
                 OR Resource=N'fiscal.manual-support.send'
                 OR Resource IN(
                   N'businesses.read',N'dashboard.read',N'audit_logs.read',N'payments.read',N'payments.confirm_manual',
                   N'parties.read',N'customers.read',N'suppliers.read',N'catalog.read',N'catalog.costs.read',N'products.read',
                   N'inventory.read',N'inventory.costs.read',N'inventory.reasons.manage',
                   N'work-sessions.read',N'work-sessions.differences.read',
                   N'dispatches.read-all',N'dispatches.reports.view',N'dispatches.reports.export',
                   N'sales.reports.read',N'sales.reports.read-all',N'sales.returns.read',N'sales.debit-notes.read',
                   N'service-invoices.read',
                   N'purchasing.goods-receipts.read',N'purchasing.purchase-returns.read')
            ), Actual AS
            (
              SELECT assignment.PermissionId
              FROM dbo.AppRoles roleValue
              INNER JOIN dbo.RolePermissions assignment ON assignment.RoleId=roleValue.RoleId
              WHERE roleValue.TenantId=@TenantId AND roleValue.NormalizedName=N'ACCOUNTANT'
            )
            SELECT
              (SELECT COUNT(*) FROM Expected expectedValue
               WHERE NOT EXISTS(SELECT 1 FROM Actual actualValue
                                WHERE actualValue.PermissionId=expectedValue.PermissionId))
              +
              (SELECT COUNT(*) FROM Actual actualValue
               WHERE NOT EXISTS(SELECT 1 FROM Expected expectedValue
                                WHERE expectedValue.PermissionId=actualValue.PermissionId));
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task<int> TenantAdministratorPermissionCountAsync()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT COUNT(*)
            FROM dbo.Permissions
            WHERE Resource NOT LIKE N'tenants.%'
              AND Resource NOT LIKE N'restaurant.%'
              AND Resource NOT LIKE N'platform.%'
              AND Resource NOT LIKE N'agents.%'
              AND Resource NOT LIKE N'conversations.%'
              AND Resource NOT LIKE N'leads.%'
              AND Resource NOT LIKE N'campaigns.%'
              AND Resource NOT LIKE N'reservations.%'
              AND Resource<>@ScopedOrderRelease;
            """, connection);
        command.Parameters.AddWithValue("@ScopedOrderRelease", CommercePermissionCodes.OrdersReleaseRecovery);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task<int> CountCurrentRenewalOrdersAsync(Guid tenantId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT COUNT(*)
            FROM billing.TenantSubscriptionRenewalOrders renewal
            JOIN billing.TenantSubscriptions subscription
              ON subscription.TenantSubscriptionId=renewal.TenantSubscriptionId
            WHERE subscription.TenantId=@TenantId AND renewal.IsCurrent=1;
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task AddActiveUsersAsync(Guid tenantId, int count)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        for (var index = 0; index < count; index++)
        {
            var value = $"renewal-{Guid.NewGuid():N}";
            await using var command = new SqlCommand("""
                INSERT dbo.AppUsers
                  (UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,
                   FirstName,LastName,EmailConfirmed,IsActive,CreatedAt)
                VALUES(NEWID(),@TenantId,@Value,UPPER(@Value),@Email,UPPER(@Email),
                       N'Prueba',N'Renovación',1,1,SYSUTCDATETIME());
                """, connection);
            command.Parameters.AddWithValue("@TenantId", tenantId);
            command.Parameters.AddWithValue("@Value", value);
            command.Parameters.AddWithValue("@Email", $"{value}@auraly.test");
            await command.ExecuteNonQueryAsync();
        }
    }

    private async Task<int> CountRenewalOrderSideEffectsAsync(Guid tenantId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            SELECT
              (SELECT COUNT(*) FROM dbo.Receivables receivable
               JOIN dbo.Customers customerValue ON customerValue.CustomerId=receivable.CustomerId
               JOIN billing.TenantSubscriptions subscription ON subscription.BillingCustomerId=customerValue.CustomerId
               WHERE subscription.TenantId=@TenantId)
              +
              (SELECT COUNT(*) FROM dbo.PaymentTransactions paymentValue
               JOIN billing.TenantSubscriptions subscription ON subscription.TenantSubscriptionId=paymentValue.SubjectId
               WHERE subscription.TenantId=@TenantId AND paymentValue.SubjectType=N'TenantSubscription');
            """, connection);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task<FiscalVerificationMaterial> ConfigurePlatformBillingFiscalAsync(
        Guid businessId)
    {
        var authorizationId = Guid.NewGuid();
        var issuerId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var documentSeriesId = Guid.NewGuid();
        const string supplierTaxId = "901777333";
        const string authorizationNumber = "18769999999";
        const string technicalVersion = "billing-test-v1";
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            IF NOT EXISTS(
              SELECT 1
              FROM dbo.TenantLegalProfiles profile
              JOIN dbo.Businesses business ON business.TenantId=profile.TenantId
              WHERE business.BusinessId=@BusinessId)
            BEGIN
              INSERT dbo.TenantLegalProfiles(
                TenantId,LegalName,TradeName,Nit,NormalizedNit,VerificationDigit,
                EntityType,IdentificationTypeCode,CountryId,AdministrativeDivisionId,
                CityId,Address,Phone,Email,TaxResponsibilities,PrimaryBusinessId,CreatedAt)
              SELECT business.TenantId,N'Auraly',N'Auraly',@SupplierTaxId,@SupplierTaxId,N'1',
                N'Organization',N'NIT',country.CountryId,division.AdministrativeDivisionId,
                city.CityId,N'Calle 1',N'3000000000',business.Email,N'R-99-PN',
                @BusinessId,SYSDATETIMEOFFSET()
              FROM dbo.Businesses business
              CROSS APPLY(
                SELECT TOP(1) country.CountryId,division.AdministrativeDivisionId,city.CityId
                FROM dbo.Countries country
                JOIN dbo.AdministrativeDivisions division ON division.CountryId=country.CountryId
                JOIN dbo.Cities city ON city.AdministrativeDivisionId=division.AdministrativeDivisionId
                WHERE country.IsActive=1 AND division.IsActive=1 AND city.IsActive=1
                ORDER BY country.CountryId,division.AdministrativeDivisionId,city.CityId) geography
              JOIN dbo.Countries country ON country.CountryId=geography.CountryId
              JOIN dbo.AdministrativeDivisions division
                ON division.AdministrativeDivisionId=geography.AdministrativeDivisionId
              JOIN dbo.Cities city ON city.CityId=geography.CityId
              WHERE business.BusinessId=@BusinessId;
            END;

            IF EXISTS(SELECT 1 FROM dbo.FiscalAuthorizations auth
                      JOIN dbo.FiscalSeries series ON series.FiscalAuthorizationId=auth.FiscalAuthorizationId
                      JOIN dbo.FiscalIssuerConfigurations issuer ON issuer.BusinessId=auth.BusinessId
                      WHERE auth.BusinessId=@BusinessId AND auth.AuthorizationNumber=@AuthorizationNumber
                        AND auth.TechnicalKeyVersion=@Version AND series.IsActive=1 AND issuer.IsActive=1)
                RETURN;

            INSERT dbo.FiscalAuthorizations
              (FiscalAuthorizationId,BusinessId,AuthorizationNumber,SupplierTaxId,
               Environment,QrValidationUrl,TechnicalKeyVersion,ValidFrom,ValidUntil,
               AuthorizedRangeStart,AuthorizedRangeEnd,IsActive,CreatedAt)
            VALUES(@AuthorizationId,@BusinessId,@AuthorizationNumber,@SupplierTaxId,2,
               @Qr,@Version,'2026-01-01','2028-12-31',1,100000,1,SYSDATETIMEOFFSET());
            INSERT dbo.FiscalIssuerConfigurations
              (FiscalIssuerConfigurationId,BusinessId,Version,SupplierTaxId,SupplierCheckDigit,
               LegalName,TradeName,TaxLevelCode,TaxSchemeId,TaxSchemeName,IdentificationTypeCode,
               AddressLine,CityCode,CityName,DepartmentCode,DepartmentName,CountryCode,CountryName,
               SoftwareIdentificationCode,SoftwarePinSecretReference,Environment,TestSetId,
               CertificateProvider,CertificateKeyReference,CertificateThumbprint,DianEndpoint,
               TechnicalAnnexVersion,GeneratorVersion,ValidFrom,IsActive,CreatedAt)
            VALUES(@IssuerId,@BusinessId,1,@SupplierTaxId,N'1',N'Auraly',N'Auraly',
               N'R-99-PN',N'01',N'IVA',N'31',N'Calle 1',N'11001',N'Bogotá',N'11',
               N'Bogotá D.C.',N'CO',N'Colombia',N'auraly-billing-test',N'test',2,
               '11111111-1111-1111-1111-111111111111',N'Test',N'Test',N'TEST',
               N'https://vpfe-hab.dian.gov.co/WcfDianCustomerServices.svc',N'1.9',
               N'Auraly.Tests','2026-01-01',1,SYSDATETIMEOFFSET());
            IF NOT EXISTS(SELECT 1 FROM dbo.DocumentSeries
                          WHERE BusinessId=@BusinessId AND DocumentType=N'ServiceInvoice'
                            AND DeviceId IS NULL AND IsActive=1)
              INSERT dbo.DocumentSeries(
                DocumentSeriesId,BusinessId,DeviceId,DocumentType,Prefix,SeriesCode,
                Padding,RangeStart,RangeEnd,IsOfflineCapable,IsActive,CreatedAt)
              VALUES(@DocumentSeriesId,@BusinessId,NULL,N'ServiceInvoice',N'SVP',N'00',8,
                1,99999999,0,1,SYSDATETIMEOFFSET());
            INSERT dbo.FiscalSeries
              (SeriesId,BusinessId,DeviceId,EmitterKind,FiscalAuthorizationId,
               DocumentType,Prefix,RangeStart,RangeEnd,IsActive,CreatedAt)
            VALUES(@SeriesId,@BusinessId,NULL,N'Server',@AuthorizationId,
               N'SalesInvoice',N'FSV',1,100000,1,SYSDATETIMEOFFSET());
            """, connection);
        command.Parameters.AddWithValue("@AuthorizationId", authorizationId);
        command.Parameters.AddWithValue("@IssuerId", issuerId);
        command.Parameters.AddWithValue("@SeriesId", seriesId);
        command.Parameters.AddWithValue("@DocumentSeriesId", documentSeriesId);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        command.Parameters.AddWithValue("@AuthorizationNumber", authorizationNumber);
        command.Parameters.AddWithValue("@SupplierTaxId", supplierTaxId);
        command.Parameters.AddWithValue("@Qr", ServerSliceFixture.QrValidationUrl);
        command.Parameters.AddWithValue("@Version", technicalVersion);
        await command.ExecuteNonQueryAsync();
        return new(new FiscalTechnicalKey("billing-test-technical-key", technicalVersion),
            supplierTaxId, FiscalEnvironment.Test, ServerSliceFixture.QrValidationUrl);
    }

    private async Task UseCanonicalAuralyBillingBusinessAsync()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            UPDATE billing.PlatformBillingSettings
            SET BillingBusinessId='A0A10000-0000-0000-0000-000000000001',
                UpdatedAt=SYSDATETIMEOFFSET()
            WHERE PlatformBillingSettingId=1;
            """, connection);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private async Task ConfirmPaymentAsync(Guid paymentId, string providerTransactionId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            UPDATE dbo.PaymentTransactions
            SET Status=@Status,ProviderTransactionId=@Provider,ConfirmedAt=SYSUTCDATETIME()
            WHERE PaymentTransactionId=@PaymentId;
            """, connection);
        command.Parameters.AddWithValue("@PaymentId", paymentId);
        command.Parameters.AddWithValue("@Provider", providerTransactionId);
        command.Parameters.AddWithValue("@Status", (int)PaymentTransactionStatus.Confirmed);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private async Task<Guid> CreatePlatformAdministratorAsync()
    {
        var userId = Guid.NewGuid();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand("""
            DECLARE @RoleId UNIQUEIDENTIFIER=(
                SELECT RoleId FROM dbo.AppRoles
                WHERE TenantId=@TenantId AND NormalizedName=N'ADMINISTRATOR');
            IF @RoleId IS NULL
                THROW 51000,N'No existe el administrador canónico de Auraly.',1;
            INSERT dbo.AppUsers(
                UserId,TenantId,Username,NormalizedUsername,Email,NormalizedEmail,
                FirstName,LastName,IsActive,EmailConfirmed,CreatedAt)
            VALUES(
                @UserId,@TenantId,CONCAT(N'platform-',@UserId),
                UPPER(CONCAT(N'platform-',@UserId)),CONCAT(@UserId,N'@auraly.test'),
                UPPER(CONCAT(@UserId,N'@auraly.test')),N'Administrador',N'Auraly',
                1,1,SYSUTCDATETIME());
            INSERT dbo.UserRoles(UserRoleId,UserId,RoleId,BusinessId,AssignedAt)
            VALUES(NEWID(),@UserId,@RoleId,NULL,SYSUTCDATETIME());
            """, connection);
        command.Parameters.AddWithValue("@UserId", userId);
        command.Parameters.AddWithValue("@TenantId", AuralyTenantId);
        await command.ExecuteNonQueryAsync();
        return userId;
    }

    private sealed class FixedFiscalTechnicalKeyProvider(FiscalVerificationMaterial value)
        : IFiscalTechnicalKeyProvider
    {
        public int ResolutionCount { get; private set; }
        public Task<FiscalVerificationMaterial?> ResolveAsync(
            FiscalKeyReference reference, CancellationToken cancellationToken)
        {
            ResolutionCount++;
            return Task.FromResult<FiscalVerificationMaterial?>(value);
        }
    }

    private sealed record BusinessCreatedResponse(Guid BusinessId);

    private sealed record ProvisionedState(
        int Businesses, int Warehouses, int InventoryReasons, int ProductUnits,
        int DefaultCustomers, int AccountingAccounts, int AccountingMappings,
        int OpenAccountingPeriods, int SiteCostCenters, int AccountingVoucherCursors,
        int UnmappedPosPaymentMethods, int Roles, int OnlineSalesDocumentSeries, int UserRoles,
        bool? UserActive, string? PasswordHash, string InvitationStatus);

    private sealed record ProvisionedPrincipals(
        int Users, int FinalConsumers, int OccasionalSuppliers, int Employees, int Parties,
        int ActivePayrollAffiliations);

    private sealed record CommercialSubscriptionState(
        string PlanCode, string BillingPeriod, string Status, int FullUsers,
        int SellerUsers, int PosDevices, int DianDocuments, int PayrollEmployees,
        int UsagePeriods);
}
