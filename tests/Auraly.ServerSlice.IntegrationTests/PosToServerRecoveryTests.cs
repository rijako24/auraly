using Auraly.Application.Authorization;
using Auraly.Application.Sales;
using Auraly.BuildingBlocks.Domain.Documents;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.Contracts.Authorization;
using Auraly.Contracts.Catalog;
using Auraly.Contracts.Organization;
using Auraly.Contracts.Sales;
using Auraly.Domain.Authorization;
using Auraly.Fiscal.Core;
using Auraly.Pos.Edge.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.Data.SqlClient;
using System.Net;
using System.Net.Http.Json;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed class PosToServerRecoveryTests(ServerSliceFixture fixture)
{
    [Fact]
    public void Zero_adjustment_to_peso_preserves_the_legacy_snapshot_hash_shape()
    {
        var request = fixture.CreateValidRequest(9_917);

        var legacyCompatible = PosSaleContractSerializer.Serialize(request);
        var adjusted = PosSaleContractSerializer.Serialize(request with
        {
            CommercialSnapshot = request.CommercialSnapshot with
            {
                PayableRoundingAmount = .4m
            },
            FiscalSnapshot = request.FiscalSnapshot! with
            {
                PayableRoundingAmount = .4m
            }
        });

        Assert.DoesNotContain("payableRoundingAmount", legacyCompatible,
            StringComparison.Ordinal);
        Assert.Equal(2, adjusted.Split("payableRoundingAmount",
            StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public async Task One_thousand_offline_sales_resume_after_restart_without_duplicates()
    {
        const int documentCount = 1_000;
        const int uploadedBeforeRestart = 400;
        var databasePath = Path.Combine(
            Path.GetTempPath(),
            $"auraly-pos-volume-{Guid.NewGuid():N}.db");
        try
        {
            var userId = new UserId(Guid.NewGuid());
            var register = SalesExecutionContext(userId);
            var store = await CreateStoreOnlyAsync(databasePath, userId);
            await store.ProvisionDocumentSeriesAsync(
                new PosEdgeDocumentSeriesProvision(
                    fixture.DocumentSeriesId,
                    register.DeviceId!.Value,
                    AuralyDocumentTypes.SalesInvoice,
                    "VTA",
                    "03",
                    8,
                    1_001,
                    3_000));
            await store.ProvisionSeriesAsync(
                new PosEdgeSeriesProvision(
                    fixture.SeriesId,
                    register.DeviceId.Value,
                    ServerSliceFixture.Prefix,
                    ServerSliceFixture.AuthorizationNumber,
                    1_001,
                    3_000,
                    new DateOnly(2028, 12, 31),
                    fixture.FiscalAuthorizationId));

            var issuedAt = new DateTimeOffset(
                2026, 9, 7, 8, 0, 0, TimeSpan.FromHours(-5));
            for (var index = 0; index < documentCount; index++)
            {
                await store.IssueAsync(
                    CreateCommand(userId, new DocumentId(Guid.NewGuid()), register, fixture) with
                    {
                        IssuedAt = issuedAt.AddSeconds(index)
                    });
            }
            Assert.Equal(documentCount, (await store.GetPendingOutboxAsync()).Count);

            var uploads = new RecordingUploadClient();
            var firstUploader = new PosEdgeOutboxUploader(store, uploads, TimeProvider.System);
            for (var index = 0; index < uploadedBeforeRestart; index++)
                Assert.True(await firstUploader.UploadNextAsync());

            var reopened = await CreateStoreOnlyAsync(databasePath, userId);
            Assert.Equal(
                documentCount - uploadedBeforeRestart,
                (await reopened.GetPendingOutboxAsync()).Count);
            var resumedUploader = new PosEdgeOutboxUploader(reopened, uploads, TimeProvider.System);
            while (await resumedUploader.UploadNextAsync()) { }

            Assert.Empty(await reopened.GetPendingOutboxAsync());
            Assert.Equal(documentCount, uploads.IdempotencyKeys.Count);
            Assert.Equal(documentCount, uploads.RequestDocumentIds.Count);
            Assert.True(uploads.IdempotencyKeys.SetEquals(uploads.RequestDocumentIds));

            var verifiedAfterSecondRestart = await CreateStoreOnlyAsync(databasePath, userId);
            Assert.Empty(await verifiedAfterSecondRestart.GetPendingOutboxAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteIfPresent(databasePath);
            DeleteIfPresent($"{databasePath}-wal");
            DeleteIfPresent($"{databasePath}-shm");
        }
    }

    [Fact]
    public async Task Commercial_receipt_acknowledgement_completes_the_local_upload()
    {
        var request = fixture.CreateValidRequest(99);
        var receipt = new PosSaleUploadResponse(
            Guid.NewGuid(), request.DocumentId,
            PosSaleRemoteStatuses.CommercialAccepted,
            null, null, false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);
        using var http = new HttpClient(new FixedResponseHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(receipt)
            }))
        {
            BaseAddress = new Uri("https://auraly.test")
        };
        var client = new HttpPosSaleUploadClient(http, "device-secret");

        var attempt = await client.UploadAsync(request, request.DocumentId.ToString("D"));

        Assert.Equal(PosSaleUploadDisposition.Uploaded, attempt.Disposition);
        Assert.Equal(PosSaleRemoteStatuses.CommercialAccepted, attempt.Response?.Status);
    }

    [Fact]
    public async Task Physical_sqlite_restarts_uploads_once_and_preserves_conflict()
    {
        var databasePath = Path.Combine(
            Path.GetTempPath(),
            $"auraly-pos-server-e2e-{Guid.NewGuid():N}.db");
        bool? originalFiscalSeriesActive = null;
        try
        {
            var userId = new UserId(fixture.UserId);
            var register = new SalesExecutionContext(
                new TenantId(fixture.TenantId),
                new BusinessId(fixture.BusinessId),
                new WarehouseId(fixture.WarehouseId),
                userId,
                new DeviceId(fixture.DeviceId),
                new WorkSessionId(fixture.WorkSessionId),
                WarehouseAllowsNegativeStockSales: true);
            var permissions = new UserPermissionSet(
                register.TenantId,
                userId,
                [CommercePermissionCodes.SalesCreate]);
            var confirmation = new ConfirmOfflineSaleService(
                new PermissionAuthorizer(new FixedPermissionProvider(permissions)));
            var connectionString = $"Data Source={databasePath}";
            var firstProcess = new PosEdgeSaleStore(connectionString, confirmation);
            await firstProcess.InitializeAsync();
            await firstProcess.ProvisionDocumentSeriesAsync(
                new PosEdgeDocumentSeriesProvision(
                    fixture.DocumentSeriesId,
                    register.DeviceId!.Value,
                    AuralyDocumentTypes.SalesInvoice,
                    "VTA",
                    "03",
                    8,
                    501,
                    600));
            await firstProcess.ProvisionSeriesAsync(
                new PosEdgeSeriesProvision(
                    fixture.SeriesId,
                    register.DeviceId!.Value,
                    ServerSliceFixture.Prefix,
                    ServerSliceFixture.AuthorizationNumber,
                    1,
                    10_000,
                    new DateOnly(2028, 12, 31),
                    fixture.FiscalAuthorizationId));
            var firstDocument = new DocumentId(Guid.NewGuid());
            var secondDocument = new DocumentId(Guid.NewGuid());
            var firstCommand = CreateCommand(userId, firstDocument, register, fixture);
            await firstProcess.IssueAsync(firstCommand);
            await firstProcess.IssueAsync(CreateCommand(userId, secondDocument, register, fixture) with
            {
                IssuedAt = firstCommand.IssuedAt.AddSeconds(1)
            });

            var reopened = new PosEdgeSaleStore(connectionString, confirmation);
            await reopened.InitializeAsync();
            Assert.Equal(2, (await reopened.GetPendingOutboxAsync()).Count);

            await using (var server = new SqlConnection(fixture.ConnectionString))
            {
                await server.OpenAsync();
                await using var exhaust = new SqlCommand("""
                    UPDATE dbo.FiscalSeries
                    SET IsActive=0
                    OUTPUT DELETED.IsActive
                    WHERE SeriesId=@SeriesId;
                    """, server);
                exhaust.Parameters.AddWithValue("@SeriesId", fixture.SeriesId);
                originalFiscalSeriesActive = (bool?)await exhaust.ExecuteScalarAsync();
                Assert.NotNull(originalFiscalSeriesActive);
            }

            using var httpClient = fixture.CreateClient();
            var realClient = new HttpPosSaleUploadClient(
                httpClient,
                ServerSliceFixture.DeviceSecret);
            var uploader = new PosEdgeOutboxUploader(
                reopened,
                realClient,
                TimeProvider.System);
            Assert.True(await uploader.UploadNextAsync());
            var firstOutbox = await reopened.GetOutboxAsync(firstDocument);
            Assert.NotNull(firstOutbox);
            Assert.Equal(PosOutboxStatus.Uploaded, firstOutbox.Status);

            var duplicateRequest = PosSaleContractSerializer.Deserialize(firstOutbox.Payload);
            var duplicate = await realClient.UploadAsync(
                duplicateRequest,
                duplicateRequest.DocumentId.ToString("D"));
            Assert.Equal(PosSaleUploadDisposition.Uploaded, duplicate.Disposition);
            Assert.Equal(
                PosSaleRemoteStatuses.AlreadyProcessed,
                duplicate.Response!.Status);
            Assert.Equal(duplicateRequest.FiscalSnapshot!.Cufe, duplicate.Response.CufeReceived);
            Assert.Equal(duplicateRequest.FiscalSnapshot.Cufe, duplicate.Response.CufeCalculated);
            Assert.Equal(1, await fixture.CountAsync("SalesDocuments", firstDocument.Value));
            var inventoryMovementCount = await fixture.CountAsync("InventoryMovements", firstDocument.Value);
            if (inventoryMovementCount != 1)
            {
                await using var server = new SqlConnection(fixture.ConnectionString);
                await server.OpenAsync();
                await using var job = new SqlCommand("""
                    SELECT Status,LastError FROM dbo.DocumentProcessingJobs WHERE DocumentId=@DocumentId;
                    """, server);
                job.Parameters.AddWithValue("@DocumentId", firstDocument.Value);
                await using var reader = await job.ExecuteReaderAsync();
                var details = await reader.ReadAsync()
                    ? $"{reader.GetString(0)}: {(reader.IsDBNull(1) ? "(no error)" : reader.GetString(1))}"
                    : "job missing";
                Assert.Fail($"Expected one inventory movement, got {inventoryMovementCount}; processing {details}.");
            }
            Assert.Equal(1, await fixture.CountAsync("SalesPayments", firstDocument.Value));
            Assert.Equal(1, await fixture.CountAsync("ServerOutboxMessages", firstDocument.Value));

            var tamperingClient = new TamperingClient(realClient);
            var conflictUploader = new PosEdgeOutboxUploader(
                reopened,
                tamperingClient,
                TimeProvider.System);
            Assert.True(await conflictUploader.UploadNextAsync());
            var secondOutbox = await reopened.GetOutboxAsync(secondDocument);
            Assert.NotNull(secondOutbox);
            Assert.Equal(PosOutboxStatus.FiscalIntegrityConflict, secondOutbox.Status);
            Assert.Equal(
                PosSaleRemoteStatuses.FiscalIntegrityConflict,
                secondOutbox.RemoteStatus);
            Assert.Equal(1, await fixture.CountAsync("SalesDocuments", secondDocument.Value));
            Assert.Equal(0, await fixture.CountAsync("InventoryMovements", secondDocument.Value));
            Assert.Equal(0, await fixture.CountAsync("SalesPayments", secondDocument.Value));

            var secondPayload = PosSaleContractSerializer.Deserialize(secondOutbox.Payload);
            Assert.Equal(secondDocument.Value, secondPayload.DocumentId);
            Assert.NotEqual(Guid.Empty, secondOutbox.ServerReceiptId);
        }
        finally
        {
            if (originalFiscalSeriesActive is not null)
            {
                await using var server = new SqlConnection(fixture.ConnectionString);
                await server.OpenAsync();
                await using var restore = new SqlCommand("""
                    UPDATE dbo.FiscalSeries SET IsActive=@IsActive WHERE SeriesId=@SeriesId;
                    """, server);
                restore.Parameters.AddWithValue("@IsActive", originalFiscalSeriesActive.Value);
                restore.Parameters.AddWithValue("@SeriesId", fixture.SeriesId);
                Assert.Equal(1, await restore.ExecuteNonQueryAsync());
            }
            SqliteConnection.ClearAllPools();
            DeleteIfPresent(databasePath);
            DeleteIfPresent($"{databasePath}-wal");
            DeleteIfPresent($"{databasePath}-shm");
        }
    }

    [Fact]
    public async Task Timeout_and_non_durable_response_keep_the_local_outbox()
    {
        var databasePath = Path.Combine(
            Path.GetTempPath(),
            $"auraly-pos-timeout-{Guid.NewGuid():N}.db");
        try
        {
            var store = await CreateSinglePendingStoreAsync(databasePath);
            var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
            var timeoutUploader = new PosEdgeOutboxUploader(
                store,
                new FixedUploadClient(
                    new PosSaleUploadAttempt(
                        PosSaleUploadDisposition.RetryableFailure,
                        null,
                        "timeout")),
                clock);
            Assert.True(await timeoutUploader.UploadNextAsync());
            var pending = Assert.Single(await store.GetPendingOutboxAsync());
            Assert.Equal(PosOutboxStatus.RetryScheduled, pending.Status);
            Assert.Equal(1, pending.AttemptCount);

            var reopened = await CreateStoreOnlyAsync(databasePath);
            var persisted = await reopened.GetOutboxAsync(pending.DocumentId);
            Assert.NotNull(persisted);
            Assert.Equal(PosOutboxStatus.RetryScheduled, persisted.Status);
            Assert.NotNull(persisted.NextAttemptAt);

            clock.Advance(TimeSpan.FromSeconds(5));
            var receiptId = Guid.NewGuid();
            var recoveredUploader = new PosEdgeOutboxUploader(
                reopened,
                new FixedUploadClient(
                    new PosSaleUploadAttempt(
                        PosSaleUploadDisposition.Uploaded,
                        new PosSaleUploadResponse(
                            receiptId,
                            pending.DocumentId.Value,
                            PosSaleRemoteStatuses.CommercialAccepted,
                            null,
                            null,
                            false,
                            clock.GetUtcNow(),
                            clock.GetUtcNow(),
                            null),
                        null)),
                clock);
            Assert.True(await recoveredUploader.UploadNextAsync());
            var uploaded = await reopened.GetOutboxAsync(pending.DocumentId);
            Assert.NotNull(uploaded);
            Assert.Equal(PosOutboxStatus.Uploaded, uploaded.Status);
            Assert.Equal(2, uploaded.AttemptCount);
            Assert.Equal(receiptId, uploaded.ServerReceiptId);
            Assert.Empty(await reopened.GetPendingOutboxAsync());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteIfPresent(databasePath);
            DeleteIfPresent($"{databasePath}-wal");
            DeleteIfPresent($"{databasePath}-shm");
        }
    }

    [Fact]
    public async Task Non_durable_server_response_never_completes_the_local_outbox()
    {
        var databasePath = Path.Combine(
            Path.GetTempPath(),
            $"auraly-pos-nondurable-{Guid.NewGuid():N}.db");
        try
        {
            var store = await CreateSinglePendingStoreAsync(databasePath);
            var original = Assert.Single(await store.GetPendingOutboxAsync());
            var uploader = new PosEdgeOutboxUploader(
                store,
                new FixedUploadClient(
                    new PosSaleUploadAttempt(
                        PosSaleUploadDisposition.Uploaded,
                        null,
                        null)),
                TimeProvider.System);

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => uploader.UploadNextAsync());

            var local = await store.GetOutboxAsync(original.DocumentId);
            Assert.NotNull(local);
            Assert.Equal(PosOutboxStatus.Uploading, local.Status);
            var reopened = await CreateStoreOnlyAsync(databasePath);
            var persisted = await reopened.GetOutboxAsync(local.DocumentId);
            Assert.NotNull(persisted);
            Assert.Equal(PosOutboxStatus.Uploading, persisted.Status);
            Assert.Null(persisted.ServerReceiptId);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            DeleteIfPresent(databasePath);
            DeleteIfPresent($"{databasePath}-wal");
            DeleteIfPresent($"{databasePath}-shm");
        }
    }
    private async Task<PosEdgeSaleStore> CreateSinglePendingStoreAsync(string databasePath)
    {
        var userId = new UserId(Guid.NewGuid());
        var store = await CreateStoreOnlyAsync(databasePath, userId);
        var register = SalesExecutionContext(userId);
        await store.ProvisionDocumentSeriesAsync(
            new PosEdgeDocumentSeriesProvision(
                fixture.DocumentSeriesId,
                register.DeviceId!.Value,
                AuralyDocumentTypes.SalesInvoice,
                "VTA",
                "03",
                8,
                701,
                800));
        await store.ProvisionSeriesAsync(
            new PosEdgeSeriesProvision(
                fixture.SeriesId,
                register.DeviceId!.Value,
                ServerSliceFixture.Prefix,
                ServerSliceFixture.AuthorizationNumber,
                701,
                800,
                new DateOnly(2028, 12, 31),
                fixture.FiscalAuthorizationId));
        await store.IssueAsync(CreateCommand(userId, new DocumentId(Guid.NewGuid()), register, fixture));
        return store;
    }

    private async Task<PosEdgeSaleStore> CreateStoreOnlyAsync(
        string databasePath,
        UserId? configuredUserId = null)
    {
        var userId = configuredUserId ?? new UserId(Guid.NewGuid());
        var permissions = new UserPermissionSet(
            new TenantId(fixture.TenantId),
            userId,
            [CommercePermissionCodes.SalesCreate]);
        var store = new PosEdgeSaleStore(
            $"Data Source={databasePath}",
            new ConfirmOfflineSaleService(
                new PermissionAuthorizer(new FixedPermissionProvider(permissions))));
        await store.InitializeAsync();
        return store;
    }

    private SalesExecutionContext SalesExecutionContext(UserId userId) =>
        new(
            new TenantId(fixture.TenantId),
            new BusinessId(fixture.BusinessId),
            new WarehouseId(fixture.WarehouseId),
            userId,
            new DeviceId(fixture.DeviceId),
            new WorkSessionId(fixture.WorkSessionId),
            true);

    private static PosEdgeIssueCommand CreateCommand(
        UserId userId,
        DocumentId documentId,
        SalesExecutionContext register,
        ServerSliceFixture fixture)
    {
        var product = new PosCatalogProduct(
            new ProductId(fixture.ProductId),
            "P-E2E",
            "Producto E2E",
            ["7701234567890"],
            true,
            false,
            "01",
            19m);
        return new PosEdgeIssueCommand(
            userId,
            documentId,
            register,
            new DateTimeOffset(2026, 7, 27, 14, 35, 12, TimeSpan.FromHours(-5)),
            ServerSliceFixture.SupplierTaxId,
            "222222222",
            new FiscalTechnicalKey(
                ServerSliceFixture.TechnicalKeyValue,
                ServerSliceFixture.TechnicalKeyVersion),
            FiscalEnvironment.Test,
            ServerSliceFixture.QrValidationUrl,
            [new OfflineSaleLine(product, 1m, 10_000m, 0m, 1_900m, 6_000m,
                10_000m, 11_900m)],
            [new OfflineSalePayment("Cash", 11_900m)], CostCenterId: fixture.BusinessId);
    }

    private static void DeleteIfPresent(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private sealed class FixedPermissionProvider(UserPermissionSet permissionSet)
        : IUserPermissionSetProvider
    {
        public UserPermissionSet Get(TenantId tenantId, UserId userId) => permissionSet;
    }

    private sealed class TamperingClient(IPosSaleUploadClient inner) : IPosSaleUploadClient
    {
        public Task<PosSaleUploadAttempt> UploadAsync(
            PosSaleUploadRequest request,
            string idempotencyKey,
            CancellationToken cancellationToken = default)
        {
            var line = request.Lines.Single();
            var changed = request with
            {
                Lines = [line with
                {
                    UntaxedAmount = line.UntaxedAmount + 1m,
                    LineTotal = line.LineTotal + 1m
                }]
            };
            return inner.UploadAsync(changed, idempotencyKey, cancellationToken);
        }
    }

    private sealed class FixedUploadClient(PosSaleUploadAttempt result) : IPosSaleUploadClient
    {
        public Task<PosSaleUploadAttempt> UploadAsync(
            PosSaleUploadRequest request,
            string idempotencyKey,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(result);
    }

    private sealed class RecordingUploadClient : IPosSaleUploadClient
    {
        public HashSet<string> IdempotencyKeys { get; } = [];
        public HashSet<string> RequestDocumentIds { get; } = [];

        public Task<PosSaleUploadAttempt> UploadAsync(
            PosSaleUploadRequest request,
            string idempotencyKey,
            CancellationToken cancellationToken = default)
        {
            Assert.True(IdempotencyKeys.Add(idempotencyKey));
            Assert.True(RequestDocumentIds.Add(request.DocumentId.ToString("D")));
            return Task.FromResult(new PosSaleUploadAttempt(
                PosSaleUploadDisposition.Uploaded,
                new PosSaleUploadResponse(
                    Guid.NewGuid(),
                    request.DocumentId,
                    PosSaleRemoteStatuses.CommercialAccepted,
                    null,
                    null,
                    false,
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow,
                    null),
                null));
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset value) : TimeProvider
    {
        private DateTimeOffset current = value;

        public override DateTimeOffset GetUtcNow() => current;

        public void Advance(TimeSpan amount) => current = current.Add(amount);
    }

    private sealed class FixedResponseHandler(HttpResponseMessage response)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(response);
    }
}

