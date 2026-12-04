using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;
using Auraly.Contracts.WorkSessions;
using Auraly.Pos.Edge.Host;
using Auraly.Pos.Edge.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Auraly.Pos.Edge.Host.Tests;

public sealed class PosWindowsServiceTests
{
    [Fact]
    public async Task Pipe_routes_each_action_to_its_desktop_and_revokes_disconnected_tokens()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var sessions = new PosDesktopSessions();
        await using var first = await OpenPipeAsync(sessions, ct);
        await using var second = await OpenPipeAsync(sessions, ct);
        Assert.NotEqual(first.Token, second.Token);
        Assert.False(sessions.IsActive(new string('0', 64)));

        var calls = new PosDesktopRequest(PosDesktopAction.RenderedPrint,
            "Factura", "Importe 1,250.35", "Térmica", 80);
        var request = sessions.RequestAsync(second.Token, calls, ct);
        Assert.Equal(calls, await PosDesktopChannel.ReadAsync<PosDesktopRequest>(second.Client, ct));
        await PosDesktopChannel.WriteAsync(second.Client, new PosDesktopReply(true), ct);
        Assert.True((await request).Succeeded);

        var pending = sessions.RequestAsync(second.Token, new(PosDesktopAction.Preview, Html: "Pedido"), ct);
        Assert.Equal(PosDesktopAction.Preview,
            (await PosDesktopChannel.ReadAsync<PosDesktopRequest>(second.Client, ct)).Action);
        await second.Client.DisposeAsync();
        await Assert.ThrowsAsync<EndOfStreamException>(() => second.Lifetime);
        await Assert.ThrowsAsync<IOException>(() => pending);
        Assert.False(sessions.IsActive(second.Token));
        Assert.True(sessions.IsActive(first.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sessions.RequestAsync(second.Token, calls, ct));

        await using var reopened = await OpenPipeAsync(sessions, ct, second.Token);
        Assert.Equal(second.Token, reopened.Token);
        Assert.True(sessions.IsActive(reopened.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Received_desktop_token_is_active_while_commands_wait_for_the_handshake_to_finish(bool reconnect)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var sessions = new PosDesktopSessions();
        string? previousToken = null;
        if (reconnect)
        {
            await using var previous = await OpenPipeAsync(sessions, ct);
            previousToken = previous.Token;
        }
        PausedHandshakeStream? paused = null;
        await using var desktop = await OpenPipeAsync(sessions, ct, previousToken,
            wrapServer: stream => paused = new PausedHandshakeStream(stream));
        var handshake = Assert.IsType<PausedHandshakeStream>(paused);
        try
        {
            await handshake.Flushing.WaitAsync(ct);
            Assert.True(sessions.IsActive(desktop.Token));
            var command = new PosDesktopRequest(PosDesktopAction.OnlineUserSession);
            var pending = sessions.RequestAsync(desktop.Token, command, ct);
            Assert.False(pending.IsCompleted);
            Assert.False(handshake.WroteDuringHandshake);

            handshake.Resume();
            Assert.Equal(command, await PosDesktopChannel.ReadAsync<PosDesktopRequest>(desktop.Client, ct));
            await PosDesktopChannel.WriteAsync(desktop.Client, new PosDesktopReply(true), ct);
            Assert.True((await pending).Succeeded);
        }
        finally { handshake.Resume(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tray_observes_the_same_event_stream_without_access_to_cashier_operations(bool enrolled)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var ct = deadline.Token;
        var sessions = new PosDesktopSessions();
        await using var monitor = await OpenPipeAsync(sessions, ct, monitorOnly: true);
        Assert.Equal(PosDesktopAccess.Monitor, sessions.Access(monitor.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() => sessions.RequestAsync(
            monitor.Token, new(PosDesktopAction.OnlineUserSession), ct));

        var directory = Directory.CreateTempSubdirectory("auraly-edge-monitor-");
        var database = Path.Combine(directory.FullName, "pos.db");
        try
        {
            var arguments = new List<string>
            {
                "--PosEdge:Url=http://127.0.0.1:0",
                "--PosEdge:AllowedOrigin=http://127.0.0.1:47830",
                "--PosEdge:ServerUrl=http://127.0.0.1:1",
                $"--PosEdge:DatabasePath={database}",
                $"--PosEdge:SecretKeyDirectory={Path.Combine(directory.FullName, "keys")}",
                $"--PosEdge:EnrollmentPackagePath={Path.Combine(directory.FullName, "enrollment.protected")}",
                $"--PosEdge:DeviceId={(enrolled ? Guid.NewGuid().ToString() : "")}",
            };
            if (enrolled)
            {
                arguments.AddRange([
                    "--PosEdge:DeviceSecret=test-device-secret",
                    $"--PosEdge:TenantId={Guid.NewGuid()}",
                    $"--PosEdge:BusinessId={Guid.NewGuid()}",
                    $"--PosEdge:WarehouseId={Guid.NewGuid()}",
                    "--PosEdge:PaperWidthMillimeters=80",
                    "--PosEdge:Fiscal:SeriesId=",
                ]);
                foreach (var document in new[] { "SalesInvoice", "SalesReceipt" })
                {
                    var configuration = $"--PosEdge:Documents:{document}:";
                    arguments.AddRange([
                        $"{configuration}SeriesId={Guid.NewGuid()}", $"{configuration}SeriesCode=TEST",
                        $"{configuration}Padding=8", $"{configuration}RangeStart=1", $"{configuration}RangeEnd=100",
                    ]);
                }
            }
            await using var app = PosEdgeHostApplication.Build([.. arguments], sessions);
            await app.StartAsync(ct);
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
            using var client = new HttpClient { BaseAddress = new Uri(Assert.Single(address.Addresses)) };
            client.DefaultRequestHeaders.Add("X-Auraly-Edge-Session", monitor.Token);

            using var health = await client.GetAsync("/edge/v1/health", ct);
            using var synchronize = await client.PostAsync("/edge/v1/synchronization/refresh", null, ct);
            using var cash = await client.PostAsync("/edge/v1/cash-drawer/open", null, ct);
            Assert.Equal(HttpStatusCode.Forbidden, health.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, synchronize.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, cash.StatusCode);

            using var response = await client.GetAsync(PosDesktopChannel.StateEventsPath,
                HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
            Assert.Equal(enrolled, (await ReadTrayStatusAsync(reader, ct)).Enrolled);

            using var retry = await client.PostAsync(PosDesktopChannel.RetryConnectionPath, null, ct);
            Assert.Equal(enrolled ? HttpStatusCode.Accepted : HttpStatusCode.NotFound, retry.StatusCode);
            if (enrolled)
            {
                var push = app.Services.GetRequiredService<PosPushConnectionState>();
                var uiState = app.Services.GetRequiredService<PosUiStateSignal>();
                push.MarkConnected();
                uiState.Publish();
                while (!(await ReadTrayStatusAsync(reader, ct)).PushConnected) { }
                push.MarkDisconnected();
                uiState.Publish();
                Assert.False((await ReadTrayStatusAsync(reader, ct)).PushConnected);
            }

            app.Services.GetRequiredService<PosEdgeHostRestart>().Request();
            await app.StopAsync(ct);
        }
        finally
        {
            using var pool = new SqliteConnection($"Data Source={database}");
            SqliteConnection.ClearPool(pool);
            directory.Delete(recursive: true);
        }
    }

    private static async Task<PosDesktopServiceStatus> ReadTrayStatusAsync(StreamReader reader, CancellationToken ct)
    {
        Assert.Equal("event: state", await reader.ReadLineAsync(ct));
        var payload = await reader.ReadLineAsync(ct);
        Assert.StartsWith("data: ", payload);
        Assert.Equal("", await reader.ReadLineAsync(ct));
        return Assert.IsType<PosDesktopServiceStatus>(JsonSerializer.Deserialize<PosDesktopServiceStatus>(payload![6..]));
    }

    [Fact]
    public async Task Invalid_frame_is_rejected_without_reading_an_unbounded_payload()
    {
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, int.MaxValue);
        using var wire = new MemoryStream(header);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            PosDesktopChannel.ReadAsync<PosDesktopAttach>(wire, CancellationToken.None));
    }

    [Theory]
    [InlineData(true, true, true, 2, true)]
    [InlineData(true, true, false, 2, true)]
    [InlineData(true, false, true, 2, false)]
    [InlineData(false, true, true, 1, false)]
    public async Task Online_drawer_reuses_server_permission_and_active_shift(
        bool permission, bool sameShift, bool tenantSelected, int expectedReads, bool allowed)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var sessions = new PosDesktopSessions();
        await using var desktop = await OpenPipeAsync(sessions, ct);
        var tenantId = Guid.NewGuid();
        var scope = new OnlineCashDrawerScope(tenantSelected ? tenantId : null, Guid.NewGuid(), Guid.NewGuid());
        var clientId = Guid.NewGuid();
        var reads = new List<string>();
        using var api = new HttpClient(new TestApi(request =>
        {
            Assert.Equal(new AuthenticationHeaderValue("Bearer", "session-token"), request.Headers.Authorization);
            Assert.Equal(clientId.ToString("D"), Assert.Single(request.Headers.GetValues("X-Auraly-Client-Id")));
            var path = request.RequestUri!.AbsolutePath;
            if (tenantSelected || path == "/api/commerce/v1/work-sessions/current")
                Assert.Equal(tenantId.ToString("D"), Assert.Single(request.Headers.GetValues("X-Tenant-Id")));
            else
                Assert.False(request.Headers.Contains("X-Tenant-Id"));
            Assert.Equal(scope.BusinessId.ToString("D"), Assert.Single(request.Headers.GetValues("X-Business-Id")));
            reads.Add(path);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = path switch
                {
                    "/api/v1/execution-context/access" => JsonContent.Create(new
                    {
                        TenantId = tenantId,
                        scope.BusinessId,
                        Permissions = permission ? new[] { WorkSessionPermissionCodes.OpenCashDrawer } : []
                    }),
                    "/api/commerce/v1/work-sessions/current" =>
                        JsonContent.Create(new { WorkSessionId = sameShift ? scope.WorkSessionId : Guid.NewGuid() }),
                    _ => throw new InvalidOperationException(path)
                }
            };
        })) { BaseAddress = new Uri("https://auraly.test") };
        var authorization = new PosOnlineDrawerAuthorization(sessions, api);
        var context = new DefaultHttpContext();
        context.Request.ContentType = "application/json";
        context.Request.Headers["X-Auraly-Edge-Session"] = desktop.Token;
        context.Request.Body = new MemoryStream(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(scope));
        var result = authorization.AllowsAsync(context, ct);
        Assert.Equal(PosDesktopAction.OnlineUserSession,
            (await PosDesktopChannel.ReadAsync<PosDesktopRequest>(desktop.Client, ct)).Action);
        await PosDesktopChannel.WriteAsync(desktop.Client, new PosDesktopReply(true, "session-token", clientId.ToString()), ct);
        Assert.Equal(allowed, await result);
        Assert.Equal(expectedReads, reads.Count);
    }

    [Fact]
    public async Task Stopping_edge_completes_an_open_UI_event_stream()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = deadline.Token;
        var directory = Directory.CreateTempSubdirectory("auraly-edge-lifecycle-");
        try
        {
            await using var app = PosEdgeHostApplication.Build(
            [
                "--PosEdge:Url=http://127.0.0.1:0",
                "--PosEdge:AllowedOrigin=http://127.0.0.1:47830",
                "--PosEdge:ServerUrl=https://auraly.test",
                "--PosEdge:DeviceId=",
                $"--PosEdge:DatabasePath={Path.Combine(directory.FullName, "pos.db")}",
                $"--PosEdge:EnrollmentPackagePath={Path.Combine(directory.FullName, "enrollment.protected")}",
                $"--PosEdge:SessionToken={new string('a', 64)}"
            ]);
            await app.StartAsync(ct);
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
            using var client = new HttpClient { BaseAddress = new Uri(Assert.Single(address.Addresses)) };
            client.DefaultRequestHeaders.Add("X-Auraly-Edge-Session", new string('a', 64));
            using var response = await client.GetAsync("/edge/v1/events", HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
            Assert.Equal("event: state", await reader.ReadLineAsync(ct));
            Assert.Equal("data: ready", await reader.ReadLineAsync(ct));
            Assert.Equal("", await reader.ReadLineAsync(ct));
            app.Services.GetRequiredService<PosUiStateSignal>().Publish();
            Assert.Equal("event: state", await reader.ReadLineAsync(ct));
            Assert.Equal("data: changed", await reader.ReadLineAsync(ct));
            Assert.Equal("", await reader.ReadLineAsync(ct));

            var restart = app.Services.GetRequiredService<PosEdgeHostRestart>();
            restart.Request();
            Assert.True(restart.WasRequested);
            using var stopDeadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stopDeadline.CancelAfter(TimeSpan.FromSeconds(10));
            Assert.Null(await reader.ReadLineAsync(stopDeadline.Token));
            await app.StopAsync(stopDeadline.Token);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Machine_storage_preserves_its_original_environment_and_rejects_unidentified_data()
    {
        var directory = Directory.CreateTempSubdirectory("auraly-edge-environment-");
        try
        {
            var settings = new PosWindowsServiceConfiguration("https://dev.auraly.test", "test", 47830, 47831);
            settings.BindLocalStorage(directory.FullName);
            settings.BindLocalStorage(directory.FullName);
            var other = settings with { ApiUrl = "https://prod.auraly.test" };
            Assert.Throws<InvalidOperationException>(() => other.BindLocalStorage(directory.FullName));
            var marker = Path.Combine(directory.FullName, "environment.txt");
            Assert.Equal(settings.ApiUrl, File.ReadAllText(marker));

            File.Delete(marker);
            File.WriteAllText(Path.Combine(directory.FullName, "enrollment.protected"), "existing");
            Assert.Throws<InvalidOperationException>(() => settings.BindLocalStorage(directory.FullName));
            Assert.False(File.Exists(marker));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void Legacy_printers_keep_their_routes_and_cannot_replace_machine_configuration()
    {
        var directory = Directory.CreateTempSubdirectory("auraly-edge-printers-");
        try
        {
            var store = new PosPrinterConfigurationStore(
                Path.Combine(directory.FullName, "printer-settings.json"), directory.FullName);
            var legacy = PosPrinterConfiguration.Default with
            {
                ReceiptPrinterName = "Caja anterior",
                PosPrinterName = "Caja anterior",
                OrderPrinterName = "Pedidos anteriores",
                RestaurantCommandProfiles = [new("cocina", "Cocina anterior", 80)]
            };
            store.ImportLegacy(legacy);
            store.ImportLegacy(legacy with { PosPrinterName = "Otro equipo" });
            var saved = store.Load();
            Assert.Equal("Caja anterior", saved.PosPrinterName);
            Assert.Equal("Pedidos anteriores", saved.OrderPrinterName);
            Assert.Equal("Cocina anterior", Assert.Single(store.CommandProfiles()).PrinterName);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task<TestDesktop> OpenPipeAsync(
        PosDesktopSessions sessions, CancellationToken ct, string? oldToken = null,
        Func<Stream, Stream>? wrapServer = null, bool monitorOnly = false)
    {
        var name = $"auraly-pos-test-{Guid.NewGuid():N}";
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        var connected = server.WaitForConnectionAsync(ct);
        await client.ConnectAsync(ct);
        await connected;
        var lifetime = sessions.AttachAsync(wrapServer?.Invoke(server) ?? server,
            new PosDesktopAttach("test", oldToken, monitorOnly), ct);
        var attached = await PosDesktopChannel.ReadAsync<PosDesktopAttached>(client, ct);
        Assert.NotNull(attached.Token);
        return new TestDesktop(client, server, attached.Token, lifetime);
    }

    private sealed record TestDesktop(
        NamedPipeClientStream Client, NamedPipeServerStream Server, string Token, Task Lifetime)
        : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            try { await Lifetime; }
            catch (EndOfStreamException) { }
            finally { await Server.DisposeAsync(); }
        }
    }

    private sealed class PausedHandshakeStream(Stream pipe) : Stream
    {
        private readonly TaskCompletionSource flushing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int writesDuringHandshake;
        public Task Flushing => flushing.Task;
        public bool WroteDuringHandshake => Volatile.Read(ref writesDuringHandshake) != 0;
        public void Resume() => resume.TrySetResult();

        public override Task FlushAsync(CancellationToken cancellationToken) => flushing.TrySetResult()
            ? resume.Task.WaitAsync(cancellationToken)
            : pipe.FlushAsync(cancellationToken);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Flushing.IsCompleted && !resume.Task.IsCompleted)
                Interlocked.Increment(ref writesDuringHandshake);
            return pipe.WriteAsync(buffer, cancellationToken);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            pipe.ReadAsync(buffer, cancellationToken);
        public override bool CanRead => pipe.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => pipe.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) pipe.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class TestApi(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
