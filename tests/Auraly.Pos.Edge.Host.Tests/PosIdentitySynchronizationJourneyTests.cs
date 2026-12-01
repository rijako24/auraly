using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Auraly.BuildingBlocks.Infrastructure.Identifiers;
using Auraly.Contracts.Authentication;
using Auraly.Contracts.Authorization;
using Auraly.Pos.Edge.Host;
using Auraly.Pos.Edge.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using Xunit;

namespace Auraly.Pos.Edge.Host.Tests;

public sealed class PosIdentitySynchronizationJourneyTests
{
    [Fact]
    public async Task Legacy_lease_downgrade_is_repaired_once_from_the_authoritative_snapshot()
    {
        var databasePath = Path.Combine(
            Path.GetTempPath(), $"auraly-identity-projection-upgrade-{Guid.NewGuid():N}.db");
        var keyDirectory = Path.Combine(
            Path.GetTempPath(), $"auraly-identity-projection-upgrade-keys-{Guid.NewGuid():N}");
        try
        {
            var now = DateTimeOffset.UtcNow;
            var userId = Guid.NewGuid();
            var verifier = PosOfflinePasswordHasher.Hash("Admin-Password-1", now);
            var authoritative = new PosOfflineIdentitySnapshot(
                "authoritative-v2", now, now.AddDays(1),
                [new PosOfflineUserProjection(
                    userId, "admin", "Administrador Auraly",
                    [CommercePermissionCodes.SalesCreate, CommercePermissionCodes.SalesChangePrice],
                    verifier)],
                Cursor: 42);
            var handler = new MutableIdentityServerHandler(authoritative);
            using var http = new HttpClient(handler) { BaseAddress = new Uri("https://auraly.test") };
            var identities = new PosLocalIdentityStore(
                $"Data Source={databasePath}", keyDirectory,
                new Uuid7AuralyIdGenerator(TimeProvider.System), TimeProvider.System);
            await identities.InitializeAsync();
            await identities.ApplySnapshotAsync(authoritative);

            await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
            {
                await connection.OpenAsync();
                await using var corrupt = connection.CreateCommand();
                corrupt.CommandText = """
                    UPDATE PosIdentityState SET PermissionProjectionVersion=1;
                    DELETE FROM PosOfflineUserPermissions WHERE UserId=$id;
                    INSERT INTO PosOfflineUserPermissions(UserId,PermissionCode)
                    VALUES($id,$salesCreate);
                    """;
                corrupt.Parameters.AddWithValue("$id", userId.ToString("D"));
                corrupt.Parameters.AddWithValue("$salesCreate", CommercePermissionCodes.SalesCreate);
                await corrupt.ExecuteNonQueryAsync();
            }

            var synchronizer = new PosIdentitySynchronizer(
                http,
                new PosDeviceCredentials(Guid.NewGuid(), "device-secret"),
                new PosOperationalScope(Guid.NewGuid(), Guid.NewGuid()),
                identities,
                new PosSynchronizationEventLog(TimeProvider.System));
            await synchronizer.SynchronizeAsync();

            var repaired = Assert.Single(await identities.ReadIdentitySummariesAsync());
            Assert.Contains(CommercePermissionCodes.SalesChangePrice, repaired.Permissions);
            Assert.False(await identities.RequiresFullSecuritySnapshotAsync());
            Assert.Equal(1, handler.RequestCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var path in new[] { databasePath, databasePath + "-wal", databasePath + "-shm" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(keyDirectory)) Directory.Delete(keyDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task Enrolled_login_does_not_refresh_a_stale_password_from_the_server()
    {
        var databasePath = Path.Combine(
            Path.GetTempPath(), $"auraly-identity-lease-refresh-{Guid.NewGuid():N}.db");
        var keyDirectory = Path.Combine(
            Path.GetTempPath(), $"auraly-identity-lease-refresh-keys-{Guid.NewGuid():N}");
        using var signingKey = RSA.Create(2048);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var tenantId = Guid.NewGuid();
            var deviceId = Guid.NewGuid();
            var userId = Guid.NewGuid();
            const string currentPassword = "Current-Admin-Password-1";
            const string keyId = "identity-refresh-test-key";
            var currentVerifier = PosOfflinePasswordHasher.Hash(currentPassword, now);
            var payload = new OfflineAuthenticationLeasePayload(
                1, Guid.NewGuid(), tenantId, userId, deviceId,
                now, now, now.AddHours(12), Guid.NewGuid());
            var payloadBytes = OfflineAuthenticationLeaseTokenCodec.Serialize(payload);
            var signature = signingKey.SignData(
                payloadBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
            var leaseResponse = new OfflineAuthenticationLeaseAcquireResponse(
                new SignedOfflineAuthenticationLease(
                    keyId,
                    OfflineAuthenticationLeaseAlgorithms.RsaPssSha256,
                    OfflineAuthenticationLeaseTokenCodec.Encode(payloadBytes),
                    OfflineAuthenticationLeaseTokenCodec.Encode(signature)),
                new OfflineAuthenticationLeaseUser(
                    userId, "admin", "Administrador Auraly",
                    [CommercePermissionCodes.SalesCreate],
                    currentVerifier.Salt, currentVerifier.Hash,
                    currentVerifier.Iterations, currentVerifier.ChangedAt));
            var leaseHandler = new LeaseThenUnavailableHandler(leaseResponse);
            using var leaseHttp = new HttpClient(leaseHandler)
            {
                BaseAddress = new Uri("https://auraly.test")
            };
            var identities = new PosLocalIdentityStore(
                $"Data Source={databasePath}", keyDirectory,
                new Uuid7AuralyIdGenerator(TimeProvider.System), TimeProvider.System);
            await identities.InitializeAsync();
            await identities.ApplySnapshotAsync(Snapshot(
                "stale-password", now.AddDays(-1), userId, "admin",
                "Administrador Auraly", [CommercePermissionCodes.SalesCreate],
                PosOfflinePasswordHasher.Hash("Previous-Password-1", now.AddDays(-1))));
            var unavailableIdentityHttp = new HttpClient(new UnavailableWorkSessionHandler())
            {
                BaseAddress = new Uri("https://auraly.test")
            };
            var credentials = new PosDeviceCredentials(deviceId, "device-secret");
            var leaseStore = new PosOfflineLeaseStore(
                $"Data Source={databasePath}", tenantId, deviceId,
                new PosOfflineLeaseVerifier(Options.Create(
                    new PosOfflineLeaseTrustOptions
                    {
                        TrustedPublicKeys = new Dictionary<string, string>
                        {
                            [keyId] = signingKey.ExportSubjectPublicKeyInfoPem()
                        }
                    })),
                TimeProvider.System);
            await leaseStore.InitializeAsync();
            var authentication = new PosEdgeAuthenticationService(identities);

            var error = await Assert.ThrowsAsync<PosLocalLoginException>(() =>
                authentication.LoginAsync(
                    new PosLocalLoginRequest("admin", currentPassword)));

            Assert.Equal("InvalidCredentials", error.Code);
            Assert.Equal(0, leaseHandler.AcquireCount);
            Assert.Equal(0, leaseHandler.WorkSessionCount);
            var localSession = await authentication.LoginAsync(
                new PosLocalLoginRequest("admin", "Previous-Password-1"));
            Assert.Equal(userId, localSession.UserId);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var path in new[] { databasePath, databasePath + "-wal", databasePath + "-shm" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(keyDirectory)) Directory.Delete(keyDirectory, recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Missing_or_uninitialized_local_identity_is_not_synchronized_by_login(
        bool hasExistingSnapshot)
    {
        var databasePath = Path.Combine(
            Path.GetTempPath(), $"auraly-identity-login-refresh-{Guid.NewGuid():N}.db");
        var keyDirectory = Path.Combine(
            Path.GetTempPath(), $"auraly-identity-login-refresh-keys-{Guid.NewGuid():N}");
        try
        {
            var now = DateTimeOffset.UtcNow;
            const string password = "New-Cashier-Password-1";
            var userId = Guid.NewGuid();
            var verifier = PosOfflinePasswordHasher.Hash(password, now);
            var handler = new MutableIdentityServerHandler(Snapshot(
                "revision-new-user", now, userId, "new.cashier", "Cajera nueva",
                [CommercePermissionCodes.SalesCreate], verifier));
            using var http = new HttpClient(handler)
            {
                BaseAddress = new Uri("https://auraly.test")
            };
            var identities = new PosLocalIdentityStore(
                $"Data Source={databasePath}", keyDirectory,
                new Uuid7AuralyIdGenerator(TimeProvider.System), TimeProvider.System);
            await identities.InitializeAsync();
            if (hasExistingSnapshot)
                await identities.ApplySnapshotAsync(new PosOfflineIdentitySnapshot(
                    "revision-before-user",
                    now.AddDays(-30),
                    now.AddDays(-29),
                    []));
            var synchronizer = new PosIdentitySynchronizer(
                http,
                new PosDeviceCredentials(Guid.NewGuid(), "device-secret"),
                new PosOperationalScope(Guid.NewGuid(), Guid.NewGuid()),
                identities,
                new PosSynchronizationEventLog(TimeProvider.System));
            var authentication = CreateAuthentication(
                identities, synchronizer, $"Data Source={databasePath}");

            var error = await Assert.ThrowsAsync<PosLocalLoginException>(() =>
                authentication.LoginAsync(
                    new PosLocalLoginRequest("new.cashier", password)));

            Assert.Equal(hasExistingSnapshot ? "InvalidCredentials" : "IdentityUnavailable", error.Code);
            Assert.Equal(0, handler.RequestCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var path in new[] { databasePath, databasePath + "-wal", databasePath + "-shm" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(keyDirectory)) Directory.Delete(keyDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task Change_made_while_offline_is_downloaded_on_reconnect_and_used_by_local_login()
    {
        var databasePath = Path.Combine(
            Path.GetTempPath(), $"auraly-identity-reconnect-{Guid.NewGuid():N}.db");
        var keyDirectory = Path.Combine(
            Path.GetTempPath(), $"auraly-identity-reconnect-keys-{Guid.NewGuid():N}");
        try
        {
            var now = DateTimeOffset.UtcNow;
            var userId = Guid.NewGuid();
            const string password = "Cashier-Password-1";
            var verifier = PosOfflinePasswordHasher.Hash(password, now);
            var handler = new MutableIdentityServerHandler(Snapshot(
                "revision-1", now, userId, "cashier", "Cajera inicial",
                [CommercePermissionCodes.SalesCreate], verifier));
            using var http = new HttpClient(handler)
            {
                BaseAddress = new Uri("https://auraly.test")
            };
            var clock = TimeProvider.System;
            var identities = new PosLocalIdentityStore(
                $"Data Source={databasePath}", keyDirectory,
                new Uuid7AuralyIdGenerator(clock), clock);
            await identities.InitializeAsync();
            var events = new PosSynchronizationEventLog(clock);
            var synchronizer = new PosIdentitySynchronizer(
                http,
                new PosDeviceCredentials(Guid.NewGuid(), "device-secret"),
                new PosOperationalScope(Guid.NewGuid(), Guid.NewGuid()),
                identities,
                events);

            await synchronizer.SynchronizeAsync();
            handler.IsOnline = false;
            var initialLogin = await identities.LoginAsync(
                new PosLocalLoginRequest("cashier", password));
            Assert.Equal("Cajera inicial", initialLogin.DisplayName);

            handler.Snapshot = Snapshot(
                "revision-2", now.AddMinutes(1), userId, "cashier-updated",
                "Cajera sincronizada",
                [CommercePermissionCodes.SalesCreate, CommercePermissionCodes.SalesChangePrice],
                verifier);
            await Assert.ThrowsAsync<HttpRequestException>(
                () => synchronizer.SynchronizeAsync());
            Assert.Equal(
                "Cajera inicial",
                Assert.Single(await identities.ReadIdentitySummariesAsync()).DisplayName);

            handler.IsOnline = true;
            await synchronizer.SynchronizeAsync();
            handler.IsOnline = false;

            var synchronized = Assert.Single(
                await identities.ReadIdentitySummariesAsync());
            Assert.Equal("cashier-updated", synchronized.Username);
            Assert.Equal("Cajera sincronizada", synchronized.DisplayName);
            Assert.Contains(CommercePermissionCodes.SalesChangePrice, synchronized.Permissions);
            var reconnectedLogin = await identities.LoginAsync(
                new PosLocalLoginRequest("cashier-updated", password));
            Assert.Equal("Cajera sincronizada", reconnectedLogin.DisplayName);
            Assert.Contains(CommercePermissionCodes.SalesChangePrice, reconnectedLogin.Permissions);

            // A desktop restart creates a new store over the same durable SQLite
            // database and key directory. Login must keep using the synchronized
            // local projection while Auraly Server is unavailable.
            var restartedIdentities = new PosLocalIdentityStore(
                $"Data Source={databasePath}", keyDirectory,
                new Uuid7AuralyIdGenerator(clock), clock);
            await restartedIdentities.InitializeAsync();
            var restartedLogin = await restartedIdentities.LoginAsync(
                new PosLocalLoginRequest("cashier-updated", password));
            Assert.Equal("Cajera sincronizada", restartedLogin.DisplayName);
            Assert.Contains(
                CommercePermissionCodes.SalesChangePrice,
                restartedLogin.Permissions);
            Assert.Equal(2, handler.RequestCount);
            Assert.Contains(events.Read(), item =>
                item.Category == "Usuario" &&
                item.Title.Contains("Cajera sincronizada", StringComparison.Ordinal));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var path in new[] { databasePath, databasePath + "-wal", databasePath + "-shm" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(keyDirectory)) Directory.Delete(keyDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task Reconnecting_applies_permission_changes_and_ends_the_session_when_access_is_revoked()
    {
        var databasePath = Path.Combine(
            Path.GetTempPath(), $"auraly-pos-revocation-{Guid.NewGuid():N}.db");
        var keyDirectory = Path.Combine(
            Path.GetTempPath(), $"auraly-pos-revocation-keys-{Guid.NewGuid():N}");
        try
        {
            var now = DateTimeOffset.UtcNow;
            const string password = "Cashier-Password-1";
            var cashier = new PosOfflineUserProjection(
                Guid.NewGuid(), "cashier", "Cajera de prueba",
                [CommercePermissionCodes.SalesCreate, CommercePermissionCodes.SalesChangePrice],
                PosOfflinePasswordHasher.Hash(password, now));
            var handler = new MutableIdentityServerHandler(new PosOfflineIdentitySnapshot(
                "initial", now, now.AddDays(1), [cashier], Cursor: 41));
            using var http = new HttpClient(handler) { BaseAddress = new Uri("https://auraly.test") };
            var identities = new PosLocalIdentityStore(
                $"Data Source={databasePath}", keyDirectory,
                new Uuid7AuralyIdGenerator(TimeProvider.System), TimeProvider.System);
            await identities.InitializeAsync();
            var synchronizer = new PosIdentitySynchronizer(
                http, new PosDeviceCredentials(Guid.NewGuid(), "device-secret"),
                new PosOperationalScope(Guid.NewGuid(), Guid.NewGuid()), identities,
                new PosSynchronizationEventLog(TimeProvider.System));
            await synchronizer.SynchronizeAsync();
            var login = await identities.LoginAsync(new PosLocalLoginRequest(cashier.Username, password));
            var token = Assert.IsType<string>(login.Token);

            handler.Delta = new PosOfflineIdentityDeltaPage(41, 42, false,
                [new(42, "Upsert", cashier.UserId, cashier with { Permissions = [CommercePermissionCodes.SalesCreate] })]);
            handler.IsOnline = false;
            await Assert.ThrowsAsync<HttpRequestException>(() => synchronizer.SynchronizeAsync());
            var offline = Assert.IsType<PosLocalUserSession>(await identities.ResolveAsync(token));
            Assert.Contains(CommercePermissionCodes.SalesChangePrice, offline.Permissions);
            Assert.Equal(41L, await identities.SecurityCursorAsync());

            handler.IsOnline = true;
            await synchronizer.SynchronizeAsync();
            var updated = Assert.IsType<PosLocalUserSession>(await identities.ResolveAsync(token));
            Assert.Equal(login.SessionId, updated.SessionId);
            Assert.Equal([CommercePermissionCodes.SalesCreate], updated.Permissions);
            var approval = await Assert.ThrowsAsync<PosLocalApprovalException>(() => identities.AuthorizeSensitiveAsync(
                updated, CommercePermissionCodes.SalesChangePrice, Guid.NewGuid(), Guid.NewGuid(), null));
            Assert.Equal("ApprovalRequired", approval.Code);

            handler.Delta = new PosOfflineIdentityDeltaPage(42, 43, false,
                [new(43, "Tombstone", cashier.UserId, null)]);
            await synchronizer.SynchronizeAsync();
            handler.IsOnline = false;
            Assert.Null(await identities.ResolveAsync(token));
            Assert.Equal("AccessRevoked", await identities.SessionEndReasonAsync(token));
            Assert.Equal(43L, await identities.SecurityCursorAsync());
            var rejected = await Assert.ThrowsAsync<PosLocalLoginException>(() => identities.LoginAsync(
                new PosLocalLoginRequest(cashier.Username, password)));
            Assert.Equal("InvalidCredentials", rejected.Code);
            Assert.Equal(3, handler.RequestCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var path in new[] { databasePath, databasePath + "-wal", databasePath + "-shm" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(keyDirectory)) Directory.Delete(keyDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task User_without_local_pos_access_is_rejected_without_cloud_fallback()
    {
        var databasePath = Path.Combine(
            Path.GetTempPath(), $"auraly-cloud-login-required-{Guid.NewGuid():N}.db");
        var keyDirectory = Path.Combine(
            Path.GetTempPath(), $"auraly-cloud-login-required-keys-{Guid.NewGuid():N}");
        try
        {
            var now = DateTimeOffset.UtcNow;
            var handler = new MutableIdentityServerHandler(new PosOfflineIdentitySnapshot(
                "revision-without-admin", now, now.AddDays(1), []));
            using var http = new HttpClient(handler) { BaseAddress = new Uri("https://auraly.test") };
            var identities = new PosLocalIdentityStore(
                $"Data Source={databasePath}", keyDirectory,
                new Uuid7AuralyIdGenerator(TimeProvider.System), TimeProvider.System);
            await identities.InitializeAsync();
            await identities.ApplySnapshotAsync(new PosOfflineIdentitySnapshot(
                "revision-before-admin", now.AddMinutes(-1), now, []));
            var synchronizer = new PosIdentitySynchronizer(
                http,
                new PosDeviceCredentials(Guid.NewGuid(), "device-secret"),
                new PosOperationalScope(Guid.NewGuid(), Guid.NewGuid()),
                identities,
                new PosSynchronizationEventLog(TimeProvider.System));
            var authentication = CreateAuthentication(
                identities, synchronizer, $"Data Source={databasePath}");

            var error = await Assert.ThrowsAsync<PosLocalLoginException>(() =>
                authentication.LoginAsync(new PosLocalLoginRequest("admin", "password")));

            Assert.Equal("InvalidCredentials", error.Code);
            Assert.Equal(0, handler.RequestCount);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var path in new[] { databasePath, databasePath + "-wal", databasePath + "-shm" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(keyDirectory)) Directory.Delete(keyDirectory, recursive: true);
        }
    }

    private static PosOfflineIdentitySnapshot Snapshot(
        string revision,
        DateTimeOffset issuedAt,
        Guid userId,
        string username,
        string displayName,
        IReadOnlyList<string> permissions,
        PosOfflinePasswordVerifier verifier) =>
        new(revision, issuedAt, issuedAt.AddDays(1),
        [new PosOfflineUserProjection(
            userId, username, displayName, permissions, verifier)]);

    private static PosEdgeAuthenticationService CreateAuthentication(
        PosLocalIdentityStore identities,
        PosIdentitySynchronizer synchronizer,
        string connectionString)
    {
        _ = synchronizer;
        _ = connectionString;
        return new PosEdgeAuthenticationService(identities);
    }

    private sealed class UnavailableWorkSessionHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(
                new HttpRequestException("Auraly Server is unavailable."));
    }

    private sealed class LeaseThenUnavailableHandler(
        OfflineAuthenticationLeaseAcquireResponse response) : HttpMessageHandler
    {
        public int AcquireCount { get; private set; }
        public int WorkSessionCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post &&
                request.RequestUri!.AbsolutePath == "/api/pos/v1/authentication/offline-leases")
            {
                AcquireCount++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(response)
                });
            }
            WorkSessionCount++;
            return Task.FromException<HttpResponseMessage>(
                new HttpRequestException("Work session endpoint is unavailable."));
        }
    }

    private sealed class MutableIdentityServerHandler(
        PosOfflineIdentitySnapshot snapshot) : HttpMessageHandler
    {
        public bool IsOnline { get; set; } = true;
        public PosOfflineIdentitySnapshot Snapshot { get; set; } = snapshot;
        public PosOfflineIdentityDeltaPage? Delta { get; set; }
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (!IsOnline)
                throw new HttpRequestException("Auraly Server is unavailable.");
            RequestCount++;
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.True(request.Headers.Contains("X-Auraly-Device-Id"));
            Assert.True(request.Headers.Contains("X-Auraly-Device-Secret"));
            var path = request.RequestUri!.PathAndQuery;
            if (Delta is { } delta)
            {
                Assert.StartsWith("/api/pos/v1/identity/changes?businessId=", path, StringComparison.Ordinal);
                Assert.EndsWith($"&cursor={delta.FromCursor}&pageSize=250", path, StringComparison.Ordinal);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(delta)
                });
            }
            Assert.StartsWith("/api/pos/v1/identity/snapshot?businessId=", path, StringComparison.Ordinal);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(Snapshot)
            });
        }
    }
}
