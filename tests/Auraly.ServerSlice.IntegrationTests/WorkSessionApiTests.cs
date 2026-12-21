using System.Data;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Auraly.Application.WorkSessions;
using Auraly.Commerce.Accounting.Application;
using Auraly.Commerce.Accounting.Contracts;
using Auraly.Contracts.Receivables;
using Auraly.Contracts.Returns;
using Auraly.Contracts.Sales;
using Auraly.Contracts.WorkSessions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed class WorkSessionApiTests(ServerSliceFixture fixture, ITestOutputHelper output)
{
    [Fact]
    public async Task Payment_method_corrections_require_their_own_permission_before_any_financial_read_or_write()
    {
        using var client=fixture.CreateUserClient(fixture.UserId,WorkSessionPermissionCodes.ReconcileClosures,
            "dispatches.settle","sales.reprint");
        var closure=Guid.NewGuid();
        WorkSessionPaymentCorrection[] corrections=[new("Sale:invoice:1","Transfer",10000,"Soporte verificado",Reference:"TRF-123")];
        using(var validation=await client.PostAsJsonAsync($"/api/commerce/v1/work-sessions/closures/{closure:D}/payment-corrections/validate",corrections))
            Assert.Equal(HttpStatusCode.Forbidden,validation.StatusCode);
        foreach(var request in new[]{
            new ReconcileWorkSessionClosureRequest([new("Cash",0,true,null)],[],null,PaymentCorrections:corrections),
            new ReconcileWorkSessionClosureRequest([new("Cash",0,true,null)],[new("Cash","Transfer",10000)],null)})
        {
            using var message=new HttpRequestMessage(HttpMethod.Post,$"/api/commerce/v1/work-sessions/closures/{closure:D}/reconcile") {Content=JsonContent.Create(request)};
            message.Headers.Add("Idempotency-Key",Guid.NewGuid().ToString("N"));
            using var response=await client.SendAsync(message);Assert.Equal(HttpStatusCode.Forbidden,response.StatusCode);
        }
        using(var dispatch=await client.PutAsJsonAsync($"/api/commerce/v1/dispatches/{Guid.NewGuid():D}/payments/{Guid.NewGuid():D}/correction",
            new Auraly.Contracts.Dispatching.CorrectDispatchPaymentRequest(Guid.NewGuid(),1,"Cash",null,null,null,"Corrección",null)))
            Assert.Equal(HttpStatusCode.Forbidden,dispatch.StatusCode);
        var sale=Guid.NewGuid();
        using(var invoice=await client.GetAsync($"/api/commerce/v1/work-sessions/sales/{sale}/payment-correction"))
            Assert.Equal(HttpStatusCode.Forbidden,invoice.StatusCode);
        using(var invoice=await client.PostAsJsonAsync($"/api/commerce/v1/work-sessions/sales/{sale}/payment-correction",
            new CorrectSalePaymentRequest(Guid.NewGuid(),null!)))
            Assert.Equal(HttpStatusCode.Forbidden,invoice.StatusCode);
        using var scope=fixture.CreateScope();
        var service=scope.ServiceProvider.GetRequiredService<WorkSessionService>();
        using var counter=new InventoryBalanceProcessingTests.CommandCounter(new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog);
        await Assert.ThrowsAsync<WorkSessionForbiddenException>(()=>service.ValidatePaymentCorrectionsAsync(
            new(fixture.UserId,fixture.TenantId,new HashSet<string>{WorkSessionPermissionCodes.ReconcileClosures}),closure,corrections));
        var denied=new WorkSessionIdentity(fixture.UserId,fixture.TenantId,new HashSet<string>{WorkSessionPermissionCodes.ReconcileClosures});
        await Assert.ThrowsAsync<WorkSessionForbiddenException>(()=>service.GetSalePaymentCorrectionAsync(denied,sale));
        await Assert.ThrowsAsync<WorkSessionForbiddenException>(()=>service.CorrectSalePaymentAsync(denied,sale,new(Guid.NewGuid(),null!)));
        var allowed=denied with { Permissions=new HashSet<string>{Auraly.Contracts.Authorization.CommercePermissionCodes.SalesCorrectPaymentMethods} };
        await Assert.ThrowsAsync<WorkSessionValidationException>(()=>service.CorrectSalePaymentAsync(allowed,sale,new(Guid.NewGuid(),null!)));
        Assert.Equal(0,counter.Count);
    }

    [Theory]
    [InlineData(250)]
    [InlineData(10_000)]
    public async Task Closure_charge_pages_filter_before_paging_and_keep_complete_totals_with_two_commands(int size)
    {
        var userId = await CreateUserAsync("closure-charges");
        using var client = fixture.CreateUserClient(userId, WorkSessionPermissionCodes.Read,
            WorkSessionPermissionCodes.Close, WorkSessionPermissionCodes.ReadCashDifferences);
        var session = await OpenAsync(client, new OpenWorkSessionRequest(fixture.BusinessId, CostCenterId: fixture.BusinessId));
        var closure = await CloseAsync(client, session.WorkSessionId, Guid.NewGuid().ToString("N"),
            new CloseWorkSessionRequest(0m, null));
        var charges = Enumerable.Range(0, size).Select(index => new WorkSessionInvoiceCharge(
            Guid.NewGuid(), $"FV-CARGO-{index}", Guid.NewGuid(), Guid.NewGuid(), "DELIVERY", $"Cargo {index}",
            "Proveedor del snapshot", index % 2 == 0 ? 5000m : 1000m, index % 2 == 0 ? 5000m : 0m,
            index % 2 == 0 ? 0m : 1000m, 0m,
            index % 2 == 0 ? [new(1, "Cash", 2000m), new(2, "Transfer", 3000m)] : [])).ToArray();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            Assert.StartsWith("AuralyServerSlice_", connection.Database);
            // Fixture-only frozen evidence. Runtime never rewrites a closure.
            await using var seed = connection.CreateCommand();
            seed.CommandText = """
                UPDATE dbo.WorkSessionClosures SET ReceiptSnapshotJson=
                  JSON_MODIFY(ReceiptSnapshotJson,N'$.invoiceCharges',JSON_QUERY(@Charges))
                WHERE WorkSessionClosureId=@ClosureId;
                """;
            seed.Parameters.AddWithValue("@ClosureId", closure.WorkSessionClosureId);
            seed.Parameters.Add("@Charges", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(charges,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.Equal(1, await seed.ExecuteNonQueryAsync());
        }
        var path = $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}/invoice-charges/page";
        var first = await client.GetFromJsonAsync<WorkSessionInvoiceChargePage>($"{path}?page=1&pageSize=2");
        Assert.NotNull(first);
        Assert.Equal(size, first.TotalItems);
        Assert.Equal(size * 3000m, first.TotalAmount);
        Assert.Equal(size * 2500m, first.ClosureSummary.InvoicedAmount);
        Assert.Equal(size * 500m, first.ClosureSummary.ExpenseAmount);
        Assert.Equal(charges.Take(2).Select(charge => charge.AppliedChargeId), first.Items.Select(charge => charge.AppliedChargeId));
        var filtered = await client.GetFromJsonAsync<WorkSessionInvoiceChargePage>(
            $"{path}?paymentMethodCode=Transfer&page=2&pageSize=2");
        Assert.NotNull(filtered);
        Assert.Equal(size / 2, filtered.TotalItems);
        Assert.Equal(size * 1500m, filtered.TotalAmount);
        Assert.Equal(new[] { charges[4].AppliedChargeId, charges[6].AppliedChargeId },
            filtered.Items.Select(charge => charge.AppliedChargeId));
        Assert.Equal(first.ClosureSummary.InvoicedAmount, filtered.ClosureSummary.InvoicedAmount);
        var transfer = Assert.Single(filtered.ClosureSummary.PaymentMethods, method => method.PaymentMethodCode == "Transfer");
        Assert.Equal(size / 2, transfer.Count);
        Assert.Equal(size * 1500m, transfer.Amount);
        using (var forbidden = fixture.CreateUserClient(userId))
        using (var response = await forbidden.GetAsync(path))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using (var response = await client.GetAsync($"{path}?pageSize=101"))
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using (var response = await client.GetAsync($"/api/commerce/v1/work-sessions/closures/{Guid.NewGuid():D}/invoice-charges/page"))
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);

        using var scope = fixture.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<WorkSessionService>();
        var identity = new WorkSessionIdentity(userId, fixture.TenantId,
            new HashSet<string> { WorkSessionPermissionCodes.ReadCashDifferences }, fixture.BusinessId);
        var database = new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog;
        var times = new List<double>();
        for (var sample = 0; sample <= 20; sample++)
        {
            using var count = new InventoryBalanceProcessingTests.CommandCounter(database);
            var timer = Stopwatch.StartNew();
            var result = await service.ListClosureInvoiceChargesAsync(identity, closure.WorkSessionClosureId,
                sample % 2 == 0 ? null : "Transfer", 2, 50);
            timer.Stop();
            Assert.Equal(2, count.Count);
            Assert.Equal(50, result.Items.Count);
            Assert.Equal(size, result.ClosureSummary.Count);
            if (sample > 0) times.Add(timer.Elapsed.TotalMilliseconds);
        }
        var ordered = times.Order().ToArray();
        var p95 = ordered[(int)Math.Ceiling(ordered.Length * .95) - 1];
        Console.WriteLine($"Cargos del cierre, {size} cargos: p95 {p95:F1} ms, 2 SQL y 50 filas, 20 muestras.");
        Assert.True(p95 < 2000, $"Cargos de cierre: p95 {p95:F1} ms supera dos segundos.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refund_verification_uses_its_session_when_the_same_user_has_overlapping_sessions(bool backdated)
    {
        var userId = await CreateUserAsync("refund-session-scope");
        using var client = fixture.CreateUserClient(userId, SalesReturnPermissionCodes.Create,
            WorkSessionPermissionCodes.Read, WorkSessionPermissionCodes.Close,
            WorkSessionPermissionCodes.ReadCashDifferences);
        var web = await OpenAsync(client, new OpenWorkSessionRequest(fixture.BusinessId, null, null, CostCenterId: fixture.BusinessId));
        var deviceSessionId = Guid.NewGuid();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var seed = connection.CreateCommand();
            seed.CommandText = """
                INSERT dbo.WorkSessions(WorkSessionId,TenantId,BusinessId,UserId,DeviceId,
                  OpenedAt,LastActivityAt,Status)
                SELECT @SessionId,TenantId,BusinessId,UserId,@DeviceId,OpenedAt,LastActivityAt,N'Open'
                FROM dbo.WorkSessions WHERE WorkSessionId=@WebSessionId;
                """;
            seed.Parameters.AddWithValue("@SessionId", deviceSessionId);
            seed.Parameters.AddWithValue("@DeviceId", fixture.DeviceId);
            seed.Parameters.AddWithValue("@WebSessionId", web.WorkSessionId);
            Assert.Equal(1, await seed.ExecuteNonQueryAsync());
        }
        var sale = fixture.WithHistoricalSaleUblSnapshot(fixture.CreateValidRequest(backdated ? 9588 : 9587));
        using (var pos = fixture.CreateClient())
        using (var upload = fixture.CreateUploadMessage(sale))
        using (var uploaded = await pos.SendAsync(upload))
            Assert.True(uploaded.IsSuccessStatusCode, await uploaded.Content.ReadAsStringAsync());
        var returned = new ConfirmSalesReturnRequest(Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId,
            sale.DocumentId, DateTimeOffset.UtcNow.AddHours(backdated ? -1 : 0), ReturnEconomicResolutions.Refund, "Cash",
            "Reintegro en la sesión web", [new(1, 1m, ReturnInventoryDispositions.Sellable)],
            web.WorkSessionId, ReasonCode: "Other");
        using (var confirmation = new HttpRequestMessage(HttpMethod.Post, "/api/commerce/v1/sales-returns/confirm")
               { Content = JsonContent.Create(returned) })
        {
            confirmation.Headers.Add("Idempotency-Key", returned.ReturnId.ToString("D"));
            using var accepted = await client.SendAsync(confirmation);
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        }
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var processed = connection.CreateCommand();
            processed.CommandText = "SELECT Status FROM dbo.SalesReturns WHERE ReturnId=@ReturnId";
            processed.Parameters.AddWithValue("@ReturnId", returned.ReturnId);
            Assert.Equal("Processed", await processed.ExecuteScalarAsync());
        }
        var deviceClosure = await CloseAsync(client, deviceSessionId, Guid.NewGuid().ToString("N"),
            new CloseWorkSessionRequest(0m, null));
        var webClosure = await CloseAsync(client, web.WorkSessionId, Guid.NewGuid().ToString("N"),
            new CloseWorkSessionRequest(0m, null));

        var devicePage = await client.GetFromJsonAsync<WorkSessionPaymentVerificationPage>(
            $"/api/commerce/v1/work-sessions/closures/{deviceClosure.WorkSessionClosureId:D}/payment-verifications/page");
        Assert.NotNull(devicePage);
        Assert.DoesNotContain(devicePage.Items, item => item.SourceId == returned.ReturnId);
        Assert.Empty(devicePage.Groups);
        var webPage = await client.GetFromJsonAsync<WorkSessionPaymentVerificationPage>(
            $"/api/commerce/v1/work-sessions/closures/{webClosure.WorkSessionClosureId:D}/payment-verifications/page");
        var refund = Assert.Single(webPage!.Items, item => item.SourceId == returned.ReturnId);
        Assert.Equal("Refund", refund.MovementType);
        Assert.Equal(-11_900m, refund.Amount);
        Assert.Equal(webClosure.PaymentTotals.Single(item => item.PaymentMethodCode == "Cash").NetAmount,
            webPage.Items.Sum(item => item.Amount));
    }

    [Fact]
    public async Task Reconciliation_rejects_an_oversized_verification_key_before_loading_the_closure()
    {
        using var client = fixture.CreateAdminClient(WorkSessionPermissionCodes.ReconcileClosures, Auraly.Contracts.Authorization.CommercePermissionCodes.SalesCorrectPaymentMethods);
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"/api/commerce/v1/work-sessions/closures/{Guid.NewGuid():D}/reconcile")
        {
            Content = JsonContent.Create(new ReconcileWorkSessionClosureRequest(
                [new ReconcileWorkSessionClosureLine("Cash", 0m, true, null)], [], null,
                [new WorkSessionPaymentVerificationDecision(new string('x', 201), "Verified")]))
        };
        request.Headers.Add("Idempotency-Key", $"invalid-key-{Guid.NewGuid():N}");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("La verificación individual de pagos no es válida.",
            await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Opening_or_resuming_the_own_session_is_a_system_action_without_a_permission()
    {
        var userId = await CreateUserAsync("work-session-concurrent");
        using var firstClient = fixture.CreateUserClient(userId);
        using var secondClient = fixture.CreateUserClient(userId);
        var command = new OpenWorkSessionRequest(
            fixture.BusinessId,
            fixture.WarehouseId,
            null, CostCenterId: fixture.BusinessId);

        var requests = await Task.WhenAll(
            OpenAsync(firstClient, command),
            OpenAsync(secondClient, command));

        Assert.Equal(requests[0].WorkSessionId, requests[1].WorkSessionId);
        Assert.Equal(1, await CountOpenSessionsAsync(userId));
    }

    [Fact]
    public async Task Changing_document_warehouse_does_not_change_the_web_work_session()
    {
        var userId = await CreateUserAsync("work-session-context-switch");
        var otherWarehouseId = Guid.NewGuid();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT dbo.Warehouses
                  (WarehouseId,BusinessId,Code,Name,AllowNegativeStockSales,IsActive,CreatedAt)
                VALUES
                  (@WarehouseId,@BusinessId,@Code,N'Bodega cambio de contexto',0,1,SYSDATETIMEOFFSET());
                """;
            insert.Parameters.AddWithValue("@WarehouseId", otherWarehouseId);
            insert.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            insert.Parameters.AddWithValue("@Code", $"CTX-{otherWarehouseId:N}"[..16]);
            await insert.ExecuteNonQueryAsync();
        }
        using var client = fixture.CreateUserClient(
            userId,
            WorkSessionPermissionCodes.Read);

        var first = await OpenAsync(client, new OpenWorkSessionRequest(
            fixture.BusinessId, fixture.WarehouseId, null, CostCenterId: fixture.BusinessId));
        var resumed = await OpenAsync(client, new OpenWorkSessionRequest(
            fixture.BusinessId, otherWarehouseId, Guid.NewGuid(), CostCenterId: fixture.BusinessId));

        Assert.Equal(first.WorkSessionId, resumed.WorkSessionId);
        Assert.Null(resumed.WarehouseId);
        Assert.Null(resumed.DeviceId);
        Assert.Equal(1, await CountOpenSessionsAsync(userId));
        await using var verifyConnection = new SqlConnection(fixture.ConnectionString);
        await verifyConnection.OpenAsync();
        await using var verify = verifyConnection.CreateCommand();
        verify.CommandText = """
            SELECT s.Status,COUNT(c.WorkSessionClosureId)
            FROM dbo.WorkSessions s
            LEFT JOIN dbo.WorkSessionClosures c ON c.WorkSessionId=s.WorkSessionId
            WHERE s.WorkSessionId=@WorkSessionId
            GROUP BY s.Status;
            """;
        verify.Parameters.AddWithValue("@WorkSessionId", first.WorkSessionId);
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("Open", reader.GetString(0));
        Assert.Equal(0, reader.GetInt32(1));
    }

    [Fact]
    public async Task Pos_rejects_an_administratively_selected_tenant_that_the_user_does_not_own()
    {
        var userId = await CreateUserAsync("work-session-platform-context");
        var activeTenantId = Guid.NewGuid();
        var activeBusinessId = Guid.NewGuid();
        var activeWarehouseId = Guid.NewGuid();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var insert = connection.CreateCommand();
            insert.CommandText = """
                INSERT dbo.Tenants(TenantId,TenantKey,Name,Email,IsActive)
                VALUES(@TenantId,@TenantKey,N'Tenant operativo',@Email,1);
                INSERT dbo.Businesses
                  (BusinessId,TenantId,Name,Description,Address,Phone,Email,Website,IsActive)
                VALUES
                  (@BusinessId,@TenantId,N'Sede operativa',N'',N'',N'',@BusinessEmail,N'',1);
                INSERT dbo.Warehouses
                  (WarehouseId,BusinessId,Code,Name,AllowNegativeStockSales,IsActive,CreatedAt)
                VALUES
                  (@WarehouseId,@BusinessId,N'PRINCIPAL',N'Bodega operativa',0,1,SYSDATETIMEOFFSET());
                """;
            insert.Parameters.AddWithValue("@TenantId", activeTenantId);
            insert.Parameters.AddWithValue("@TenantKey", $"@platform-{activeTenantId:N}");
            insert.Parameters.AddWithValue("@Email", $"platform-{activeTenantId:N}@test.local");
            insert.Parameters.AddWithValue("@BusinessEmail", $"business-{activeBusinessId:N}@test.local");
            insert.Parameters.AddWithValue("@BusinessId", activeBusinessId);
            insert.Parameters.AddWithValue("@WarehouseId", activeWarehouseId);
            await insert.ExecuteNonQueryAsync();

            await using var invalidSession = connection.CreateCommand();
            invalidSession.CommandText = """
                INSERT dbo.WorkSessions
                  (WorkSessionId,TenantId,BusinessId,WarehouseId,UserId,DeviceId,
                   OpenedAt,LastActivityAt,Status)
                VALUES
                  (NEWID(),@TenantId,@BusinessId,@WarehouseId,@UserId,NULL,
                   SYSDATETIMEOFFSET(),SYSDATETIMEOFFSET(),N'Open');
                """;
            invalidSession.Parameters.AddWithValue("@TenantId", activeTenantId);
            invalidSession.Parameters.AddWithValue("@BusinessId", activeBusinessId);
            invalidSession.Parameters.AddWithValue("@WarehouseId", activeWarehouseId);
            invalidSession.Parameters.AddWithValue("@UserId", userId);
            var constraint = await Assert.ThrowsAsync<SqlException>(
                () => invalidSession.ExecuteNonQueryAsync());
            Assert.Contains("FK_WorkSessions_UserTenant", constraint.Message,
                StringComparison.Ordinal);
        }
        using var client = fixture.CreateUserClient(
            userId,
            WorkSessionPermissionCodes.Read);
        client.DefaultRequestHeaders.Add("X-Tenant-Id", activeTenantId.ToString("D"));

        using var response = await client.GetAsync(
            "/api/commerce/v1/work-sessions/current");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(
            "no puede trabajar en el tenant o negocio seleccionado",
            await response.Content.ReadAsStringAsync(),
            StringComparison.OrdinalIgnoreCase);

        using var openResponse = await client.PostAsJsonAsync(
            "/api/commerce/v1/work-sessions/current",
            new OpenWorkSessionRequest(activeBusinessId, activeWarehouseId, null));
        Assert.Equal(HttpStatusCode.Forbidden, openResponse.StatusCode);
        Assert.Equal(0, await CountOpenSessionsAsync(userId));

        client.DefaultRequestHeaders.Remove("X-Tenant-Id");
        client.DefaultRequestHeaders.Add("X-Tenant-Id", fixture.TenantId.ToString("D"));
        var ownTenantSession = await OpenAsync(client, new OpenWorkSessionRequest(
            fixture.BusinessId, fixture.WarehouseId, null, CostCenterId: fixture.BusinessId));
        Assert.Equal(fixture.TenantId, ownTenantSession.TenantId);
        Assert.Equal(1, await CountOpenSessionsAsync(userId));
    }

    [Fact]
    public async Task Enrolled_device_registers_the_exact_local_id_separately_from_web()
    {
        var userId = await CreateUserAsync("work-session-device-attach");
        using var client = fixture.CreateUserClient(
            userId,
            WorkSessionPermissionCodes.Read);

        var openedOnline = await OpenAsync(client, new OpenWorkSessionRequest(
            fixture.BusinessId, fixture.WarehouseId, null, CostCenterId: fixture.BusinessId));
        var localId = Guid.NewGuid();
        var openedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        using var deviceClient = fixture.CreateClient();
        using var firstRegistration = CreateDeviceOpenRequest(
            fixture.DeviceId, ServerSliceFixture.DeviceSecret,
            new RegisterDeviceWorkSessionRequest(
                userId, localId, fixture.BusinessId, openedAt, CostCenterId: fixture.BusinessId));
        using var firstResponse = await deviceClient.SendAsync(firstRegistration);
        firstResponse.EnsureSuccessStatusCode();
        var registered = await firstResponse.Content.ReadFromJsonAsync<WorkSessionView>();

        using var replayRegistration = CreateDeviceOpenRequest(
            fixture.DeviceId, ServerSliceFixture.DeviceSecret,
            new RegisterDeviceWorkSessionRequest(
                userId, localId, fixture.BusinessId, openedAt, CostCenterId: fixture.BusinessId));
        using var replayResponse = await deviceClient.SendAsync(replayRegistration);
        replayResponse.EnsureSuccessStatusCode();
        var replay = await replayResponse.Content.ReadFromJsonAsync<WorkSessionView>();

        Assert.NotNull(registered);
        Assert.Equal(localId, registered.WorkSessionId);
        Assert.Equal(localId, replay!.WorkSessionId);
        Assert.NotEqual(openedOnline.WorkSessionId, registered.WorkSessionId);
        Assert.Equal(fixture.DeviceId, registered.DeviceId);
        Assert.Null(registered.WarehouseId);
        Assert.Equal(2, await CountOpenSessionsAsync(userId));
    }

    [Fact]
    public async Task Web_work_session_rejects_an_out_of_scope_business_and_ignores_device_input()
    {
        var userId = await CreateUserAsync("work-session-scope");
        using var client = fixture.CreateUserClient(
            userId);

        using (var otherBusiness = await client.PostAsJsonAsync(
                   "/api/commerce/v1/work-sessions/current",
                   new OpenWorkSessionRequest(
                       Guid.NewGuid(), fixture.WarehouseId, null)))
            Assert.Equal(HttpStatusCode.Forbidden, otherBusiness.StatusCode);

        var opened = await OpenAsync(client, new OpenWorkSessionRequest(
            fixture.BusinessId, fixture.WarehouseId, Guid.NewGuid(), CostCenterId: fixture.BusinessId));
        Assert.Null(opened.DeviceId);
        Assert.Null(opened.WarehouseId);
        Assert.Equal(1, await CountOpenSessionsAsync(userId));
    }

    [Fact]
    public async Task Closure_totals_are_isolated_by_cashier_work_session()
    {
        var firstUserId = await CreateUserAsync("work-session-isolation-first");
        var secondUserId = await CreateUserAsync("work-session-isolation-second");
        using var firstClient = fixture.CreateUserClient(
            firstUserId,
            WorkSessionPermissionCodes.Read,
            WorkSessionPermissionCodes.Close);
        using var secondClient = fixture.CreateUserClient(
            secondUserId,
            WorkSessionPermissionCodes.Read,
            WorkSessionPermissionCodes.Close);
        var command = new OpenWorkSessionRequest(
            fixture.BusinessId,
            fixture.WarehouseId,
            null, CostCenterId: fixture.BusinessId);
        var first = await OpenAsync(firstClient, command);
        var second = await OpenAsync(secondClient, command);
        await InsertMovementsAsync(first.WorkSessionId, firstUserId);
        await InsertMovementsAsync(second.WorkSessionId, secondUserId);

        var firstPreview = await firstClient.GetFromJsonAsync<WorkSessionClosurePreviewView>(
            $"/api/commerce/v1/work-sessions/{first.WorkSessionId:D}/closure-preview");
        var secondPreview = await secondClient.GetFromJsonAsync<WorkSessionClosurePreviewView>(
            $"/api/commerce/v1/work-sessions/{second.WorkSessionId:D}/closure-preview");

        Assert.NotNull(firstPreview);
        Assert.NotNull(secondPreview);
        Assert.Equal(160_000m, firstPreview.TotalOther);
        Assert.Equal(160_000m, secondPreview.TotalOther);
        Assert.Equal(80_000m, firstPreview.ExpectedCash);
        Assert.Equal(80_000m, secondPreview.ExpectedCash);
        foreach (var preview in new[] { firstPreview, secondPreview })
        {
            var cash = Assert.Single(preview.PaymentTotals,
                value => value.PaymentMethodCode == "Cash");
            Assert.Equal(100_000m, cash.CashEntryAmount);
            Assert.Equal(20_000m, cash.CashExitAmount);
            Assert.Equal(cash.CashEntryAmount,
                preview.CashMovements!
                    .Where(value => value.Direction == CashMovementDirections.In)
                    .Sum(value => value.Amount));
            Assert.Equal(cash.CashExitAmount,
                preview.CashMovements!
                    .Where(value => value.Direction == CashMovementDirections.Out)
                    .Sum(value => value.Amount));
        }
    }

    [Fact]
    public async Task Closure_preview_counts_sales_without_transferring_empty_charge_snapshots()
    {
        var userId = await CreateUserAsync("closure-empty-charges");
        using var client = fixture.CreateUserClient(userId, WorkSessionPermissionCodes.Read,
            WorkSessionPermissionCodes.Close);
        var opened = await OpenAsync(client, new OpenWorkSessionRequest(
            fixture.BusinessId, fixture.WarehouseId, CostCenterId: fixture.BusinessId));
        using var scope = fixture.CreateScope();
        var sessions = scope.ServiceProvider.GetRequiredService<WorkSessionService>();
        var identity = new WorkSessionIdentity(userId, fixture.TenantId,
            new HashSet<string> { WorkSessionPermissionCodes.Read, WorkSessionPermissionCodes.Close }, fixture.BusinessId);
        var database = new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog;

        async Task<(WorkSessionClosurePreviewView Preview, long Bytes)> ReadPreviewAsync()
        {
            SqlConnection? measuredConnection = null;
            using var counter = new InventoryBalanceProcessingTests.CommandCounter(database, beforeExecute: command =>
            {
                if (!command.CommandText.StartsWith("DECLARE @ManualDirect", StringComparison.Ordinal)) return;
                measuredConnection = command.Connection!;
                measuredConnection.StatisticsEnabled = true;
                measuredConnection.ResetStatistics();
            });
            var preview = await sessions.PreviewClosureAsync(identity, opened.WorkSessionId);
            Assert.Equal(2, counter.Count);
            Assert.NotNull(measuredConnection);
            return (preview, (long)measuredConnection.RetrieveStatistics()["BytesReceived"]!);
        }

        var (before, beforeBytes) = await ReadPreviewAsync();
        var sale = fixture.CreateUniqueValidRequest() with
        {
            WorkSessionId = opened.WorkSessionId,
            SoldByUserId = userId,
            Charges = []
        };
        using var pos = fixture.CreateClient();
        using var message = fixture.CreateUploadMessage(sale);
        using var upload = await pos.SendAsync(message);
        Assert.True(upload.IsSuccessStatusCode, await upload.Content.ReadAsStringAsync());

        var (after, afterBytes) = await ReadPreviewAsync();
        Assert.Equal(before.SalesCount + 1, after.SalesCount);
        Assert.Equal(before.ExpectedCash + sale.CommercialSnapshot.PayableAmount, after.ExpectedCash);
        Assert.Empty(after.InvoiceCharges!);
        var payloadSize = System.Text.Encoding.Unicode.GetByteCount(PosSaleContractSerializer.Serialize(sale));
        Assert.True(afterBytes - beforeBytes < payloadSize / 2,
            $"El turno con un comprobante sin cargos transfirió {afterBytes - beforeBytes} bytes adicionales. El snapshot tiene {payloadSize} bytes.");
    }

    [Fact]
    public async Task Closure_preview_reports_every_configured_payment_method_without_mixing_amounts()
    {
        var userId = await CreateUserAsync("work-session-empty-count");
        using var client = fixture.CreateUserClient(
            userId,
            WorkSessionPermissionCodes.Read,
            WorkSessionPermissionCodes.Close);
        var opened = await OpenAsync(client, new OpenWorkSessionRequest(
            fixture.BusinessId,
            fixture.WarehouseId,
            null, CostCenterId: fixture.BusinessId));

        using var response = await client.GetAsync(
            $"/api/commerce/v1/work-sessions/{opened.WorkSessionId:D}/closure-preview");
        Assert.True(response.IsSuccessStatusCode,
            $"Closure preview failed with {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        var preview = await response.Content.ReadFromJsonAsync<WorkSessionClosurePreviewView>();

        Assert.NotNull(preview);
        var totals = preview.PaymentTotals.ToDictionary(
            value => value.PaymentMethodCode,
            StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Cash", totals.Keys);
        Assert.Contains("Card", totals.Keys);
        Assert.Contains("Transfer", totals.Keys);
        Assert.Equal(3, totals.Values.Count(value => value.RequiresCount));
        Assert.DoesNotContain("BankTransfer", totals.Keys);
        Assert.DoesNotContain("Deposit", totals.Keys);
        Assert.All(totals.Values, value => Assert.Equal(0m, value.NetAmount));
        Assert.Equal(0, preview.SalesCount);
        Assert.Equal(0, preview.CreditSalesCount);
        Assert.Equal(0m, preview.CreditSalesAmount);
        Assert.Equal(0, preview.ReturnCount);

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            WITH SourceMethods AS
            (
              SELECT Code FROM reference.Options
              WHERE CatalogCode=N'payment-method' AND IsActive=1
            )
            SELECT source.Code FROM SourceMethods source
            LEFT JOIN worksessions.CashClosurePaymentMethodMappings mapping
              ON mapping.PaymentMethodCode=source.Code
            LEFT JOIN reference.Options closureMethod
              ON closureMethod.CatalogCode=N'cash-closure-method'
             AND closureMethod.Code=mapping.ClosureMethodCode
             AND closureMethod.IsActive=1
            WHERE mapping.PaymentMethodCode IS NULL
               OR (mapping.RequiresCount=1 AND closureMethod.OptionId IS NULL);
            """;
        var unmapped = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) unmapped.Add(reader.GetString(0));
        Assert.Empty(unmapped);
    }

    [Fact]
    public async Task Transfer_receivable_is_counted_once_at_closure()
    {
        var userId = await CreateUserAsync("work-session-transfer");
        using var client = fixture.CreateUserClient(userId,
            WorkSessionPermissionCodes.Read, WorkSessionPermissionCodes.Close,
            WorkSessionPermissionCodes.ReadCashDifferences);
        var opened = await OpenAsync(client, new OpenWorkSessionRequest(
            fixture.BusinessId, fixture.WarehouseId, null, CostCenterId: fixture.BusinessId));
        var customerId = await CreateCustomerAsync(userId, "Cliente transferencia");
        var paymentId = Guid.NewGuid();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DECLARE @SeriesId uniqueidentifier;
                SELECT TOP(1) @SeriesId=DocumentSeriesId FROM dbo.DocumentSeries
                WHERE BusinessId=@BusinessId AND DocumentType=N'ReceivablePayment'
                  AND DeviceId IS NULL AND IsActive=1;
                IF @SeriesId IS NULL
                BEGIN
                  SET @SeriesId=NEWID();
                  INSERT dbo.DocumentSeries(DocumentSeriesId,BusinessId,DeviceId,
                    DocumentType,Prefix,SeriesCode,Padding,RangeStart,RangeEnd,
                    IsOfflineCapable,IsActive,CreatedAt)
                  VALUES(@SeriesId,@BusinessId,NULL,N'ReceivablePayment',N'RCC',N'00',
                    8,1,99999999,0,1,SYSDATETIMEOFFSET());
                END;
                INSERT dbo.CustomerPayments(PaymentId,BusinessId,CustomerId,
                  WorkSessionId,DocumentSeriesId,DocumentNumber,DocumentPrefix,
                  DocumentSeriesCode,DocumentConsecutive,IdempotencyKey,PayloadHash,
                  PaidAt,CurrencyCode,TotalAmount,Status,ConfirmedByUserId,AcceptedAt)
                VALUES(@PaymentId,@BusinessId,@CustomerId,@WorkSessionId,@SeriesId,
                  @DocumentNumber,N'RCC',N'00',@Consecutive,@IdempotencyKey,
                  CONVERT(binary(32),0),SYSDATETIMEOFFSET(),N'COP',12345.67,
                  N'Accepted',@UserId,SYSDATETIMEOFFSET());
                INSERT dbo.CustomerPaymentTenders(PaymentId,LineNumber,MethodCode,Amount)
                VALUES(@PaymentId,1,N'Transfer',12345.67);
                """;
            command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            command.Parameters.AddWithValue("@CustomerId", customerId);
            command.Parameters.AddWithValue("@WorkSessionId", opened.WorkSessionId);
            command.Parameters.AddWithValue("@PaymentId", paymentId);
            command.Parameters.AddWithValue("@DocumentNumber", $"RCC-TEST-{paymentId:N}"[..20]);
            command.Parameters.AddWithValue("@Consecutive", (long)BitConverter.ToUInt32(paymentId.ToByteArray(), 0) + 1);
            command.Parameters.AddWithValue("@IdempotencyKey", $"transfer-{paymentId:N}");
            command.Parameters.AddWithValue("@UserId", userId);
            await command.ExecuteNonQueryAsync();
        }

        var preview = await client.GetFromJsonAsync<WorkSessionClosurePreviewView>(
            $"/api/commerce/v1/work-sessions/{opened.WorkSessionId:D}/closure-preview");
        Assert.NotNull(preview);
        Assert.DoesNotContain(preview.PaymentTotals,
            value => value.PaymentMethodCode == "BankTransfer");
        Assert.Equal(12345.67m, preview.PaymentTotals.Single(value =>
            value.PaymentMethodCode == "Transfer").NetAmount);

        var closure = await CloseAsync(client, opened.WorkSessionId,
            $"close-{Guid.NewGuid():N}", new CloseWorkSessionRequest(0m, null,
                PaymentCounts: [new("Cash", 0m), new("Card", 0m),
                    new("Transfer", 12345.67m)]));
        var transfer = Assert.Single(closure.PaymentTotals,
            value => value.PaymentMethodCode == "Transfer");
        Assert.Equal(12345.67m, transfer.NetAmount);
        Assert.Equal(0m, transfer.Difference);

        var from = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1));
        var to = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1));
        using var listResponse = await client.GetAsync(
            $"/api/commerce/v1/work-sessions/closures?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");
        Assert.True(listResponse.IsSuccessStatusCode, await listResponse.Content.ReadAsStringAsync());
        var page = await listResponse.Content.ReadFromJsonAsync<WorkSessionClosurePage>();
        var listed = Assert.Single(page!.Items,
            item => item.WorkSessionClosureId == closure.WorkSessionClosureId);
        Assert.DoesNotContain(listed.PaymentTotals,
            item => item.PaymentMethodCode == "BankTransfer");
        var canonical = Assert.Single(listed.PaymentTotals,
            item => item.PaymentMethodCode == "Transfer");
        Assert.Equal(12345.67m, canonical.NetAmount);
        Assert.Equal(12345.67m, canonical.CountedAmount);
        Assert.Equal(0m, canonical.Difference);
    }

    [Fact]
    public async Task Closure_freezes_credit_customers_and_renders_the_current_receipt()
    {
        var userId = await CreateUserAsync("work-session-credit-detail");
        using var client = fixture.CreateUserClient(
            userId,
            WorkSessionPermissionCodes.Read,
            WorkSessionPermissionCodes.Close,
            WorkSessionPermissionCodes.ReadCashDifferences);
        var opened = await OpenAsync(client, new OpenWorkSessionRequest(
            fixture.BusinessId, fixture.WarehouseId, null, CostCenterId: fixture.BusinessId));
        var customerId = await CreateCustomerAsync(userId, "Cliente cartera exacta");
        await InsertCreditSaleAsync(
            opened.WorkSessionId, userId, customerId, "CVI-CARTERA-1", 25_000m);

        var preview = await client.GetFromJsonAsync<WorkSessionClosurePreviewView>(
            $"/api/commerce/v1/work-sessions/{opened.WorkSessionId:D}/closure-preview");
        Assert.NotNull(preview);
        Assert.Equal(1, preview.CreditSalesCount);
        Assert.Equal(25_000m, preview.CreditSalesAmount);
        var previewCredit = Assert.Single(preview.CreditSales!);
        Assert.Equal("Cliente cartera exacta", previewCredit.CustomerName);
        Assert.Equal("CVI-CARTERA-1", previewCredit.DocumentNumber);
        Assert.Equal(preview.CreditSalesAmount, preview.CreditSales!.Sum(item => item.Amount));

        var closure = await CloseAsync(
            client,
            opened.WorkSessionId,
            $"close-{Guid.NewGuid():N}",
            new CloseWorkSessionRequest(0m, "Cierre con cartera", PaymentCounts:
            [
                new WorkSessionPaymentCount("Cash", 0m),
                new WorkSessionPaymentCount("Card", 0m),
                new WorkSessionPaymentCount("Transfer", 0m)
            ]));
        Assert.Equal(7, closure.ReceiptTemplateVersion);
        Assert.Equal(closure.CreditSalesAmount, closure.CreditSales!.Sum(item => item.Amount));

        var verificationItems = await client.GetFromJsonAsync<WorkSessionPaymentVerificationItem[]>(
            $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}/payment-verifications");
        var creditVerification = Assert.Single(verificationItems!, item =>
            item.PaymentMethodCode == "Credit" && item.MovementType == "CreditSale");
        Assert.Equal("CVI-CARTERA-1", creditVerification.DocumentNumber);
        Assert.Equal(25_000m, creditVerification.Amount);
        Assert.Equal("Cliente cartera exacta", creditVerification.CustomerName);

        using var receiptResponse = await client.PostAsJsonAsync(
            $"/api/commerce/v1/work-sessions/{opened.WorkSessionId:D}/closure-receipt",
            new WorkSessionClosureReceiptRequest("Comercializadora Uno"));
        receiptResponse.EnsureSuccessStatusCode();
        var receipt = await receiptResponse.Content
            .ReadFromJsonAsync<WorkSessionClosureReceiptView>();
        Assert.NotNull(receipt);
        Assert.Contains("data-auraly-report-version=\"7\"", receipt.Html);
        Assert.Contains("Cliente cartera exacta", receipt.Html);
        Assert.Contains("CVI-CARTERA-1", receipt.Html);
        Assert.Contains("Total cartera", receipt.Html);
    }

    [Fact]
    public async Task Closure_uses_accepted_cash_documents_while_async_projections_are_pending()
    {
        var userId = await CreateUserAsync("work-session-accepted-cash");
        using var client = fixture.CreateUserClient(
            userId,
            WorkSessionPermissionCodes.Read,
            WorkSessionPermissionCodes.Close,
            WorkSessionPermissionCodes.ManageCash,
            WorkSessionPermissionCodes.ReadCashDifferences);
        var opened = await OpenAsync(client, new OpenWorkSessionRequest(
            fixture.BusinessId, fixture.WarehouseId, null, CostCenterId: fixture.BusinessId));

        fixture.PauseDocumentProcessing();
        try
        {
            var reasons = await client.GetFromJsonAsync<CashMovementReasonView[]>(
                $"/api/commerce/v1/work-sessions/cash-reasons?businessId={fixture.BusinessId:D}&direction=In");
            var reason = Assert.Single(reasons!, value => value.Code == "OTHER_INCOME");
            var documentId = Guid.NewGuid();
            using var movement = new HttpRequestMessage(
                HttpMethod.Post,
                $"/api/commerce/v1/work-sessions/{opened.WorkSessionId:D}/cash-movements")
            {
                Content = JsonContent.Create(new ConfirmCashMovementRequest(
                    documentId,
                    fixture.BusinessId,
                    opened.WorkSessionId,
                    reason.ReasonId,
                    35_000m,
                    DateTimeOffset.UtcNow,
                    "Ingreso pendiente de proyección",
                    "Observación guardada del movimiento",
                    fixture.BusinessId))
            };
            movement.Headers.Add("Idempotency-Key", $"cash-{documentId:N}");
            using var accepted = await client.SendAsync(movement);
            Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);

            using var previewResponse = await client.GetAsync(
                $"/api/commerce/v1/work-sessions/{opened.WorkSessionId:D}/closure-preview");
            previewResponse.EnsureSuccessStatusCode();
            var preview = await previewResponse.Content
                .ReadFromJsonAsync<WorkSessionClosurePreviewView>();
            Assert.NotNull(preview);
            Assert.Equal(35_000m, preview.TotalOther);
            Assert.Equal(35_000m, preview.ExpectedCash);
            var previewCash = Assert.Single(preview.PaymentTotals,
                value => value.PaymentMethodCode == "Cash");
            Assert.Equal(35_000m, previewCash.CashEntryAmount);
            Assert.Equal(0m, previewCash.CashExitAmount);
            var previewMovement = Assert.Single(preview.CashMovements!);
            Assert.Equal(documentId, previewMovement.DocumentId);
            Assert.Equal("Ingreso pendiente de proyección", previewMovement.Reference);
            Assert.Equal(35_000m, previewMovement.Amount);

            var closure = await CloseAsync(
                client,
                opened.WorkSessionId,
                $"close-{Guid.NewGuid():N}",
                new CloseWorkSessionRequest(35_000m, "Cierre sin esperar proyecciones"));
            Assert.Equal(35_000m, closure.TotalOther);
            Assert.Equal(35_000m, closure.ExpectedCash);
            Assert.Equal(35_000m, closure.CountedCash);
            Assert.Equal(35_000m,
                Assert.Single(closure.CashMovements!).Amount);
            var items = await client.GetFromJsonAsync<WorkSessionPaymentVerificationItem[]>(
                $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}/payment-verifications");
            var detail = Assert.Single(items!, item => item.MovementType == "CashIn");
            Assert.Equal(reason.Name, detail.ReasonName);
            Assert.Equal("Observación guardada del movimiento", detail.Notes);
            Assert.Equal($"CashMovement:{documentId:D}", detail.VerificationKey, ignoreCase: true);
            Assert.Equal(35_000m, detail.Amount);
        }
        finally
        {
            fixture.DrainDocumentSignals();
            fixture.ResumeDocumentProcessing();
        }
    }

    [Fact]
    public async Task Cashier_is_asked_for_supervisor_approval_before_opening_the_count()
    {
        var userId = await CreateUserAsync("work-session-supervised-close");
        using var client = fixture.CreateUserClient(
            userId,
            WorkSessionPermissionCodes.Read);
        var opened = await OpenAsync(client, new OpenWorkSessionRequest(
            fixture.BusinessId,
            fixture.WarehouseId,
            null, CostCenterId: fixture.BusinessId));

        using var preview = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/commerce/v1/work-sessions/{opened.WorkSessionId:D}/closure-preview");
        preview.Headers.Add("X-Auraly-Draft-Id", Guid.NewGuid().ToString("D"));
        using var response = await client.SendAsync(preview);
        var problem = await response.Content.ReadAsStringAsync();

        Assert.Equal((HttpStatusCode)428, response.StatusCode);
        Assert.Contains("ApprovalRequired", problem, StringComparison.Ordinal);
        Assert.DoesNotContain("work-sessions.close' is required", problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Paused_sales_require_the_dedicated_close_permission()
    {
        var userId = await CreateUserAsync("work-session-paused-sale");
        using var cashier = fixture.CreateUserClient(
            userId,
            WorkSessionPermissionCodes.Read,
            WorkSessionPermissionCodes.Close);
        var opened = await OpenAsync(cashier, new OpenWorkSessionRequest(
            fixture.BusinessId,
            fixture.WarehouseId,
            null, CostCenterId: fixture.BusinessId));
        await InsertPausedSaleAsync(opened.WorkSessionId, userId);

        using (var preview = new HttpRequestMessage(
                   HttpMethod.Get,
                   $"/api/commerce/v1/work-sessions/{opened.WorkSessionId:D}/closure-preview"))
        {
            preview.Headers.Add("X-Auraly-Draft-Id", Guid.NewGuid().ToString("D"));
            using var response = await cashier.SendAsync(preview);
            Assert.Equal((HttpStatusCode)428, response.StatusCode);
        }

        using (var close = CreateCloseRequest(
                   opened.WorkSessionId,
                   Guid.NewGuid().ToString("D"),
                   new CloseWorkSessionRequest(0m, "Venta pausada autorizable")))
        {
            close.Headers.Add("X-Auraly-Draft-Id", Guid.NewGuid().ToString("D"));
            using var response = await cashier.SendAsync(close);
            Assert.Equal((HttpStatusCode)428, response.StatusCode);
        }

        using var administrator = fixture.CreateUserClient(
            userId,
            WorkSessionPermissionCodes.Read,
            WorkSessionPermissionCodes.Close,
            WorkSessionPermissionCodes.CloseWithPausedSales);
        var closure = await CloseAsync(
            administrator,
            opened.WorkSessionId,
            Guid.NewGuid().ToString("D"),
            new CloseWorkSessionRequest(0m, "Cierre con permiso explícito"));
        Assert.Equal(opened.WorkSessionId, closure.WorkSessionId);
    }

    [Fact]
    public async Task Work_session_opens_resumes_closes_and_reopens_with_immutable_totals()
    {
        var userId = await CreateUserAsync("work-session");
        using var client = fixture.CreateUserClient(
            userId,
            WorkSessionPermissionCodes.Read,
            WorkSessionPermissionCodes.Close);

        using (var empty = await client.GetAsync(
                   "/api/commerce/v1/work-sessions/current"))
            Assert.Equal(HttpStatusCode.NoContent, empty.StatusCode);

        var command = new OpenWorkSessionRequest(
            fixture.BusinessId,
            fixture.WarehouseId,
            null, CostCenterId: fixture.BusinessId);
        var opened = await OpenAsync(client, command);
        var resumed = await OpenAsync(client, command);
        Assert.Equal(opened.WorkSessionId, resumed.WorkSessionId);
        Assert.Equal(userId, opened.UserId);
        Assert.Equal(fixture.BusinessId, opened.BusinessId);
        Assert.Null(opened.WarehouseId);
        Assert.Equal("Open", opened.Status);

        using (var currentResponse = await client.GetAsync(
                   "/api/commerce/v1/work-sessions/current"))
        {
            currentResponse.EnsureSuccessStatusCode();
            var current = await currentResponse.Content
                .ReadFromJsonAsync<WorkSessionView>();
            Assert.NotNull(current);
            Assert.Equal(opened.WorkSessionId, current.WorkSessionId);
        }

        using (var denied = fixture.CreateUserClient(userId))
        using (var deniedResponse = await denied.GetAsync(
                   "/api/commerce/v1/work-sessions/current"))
            Assert.Equal(HttpStatusCode.Forbidden, deniedResponse.StatusCode);

        async Task AssertPreviewProblemAsync(HttpClient actor, Guid sessionId, HttpStatusCode expectedStatus,
            string? expectedTitle = null)
        {
            using var response = await actor.GetAsync($"/api/commerce/v1/work-sessions/{sessionId:D}/closure-preview");
            Assert.Equal(expectedStatus, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal((int)expectedStatus, problem.GetProperty("status").GetInt32());
            if (expectedTitle is not null) Assert.Equal(expectedTitle, problem.GetProperty("title").GetString());
        }

        await AssertPreviewProblemAsync(client, Guid.Empty, HttpStatusCode.BadRequest);
        await AssertPreviewProblemAsync(client, Guid.NewGuid(), HttpStatusCode.NotFound);
        var otherUserId = await CreateUserAsync("work-session-foreign-close");
        using (var other = fixture.CreateUserClient(otherUserId, WorkSessionPermissionCodes.Read,
                   WorkSessionPermissionCodes.Close))
            await AssertPreviewProblemAsync(other, opened.WorkSessionId, HttpStatusCode.NotFound);
        using (var withoutRead = fixture.CreateUserClient(userId, WorkSessionPermissionCodes.Close))
            await AssertPreviewProblemAsync(withoutRead, opened.WorkSessionId, HttpStatusCode.Forbidden);

        using (var invalidCount = CreateCloseRequest(opened.WorkSessionId, Guid.NewGuid().ToString("N"),
                   new CloseWorkSessionRequest(-1m, null)))
        using (var rejectedClose = await client.SendAsync(invalidCount))
            Assert.Equal(HttpStatusCode.BadRequest, rejectedClose.StatusCode);

        await InsertMovementsAsync(opened.WorkSessionId, userId);
        using (var previewResponse = await client.GetAsync(
                   $"/api/commerce/v1/work-sessions/{opened.WorkSessionId:D}/closure-preview"))
        {
            previewResponse.EnsureSuccessStatusCode();
            var preview = await previewResponse.Content
                .ReadFromJsonAsync<WorkSessionClosurePreviewView>();
            Assert.NotNull(preview);
            Assert.Equal(opened.WorkSessionId, preview.WorkSessionId);
            Assert.Equal(80_000m, preview.ExpectedCash);
        }
        var key = $"close-{Guid.NewGuid():N}";
        var closure = await CloseAsync(
            client,
            opened.WorkSessionId,
            key,
            new CloseWorkSessionRequest(
                75_000m,
                "Faltante de efectivo verificado",
                PaymentCounts:
                [
                    new WorkSessionPaymentCount("Cash", 75_000m),
                    new WorkSessionPaymentCount("Card", 50_000m),
                    new WorkSessionPaymentCount("Transfer", 30_000m)
                ]));
        Assert.Equal(0m, closure.TotalSales);
        Assert.Equal(0m, closure.TotalRefunds);
        Assert.Equal(160_000m, closure.TotalOther);
        Assert.Equal(160_000m, closure.NetAmount);
        Assert.Equal(80_000m, closure.ExpectedCash);
        Assert.Equal(75_000m, closure.CountedCash);
        Assert.Equal(-5_000m, closure.CashDifference);
        var totals = closure.PaymentTotals.ToDictionary(
            value => value.PaymentMethodCode,
            StringComparer.OrdinalIgnoreCase);
        Assert.Equal(80_000m, totals["Cash"].NetAmount);
        Assert.Equal(75_000m, totals["Cash"].CountedAmount);
        Assert.Equal(-5_000m, totals["Cash"].Difference);
        Assert.Equal(50_000m, totals["Card"].NetAmount);
        Assert.Equal(50_000m, totals["Card"].CountedAmount);
        Assert.Equal(0m, totals["Card"].Difference);
        Assert.Equal(30_000m, totals["Transfer"].NetAmount);
        Assert.Equal(30_000m, totals["Transfer"].CountedAmount);
        Assert.Equal(0m, totals["Transfer"].Difference);

        await AssertPreviewProblemAsync(client, opened.WorkSessionId, HttpStatusCode.Conflict, "WorkSessionConflict");

        var replay = await CloseAsync(
            client,
            opened.WorkSessionId,
            key,
            new CloseWorkSessionRequest(
                75_000m,
                "Faltante de efectivo verificado",
                PaymentCounts:
                [
                    new WorkSessionPaymentCount("Cash", 75_000m),
                    new WorkSessionPaymentCount("Card", 50_000m),
                    new WorkSessionPaymentCount("Transfer", 30_000m)
                ]));
        Assert.Equal(closure.WorkSessionClosureId, replay.WorkSessionClosureId);

        using (var differentKey = CreateCloseRequest(
                   opened.WorkSessionId,
                   $"other-{Guid.NewGuid():N}",
                   new CloseWorkSessionRequest(75_000m, null)))
        using (var conflict = await client.SendAsync(differentKey))
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        using (var noCurrent = await client.GetAsync(
                   "/api/commerce/v1/work-sessions/current"))
            Assert.Equal(HttpStatusCode.NoContent, noCurrent.StatusCode);

        using (var receiptResponse = await client.GetAsync(
                   $"/api/commerce/v1/work-sessions/{opened.WorkSessionId:D}/closure"))
        {
            receiptResponse.EnsureSuccessStatusCode();
            var receipt = await receiptResponse.Content
                .ReadFromJsonAsync<WorkSessionClosureView>();
            Assert.NotNull(receipt);
            Assert.Equal(closure.WorkSessionClosureId, receipt.WorkSessionClosureId);
            Assert.Equal(closure.WorkSessionId, receipt.WorkSessionId);
            Assert.Equal(closure.ExpectedCash, receipt.ExpectedCash);
            Assert.Equal(closure.CashDifference, receipt.CashDifference);
        }

        var reopened = await OpenAsync(client, command);
        Assert.NotEqual(opened.WorkSessionId, reopened.WorkSessionId);
    }

    [Fact]
    public async Task Closure_reconciliation_reclassifies_a_payment_method_error_without_negative_display_amounts()
    {
        var userId = await CreateUserAsync("work-session-reconciliation");
        using var client = fixture.CreateUserClient(
            userId,
            WorkSessionPermissionCodes.Read,
            WorkSessionPermissionCodes.Close,
            WorkSessionPermissionCodes.ReadCashDifferences,
            WorkSessionPermissionCodes.ReconcileClosures, Auraly.Contracts.Authorization.CommercePermissionCodes.SalesCorrectPaymentMethods);
        var opened = await OpenAsync(client, new OpenWorkSessionRequest(
            fixture.BusinessId, fixture.WarehouseId, null, CostCenterId: fixture.BusinessId));
        await InsertMovementsAsync(opened.WorkSessionId, userId);
        var closure = await CloseAsync(client, opened.WorkSessionId, $"close-{Guid.NewGuid():N}",
            new CloseWorkSessionRequest(100_000m, "Medio de pago por verificar", PaymentCounts:
            [
                new WorkSessionPaymentCount("Cash", 100_000m),
                new WorkSessionPaymentCount("Card", 50_000m),
                new WorkSessionPaymentCount("Transfer", 10_000m)
            ]));

        var from = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1));
        var to = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1));
        var page = await client.GetFromJsonAsync<WorkSessionClosurePage>(
            $"/api/commerce/v1/work-sessions/closures?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");
        var listed = Assert.Single(page!.Items, item => item.WorkSessionClosureId == closure.WorkSessionClosureId);
        Assert.Equal("Pending", listed.ReconciliationStatus);
        Assert.Equal(20_000m, listed.PaymentTotals.Single(item => item.PaymentMethodCode == "Cash").Difference);
        Assert.Equal(-20_000m, listed.PaymentTotals.Single(item => item.PaymentMethodCode == "Transfer").Difference);

        var verificationItems = await client.GetFromJsonAsync<WorkSessionPaymentVerificationItem[]>(
            $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}/payment-verifications");
        Assert.NotNull(verificationItems);
        Assert.Equal(6, verificationItems.Length);
        Assert.Equal(2, verificationItems.Count(item => item.PaymentMethodCode == "Cash"));
        Assert.Equal(2, verificationItems.Count(item => item.PaymentMethodCode == "Card"));
        Assert.Equal(2, verificationItems.Count(item => item.PaymentMethodCode == "Transfer"));
        var verificationPage = await client.GetFromJsonAsync<WorkSessionPaymentVerificationPage>(
            $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}/payment-verifications/page?page=1&pageSize=1");
        Assert.NotNull(verificationPage);
        Assert.Equal(6, verificationPage.TotalItems);
        Assert.Equal(6, verificationPage.Groups.Sum(group => group.Count));
        var filteredFirst = await client.GetFromJsonAsync<WorkSessionPaymentVerificationPage>(
            $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}/payment-verifications/page?paymentMethodCode=Transfer&page=1&pageSize=1");
        var filteredSecond = await client.GetFromJsonAsync<WorkSessionPaymentVerificationPage>(
            $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}/payment-verifications/page?paymentMethodCode=Transfer&page=2&pageSize=1");
        Assert.NotNull(filteredFirst);
        Assert.NotNull(filteredSecond);
        Assert.Equal(2, filteredFirst.TotalItems);
        Assert.Equal(2, filteredSecond.TotalItems);
        Assert.Single(filteredFirst.Items);
        Assert.Single(filteredSecond.Items);
        Assert.NotEqual(filteredFirst.Items[0].VerificationKey, filteredSecond.Items[0].VerificationKey);
        Assert.Equal(2, filteredSecond.Groups.Sum(group => group.Count));
        Assert.Equal(listed.PaymentTotals.Single(item => item.PaymentMethodCode == "Cash").NetAmount,
            verificationItems.Where(item => item.PaymentMethodCode == "Cash").Sum(item => item.Amount));
        Assert.Contains(verificationItems, item => item.PaymentMethodCode == "Cash" &&
            item.MovementType == "CashIn" && item.Amount == 100_000m);
        Assert.Contains(verificationItems, item => item.PaymentMethodCode == "Cash" &&
            item.MovementType == "CashOut" && item.Amount == -20_000m);

        var viewerUserId = await CreateUserAsync("work-session-closure-viewer");
        using (var viewer = fixture.CreateUserClient(
                   viewerUserId,
                   WorkSessionPermissionCodes.ReadCashDifferences))
        {
            var viewerPage = await viewer.GetFromJsonAsync<WorkSessionClosurePage>(
                $"/api/commerce/v1/work-sessions/closures?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");
            Assert.Contains(
                viewerPage!.Items,
                item => item.WorkSessionClosureId == closure.WorkSessionClosureId &&
                        item.UserId == userId);

            using var currentResponse = await viewer.GetAsync(
                "/api/commerce/v1/work-sessions/current");
            Assert.Equal(HttpStatusCode.Forbidden, currentResponse.StatusCode);

            using var reconcileRequest = new HttpRequestMessage(
                HttpMethod.Post,
                $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}/reconcile")
            {
                Content = JsonContent.Create(new ReconcileWorkSessionClosureRequest([], [], null))
            };
            reconcileRequest.Headers.Add(
                "Idempotency-Key",
                $"viewer-reconcile-{Guid.NewGuid():N}");
            using var reconcileResponse = await viewer.SendAsync(reconcileRequest);
            Assert.Equal(HttpStatusCode.Forbidden, reconcileResponse.StatusCode);
        }

        using (var incomplete = new HttpRequestMessage(HttpMethod.Post,
                   $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}/reconcile")
               {
                   Content = JsonContent.Create(new ReconcileWorkSessionClosureRequest(
                   [
                       new("Cash", 100_000m, true, null),
                       new("Card", 50_000m, true, null),
                       new("Transfer", 10_000m, true, null)
                   ], [new("Transfer", "Cash", 20_000m)], "Sin detalle de comprobantes"))
               })
        {
            incomplete.Headers.Add("Idempotency-Key", $"reconcile-incomplete-{Guid.NewGuid():N}");
            using var incompleteResponse = await client.SendAsync(incomplete);
            Assert.Equal(HttpStatusCode.BadRequest, incompleteResponse.StatusCode);
        }

        var verificationDecisions = verificationItems
            .Where(item => item.PaymentMethodCode != "Cash" ||
                 item.MovementType is "CashIn" or "CashOut" or "CreditSale")
            .Select(item =>
            new WorkSessionPaymentVerificationDecision(item.VerificationKey,
                (item.PaymentMethodCode == "Transfer" && item.Amount == 20_000m) ||
                item.MovementType == "CashOut"
                    ? "Missing"
                    : "Verified")).ToArray();

        using (var duplicated = new HttpRequestMessage(HttpMethod.Post,
                   $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}/reconcile")
               {
                   Content = JsonContent.Create(new ReconcileWorkSessionClosureRequest(
                       [new("Cash", 100_000m, true, null), new("Card", 50_000m, true, null),
                           new("Transfer", 10_000m, true, null)],
                       [new("Transfer", "Cash", 20_000m)], "Comprobante duplicado",
                       [.. verificationDecisions, verificationDecisions[0]]))
               })
        {
            duplicated.Headers.Add("Idempotency-Key", $"reconcile-duplicated-{Guid.NewGuid():N}");
            using var duplicatedResponse = await client.SendAsync(duplicated);
            Assert.Equal(HttpStatusCode.BadRequest, duplicatedResponse.StatusCode);
        }

        var reconciliationRequest = new ReconcileWorkSessionClosureRequest(
            [
                new("Cash", 100_000m, true, null),
                new("Card", 50_000m, true, null),
                new("Transfer", 10_000m, true, null)
            ], [new("Transfer", "Cash", 20_000m)], "Transferencia registrada como efectivo",
                verificationDecisions);
        var reconciliationKey = $"reconcile-{Guid.NewGuid():N}";
        var reconciliationUrl =
            $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}/reconcile";
        using var message = new HttpRequestMessage(HttpMethod.Post, reconciliationUrl)
        {
            Content = JsonContent.Create(reconciliationRequest)
        };
        message.Headers.Add("Idempotency-Key", reconciliationKey);
        using var response = await client.SendAsync(message);
        response.EnsureSuccessStatusCode();
        var reconciliation = await response.Content.ReadFromJsonAsync<WorkSessionClosureReconciliationView>();
        Assert.NotNull(reconciliation);
        Assert.Equal("Reconciled", reconciliation.Status);
        Assert.Equal("NotRequired", reconciliation.AccountingStatus);
        var reclassification = Assert.Single(reconciliation.Reclassifications);
        Assert.Equal("Transfer", reclassification.FromPaymentMethodCode);
        Assert.Equal("Cash", reclassification.ToPaymentMethodCode);
        Assert.Equal(20_000m, reclassification.Amount);

        using (var replay = new HttpRequestMessage(HttpMethod.Post, reconciliationUrl)
               { Content = JsonContent.Create(reconciliationRequest) })
        {
            replay.Headers.Add("Idempotency-Key", reconciliationKey);
            using var replayResponse = await client.SendAsync(replay);
            replayResponse.EnsureSuccessStatusCode();
            var replayed = await replayResponse.Content.ReadFromJsonAsync<WorkSessionClosureReconciliationView>();
            Assert.NotNull(replayed);
            Assert.Equal(reconciliation.ReconciliationId, replayed.ReconciliationId);
            Assert.Equal(reconciliation.Status, replayed.Status);
            Assert.True(replayed.IdempotentReplay);
        }
        using (var changedReplay = new HttpRequestMessage(HttpMethod.Post, reconciliationUrl)
               { Content = JsonContent.Create(reconciliationRequest with { Note = "Otros valores" }) })
        {
            changedReplay.Headers.Add("Idempotency-Key", reconciliationKey);
            using var changedResponse = await client.SendAsync(changedReplay);
            Assert.Equal(HttpStatusCode.Conflict, changedResponse.StatusCode);
        }

        var persistedDecisions = await client.GetFromJsonAsync<WorkSessionPaymentVerificationItem[]>(
            $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}/payment-verifications");
        Assert.NotNull(persistedDecisions);
        Assert.All(
            persistedDecisions.Where(item => item.PaymentMethodCode != "Cash" ||
                item.MovementType is "CashIn" or "CashOut" or "CreditSale"),
            item => Assert.Equal(
                verificationDecisions.Single(decision =>
                    decision.VerificationKey == item.VerificationKey).Status,
                item.Status));
    }

    [Fact]
    public async Task Closure_reconciliation_ignores_amounts_below_accounting_precision()
    {
        var userId = await CreateUserAsync("work-session-rounding");
        using var client = fixture.CreateUserClient(userId,
            WorkSessionPermissionCodes.Read, WorkSessionPermissionCodes.Close,
            WorkSessionPermissionCodes.ReadCashDifferences,
            WorkSessionPermissionCodes.ReconcileClosures, Auraly.Contracts.Authorization.CommercePermissionCodes.SalesCorrectPaymentMethods);
        var opened = await OpenAsync(client,
            new OpenWorkSessionRequest(fixture.BusinessId, fixture.WarehouseId, null, CostCenterId: fixture.BusinessId));
        var closure = await CloseAsync(client, opened.WorkSessionId,
            $"close-{Guid.NewGuid():N}", new CloseWorkSessionRequest(0m, null));
        var path = $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}";
        using var message = new HttpRequestMessage(HttpMethod.Post, $"{path}/reconcile")
        {
            Content = JsonContent.Create(new ReconcileWorkSessionClosureRequest(
                closure.PaymentTotals.Where(item => item.RequiresCount)
                    .Select(item => new ReconcileWorkSessionClosureLine(item.PaymentMethodCode,
                        item.PaymentMethodCode == "Cash" ? 0.00000000001m : item.NetAmount,
                        true, null)).ToArray(), [], null))
        };
        message.Headers.Add("Idempotency-Key", $"reconcile-{Guid.NewGuid():N}");
        using var response = await client.SendAsync(message);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var reconciliation = await response.Content.ReadFromJsonAsync<WorkSessionClosureReconciliationView>();
        Assert.NotNull(reconciliation);
        Assert.Equal("Reconciled", reconciliation.Status);
        Assert.Equal(0m, reconciliation.Lines.Single(line => line.PaymentMethodCode == "Cash").VerifiedAmount);

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*) FROM dbo.AccountingPostingJobs
            WHERE SourceDocumentId=@ReconciliationId
              AND SourceDocumentType=N'WorkSessionClosureReconciliation';
            """;
        command.Parameters.AddWithValue("@ReconciliationId", reconciliation.ReconciliationId);
        Assert.Equal(0, Convert.ToInt32(await command.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task Historical_closure_rounding_residue_posts_once_on_retry()
    {
        var userId = await CreateUserAsync("work-session-historical-rounding");
        using var client = fixture.CreateUserClient(userId, Auraly.Commerce.Accounting.Contracts.AccountingPermissionCodes.Retry);
        var reconciliationId = Guid.NewGuid();
        var payload = new WorkSessionClosureReconciliationPayload(
            reconciliationId, Guid.NewGuid(), fixture.TenantId, fixture.BusinessId,
            userId, DateTimeOffset.UtcNow,
            [
                new("Cash", "Cash", 1_000m, 900m, 1_000m, 0m, null),
                new("Transfer", "TransferClearing", 200m, 200m,
                    200.00000000001m, 0.00000000001m, null)
            ], []);
        var payloadJson = System.Text.Json.JsonSerializer.Serialize(payload,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var payloadHash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(payloadJson));
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT dbo.AccountingSourceDocuments
                  (SourceDocumentId,SourceDocumentType,TenantId,BusinessId,PayloadJson,
                   PayloadHash,OccurredAt,AcceptedAt,AccountingEntryRequired)
                VALUES(@Id,N'WorkSessionClosureReconciliation',@TenantId,@BusinessId,
                  @Payload,@Hash,@At,@At,1);
                INSERT dbo.AccountingPostingJobs
                  (AccountingPostingJobId,TenantId,BusinessId,SourceDocumentId,
                   SourceDocumentType,SourcePayloadHash,OccurredAt,
                   AccountingEntryRequired,Status,AttemptCount,CreatedAt,ResolvedCostCenterId)
                VALUES(NEWID(),@TenantId,@BusinessId,@Id,
                  N'WorkSessionClosureReconciliation',@Hash,@At,1,N'Pending',1,@At,@BusinessId);
                """;
            command.Parameters.AddWithValue("@Id", reconciliationId);
            command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            command.Parameters.AddWithValue("@Payload", payloadJson);
            command.Parameters.Add("@Hash", System.Data.SqlDbType.Binary, 32).Value = payloadHash;
            command.Parameters.AddWithValue("@At", payload.ReconciledAt);
            Assert.Equal(2, await command.ExecuteNonQueryAsync());
        }

        var path = $"/api/commerce/v1/accounting/postings/{reconciliationId:D}/retry";
        using (var first = await client.PostAsync(path, null))
            Assert.True(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());
        using (var replay = await client.PostAsync(path, null))
            Assert.True(replay.IsSuccessStatusCode, await replay.Content.ReadAsStringAsync());

        await using var verifyConnection = new SqlConnection(fixture.ConnectionString);
        await verifyConnection.OpenAsync();
        await using var verify = verifyConnection.CreateCommand();
        verify.CommandText = """
            SELECT job.Status,COUNT(DISTINCT entry.EntryId),COUNT(line.EntryId),
                   MIN(line.Debit),MIN(line.Credit),MAX(entry.DebitTotal),MAX(entry.CreditTotal)
            FROM dbo.AccountingPostingJobs job
            LEFT JOIN dbo.AccountingEntries entry
              ON entry.SourceDocumentId=job.SourceDocumentId
             AND entry.SourceDocumentType=job.SourceDocumentType
            LEFT JOIN dbo.AccountingEntryLines line ON line.EntryId=entry.EntryId
            WHERE job.SourceDocumentId=@Id
              AND job.SourceDocumentType=N'WorkSessionClosureReconciliation'
            GROUP BY job.Status;
            """;
        verify.Parameters.AddWithValue("@Id", reconciliationId);
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("Posted", reader.GetString(0));
        Assert.Equal(1, reader.GetInt32(1));
        Assert.Equal(2, reader.GetInt32(2));
        Assert.Equal(0m, reader.GetDecimal(3));
        Assert.Equal(0m, reader.GetDecimal(4));
        Assert.Equal(100m, reader.GetDecimal(5));
        Assert.Equal(100m, reader.GetDecimal(6));
    }

    [Fact]
    public async Task Closure_reconciliation_accepts_a_corrected_physical_cash_count()
    {
        var userId = await CreateUserAsync("work-session-cash-correction");
        using var client = fixture.CreateUserClient(
            userId,
            WorkSessionPermissionCodes.Read,
            WorkSessionPermissionCodes.Close,
            WorkSessionPermissionCodes.ReadCashDifferences,
            WorkSessionPermissionCodes.ReconcileClosures, Auraly.Contracts.Authorization.CommercePermissionCodes.SalesCorrectPaymentMethods);
        var opened = await OpenAsync(client, new OpenWorkSessionRequest(
            fixture.BusinessId, fixture.WarehouseId, null, CostCenterId: fixture.BusinessId));
        await InsertMovementsAsync(opened.WorkSessionId, userId);
        var closure = await CloseAsync(client, opened.WorkSessionId, $"close-{Guid.NewGuid():N}",
            new CloseWorkSessionRequest(80_000m, null, PaymentCounts:
            [
                new WorkSessionPaymentCount("Cash", 80_000m),
                new WorkSessionPaymentCount("Card", 50_000m),
                new WorkSessionPaymentCount("Transfer", 30_000m)
            ]));
        var items = await client.GetFromJsonAsync<WorkSessionPaymentVerificationItem[]>(
            $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}/payment-verifications");
        Assert.NotNull(items);
        var decisions = items.Where(item => item.PaymentMethodCode != "Cash" ||
                 item.MovementType is "CashIn" or "CashOut" or "CreditSale")
            .Select(item => new WorkSessionPaymentVerificationDecision(item.VerificationKey, "Verified"))
            .ToArray();
        using var message = new HttpRequestMessage(HttpMethod.Post,
            $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}/reconcile")
        {
            Content = JsonContent.Create(new ReconcileWorkSessionClosureRequest(
            [
                new("Cash", 75_000m, true, "COUNT_DIFFERENCE"),
                new("Card", 50_000m, true, null),
                new("Transfer", 30_000m, true, null)
            ], [], "Conteo físico corregido", decisions))
        };
        message.Headers.Add("Idempotency-Key", $"reconcile-{Guid.NewGuid():N}");
        using var response = await client.SendAsync(message);
        response.EnsureSuccessStatusCode();
        var reconciliation = await response.Content.ReadFromJsonAsync<WorkSessionClosureReconciliationView>();
        Assert.NotNull(reconciliation);
        Assert.Equal("ReconciledWithDifferences", reconciliation.Status);
        Assert.Equal(75_000m, reconciliation.Lines.Single(line => line.PaymentMethodCode == "Cash").VerifiedAmount);
    }

    [Fact]
    public async Task Non_cash_sales_require_verification_and_can_preview_a_payment_correction()
    {
        var userId = await CreateUserAsync("work-session-sale-information");
        using var client = fixture.CreateUserClient(userId,
            WorkSessionPermissionCodes.Read, WorkSessionPermissionCodes.Close,
            WorkSessionPermissionCodes.ReadCashDifferences,
            WorkSessionPermissionCodes.ReconcileClosures, Auraly.Contracts.Authorization.CommercePermissionCodes.SalesCorrectPaymentMethods);
        var opened = await OpenAsync(client,
            new OpenWorkSessionRequest(fixture.BusinessId, fixture.WarehouseId, null, CostCenterId: fixture.BusinessId));
        var documentId = Guid.NewGuid();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT dbo.SalesDocuments
                  (DocumentId,BusinessId,WarehouseId,SourceMode,DocumentSeriesId,
                   DocumentNumber,DocumentPrefix,DocumentSeriesCode,DocumentConsecutive,
                   DocumentType,IdempotencyKey,PayloadHash,IssuedAt,
                   CustomerIdentification,UntaxedAmount,TaxAmount,PayableAmount,
                   CreditAmount,ProcessingStatus,ReceivedAt,SoldByUserId,WorkSessionId)
                VALUES(@DocumentId,@BusinessId,@WarehouseId,N'Online',@SeriesId,
                  @Number,N'CVI',N'00',@Consecutive,N'SalesReceipt',@Key,@Hash,
                  SYSDATETIMEOFFSET(),N'222222222222',9000,0,9000,0,
                  N'Completed',SYSDATETIMEOFFSET(),@UserId,@SessionId);
                INSERT dbo.SalesPayments
                  (DocumentId,PaymentNumber,MethodCode,Amount,RegisteredAt)
                VALUES(@DocumentId,1,N'Transfer',9000,SYSDATETIMEOFFSET());
                """;
            command.Parameters.AddWithValue("@DocumentId", documentId);
            command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            command.Parameters.AddWithValue("@WarehouseId", fixture.WarehouseId);
            command.Parameters.AddWithValue("@SeriesId", fixture.OnlineSalesReceiptSeriesId);
            command.Parameters.AddWithValue("@Number", $"CVI-{documentId:N}");
            command.Parameters.AddWithValue("@Consecutive", (long)BitConverter.ToUInt32(documentId.ToByteArray(), 0) + 1L);
            command.Parameters.AddWithValue("@Key", $"sale-{documentId:N}");
            command.Parameters.Add("@Hash", System.Data.SqlDbType.Binary, 32).Value = new byte[32];
            command.Parameters.AddWithValue("@UserId", userId);
            command.Parameters.AddWithValue("@SessionId", opened.WorkSessionId);
            Assert.Equal(2, await command.ExecuteNonQueryAsync());
        }
        var closure = await CloseAsync(client, opened.WorkSessionId,
            $"close-{Guid.NewGuid():N}", new CloseWorkSessionRequest(0m, null,
                PaymentCounts: [new("Cash", 0m), new("Card", 0m), new("Transfer", 0m)]));
        var path = $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}";
        var page = await client.GetFromJsonAsync<WorkSessionPaymentVerificationPage>(
            $"{path}/payment-verifications/page?paymentMethodCode=Transfer&page=1&pageSize=100");
        var sale = Assert.Single(page!.Items);
        Assert.Equal("Sale", sale.MovementType);
        using (var preview = await client.PostAsJsonAsync($"{path}/payment-corrections/validate",
                   new[] { new WorkSessionPaymentCorrection(sale.VerificationKey, "Cash", 9_000m,
                       "La transferencia se recibió en efectivo", "Cash") }))
            Assert.True(preview.IsSuccessStatusCode, await preview.Content.ReadAsStringAsync());
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{path}/reconcile")
        {
            Content = JsonContent.Create(new ReconcileWorkSessionClosureRequest(
                closure.PaymentTotals.Where(item => item.RequiresCount)
                    .Select(item => new ReconcileWorkSessionClosureLine(
                        item.PaymentMethodCode, item.NetAmount, true, null)).ToArray(),
                [], null, []))
        };
        request.Headers.Add("Idempotency-Key", $"reconcile-{Guid.NewGuid():N}");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var verifiedRequest = new HttpRequestMessage(HttpMethod.Post, $"{path}/reconcile")
        {
            Content = JsonContent.Create(new ReconcileWorkSessionClosureRequest(
                closure.PaymentTotals.Where(item => item.RequiresCount)
                    .Select(item => new ReconcileWorkSessionClosureLine(
                        item.PaymentMethodCode, item.NetAmount, true, null)).ToArray(),
                [], null,
                [new WorkSessionPaymentVerificationDecision(sale.VerificationKey, "Verified")],
                ManualMovements: [new(Guid.NewGuid(), "Transfer", "Sale", 9_000m,
                    "La cajera omitió reportar una transferencia comprobada")]))
        };
        using (var invalid = new HttpRequestMessage(HttpMethod.Post, $"{path}/reconcile")
               {
                   Content = JsonContent.Create(new ReconcileWorkSessionClosureRequest(
                       closure.PaymentTotals.Where(item => item.RequiresCount)
                           .Select(item => new ReconcileWorkSessionClosureLine(item.PaymentMethodCode,
                               item.PaymentMethodCode == "Transfer" ? 9_000m : 0m, true, null)).ToArray(),
                       [], null,
                       [new WorkSessionPaymentVerificationDecision(sale.VerificationKey, "Verified")],
                       ManualMovements: [new(Guid.NewGuid(), "Transfer", "CashOut", -9_000m, "Omitido")]))
               })
        {
            invalid.Headers.Add("Idempotency-Key", $"reconcile-{Guid.NewGuid():N}");
            using var invalidResponse = await client.SendAsync(invalid);
            Assert.Equal(HttpStatusCode.BadRequest, invalidResponse.StatusCode);
        }
        verifiedRequest.Headers.Add("Idempotency-Key", $"reconcile-{Guid.NewGuid():N}");
        using var verifiedResponse = await client.SendAsync(verifiedRequest);
        verifiedResponse.EnsureSuccessStatusCode();
        var reconciliation = await verifiedResponse.Content.ReadFromJsonAsync<WorkSessionClosureReconciliationView>();
        Assert.NotNull(reconciliation);
        Assert.Equal("Reconciled", reconciliation.Status);
        Assert.Equal(9000m, reconciliation.Lines.Single(line =>
            line.PaymentMethodCode == "Transfer").VerifiedAmount);
        var reconciledPage = await client.GetFromJsonAsync<WorkSessionClosurePage>(
            $"/api/commerce/v1/work-sessions/closures?from={DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1)):yyyy-MM-dd}&to={DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1)):yyyy-MM-dd}&status=Reconciled");
        var reconciledClosure = Assert.Single(reconciledPage!.Items,
            item => item.WorkSessionClosureId == closure.WorkSessionClosureId);
        var transferTotal = Assert.Single(reconciledClosure.PaymentTotals,
            item => item.PaymentMethodCode == "Transfer");
        Assert.Equal(-9_000m, transferTotal.Difference);
        Assert.Equal(0m, transferTotal.ReconciledDifference);
        var persisted = await client.GetFromJsonAsync<WorkSessionPaymentVerificationPage>(
            $"{path}/payment-verifications/page?page=1&pageSize=1");
        Assert.Equal(9_000m, Assert.Single(persisted!.ManualMovements!).Amount);
    }

    [Fact]
    public async Task Cash_shortage_checkbox_opens_one_employee_receivable_without_a_customer()
    {
        var userId = await CreateUserAsync("work-session-shortage-claim");
        var partyId = Guid.NewGuid();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT dbo.Parties(PartyId,TenantId,PartyType,DisplayName,CompletionStatus,IsActive,CreatedBy,CreatedAt)
                VALUES(@PartyId,@TenantId,N'NaturalPerson',N'Empleado de prueba',N'Incomplete',1,@UserId,SYSDATETIMEOFFSET());
                INSERT dbo.Employees(EmployeeId,TenantId,PartyId,Name,IsActive)
                VALUES(NEWID(),@TenantId,@PartyId,N'Empleado de prueba',1);
                UPDATE dbo.AppUsers SET PartyId=@PartyId WHERE UserId=@UserId;
                """;
            command.Parameters.AddWithValue("@PartyId", partyId);
            command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            command.Parameters.AddWithValue("@UserId", userId);
            await command.ExecuteNonQueryAsync();
        }
        var permissions = new[] {
            WorkSessionPermissionCodes.Read, WorkSessionPermissionCodes.Close,
            WorkSessionPermissionCodes.ManageCash, WorkSessionPermissionCodes.ReadCashDifferences,
            WorkSessionPermissionCodes.ReconcileClosures, Auraly.Contracts.Authorization.CommercePermissionCodes.SalesCorrectPaymentMethods, ReceivablesPermissionCodes.Read };
        using var client = fixture.CreateUserClient(userId, permissions);
        var opened = await OpenAsync(client,
            new OpenWorkSessionRequest(fixture.BusinessId, fixture.WarehouseId, null, CostCenterId: fixture.BusinessId));
        var reasons = await client.GetFromJsonAsync<CashMovementReasonView[]>(
            $"/api/commerce/v1/work-sessions/cash-reasons?businessId={fixture.BusinessId:D}&direction=In");
        var reason = Assert.Single(reasons!, value => value.Code == "OTHER_INCOME");
        var documentId = Guid.NewGuid();
        using (var message = new HttpRequestMessage(HttpMethod.Post,
                   $"/api/commerce/v1/work-sessions/{opened.WorkSessionId:D}/cash-movements")
               {
                   Content = JsonContent.Create(new ConfirmCashMovementRequest(
                       documentId, fixture.BusinessId, opened.WorkSessionId,
                       reason.ReasonId, 5_000m, DateTimeOffset.UtcNow,
                       "Ingreso para probar faltante", null, fixture.BusinessId))
               })
        {
            message.Headers.Add("Idempotency-Key", $"cash-{documentId:N}");
            using var response = await client.SendAsync(message);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }
        var closure = await CloseAsync(client, opened.WorkSessionId,
            $"close-{Guid.NewGuid():N}", new CloseWorkSessionRequest(0m, null));
        var path = $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}";
        var cashMovements = await client.GetFromJsonAsync<WorkSessionPaymentVerificationItem[]>(
            $"{path}/payment-verifications");
        var cashIn = Assert.Single(cashMovements!, item => item.MovementType == "CashIn");
        var request = new ReconcileWorkSessionClosureRequest(
            closure.PaymentTotals.Where(item => item.RequiresCount)
                .Select(item => new ReconcileWorkSessionClosureLine(item.PaymentMethodCode,
                    0m, true, item.PaymentMethodCode == "Cash" ? "COUNT_DIFFERENCE" : null)).ToArray(),
            [], "Faltante confirmado en el arqueo",
            [new WorkSessionPaymentVerificationDecision(cashIn.VerificationKey, "Verified")],
            ChargeCashShortageToEmployee: true);
        var reconciliationKey = $"reconcile-{Guid.NewGuid():N}";
        await using (var inactiveConnection = new SqlConnection(fixture.ConnectionString))
        {
            await inactiveConnection.OpenAsync();
            await using var inactive = new SqlCommand(
                "UPDATE dbo.Employees SET IsActive=0 WHERE TenantId=@TenantId AND PartyId=@PartyId;",
                inactiveConnection);
            inactive.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            inactive.Parameters.AddWithValue("@PartyId", partyId);
            await inactive.ExecuteNonQueryAsync();
        }
        using (var scope = fixture.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkSessionStore>();
            var rejected = await Assert.ThrowsAsync<WorkSessionValidationException>(() =>
                store.ReconcileClosureAsync(new(userId, fixture.TenantId,
                    permissions.ToHashSet(StringComparer.Ordinal), fixture.BusinessId),
                    closure.WorkSessionClosureId, reconciliationKey, request, default));
            Assert.Contains("empleado activo", rejected.Message);
        }
        await using (var activeConnection = new SqlConnection(fixture.ConnectionString))
        {
            await activeConnection.OpenAsync();
            await using var active = new SqlCommand(
                "UPDATE dbo.Employees SET IsActive=1 WHERE TenantId=@TenantId AND PartyId=@PartyId;",
                activeConnection);
            active.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            active.Parameters.AddWithValue("@PartyId", partyId);
            await active.ExecuteNonQueryAsync();
        }
        using (var scope = fixture.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkSessionStore>();
            var acceptedSource = await store.ReconcileClosureAsync(new(userId, fixture.TenantId,
                permissions.ToHashSet(StringComparer.Ordinal), fixture.BusinessId), closure.WorkSessionClosureId,
                reconciliationKey, request, default);
            await using (var acceptanceConnection = new SqlConnection(fixture.ConnectionString))
            {
                await acceptanceConnection.OpenAsync();
                await using var untouched = new SqlCommand("""
                    SELECT (SELECT COUNT(*) FROM dbo.Receivables WHERE SourceDocumentId=@Id),
                      (SELECT COUNT(*) FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@Id);
                    """, acceptanceConnection);
                untouched.Parameters.AddWithValue("@Id", acceptedSource.ReconciliationId);
                await using var untouchedReader = await untouched.ExecuteReaderAsync();
                Assert.True(await untouchedReader.ReadAsync());
                Assert.Equal(0, untouchedReader.GetInt32(0));
                Assert.Equal(1, untouchedReader.GetInt32(1));
            }
            await scope.ServiceProvider.GetRequiredService<AccountingProcessingCoordinator>().RequestPostingAsync(
                fixture.BusinessId, acceptedSource.ReconciliationId, WorkSessionAccountingDocumentTypes.ClosureReconciliation);
        }
        using var message2 = new HttpRequestMessage(HttpMethod.Post, $"{path}/reconcile")
        { Content = JsonContent.Create(request) };
        message2.Headers.Add("Idempotency-Key", reconciliationKey);
        using var response2 = await client.SendAsync(message2);
        response2.EnsureSuccessStatusCode();
        var accepted = await response2.Content.ReadFromJsonAsync<WorkSessionClosureReconciliationView>();
        Assert.NotNull(accepted);
        var persisted = await client.GetFromJsonAsync<WorkSessionPaymentVerificationPage>(
            $"{path}/payment-verifications/page?page=1&pageSize=1");
        Assert.NotNull(persisted?.CashShortageClaim);
        Assert.Equal(5_000m, persisted.CashShortageClaim.Amount);
        Assert.Equal(partyId, persisted.CashShortageClaim.EmployeePartyId);
        Assert.Equal("Faltante confirmado en el arqueo", persisted.ReconciliationNote);
        await using var read = new SqlConnection(fixture.ConnectionString);
        await read.OpenAsync();
        await using var check = read.CreateCommand();
        check.CommandText = """
            SELECT receivable.CustomerId,receivable.PartyId,receivable.OriginalAmount,
              receivable.OutstandingAmount,COUNT(ledger.ReceivableTransactionId)
            FROM dbo.Receivables receivable
            JOIN dbo.ReceivableTransactions ledger
              ON ledger.ReceivableId=receivable.ReceivableId
            WHERE receivable.SourceDocumentId=@ReconciliationId
              AND receivable.SourceDocumentType=N'WorkSessionClosureReconciliation'
            GROUP BY receivable.CustomerId,receivable.PartyId,
              receivable.OriginalAmount,receivable.OutstandingAmount;
            """;
        check.Parameters.AddWithValue("@ReconciliationId", accepted.ReconciliationId);
        await using var row = await check.ExecuteReaderAsync();
        Assert.True(await row.ReadAsync());
        Assert.True(row.IsDBNull(0));
        Assert.Equal(partyId, row.GetGuid(1));
        Assert.Equal(5_000m, row.GetDecimal(2));
        Assert.Equal(5_000m, row.GetDecimal(3));
        Assert.Equal(1, row.GetInt32(4));
        var portfolio = await client.GetFromJsonAsync<ReceivablePage>(
            "/api/commerce/v1/receivables?page=1&pageSize=100");
        var claim = Assert.Single(portfolio!.Items,
            item => item.ReceivableId == persisted.CashShortageClaim.ReceivableId);
        Assert.Null(claim.CustomerId);
        Assert.Equal(partyId, claim.PartyId);
        var detail = await client.GetFromJsonAsync<ReceivableDetail>(
            $"/api/commerce/v1/receivables/{claim.ReceivableId:D}");
        Assert.Equal("Faltante confirmado en el arqueo", detail!.SourceNote);
        var report = await client.GetFromJsonAsync<ReceivablesReportPage>(
            $"/api/commerce/v1/receivables/report?page=1&pageSize=100&consolidated=false&cutoff={DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1)):yyyy-MM-dd}");
        var reportItem = Assert.Single(report!.Items, item => item.ReceivableId == claim.ReceivableId);
        Assert.Null(reportItem.CustomerId);
        Assert.Equal(partyId, reportItem.PartyId);
    }

    [Fact]
    public async Task Cash_sale_corrected_to_card_reduces_cash_and_increases_card_in_the_reconciled_list()
    {
        var userId = await CreateUserAsync("work-session-cash-to-card");
        using var client = fixture.CreateUserClient(userId,
            WorkSessionPermissionCodes.Read, WorkSessionPermissionCodes.Close,
            WorkSessionPermissionCodes.ReadCashDifferences,
            WorkSessionPermissionCodes.ReconcileClosures, Auraly.Contracts.Authorization.CommercePermissionCodes.SalesCorrectPaymentMethods);
        var opened = await OpenAsync(client,
            new OpenWorkSessionRequest(fixture.BusinessId, fixture.WarehouseId, null, CostCenterId: fixture.BusinessId));
        var documentId = Guid.NewGuid();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT dbo.SalesDocuments
                  (DocumentId,BusinessId,WarehouseId,SourceMode,DocumentSeriesId,
                   DocumentNumber,DocumentPrefix,DocumentSeriesCode,DocumentConsecutive,
                   DocumentType,IdempotencyKey,PayloadHash,IssuedAt,
                   CustomerIdentification,UntaxedAmount,TaxAmount,PayableAmount,
                   CreditAmount,ProcessingStatus,ReceivedAt,SoldByUserId,WorkSessionId)
                VALUES(@DocumentId,@BusinessId,@WarehouseId,N'Online',@SeriesId,
                  @Number,N'CVI',N'00',@Consecutive,N'SalesReceipt',@Key,@Hash,
                  SYSDATETIMEOFFSET(),N'222222222222',9000,0,9000,0,
                  N'Completed',SYSDATETIMEOFFSET(),@UserId,@SessionId);
                INSERT dbo.SalesPayments
                  (DocumentId,PaymentNumber,MethodCode,Amount,RegisteredAt)
                VALUES(@DocumentId,1,N'Cash',9000,SYSDATETIMEOFFSET());
                """;
            command.Parameters.AddWithValue("@DocumentId", documentId);
            command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            command.Parameters.AddWithValue("@WarehouseId", fixture.WarehouseId);
            command.Parameters.AddWithValue("@SeriesId", fixture.OnlineSalesReceiptSeriesId);
            command.Parameters.AddWithValue("@Number", $"CVI-{documentId:N}");
            command.Parameters.AddWithValue("@Consecutive", (long)BitConverter.ToUInt32(documentId.ToByteArray(), 0) + 1L);
            command.Parameters.AddWithValue("@Key", $"sale-{documentId:N}");
            command.Parameters.Add("@Hash", System.Data.SqlDbType.Binary, 32).Value = new byte[32];
            command.Parameters.AddWithValue("@UserId", userId);
            command.Parameters.AddWithValue("@SessionId", opened.WorkSessionId);
            Assert.Equal(2, await command.ExecuteNonQueryAsync());
        }
        var closure = await CloseAsync(client, opened.WorkSessionId,
            $"close-{Guid.NewGuid():N}", new CloseWorkSessionRequest(0m, null,
                PaymentCounts: [new("Cash", 0m), new("Card", 9_000m), new("Transfer", 0m)]));
        var path = $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}";
        var page = await client.GetFromJsonAsync<WorkSessionPaymentVerificationPage>(
            $"{path}/payment-verifications/page?paymentMethodCode=Cash&page=1&pageSize=100");
        var sale = Assert.Single(page!.Items, item => item.MovementType == "Sale");
        var request = new ReconcileWorkSessionClosureRequest(
            closure.PaymentTotals.Where(item => item.RequiresCount)
                .Select(item => new ReconcileWorkSessionClosureLine(item.PaymentMethodCode,
                    item.PaymentMethodCode == "Card" ? 9_000m : 0m,
                    true, null)).ToArray(), [], null, [],
            [new WorkSessionPaymentCorrection(sale.VerificationKey, "Card", 9_000m,
                "El cliente pagó con débito", "DebitCard", "Visa", "APP-9000")]);
        using var message = new HttpRequestMessage(HttpMethod.Post, $"{path}/reconcile")
        { Content = JsonContent.Create(request) };
        message.Headers.Add("Idempotency-Key", $"reconcile-{Guid.NewGuid():N}");
        using var response = await client.SendAsync(message);
        response.EnsureSuccessStatusCode();
        var accepted = await response.Content.ReadFromJsonAsync<WorkSessionClosureReconciliationView>();
        Assert.Equal("Reconciled", accepted!.Status);

        var from = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1));
        var to = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1));
        var history = await client.GetFromJsonAsync<WorkSessionClosurePage>(
            $"/api/commerce/v1/work-sessions/closures?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}&status=Reconciled");
        var listed = Assert.Single(history!.Items, item => item.WorkSessionClosureId == closure.WorkSessionClosureId);
        Assert.Equal(-9_000m, listed.PaymentTotals.Single(item => item.PaymentMethodCode == "Cash").Difference);
        Assert.Equal(9_000m, listed.PaymentTotals.Single(item => item.PaymentMethodCode == "Card").Difference);
        Assert.Equal(0m, listed.PaymentTotals.Single(item => item.PaymentMethodCode == "Cash").ReconciledDifference);
        Assert.Equal(0m, listed.PaymentTotals.Single(item => item.PaymentMethodCode == "Card").ReconciledDifference);
    }

    [Fact]
    public async Task Closure_reconciliation_validates_all_verifications_across_server_pages()
    {
        var userId = await CreateUserAsync("work-session-paged-reconciliation");
        using var client = fixture.CreateUserClient(userId,
            WorkSessionPermissionCodes.Read, WorkSessionPermissionCodes.Close,
            WorkSessionPermissionCodes.ReadCashDifferences,
            WorkSessionPermissionCodes.ReconcileClosures, Auraly.Contracts.Authorization.CommercePermissionCodes.SalesCorrectPaymentMethods);
        var opened = await OpenAsync(client,
            new OpenWorkSessionRequest(fixture.BusinessId, fixture.WarehouseId, null, CostCenterId: fixture.BusinessId));
        var saleId = Guid.NewGuid();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                WITH numbers AS
                (
                    SELECT TOP(250) ROW_NUMBER() OVER(ORDER BY object_id) RowNumber
                    FROM sys.all_objects
                )
                INSERT dbo.WorkSessionMovements
                  (WorkSessionMovementId,WorkSessionId,DocumentId,PaymentNumber,
                   BusinessDate,MovementType,PaymentMethodCode,Amount,Reference,
                   SourceKey,OccurredAt,RecordedByUserId)
                SELECT NEWID(),@SessionId,NULL,NULL,CAST(SYSUTCDATETIME() AS date),
                  N'CashIn',N'Transfer',1,NULL,
                  CONCAT(N'test:bulk:',CONVERT(nvarchar(36),@SessionId),N':',RowNumber),
                  SYSUTCDATETIME(),@UserId FROM numbers;
                INSERT dbo.SalesDocuments
                  (DocumentId,BusinessId,WarehouseId,SourceMode,DocumentSeriesId,
                   DocumentNumber,DocumentPrefix,DocumentSeriesCode,DocumentConsecutive,
                   DocumentType,IdempotencyKey,PayloadHash,IssuedAt,
                   CustomerIdentification,UntaxedAmount,TaxAmount,PayableAmount,
                   CreditAmount,ProcessingStatus,ReceivedAt,SoldByUserId,WorkSessionId)
                VALUES(@SaleId,@BusinessId,@WarehouseId,N'Online',@SeriesId,
                  @SaleNumber,N'CVI',N'00',@Consecutive,N'SalesReceipt',@SaleKey,@Hash,
                  SYSDATETIMEOFFSET(),N'222222222222',9000,0,9000,0,
                  N'Completed',SYSDATETIMEOFFSET(),@UserId,@SessionId);
                INSERT dbo.SalesPayments
                  (DocumentId,PaymentNumber,MethodCode,Amount,RegisteredAt)
                VALUES(@SaleId,1,N'Transfer',9000,SYSDATETIMEOFFSET());
                """;
            command.Parameters.AddWithValue("@SessionId", opened.WorkSessionId);
            command.Parameters.AddWithValue("@UserId", userId);
            command.Parameters.AddWithValue("@SaleId", saleId);
            command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            command.Parameters.AddWithValue("@WarehouseId", fixture.WarehouseId);
            command.Parameters.AddWithValue("@SeriesId", fixture.OnlineSalesReceiptSeriesId);
            command.Parameters.AddWithValue("@SaleNumber", $"CVI-{saleId:N}");
            command.Parameters.AddWithValue("@Consecutive", (long)BitConverter.ToUInt32(saleId.ToByteArray(), 0) + 1L);
            command.Parameters.AddWithValue("@SaleKey", $"sale-{saleId:N}");
            command.Parameters.Add("@Hash", System.Data.SqlDbType.Binary, 32).Value = new byte[32];
            Assert.Equal(252, await command.ExecuteNonQueryAsync());
        }
        var closure = await CloseAsync(client, opened.WorkSessionId,
            $"close-{Guid.NewGuid():N}", new CloseWorkSessionRequest(0m, null,
                PaymentCounts: [new("Cash", 0m), new("Card", 0m),
                    new("Transfer", 9_250m)]));
        var path = $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}";
        var salePage = await client.GetFromJsonAsync<WorkSessionPaymentVerificationPage>(
            $"{path}/payment-verifications/page?movementType=Sale&page=1&pageSize=10");
        var sale = Assert.Single(salePage!.Items);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using (var preview = await client.PostAsJsonAsync($"{path}/payment-corrections/validate",
                   new[] { new WorkSessionPaymentCorrection(sale.VerificationKey, "Cash", 9_000m,
                       "La transferencia se recibió en efectivo", "Cash") }))
            Assert.True(preview.IsSuccessStatusCode, await preview.Content.ReadAsStringAsync());
        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1),
            $"La vista previa de una corrección tardó {watch.Elapsed.TotalMilliseconds:F0} ms con 251 movimientos.");
        var decisions = new List<WorkSessionPaymentVerificationDecision>();
        for (var pageNumber = 1; pageNumber <= 3; pageNumber++)
        {
            var page = await client.GetFromJsonAsync<WorkSessionPaymentVerificationPage>(
                $"{path}/payment-verifications/page?paymentMethodCode=Transfer&page={pageNumber}&pageSize=100");
            Assert.NotNull(page);
            Assert.Equal(251, page.TotalItems);
            Assert.Equal(pageNumber == 3 ? 51 : 100, page.Items.Count);
            decisions.AddRange(page.Items.Select(item =>
                new WorkSessionPaymentVerificationDecision(item.VerificationKey, "Verified")));
        }
        Assert.Equal(251, decisions.Select(item => item.VerificationKey).Distinct().Count());
        using var message = new HttpRequestMessage(HttpMethod.Post, $"{path}/reconcile")
        {
            Content = JsonContent.Create(new ReconcileWorkSessionClosureRequest(
                closure.PaymentTotals.Where(item => item.RequiresCount)
                    .Select(item => new ReconcileWorkSessionClosureLine(
                        item.PaymentMethodCode, item.NetAmount, true, null)).ToArray(),
                [], null, decisions))
        };
        message.Headers.Add("Idempotency-Key", $"reconcile-{Guid.NewGuid():N}");
        using var response = await client.SendAsync(message);
        response.EnsureSuccessStatusCode();
        var reconciliation = await response.Content.ReadFromJsonAsync<WorkSessionClosureReconciliationView>();
        Assert.NotNull(reconciliation);
        Assert.Equal("Reconciled", reconciliation.Status);
    }

    [Fact]
    public async Task Closure_reconciliation_accepts_a_negative_non_cash_net_from_outflows()
    {
        var userId = await CreateUserAsync("work-session-negative-transfer");
        using var client = fixture.CreateUserClient(userId,
            WorkSessionPermissionCodes.Read, WorkSessionPermissionCodes.Close,
            WorkSessionPermissionCodes.ReadCashDifferences,
            WorkSessionPermissionCodes.ReconcileClosures, Auraly.Contracts.Authorization.CommercePermissionCodes.SalesCorrectPaymentMethods);
        var opened = await OpenAsync(client,
            new OpenWorkSessionRequest(fixture.BusinessId, fixture.WarehouseId, null, CostCenterId: fixture.BusinessId));
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT dbo.WorkSessionMovements
                  (WorkSessionMovementId,WorkSessionId,DocumentId,PaymentNumber,
                   BusinessDate,MovementType,PaymentMethodCode,Amount,Reference,
                   SourceKey,OccurredAt,RecordedByUserId)
                VALUES(NEWID(),@SessionId,NULL,NULL,CAST(SYSUTCDATETIME() AS date),
                  N'CashOut',N'Transfer',-1000,NULL,@SourceKey,SYSUTCDATETIME(),@UserId);
                """;
            command.Parameters.AddWithValue("@SessionId", opened.WorkSessionId);
            command.Parameters.AddWithValue("@UserId", userId);
            command.Parameters.AddWithValue("@SourceKey", $"test:negative-transfer:{opened.WorkSessionId:N}");
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        var closure = await CloseAsync(client, opened.WorkSessionId,
            $"close-{Guid.NewGuid():N}", new CloseWorkSessionRequest(0m, null,
                PaymentCounts: [new("Cash", 0m), new("Card", 0m),
                    new("Transfer", 0m)]));
        var path = $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}";
        var page = await client.GetFromJsonAsync<WorkSessionPaymentVerificationPage>(
            $"{path}/payment-verifications/page?paymentMethodCode=Transfer&page=1&pageSize=100");
        var transfer = Assert.Single(page!.Items);
        Assert.Equal(-1000m, transfer.Amount);
        using var message = new HttpRequestMessage(HttpMethod.Post, $"{path}/reconcile")
        {
            Content = JsonContent.Create(new ReconcileWorkSessionClosureRequest(
                closure.PaymentTotals.Where(item => item.RequiresCount)
                    .Select(item => new ReconcileWorkSessionClosureLine(
                        item.PaymentMethodCode, item.NetAmount, true, null)).ToArray(),
                [], null,
                [new WorkSessionPaymentVerificationDecision(transfer.VerificationKey, "Verified")]))
        };
        message.Headers.Add("Idempotency-Key", $"reconcile-{Guid.NewGuid():N}");
        using var response = await client.SendAsync(message);
        response.EnsureSuccessStatusCode();
        var reconciliation = await response.Content.ReadFromJsonAsync<WorkSessionClosureReconciliationView>();
        Assert.NotNull(reconciliation);
        Assert.Equal("Reconciled", reconciliation.Status);
        Assert.Equal(-1000m, reconciliation.Lines.Single(line =>
            line.PaymentMethodCode == "Transfer").VerifiedAmount);
        Assert.Equal("Pending", reconciliation.AccountingStatus);
        await using var postingConnection = new SqlConnection(fixture.ConnectionString);
        await postingConnection.OpenAsync();
        await using var posting = postingConnection.CreateCommand();
        posting.CommandText = """
            SELECT Status FROM dbo.AccountingPostingJobs
            WHERE SourceDocumentId=@ReconciliationId
              AND SourceDocumentType=N'WorkSessionClosureReconciliation';
            """;
        posting.Parameters.AddWithValue("@ReconciliationId", reconciliation.ReconciliationId);
        Assert.Equal("Posted", (string?)await posting.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Closure_correction_rejects_changes_to_the_cash_movement_amount()
    {
        var userId = await CreateUserAsync("work-session-correct-cash");
        using var client = fixture.CreateUserClient(userId,
            WorkSessionPermissionCodes.Read, WorkSessionPermissionCodes.Close,
            WorkSessionPermissionCodes.ManageCash,
            WorkSessionPermissionCodes.ReadCashDifferences,
            WorkSessionPermissionCodes.ReconcileClosures, Auraly.Contracts.Authorization.CommercePermissionCodes.SalesCorrectPaymentMethods);
        var opened = await OpenAsync(client,
            new OpenWorkSessionRequest(fixture.BusinessId, fixture.WarehouseId, null, CostCenterId: fixture.BusinessId));
        var reasons = await client.GetFromJsonAsync<CashMovementReasonView[]>(
            $"/api/commerce/v1/work-sessions/cash-reasons?businessId={fixture.BusinessId:D}&direction=In");
        var reason = Assert.Single(reasons!, value => value.Code == "OTHER_INCOME");
        var documentId = Guid.NewGuid();
        using (var message = new HttpRequestMessage(HttpMethod.Post,
                   $"/api/commerce/v1/work-sessions/{opened.WorkSessionId:D}/cash-movements")
               {
                   Content = JsonContent.Create(new ConfirmCashMovementRequest(
                       documentId, fixture.BusinessId, opened.WorkSessionId,
                       reason.ReasonId, 5_000m, DateTimeOffset.UtcNow,
                       "Corrección de prueba", null, fixture.BusinessId))
               })
        {
            message.Headers.Add("Idempotency-Key", $"cash-{documentId:N}");
            using var response = await client.SendAsync(message);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        }
        var closure = await CloseAsync(client, opened.WorkSessionId,
            $"close-{Guid.NewGuid():N}", new CloseWorkSessionRequest(7_000m, null));
        var path = $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}";
        var items = await client.GetFromJsonAsync<WorkSessionPaymentVerificationItem[]>(
            $"{path}/payment-verifications");
        var cash = Assert.Single(items!, item => item.MovementType == "CashIn");
        using var reconciliationRequest = new HttpRequestMessage(HttpMethod.Post, $"{path}/reconcile")
        {
            Content = JsonContent.Create(new ReconcileWorkSessionClosureRequest(
                closure.PaymentTotals.Where(item => item.RequiresCount)
                    .Select(item => new ReconcileWorkSessionClosureLine(item.PaymentMethodCode,
                        item.PaymentMethodCode == "Cash" ? 7_000m : item.NetAmount,
                        true, null)).ToArray(), [], "Ingreso contado",
                [new WorkSessionPaymentVerificationDecision(cash.VerificationKey, "Verified")],
                [new WorkSessionPaymentCorrection(cash.VerificationKey, "Cash", 7_000m,
                    "Se recibieron dos mil más")]))
        };
        reconciliationRequest.Headers.Add("Idempotency-Key", $"correct-{Guid.NewGuid():N}");
        using var accepted = await client.SendAsync(reconciliationRequest);
        Assert.Equal(HttpStatusCode.BadRequest, accepted.StatusCode);
        Assert.Contains("importe original", await accepted.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        await using var verifyConnection = new SqlConnection(fixture.ConnectionString);
        await verifyConnection.OpenAsync();
        await using var verify = verifyConnection.CreateCommand();
        verify.CommandText = """
            SELECT Amount FROM dbo.CashMovementDocuments WHERE DocumentId=@Source;
            SELECT COUNT(*) FROM dbo.WorkSessionClosureReconciliations WHERE WorkSessionClosureId=@Closure;
            """;
        verify.Parameters.AddWithValue("@Source", documentId);
        verify.Parameters.AddWithValue("@Closure", closure.WorkSessionClosureId);
        await using var row = await verify.ExecuteReaderAsync();
        Assert.True(await row.ReadAsync());
        Assert.Equal(5_000m, row.GetDecimal(0));
        await row.NextResultAsync(); Assert.True(await row.ReadAsync());
        Assert.Equal(0, row.GetInt32(0));
    }

    [Fact]
    public async Task Closure_correction_keeps_the_customer_payment_and_balance_amounts()
    {
        var userId = await CreateUserAsync("work-session-correct-receivable");
        using var client = fixture.CreateUserClient(userId,
            WorkSessionPermissionCodes.Read, WorkSessionPermissionCodes.Close,
            WorkSessionPermissionCodes.ReadCashDifferences,
            WorkSessionPermissionCodes.ReconcileClosures, Auraly.Contracts.Authorization.CommercePermissionCodes.SalesCorrectPaymentMethods);
        var opened = await OpenAsync(client,
            new OpenWorkSessionRequest(fixture.BusinessId, fixture.WarehouseId, null, CostCenterId: fixture.BusinessId));
        var customerId = await CreateCustomerAsync(userId, "Cliente de corrección");
        var invoiceNumber = $"CVI-{Guid.NewGuid():N}"[..20];
        await InsertCreditSaleAsync(opened.WorkSessionId, userId, customerId, invoiceNumber, 10_000m);
        var paymentId = Guid.NewGuid();
        var receivableId = Guid.NewGuid();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DECLARE @SaleId uniqueidentifier,@SeriesId uniqueidentifier;
                SELECT @SaleId=DocumentId FROM dbo.SalesDocuments WHERE BusinessId=@BusinessId
                  AND DocumentNumber=@InvoiceNumber;
                SELECT TOP(1) @SeriesId=DocumentSeriesId FROM dbo.DocumentSeries
                  WHERE BusinessId=@BusinessId AND DocumentType=N'ReceivablePayment'
                    AND DeviceId IS NULL AND IsActive=1;
                IF @SeriesId IS NULL
                BEGIN
                  SET @SeriesId=NEWID();
                  INSERT dbo.DocumentSeries(DocumentSeriesId,BusinessId,DeviceId,
                    DocumentType,Prefix,SeriesCode,Padding,RangeStart,RangeEnd,
                    IsOfflineCapable,IsActive,CreatedAt)
                  VALUES(@SeriesId,@BusinessId,NULL,N'ReceivablePayment',N'RCC',N'00',
                    8,1,99999999,0,1,SYSDATETIMEOFFSET());
                END;
                INSERT dbo.AccountingPostingJobs(AccountingPostingJobId,TenantId,BusinessId,
                  SourceDocumentId,SourceDocumentType,SourcePayloadHash,OccurredAt,
                  Status,AttemptCount,CreatedAt)
                VALUES(NEWID(),@TenantId,@BusinessId,@SaleId,N'SalesReceipt',
                  CONVERT(binary(32),0),SYSDATETIMEOFFSET(),N'Posted',1,SYSDATETIMEOFFSET());
                INSERT dbo.Receivables(ReceivableId,BusinessId,CustomerId,PartySiteId,
                  SourceDocumentId,SourceDocumentType,DocumentNumber,CurrencyCode,
                  OriginalAmount,OutstandingAmount,DueDate,Status,CreatedAt)
                SELECT @ReceivableId,@BusinessId,@CustomerId,sale.CustomerPartySiteId,
                  @SaleId,N'SalesReceipt',@InvoiceNumber,N'COP',10000,5000,
                  DATEADD(day,30,SYSDATETIMEOFFSET()),N'PartiallyPaid',SYSDATETIMEOFFSET()
                FROM dbo.SalesDocuments sale WHERE sale.DocumentId=@SaleId;
                INSERT dbo.CustomerPayments(PaymentId,BusinessId,CustomerId,WorkSessionId,
                  DocumentSeriesId,DocumentNumber,DocumentPrefix,DocumentSeriesCode,
                  DocumentConsecutive,IdempotencyKey,PayloadHash,PaidAt,CurrencyCode,
                  TotalAmount,Status,ConfirmedByUserId,AcceptedAt,ProcessedAt)
                VALUES(@PaymentId,@BusinessId,@CustomerId,@SessionId,@SeriesId,@PaymentNumber,
                  N'RCC',N'00',@Consecutive,@IdempotencyKey,CONVERT(binary(32),0),
                  SYSDATETIMEOFFSET(),N'COP',5000,N'Processed',@UserId,
                  SYSDATETIMEOFFSET(),SYSDATETIMEOFFSET());
                INSERT dbo.CustomerPaymentTenders(PaymentId,LineNumber,MethodCode,Amount)
                VALUES(@PaymentId,1,N'Cash',5000);
                INSERT dbo.CustomerPaymentApplications(PaymentId,LineNumber,ReceivableId,Amount,AppliedAt)
                VALUES(@PaymentId,1,@ReceivableId,5000,SYSDATETIMEOFFSET());
                INSERT dbo.WorkSessionMovements(WorkSessionMovementId,WorkSessionId,DocumentId,
                  PaymentNumber,BusinessDate,MovementType,PaymentMethodCode,Amount,
                  SourceKey,OccurredAt,RecordedByUserId)
                VALUES(NEWID(),@SessionId,@PaymentId,NULL,CONVERT(date,SYSDATETIMEOFFSET()),
                  N'ReceivablePayment',N'Cash',5000,@SourceKey,SYSDATETIMEOFFSET(),@UserId);
                """;
            command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            command.Parameters.AddWithValue("@SessionId", opened.WorkSessionId);
            command.Parameters.AddWithValue("@CustomerId", customerId);
            command.Parameters.AddWithValue("@InvoiceNumber", invoiceNumber);
            command.Parameters.AddWithValue("@ReceivableId", receivableId);
            command.Parameters.AddWithValue("@PaymentId", paymentId);
            command.Parameters.AddWithValue("@PaymentNumber", $"RCC-{paymentId:N}"[..20]);
            command.Parameters.AddWithValue("@Consecutive", (long)BitConverter.ToUInt32(paymentId.ToByteArray(), 0) + 1);
            command.Parameters.AddWithValue("@IdempotencyKey", $"payment-{paymentId:N}");
            command.Parameters.AddWithValue("@SourceKey", $"receivable-payment:{paymentId:N}:1");
            command.Parameters.AddWithValue("@UserId", userId);
            await command.ExecuteNonQueryAsync();
        }
        var closure = await CloseAsync(client, opened.WorkSessionId,
            $"close-{Guid.NewGuid():N}", new CloseWorkSessionRequest(7_000m, null));
        var path = $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}";
        var items = await client.GetFromJsonAsync<WorkSessionPaymentVerificationItem[]>(
            $"{path}/payment-verifications");
        var collection = Assert.Single(items!, item => item.MovementType == "ReceivablePayment");
        Assert.Equal("Cliente de corrección", collection.CounterpartyName);
        Assert.StartsWith("RCC-", collection.DocumentNumber);
        Assert.DoesNotContain("receivable-payment:", collection.DocumentNumber);
        var collectionPage = await client.GetFromJsonAsync<WorkSessionPaymentVerificationPage>(
            $"{path}/payment-verifications/page?movementType=ReceivablePayment&page=1&pageSize=10");
        Assert.Equal(collection.CounterpartyName, Assert.Single(collectionPage!.Items).CounterpartyName);
        Assert.Equal(collection.DocumentNumber, collectionPage.Items[0].DocumentNumber);
        await AssertBoundedVerificationPagesAsync(client, path, "ReceivablePayment");
        var creditSale = Assert.Single(items!, item => item.MovementType == "CreditSale");
        using (var invalid = await client.PostAsJsonAsync($"{path}/payment-corrections/validate",
                   new[] { new WorkSessionPaymentCorrection(collection.VerificationKey, "Cash", 11_000m,
                       "Importe superior al saldo") }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Contains("importe", await invalid.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }
        using (var valid = await client.PostAsJsonAsync($"{path}/payment-corrections/validate",
                   new[] { new WorkSessionPaymentCorrection(collection.VerificationKey, "Cash", 7_000m,
                       "Cobro real corregido") }))
            Assert.Equal(HttpStatusCode.BadRequest, valid.StatusCode);
        var beforeReconciliation = await client.GetFromJsonAsync<WorkSessionPaymentVerificationItem[]>(
            $"{path}/payment-verifications");
        Assert.Null(Assert.Single(beforeReconciliation!, item => item.VerificationKey == collection.VerificationKey)
            .CorrectedAmount);
        using var message = new HttpRequestMessage(HttpMethod.Post, $"{path}/reconcile")
        {
            Content = JsonContent.Create(new ReconcileWorkSessionClosureRequest(
                closure.PaymentTotals.Where(item => item.RequiresCount)
                    .Select(item => new ReconcileWorkSessionClosureLine(item.PaymentMethodCode,
                        item.PaymentMethodCode == "Cash" ? 7_000m : item.NetAmount,
                        true, null)).ToArray(), [], null,
                [new(collection.VerificationKey, "Verified"),
                 new(creditSale.VerificationKey, "Verified")],
                [new(collection.VerificationKey, "Cash", 7_000m, "Cobro real corregido")]))
        };
        message.Headers.Add("Idempotency-Key", $"correct-{Guid.NewGuid():N}");
        using var accepted = await client.SendAsync(message);
        Assert.Equal(HttpStatusCode.BadRequest, accepted.StatusCode);
        Assert.Contains("importe original", await accepted.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        await using var verifyConnection = new SqlConnection(fixture.ConnectionString);
        await verifyConnection.OpenAsync();
        await using var verify = verifyConnection.CreateCommand();
        verify.CommandText = """
            SELECT OutstandingAmount FROM dbo.Receivables WHERE ReceivableId=@Source;
            SELECT COUNT(*) FROM dbo.WorkSessionClosureReconciliations WHERE WorkSessionClosureId=@Closure;
            """;
        verify.Parameters.AddWithValue("@Source", receivableId);
        verify.Parameters.AddWithValue("@Closure", closure.WorkSessionClosureId);
        await using var row = await verify.ExecuteReaderAsync();
        Assert.True(await row.ReadAsync());
        Assert.Equal(5_000m, row.GetDecimal(0));
        await row.NextResultAsync(); Assert.True(await row.ReadAsync());
        Assert.Equal(0, row.GetInt32(0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closure_correction_keeps_the_supplier_payment_and_balance_amounts(bool frozenAccount)
    {
        Guid? acceptedAccount = null;
        if (frozenAccount)
        {
            using var configuration = fixture.CreateAdminClient(AccountingPermissionCodes.Configure);
            acceptedAccount = (await PortfolioOriginalAccountScenario.CreateCashAuxiliaryAsync(fixture, configuration)).AccountId;
        }
        var userId = await CreateUserAsync("work-session-correct-payable");
        using var client = fixture.CreateUserClient(userId,
            WorkSessionPermissionCodes.Read, WorkSessionPermissionCodes.Close,
            WorkSessionPermissionCodes.ReadCashDifferences,
            WorkSessionPermissionCodes.ReconcileClosures, Auraly.Contracts.Authorization.CommercePermissionCodes.SalesCorrectPaymentMethods);
        var opened = await OpenAsync(client,
            new OpenWorkSessionRequest(fixture.BusinessId, fixture.WarehouseId, null, 5_000m, CostCenterId: fixture.BusinessId));
        var paymentId = Guid.NewGuid();
        var payableId = Guid.NewGuid();
        var sourceId = Guid.NewGuid();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                DECLARE @SeriesId uniqueidentifier;
                SELECT TOP(1) @SeriesId=DocumentSeriesId FROM dbo.DocumentSeries
                  WHERE BusinessId=@BusinessId AND DocumentType=N'PayablePayment'
                    AND DeviceId IS NULL AND IsActive=1;
                IF @SeriesId IS NULL
                BEGIN
                  SET @SeriesId=NEWID();
                  INSERT dbo.DocumentSeries(DocumentSeriesId,BusinessId,DeviceId,
                    DocumentType,Prefix,SeriesCode,Padding,RangeStart,RangeEnd,
                    IsOfflineCapable,IsActive,CreatedAt)
                  VALUES(@SeriesId,@BusinessId,NULL,N'PayablePayment',N'PGC',N'00',
                    8,1,99999999,0,1,SYSDATETIMEOFFSET());
                END;
                INSERT dbo.AccountingPostingJobs(AccountingPostingJobId,TenantId,BusinessId,
                  SourceDocumentId,SourceDocumentType,SourcePayloadHash,OccurredAt,
                  Status,AttemptCount,CreatedAt)
                VALUES(NEWID(),@TenantId,@BusinessId,@SourceId,N'GoodsReceipt',
                  CONVERT(binary(32),0),SYSDATETIMEOFFSET(),N'Posted',1,SYSDATETIMEOFFSET());
                INSERT dbo.Payables(PayableId,BusinessId,SupplierId,SourceDocumentId,
                  SourceDocumentType,DocumentNumber,CurrencyCode,OriginalAmount,
                  OutstandingAmount,DueDate,Status,CreatedAt)
                VALUES(@PayableId,@BusinessId,@SupplierId,@SourceId,N'GoodsReceipt',
                  @InvoiceNumber,N'COP',10000,5000,DATEADD(day,30,SYSDATETIMEOFFSET()),
                  N'PartiallyPaid',SYSDATETIMEOFFSET());
                INSERT dbo.SupplierPayments(PaymentId,BusinessId,WorkSessionId,SupplierId,
                  DocumentSeriesId,DocumentNumber,DocumentPrefix,DocumentSeriesCode,
                  DocumentConsecutive,IdempotencyKey,PayloadHash,PaidAt,CurrencyCode,
                  TotalAmount,Status,ConfirmedByUserId,AcceptedAt,ProcessedAt)
                VALUES(@PaymentId,@BusinessId,@SessionId,@SupplierId,@SeriesId,
                  @PaymentNumber,N'PGC',N'00',@Consecutive,@IdempotencyKey,
                  CONVERT(binary(32),0),SYSDATETIMEOFFSET(),N'COP',5000,N'Processed',
                  @UserId,SYSDATETIMEOFFSET(),SYSDATETIMEOFFSET());
                INSERT dbo.SupplierPaymentTenders(PaymentId,LineNumber,MethodCode,Amount,AccountId,SourceLineId)
                VALUES(@PaymentId,1,N'Cash',5000,@AcceptedAccount,CASE WHEN @AcceptedAccount IS NOT NULL THEN NEWID() END);
                INSERT dbo.SupplierPaymentApplications(PaymentId,LineNumber,PayableId,Amount,AppliedAt)
                VALUES(@PaymentId,1,@PayableId,5000,SYSDATETIMEOFFSET());
                INSERT dbo.WorkSessionMovements(WorkSessionMovementId,WorkSessionId,DocumentId,
                  PaymentNumber,BusinessDate,MovementType,PaymentMethodCode,Amount,
                  SourceKey,OccurredAt,RecordedByUserId)
                VALUES(NEWID(),@SessionId,@PaymentId,NULL,CONVERT(date,SYSDATETIMEOFFSET()),
                  N'PayablePayment',N'Cash',-5000,@SourceKey,SYSDATETIMEOFFSET(),@UserId);
                """;
            command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            command.Parameters.AddWithValue("@SessionId", opened.WorkSessionId);
            command.Parameters.AddWithValue("@SupplierId", fixture.SupplierId);
            command.Parameters.AddWithValue("@SourceId", sourceId);
            command.Parameters.AddWithValue("@PayableId", payableId);
            command.Parameters.AddWithValue("@PaymentId", paymentId);
            command.Parameters.Add("@AcceptedAccount", SqlDbType.UniqueIdentifier).Value = (object?)acceptedAccount ?? DBNull.Value;
            command.Parameters.AddWithValue("@InvoiceNumber", $"RC-{sourceId:N}"[..20]);
            command.Parameters.AddWithValue("@PaymentNumber", $"PGC-{paymentId:N}"[..20]);
            command.Parameters.AddWithValue("@Consecutive", (long)BitConverter.ToUInt32(paymentId.ToByteArray(), 0) + 1);
            command.Parameters.AddWithValue("@IdempotencyKey", $"payment-{paymentId:N}");
            command.Parameters.AddWithValue("@SourceKey", $"payable-payment:{paymentId:N}:1");
            command.Parameters.AddWithValue("@UserId", userId);
            await command.ExecuteNonQueryAsync();
        }
        var closure = await CloseAsync(client, opened.WorkSessionId,
            $"close-{Guid.NewGuid():N}", new CloseWorkSessionRequest(2_000m, null));
        var path = $"/api/commerce/v1/work-sessions/closures/{closure.WorkSessionClosureId:D}";
        var items = await client.GetFromJsonAsync<WorkSessionPaymentVerificationItem[]>(
            $"{path}/payment-verifications");
        var payment = Assert.Single(items!, item => item.MovementType == "PayablePayment");
        await using var supplierConnection = new SqlConnection(fixture.ConnectionString);
        await supplierConnection.OpenAsync();
        await using var supplierName = supplierConnection.CreateCommand();
        supplierName.CommandText = """
            SELECT COALESCE(NULLIF(party.DisplayName,N''),NULLIF(party.LegalName,N''),
                NULLIF(party.Identification,N''))
            FROM dbo.SupplierPayments payment
            JOIN dbo.Suppliers supplier ON supplier.SupplierId=payment.SupplierId
            JOIN dbo.Parties party ON party.PartyId=supplier.PartyId
            WHERE payment.PaymentId=@PaymentId AND payment.BusinessId=@BusinessId;
            """;
        supplierName.Parameters.AddWithValue("@PaymentId", paymentId);
        supplierName.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        var expectedSupplierName = Assert.IsType<string>(await supplierName.ExecuteScalarAsync());
        Assert.False(string.IsNullOrWhiteSpace(expectedSupplierName));
        Assert.Equal(expectedSupplierName, payment.CounterpartyName);
        Assert.StartsWith("PGC-", payment.DocumentNumber);
        Assert.DoesNotContain("payable-payment:", payment.DocumentNumber);
        var paymentPage = await client.GetFromJsonAsync<WorkSessionPaymentVerificationPage>(
            $"{path}/payment-verifications/page?movementType=PayablePayment&page=1&pageSize=10");
        Assert.Equal(payment.CounterpartyName, Assert.Single(paymentPage!.Items).CounterpartyName);
        Assert.Equal(payment.DocumentNumber, paymentPage.Items[0].DocumentNumber);
        await AssertBoundedVerificationPagesAsync(client, path, "PayablePayment");
        using var message = new HttpRequestMessage(HttpMethod.Post, $"{path}/reconcile")
        {
            Content = JsonContent.Create(new ReconcileWorkSessionClosureRequest(
                closure.PaymentTotals.Where(item => item.RequiresCount)
                    .Select(item => new ReconcileWorkSessionClosureLine(item.PaymentMethodCode,
                        item.PaymentMethodCode == "Cash" ? 2_000m : item.NetAmount,
                        true, null)).ToArray(), [], null,
                [new(payment.VerificationKey, "Verified")],
                [new(payment.VerificationKey, "Cash", -3_000m, "Pago real corregido")]))
        };
        message.Headers.Add("Idempotency-Key", $"correct-{Guid.NewGuid():N}");
        using var accepted = await client.SendAsync(message);
        Assert.Equal(HttpStatusCode.BadRequest, accepted.StatusCode);
        Assert.Contains("importe original", await accepted.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        await using var verifyConnection = new SqlConnection(fixture.ConnectionString);
        await verifyConnection.OpenAsync();
        await using var verify = verifyConnection.CreateCommand();
        verify.CommandText = """
            SELECT OutstandingAmount FROM dbo.Payables WHERE PayableId=@Source;
            SELECT COUNT(*) FROM dbo.WorkSessionClosureReconciliations WHERE WorkSessionClosureId=@Closure;
            """;
        verify.Parameters.AddWithValue("@Source", payableId);
        verify.Parameters.AddWithValue("@Closure", closure.WorkSessionClosureId);
        await using var row = await verify.ExecuteReaderAsync();
        Assert.True(await row.ReadAsync());
        Assert.Equal(5_000m, row.GetDecimal(0));
        await row.NextResultAsync(); Assert.True(await row.ReadAsync());
        Assert.Equal(0, row.GetInt32(0));
    }

    private async Task AssertBoundedVerificationPagesAsync(HttpClient client, string path, string kind)
    {
        foreach (var filter in new[] { "page=1&pageSize=1", $"movementType={kind}&page=1&pageSize=10" })
        {
            var times = new List<double>();
            var sqlTimes = new Dictionary<string, List<double>>();
            for (var sample = 0; sample <= 20; sample++)
            {
                using var counter = new InventoryBalanceProcessingTests.CommandCounter(
                    new SqlConnectionStringBuilder(fixture.ConnectionString).InitialCatalog,
                    commandFilter: command => command.CommandText.Contains("INTO #EligibleMovements FROM EligibleMovements", StringComparison.Ordinal)
                        || command.CommandText.Contains("WHERE closure.WorkSessionClosureId=@ClosureId AND business.TenantId=@TenantId;", StringComparison.Ordinal),
                    afterExecute: (command, elapsed) =>
                    {
                        if (sample == 0) return;
                        var stage = command.CommandText.Contains("INTO #EligibleMovements FROM EligibleMovements", StringComparison.Ordinal)
                            ? "page" : "scope";
                        if (!sqlTimes.TryGetValue(stage, out var measurements)) sqlTimes.Add(stage, measurements = []);
                        measurements.Add(elapsed);
                    });
                var timer = Stopwatch.StartNew();
                var page = await client.GetFromJsonAsync<WorkSessionPaymentVerificationPage>($"{path}/payment-verifications/page?{filter}");
                timer.Stop();
                Assert.Equal(2, counter.Count);
                Assert.NotNull(page);
                Assert.NotEmpty(page.Items);
                Assert.True(page.Items.Count <= page.PageSize);
                if (sample > 0) times.Add(timer.Elapsed.TotalMilliseconds);
            }
            var p95 = times.Order().ElementAt((int)Math.Ceiling(times.Count * .95) - 1);
            output.WriteLine("Conciliación {0}, {1}: p95 {2:F1} ms, 2 SQL, 20 muestras.", kind, filter, p95);
            foreach (var (stage, measurements) in sqlTimes)
                output.WriteLine("SQL {0}: p95 {1:F1} ms.", stage,
                    measurements.Order().ElementAt((int)Math.Ceiling(measurements.Count * .95) - 1));
            Assert.True(p95 < 2000, $"La página de conciliación {kind}, {filter} superó dos segundos: p95 {p95:F1} ms.");
        }
    }

    private static async Task<WorkSessionView> OpenAsync(
        HttpClient client,
        OpenWorkSessionRequest request)
    {
        using var response = await client.PostAsJsonAsync(
            "/api/commerce/v1/work-sessions/current", request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<WorkSessionView>()
            ?? throw new InvalidOperationException("The work session response is empty.");
    }

    private static async Task<WorkSessionClosureView> CloseAsync(
        HttpClient client,
        Guid workSessionId,
        string key,
        CloseWorkSessionRequest request)
    {
        using var message = CreateCloseRequest(workSessionId, key, request);
        using var response = await client.SendAsync(message);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<WorkSessionClosureView>()
            ?? throw new InvalidOperationException("The closure response is empty.");
    }

    private static HttpRequestMessage CreateCloseRequest(
        Guid workSessionId,
        string key,
        CloseWorkSessionRequest request)
    {
        var message = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/commerce/v1/work-sessions/{workSessionId:D}/close")
        {
            Content = JsonContent.Create(request)
        };
        message.Headers.Add("Idempotency-Key", key);
        return message;
    }

    private static HttpRequestMessage CreateDeviceOpenRequest(
        Guid deviceId,
        string deviceSecret,
        RegisterDeviceWorkSessionRequest request)
    {
        var message = new HttpRequestMessage(
            HttpMethod.Post, "/api/pos/v1/work-sessions/opened")
        {
            Content = JsonContent.Create(request)
        };
        message.Headers.Add("X-Auraly-Device-Id", deviceId.ToString("D"));
        message.Headers.Add("X-Auraly-Device-Secret", deviceSecret);
        return message;
    }

    private Task<Guid> CreateUserAsync(string prefix) => fixture.CreateWorkSessionUserAsync(prefix);

    private async Task<Guid> CreateCustomerAsync(Guid userId, string name)
    {
        var partyId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DECLARE @CountryId UNIQUEIDENTIFIER,@DivisionId UNIQUEIDENTIFIER,@CityId UNIQUEIDENTIFIER;
            SELECT TOP(1) @CountryId=country.CountryId,
                          @DivisionId=division.AdministrativeDivisionId,
                          @CityId=city.CityId
            FROM dbo.Cities city
            INNER JOIN dbo.AdministrativeDivisions division
              ON division.AdministrativeDivisionId=city.AdministrativeDivisionId
            INNER JOIN dbo.Countries country ON country.CountryId=division.CountryId
            WHERE city.IsActive=1 AND division.IsActive=1 AND country.IsActive=1;

            INSERT dbo.Parties
              (PartyId,TenantId,PartyType,DisplayName,CompletionStatus,IsActive,
               CreatedBy,CreatedAt)
            VALUES(@PartyId,@TenantId,N'Organization',@Name,N'Incomplete',1,
                   @UserId,SYSDATETIMEOFFSET());
            INSERT dbo.Customers
              (CustomerId,PartyId,TenantId,RequiresElectronicInvoice,IsActive,
               CreatedBy,CreatedAt)
            VALUES(@CustomerId,@PartyId,@TenantId,0,1,@UserId,SYSDATETIMEOFFSET());
            INSERT dbo.PartySites(
              PartySiteId,PartyId,Code,Name,CountryId,AdministrativeDivisionId,
              CityId,AddressLine,IsPrimary,IsActive,CreatedBy,CreatedAt)
            VALUES(NEWID(),@PartyId,N'PRINCIPAL',N'Principal',@CountryId,@DivisionId,
                   @CityId,N'Dirección de prueba',1,1,@UserId,SYSDATETIMEOFFSET());
            """;
        command.Parameters.AddWithValue("@PartyId", partyId);
        command.Parameters.AddWithValue("@CustomerId", customerId);
        command.Parameters.AddWithValue("@TenantId", fixture.TenantId);
        command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        command.Parameters.AddWithValue("@UserId", userId);
        command.Parameters.AddWithValue("@Name", name);
        Assert.Equal(3, await command.ExecuteNonQueryAsync());
        return customerId;
    }

    private async Task InsertCreditSaleAsync(
        Guid workSessionId,
        Guid userId,
        Guid customerId,
        string documentNumber,
        decimal amount)
    {
        var documentId = Guid.NewGuid();
        var consecutive = (long)BitConverter.ToUInt32(documentId.ToByteArray(), 0) + 1L;
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT dbo.SalesDocuments
              (DocumentId,BusinessId,WarehouseId,SourceMode,DocumentSeriesId,
               DocumentNumber,DocumentPrefix,DocumentSeriesCode,DocumentConsecutive,
               DocumentType,IdempotencyKey,PayloadHash,IssuedAt,
               CustomerIdentification,CustomerId,CustomerPartySiteId,
               UntaxedAmount,TaxAmount,PayableAmount,
               CreditAmount,CreditDueDate,ProcessingStatus,ReceivedAt,SoldByUserId,
               WorkSessionId)
            VALUES
              (@DocumentId,@BusinessId,@WarehouseId,N'Online',@DocumentSeriesId,
               @DocumentNumber,N'CVI',N'00',@Consecutive,
               N'SalesReceipt',@IdempotencyKey,@PayloadHash,SYSDATETIMEOFFSET(),
               N'900123456',@CustomerId,
               (SELECT TOP(1) site.PartySiteId
                FROM dbo.Customers customer
                INNER JOIN dbo.PartySites site ON site.PartyId=customer.PartyId
                WHERE customer.CustomerId=@CustomerId AND site.IsActive=1
                ORDER BY site.IsPrimary DESC,site.CreatedAt,site.PartySiteId),
               @Amount,0,@Amount,
               @Amount,DATEADD(day,30,SYSDATETIMEOFFSET()),N'Processed',
               SYSDATETIMEOFFSET(),@UserId,@WorkSessionId);
            """;
        command.Parameters.AddWithValue("@DocumentId", documentId);
        command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        command.Parameters.AddWithValue("@WarehouseId", fixture.WarehouseId);
        command.Parameters.AddWithValue("@DocumentSeriesId", fixture.OnlineSalesReceiptSeriesId);
        command.Parameters.AddWithValue("@DocumentNumber", documentNumber);
        command.Parameters.AddWithValue("@Consecutive", consecutive);
        command.Parameters.AddWithValue("@IdempotencyKey", $"credit-{documentId:N}");
        command.Parameters.Add("@PayloadHash", System.Data.SqlDbType.Binary, 32).Value = new byte[32];
        command.Parameters.AddWithValue("@CustomerId", customerId);
        command.Parameters.AddWithValue("@Amount", amount);
        command.Parameters.AddWithValue("@UserId", userId);
        command.Parameters.AddWithValue("@WorkSessionId", workSessionId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private async Task InsertMovementsAsync(Guid workSessionId, Guid userId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT dbo.WorkSessionMovements
              (WorkSessionMovementId,WorkSessionId,DocumentId,PaymentNumber,
               BusinessDate,MovementType,PaymentMethodCode,Amount,Reference,
               SourceKey,OccurredAt,RecordedByUserId)
            VALUES
              (NEWID(),@SessionId,NULL,NULL,CAST(SYSUTCDATETIME() AS date),
               N'CashIn',N'Cash',100000,NULL,N'test:cash-in',SYSUTCDATETIME(),@UserId),
              (NEWID(),@SessionId,NULL,NULL,CAST(SYSUTCDATETIME() AS date),
               N'CashOut',N'Cash',-20000,NULL,N'test:cash-out',SYSUTCDATETIME(),@UserId),
              (NEWID(),@SessionId,NULL,NULL,CAST(SYSUTCDATETIME() AS date),
               N'CashIn',N'DebitCard',30000,NULL,N'test:debit-card',SYSUTCDATETIME(),@UserId),
              (NEWID(),@SessionId,NULL,NULL,CAST(SYSUTCDATETIME() AS date),
               N'CashIn',N'CreditCard',20000,NULL,N'test:credit-card',SYSUTCDATETIME(),@UserId),
              (NEWID(),@SessionId,NULL,NULL,CAST(SYSUTCDATETIME() AS date),
               N'CashIn',N'Transfer',10000,N'Comprobante 10.000',N'test:transfer-10',SYSUTCDATETIME(),@UserId),
              (NEWID(),@SessionId,NULL,NULL,CAST(SYSUTCDATETIME() AS date),
               N'CashIn',N'Transfer',20000,N'Comprobante 20.000',N'test:transfer-20',SYSUTCDATETIME(),@UserId);
            """;
        command.Parameters.AddWithValue("@SessionId", workSessionId);
        command.Parameters.AddWithValue("@UserId", userId);
        await command.ExecuteNonQueryAsync();
    }

    private async Task InsertPausedSaleAsync(Guid workSessionId, Guid userId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT dbo.SalesDrafts(
              SalesDraftId,BusinessId,WarehouseId,WorkSessionId,UserId,Status,
              Name,Version,CreatedAt,UpdatedAt,SavedAt)
            VALUES(
              NEWID(),@BusinessId,@WarehouseId,@WorkSessionId,@UserId,N'Temporary',
              N'Cotización de mostrador pausada',1,SYSDATETIMEOFFSET(),
              SYSDATETIMEOFFSET(),SYSDATETIMEOFFSET());
            """;
        command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        command.Parameters.AddWithValue("@WarehouseId", fixture.WarehouseId);
        command.Parameters.AddWithValue("@WorkSessionId", workSessionId);
        command.Parameters.AddWithValue("@UserId", userId);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<int> CountOpenSessionsAsync(Guid userId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM dbo.WorkSessions
            WHERE UserId=@UserId AND Status=N'Open';
            """;
        command.Parameters.AddWithValue("@UserId", userId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }
}
