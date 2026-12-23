using System.Net;
using System.Net.Http.Json;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Auraly.Contracts.Authentication;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.Contracts.Authorization;
using Auraly.Contracts.Catalog;
using Auraly.Contracts.Fiscal;
using Auraly.Contracts.Organization;
using Auraly.Contracts.Orders;
using Auraly.Contracts.Parties;
using Auraly.Contracts.Sales;
using Auraly.Contracts.WorkSessions;
using Auraly.Commerce.Taxation.Contracts;
using Auraly.Pos.Edge.Host;
using Auraly.Pos.Edge.Infrastructure;
using Auraly.Pos.Printing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Auraly.Pos.Edge.Host.Tests;

public sealed class PosEdgeHostTests(Xunit.Abstractions.ITestOutputHelper output) : IAsyncLifetime
{
    private const string Token = "test-session-token-with-at-least-32-bytes";
    private readonly string _path =
        Path.Combine(Path.GetTempPath(), $"auraly-edge-host-{Guid.NewGuid():N}.db");
    private WebApplicationFactory<Program>? _factory;
    private readonly string _secretPath =
        Path.Combine(Path.GetTempPath(), $"auraly-edge-secrets-{Guid.NewGuid():N}");
    private HttpClient? _client;
    private string? _userSessionToken;
    private readonly List<string> _environmentKeys = [];
    private readonly RecordingPrinter _printer = new();
    private readonly RecordingClosurePrinter _closurePrinter = new();
    private readonly UnavailableServerHandler _serverHandler = new();
    private HttpClient Client =>
        _client ?? throw new InvalidOperationException("The test host has not started.");

    [Fact]
    public async Task Fiscal_readiness_uses_the_series_downloaded_by_the_running_host()
    {
        var runtime = _factory!.Services.GetRequiredService<PosFiscalRuntimeSettings>();
        runtime.Clear();
        var fiscalSync = _factory.Services.GetRequiredService<PosFiscalProvisioningSynchronizer>();

        async Task<bool> IsReadyAsync() =>
            (await Client.GetFromJsonAsync<JsonElement>("/edge/v1/health")).GetProperty("fiscalReady").GetBoolean();

        Assert.False(await IsReadyAsync());

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var provision = new PosFiscalSeriesProvisioning(Guid.NewGuid(), Guid.NewGuid(), "QA", "QA-RES",
            101, 200, today.AddMonths(1), 1, "9001234567", "TEST-TECHNICAL-KEY", "v1",
            "https://catalogo-vpfe.dian.gov.co/document/searchqr", today.AddDays(-1), ProductionActive: true);
        _serverHandler.Reply = request => request.RequestUri!.AbsolutePath == "/api/pos/v1/fiscal/provisioning-bundle"
            ? new(HttpStatusCode.OK) { Content = JsonContent.Create(new[] { provision }) }
            : null;

        await fiscalSync.SynchronizeAsync(CancellationToken.None);
        Assert.True(await IsReadyAsync());
        var device = _factory.Services.GetRequiredService<PosEdgeRuntimeContext>().DeviceId;
        var cursor = await _factory.Services.GetRequiredService<PosEdgeSaleStore>().GetFiscalCursorStateAsync(device);
        Assert.Equal(provision.SeriesId, cursor!.SeriesId);
        Assert.Equal(provision.RangeStart, cursor.NextConsecutive);

        _serverHandler.Reply = request => request.RequestUri!.AbsolutePath == "/api/pos/v1/fiscal/provisioning-bundle"
            ? new(HttpStatusCode.NoContent)
            : null;
        await fiscalSync.SynchronizeAsync(CancellationToken.None);
        Assert.False(await IsReadyAsync());
    }

    [Fact]
    public async Task Cost_center_configuration_is_protected_and_offline_receipt_does_not_reload_configuration()
    {
        var runtime=_factory!.Services.GetRequiredService<PosEdgeRuntimeContext>();
        var store=_factory.Services.GetRequiredService<PosEdgeEnrollmentStore>();
        store.Save(CreateEnrollmentPackage(runtime.DeviceId.Value) with {
            TenantId=runtime.TenantId.Value,BusinessId=runtime.BusinessId.Value,WarehouseId=runtime.WarehouseId.Value });
        var active=(await Client.GetFromJsonAsync<PosDraft>("/edge/v1/drafts/active"))!;
        var center=Guid.NewGuid();
        var centerRequests=0;
        var paths=new System.Collections.Concurrent.ConcurrentQueue<string>();
        _serverHandler.BeforeSend=request=>{paths.Enqueue(request.RequestUri!.AbsolutePath);return Task.CompletedTask;};
        _serverHandler.Reply=request=>request.RequestUri!.AbsolutePath switch {
            "/api/pos/v1/work-sessions/opened"=>new(HttpStatusCode.OK){Content=JsonContent.Create(new {workSessionId=active.Scope.WorkSessionId.Value})},
            "/api/pos/v1/accounting/cost-centers"=>CenterPage(),
            _=>null,
        };
        HttpResponseMessage CenterPage()
        {
            centerRequests++;
            return new(HttpStatusCode.OK){Content=JsonContent.Create(new {items=new[]{new {
                costCenterId=center,code="BOX",name="Caja transporte",isActive=true}},page=1,pageSize=1,totalCount=1,totalPages=1})};
        }
        using(var configured=await Client.PutAsJsonAsync("/edge/v1/configuration/cost-center",new SelectPosCostCenterRequest(center)))
        {
            Assert.True(configured.IsSuccessStatusCode,await configured.Content.ReadAsStringAsync());
            Assert.Equal(center,(await configured.Content.ReadFromJsonAsync<PosCostCenterConfiguration>())!.CostCenterId);
        }
        Assert.Equal(1,centerRequests);
        Assert.Equal(center,store.Load()!.CostCenterId);
        Assert.Equal(center,runtime.CostCenter.CostCenterId);
        using(var invalid=await Client.PutAsJsonAsync("/edge/v1/configuration/cost-center",new SelectPosCostCenterRequest(Guid.NewGuid())))
            Assert.Equal(HttpStatusCode.BadRequest,invalid.StatusCode);
        Assert.Equal(2,centerRequests);
        Assert.Equal(center,store.Load()!.CostCenterId);
        Assert.Equal(center,runtime.CostCenter.CostCenterId);
        var configurationReads=paths.Count(path=>path.EndsWith("/cost-centers",StringComparison.Ordinal));
        _serverHandler.Reply=null;
        using var capture=await Client.PostAsJsonAsync("/edge/v1/capture",new CaptureRequest("770123",null));
        capture.EnsureSuccessStatusCode();
        var draft=(await capture.Content.ReadFromJsonAsync<PosCaptureResult>())!.Draft!;
        using var completed=await Client.PostAsJsonAsync($"/edge/v1/drafts/{draft.DraftId.Value:D}/complete",
            new CompleteDraftRequest(null,[new("Cash",draft.PayableAmount,null)],DocumentType:PosSaleDocumentTypes.Receipt));
        Assert.True(completed.IsSuccessStatusCode,await completed.Content.ReadAsStringAsync());
        var result = (await completed.Content.ReadFromJsonAsync<CompletePosSaleResult>())!;
        var immutable = Assert.IsType<PosSaleUploadRequest>(await _factory.Services
            .GetRequiredService<PosEdgeSaleStore>().GetIssuedUploadAsync(result.IssuedSale.DocumentId));
        Assert.Equal(center,immutable.CostCenterId);
        Assert.Equal(configurationReads,paths.Count(path=>path.EndsWith("/cost-centers",StringComparison.Ordinal)));
        using var cleared=await Client.PutAsJsonAsync("/edge/v1/configuration/cost-center",new SelectPosCostCenterRequest(null));
        cleared.EnsureSuccessStatusCode();
        Assert.Null(store.Load()!.CostCenterId);
        Assert.Null(runtime.CostCenter.CostCenterId);
        Assert.Equal(configurationReads,paths.Count(path=>path.EndsWith("/cost-centers",StringComparison.Ordinal)));
        Assert.Equal(center,immutable.CostCenterId);
    }

    [Fact]
    public async Task Seller_selection_and_paged_search_work_offline_and_reject_foreign_drafts()
    {
        var catalog=_factory!.Services.GetRequiredService<PosCatalogStore>();
        var seller=new PosSeller(Guid.NewGuid(),Guid.NewGuid(),"VEN-QA","Vendedora sin conexión","100200",true);
        await catalog.BeginSellerBootstrapAsync();await catalog.ApplySellerBootstrapPageAsync(new(0,null,false,[seller]));
        var draft=(await Client.GetFromJsonAsync<PosDraft>("/edge/v1/drafts/active"))!;
        var serverCalls=_serverHandler.Count;
        var page=(await Client.GetFromJsonAsync<PosSellerPage>("/edge/v1/sellers?skip=0&take=20&search=Vendedora"))!;
        Assert.Equal(seller,Assert.Single(page.Items));
        using(var selected=await Client.PutAsJsonAsync($"/edge/v1/drafts/{draft.DraftId.Value:D}/seller",new SelectSellerRequest(seller.SellerId)))
        {
            selected.EnsureSuccessStatusCode();var value=(await selected.Content.ReadFromJsonAsync<PosDraft>())!;
            Assert.Equal(seller.SellerId,value.SellerId);Assert.Equal(seller.Name,value.SellerName);
        }
        Assert.Equal(seller.SellerId,(await Client.GetFromJsonAsync<PosDraft>("/edge/v1/drafts/active"))!.SellerId);
        Assert.Equal(serverCalls,_serverHandler.Count);
        using(var missingSeller=await Client.PutAsJsonAsync($"/edge/v1/drafts/{draft.DraftId.Value:D}/seller",new SelectSellerRequest(Guid.NewGuid())))
            Assert.Equal(HttpStatusCode.BadRequest,missingSeller.StatusCode);
        using(var missingDraft=await Client.PutAsJsonAsync($"/edge/v1/drafts/{Guid.NewGuid():D}/seller",new SelectSellerRequest(null)))
            Assert.Equal(HttpStatusCode.Conflict,missingDraft.StatusCode);
        var drafts=_factory.Services.GetRequiredService<PosDraftStore>();
        var foreign=await drafts.GetOrCreateActiveAsync(draft.Scope with
        {
            UserId = new UserId(Guid.NewGuid()),
            WorkSessionId = new WorkSessionId(Guid.NewGuid())
        });
        using(var forbidden=await Client.PutAsJsonAsync($"/edge/v1/drafts/{foreign.DraftId.Value:D}/seller",new SelectSellerRequest(seller.SellerId)))
            Assert.Equal(HttpStatusCode.Forbidden,forbidden.StatusCode);
        using(var invalidPage=await Client.GetAsync("/edge/v1/sellers?skip=-1&take=20"))Assert.Equal(HttpStatusCode.BadRequest,invalidPage.StatusCode);
        using(var cleared=await Client.PutAsJsonAsync($"/edge/v1/drafts/{draft.DraftId.Value:D}/seller",new SelectSellerRequest(null)))
        {cleared.EnsureSuccessStatusCode();Assert.Null((await cleared.Content.ReadFromJsonAsync<PosDraft>())!.SellerId);}
    }

    [Fact]
    public async Task Provisional_closure_rows_remain_removable_after_a_retry()
    {
        var store = _factory!.Services.GetRequiredService<PosOfflineWorkSessionClosureStore>();
        var sessionId = Guid.NewGuid();
        var refund = new PosLocalWorkSessionRefund(Guid.NewGuid(), sessionId, "Cash", 3000m);
        Assert.True(await store.PrepareRefundAsync(refund));
        Assert.True(await store.PrepareRefundAsync(refund));
        await store.RecordRefundAsync(refund);
        Assert.False(await store.PrepareRefundAsync(refund));
        await store.RemoveRefundAsync(refund.ReturnId, sessionId);
        Assert.Single(await store.ReadRefundsAsync(sessionId));

        var payment = new PosLocalPortfolioPayment(Guid.NewGuid(), sessionId, "Receivable",
            "Pendiente de confirmación", DateTimeOffset.UtcNow,
            [new PosLocalPortfolioTender("Cash", 3000m)]);
        Assert.True(await store.PreparePortfolioPaymentAsync(payment));
        Assert.True(await store.PreparePortfolioPaymentAsync(payment));
        await store.RecordPortfolioPaymentAsync(payment with { DocumentNumber = "RCC-1" });
        Assert.False(await store.PreparePortfolioPaymentAsync(payment));
        await store.RemovePortfolioPaymentAsync(payment.PaymentId, sessionId);
        Assert.Single(await store.ReadPortfolioPaymentsAsync(sessionId));
    }

    [Fact]
    public async Task Legacy_closure_rows_without_acceptance_column_remain_confirmed()
    {
        var path = Path.Combine(Path.GetTempPath(), $"auraly-legacy-closure-{Guid.NewGuid():N}.db");
        try
        {
            var sessionId = Guid.NewGuid();
            await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE PosWorkSessionRefunds(
                      ReturnId TEXT PRIMARY KEY,WorkSessionId TEXT,PaymentMethodCode TEXT,
                      Amount TEXT,CreatedAt TEXT);
                    CREATE TABLE PosWorkSessionPortfolioPayments(
                      PaymentId TEXT PRIMARY KEY,WorkSessionId TEXT,Direction TEXT,
                      DocumentNumber TEXT,PaidAt TEXT,TendersJson TEXT);
                    INSERT INTO PosWorkSessionRefunds VALUES($refund,$session,'Cash','1000',$now);
                    INSERT INTO PosWorkSessionPortfolioPayments VALUES(
                      $payment,$session,'Receivable','RCC-1',$now,$tenders);
                    """;
                command.Parameters.AddWithValue("$refund", Guid.NewGuid().ToString("D"));
                command.Parameters.AddWithValue("$payment", Guid.NewGuid().ToString("D"));
                command.Parameters.AddWithValue("$session", sessionId.ToString("D"));
                command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
                command.Parameters.AddWithValue("$tenders", JsonSerializer.Serialize(
                    new[] { new PosLocalPortfolioTender("Cash", 5000m) }));
                await command.ExecuteNonQueryAsync();
            }
            var store = new PosOfflineWorkSessionClosureStore($"Data Source={path}", TimeProvider.System);
            await store.InitializeAsync();
            Assert.Single(await store.ReadRefundsAsync(sessionId));
            Assert.Single(await store.ReadPortfolioPaymentsAsync(sessionId));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task Saving_an_order_with_a_new_local_customer_uploads_the_customer_first()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_path}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT WorkSessionId FROM PosLocalWorkSessions WHERE ClosedAt IS NULL LIMIT 1;";
        var workSessionId = Guid.Parse((string)(await command.ExecuteScalarAsync())!);
        command.CommandText = "UPDATE Outbox SET Status='Uploaded' WHERE Status<>'Uploaded';";
        await command.ExecuteNonQueryAsync();
        var customers = _factory!.Services.GetRequiredService<PosCustomerOutboxStore>();
        var customer = await customers.QueueAsync(new PosCreateCustomerInput(
            "NaturalPerson", Guid.NewGuid(), "CC", "1000001", null, "Cliente nuevo",
            null, "Cliente nuevo", null, null, null,
            new PartySiteInput("PRINCIPAL", "Principal", Guid.NewGuid(), Guid.NewGuid(),
                Guid.NewGuid(), "Calle 1", null, null, null, null)), workSessionId);
        var paths = new List<string>();
        _serverHandler.BeforeSend = request =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            return Task.CompletedTask;
        };
        _serverHandler.Reply = request => request.RequestUri!.AbsolutePath switch
        {
            "/api/pos/v1/customers" => new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = JsonContent.Create(new { customerId = customer.CustomerId,
                    displayName = customer.Name, identification = customer.Identification })
            },
            "/api/commerce/v1/seller-orders" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { orderId = Guid.NewGuid(), orderNumber = "PED-1" })
            },
            _ => null
        };
        using var response = await Client.PostAsJsonAsync("/edge/v1/orders", new
        {
            customerId = customer.CustomerId,
            partySiteId = customer.PartySiteId
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("/api/pos/v1/customers", paths);
        Assert.Contains("/api/commerce/v1/seller-orders", paths);
        Assert.True(paths.IndexOf("/api/pos/v1/customers") <
                    paths.IndexOf("/api/commerce/v1/seller-orders"));
        Assert.Equal("Uploaded", (await customers.DeliveryStatusAsync(customer.CustomerId))?.Status);
    }

    [Fact]
    public async Task Prepared_box_persists_returns_and_portfolio_before_calling_server()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_path}");
        await connection.OpenAsync();
        await using var current = connection.CreateCommand();
        current.CommandText = "SELECT WorkSessionId FROM PosLocalWorkSessions WHERE ClosedAt IS NULL LIMIT 1;";
        var workSessionId = Guid.Parse((string)(await current.ExecuteScalarAsync())!);
        _serverHandler.Reply = request => request.RequestUri!.AbsolutePath == "/api/pos/v1/work-sessions/opened"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { workSessionId }) }
            : null;
        await _factory!.Services.GetRequiredService<PosWorkSessionOpenUploader>().EnsureUploadedAsync(workSessionId);
        var observed = new HashSet<string>();
        _serverHandler.BeforeSend = async request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path is not ("/api/pos/v1/sales-returns/confirm" or
                "/api/pos/v1/receivable-payments/confirm" or
                "/api/pos/v1/payable-payments/confirm")) return;
            if (path == "/api/pos/v1/sales-returns/confirm" && observed.Contains(path)) return;
            var table = path.Contains("sales-returns", StringComparison.Ordinal)
                ? "PosWorkSessionRefunds" : "PosWorkSessionPortfolioPayments";
            await using var check = connection.CreateCommand();
            check.CommandText = $"SELECT COUNT(*) FROM {table} WHERE WorkSessionId=$session;";
            check.Parameters.AddWithValue("$session", workSessionId.ToString("D"));
            Assert.True((long)(await check.ExecuteScalarAsync())! > 0);
            observed.Add(path);
        };
        var returnId = Guid.NewGuid();
        using var returned = await Client.PostAsJsonAsync("/edge/v1/server-returns/confirm", new
        {
            returnId, workSessionId, economicResolution = "Refund",
            refundMethodCode = "Cash", localRefundAmount = 12500m
        });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, returned.StatusCode);
        var customerCreditId = Guid.NewGuid();
        using var credited = await Client.PostAsJsonAsync("/edge/v1/server-returns/confirm", new
        {
            returnId = customerCreditId, workSessionId, economicResolution = "CustomerCredit"
        });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, credited.StatusCode);
        await using (var noLocalRefund = connection.CreateCommand())
        {
            noLocalRefund.CommandText = "SELECT COUNT(*) FROM PosWorkSessionRefunds WHERE ReturnId=$id;";
            noLocalRefund.Parameters.AddWithValue("$id", customerCreditId.ToString("D"));
            Assert.Equal(0L, await noLocalRefund.ExecuteScalarAsync());
        }
        foreach (var (path, kind) in new[] {
            ("receivable-payments", "Receivable"), ("payable-payments", "Payable") })
        {
            using var paid = await Client.PostAsJsonAsync($"/edge/v1/portfolio/{path}", new
            {
                paymentId = Guid.NewGuid(), workSessionId, paidAt = DateTimeOffset.UtcNow,
                payments = new[] { new { methodCode = "Cash", amount = 5000m } }
            });
            Assert.Equal(HttpStatusCode.ServiceUnavailable, paid.StatusCode);
            Assert.Contains($"/api/pos/v1/{path}/confirm", observed);
        }
        Assert.Contains("/api/pos/v1/sales-returns/confirm", observed);
        var store = _factory.Services.GetRequiredService<PosOfflineWorkSessionClosureStore>();
        Assert.Empty(await store.ReadRefundsAsync(workSessionId));
        Assert.Empty(await store.ReadPortfolioPaymentsAsync(workSessionId));
        await using var pendingRefund = connection.CreateCommand();
        pendingRefund.CommandText = "SELECT COUNT(*) FROM PosWorkSessionRefunds WHERE WorkSessionId=$session;";
        pendingRefund.Parameters.AddWithValue("$session", workSessionId.ToString("D"));
        Assert.Equal(0L, await pendingRefund.ExecuteScalarAsync());
        await using var pending = connection.CreateCommand();
        pending.CommandText = "SELECT COUNT(*) FROM PosWorkSessionPortfolioPayments WHERE WorkSessionId=$session;";
        pending.Parameters.AddWithValue("$session", workSessionId.ToString("D"));
        Assert.Equal(0L, await pending.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Failed_local_return_write_does_not_call_server()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_path}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DROP TABLE PosWorkSessionRefunds;";
        await command.ExecuteNonQueryAsync();
        var calls = _serverHandler.Count;
        try
        {
            using var response = await Client.PostAsJsonAsync("/edge/v1/server-returns/confirm", new
            {
                returnId = Guid.NewGuid(), economicResolution = "Refund",
                refundMethodCode = "Cash", localRefundAmount = 12500m
            });
            Assert.False(response.IsSuccessStatusCode);
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { }
        Assert.Equal(calls, _serverHandler.Count);
    }

    [Fact]
    public async Task First_portfolio_payment_registers_session_then_confirms_and_projects_locally()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_path}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT WorkSessionId FROM PosLocalWorkSessions WHERE ClosedAt IS NULL LIMIT 1;";
        var workSessionId = Guid.Parse((string)(await command.ExecuteScalarAsync())!);
        command.CommandText = "UPDATE Outbox SET Status='RetryScheduled',NextAttemptAt='2099-01-01T00:00:00Z' WHERE Type=$type;";
        command.Parameters.AddWithValue("$type", PosOutboxMessageTypes.WorkSessionOpened);
        await command.ExecuteNonQueryAsync();
        command.CommandText = """
            INSERT INTO Outbox(MessageId,LocalSequence,DocumentId,Type,Payload,
              Status,AttemptCount,CreatedAt,NextAttemptAt)
            VALUES($message,-1,$document,'customer.created','{}',
              'RetryScheduled',0,$created,'2099-01-01T00:00:00Z');
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$message", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$document", Guid.NewGuid().ToString("D"));
        command.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O"));
        await command.ExecuteNonQueryAsync();
        var paymentId = Guid.NewGuid();
        var paths = new List<string>();
        _serverHandler.BeforeSend = async request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path is not ("/api/pos/v1/work-sessions/opened" or
                "/api/pos/v1/receivable-payments/confirm")) return;
            paths.Add(path);
            if (path != "/api/pos/v1/receivable-payments/confirm") return;
            await using var local = connection.CreateCommand();
            local.CommandText = "SELECT Accepted FROM PosWorkSessionPortfolioPayments WHERE PaymentId=$id;";
            local.Parameters.AddWithValue("$id", paymentId.ToString("D"));
            Assert.Equal(0L, await local.ExecuteScalarAsync());
        };
        _serverHandler.Reply = request => request.RequestUri!.AbsolutePath switch
        {
            "/api/pos/v1/work-sessions/opened" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { workSessionId })
            },
            "/api/pos/v1/receivable-payments/confirm" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { paymentId, documentNumber = "RCC-1" })
            },
            _ => null
        };
        var timer = Stopwatch.StartNew();
        using var paid = await Client.PostAsJsonAsync(
            "/edge/v1/portfolio/receivable-payments", new
            {
                paymentId, workSessionId, paidAt = DateTimeOffset.UtcNow,
                payments = new[] { new { methodCode = "Cash", amount = 5000m } }
            });
        timer.Stop();
        paid.EnsureSuccessStatusCode();
        output.WriteLine($"Pago POS local con servidor simulado: {timer.ElapsedMilliseconds} ms");
        Assert.Contains("/api/pos/v1/work-sessions/opened", paths);
        Assert.Contains("/api/pos/v1/receivable-payments/confirm", paths);
        Assert.Equal(1, paths.Count(path => path == "/api/pos/v1/work-sessions/opened"));
        Assert.Equal(1, paths.Count(path => path == "/api/pos/v1/receivable-payments/confirm"));
        Assert.True(paths.IndexOf("/api/pos/v1/work-sessions/opened") <
                    paths.IndexOf("/api/pos/v1/receivable-payments/confirm"));
        var store = _factory!.Services.GetRequiredService<PosOfflineWorkSessionClosureStore>();
        Assert.Equal("RCC-1", Assert.Single(await store.ReadPortfolioPaymentsAsync(workSessionId)).DocumentNumber);
    }

    [Fact]
    public async Task Failed_local_portfolio_write_does_not_call_server()
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_path}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DROP TABLE PosWorkSessionPortfolioPayments;";
        await command.ExecuteNonQueryAsync();
        var calls = _serverHandler.Count;
        try
        {
            using var response = await Client.PostAsJsonAsync(
                "/edge/v1/portfolio/payable-payments", new
                {
                    paymentId = Guid.NewGuid(), paidAt = DateTimeOffset.UtcNow,
                    payments = new[] { new { methodCode = "Cash", amount = 5000m } }
                });
            Assert.False(response.IsSuccessStatusCode);
        }
        catch (Microsoft.Data.Sqlite.SqliteException) { }
        Assert.Equal(calls, _serverHandler.Count);
    }

    [Fact]
    public async Task Confirmed_portfolio_payment_is_projected_once_into_its_local_session()
    {
        var store=_factory!.Services.GetRequiredService<PosOfflineWorkSessionClosureStore>();
        using var current = await Client.PostAsync("/edge/v1/work-sessions/current", null);
        current.EnsureSuccessStatusCode();
        var session = (await current.Content.ReadFromJsonAsync<PosLocalUserSession>())!;
        var sessionId=session.WorkSessionId;
        var payment=new PosLocalPortfolioPayment(Guid.NewGuid(),sessionId,"Receivable","RCC-1",
            DateTimeOffset.UtcNow,[new("Cash",12500m),new("Transfer",7500m)]);
        await store.RecordPortfolioPaymentAsync(payment);
        await store.RecordPortfolioPaymentAsync(payment);
        await store.RecordPortfolioPaymentAsync(new PosLocalPortfolioPayment(Guid.NewGuid(),sessionId,
            "Payable","PGP-1",DateTimeOffset.UtcNow,
            [new("Cash",3000m),new("Transfer",1000m),
             new("DebitCard",500m),new("CreditCard",500m)]));
        Assert.False(await store.PreparePortfolioPaymentAsync(payment with
        {
            DocumentNumber = "Pendiente de confirmación",
            Tenders = [new PosLocalPortfolioTender("Cash", 1m)]
        }));
        var actual=Assert.Single((await store.ReadPortfolioPaymentsAsync(sessionId))
            .Where(value=>value.Direction=="Receivable"));
        Assert.Equal(payment.PaymentId,actual.PaymentId);
        Assert.Equal("RCC-1",actual.DocumentNumber);
        Assert.Equal(20000m,actual.Tenders.Sum(tender=>tender.Amount));
        Assert.Empty(await store.ReadPortfolioPaymentsAsync(Guid.NewGuid()));
        var preview=await _factory.Services.GetRequiredService<PosOfflineWorkSessionClosureService>()
            .PreviewAsync(session,CancellationToken.None);
        var detail=Assert.Single(preview.ReceivablePayments!);
        Assert.Equal("RCC-1",detail.PaymentDocumentNumber);
        Assert.Equal(20000m,detail.TotalAmount);
        Assert.Single(preview.PayablePayments!);
        var cash=Assert.Single(preview.PaymentTotals.Where(value=>value.PaymentMethodCode=="Cash"));
        Assert.Equal(12500m,cash.ReceivableAmount);
        Assert.Equal(3000m,cash.PayableAmount);
        Assert.Equal(9500m,preview.ExpectedCash);
        var transfer=Assert.Single(preview.PaymentTotals.Where(value=>value.PaymentMethodCode=="Transfer"));
        Assert.Equal(7500m,transfer.ReceivableAmount);
        Assert.Equal(1000m,transfer.PayableAmount);
        Assert.Equal(6500m,transfer.NetAmount);
        var card=Assert.Single(preview.PaymentTotals.Where(value=>value.PaymentMethodCode=="Card"));
        Assert.Equal(1000m,card.PayableAmount);
        Assert.Equal(-1000m,card.NetAmount);
    }

    [Theory]
    [InlineData("Cash")]
    [InlineData("DebitCard")]
    [InlineData("CreditCard")]
    [InlineData("Transfer")]
    public async Task Local_closure_excludes_dispatch_collection_and_preserves_legacy_order_money(string method)
    {
        using var opened = await Client.PostAsync("/edge/v1/work-sessions/current", null);
        opened.EnsureSuccessStatusCode();
        var session = (await opened.Content.ReadFromJsonAsync<PosLocalUserSession>())!;
        using var capture = await Client.PostAsJsonAsync("/edge/v1/capture", new CaptureRequest("770123", null));
        capture.EnsureSuccessStatusCode();
        var draft = (await capture.Content.ReadFromJsonAsync<PosCaptureResult>())!.Draft!;
        using var completed = await Client.PostAsJsonAsync($"/edge/v1/drafts/{draft.DraftId.Value:D}/complete",
            new CompleteDraftRequest(null,
                [new CompletePaymentRequest(method, draft.PayableAmount, method == "Transfer" ? "TR-LOCAL" : null,
                    method is "DebitCard" or "CreditCard" ? "Visa" : null,
                    method is "DebitCard" or "CreditCard" ? "AP-LOCAL" : null)],
                DocumentType: PosSaleDocumentTypes.Receipt));
        Assert.True(completed.IsSuccessStatusCode, await completed.Content.ReadAsStringAsync());
        var sale = (await completed.Content.ReadFromJsonAsync<CompletePosSaleResult>())!.IssuedSale;
        var original = PosSaleContractSerializer.Deserialize(Assert.Single(await _factory!.Services
            .GetRequiredService<PosEdgeSaleStore>().GetPendingOutboxAsync()).Payload);
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_path}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE IssuedSales SET FiscalSnapshotJson=$payload WHERE UPPER(DocumentId)=UPPER($id)";
        command.Parameters.AddWithValue("$id", sale.DocumentId.Value.ToString());
        var payload = command.Parameters.AddWithValue("$payload", "");
        var closure = _factory!.Services.GetRequiredService<PosOfflineWorkSessionClosureService>();
        foreach (var mode in new[] { SaleCollectionMode.Dispatch, SaleCollectionMode.Session })
        {
            payload.Value = PosSaleContractSerializer.Serialize(original with { SourceOrderId = Guid.NewGuid(), CollectionMode = mode });
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
            var preview = await closure.PreviewAsync(session, CancellationToken.None);
            Assert.Equal(draft.PayableAmount, preview.TotalSales);
            var money = Assert.Single(preview.PaymentTotals.Where(value => value.PaymentMethodCode ==
                (method is "DebitCard" or "CreditCard" ? "Card" : method)));
            Assert.Equal(mode == SaleCollectionMode.Session ? draft.PayableAmount : 0m, money.NetAmount);
        }
    }

    [Fact]
    public async Task Lost_enrollment_package_recovers_the_single_durable_device_identity()
    {
        var path = Path.Combine(
            Path.GetTempPath(), $"auraly-recovery-{Guid.NewGuid():N}.db");
        var deviceId = Guid.NewGuid();
        try
        {
            await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                $"Data Source={path}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE DocumentSeriesCursors(
                    SeriesId TEXT PRIMARY KEY,
                    DeviceId TEXT NOT NULL,
                    IsActive INTEGER NOT NULL);
                INSERT INTO DocumentSeriesCursors(SeriesId,DeviceId,IsActive)
                VALUES($series,$device,1);
                """;
            command.Parameters.AddWithValue("$series", Guid.NewGuid().ToString("D"));
            command.Parameters.AddWithValue("$device", deviceId.ToString("D"));
            await command.ExecuteNonQueryAsync();
            await connection.CloseAsync();

            Assert.Equal(
                deviceId,
                new PosLocalDeviceIdentityRecovery(path).ReadSingleDeviceId());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task Enrollment_client_preserves_server_conflict_detail()
    {
        using var http = new HttpClient(new EnrollmentConflictHandler())
        {
            BaseAddress = new Uri("https://api.example.test/")
        };
        var client = new PosEdgeEnrollmentClient(
            http,
            new PosEdgeEnrollmentStore(_path + ".enrollment", _secretPath, _path),
            new PosLocalDeviceIdentityRecovery(_path));

        var exception = await Assert.ThrowsAsync<PosEnrollmentServerException>(() =>
            client.RedeemAsync(new LocalPosEnrollmentRequest(Guid.NewGuid(), "code")));

        Assert.Equal(409, exception.StatusCode);
        Assert.Equal("PosEnrollmentConflict", exception.Title);
        Assert.Equal("La organización alcanzó el máximo de cajas enroladas.", exception.Message);
        Assert.True(File.Exists(_path));
        Assert.False(File.Exists(_path + ".enrollment"));
    }

    [Fact]
    public async Task Enrollment_client_retires_revoked_local_identity_and_enrolls_as_new_device()
    {
        var path = Path.Combine(
            Path.GetTempPath(), $"auraly-retired-device-{Guid.NewGuid():N}", "auraly-pos.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var oldDeviceId = Guid.NewGuid();
        var newDeviceId = Guid.NewGuid();
        var package = CreateEnrollmentPackage(newDeviceId);
        try
        {
            await SeedRecoverableNumberingAsync(path, oldDeviceId);

            var handler = new RetiredEnrollmentHandler(oldDeviceId, package);
            using var http = new HttpClient(handler)
            {
                BaseAddress = new Uri("https://api.example.test/")
            };
            var recovery = new PosLocalDeviceIdentityRecovery(path);
            var client = new PosEdgeEnrollmentClient(
                http,
                new PosEdgeEnrollmentStore(path + ".enrollment", _secretPath, path),
                recovery);

            var result = await client.RedeemAsync(
                new LocalPosEnrollmentRequest(Guid.NewGuid(), "code"));

            Assert.Equal(newDeviceId, result.DeviceId);
            Assert.Equal(new Guid?[] { oldDeviceId, null }, handler.ExistingDeviceIds);
            new PosEdgeEnrollmentStore(path + ".enrollment", _secretPath, path).ResetLocalStorageIfRequired(path);
            Assert.Null(recovery.ReadSingleDeviceId());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + ".enrollment")) File.Delete(path + ".enrollment");
        }
    }

    [Fact]
    public async Task Enrollment_client_resets_all_previous_identities_only_when_the_new_host_starts()
    {
        var path = Path.Combine(
            Path.GetTempPath(), $"auraly-retired-devices-{Guid.NewGuid():N}", "auraly-pos.db");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var retiredDeviceIds = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var newDeviceId = Guid.NewGuid();
        var package = CreateEnrollmentPackage(newDeviceId);
        try
        {
            await SeedRecoverableNumberingAsync(path, retiredDeviceIds);

            var handler = new MultipleRetiredEnrollmentsHandler(retiredDeviceIds, package);
            using var http = new HttpClient(handler)
            {
                BaseAddress = new Uri("https://api.example.test/")
            };
            var recovery = new PosLocalDeviceIdentityRecovery(path);
            var client = new PosEdgeEnrollmentClient(
                http,
                new PosEdgeEnrollmentStore(path + ".enrollment", _secretPath, path),
                recovery);

            var request = new LocalPosEnrollmentRequest(Guid.NewGuid(), "code");
            var result = await client.RedeemAsync(request);
            Assert.Equal(result, await client.RedeemAsync(request));

            Assert.Equal(newDeviceId, result.DeviceId);
            Assert.Equal(3, handler.ExistingDeviceIds.Count);
            Assert.Null(handler.ExistingDeviceIds[^1]);
            Assert.Equal(
                retiredDeviceIds.Order(),
                handler.ExistingDeviceIds.Take(2).Select(value => value!.Value).Order());
            Assert.Equal(2, recovery.ReadActiveDeviceIds().Count);
            var stored = new PosEdgeEnrollmentStore(path + ".enrollment", _secretPath, path);
            var directory = Path.GetDirectoryName(path)!;
            var receipts = Path.Combine(directory, "receipts");
            Directory.CreateDirectory(receipts);
            await File.WriteAllTextAsync(Path.Combine(receipts, "old-invoice.html"), "old invoice");
            for (var index = 0; index < 100; index++)
                await File.WriteAllBytesAsync(Path.Combine(receipts, $"receipt-{index}.html"), new byte[65536]);
            await File.WriteAllTextAsync(Path.Combine(directory, "printer-settings.json"), "{}");
            var resetDuration = Stopwatch.StartNew();
            stored.ResetLocalStorageIfRequired(path);
            resetDuration.Stop();
            output.WriteLine($"New enrollment reset: {resetDuration.Elapsed.TotalMilliseconds:F1} ms; database + 101 receipts (6.25 MiB); 0 HTTP requests.");
            Assert.Empty(recovery.ReadActiveDeviceIds());
            Assert.False(File.Exists(path));
            Assert.False(Directory.Exists(receipts));
            Assert.False(File.Exists(Path.Combine(directory, "printer-settings.json")));
            await PosStorageBootstrap.InitializeAsync(path);
            var identities = new PosLocalIdentityStore($"Data Source={path}", _secretPath,
                new Auraly.BuildingBlocks.Infrastructure.Identifiers.Uuid7AuralyIdGenerator(TimeProvider.System), TimeProvider.System);
            Assert.False(await identities.HasIdentitySnapshotAsync());
            Assert.Equal("Empty", (await new PosCatalogStore($"Data Source={path}").StatusAsync()).Status);
            // A normal restart of this same accepted enrollment never erases progress.
            stored.ResetLocalStorageIfRequired(path);
            Assert.True(File.Exists(path));
            var replay = await client.RedeemAsync(request);
            Assert.Equal(newDeviceId, replay.DeviceId);
            Assert.False(replay.RestartRequired);
            Assert.Equal(3, handler.ExistingDeviceIds.Count);
            stored.ResetLocalStorageIfRequired(path);
            Assert.True(File.Exists(path));
            Assert.Equal(newDeviceId, stored.Load()!.DeviceId);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + ".enrollment")) File.Delete(path + ".enrollment");
        }
    }

    [Fact]
    public async Task Legacy_protected_package_does_not_reset_local_storage()
    {
        var package = CreateEnrollmentPackage(Guid.NewGuid());
        var packagePath = _path + ".enrollment";
        try
        {
            await File.WriteAllTextAsync(packagePath, PosEdgeProtectedSecret.ProtectEnrollmentPackage(
                _secretPath, JsonSerializer.Serialize(package)));
            var store = new PosEdgeEnrollmentStore(packagePath, _secretPath, _path);
            Assert.Equal(package.DeviceId, store.Load()!.DeviceId);
            store.ResetLocalStorageIfRequired(_path);
            Assert.True(File.Exists(_path));
            Assert.Null(store.LoadResultForEnrollment(Guid.NewGuid()));
        }
        finally
        {
            File.Delete(packagePath);
        }
    }

    [Fact]
    public void Enrollment_package_created_before_offline_leases_still_loads()
    {
        var deviceId = Guid.NewGuid();
        var package = new PosEnrollmentPackage(
            deviceId,
            "device-secret",
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "Negocio principal",
            "01",
            "Punto principal",
            true,
            Guid.NewGuid(),
            "Usuario",
            new PosEnrollmentDocumentSeries(
                Guid.NewGuid(), "SalesInvoice", "VTA", "01", 8, 1, 99999999),
            new PosEnrollmentFiscalSeries(
                Guid.NewGuid(), Guid.NewGuid(), "FV", "18760000001",
                1, 100, new DateOnly(2027, 12, 31), 2,
                "9001234567", "technical-key", "v1", "https://example.test/qr"),
            new PosEnrollmentDocumentSeries(
                Guid.NewGuid(), "SalesReceipt", "CVI", "01", 8, 1, 99999999),
            null,
            DateTimeOffset.UtcNow);

        var configuration = PosEdgeEnrollmentStore.ToConfiguration(
            package,
            _secretPath,
            _path);

        Assert.Equal(deviceId.ToString("D"), configuration["PosEdge:DeviceId"]);
        Assert.DoesNotContain(
            configuration.Keys,
            key => key.StartsWith(
                "PosEdge:OfflineLeaseTrust:TrustedPublicKeys:",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task Loopback_api_requires_the_local_session_token()
    {
        using var anonymous = _factory!.CreateClient();
        Assert.Equal(
            HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync("/edge/v1/health")).StatusCode);
        Assert.Equal(
            HttpStatusCode.OK,
            (await _client!.GetAsync("/edge/v1/health")).StatusCode);
    }

    [Fact]
    public async Task Cashier_with_synchronization_permission_can_read_events()
    {
        using var response = await Client.GetAsync(
            "/edge/v1/synchronization/events?take=10");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Manual_cash_drawer_requires_the_configurable_user_permission_offline()
    {
        using var denied = await Client.PostAsync(
            "/edge/v1/cash-drawer/open",
            content: null);

        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Contains(
            "no tiene permiso",
            await denied.Content.ReadAsStringAsync(),
            StringComparison.OrdinalIgnoreCase);

        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={_path};Mode=ReadWrite;Cache=Shared"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT OR IGNORE INTO PosOfflineUserPermissions(UserId,PermissionCode)
                SELECT UserId,$permission FROM PosOfflineUsers WHERE NormalizedUsername='CASHIER';
                """;
            command.Parameters.AddWithValue(
                "$permission",
                Auraly.Contracts.WorkSessions.WorkSessionPermissionCodes.OpenCashDrawer);
            await command.ExecuteNonQueryAsync();
        }

        using var permitted = await Client.PostAsync(
            "/edge/v1/cash-drawer/open",
            content: null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, permitted.StatusCode);
        Assert.Contains(
            "Configura la impresora",
            await permitted.Content.ReadAsStringAsync(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Host_without_device_configuration_starts_in_enrollment_mode()
    {
        var enrollmentPath =
            Path.Combine(Path.GetTempPath(), $"auraly-enrollment-{Guid.NewGuid():N}.protected");
        try
        {
            using var factory = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(webHost =>
                {
                    webHost.UseSetting("PosEdge:DatabasePath", _path + ".unenrolled");
                    webHost.UseSetting("PosEdge:SessionToken", Token);
                    webHost.UseSetting(
                        "PosEdge:AllowedOrigin",
                        "http://127.0.0.1:47830");
                    webHost.UseSetting(
                        "PosEdge:ServerUrl",
                        "http://127.0.0.1:59999");
                    webHost.UseSetting(
                        "PosEdge:EnrollmentPackagePath",
                        enrollmentPath);
                    webHost.UseSetting(
                        "PosEdge:SecretKeyDirectory",
                        _secretPath + "-unenrolled");
                    webHost.UseSetting("PosEdge:DeviceId", "");
                });
            using var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Auraly-Edge-Session", Token);

            using var response = await client.GetAsync("/edge/v1/health");
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("EnrollmentRequired", body.GetProperty("status").GetString());
            Assert.False(body.TryGetProperty("startupMode", out _));
            Assert.Null(factory.Services.GetService<PosWebPubSubConnection>());
            Assert.Null(factory.Services.GetService<PosSynchronizationSignal>());
            Assert.Equal(
                HttpStatusCode.NotFound,
                (await client.PostAsync("/edge/v1/synchronization/refresh", null)).StatusCode);
            using var printers = await client.GetAsync(
                "/edge/v1/configuration/printers");
            printers.EnsureSuccessStatusCode();
            using var orderPrint = await client.PostAsJsonAsync(
                "/edge/v1/print/receipt?workflow=orders",
                new DirectPrintReceiptRequest(
                    Guid.NewGuid(),
                    PosSaleDocumentTypes.Receipt,
                    "CVI-1",
                    null,
                    DateTimeOffset.UtcNow,
                    "222222222222",
                    [new PosReceiptLine("P-1", "Producto", 1m, 10m, 0m, 0m, 10m)],
                    [new OfflineSalePayment("Cash", 10m)],
                    10m,
                    0m,
                    10m,
                    null,
                    null));
            Assert.Equal(HttpStatusCode.BadRequest, orderPrint.StatusCode);
            using var scale = await client.PostAsync("/edge/v1/scale/read", null);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, scale.StatusCode);
            var now = DateTimeOffset.UtcNow;
            using var cashMovement = await client.PostAsJsonAsync(
                "/edge/v1/print/cash-movement",
                new PosCashMovementTicket(
                    Guid.NewGuid(), "In", "Base", 10m, now,
                    null, null, "Cajero"));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, cashMovement.StatusCode);
            using var closure = await client.PostAsJsonAsync(
                "/edge/v1/print/work-session-closure",
                new WorkSessionClosureView(
                    Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Sede",
                    Guid.NewGuid(), "Bodega", Guid.NewGuid(), "Cajero", null,
                    now.AddHours(-8), now, 10m, 0, 0, 10m, 10m, 10m, 0, null,
                    [new WorkSessionPaymentTotal(
                        "Cash", 10m, 0, 0, 10m, 10m, 0)]));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, closure.StatusCode);
            Assert.Equal(
                HttpStatusCode.NotFound,
                (await client.GetAsync("/edge/v1/drafts/active")).StatusCode);
        }
        finally
        {
            if (File.Exists(enrollmentPath)) File.Delete(enrollmentPath);
        }
    }

    [Fact]
    public async Task Browser_preflight_is_limited_to_the_configured_origin()
    {
        using var allowed = new HttpRequestMessage(HttpMethod.Options, "/edge/v1/capture");
        allowed.Headers.Add("Origin", "http://127.0.0.1:47830");
        allowed.Headers.Add("Access-Control-Request-Method", "POST");
        allowed.Headers.Add(
            "Access-Control-Request-Headers",
            "content-type,x-auraly-edge-session");
        var accepted = await Client.SendAsync(allowed);
        Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
        Assert.Equal(
            "http://127.0.0.1:47830",
            accepted.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Contains("Idempotency-Key",
            accepted.Headers.GetValues("Access-Control-Allow-Headers").Single());

        using var rejected = new HttpRequestMessage(HttpMethod.Options, "/edge/v1/capture");
        rejected.Headers.Add("Origin", "https://malicious.example");
        rejected.Headers.Add("Access-Control-Request-Method", "POST");
        Assert.Equal(
            HttpStatusCode.Forbidden,
            (await Client.SendAsync(rejected)).StatusCode);
    }


    [Fact]
    public async Task Capture_accepts_the_explicit_quantity_in_one_request()
    {
        using var response = await Client.PostAsJsonAsync(
            "/edge/v1/capture",
            new CaptureRequest("770123", null, 3m));
        response.EnsureSuccessStatusCode();

        var captured = Assert.IsType<PosCaptureResult>(
            await response.Content.ReadFromJsonAsync<PosCaptureResult>());
        var line = Assert.Single(captured.Draft!.Lines);
        Assert.Equal(3m, line.Quantity);
    }

    [Fact]
    public async Task Authorized_user_can_delete_the_current_sale_durably()
    {
        var capture = await Client.PostAsJsonAsync(
            "/edge/v1/capture",
            new CaptureRequest("770123", null));
        capture.EnsureSuccessStatusCode();
        var captured = await capture.Content.ReadFromJsonAsync<PosCaptureResult>();
        Assert.Single(captured!.Draft!.Lines);

        var deleted = await Client.DeleteAsync(
            $"/edge/v1/drafts/{captured.Draft.DraftId.Value:D}");
        deleted.EnsureSuccessStatusCode();
        var next = await deleted.Content.ReadFromJsonAsync<PosDraft>();

        Assert.NotNull(next);
        Assert.Empty(next!.Lines);
        Assert.NotEqual(captured.Draft.DraftId, next.DraftId);
        await using var database =
            new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_path}");
        await database.OpenAsync();
        await using var command = database.CreateCommand();
        command.CommandText = "SELECT Status FROM PosDrafts WHERE DraftId=$id;";
        command.Parameters.AddWithValue("$id", captured.Draft.DraftId.Value.ToString("D"));
        Assert.Equal(PosDraftStatus.Deleted, (string)(await command.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Order_proxy_requires_the_matching_local_order_permission()
    {
        using var page = await Client.GetAsync("/edge/v1/orders");
        using var recover = await Client.PostAsJsonAsync(
            $"/edge/v1/orders/{Guid.NewGuid():D}/recover",
            new { workSessionId = Guid.NewGuid(), userId = Guid.NewGuid() });
        using var invoice = await Client.PostAsJsonAsync(
            "/edge/v1/orders/invoice", new { orderIds = Array.Empty<Guid>() });
        using var retry = await Client.PostAsync("/edge/v1/orders/invoice/retry", null);

        Assert.Equal(HttpStatusCode.Forbidden, page.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, recover.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, invoice.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, retry.StatusCode);
    }

    [Fact]
    public async Task Enrolled_register_recovers_and_invoices_immediately_after_opening_and_counts_the_order_once()
    {
        var issued = await RecoverAndInvoiceOrderAsync();
        var expectedCash = issued.IssuedSale.Total;
        _serverHandler.Reply = null;
        using var previewResponse = await Client.PostAsJsonAsync("/edge/v1/work-sessions/current/closure-preview",
            new PreviewLocalWorkSessionClosureRequest(issued.NextDraft.DraftId.Value));
        Assert.True(previewResponse.IsSuccessStatusCode, await previewResponse.Content.ReadAsStringAsync());
        var preview = (await previewResponse.Content.ReadFromJsonAsync<AuthorizedWorkSessionClosurePreview>())!;
        Assert.Equal(1, preview.Preview.SalesCount);
        Assert.Equal(expectedCash, preview.Preview.ExpectedCash);

        _closurePrinter.Render = closure => WorkSessionClosureReceiptRenderer.RenderHtml(closure);
        using var close = await Client.PostAsJsonAsync("/edge/v1/work-sessions/current/close",
            new CloseLocalWorkSessionRequest(Guid.NewGuid(), preview.AuthorizationToken,
                expectedCash, [new("Cash", expectedCash)], null));
        Assert.True(close.IsSuccessStatusCode, await close.Content.ReadAsStringAsync());
        var result = (await close.Content.ReadFromJsonAsync<CloseLocalWorkSessionResult>())!;
        Assert.Equal(1, result.Closure.SalesCount);
        Assert.Equal(expectedCash, result.Closure.TotalSales);
        Assert.Equal(expectedCash, result.Closure.CountedCash);
        Assert.Equal(0m, result.Closure.CashDifference);
        Assert.Equal(1, Assert.Single(_closurePrinter.Closures).SalesCount);
        Assert.Contains("CUADRA", _closurePrinter.AttemptedHtml);
    }

    [Fact]
    public async Task Enrolled_order_recovery_does_not_claim_the_order_when_the_opening_is_unconfirmed()
    {
        var active = (await Client.GetFromJsonAsync<PosDraft>("/edge/v1/drafts/active"))!;
        await GrantOrderPermissionAsync(active.Scope.UserId.Value, OrderPermissionCodes.Recover);
        var orderId = Guid.NewGuid();
        var recoveryReachedServer = false;
        _serverHandler.Reply = request =>
        {
            if (request.RequestUri!.AbsolutePath == $"/api/commerce/v1/orders/{orderId:D}/prepare-edge-recovery")
                recoveryReachedServer = true;
            return null;
        };

        using var recovery = await Client.PostAsync($"/edge/v1/orders/{orderId:D}/recover", null);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, recovery.StatusCode);
        Assert.Contains("WorkSessionPending", await recovery.Content.ReadAsStringAsync());
        Assert.False(recoveryReachedServer);
        var draft = (await Client.GetFromJsonAsync<PosDraft>("/edge/v1/drafts/active"))!;
        Assert.Equal(active.DraftId, draft.DraftId);
        Assert.Null(draft.SourceOrderId);
    }

    private async Task GrantOrderPermissionAsync(Guid userId, string permission)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO PosOfflineUserPermissions(UserId,PermissionCode) VALUES($user,$permission);";
        command.Parameters.AddWithValue("$user", userId.ToString("D"));
        command.Parameters.AddWithValue("$permission", permission);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<CompletePosSaleResult> RecoverAndInvoiceOrderAsync()
    {
        var active = (await Client.GetFromJsonAsync<PosDraft>("/edge/v1/drafts/active"))!;
        await GrantOrderPermissionAsync(active.Scope.UserId.Value, OrderPermissionCodes.Recover);

        var generic = new PosCatalogItem(Guid.NewGuid(), "GEN", null, "Genérico", "EA", "01", 19m,
            0m, "COP", IsActive: true, IsWeighable: false, AllowsFractionalSale: false,
            Scale: null, Barcodes: [], Identifiers: [], ManagesStock: false, IsGenericProduct: true);
        var ordinary = generic with { ProductId = Guid.NewGuid(), ProductCode = "REG", Name = "Regular",
            UnitPrice = 5_000m, IsGenericProduct = false };
        var catalog = _factory!.Services.GetRequiredService<PosCatalogStore>();
        var cursor = (await catalog.StatusAsync()).Cursor;
        await catalog.ApplyChangesAsync(new CatalogDeltaPage(cursor, cursor + 2, false,
            [new(cursor + 1, "Upsert", generic), new(cursor + 2, "Upsert", ordinary)]));

        var orderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var partySiteId = Guid.NewGuid();
        var claimId = Guid.NewGuid();
        const string openingRoute = "/api/pos/v1/work-sessions/opened";
        var route = $"/api/commerce/v1/orders/{orderId:D}/prepare-edge-recovery";
        var checkoutRoute = $"/api/commerce/v1/orders/{orderId:D}/claim/prepare-checkout";
        var openingConfirmed = false;
        var registrations = 0;
        _serverHandler.BeforeSend = async request =>
        {
            if (request.RequestUri!.AbsolutePath != openingRoute) return;
            var opening = (await request.Content!.ReadFromJsonAsync<RegisterDeviceWorkSessionRequest>())!;
            Assert.Equal(active.Scope.WorkSessionId.Value, opening.WorkSessionId);
            Assert.Equal(active.Scope.UserId.Value, opening.UserId);
            Assert.Equal(active.Scope.BusinessId.Value, opening.BusinessId);
        };
        _serverHandler.Reply = request => request.RequestUri!.AbsolutePath switch
        {
            openingRoute => ConfirmOpening(),
            var path when path == route && !openingConfirmed => new(HttpStatusCode.NotFound),
            var path when path == route => new(HttpStatusCode.OK) { Content = JsonContent.Create(new EdgePreparedOrderRecovery(
                new OrderDetail(orderId, active.Scope.BusinessId.Value, "PED-1", "Available", 1,
                    customerId, "Cliente", null, null, null, null, null, "COP", 38_800m, 10_000m,
                    28_800m, null, null, DateTimeOffset.UtcNow, true, null,
                    new(claimId, active.Scope.WorkSessionId.Value, null, active.Scope.UserId.Value,
                        DateTimeOffset.UtcNow.AddMinutes(5), IsOwnedByCurrentActor: true, GuardedCheckout: true),
                    [new(Guid.NewGuid(), generic.ProductId, generic.ProductCode, null, generic.Name,
                        "EA", 2m, 11_900m, 0m, 23_800m, 7_000m, PriceSource: "Manual",
                        TaxRate: 19m, IsGenericProductSnapshot: true),
                     new(Guid.NewGuid(), ordinary.ProductId, ordinary.ProductCode, null, ordinary.Name,
                        "EA", 2m, 7_500m, 10_000m, 5_000m, 4_000m)],
                    active.Scope.WarehouseId.Value, partySiteId), true)) },
            var path when path == checkoutRoute => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { }) },
            _ => null
        };
        HttpResponseMessage ConfirmOpening()
        {
            registrations++;
            openingConfirmed = true;
            return new(HttpStatusCode.OK)
                { Content = JsonContent.Create(new { workSessionId = active.Scope.WorkSessionId.Value }) };
        }

        using var response = await Client.PostAsync($"/edge/v1/orders/{orderId:D}/recover", null);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        Assert.Equal(1, registrations);
        var recovered = (await response.Content.ReadFromJsonAsync<PosDraft>())!;
        Assert.Equal(orderId, recovered.SourceOrderId);
        var genericLine = Assert.Single(recovered.Lines, line => line.ProductId.Value == generic.ProductId);
        Assert.Equal(11_900m, genericLine.PublicUnitPrice);
        Assert.Equal(23_800m, genericLine.PublicLineTotal);
        Assert.Equal(7_000m, genericLine.DocumentUnitCost);
        Assert.True(genericLine.AllowsDocumentCostOverride);
        Assert.True(genericLine.IsPriceOverridden);
        var ordinaryLine = Assert.Single(recovered.Lines, line => line.ProductId.Value == ordinary.ProductId);
        Assert.Equal(7_500m, ordinaryLine.PublicUnitPrice);
        Assert.Equal(10_000m, ordinaryLine.Discount);

        using var quantity = await Client.PutAsJsonAsync(
            $"/edge/v1/drafts/{recovered.DraftId.Value:D}/lines/{genericLine.LineId:D}/quantity", new QuantityRequest(3m));
        Assert.True(quantity.IsSuccessStatusCode, await quantity.Content.ReadAsStringAsync());
        var resized = (await quantity.Content.ReadFromJsonAsync<PosCaptureResult>())!.Draft!;
        var saved = Assert.Single(resized.Lines, line => line.LineId == genericLine.LineId);
        Assert.Equal(11_900m, saved.PublicUnitPrice);
        Assert.Equal(35_700m, saved.PublicLineTotal);
        Assert.Equal(7_000m, saved.DocumentUnitCost);
        Assert.True(saved.IsPriceOverridden);
        Assert.Equal(7_500m, Assert.Single(resized.Lines, line => line.LineId == ordinaryLine.LineId).PublicUnitPrice);

        var ordinaryUrl = $"/edge/v1/drafts/{recovered.DraftId.Value:D}/lines/{ordinaryLine.LineId:D}/quantity";
        using var ordinaryQuantity = await Client.PutAsJsonAsync(ordinaryUrl, new QuantityRequest(3m));
        Assert.True(ordinaryQuantity.IsSuccessStatusCode, await ordinaryQuantity.Content.ReadAsStringAsync());
        var ordinaryChange = (await ordinaryQuantity.Content.ReadFromJsonAsync<PosCaptureResult>())!.Draft!;
        var savedOrdinary = Assert.Single(ordinaryChange.Lines, line => line.LineId == ordinaryLine.LineId);
        Assert.Equal(7_500m, savedOrdinary.PublicUnitPrice);
        Assert.Equal(12_500m, savedOrdinary.PublicLineTotal);
        using var invalidQuantity = await Client.PutAsJsonAsync(ordinaryUrl, new QuantityRequest(1m));
        Assert.Equal(HttpStatusCode.BadRequest, invalidQuantity.StatusCode);
        Assert.Equal(3m, Assert.Single((await Client.GetFromJsonAsync<PosDraft>("/edge/v1/drafts/active"))!.Lines,
            line => line.LineId == ordinaryLine.LineId).Quantity);

        using var completion = await Client.PostAsJsonAsync($"/edge/v1/drafts/{recovered.DraftId.Value:D}/complete",
            new CompleteDraftRequest(null, [new("Cash", ordinaryChange.PayableAmount, null)],
                DocumentType: PosSaleDocumentTypes.Invoice));
        Assert.True(completion.IsSuccessStatusCode, await completion.Content.ReadAsStringAsync());
        var issued = (await completion.Content.ReadFromJsonAsync<CompletePosSaleResult>())!;
        var savedSale = Assert.IsType<PosSaleUploadRequest>(await _factory.Services
            .GetRequiredService<PosEdgeSaleStore>().GetIssuedUploadAsync(issued.IssuedSale.DocumentId));
        Assert.Equal(issued.IssuedSale.DocumentId.Value, savedSale.DocumentId);
        Assert.Equal(orderId, savedSale.SourceOrderId);
        Assert.Equal(claimId, savedSale.OrderRecoveryClaimId);
        Assert.NotNull(issued.Receipt.FiscalNumber);
        Assert.Equal(48_200m, issued.IssuedSale.Total);
        var savedGeneric = Assert.Single(savedSale.Lines, line => line.ProductId == generic.ProductId);
        Assert.Equal(3m, savedGeneric.Quantity);
        Assert.Equal(35_700m, savedGeneric.LineTotal);
        Assert.Equal(7_000m, savedGeneric.DocumentUnitCost);
        Assert.Empty(issued.NextDraft.Lines);
        Assert.Equal(1, registrations);
        _serverHandler.BeforeSend = null;
        return issued;
    }

    [Fact]
    public async Task Scanner_and_temporaries_flow_through_the_protected_http_api()
    {
        var active = await Client.GetFromJsonAsync<PosDraft>("/edge/v1/drafts/active");
        Assert.NotNull(active);
        Assert.Empty(active!.Lines);
        var products = await Client.GetFromJsonAsync<OnlineSalesProductPage>(
            "/edge/v1/catalog/products?search=Product&take=20");
        var listedProduct = Assert.Single(products!.Items);
        Assert.Equal("P-1", listedProduct.ProductCode);
        Assert.Equal(100m, listedProduct.UnitPrice);
        Assert.Equal(19m, listedProduct.TaxRate);
        Assert.Equal("Base", listedProduct.PriceSource);


        var capture = await Client.PostAsJsonAsync(
            "/edge/v1/capture",
            new CaptureRequest("770123", null));
        capture.EnsureSuccessStatusCode();
        var captured = await capture.Content.ReadFromJsonAsync<PosCaptureResult>();
        Assert.Single(captured!.Draft!.Lines);

        var saved = await Client.PostAsJsonAsync(
            $"/edge/v1/drafts/{captured.Draft.DraftId.Value:D}/temporary",
            new SaveTemporaryRequest("Cliente espera", "REF-1", null));
        saved.EnsureSuccessStatusCode();
        var temporaries = await Client.GetFromJsonAsync<PosDraft[]>(
            "/edge/v1/temporaries?search=REF-1");
        Assert.Single(temporaries!);

        var recovered = await Client.PostAsync(
            $"/edge/v1/temporaries/{temporaries![0].DraftId.Value:D}/recover",
            null);
        recovered.EnsureSuccessStatusCode();
        var restored = await recovered.Content.ReadFromJsonAsync<PosDraft>();
        Assert.Single(restored!.Lines);

        var completed = await Client.PostAsJsonAsync(
            $"/edge/v1/drafts/{restored.DraftId.Value:D}/complete",
            new CompleteDraftRequest(
                null,
                [new CompletePaymentRequest("Cash", restored.PayableAmount, null)]));
        completed.EnsureSuccessStatusCode();
        var result = await completed.Content.ReadFromJsonAsync<CompletePosSaleResult>();

        Assert.Equal("VTA03-00000001", result!.IssuedSale.DocumentNumber);
        Assert.Equal("FV1", result.IssuedSale.FiscalNumber);
        Assert.Empty(result.NextDraft.Lines);
        Assert.Equal("VTA03-00000002", result.NextDocumentNumber.FullNumber);
        Assert.NotNull(result.NextFiscalNumber);
        Assert.Equal("FV2", result.NextFiscalNumber.FullNumber);
        Assert.Empty(_printer.Receipts);
        Assert.Equal(result.IssuedSale.DocumentNumber, result.Receipt.DocumentNumber);
        Assert.Equal(result.IssuedSale.FiscalNumber, result.Receipt.FiscalNumber);
        Assert.Equal(result.IssuedSale.Cufe, result.Receipt.Cufe);
        Assert.NotNull(result.IssuedSale.Cufe);
        Assert.Contains(result.IssuedSale.Cufe, result.Receipt.QrPayload);
        var localFiscal = await Client.GetFromJsonAsync<PosLocalFiscalStatus>(
            $"/edge/v1/sales/{result.IssuedSale.DocumentId.Value:D}/fiscal-status");
        Assert.NotNull(localFiscal);
        Assert.Equal(FiscalDocumentStatusCodes.LocallyIssuedPendingSync, localFiscal.Status);

        var sales = await Client.GetFromJsonAsync<SaleSearchPageContract>(
            $"/edge/v1/sales?search={result.IssuedSale.DocumentNumber}&skip=0&take=50");
        var found = Assert.Single(sales!.Items);
        Assert.Equal(result.IssuedSale.DocumentId, found.DocumentId);
        Assert.Equal(result.IssuedSale.DocumentNumber, found.DocumentNumber);
        Assert.Equal(result.IssuedSale.FiscalNumber, found.FiscalNumber);
        Assert.Equal(result.IssuedSale.Total, found.Total);
        Assert.Equal("Consumidor final", found.CustomerName);
        Assert.False(sales.HasMore);

        var reprint = await Client.PostAsync(
            $"/edge/v1/sales/{result.IssuedSale.DocumentId.Value:D}/reprint",
            null);
        Assert.True(
            reprint.StatusCode == HttpStatusCode.NoContent,
            await reprint.Content.ReadAsStringAsync());
        Assert.Single(_printer.Receipts);
        var reprinted = _printer.Receipts[0];
        Assert.Equal(result.IssuedSale.DocumentNumber, reprinted.DocumentNumber);
        Assert.Equal(result.IssuedSale.FiscalNumber, reprinted.FiscalNumber);
        Assert.Equal(result.IssuedSale.Cufe, reprinted.Cufe);
        Assert.Equal(result.IssuedSale.QrPayload, reprinted.QrPayload);
        await using var audit = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_path}");
        await audit.OpenAsync();
        await using var command = audit.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM PosPrintAudit WHERE DocumentId=$id;";
        command.Parameters.AddWithValue("$id", result.IssuedSale.DocumentId.Value);
        Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);

        var nextCapture = await Client.PostAsJsonAsync(
            "/edge/v1/capture",
            new CaptureRequest("770123", null));
        nextCapture.EnsureSuccessStatusCode();
        var nextCaptureResult = await nextCapture.Content.ReadFromJsonAsync<PosCaptureResult>();
        Assert.NotNull(nextCaptureResult);
        Assert.Equal(PosCaptureStatus.Added, nextCaptureResult.Status);
        Assert.Equal(result.NextDraft.DraftId, nextCaptureResult.Draft!.DraftId);
        Assert.Single(nextCaptureResult.Draft.Lines);

        var pausedResponse = await Client.PostAsJsonAsync(
            $"/edge/v1/drafts/{nextCaptureResult.Draft.DraftId.Value:D}/temporary",
            new SaveTemporaryRequest("Venta para eliminar", null, null));
        pausedResponse.EnsureSuccessStatusCode();
        var paused = await pausedResponse.Content.ReadFromJsonAsync<PosDraft>();

        using var deleted = await Client.DeleteAsync(
            $"/edge/v1/temporaries/{paused!.DraftId.Value:D}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        var remaining = await Client.GetFromJsonAsync<PosDraft[]>(
            "/edge/v1/temporaries");
        Assert.Empty(remaining!);
    }

    [Fact]
    public async Task Online_order_commit_can_clear_only_the_owned_local_draft()
    {
        using var client = AuthenticatedClient(_factory!);
        var capture = await client.PostAsJsonAsync(
            "/edge/v1/capture",
            new CaptureRequest("770123", null));
        capture.EnsureSuccessStatusCode();
        var captured = await capture.Content.ReadFromJsonAsync<PosCaptureResult>();
        Assert.Single(captured!.Draft!.Lines);

        var completed = await client.PostAsync(
            $"/edge/v1/drafts/{captured.Draft.DraftId.Value:D}/clear-after-online-commit",
            null);

        completed.EnsureSuccessStatusCode();
        var next = Assert.IsType<PosDraft>(
            await completed.Content.ReadFromJsonAsync<PosDraft>());
        Assert.Empty(next.Lines);
        Assert.NotEqual(captured.Draft.DraftId, next.DraftId);
        Assert.Equal(PosDraftStatus.Deleted,
            await DraftStatusAsync(captured.Draft.DraftId.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Incomplete_payment_form_identity_does_not_consume_a_local_receipt_number(bool accountOnly)
    {
        var response = await Client.PostAsJsonAsync("/edge/v1/capture", new CaptureRequest("770123", null));
        response.EnsureSuccessStatusCode();
        var draft = (await response.Content.ReadFromJsonAsync<PosCaptureResult>())!.Draft!;
        var url = $"/edge/v1/drafts/{draft.DraftId.Value:D}/complete";
        using var rejected = await Client.PostAsJsonAsync(url, new CompleteDraftRequest(null,
            [new("Cash", draft.PayableAmount, null, PaymentMethodId: accountOnly ? null : Guid.NewGuid(),
                AccountId: accountOnly ? Guid.NewGuid() : null)], DocumentType: PosSaleDocumentTypes.Receipt));
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Contains("identidad de las formas de pago", await rejected.Content.ReadAsStringAsync());
        Assert.Equal(PosDraftStatus.Active, await DraftStatusAsync(draft.DraftId.Value));
        using var accepted = await Client.PostAsJsonAsync(url, new CompleteDraftRequest(null,
            [new("Cash", draft.PayableAmount, null)], DocumentType: PosSaleDocumentTypes.Receipt));
        accepted.EnsureSuccessStatusCode();
        Assert.Equal("CVI03-00000001", (await accepted.Content.ReadFromJsonAsync<CompletePosSaleResult>())!.IssuedSale.DocumentNumber);
        using var scope = _factory!.Services.CreateScope();
        Assert.Single(await scope.ServiceProvider.GetRequiredService<PosEdgeSaleStore>().GetPendingOutboxAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Commercial_receipt_flows_through_the_local_http_api_without_fiscal_data(bool configured)
    {
        var active = await Client.GetFromJsonAsync<PosDraft>("/edge/v1/drafts/active");
        Assert.NotNull(active);

        var capture = await Client.PostAsJsonAsync(
            "/edge/v1/capture",
            new CaptureRequest("770123", null));
        capture.EnsureSuccessStatusCode();
        var captured = await capture.Content.ReadFromJsonAsync<PosCaptureResult>();
        Assert.NotNull(captured?.Draft);
        var firstForm = Guid.NewGuid();
        var secondForm = Guid.NewGuid();
        var firstAccount = Guid.NewGuid();
        var secondAccount = Guid.NewGuid();
        var payments = configured ? new[] {
            new CompletePaymentRequest("Cash", captured.Draft.PayableAmount / 2, null,
                PaymentMethodId: firstForm, PaymentMethodVersion: 1, PaymentMethodCode: "CASH-1",
                PaymentMethodName: "Caja uno", AccountId: firstAccount),
            new CompletePaymentRequest("Cash", captured.Draft.PayableAmount / 2, null,
                PaymentMethodId: secondForm, PaymentMethodVersion: 2, PaymentMethodCode: "CASH-2",
                PaymentMethodName: "Caja dos", AccountId: secondAccount) }
            : [new CompletePaymentRequest("Cash", captured.Draft.PayableAmount, null)];

        var completed = await Client.PostAsJsonAsync(
            $"/edge/v1/drafts/{captured.Draft.DraftId.Value:D}/complete",
            new CompleteDraftRequest(
                null,
                payments,
                DocumentType: PosSaleDocumentTypes.Receipt));
        completed.EnsureSuccessStatusCode();
        var result = await completed.Content.ReadFromJsonAsync<CompletePosSaleResult>();

        Assert.NotNull(result);
        Assert.Equal("CVI03-00000001", result.IssuedSale.DocumentNumber);
        Assert.Null(result.IssuedSale.FiscalNumber);
        Assert.Null(result.IssuedSale.Cufe);
        Assert.Null(result.IssuedSale.QrPayload);
        Assert.Null(result.NextFiscalNumber);
        Assert.Equal("CVI03-00000002", result.NextDocumentNumber.FullNumber);
        Assert.Empty(_printer.Receipts);
        Assert.Equal(PosSaleDocumentTypes.Receipt, result.Receipt.DocumentType);
        Assert.Null(result.Receipt.FiscalNumber);
        Assert.Null(result.Receipt.Cufe);
        Assert.Null(result.Receipt.QrPayload);
        if (configured)
        {
            using var scope = _factory!.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<PosEdgeSaleStore>();
            var upload = (await store.GetIssuedUploadAsync(result.IssuedSale.DocumentId))!;
            Assert.Equal(new[] { firstForm, secondForm }, upload.Payments.Select(payment => payment.PaymentMethodId!.Value));
            Assert.Equal(new[] { firstAccount, secondAccount }, upload.Payments.Select(payment => payment.AccountId!.Value));
            Assert.Equal(new[] { "Caja uno", "Caja dos" }, result.Receipt.Payments.Select(payment => payment.PaymentMethodName));
            Assert.Equal(new[] { firstForm, secondForm }, result.Receipt.ToPrintDocument().Payments.Select(payment => payment.PaymentMethodId!.Value));
        }

        var sales = await Client.GetFromJsonAsync<SaleSearchPageContract>(
            $"/edge/v1/sales?search={result.IssuedSale.DocumentNumber}&skip=0&take=50");
        var found = Assert.Single(sales!.Items);
        Assert.Equal(result.IssuedSale.DocumentId, found.DocumentId);
        Assert.Equal(PosSaleDocumentTypes.Receipt, found.DocumentType);
        Assert.Equal(result.IssuedSale.DocumentNumber, found.DocumentNumber);
        Assert.Null(found.FiscalNumber);

        var reprint = await Client.PostAsync(
            $"/edge/v1/sales/{result.IssuedSale.DocumentId.Value:D}/reprint",
            null);
        Assert.Equal(HttpStatusCode.NoContent, reprint.StatusCode);
        Assert.Single(_printer.Receipts);
        Assert.Equal(PosSaleDocumentTypes.Receipt, _printer.Receipts[0].DocumentType);
        if (configured)
            Assert.Equal(new[] { "Caja uno", "Caja dos" }, _printer.Receipts[0].Payments.Select(payment => payment.PaymentMethodName));
    }

    [Fact]
    public async Task Offline_customer_withholding_is_collected_net_and_travels_in_the_sale_and_receipt()
    {
        var customers = await Client.GetFromJsonAsync<CustomerSearchPageContract>(
            "/edge/v1/customers?search=300&take=50");
        var customer = Assert.Single(customers!.Items);
        var active = await Client.GetFromJsonAsync<PosDraft>("/edge/v1/drafts/active");
        Assert.NotNull(active);

        var selectedResponse = await Client.PutAsJsonAsync(
            $"/edge/v1/drafts/{active!.DraftId.Value:D}/customer",
            new SelectCustomerRequest(customer.CustomerId, customer.PartySiteId));
        selectedResponse.EnsureSuccessStatusCode();
        var captureResponse = await Client.PostAsJsonAsync(
            "/edge/v1/capture",
            new CaptureRequest("770123", null));
        captureResponse.EnsureSuccessStatusCode();
        var draft = (await captureResponse.Content.ReadFromJsonAsync<PosCaptureResult>())!.Draft!;

        var settlement = await Client.GetFromJsonAsync<WithholdingCalculationSnapshot>(
            $"/edge/v1/drafts/{draft.DraftId.Value:D}/settlement");
        Assert.NotNull(settlement);
        Assert.Equal(draft.PayableAmount, settlement!.GrossAmount);
        Assert.Empty(settlement.Lines);
        var rules = await Client.GetFromJsonAsync<PosWithholdingRule[]>("/edge/v1/withholdings");
        var rule = Assert.Single(rules!);
        var expected = decimal.Round(draft.UntaxedAmount * 0.025m, 2, MidpointRounding.AwayFromZero);
        settlement = settlement with { NetAmount = settlement.GrossAmount - expected, WithholdingTotal = expected };
        var roundingAdjustment = PosPaymentRoundingPolicy.Adjustment(settlement.NetAmount);

        var completedResponse = await Client.PostAsJsonAsync(
            $"/edge/v1/drafts/{draft.DraftId.Value:D}/complete",
            new CompleteDraftRequest(
                null,
                [new CompletePaymentRequest(
                    "Cash", settlement.NetAmount, null,
                    RoundingAdjustment: roundingAdjustment)],
                WithholdingAdjustments: [new(rule.RuleId, rule.Version, Guid.NewGuid())]));
        completedResponse.EnsureSuccessStatusCode();
        var completed = await completedResponse.Content.ReadFromJsonAsync<CompletePosSaleResult>();
        Assert.NotNull(completed);
        Assert.Equal(settlement.WithholdingTotal, completed!.Receipt.WithholdingTotal);
        Assert.Equal(PosPaymentRoundingPolicy.RoundedTotal(settlement.NetAmount),
            completed.Receipt.NetPayableAmount);
        Assert.Equal(roundingAdjustment, completed.Receipt.PayableRoundingAmount);
        Assert.Single(completed.Receipt.Withholdings!);
        Assert.Equal(settlement.NetAmount, Assert.Single(completed.Receipt.Payments).Amount);

        Assert.Empty(_printer.Receipts);
        Assert.Equal(settlement.WithholdingTotal, completed.Receipt.WithholdingTotal);
        Assert.Equal(PosPaymentRoundingPolicy.RoundedTotal(settlement.NetAmount),
            completed.Receipt.NetPayableAmount);
        var rendered = Encoding.UTF8.GetString(new EscPosReceiptRenderer().Render(completed.Receipt));
        Assert.Contains("Total retenciones", rendered);
        Assert.Contains("Total", rendered);

        using var scope = _factory!.Services.CreateScope();
        var sales = scope.ServiceProvider.GetRequiredService<PosEdgeSaleStore>();
        var pending = Assert.Single(await sales.GetPendingOutboxAsync());
        var upload = PosSaleContractSerializer.Deserialize(pending.Payload);
        Assert.Equal(settlement.WithholdingTotal,
            upload.CommercialSnapshot.Withholding!.WithholdingTotal);
        Assert.Equal(PosPaymentRoundingPolicy.RoundedTotal(settlement.NetAmount),
            upload.CommercialSnapshot.NetPayableAmount);
        Assert.Equal(settlement.NetAmount, Assert.Single(upload.Payments).Amount);
        Assert.Equal(roundingAdjustment, Assert.Single(upload.Payments).RoundingAdjustment);
    }

    [Fact]
    public async Task Completion_returns_the_next_draft_without_waiting_for_direct_print()
    {
        var capture = await Client.PostAsJsonAsync(
            "/edge/v1/capture",
            new CaptureRequest("770123", null));
        capture.EnsureSuccessStatusCode();
        var draft = (await capture.Content.ReadFromJsonAsync<PosCaptureResult>())!.Draft!;
        var completed = await Client.PostAsJsonAsync(
            $"/edge/v1/drafts/{draft.DraftId.Value:D}/complete",
            new CompleteDraftRequest(
                null,
                [new CompletePaymentRequest("Cash", draft.PayableAmount, null)],
                DocumentType: PosSaleDocumentTypes.Receipt));

        completed.EnsureSuccessStatusCode();
        var result = await completed.Content.ReadFromJsonAsync<CompletePosSaleResult>();
        Assert.NotNull(result);
        Assert.False(result.PrintedDirectly);
        Assert.Null(result.PrintError);
        Assert.Equal(result.IssuedSale.DocumentId, result.Receipt.DocumentId);
        Assert.Empty(result.NextDraft.Lines);
        Assert.Empty(_printer.Receipts);
        var active = await Client.GetFromJsonAsync<PosDraft>("/edge/v1/drafts/active");
        Assert.Equal(result.NextDraft.DraftId, active!.DraftId);
    }

    [Fact]
    public async Task Closing_and_reopening_the_POS_client_restores_the_active_sale()
    {
        var customers = await Client.GetFromJsonAsync<CustomerSearchPageContract>(
            "/edge/v1/customers?search=300&take=50");
        var customer = Assert.Single(customers!.Items);

        var active = await Client.GetFromJsonAsync<PosDraft>("/edge/v1/drafts/active");
        var selectedResponse = await Client.PutAsJsonAsync(
            $"/edge/v1/drafts/{active!.DraftId.Value:D}/customer",
            new SelectCustomerRequest(customer.CustomerId, customer.PartySiteId));
        selectedResponse.EnsureSuccessStatusCode();

        var captureResponse = await Client.PostAsJsonAsync(
            "/edge/v1/capture",
            new CaptureRequest("770123", null));
        captureResponse.EnsureSuccessStatusCode();
        var captured = await captureResponse.Content.ReadFromJsonAsync<PosCaptureResult>();
        var line = Assert.Single(captured!.Draft!.Lines);

        var quantityResponse = await Client.PutAsJsonAsync(
            $"/edge/v1/drafts/{captured.Draft.DraftId.Value:D}/lines/{line.LineId:D}/quantity",
            new QuantityRequest(3m));
        quantityResponse.EnsureSuccessStatusCode();
        var quantityChanged = await quantityResponse.Content.ReadFromJsonAsync<PosCaptureResult>();

        var discountResponse = await Client.PutAsJsonAsync(
            $"/edge/v1/drafts/{captured.Draft.DraftId.Value:D}/lines/{line.LineId:D}/discount",
            new DiscountRequest(12m));
        discountResponse.EnsureSuccessStatusCode();

        using var reopenedWindow = _factory!.CreateClient();
        reopenedWindow.DefaultRequestHeaders.Add("X-Auraly-Edge-Session", Token);
        reopenedWindow.DefaultRequestHeaders.Add("X-Auraly-User-Session", _userSessionToken);
        var restored = await reopenedWindow.GetFromJsonAsync<PosDraft>(
            "/edge/v1/drafts/active");

        Assert.NotNull(restored);
        Assert.Equal(captured.Draft.DraftId, restored!.DraftId);
        Assert.Equal(customer.CustomerId, restored.CustomerId);
        var restoredLine = Assert.Single(restored.Lines);
        Assert.Equal(3m, restoredLine.Quantity);
        Assert.Equal(12m, restoredLine.Discount);
        Assert.Equal(
            quantityChanged!.Draft!.Lines.Single().UnitPrice,
            restoredLine.UnitPrice);
    }

    [Fact]
    public async Task Cashier_can_find_a_local_customer_apply_its_price_and_discount_the_line()
    {
        var customerJson = await Client.GetStringAsync(
            "/edge/v1/customers?search=300&take=50");
        Assert.DoesNotContain("defaultDueDays", customerJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("defaultCreditDueDays", customerJson, StringComparison.OrdinalIgnoreCase);
        var customers = JsonSerializer.Deserialize<CustomerSearchPageContract>(
            customerJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var customer = Assert.Single(customers!.Items);
        Assert.Equal("Cliente POS", customer.Name);
        Assert.True(customer.IsCreditEnabled);
        Assert.Equal(500_000m, customer.AvailableCredit);

        var active = await Client.GetFromJsonAsync<PosDraft>("/edge/v1/drafts/active");
        var incompleteSelection = await Client.PutAsJsonAsync(
            $"/edge/v1/drafts/{active!.DraftId.Value:D}/customer",
            new SelectCustomerRequest(customer.CustomerId));
        Assert.Equal(HttpStatusCode.BadRequest, incompleteSelection.StatusCode);

        var selectedResponse = await Client.PutAsJsonAsync(
            $"/edge/v1/drafts/{active!.DraftId.Value:D}/customer",
            new SelectCustomerRequest(customer.CustomerId, customer.PartySiteId));
        selectedResponse.EnsureSuccessStatusCode();
        var selected = await selectedResponse.Content.ReadFromJsonAsync<PosCustomerSelectionView>();
        Assert.Equal(customer.CustomerId, selected!.Draft.CustomerId);
        Assert.Equal(500_000m, selected.Customer!.AvailableCredit);

        var capture = await Client.PostAsJsonAsync(
            "/edge/v1/capture",
            new CaptureRequest("770123", null));
        capture.EnsureSuccessStatusCode();
        var captured = await capture.Content.ReadFromJsonAsync<PosCaptureResult>();
        var line = Assert.Single(captured!.Draft!.Lines);
        Assert.Equal(80m, line.UnitPrice);
        Assert.Equal("PriceChannel", line.PriceSource);

        var discountResponse = await Client.PutAsJsonAsync(
            $"/edge/v1/drafts/{captured.Draft.DraftId.Value:D}/lines",
            new UpdateDraftLinesRequest(
            [
                new UpdateSalesDraftLineRequest(
                    line.LineId,
                    line.Description,
                    line.PublicUnitPrice,
                    5m,
                    line.DocumentUnitCost)
            ]));
        discountResponse.EnsureSuccessStatusCode();
        var discounted = await discountResponse.Content.ReadFromJsonAsync<PosDraft>();
        Assert.Equal(5m, Assert.Single(discounted!.Lines).Discount);
        Assert.Equal(63.03m, discounted.UntaxedAmount);
        Assert.Equal(75m, discounted.PayableAmount);

        var consumerResponse = await Client.PutAsJsonAsync(
            $"/edge/v1/drafts/{captured.Draft.DraftId.Value:D}/customer",
            new SelectCustomerRequest(null));
        consumerResponse.EnsureSuccessStatusCode();
        var consumer = await consumerResponse.Content.ReadFromJsonAsync<PosCustomerSelection>();
        Assert.Null(consumer!.Draft.CustomerId);
        Assert.Equal(100m, Assert.Single(consumer.Draft.Lines).UnitPrice);
        Assert.Null(consumer.Customer);
    }

    [Fact]
    public async Task Product_verifier_keeps_public_price_even_when_the_selected_customer_has_a_channel()
    {
        var customers = await Client.GetFromJsonAsync<CustomerSearchPageContract>(
            "/edge/v1/customers?search=300&take=50");
        var customer = Assert.Single(customers!.Items);

        var regularJson = await Client.GetFromJsonAsync<JsonElement>(
            $"/edge/v1/catalog/products?search=770123&take=20&customerId={customer.CustomerId:D}");
        var regular = regularJson.GetProperty("items")[0];
        Assert.Equal(80m, regular.GetProperty("unitPrice").GetDecimal());
        Assert.Equal("PriceChannel", regular.GetProperty("priceSource").GetString());

        var verifierJson = await Client.GetFromJsonAsync<JsonElement>(
            $"/edge/v1/catalog/products?search=770123&take=20&customerId={customer.CustomerId:D}&publicPriceOnly=true");
        var verifier = verifierJson.GetProperty("items")[0];
        Assert.Equal(100m, verifier.GetProperty("unitPrice").GetDecimal());
        Assert.Equal("Base", verifier.GetProperty("priceSource").GetString());
    }

    [Fact]
    public async Task Selected_customer_channel_reprices_all_lines_when_accumulated_quantity_reaches_a_tier()
    {
        var customers = await Client.GetFromJsonAsync<CustomerSearchPageContract>(
            "/edge/v1/customers?search=400&take=50");
        var customer = Assert.Single(customers!.Items);
        Assert.Equal("Cliente canal escalonado POS", customer.Name);
        Assert.NotNull(customer.PriceChannelId);

        var active = await Client.GetFromJsonAsync<PosDraft>("/edge/v1/drafts/active");
        var selectedResponse = await Client.PutAsJsonAsync(
            $"/edge/v1/drafts/{active!.DraftId.Value:D}/customer",
            new SelectCustomerRequest(customer.CustomerId, customer.PartySiteId));
        selectedResponse.EnsureSuccessStatusCode();

        var firstResponse = await Client.PostAsJsonAsync(
            "/edge/v1/capture",
            new CaptureRequest("770123", null));
        firstResponse.EnsureSuccessStatusCode();
        var first = await firstResponse.Content.ReadFromJsonAsync<PosCaptureResult>();
        var firstLine = Assert.Single(first!.Draft!.Lines);
        Assert.Equal(1m, firstLine.Quantity);
        Assert.Equal(90m, firstLine.UnitPrice);
        Assert.Equal("PriceChannel", firstLine.PriceSource);

        var secondResponse = await Client.PostAsJsonAsync(
            "/edge/v1/capture",
            new CaptureRequest("770123", null));
        secondResponse.EnsureSuccessStatusCode();
        var second = await secondResponse.Content.ReadFromJsonAsync<PosCaptureResult>();
        Assert.Equal(2, second!.Draft!.Lines.Count);
        Assert.All(second.Draft.Lines, line => Assert.Equal(1m, line.Quantity));
        Assert.All(second.Draft.Lines, line => Assert.Equal(90m, line.UnitPrice));
        Assert.Equal(2, second.Draft.Lines.Select(line => line.LineId).Distinct().Count());

        var quantityResponse = await Client.PutAsJsonAsync(
            $"/edge/v1/drafts/{second.Draft.DraftId.Value:D}/lines/{firstLine.LineId:D}/quantity",
            new QuantityRequest(2m));
        quantityResponse.EnsureSuccessStatusCode();
        var changed = await quantityResponse.Content.ReadFromJsonAsync<PosCaptureResult>();
        Assert.Equal(new[] { 1m, 2m }, changed!.Draft!.Lines.Select(line => line.Quantity).Order().ToArray());
        Assert.All(changed.Draft.Lines, line => Assert.Equal(70m, line.UnitPrice));
        Assert.All(changed.Draft.Lines, line => Assert.Equal("PriceChannel", line.PriceSource));
    }

    [Fact]
    public async Task Channel_exclusion_keeps_product_sellable_at_public_price()
    {
        var customers = await Client.GetFromJsonAsync<CustomerSearchPageContract>(
            "/edge/v1/customers?search=500&take=50");
        var customer = Assert.Single(customers!.Items);
        Assert.NotNull(customer.PriceChannelId);

        var active = await Client.GetFromJsonAsync<PosDraft>("/edge/v1/drafts/active");
        var selectedResponse = await Client.PutAsJsonAsync(
            $"/edge/v1/drafts/{active!.DraftId.Value:D}/customer",
            new SelectCustomerRequest(customer.CustomerId, customer.PartySiteId));
        selectedResponse.EnsureSuccessStatusCode();

        var captureResponse = await Client.PostAsJsonAsync(
            "/edge/v1/capture",
            new CaptureRequest("770123", null));
        captureResponse.EnsureSuccessStatusCode();
        var captured = await captureResponse.Content.ReadFromJsonAsync<PosCaptureResult>();
        var line = Assert.Single(captured!.Draft!.Lines);
        Assert.Equal(100m, line.UnitPrice);
        Assert.Equal("Base", line.PriceSource);
    }

    [Fact]
    public async Task Enrolled_cashier_can_log_in_locally_while_Auraly_Server_is_offline()
    {
        // The test host uses UnavailableServerHandler for every server request.
        // Authentication must therefore be resolved exclusively from the
        // durable protected local identity snapshot.
        using var loginClient = _factory!.CreateClient();
        loginClient.DefaultRequestHeaders.Add("X-Auraly-Edge-Session", Token);

        using var response = await loginClient.PostAsJsonAsync(
            "/edge/v1/auth/login",
            new PosLocalLoginRequest("cashier", "Cashier-Password-1"));

        response.EnsureSuccessStatusCode();
        var session = await response.Content.ReadFromJsonAsync<PosLocalUserSession>();
        Assert.NotNull(session);
        Assert.Equal("Cajera de prueba", session.DisplayName);
        Assert.Equal(Guid.Empty, session.WorkSessionId);
        loginClient.DefaultRequestHeaders.Add(
            "X-Auraly-User-Session", session.Token);
        using var open = await loginClient.PostAsync(
            "/edge/v1/work-sessions/current", null);
        open.EnsureSuccessStatusCode();
        var operational = await open.Content.ReadFromJsonAsync<PosLocalUserSession>();
        Assert.NotEqual(Guid.Empty, operational!.WorkSessionId);
    }

    [Fact]
    public async Task Closure_requests_and_applies_the_permission_for_the_current_cashier_only()
    {
        using var factory = _factory!.WithWebHostBuilder(host => host.ConfigureServices(services =>
        {
            // Observe the endpoint's signal without the background reader consuming it.
            var synchronizationWorker = services.Single(registration =>
                registration.ImplementationType == typeof(PosEventDrivenSynchronizationHostedService));
            services.Remove(synchronizationWorker);
        }));
        using var currentCashier = factory.CreateClient();
        currentCashier.DefaultRequestHeaders.Add("X-Auraly-Edge-Session", Token);
        currentCashier.DefaultRequestHeaders.Add("X-Auraly-User-Session", _userSessionToken);
        var synchronization = factory.Services.GetRequiredService<PosSynchronizationSignal>();

        using var capture = await currentCashier.PostAsJsonAsync("/edge/v1/capture", new CaptureRequest("770123", null));
        capture.EnsureSuccessStatusCode();
        var foreignDraft = (await capture.Content.ReadFromJsonAsync<PosCaptureResult>())!.Draft!;
        using var save = await currentCashier.PostAsJsonAsync($"/edge/v1/drafts/{foreignDraft.DraftId.Value:D}/temporary",
            new SaveTemporaryRequest("Otro turno", null, null));
        save.EnsureSuccessStatusCode();

        var userId = Guid.NewGuid();
        const string password = "Restricted-Cashier-Password-1";
        var now = DateTimeOffset.UtcNow;
        var identities = factory.Services.GetRequiredService<PosLocalIdentityStore>();
        await identities.ApplySnapshotAsync(new PosOfflineIdentitySnapshot(
            "restricted-cashier", now, now.AddDays(1),
            [new PosOfflineUserProjection(userId, "restricted", "Cajero restringido",
                [CommercePermissionCodes.SalesCreate], PosOfflinePasswordHasher.Hash(password, now))]));
        using var cashier = factory.CreateClient();
        cashier.DefaultRequestHeaders.Add("X-Auraly-Edge-Session", Token);
        using var login = await cashier.PostAsJsonAsync("/edge/v1/auth/login", new PosLocalLoginRequest("restricted", password));
        login.EnsureSuccessStatusCode();
        cashier.DefaultRequestHeaders.Add("X-Auraly-User-Session",
            (await login.Content.ReadFromJsonAsync<PosLocalUserSession>())!.Token);
        using var opened = await cashier.PostAsync("/edge/v1/work-sessions/current", null);
        opened.EnsureSuccessStatusCode();
        using (var openSignalDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
        {
            var openSignal = await synchronization.ReadAsync(openSignalDeadline.Token);
            Assert.True(openSignal.HasFlag(PosSynchronizationTrigger.LocalOutbox));
        }

        Assert.Single((await cashier.GetFromJsonAsync<PosDraft[]>("/edge/v1/temporaries"))!);
        var draft = (await cashier.GetFromJsonAsync<PosDraft>("/edge/v1/drafts/active"))!;
        const string previewPath = "/edge/v1/work-sessions/current/closure-preview";
        using var challenge = await cashier.PostAsJsonAsync(previewPath, new PreviewLocalWorkSessionClosureRequest(draft.DraftId.Value));
        Assert.Equal((HttpStatusCode)428, challenge.StatusCode);
        var permission = (await challenge.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("permissionResource").GetString();
        Assert.Equal(WorkSessionPermissionCodes.Close, permission);

        var approvalId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        var supervisorId = Guid.NewGuid();
        var reservePath = $"/api/pos/v1/approvals/{approvalId:D}/reserve";
        var completePath = $"/api/pos/v1/approvals/{approvalId:D}/complete";
        ReservePosApprovalForDeviceRequest? reserved = null;
        var completions = 0;
        _serverHandler.BeforeSend = async message =>
        {
            if (message.RequestUri!.AbsolutePath == reservePath)
                reserved = await message.Content!.ReadFromJsonAsync<ReservePosApprovalForDeviceRequest>();
            if (message.RequestUri.AbsolutePath == completePath) completions++;
        };
        _serverHandler.Reply = message => message.RequestUri!.AbsolutePath switch
        {
            var path when path == reservePath => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new PosApprovalDeviceReservation(approvalId, supervisorId, operationId))
            },
            var path when path == completePath => new HttpResponseMessage(HttpStatusCode.NoContent),
            _ => null
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, previewPath)
        {
            Content = JsonContent.Create(new PreviewLocalWorkSessionClosureRequest(draft.DraftId.Value))
        };
        request.Headers.Add("X-Auraly-Approval-Id", approvalId.ToString("D"));
        request.Headers.Add("X-Auraly-Operation-Id", operationId.ToString("D"));
        using var preview = await cashier.SendAsync(request);
        Assert.True(preview.IsSuccessStatusCode, await preview.Content.ReadAsStringAsync());
        Assert.NotNull(reserved);
        Assert.Equal(permission, reserved.PermissionResource);
        Assert.Equal(userId, reserved.UserId);
        Assert.Equal(draft.Scope.WorkSessionId.Value, reserved.WorkSessionId);
        Assert.Equal(draft.DraftId.Value, reserved.DraftId);
        Assert.Equal(operationId, reserved.OperationId);
        Assert.Equal(0, completions);
        var authorizedPreview = (await preview.Content.ReadFromJsonAsync<AuthorizedWorkSessionClosurePreview>())!;
        using var closed = await cashier.PostAsJsonAsync("/edge/v1/work-sessions/current/close",
            new CloseLocalWorkSessionRequest(operationId, authorizedPreview.AuthorizationToken, 0m, [], null));
        Assert.True(closed.IsSuccessStatusCode, await closed.Content.ReadAsStringAsync());
        var closure = await closed.Content.ReadFromJsonAsync<CloseLocalWorkSessionResult>();
        Assert.NotNull(closure);
        Assert.True(closure.PrintedDirectly);
        Assert.Null(closure.ReceiptHtml);
        Assert.Equal(1, completions);

        using var closeSignalDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var closeSignal = await synchronization.ReadAsync(closeSignalDeadline.Token);
        Assert.Equal(PosSynchronizationTrigger.LocalOutbox, closeSignal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Enrolled_order_invoice_is_printed_once_in_the_offline_closure_after_retry(bool recoverFirst)
    {
        var sales = _factory!.Services.GetRequiredService<PosEdgeSaleStore>();
        var runtime = _factory.Services.GetRequiredService<PosEdgeRuntimeContext>();
        using var sessionResponse = await Client.PostAsync("/edge/v1/work-sessions/current", null);
        sessionResponse.EnsureSuccessStatusCode();
        var session = (await sessionResponse.Content.ReadFromJsonAsync<PosLocalUserSession>())!;

        await GrantOrderPermissionAsync(session.UserId, OrderPermissionCodes.Invoice);
        async Task<CompletePosSaleResult> DirectSaleAsync()
        {
            using var capture = await Client.PostAsJsonAsync("/edge/v1/capture", new CaptureRequest("770123", null));
            capture.EnsureSuccessStatusCode();
            var draft = (await capture.Content.ReadFromJsonAsync<PosCaptureResult>())!.Draft!;
            using var completion = await Client.PostAsJsonAsync(
                $"/edge/v1/drafts/{draft.DraftId.Value:D}/complete",
                new CompleteDraftRequest(null, [new("Cash", draft.PayableAmount, null)],
                    DocumentType: PosSaleDocumentTypes.Receipt));
            Assert.True(completion.IsSuccessStatusCode, await completion.Content.ReadAsStringAsync());
            return (await completion.Content.ReadFromJsonAsync<CompletePosSaleResult>())!;
        }

        var issued = recoverFirst ? await RecoverAndInvoiceOrderAsync() : await DirectSaleAsync();
        var nextDraft = issued.NextDraft;
        var localSale = Assert.IsType<PosSaleUploadRequest>(await sales.GetIssuedUploadAsync(issued.IssuedSale.DocumentId));
        Assert.Equal(recoverFirst, localSale.SourceOrderId.HasValue);

        var orderId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        const string orderNumber = "PED-42";
        const decimal orderAmount = 54_200m;
        var orderSale = localSale with
        {
            DocumentId = documentId,
            DeviceId = Guid.Empty,
            SourceMode = SaleSourceModes.Online,
            SourceOrderId = orderId,
            OrderRecoveryClaimId = null,
            FiscalSnapshot = null,
            UblSnapshot = null,
            DocumentNumber = localSale.DocumentNumber with { DocumentType = PosSaleDocumentTypes.Receipt, FullNumber = "CVI-ORD-42" },
            CommercialSnapshot = localSale.CommercialSnapshot with { PayableAmount = orderAmount },
            Payments = [new(1, "Cash", orderAmount, null)]
        };
        var confirmed = new InvoiceOrdersResponse(Guid.NewGuid(), "Completed", 1, 1, 0, false,
            [new(orderId, orderNumber, "Invoiced", documentId, orderSale.DocumentNumber.FullNumber, null, LocalSale: new(orderSale, null))]);
        var keys = new List<string>();
        var canReceiveConfirmation = false;
        _serverHandler.Reply = request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/pos/v1/work-sessions/opened")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { session.WorkSessionId }) };
            if (request.RequestUri.AbsolutePath != "/api/commerce/v1/orders/invoice") return null;
            keys.Add(request.Headers.GetValues("Idempotency-Key").Single());
            return canReceiveConfirmation
                ? new(HttpStatusCode.OK) { Content = JsonContent.Create(confirmed with { IsReplay = keys.Count > 1 }) }
                : null;
        };

        var input = new InvoiceOrdersRequest(session.WorkSessionId, runtime.WarehouseId.Value,
            session.UserId, [orderId], "Cash", null, PosSaleDocumentTypes.Receipt);
        async Task<HttpResponseMessage> InvoiceAsync(string key)
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, "/edge/v1/orders/invoice")
                { Content = JsonContent.Create(input) };
            message.Headers.Add("Idempotency-Key", key);
            return await Client.SendAsync(message);
        }

        var expectedCash = issued.IssuedSale.Total + orderAmount;
        if (recoverFirst) Assert.Equal(102_400m, expectedCash);
        using var previewRequest = await Client.PostAsJsonAsync("/edge/v1/work-sessions/current/closure-preview",
            new PreviewLocalWorkSessionClosureRequest(nextDraft.DraftId.Value));
        previewRequest.EnsureSuccessStatusCode();
        var authorization = (await previewRequest.Content.ReadFromJsonAsync<AuthorizedWorkSessionClosurePreview>())!;
        var closeRequest = new CloseLocalWorkSessionRequest(Guid.NewGuid(), authorization.AuthorizationToken,
            expectedCash, [new("Cash", expectedCash)], null);
        using var lostResponse = await InvoiceAsync("original-order-key");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, lostResponse.StatusCode);
        Assert.True(await sales.HasPendingOrderInvoiceAsync(session.WorkSessionId, CancellationToken.None));
        using var blockedPreview = await Client.PostAsJsonAsync("/edge/v1/work-sessions/current/closure-preview",
            new PreviewLocalWorkSessionClosureRequest(nextDraft.DraftId.Value));
        Assert.Equal(HttpStatusCode.Conflict, blockedPreview.StatusCode);
        Assert.Contains("OrderInvoiceConfirmationPending", await blockedPreview.Content.ReadAsStringAsync());
        using var blockedClose = await Client.PostAsJsonAsync("/edge/v1/work-sessions/current/close", closeRequest);
        Assert.Equal(HttpStatusCode.Conflict, blockedClose.StatusCode);
        Assert.Empty(_closurePrinter.Closures);

        canReceiveConfirmation = true;
        using var retried = await Client.PostAsync("/edge/v1/orders/invoice/retry", null);
        Assert.True(retried.IsSuccessStatusCode, await retried.Content.ReadAsStringAsync());
        using var replayed = await InvoiceAsync("original-order-key");
        Assert.True(replayed.IsSuccessStatusCode, await replayed.Content.ReadAsStringAsync());
        Assert.Null(Assert.Single((await replayed.Content.ReadFromJsonAsync<InvoiceOrdersResponse>())!.Results).LocalSale);
        Assert.Equal(["original-order-key", "original-order-key", "original-order-key"], keys);
        Assert.False(await sales.HasPendingOrderInvoiceAsync(session.WorkSessionId, CancellationToken.None));
        // The uploader may have already claimed the local sale. Verify both
        // durable documents and that the server sale never needs an upload.
        Assert.DoesNotContain(await sales.GetPendingOutboxAsync(), item => item.DocumentId.Value == documentId);
        var sessionSales = await sales.ReadWorkSessionSalesAsync(session.WorkSessionId);
        Assert.Equal(2, sessionSales.Count);
        Assert.Equal(issued.IssuedSale.Total, Assert.Single(sessionSales,
            sale => sale.DocumentNumber == localSale.DocumentNumber.FullNumber).Total);
        Assert.Equal(orderAmount, Assert.Single(sessionSales,
            sale => sale.DocumentNumber == orderSale.DocumentNumber.FullNumber).Total);

        await using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _path }.ToString()))
        {
            await db.OpenAsync();
            await using var read = db.CreateCommand();
            read.CommandText = """
                SELECT sale.SourceOrderNumber,outbox.Status,sale.FiscalSnapshotJson
                FROM IssuedSales sale JOIN Outbox outbox ON outbox.DocumentId=sale.DocumentId
                WHERE outbox.WorkSessionId=$session AND sale.DocumentId=$document;
                """;
            read.Parameters.AddWithValue("$session", session.WorkSessionId);
            read.Parameters.AddWithValue("$document", documentId);
            await using var row = await read.ExecuteReaderAsync();
            Assert.True(await row.ReadAsync());
            Assert.Equal(orderNumber, row.GetString(0));
            Assert.Equal("Uploaded", row.GetString(1));
            Assert.Equal(PosSaleContractSerializer.Serialize(orderSale), row.GetString(2));
            Assert.False(await row.ReadAsync());
        }

        _closurePrinter.Render = closure => WorkSessionClosureReceiptRenderer.RenderHtml(closure);
        _serverHandler.Reply = null;
        using var closed = await Client.PostAsJsonAsync("/edge/v1/work-sessions/current/close", closeRequest);
        Assert.True(closed.IsSuccessStatusCode, await closed.Content.ReadAsStringAsync());
        var result = (await closed.Content.ReadFromJsonAsync<CloseLocalWorkSessionResult>())!;
        Assert.Equal(2, result.Closure.SalesCount);
        Assert.Equal(expectedCash, result.Closure.ExpectedCash);
        Assert.Equal(expectedCash, result.Closure.CountedCash);
        Assert.Equal(0m, result.Closure.PaymentTotals.Single(payment => payment.PaymentMethodCode == "Cash").Difference);
        Assert.True(result.PrintedDirectly);
        Assert.Equal(2, Assert.Single(_closurePrinter.Closures).SalesCount);
        var amount = expectedCash.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("es-CO"));
        Assert.Contains($"<strong>$ {amount}</strong>", _closurePrinter.AttemptedHtml);
        Assert.Contains("CUADRA", _closurePrinter.AttemptedHtml);
        Assert.Contains("@page{size:80mm", _closurePrinter.AttemptedHtml);
        var narrowReceipt = WorkSessionClosureReceiptRenderer.RenderHtml(result.Closure, paperWidthMillimeters: 58);
        Assert.Contains("@page{size:58mm", narrowReceipt);
        Assert.Contains($"<strong>$ {amount}</strong>", narrowReceipt);
    }

    [Fact]
    public async Task Cashier_can_close_and_print_the_work_session_while_server_is_offline()
    {
        using var currentSessionResponse = await Client.PostAsync(
            "/edge/v1/work-sessions/current", null);
        currentSessionResponse.EnsureSuccessStatusCode();
        var currentSession = await currentSessionResponse.Content
            .ReadFromJsonAsync<PosLocalUserSession>();
        Assert.NotNull(currentSession);
        using (var scope = _factory!.Services.CreateScope())
        {
            var runtime = scope.ServiceProvider.GetRequiredService<PosEdgeRuntimeContext>();
            var cashStore = scope.ServiceProvider.GetRequiredService<PosCashMovementStore>();
            var closureStore = scope.ServiceProvider
                .GetRequiredService<PosOfflineWorkSessionClosureStore>();
            var cashEntryReasonId = Guid.NewGuid();
            var cashExitReasonId = Guid.NewGuid();
            await cashStore.ReplaceReasonsAsync(
                runtime.BusinessId.Value,
                [
                    new CashMovementReasonView(
                        cashEntryReasonId, runtime.BusinessId.Value, "BASE", "Base de caja",
                        CashMovementDirections.In, null,
                        "110505", "Caja general", true, true, true),
                    new CashMovementReasonView(
                        cashExitReasonId, runtime.BusinessId.Value, "GASTO", "Gasto de caja",
                        CashMovementDirections.Out, null,
                        "110505", "Caja general", true, true, true)
                ]);

            using var entry = await Client.PostAsJsonAsync(
                "/edge/v1/cash-movements",
                new QueueLocalCashMovementRequest(
                    Guid.NewGuid(), cashEntryReasonId, 5_000m, DateTimeOffset.UtcNow,
                    "BASE-LOCAL", "Entrada local", runtime.BusinessId.Value));
            entry.EnsureSuccessStatusCode();
            using var exit = await Client.PostAsJsonAsync(
                "/edge/v1/cash-movements",
                new QueueLocalCashMovementRequest(
                    Guid.NewGuid(), cashExitReasonId, 1_250m, DateTimeOffset.UtcNow,
                    "GASTO-LOCAL", "Salida local", runtime.BusinessId.Value));
            exit.EnsureSuccessStatusCode();
            await closureStore.RecordRefundAsync(new PosLocalWorkSessionRefund(
                Guid.NewGuid(), currentSession.WorkSessionId, "Cash", .50m));
            await closureStore.RecordRefundAsync(new PosLocalWorkSessionRefund(
                Guid.NewGuid(), currentSession.WorkSessionId, "CreditCard", .25m));
            await closureStore.RecordRefundAsync(new PosLocalWorkSessionRefund(
                Guid.NewGuid(), currentSession.WorkSessionId, "Transfer", .125m));
            await closureStore.RecordRefundAsync(new PosLocalWorkSessionRefund(
                Guid.NewGuid(), currentSession.WorkSessionId, "CustomerCredit", .375m));
        }

        var capture = await Client.PostAsJsonAsync(
            "/edge/v1/capture",
            new CaptureRequest("770123", null));
        capture.EnsureSuccessStatusCode();
        var captured = await capture.Content.ReadFromJsonAsync<PosCaptureResult>();
        var total = captured!.Draft!.PayableAmount;
        var cashAmount = decimal.Round(total * 0.50m, 2, MidpointRounding.AwayFromZero);
        var cardAmount = decimal.Round(total * 0.25m, 2, MidpointRounding.AwayFromZero);
        var transferAmount = total - cashAmount - cardAmount;
        var completed = await Client.PostAsJsonAsync(
            $"/edge/v1/drafts/{captured.Draft.DraftId.Value:D}/complete",
            new CompleteDraftRequest(
                null,
                [
                    new CompletePaymentRequest("Cash", cashAmount, null),
                    new CompletePaymentRequest("DebitCard", cardAmount, null, "Visa", "APPROVED-1"),
                    new CompletePaymentRequest("Transfer", transferAmount, "TRX-EDGE-1")
                ],
                DocumentType: PosSaleDocumentTypes.Receipt));
        Assert.True(
            completed.IsSuccessStatusCode,
            await completed.Content.ReadAsStringAsync());
        var nextDraft = (await completed.Content.ReadFromJsonAsync<CompletePosSaleResult>())!
            .NextDraft;

        var previewResponse = await Client.PostAsJsonAsync(
            "/edge/v1/work-sessions/current/closure-preview",
            new PreviewLocalWorkSessionClosureRequest(nextDraft.DraftId.Value));
        previewResponse.EnsureSuccessStatusCode();
        var preview = await previewResponse.Content
            .ReadFromJsonAsync<AuthorizedWorkSessionClosurePreview>();
        Assert.NotNull(preview);
        Assert.Equal(total, preview.Preview.TotalSales);
        Assert.Equal(3_750m, preview.Preview.TotalOther);
        Assert.Equal(1.25m, preview.Preview.TotalRefunds);
        Assert.Equal(4, preview.Preview.ReturnCount);
        Assert.Equal(total + 3_750m - 1.25m, preview.Preview.NetAmount);
        Assert.Equal(cashAmount + 3_749.50m, preview.Preview.ExpectedCash);
        var cashTotal = preview.Preview.PaymentTotals
            .Single(value => value.PaymentMethodCode == "Cash");
        Assert.Equal(.50m, cashTotal.RefundAmount);
        Assert.Equal(cashAmount + 3_749.50m, cashTotal.NetAmount);
        Assert.Equal(5_000m, cashTotal.CashEntryAmount);
        Assert.Equal(1_250m, cashTotal.CashExitAmount);
        var cashMovementDetails = Assert.IsAssignableFrom<
            IReadOnlyList<WorkSessionCashMovementDetail>>(preview.Preview.CashMovements);
        Assert.Equal(2, cashMovementDetails.Count);
        Assert.Equal(
            5_000m,
            cashMovementDetails
                .Where(value => value.Direction == CashMovementDirections.In)
                .Sum(value => value.Amount));
        Assert.Equal(
            1_250m,
            cashMovementDetails
                .Where(value => value.Direction == CashMovementDirections.Out)
                .Sum(value => value.Amount));
        Assert.Equal(
            cardAmount - .25m,
            preview.Preview.PaymentTotals.Single(value => value.PaymentMethodCode == "Card").NetAmount);
        Assert.Equal(
            .25m,
            preview.Preview.PaymentTotals.Single(value => value.PaymentMethodCode == "Card").RefundAmount);
        Assert.Equal(
            transferAmount - .125m,
            preview.Preview.PaymentTotals.Single(value => value.PaymentMethodCode == "Transfer").NetAmount);
        Assert.Equal(
            new[] { "Cash", "Card", "Transfer" },
            preview.Preview.PaymentTotals
                .Select(value => value.PaymentMethodCode));

        var operationId = Guid.NewGuid();
        var closeRequest = new CloseLocalWorkSessionRequest(
            operationId,
            preview.AuthorizationToken,
            cashAmount + 3_749.50m,
            [
                new WorkSessionPaymentCount("Cash", cashAmount + 3_749.50m),
                new WorkSessionPaymentCount("Card", cardAmount - .25m),
                new WorkSessionPaymentCount("Transfer", transferAmount - .125m)
            ],
            null);
        _closurePrinter.FailuresRemaining = 1;
        var closeResponse = await Client.PostAsJsonAsync(
            "/edge/v1/work-sessions/current/close",
            closeRequest);
        closeResponse.EnsureSuccessStatusCode();
        var closeResult = await closeResponse.Content.ReadFromJsonAsync<CloseLocalWorkSessionResult>();
        Assert.NotNull(closeResult);
        Assert.False(closeResult.PrintedDirectly);
        Assert.Contains("impresora", closeResult.PrintError, StringComparison.OrdinalIgnoreCase);
        var closure = closeResult.Closure;
        Assert.Equal(operationId, closure.WorkSessionClosureId);
        Assert.Equal(0, closure.CashDifference);
        Assert.Contains(operationId.ToString("D"), closeResult.ReceiptHtml, StringComparison.Ordinal);
        Assert.Equal(_closurePrinter.AttemptedHtml, closeResult.ReceiptHtml);
        Assert.Equal(1, _closurePrinter.RenderCount);
        Assert.Empty(_closurePrinter.Closures);

        using var renderAfterClosing = await Client.PostAsJsonAsync(
            "/edge/v1/render/work-session-closure", closure);
        Assert.Equal(HttpStatusCode.Conflict, renderAfterClosing.StatusCode);

        await using var database = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={_path}");
        await database.OpenAsync();
        await using var command = database.CreateCommand();
        command.CommandText = """
            SELECT Status FROM Outbox
            WHERE DocumentId=$operation AND Type='work-session.closed';
            """;
        command.Parameters.AddWithValue("$operation", operationId.ToString("D"));
        Assert.Contains(
            (string)(await command.ExecuteScalarAsync())!,
            new[] { "Pending", "RetryScheduled", "Uploading" });

        using var healthClient = _factory!.CreateClient();
        healthClient.DefaultRequestHeaders.Add("X-Auraly-Edge-Session", Token);
        var health = await healthClient.GetFromJsonAsync<JsonElement>("/edge/v1/health");
        Assert.True(health.GetProperty("pendingSynchronizationCount").GetInt32() >= 2);
        Assert.NotEqual(
            JsonValueKind.Null,
            health.GetProperty("oldestPendingSynchronizationAt").ValueKind);

        // Closing the cash session must not close authentication. Re-entering POS
        // with the same token opens the next local operational stream.
        using var openNext = await Client.PostAsync(
            "/edge/v1/work-sessions/current", null);
        openNext.EnsureSuccessStatusCode();
        var nextSession = await openNext.Content.ReadFromJsonAsync<PosLocalUserSession>();
        Assert.NotEqual(closure.WorkSessionId, nextSession!.WorkSessionId);
    }

    [Fact]
    public async Task Five_wrong_passwords_lock_the_local_cashier_temporarily()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            using var response = await Client.PostAsJsonAsync(
                "/edge/v1/auth/login",
                new PosLocalLoginRequest("cashier", "wrong-password"));
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        using var locked = await Client.PostAsJsonAsync(
            "/edge/v1/auth/login",
            new PosLocalLoginRequest("cashier", "Cashier-Password-1"));
        Assert.Equal((HttpStatusCode)423, locked.StatusCode);
    }

    [Fact]
    public async Task A_new_local_login_invalidates_the_previous_session_and_restores_the_user_draft()
    {
        var capture = await Client.PostAsJsonAsync(
            "/edge/v1/capture",
            new CaptureRequest("770123", null));
        capture.EnsureSuccessStatusCode();
        var captured = await capture.Content.ReadFromJsonAsync<PosCaptureResult>();

        using var loginClient = _factory!.CreateClient();
        loginClient.DefaultRequestHeaders.Add("X-Auraly-Edge-Session", Token);
        var login = await loginClient.PostAsJsonAsync(
            "/edge/v1/auth/login",
            new PosLocalLoginRequest("cashier", "Cashier-Password-1"));
        login.EnsureSuccessStatusCode();
        var replacement = await login.Content.ReadFromJsonAsync<PosLocalUserSession>();

        using var previousSessionResponse = await Client.GetAsync("/edge/v1/drafts/active");
        Assert.Equal(HttpStatusCode.Unauthorized, previousSessionResponse.StatusCode);
        var previousSessionProblem = await previousSessionResponse.Content
            .ReadFromJsonAsync<JsonElement>();
        Assert.Equal(
            "LoginReplaced",
            previousSessionProblem.GetProperty("code").GetString());

        using var replacementClient = _factory.CreateClient();
        replacementClient.DefaultRequestHeaders.Add("X-Auraly-Edge-Session", Token);
        replacementClient.DefaultRequestHeaders.Add(
            "X-Auraly-User-Session", replacement!.Token);
        using var open = await replacementClient.PostAsync(
            "/edge/v1/work-sessions/current", null);
        open.EnsureSuccessStatusCode();
        var restored = await replacementClient.GetFromJsonAsync<PosDraft>(
            "/edge/v1/drafts/active");
        Assert.Equal(captured!.Draft!.DraftId, restored!.DraftId);
        Assert.Single(restored.Lines);
    }

    [Fact]
    public async Task Local_login_and_each_POS_bootstrap_query_complete_in_under_one_second()
    {
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Add("X-Auraly-Edge-Session", Token);

        var login = await MeasureAsync(
            "login local",
            () => client.PostAsJsonAsync(
                "/edge/v1/auth/login",
                new PosLocalLoginRequest("cashier", "Cashier-Password-1")));
        login.Value.EnsureSuccessStatusCode();
        var session = await login.Value.Content.ReadFromJsonAsync<PosLocalUserSession>();
        client.DefaultRequestHeaders.Add(
            "X-Auraly-User-Session",
            Assert.IsType<string>(session!.Token));

        var open = await MeasureAsync(
            "abrir o recuperar sesión de caja",
            () => client.PostAsync("/edge/v1/work-sessions/current", null));
        open.Value.EnsureSuccessStatusCode();

        foreach (var request in new[]
        {
            (Name: "estado local", Path: "/edge/v1/health"),
            (Name: "borrador activo", Path: "/edge/v1/drafts/active"),
            (Name: "ventas pausadas", Path: "/edge/v1/temporaries"),
            (Name: "siguiente numeración", Path: "/edge/v1/sales/next-number?documentType=SalesInvoice"),
            (Name: "búsqueda local de producto", Path: "/edge/v1/catalog/products?search=770123&skip=0&take=50")
        })
        {
            var measured = await MeasureAsync(request.Name, () => client.GetAsync(request.Path));
            measured.Value.EnsureSuccessStatusCode();
        }

        var capture = await MeasureAsync(
            "agregar producto local",
            () => client.PostAsJsonAsync(
                "/edge/v1/capture",
                new { value = "770123" }));
        capture.Value.EnsureSuccessStatusCode();

        static async Task<(T Value, TimeSpan Elapsed)> MeasureAsync<T>(
            string operation,
            Func<Task<T>> execute)
        {
            var stopwatch = Stopwatch.StartNew();
            var value = await execute();
            stopwatch.Stop();
            Assert.True(
                stopwatch.Elapsed < TimeSpan.FromSeconds(1),
                $"{operation} tardó {stopwatch.Elapsed.TotalMilliseconds:N0} ms.");
            return (value, stopwatch.Elapsed);
        }
    }

    [Fact]
    public async Task A_reenrolled_device_does_not_revoke_its_new_login_from_a_historical_lease()
    {
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_path}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO PosOfflineAuthenticationLeases(
                  LeaseId,TenantId,UserId,DeviceId,KeyId,Algorithm,SignedPayload,Signature,
                  IssuedAt,NotBefore,ExpiresAt,LastObservedAt,Status,UpdatedAt)
                SELECT $lease,$tenant,UserId,$oldDevice,'key','ES256','payload','signature',
                  $issued,$issued,$expires,$issued,'Active',$issued
                FROM PosOfflineUsers WHERE NormalizedUsername='CASHIER';
                """;
            command.Parameters.AddWithValue("$lease", Guid.NewGuid().ToString("D"));
            command.Parameters.AddWithValue("$tenant", Guid.NewGuid().ToString("D"));
            command.Parameters.AddWithValue("$oldDevice", Guid.NewGuid().ToString("D"));
            command.Parameters.AddWithValue("$issued", DateTimeOffset.UtcNow.AddDays(-2).ToString("O"));
            command.Parameters.AddWithValue("$expires", DateTimeOffset.UtcNow.AddDays(2).ToString("O"));
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        var handler = new RejectingHistoricalLeaseHandler();
        using var factory = _factory!.WithWebHostBuilder(webHost =>
            webHost.ConfigureServices(services =>
            {
                services.RemoveAll<HttpClient>();
                services.AddSingleton(new HttpClient(handler)
                    { BaseAddress = new Uri("http://127.0.0.1:59999") });
            }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Auraly-Edge-Session", Token);
        using var login = await client.PostAsJsonAsync(
            "/edge/v1/auth/login",
            new PosLocalLoginRequest("cashier", "Cashier-Password-1"));
        login.EnsureSuccessStatusCode();
        var session = await login.Content.ReadFromJsonAsync<PosLocalUserSession>();
        client.DefaultRequestHeaders.Add("X-Auraly-User-Session", session!.Token);

        using var open = await client.PostAsync("/edge/v1/work-sessions/current", null);

        open.EnsureSuccessStatusCode();
        Assert.Equal(0, handler.ActiveLeaseChecks);
    }

    [Fact]
    public async Task Complete_enrollment_reaches_its_endpoint_without_an_existing_local_login()
    {
        using var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Add("X-Auraly-Edge-Session", Token);

        using var response = await client.PostAsync("/edge/v1/auth/complete-enrollment", null);

        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.NotEqual("LocalLoginRequired", problem.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Health_exposes_a_durable_initial_enrollment_session_for_ui_recovery()
    {
        var store = _factory!.Services.GetRequiredService<PosEdgeEnrollmentStore>();
        var original = store.Load();
        var now = DateTimeOffset.UtcNow;
        var userId = Guid.NewGuid();
        var access = new OfflineAuthenticationLeaseAcquireResponse(
            new SignedOfflineAuthenticationLease("test", "PS256", "payload", "signature"),
            new OfflineAuthenticationLeaseUser(
                userId, "admin", "Administrador", [CommercePermissionCodes.SalesCreate],
                [1], [2], 1, now));
        try
        {
            store.Save(CreateEnrollmentPackage(Guid.NewGuid()) with
            {
                InitialOfflineAccess = access
            });
            using var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Auraly-Edge-Session", Token);

            var health = await client.GetFromJsonAsync<JsonElement>("/edge/v1/health");

            Assert.True(health.GetProperty("initialEnrollmentSessionAvailable").GetBoolean());
            Assert.Equal(2, health.GetProperty("preparationCompletedSteps").GetInt32());
            Assert.Equal(3, health.GetProperty("preparationTotalSteps").GetInt32());
            Assert.False(health.TryGetProperty("printingReady", out _));
            Assert.False(health.TryGetProperty("printerValidationErrors", out _));
        }
        finally
        {
            if (original is null) store.Clear();
            else store.Save(original);
        }
    }

    public async Task InitializeAsync()
    {
        var customerId = Guid.NewGuid();
        var priceChannelId = Guid.NewGuid();
        var tierCustomerId = Guid.NewGuid();
        var tierChannelId = Guid.NewGuid();
        var excludedCustomerId = Guid.NewGuid();
        var excludedChannelId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var deviceId = Guid.NewGuid();
        var ids = new Dictionary<string, string?>
        {
            ["PosEdge:DatabasePath"] = _path,
            ["PosEdge:EnrollmentPackagePath"] = _path + ".enrollment",
            ["PosEdge:SessionToken"] = Token,
            ["PosEdge:AllowedOrigin"] = "http://127.0.0.1:47830",
            ["PosEdge:ServerUrl"] = "http://127.0.0.1:59999",
            ["PosEdge:DeviceId"] = deviceId.ToString("D"),
            ["PosEdge:DeviceSecret"] = "test-device-secret",
            ["PosEdge:BusinessId"] = Guid.NewGuid().ToString("D"),
            ["PosEdge:WarehouseId"] = Guid.NewGuid().ToString("D"),
            ["PosEdge:UserId"] = userId.ToString("D"),
            ["PosEdge:DeviceSeriesCode"] = "03",
            ["PosEdge:Documents:SalesInvoice:Prefix"] = "VTA",
            ["PosEdge:Documents:SalesInvoice:SeriesCode"] = "03",
            ["PosEdge:WarehouseAllowsNegativeStock"] = "true",
            ["PosEdge:TenantId"] = tenantId.ToString("D"),
            ["PosEdge:SupplierTaxId"] = "9001234567",
            ["PosEdge:DefaultCustomerIdentification"] = "222222222",
            ["PosEdge:PrinterName"] = "Test printer",
            ["PosEdge:PaperWidthMillimeters"] = "80",
            ["PosEdge:Documents:SalesInvoice:SeriesId"] = Guid.NewGuid().ToString("D"),
            ["PosEdge:Documents:SalesInvoice:Padding"] = "8",
            ["PosEdge:Documents:SalesInvoice:RangeStart"] = "1",
            ["PosEdge:Documents:SalesInvoice:RangeEnd"] = "99999999",
            ["PosEdge:Documents:SalesReceipt:SeriesId"] = Guid.NewGuid().ToString("D"),
            ["PosEdge:Documents:SalesReceipt:Prefix"] = "CVI",
            ["PosEdge:Documents:SalesReceipt:SeriesCode"] = "03",
            ["PosEdge:Documents:SalesReceipt:Padding"] = "8",
            ["PosEdge:Documents:SalesReceipt:RangeStart"] = "1",
            ["PosEdge:Documents:SalesReceipt:RangeEnd"] = "99999999",
            ["PosEdge:SecretKeyDirectory"] = _secretPath,
            ["PosEdge:Fiscal:ProtectedTechnicalKey"] =
                PosEdgeProtectedSecret.ProtectTechnicalKey(
                    _secretPath,
                    "TEST-TECHNICAL-KEY"),
            ["PosEdge:Fiscal:TechnicalKeyVersion"] = "v1",
            ["PosEdge:Fiscal:Environment"] = "Test",
            ["PosEdge:Fiscal:QrValidationUrl"] = "https://catalogo-vpfe.dian.gov.co/document/searchqr",
            ["PosEdge:Fiscal:SeriesId"] = Guid.NewGuid().ToString("D"),
            ["PosEdge:Fiscal:FiscalAuthorizationId"] = Guid.NewGuid().ToString("D"),
            ["PosEdge:Fiscal:Prefix"] = "FV",
            ["PosEdge:Fiscal:AuthorizationNumber"] = "18760000001",
            ["PosEdge:Fiscal:RangeStart"] = "1",
            ["PosEdge:Fiscal:RangeEnd"] = "100",
            ["PosEdge:Fiscal:ValidFrom"] = "2025-01-01",
            ["PosEdge:Fiscal:ValidUntil"] = "2027-07-28"
        };
        foreach (var setting in ids)
        {
            var key = setting.Key.Replace(":", "__", StringComparison.Ordinal);
            Environment.SetEnvironmentVariable(key, setting.Value);
            _environmentKeys.Add(key);
        }
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(webHost =>
            webHost.ConfigureServices(services =>
            {
                services.RemoveAll<IPosReceiptPrinter>();
                services.AddSingleton<IPosReceiptPrinter>(_printer);
                services.RemoveAll<IPosWorkSessionClosurePrinter>();
                services.AddSingleton<IPosWorkSessionClosurePrinter>(_closurePrinter);
                services.RemoveAll<HttpClient>();
                services.AddSingleton(new HttpClient(_serverHandler)
                    { BaseAddress = new Uri("http://127.0.0.1:59999") });
            }));
        _client = _factory.CreateClient();
        _client.DefaultRequestHeaders.Add("X-Auraly-Edge-Session", Token);

        using var scope = _factory.Services.CreateScope();
        var identities = scope.ServiceProvider.GetRequiredService<PosLocalIdentityStore>();
        var password = PosOfflinePasswordHasher.Hash("Cashier-Password-1", DateTimeOffset.UtcNow);
        await identities.ApplySnapshotAsync(new PosOfflineIdentitySnapshot(
            "test-identity-revision",
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddDays(1),
            [
                new PosOfflineUserProjection(
                    userId,
                    "cashier",
                    "Cajera de prueba",
                    ["sales.create", TaxationPermissionCodes.ManageWithholdingRules, "sales.change-price", "sales.lines.cost-margin.read", "sales.reprint", "sales.void", "orders.create",
                        "sales.returns.create", "pos.receivables.payments.create", "pos.payables.payments.create",
                        CommercePermissionCodes.SalesRemoveLine,
                        CommercePermissionCodes.SalesRestartDraft,
                        CommercePermissionCodes.SalesDeletePausedDraft,
                        Auraly.Contracts.WorkSessions.WorkSessionPermissionCodes.Close],
                    password)
            ]));
        var loginResponse = await _client.PostAsJsonAsync(
            "/edge/v1/auth/login",
            new PosLocalLoginRequest("cashier", "Cashier-Password-1"));
        if (!loginResponse.IsSuccessStatusCode)
            throw new InvalidOperationException(await loginResponse.Content.ReadAsStringAsync());
        var localSession = await loginResponse.Content.ReadFromJsonAsync<PosLocalUserSession>();
        _userSessionToken = Assert.IsType<string>(localSession!.Token);
        _client.DefaultRequestHeaders.Add("X-Auraly-User-Session", _userSessionToken);
        var openWorkSession = await _client.PostAsync(
            "/edge/v1/work-sessions/current", null);
        if (!openWorkSession.IsSuccessStatusCode)
            throw new InvalidOperationException(await openWorkSession.Content.ReadAsStringAsync());

        var store = scope.ServiceProvider.GetRequiredService<PosCatalogStore>();
        var product = new PosCatalogItem(
            Guid.NewGuid(), "P-1", "REF-1", "Product", "EA", "VAT19", 19m,
            100m, "COP", true, null, ["770123"], []);
        var sessionId = Guid.NewGuid();
        var items = new[] { product };
        var hash = CatalogBootstrapIntegrity.Compute(items);
        await store.BeginBootstrapAsync(
            new CatalogSyncSessionResponse(sessionId, 0, 1, DateTimeOffset.UtcNow.AddHours(1)));
        await store.ApplyBootstrapPageAsync(
            new CatalogBootstrapPage(sessionId, 0, null, false, hash, items));
        await store.PromoteBootstrapAsync();
        await store.ApplyPricingSnapshotAsync(new PosPricingSnapshot(
            [
                new(tierChannelId,"TIER","Escalonado","TieredProductPrice",null),
                new(priceChannelId,"PRICE","Precio","TieredProductPrice",null),
                new(excludedChannelId,"EXCLUDED","Excluido","TieredProductPrice",null)
            ],
            [
                new PosPriceChannelTier(
                    tierChannelId,
                    product.ProductId,
                    1m,
                    90m,
                    "COP"),
                new PosPriceChannelTier(
                    tierChannelId,
                    product.ProductId,
                    3m,
                    70m,
                    "COP"),
                new PosPriceChannelTier(
                    priceChannelId,
                    product.ProductId,
                    1m,
                    80m,
                    "COP"),
                new PosPriceChannelTier(
                    excludedChannelId,
                    product.ProductId,
                    1m,
                    60m,
                    "COP")
            ],
            [new(excludedChannelId,"Product",product.ProductId,null,null)],
            [
                new PosCustomerPricing(
                    customerId,
                    "3001234567",
                    "Cliente POS",
                    priceChannelId,
                    true,
                    AppliesWithholding: true,
                    TaxResponsibilities: ["O-23"],
                    IsCreditEnabled: true,
                    CreditLimit: 500_000m,
                    AvailableCredit: 500_000m,
                    DefaultDueDays: 30,
                    Sites: [new(Guid.NewGuid(), "PRINCIPAL", "Principal", "Calle 1", null, true)]),
                new PosCustomerPricing(
                    tierCustomerId,
                    "4001234567",
                    "Cliente canal escalonado POS",
                    tierChannelId,
                    true,
                    Sites: [new(Guid.NewGuid(), "PRINCIPAL", "Principal", "Calle 2", null, true)]),
                new PosCustomerPricing(
                    excludedCustomerId,
                    "5001234567",
                    "Cliente canal excluido",
                    excludedChannelId,
                    true,
                    Sites: [new(Guid.NewGuid(), "PRINCIPAL", "Principal", "Calle 3", null, true)])
            ],
            [
                new PosWithholdingRule(
                    Guid.NewGuid(), 1, "RF-OFFLINE", "Retefuente venta offline",
                    "IncomeTax", null, 2.5m, 0m, Guid.NewGuid())
            ]));
    }

    private HttpClient AuthenticatedClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Auraly-Edge-Session", Token);
        client.DefaultRequestHeaders.Add("X-Auraly-User-Session", _userSessionToken);
        return client;
    }

    private async Task<string> DraftStatusAsync(Guid draftId)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={_path}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Status FROM PosDrafts WHERE DraftId=$id;";
        command.Parameters.AddWithValue("$id", draftId.ToString("D"));
        return (string)(await command.ExecuteScalarAsync()
            ?? throw new InvalidOperationException("The local draft does not exist."));
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_factory is not null) await _factory.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var path in new[] { _path, $"{_path}-wal", $"{_path}-shm", $"{_path}.enrollment", $"{_path}.enrollment.new" })
            if (File.Exists(path)) File.Delete(path);
        if (Directory.Exists(_secretPath))
            Directory.Delete(_secretPath, recursive: true);
        foreach (var key in _environmentKeys)
            Environment.SetEnvironmentVariable(key, null);
    }

    private sealed record CustomerSearchPageContract(
        IReadOnlyList<PosCustomerView> Items,
        bool HasMore,
        int? NextOffset);

    private sealed record SaleSearchPageContract(
        IReadOnlyList<PosIssuedSaleSummary> Items,
        bool HasMore,
        int? NextOffset);

    private sealed class RecordingPrinter : IPosReceiptPrinter
    {
        public List<PosReceipt> Receipts { get; } = [];
        public int FailuresRemaining { get; set; }

        public Task PrintAsync(
            PosReceipt receipt,
            CancellationToken cancellationToken = default)
        {
            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new IOException("La impresora de prueba no respondió.");
            }
            Receipts.Add(receipt);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingClosurePrinter : IPosWorkSessionClosurePrinter
    {
        public List<WorkSessionClosureView> Closures { get; } = [];
        public int FailuresRemaining { get; set; }
        public int RenderCount { get; private set; }
        public string? AttemptedHtml { get; private set; }
        public Func<WorkSessionClosureView, string>? Render { get; set; }

        public string RenderHtml(WorkSessionClosureView closure)
        {
            RenderCount++;
            return Render?.Invoke(closure) ?? $"<p>Cierre {closure.WorkSessionClosureId:D}</p>";
        }

        public Task PrintAsync(
            WorkSessionClosureView closure,
            CancellationToken cancellationToken,
            string? renderedHtml = null)
        {
            AttemptedHtml = renderedHtml;
            if (FailuresRemaining > 0)
            {
                FailuresRemaining--;
                throw new IOException("La impresora de prueba no respondió.");
            }
            Closures.Add(closure);
            return Task.CompletedTask;
        }
    }

    private sealed class UnavailableServerHandler : HttpMessageHandler
    {
        public int Count { get; private set; }
        public Func<HttpRequestMessage, Task>? BeforeSend { get; set; }
        public Func<HttpRequestMessage, HttpResponseMessage?>? Reply { get; set; }
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Count++;
            if (BeforeSend is not null) await BeforeSend(request);
            if (Reply?.Invoke(request) is { } response) return response;
            throw new HttpRequestException("Auraly Server is offline.");
        }
    }

    private sealed class EnrollmentConflictHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
            {
                Content = new StringContent(
                    """
                    {"title":"PosEnrollmentConflict","detail":"La organización alcanzó el máximo de cajas enroladas."}
                    """,
                    Encoding.UTF8,
                    "application/problem+json")
            });
    }

    private sealed class RejectingHistoricalLeaseHandler : HttpMessageHandler
    {
        public int ActiveLeaseChecks { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath.EndsWith("/active", StringComparison.Ordinal) == true)
            {
                ActiveLeaseChecks++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { active = false })
                });
            }
            return Task.FromException<HttpResponseMessage>(
                new HttpRequestException("Auraly Server is offline."));
        }
    }

    private sealed class RetiredEnrollmentHandler(
        Guid retiredDeviceId,
        PosEnrollmentPackage package) : HttpMessageHandler
    {
        public List<Guid?> ExistingDeviceIds { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var payload = await request.Content!.ReadFromJsonAsync<RedeemPosEnrollmentRequest>(
                cancellationToken: cancellationToken);
            Assert.NotNull(payload);
            ExistingDeviceIds.Add(payload.ExistingDeviceId);
            if (ExistingDeviceIds.Count == 1)
            {
                Assert.Equal(retiredDeviceId, payload.ExistingDeviceId);
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(
                        """
                        {"title":"Bad Request","detail":"El equipo indicado no está enrolado o su serie operativa ya no está activa."}
                        """,
                        Encoding.UTF8,
                        "application/problem+json")
                };
            }

            Assert.Null(payload.ExistingDeviceId);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(package)
            };
        }
    }

    private sealed class MultipleRetiredEnrollmentsHandler(
        IReadOnlyCollection<Guid> retiredDeviceIds,
        PosEnrollmentPackage package) : HttpMessageHandler
    {
        public List<Guid?> ExistingDeviceIds { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var payload = await request.Content!.ReadFromJsonAsync<RedeemPosEnrollmentRequest>(
                cancellationToken: cancellationToken);
            Assert.NotNull(payload);
            ExistingDeviceIds.Add(payload.ExistingDeviceId);
            if (payload.ExistingDeviceId.HasValue &&
                retiredDeviceIds.Contains(payload.ExistingDeviceId.Value))
                return new HttpResponseMessage(HttpStatusCode.Gone)
                {
                    Content = JsonContent.Create(new
                    {
                        title = "PosEnrollmentRetired",
                        detail = "El enrolamiento anterior fue retirado."
                    })
                };

            Assert.Null(payload.ExistingDeviceId);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(package)
            };
        }
    }

    private static async Task SeedRecoverableNumberingAsync(string path, params Guid[] deviceIds)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}");
        await connection.OpenAsync();
        await using var schema = connection.CreateCommand();
        schema.CommandText = """
            CREATE TABLE DocumentSeriesCursors(
                SeriesId TEXT PRIMARY KEY,DeviceId TEXT NOT NULL,DocumentType TEXT NOT NULL,
                NextConsecutive INTEGER NOT NULL,RangeEnd INTEGER NOT NULL,IsActive INTEGER NOT NULL);
            CREATE TABLE FiscalSeriesCursors(
                DeviceId TEXT NOT NULL,NextConsecutive INTEGER NOT NULL,
                RangeStart INTEGER NOT NULL,RangeEnd INTEGER NOT NULL,IsActive INTEGER NOT NULL);
            """;
        await schema.ExecuteNonQueryAsync();
        foreach (var deviceId in deviceIds)
            foreach (var documentType in new[] { "SalesInvoice", "SalesReceipt" })
            {
                await using var insert = connection.CreateCommand();
                insert.CommandText = """
                    INSERT INTO DocumentSeriesCursors
                      (SeriesId,DeviceId,DocumentType,NextConsecutive,RangeEnd,IsActive)
                    VALUES($series,$device,$type,1,99999999,1);
                    """;
                insert.Parameters.AddWithValue("$series", Guid.NewGuid().ToString("D"));
                insert.Parameters.AddWithValue("$device", deviceId.ToString("D"));
                insert.Parameters.AddWithValue("$type", documentType);
                await insert.ExecuteNonQueryAsync();
            }
    }

    private static PosEnrollmentPackage CreateEnrollmentPackage(Guid deviceId)
    {
        var seriesCode = "07";
        return new PosEnrollmentPackage(
            deviceId,
            "device-secret",
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "Negocio principal",
            "01",
            "Bodega principal",
            false,
            Guid.NewGuid(),
            "Administrador",
            new PosEnrollmentDocumentSeries(
                Guid.NewGuid(), "SalesInvoice", "VTA", seriesCode, 8, 1, 99_999_999),
            null,
            new PosEnrollmentDocumentSeries(
                Guid.NewGuid(), "SalesReceipt", "CVI", seriesCode, 8, 1, 99_999_999),
            null,
            DateTimeOffset.UtcNow, ReusesDevice: false, InitialWorkSessions: []);
    }
}
