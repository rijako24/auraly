using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Auraly.Application.Fiscal;
using Auraly.Application.DocumentProcessing;
using Auraly.Application.Sales;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.BuildingBlocks.Infrastructure.Persistence;
using Auraly.Contracts.Fiscal;
using Auraly.Contracts.Returns;
using Auraly.Contracts.Sales;
using Auraly.Fiscal.Core;
using Auraly.Fiscal.Ubl;
using Auraly.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
[Trait("EngineCertification", "Fiscal")]
public sealed class FiscalGenerationSqlTests(ServerSliceFixture fixture)
{
    [Fact]
    public async Task Quota_blocked_invoice_is_recovered_once_at_the_monthly_cutoff_without_a_payment()
    {
        var request = WithUblSnapshot(fixture.CreateValidRequest(9172));
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        var now = DateTimeOffset.UtcNow;
        var priorUsage = Guid.NewGuid();
        int originalLimit;
        await using (var exhaust = new SqlCommand("""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            UPDATE subscription SET DianDocumentMonthlyLimit=quota.DocumentsUsed+1
            OUTPUT deleted.DianDocumentMonthlyLimit
            FROM billing.TenantSubscriptions subscription
            CROSS APPLY billing.TenantDianQuotaSnapshot(subscription.TenantId,@Now) quota
            WHERE subscription.TenantId=@TenantId;
            DECLARE @Reserved bit;
            EXEC dbo.TenantDianDocumentQuotaReserve @BusinessId,@PriorUsage,N'Invoice',@Now,@Reserved OUTPUT;
            IF @Reserved<>1 THROW 51099,N'No se pudo agotar el cupo vigente para la prueba.',1;
            COMMIT TRANSACTION;
            """, connection))
        {
            exhaust.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            exhaust.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            exhaust.Parameters.AddWithValue("@PriorUsage", priorUsage);
            exhaust.Parameters.AddWithValue("@Now", now);
            originalLimit = (int)(await exhaust.ExecuteScalarAsync())!;
        }
        try
        {
            using var client = fixture.CreateClient();
            using var upload = await client.SendAsync(fixture.CreateUploadMessage(request));
            Assert.True(upload.IsSuccessStatusCode, await upload.Content.ReadAsStringAsync());
            Assert.Equal(FiscalDocumentStatusCodes.BlockedByQuota, await ScalarStringAsync(
                "SELECT Status FROM dbo.FiscalDocumentProcesses WHERE DocumentId=@DocumentId", request.DocumentId));
            Assert.Equal("Completed", await ScalarStringAsync(
                "SELECT ProcessingStatus FROM dbo.SalesDocuments WHERE DocumentId=@DocumentId", request.DocumentId));
            var store = new SqlFiscalGenerationWorkStore(
                new SqlServerConnectionFactory(new AuralySqlConnectionSource(fixture.ConnectionString)), new TestIds());
            Assert.DoesNotContain(await store.ClaimQuotaRecoverySignalsAsync(now, default),
                signal => signal.DocumentId == request.DocumentId);

            // The contracted quota, commercial term and payments remain untouched during the rollover.
            await using var boundary = new SqlCommand(
                "SELECT QuotaPeriodEnd FROM billing.TenantDianQuotaSnapshot(@TenantId,@Now)", connection);
            boundary.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            boundary.Parameters.AddWithValue("@Now", now);
            var next = (DateTimeOffset)(await boundary.ExecuteScalarAsync())!;
            Assert.Contains(await store.ClaimQuotaRecoverySignalsAsync(next, default),
                signal => signal.DocumentId == request.DocumentId);
            Assert.DoesNotContain(await store.ClaimQuotaRecoverySignalsAsync(next, default),
                signal => signal.DocumentId == request.DocumentId);
            var worker = CreateWorker(store, new FixedTimeProvider(next));
            Assert.True(await worker.ProcessAsync(fixture.BusinessId, request.DocumentId, "quota-recovery"),
                await FiscalProcessStateAsync(request.DocumentId));
            Assert.False(await worker.ProcessAsync(fixture.BusinessId, request.DocumentId, "quota-replay"));
            Assert.Equal(1, await ScalarIntAsync("""
                SELECT COUNT(*) FROM billing.TenantDianDocumentUsages
                WHERE SourceDocumentId=@DocumentId AND Status=N'Reserved';
                """, request.DocumentId));
            Assert.Equal(1, await ScalarIntAsync("""
                SELECT COUNT(*) FROM dbo.FiscalArtifacts WHERE DocumentId=@DocumentId AND ArtifactType=N'SignedXml';
                """, request.DocumentId));
        }
        finally
        {
            await using var restore = new SqlCommand("""
                SET XACT_ABORT ON;
                BEGIN TRANSACTION;
                DECLARE @Released bit;
                EXEC dbo.TenantDianDocumentQuotaReserve @BusinessId,@PriorUsage,N'Invoice',@Now,@Released OUTPUT,@Release=1;
                UPDATE billing.TenantSubscriptions SET DianDocumentMonthlyLimit=@Limit WHERE TenantId=@TenantId;
                COMMIT TRANSACTION;
                """, connection);
            restore.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            restore.Parameters.AddWithValue("@PriorUsage", priorUsage);
            restore.Parameters.AddWithValue("@Now", now);
            restore.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            restore.Parameters.AddWithValue("@Limit", originalLimit);
            await restore.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Historical_final_consumer_metadata_generates_valid_xml_without_mutating_the_accepted_snapshot()
    {
        var request = WithUblSnapshot(fixture.CreateValidRequest(9171));
        var fiscal = request.FiscalSnapshot!;
        var identity = PosSaleFiscalMappings.FinalConsumerIdentification;
        var cufe = CufeCalculator.Calculate(new CufeInput(fiscal.FiscalNumber, fiscal.IssuedAt,
            fiscal.UntaxedAmount, fiscal.PayableAmount, fiscal.SupplierTaxId, identity,
            new FiscalTechnicalKey(ServerSliceFixture.TechnicalKeyValue, ServerSliceFixture.TechnicalKeyVersion),
            FiscalEnvironment.Test, [new FiscalTaxAmount("01", fiscal.TaxAmount)]), ServerSliceFixture.QrValidationUrl);
        request = request with
        {
            CommercialSnapshot = request.CommercialSnapshot with { CustomerIdentification = identity },
            FiscalSnapshot = fiscal with { CustomerIdentification = identity, Cufe = cufe.Cufe, QrPayload = cufe.QrPayload },
            UblSnapshot = request.UblSnapshot! with
            {
                Customer = request.UblSnapshot.Customer with
                {
                    Identification = identity, OrganizationTypeCode = "1", RegistrationName = "Consumidor final",
                    TradeName = "Consumidor final", TaxSchemeId = "01", TaxSchemeName = "IVA"
                }
            }
        };
        using var client = fixture.CreateClient();
        using var response = await client.SendAsync(fixture.CreateUploadMessage(request));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var before = await ScalarStringAsync("SELECT SnapshotJson FROM dbo.FiscalSnapshots WHERE DocumentId=@DocumentId", request.DocumentId);
        var worker = CreateWorker(new SqlFiscalGenerationWorkStore(
            new SqlServerConnectionFactory(new AuralySqlConnectionSource(fixture.ConnectionString)), new TestIds()),
            new FixedTimeProvider(DateTimeOffset.UtcNow.AddMinutes(5)));
        Assert.True(await worker.ProcessAsync(fixture.BusinessId, request.DocumentId, "final-consumer-generator"),
            await FiscalProcessStateAsync(request.DocumentId));
        Assert.Equal(FiscalDocumentStatusCodes.PendingSubmission, await ScalarStringAsync(
            "SELECT Status FROM dbo.FiscalDocumentProcesses WHERE DocumentId=@DocumentId", request.DocumentId));
        Assert.Equal(before, await ScalarStringAsync("SELECT SnapshotJson FROM dbo.FiscalSnapshots WHERE DocumentId=@DocumentId", request.DocumentId));
        Assert.False(await worker.ProcessAsync(fixture.BusinessId, request.DocumentId, "final-consumer-replay"));

        // The generation worker committed the artifact directly, simulating termination
        // before the generation delivery could publish the submission signal.
        fixture.DrainFiscalSignals();
        using var scope = fixture.Services.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<FiscalProcessingMessageHandler>();
        await handler.ProcessAsync(new FiscalProcessingSignal(
            Guid.NewGuid(), fixture.BusinessId, request.DocumentId, FiscalProcessingStage.Generation),
            "generation-redelivery", CancellationToken.None);

        var continuation = Assert.Single(fixture.DrainFiscalSignals());
        Assert.Equal(FiscalProcessingStage.Submission, continuation.Signal.Stage);
        Assert.Equal(fixture.BusinessId, continuation.Signal.BusinessId);
        Assert.Equal(request.DocumentId, continuation.Signal.DocumentId);
        Assert.Equal(1, await ScalarIntAsync("SELECT COUNT(*) FROM dbo.FiscalArtifacts WHERE DocumentId=@DocumentId AND ArtifactType=N'SignedXml'", request.DocumentId));
        Assert.Equal(0, await ScalarIntAsync("SELECT COUNT(*) FROM dbo.FiscalTransmissionAttempts WHERE DocumentId=@DocumentId", request.DocumentId));
    }

    [Fact]
    public async Task Invoice_does_not_enter_DIAN_generation_before_operational_processing_completes()
    {
        var request = WithUblSnapshot(fixture.CreateValidRequest(8901));
        using var client = fixture.CreateClient();
        using var response = await client.SendAsync(fixture.CreateUploadMessage(request));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new SqlCommand("""
                UPDATE dbo.SalesDocuments SET ProcessingStatus=N'Received'
                WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId;
                """, connection);
            command.Parameters.AddWithValue("@DocumentId", request.DocumentId);
            command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        var connections = new SqlServerConnectionFactory(
            new AuralySqlConnectionSource(fixture.ConnectionString));
        var worker = CreateWorker(
            new SqlFiscalGenerationWorkStore(connections, new TestIds()),
            new FixedTimeProvider(DateTimeOffset.UtcNow.AddMinutes(5)));
        Assert.False(await worker.ProcessAsync(fixture.BusinessId, request.DocumentId, "premature-invoice"));
        Assert.Equal(FiscalDocumentStatusCodes.PendingGeneration,
            await ScalarStringAsync("SELECT Status FROM dbo.FiscalDocumentProcesses WHERE DocumentId=@DocumentId", request.DocumentId));
        Assert.Equal(0, await ScalarIntAsync(
            "SELECT COUNT(*) FROM dbo.FiscalArtifacts WHERE DocumentId=@DocumentId", request.DocumentId));

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new SqlCommand("""
                UPDATE dbo.SalesDocuments SET ProcessingStatus=N'Completed'
                WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId;
                """, connection);
            command.Parameters.AddWithValue("@DocumentId", request.DocumentId);
            command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        Assert.True(await worker.ProcessAsync(fixture.BusinessId, request.DocumentId, "completed-invoice"));
    }

    [Fact]
    public async Task Signed_invoice_is_not_sent_while_its_operational_sale_is_blocked()
    {
        var request = WithUblSnapshot(fixture.CreateValidRequest(8902));
        using var client = fixture.CreateClient();
        using var response = await client.SendAsync(fixture.CreateUploadMessage(request));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var connections = new SqlServerConnectionFactory(
            new AuralySqlConnectionSource(fixture.ConnectionString));
        var ids = new TestIds();
        var now = DateTimeOffset.UtcNow.AddMinutes(5);
        Assert.True(await CreateWorker(
            new SqlFiscalGenerationWorkStore(connections, ids),
            new FixedTimeProvider(now)).ProcessAsync(
                fixture.BusinessId, request.DocumentId, "signed-invoice"));

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using (var block = new SqlCommand("""
            UPDATE dbo.SalesDocuments SET ProcessingStatus=N'Blocked'
            WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId;
            """, connection))
        {
            block.Parameters.AddWithValue("@DocumentId", request.DocumentId);
            block.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            Assert.Equal(1, await block.ExecuteNonQueryAsync());
        }

        var submission = new SqlFiscalSubmissionWorkStore(connections, ids);
        Assert.Null(await submission.AcquireAsync(fixture.BusinessId, request.DocumentId,
            "blocked-invoice", now.AddSeconds(1), TimeSpan.FromMinutes(2), default));
        Assert.Null(await submission.GetResumeAtAsync(fixture.BusinessId, request.DocumentId,
            now.AddSeconds(1), TimeSpan.FromMinutes(2), default));
        Assert.Equal(0, await ScalarIntAsync(
            "SELECT COUNT(*) FROM dbo.FiscalTransmissionAttempts WHERE DocumentId=@DocumentId",
            request.DocumentId));

        await using (var complete = new SqlCommand("""
            UPDATE dbo.SalesDocuments SET ProcessingStatus=N'Completed'
            WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId;
            """, connection))
        {
            complete.Parameters.AddWithValue("@DocumentId", request.DocumentId);
            complete.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            Assert.Equal(1, await complete.ExecuteNonQueryAsync());
        }
        Assert.NotNull(await submission.AcquireAsync(fixture.BusinessId, request.DocumentId,
            "completed-invoice", now.AddSeconds(2), TimeSpan.FromMinutes(2), default));
    }

    [Fact]
    public async Task Sent_invoice_can_still_query_its_DIAN_result_if_operational_state_changes()
    {
        var request = WithUblSnapshot(fixture.CreateValidRequest(8903));
        using var client = fixture.CreateClient();
        using var response = await client.SendAsync(fixture.CreateUploadMessage(request));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var connections = new SqlServerConnectionFactory(
            new AuralySqlConnectionSource(fixture.ConnectionString));
        var ids = new TestIds();
        var now = DateTimeOffset.UtcNow.AddMinutes(5);
        Assert.True(await CreateWorker(
            new SqlFiscalGenerationWorkStore(connections, ids),
            new FixedTimeProvider(now)).ProcessAsync(
                fixture.BusinessId, request.DocumentId, "query-invoice"));

        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new SqlCommand("""
                UPDATE dbo.SalesDocuments SET ProcessingStatus=N'Blocked'
                WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId;
                UPDATE dbo.FiscalDocumentProcesses
                SET Status=N'PendingDianResult',TrackId=N'prior-send-track',NextAttemptAt=SYSUTCDATETIME()
                WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId;
                """, connection);
            command.Parameters.AddWithValue("@DocumentId", request.DocumentId);
            command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            Assert.Equal(2, await command.ExecuteNonQueryAsync());
        }

        var submission = new SqlFiscalSubmissionWorkStore(connections, ids);
        Assert.NotNull(await submission.AcquireAsync(fixture.BusinessId, request.DocumentId,
            "status-query", now.AddSeconds(1), TimeSpan.FromMinutes(2), default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Explicit_retry_of_an_unknown_production_send_queries_its_frozen_key_without_resubmitting(bool accepted)
    {
        var request = WithUblSnapshot(fixture.CreateValidRequest(accepted ? 8904 : 8905));
        using var client = fixture.CreateClient();
        using var response = await client.SendAsync(fixture.CreateUploadMessage(request));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var connections = new SqlServerConnectionFactory(new AuralySqlConnectionSource(fixture.ConnectionString));
        var ids = new TestIds();
        var now = DateTimeOffset.UtcNow.AddMinutes(5);
        Assert.True(await CreateWorker(new SqlFiscalGenerationWorkStore(connections, ids),
            new FixedTimeProvider(now)).ProcessAsync(fixture.BusinessId, request.DocumentId, "unknown-generator"));
        var xml = await ArtifactAsync(request.DocumentId, FiscalArtifactTypeCodes.SignedXml);
        var submission = new SqlFiscalSubmissionWorkStore(connections, ids);
        // Persist the same interrupted production attempt boundary: ZIP and attempt exist,
        // the remote result did not reach the caller, and no DIAN tracking key was returned.
        var work = await submission.AcquireAsync(fixture.BusinessId, request.DocumentId,
            "interrupted-send", now, TimeSpan.FromMinutes(2), default);
        Assert.NotNull(work);
        var packages = new FiscalSubmissionPackageBuilder();
        var zip = packages.Build(work.FiscalNumber, work.SignedXml);
        await submission.StartAttemptAsync(work, DianOperationCodes.SendBillSync, zip,
            packages.BuildSanitizedRequest(work, DianOperationCodes.SendBillSync, "interrupted", "invoice.zip", zip), now, default);
        await submission.MarkSubmissionOutcomeUnknownAsync(work, now, default);
        Assert.Null(await submission.AcquireAsync(fixture.BusinessId, request.DocumentId,
            "not-an-explicit-retry", now, TimeSpan.FromMinutes(2), default));
        using var scope = fixture.CreateScope();
        var documents = scope.ServiceProvider.GetRequiredService<IFiscalDocumentStore>();
        // A habilitation ZIP key cannot be replaced with a document CUFE.
        var testRetry = await documents.RetryAsync(fixture.BusinessId, request.DocumentId, now, default);
        Assert.NotNull(testRetry);
        Assert.Null(testRetry.TrackId);

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        async Task SetEnvironmentAsync(int environment)
        {
            await using var command = new SqlCommand("""
                UPDATE issuer SET Environment=@Environment
                FROM dbo.FiscalIssuerConfigurations issuer
                JOIN dbo.FiscalDocumentProcesses process ON process.FiscalIssuerConfigurationId=issuer.FiscalIssuerConfigurationId
                WHERE process.DocumentId=@DocumentId;
                UPDATE dbo.FiscalDocumentProcesses SET TestSetId=NULL WHERE DocumentId=@DocumentId;
                """, connection);
            command.Parameters.AddWithValue("@Environment", environment);
            command.Parameters.AddWithValue("@DocumentId", request.DocumentId);
            await command.ExecuteNonQueryAsync();
        }
        await SetEnvironmentAsync(1);
        try
        {
            Assert.Null(await documents.RetryAsync(Guid.NewGuid(), request.DocumentId, now, default));
            FiscalDocumentView? retried;
            using (var activity = new System.Diagnostics.Activity("fiscal-explicit-inquiry-test").Start())
            using (var commands = new InventoryBalanceProcessingTests.CommandCounter(connection.Database, activity.TraceId))
            {
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                retried = await documents.RetryAsync(fixture.BusinessId, request.DocumentId, now, default);
                Assert.Equal(2, commands.Count);
                Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2), $"Explicit retry exceeded its two-second local budget: {elapsed.Elapsed}.");
            }
            Assert.NotNull(retried);
            Assert.Equal(FiscalDocumentStatusCodes.PendingDianResult, retried.Status);
            Assert.Equal(request.FiscalSnapshot!.Cufe, retried.TrackId);
            var duplicateRetry = await documents.RetryAsync(fixture.BusinessId, request.DocumentId, now.AddSeconds(30), default);
            Assert.Equal(retried, duplicateRetry);
            var result = new DianSubmissionResult(accepted ? DianSubmissionDisposition.Accepted : DianSubmissionDisposition.Pending,
                retried.TrackId, accepted ? "00" : "66", accepted ? "Accepted" : "Not found",
                accepted ? Encoding.UTF8.GetBytes("<ApplicationResponse />") : null, Encoding.UTF8.GetBytes("inquiry"), true)
                { RequiresExplicitRetry = !accepted };
            var transport = new SequenceTransport(result);
            var worker = new FiscalSubmissionWorker(submission, transport, transport, packages, new FixedTimeProvider(now));
            Assert.True((await worker.ProcessAsync(fixture.BusinessId, request.DocumentId, "explicit-inquiry")).WorkFound);
            Assert.False((await worker.ProcessAsync(fixture.BusinessId, request.DocumentId, "duplicate-signal")).WorkFound);
            Assert.Null(await submission.GetResumeAtAsync(fixture.BusinessId, request.DocumentId, now, TimeSpan.FromMinutes(2), default));
            Assert.Equal(0, transport.SendCalls);
            Assert.Equal(1, transport.QueryCalls);
            Assert.Equal(xml, await ArtifactAsync(request.DocumentId, FiscalArtifactTypeCodes.SignedXml));
            Assert.Equal(1, await ScalarIntAsync("SELECT COUNT(*) FROM dbo.FiscalArtifacts WHERE DocumentId=@DocumentId AND ArtifactType=N'SignedXml'", request.DocumentId));
            Assert.Equal(2, await ScalarIntAsync("SELECT COUNT(*) FROM dbo.FiscalTransmissionAttempts WHERE DocumentId=@DocumentId", request.DocumentId));
            Assert.Equal(1, await ScalarIntAsync("SELECT COUNT(*) FROM dbo.FiscalTransmissionAttempts WHERE DocumentId=@DocumentId AND Operation=N'SendBillSync'", request.DocumentId));
            if (!accepted)
            {
                var resumed = await documents.RetryAsync(fixture.BusinessId, request.DocumentId, now, default);
                Assert.Equal(retried.TrackId, resumed!.TrackId);
                var acceptance = new SequenceTransport(result with
                {
                    Disposition = DianSubmissionDisposition.Accepted, RequiresExplicitRetry = false,
                    StatusCode = "00", ApplicationResponse = Encoding.UTF8.GetBytes("<ApplicationResponse />")
                });
                var resumedWorker = new FiscalSubmissionWorker(submission, acceptance, acceptance, packages, new FixedTimeProvider(now));
                Assert.True((await resumedWorker.ProcessAsync(fixture.BusinessId, request.DocumentId, "reviewed-inquiry")).WorkFound);
                Assert.False((await resumedWorker.ProcessAsync(fixture.BusinessId, request.DocumentId, "reviewed-replay")).WorkFound);
                Assert.Equal(0, acceptance.SendCalls);
                Assert.Equal(1, acceptance.QueryCalls);
            }
        }
        finally { await SetEnvironmentAsync(2); }
    }

    [Fact]
    public async Task Snapshot_is_leased_once_and_persisted_without_reading_changed_master_values()
    {
        var request = WithUblSnapshot(fixture.CreateValidRequest(901));
        using var client = fixture.CreateClient();
        using var response = await client.SendAsync(fixture.CreateUploadMessage(request));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await ChangeMasterNamesAsync();

        var connections = new SqlServerConnectionFactory(
            new AuralySqlConnectionSource(fixture.ConnectionString));
        var store = new SqlFiscalGenerationWorkStore(connections, new TestIds());
        var clock = new FixedTimeProvider(DateTimeOffset.UtcNow.AddMinutes(5));
        var first = CreateWorker(store, clock);
        var second = CreateWorker(store, clock);
        var results = await Task.WhenAll(
            first.ProcessAsync(fixture.BusinessId, request.DocumentId, "worker-one"),
            second.ProcessAsync(
                fixture.BusinessId,
                request.DocumentId, "worker-two"));

        Assert.True(results.Count(result => result) == 1,
            $"Se esperaba un único generador fiscal exitoso. {await FiscalProcessStateAsync(request.DocumentId)}");
        Assert.Single(results.Where(result => !result));
        Assert.Equal(FiscalDocumentStatusCodes.PendingSubmission,
            await ScalarStringAsync("SELECT Status FROM dbo.FiscalDocumentProcesses WHERE DocumentId=@DocumentId", request.DocumentId));
        Assert.Equal(2, await ScalarIntAsync(
            "SELECT COUNT(*) FROM dbo.FiscalArtifacts WHERE DocumentId=@DocumentId", request.DocumentId));
        var xml = Encoding.UTF8.GetString(await ArtifactAsync(request.DocumentId, FiscalArtifactTypeCodes.UnsignedXml));
        Assert.Contains("EMISOR HISTORICO", xml, StringComparison.Ordinal);
        Assert.Contains("CLIENTE HISTORICO", xml, StringComparison.Ordinal);
        Assert.DoesNotContain("MAESTRO CAMBIADO", xml, StringComparison.Ordinal);
        var signedXml = await ArtifactAsync(request.DocumentId, FiscalArtifactTypeCodes.SignedXml);
        var graphical = new DianInvoicePdfRenderer().RenderHtml(signedXml);
        Assert.Contains("Letter portrait", graphical);
        Assert.Contains("data-auraly-report-version=\"4\"", graphical);
        Assert.Contains("EMISOR HISTORICO", graphical);
        Assert.Contains("CLIENTE HISTORICO", graphical);
        Assert.DoesNotContain("MAESTRO CAMBIADO", graphical);
        Assert.Contains("alt=\"QR DIAN\"", graphical);
    }

    [Fact]
    public async Task Signed_invoice_is_submitted_queried_and_accepted_exactly_once()
    {
        var request = WithUblSnapshot(fixture.CreateValidRequest(902));
        using var client = fixture.CreateClient();
        using var response = await client.SendAsync(fixture.CreateUploadMessage(request));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var connections = new SqlServerConnectionFactory(
            new AuralySqlConnectionSource(fixture.ConnectionString));
        var ids = new TestIds();
        var generatedAt = DateTimeOffset.UtcNow.AddMinutes(5);
        Assert.True(await CreateWorker(
            new SqlFiscalGenerationWorkStore(connections, ids),
            new FixedTimeProvider(generatedAt)).ProcessAsync(
                fixture.BusinessId, request.DocumentId, "generator"),
            await FiscalProcessStateAsync(request.DocumentId));
        await QuarantineOtherPendingFiscalWorkAsync(request.DocumentId);

        var submissionStore = new SqlFiscalSubmissionWorkStore(connections, ids);
        var transport = new SequenceTransport(
            new DianSubmissionResult(
                DianSubmissionDisposition.Received, "track-902", "Received", "Queued",
                null, Encoding.UTF8.GetBytes("received"), true),
            new DianSubmissionResult(
                DianSubmissionDisposition.Accepted, "track-902", "00", "Accepted",
                Encoding.UTF8.GetBytes("<ApplicationResponse />"),
                Encoding.UTF8.GetBytes("accepted"), true));
        var packages = new FiscalSubmissionPackageBuilder();
        var first = new FiscalSubmissionWorker(
            submissionStore, transport, transport, packages, new FixedTimeProvider(generatedAt.AddSeconds(1)));
        Assert.True((await first.ProcessAsync(
            fixture.BusinessId, request.DocumentId, "submitter-one")).WorkFound);
        Assert.Equal(FiscalDocumentStatusCodes.PendingDianResult,
            await ScalarStringAsync(
                "SELECT Status FROM dbo.FiscalDocumentProcesses WHERE DocumentId=@DocumentId",
                request.DocumentId));

        var second = new FiscalSubmissionWorker(
            submissionStore, transport, transport, packages, new FixedTimeProvider(generatedAt.AddSeconds(10)));
        Assert.True((await second.ProcessAsync(
            fixture.BusinessId, request.DocumentId, "submitter-two")).WorkFound);
        Assert.False((await second.ProcessAsync(
            fixture.BusinessId, request.DocumentId, "submitter-two")).WorkFound);

        Assert.Equal(FiscalDocumentStatusCodes.DianAccepted,
            await ScalarStringAsync(
                "SELECT Status FROM dbo.FiscalDocumentProcesses WHERE DocumentId=@DocumentId",
                request.DocumentId));
        Assert.Equal(FiscalDocumentStatusCodes.DianAccepted,
            await ScalarStringAsync(
                "SELECT FiscalStatus FROM dbo.SalesDocuments WHERE DocumentId=@DocumentId",
                request.DocumentId));
        Assert.Equal(2, await ScalarIntAsync(
            "SELECT COUNT(*) FROM dbo.FiscalTransmissionAttempts WHERE DocumentId=@DocumentId",
            request.DocumentId));
        Assert.Equal(1, await ScalarIntAsync(
            "SELECT COUNT(*) FROM dbo.FiscalArtifacts WHERE DocumentId=@DocumentId AND ArtifactType='SubmissionZip'",
            request.DocumentId));
        Assert.Equal(1, await ScalarIntAsync(
            "SELECT COUNT(*) FROM dbo.FiscalArtifacts WHERE DocumentId=@DocumentId AND ArtifactType='DianApplicationResponse'",
            request.DocumentId));
        Assert.Equal(1, await ScalarIntAsync(
            "SELECT COUNT(*) FROM dbo.ServerOutboxMessages WHERE DocumentId=@DocumentId AND Type='FiscalDocument.DianAccepted'",
            request.DocumentId));
        Assert.Equal(1, await ScalarIntAsync(
            """
            SELECT COUNT(*)
            FROM dbo.PosSynchronizationOutboxMessages notification
            JOIN dbo.FiscalDocumentProcesses process
              ON process.DocumentId=@DocumentId
             AND notification.BusinessId=process.BusinessId
             AND notification.OccurredAt=process.CompletedAt
            WHERE notification.Stream=N'FiscalStatus'
            """,
            request.DocumentId));
        Assert.Equal(1, transport.SendCalls);
        Assert.Equal(1, transport.QueryCalls);

        using var statusRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/pos/v1/fiscal/statuses?businessId={fixture.BusinessId:D}&pageSize=200");
        statusRequest.Headers.Add("X-Auraly-Device-Id", fixture.DeviceId.ToString("D"));
        statusRequest.Headers.Add("X-Auraly-Device-Secret", ServerSliceFixture.DeviceSecret);
        using var statusResponse = await client.SendAsync(statusRequest);
        Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
        var statusPage = await statusResponse.Content.ReadFromJsonAsync<PosFiscalStatusPage>();
        Assert.NotNull(statusPage);
        var change = Assert.Single(statusPage.Items.Where(item => item.DocumentId == request.DocumentId));
        Assert.Equal(FiscalDocumentStatusCodes.DianAccepted, change.Status);
        Assert.Equal(request.FiscalSnapshot!.Cufe, change.Cufe);

        using var nextRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/pos/v1/fiscal/statuses?businessId={fixture.BusinessId:D}&pageSize=200&cursor={Uri.EscapeDataString(statusPage.NextCursor)}");
        nextRequest.Headers.Add("X-Auraly-Device-Id", fixture.DeviceId.ToString("D"));
        nextRequest.Headers.Add("X-Auraly-Device-Secret", ServerSliceFixture.DeviceSecret);
        using var nextResponse = await client.SendAsync(nextRequest);
        Assert.Equal(HttpStatusCode.OK, nextResponse.StatusCode);
        var nextPage = await nextResponse.Content.ReadFromJsonAsync<PosFiscalStatusPage>();
        Assert.NotNull(nextPage);
        Assert.DoesNotContain(nextPage.Items, item => item.DocumentId == request.DocumentId);

        using var deniedRequest = new HttpRequestMessage(
            HttpMethod.Get,
            $"/api/pos/v1/fiscal/statuses?businessId={fixture.BusinessId:D}");
        deniedRequest.Headers.Add(
            "X-Auraly-Device-Id", fixture.DeniedDeviceId.ToString("D"));
        deniedRequest.Headers.Add(
            "X-Auraly-Device-Secret", ServerSliceFixture.DeniedDeviceSecret);
        using var deniedResponse = await client.SendAsync(deniedRequest);
        Assert.Equal(HttpStatusCode.OK, deniedResponse.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Processed_return_generates_signs_and_submits_credit_note_once(bool valueOnly)
    {
        await using var inventory = await InventoryCheckpoint.CaptureAsync(
            fixture.ConnectionString, fixture.BusinessId, fixture.WarehouseId, fixture.ProductId);
        var customerId = Guid.NewGuid();
        var partyId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var customer = new SqlCommand("""
                DECLARE @ResolvedPartyId uniqueidentifier=(SELECT TOP(1) PartyId FROM dbo.Parties
                  WHERE TenantId=@TenantId AND IdentificationTypeCode=N'CC'
                    AND NormalizedIdentification=N'222222222');
                IF @ResolvedPartyId IS NULL
                BEGIN
                INSERT dbo.Parties
                  (PartyId,TenantId,PartyType,IdentificationCountryId,IdentificationTypeCode,
                   Identification,NormalizedIdentification,DisplayName,CompletionStatus,
                   IsActive,CreatedBy,CreatedAt)
                SELECT @PartyId,@TenantId,N'NaturalPerson',country.CountryId,N'CC',
                  N'222222222',N'222222222',N'CLIENTE HISTORICO',N'Complete',
                  1,@UserId,SYSDATETIMEOFFSET()
                FROM dbo.Countries country WHERE country.Code=N'CO';
                SET @ResolvedPartyId=@PartyId;
                END;
                DECLARE @ResolvedCustomerId uniqueidentifier=(SELECT CustomerId FROM dbo.Customers
                  WHERE PartyId=@ResolvedPartyId AND TenantId=@TenantId);
                IF @ResolvedCustomerId IS NULL
                BEGIN
                INSERT dbo.Customers(CustomerId,PartyId,TenantId,RequiresElectronicInvoice,
                  IsActive,CreatedBy,CreatedAt)
                VALUES(@CustomerId,@ResolvedPartyId,@TenantId,1,1,@UserId,SYSDATETIMEOFFSET());
                SET @ResolvedCustomerId=@CustomerId;
                END;
                DECLARE @ResolvedSiteId uniqueidentifier=(SELECT TOP(1) PartySiteId FROM dbo.PartySites
                  WHERE PartyId=@ResolvedPartyId AND IsActive=1 ORDER BY IsPrimary DESC,CreatedAt);
                IF @ResolvedSiteId IS NULL
                BEGIN
                INSERT dbo.PartySites(PartySiteId,PartyId,Code,Name,CountryId,
                  AdministrativeDivisionId,CityId,AddressLine,IsPrimary,IsActive,CreatedBy,CreatedAt)
                SELECT TOP(1) @SiteId,@ResolvedPartyId,N'PRINCIPAL',N'Sede principal',
                  country.CountryId,division.AdministrativeDivisionId,city.CityId,
                  N'Calle 1',1,1,@UserId,SYSDATETIMEOFFSET()
                FROM dbo.Countries country
                JOIN dbo.AdministrativeDivisions division ON division.CountryId=country.CountryId
                JOIN dbo.Cities city ON city.AdministrativeDivisionId=division.AdministrativeDivisionId
                WHERE country.IsActive=1 AND division.IsActive=1 AND city.IsActive=1;
                SET @ResolvedSiteId=@SiteId;
                END;
                IF NOT EXISTS(SELECT 1 FROM dbo.PartyContacts
                  WHERE PartyId=@ResolvedPartyId AND ContactType=N'Email' AND IsActive=1)
                BEGIN
                INSERT dbo.PartyContacts
                  (PartyContactId,PartyId,ContactType,Value,NormalizedValue,IsPrimary,IsActive,CreatedAt)
                VALUES(NEWID(),@ResolvedPartyId,N'Email',N'credit-note-test@auraly.test',
                  N'CREDIT-NOTE-TEST@AURALY.TEST',1,1,SYSDATETIMEOFFSET());
                END;
                SELECT @ResolvedCustomerId,@ResolvedSiteId;
                """, connection);
            customer.Parameters.AddWithValue("@PartyId", partyId);
            customer.Parameters.AddWithValue("@CustomerId", customerId);
            customer.Parameters.AddWithValue("@SiteId", siteId);
            customer.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            customer.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            customer.Parameters.AddWithValue("@UserId", fixture.UserId);
            await using var selected = await customer.ExecuteReaderAsync();
            Assert.True(await selected.ReadAsync());
            customerId = selected.GetGuid(0);
            siteId = selected.GetGuid(1);
        }
        var source = fixture.CreateValidRequest(valueOnly ? 904 : 903);
        var fiscal = source.FiscalSnapshot!;
        const decimal rounding = .4m;
        var payable = fiscal.PayableAmount + rounding;
        var cufe = CufeCalculator.Calculate(new CufeInput(
            fiscal.FiscalNumber, fiscal.IssuedAt, fiscal.UntaxedAmount, payable,
            ServerSliceFixture.SupplierTaxId, fiscal.CustomerIdentification,
            new FiscalTechnicalKey(ServerSliceFixture.TechnicalKeyValue,
                ServerSliceFixture.TechnicalKeyVersion), FiscalEnvironment.Test,
            [new FiscalTaxAmount("01", fiscal.TaxAmount)]),
            ServerSliceFixture.QrValidationUrl);
        var original = WithUblSnapshot(source with
        {
            CustomerId = customerId,
            CustomerPartySiteId = siteId,
            CommercialSnapshot = source.CommercialSnapshot with
            {
                PayableAmount = payable, PayableRoundingAmount = rounding
            },
            FiscalSnapshot = fiscal with
            {
                PayableAmount = payable, PayableRoundingAmount = rounding,
                Cufe = cufe.Cufe, QrPayload = cufe.QrPayload
            },
            Payments = [new PosSalePaymentContract(1, "Cash", payable, null)]
        });
        using var pos = fixture.CreateClient();
        using (var upload = fixture.CreateUploadMessage(original))
        using (var uploadResponse = await pos.SendAsync(upload))
            Assert.Equal(HttpStatusCode.OK, uploadResponse.StatusCode);

        var webSessionId = await fixture.OpenWebWorkSessionAsync();
        var returnId = Guid.NewGuid();
        var returnRequest = new ConfirmSalesReturnRequest(
            returnId, fixture.BusinessId, fixture.WarehouseId, original.DocumentId,
            new DateTimeOffset(2026, 8, 1, 11, 0, 0, TimeSpan.FromHours(-5)),
            ReturnEconomicResolutions.Refund, "Cash", "Devolución parcial de bienes",
            valueOnly ? [] : [new ConfirmSalesReturnLineRequest(1, .5m, ReturnInventoryDispositions.Sellable)],
            webSessionId, null, "Other", ValueAdjustmentAmount: valueOnly ? 5_950m : null);
        using var user = fixture.CreateAdminClient(
            SalesReturnPermissionCodes.Create, SalesReturnPermissionCodes.Confirm);
        var unavailableRequest = returnRequest with { ReturnId = Guid.NewGuid() };
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var issuer = connection.CreateCommand();
            issuer.CommandText = """
                UPDATE dbo.FiscalIssuerConfigurations SET IsActive=@Active
                WHERE FiscalIssuerConfigurationId=@IssuerId;
                """;
            issuer.Parameters.AddWithValue("@IssuerId", fixture.FiscalIssuerConfigurationId);
            issuer.Parameters.AddWithValue("@Active", false);
            Assert.Equal(1, await issuer.ExecuteNonQueryAsync());
            try
            {
                using var message = new HttpRequestMessage(HttpMethod.Post, "/api/commerce/v1/sales-returns/confirm")
                {
                    Content = JsonContent.Create(unavailableRequest)
                };
                message.Headers.Add("Idempotency-Key", unavailableRequest.ReturnId.ToString("N"));
                using var rejected = await user.SendAsync(message);
                Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
                Assert.Contains("configuración vigente del emisor",
                    (await rejected.Content.ReadFromJsonAsync<Microsoft.AspNetCore.Mvc.ProblemDetails>())!.Detail);
                Assert.Equal(0, await ScalarIntAsync(
                    "SELECT COUNT(*) FROM dbo.SalesReturns WHERE ReturnId=@DocumentId", unavailableRequest.ReturnId));
                Assert.Equal(0, await ScalarIntAsync(
                    "SELECT COUNT(*) FROM dbo.InventoryMovements WHERE DocumentId=@DocumentId", unavailableRequest.ReturnId));
            }
            finally
            {
                issuer.Parameters["@Active"].Value = true;
                await issuer.ExecuteNonQueryAsync();
            }
        }
        using var returnMessage = new HttpRequestMessage(
            HttpMethod.Post, "/api/commerce/v1/sales-returns/confirm")
        {
            Content = JsonContent.Create(returnRequest)
        };
        returnMessage.Headers.Add("Idempotency-Key", $"credit-{returnId:N}");
        using var returnResponse = await user.SendAsync(returnMessage);
        Assert.True(returnResponse.StatusCode == HttpStatusCode.Accepted,
            $"Expected Accepted but received {returnResponse.StatusCode}: {await returnResponse.Content.ReadAsStringAsync()}");
        var accepted = await returnResponse.Content.ReadFromJsonAsync<SalesReturnAcceptance>();
        Assert.NotNull(accepted);
        Assert.Equal(5_950.2m, accepted.TotalAmount);

        Assert.Equal(FiscalDocumentStatusCodes.PendingGeneration,
            await ScalarStringAsync(
                "SELECT FiscalStatus FROM dbo.SalesReturns WHERE ReturnId=@DocumentId", returnId));
        Assert.Equal(FiscalDocumentTypeCodes.CreditNote,
            await ScalarStringAsync(
                "SELECT FiscalDocumentType FROM dbo.FiscalDocuments WHERE DocumentId=@DocumentId", returnId));

        var connections = new SqlServerConnectionFactory(
            new AuralySqlConnectionSource(fixture.ConnectionString));
        var ids = new TestIds();
        var generatedAt = DateTimeOffset.UtcNow.AddMinutes(5);
        var generator = CreateWorker(
            new SqlFiscalGenerationWorkStore(connections, ids),
            new FixedTimeProvider(generatedAt));
        Assert.True(await generator.ProcessAsync(fixture.BusinessId, returnId, "credit-generator"));
        Assert.False(await generator.ProcessAsync(fixture.BusinessId, returnId, "credit-generator"));
        Assert.Equal(returnRequest.ReturnedAt, await ScalarDateTimeOffsetAsync(
            "SELECT SignedAt FROM dbo.FiscalDocumentProcesses WHERE DocumentId=@DocumentId", returnId));

        var unsigned = await ArtifactAsync(returnId, FiscalArtifactTypeCodes.UnsignedXml);
        var xml = XDocument.Parse(Encoding.UTF8.GetString(unsigned));
        Assert.Equal("CreditNote", xml.Root!.Name.LocalName);
        var cude = xml.Root.Elements()
            .Single(element => element.Name.LocalName == "UUID").Value;
        Assert.Equal(96, cude.Length);
        Assert.Equal(cude, await ScalarStringAsync(
            "SELECT UniqueCode FROM dbo.FiscalDocuments WHERE DocumentId=@DocumentId", returnId));
        Assert.Contains(original.FiscalSnapshot!.FiscalNumber,
            xml.Descendants().Where(element => element.Name.LocalName == "ID")
                .Select(element => element.Value));
        Assert.Contains(original.FiscalSnapshot.Cufe,
            xml.Descendants().Where(element => element.Name.LocalName == "UUID")
                .Select(element => element.Value));
        Assert.Equal("2", xml.Descendants().Single(element =>
            element.Name.LocalName == "ProfileExecutionID").Value);
        Assert.Equal("91", xml.Descendants().Single(element =>
            element.Name.LocalName == "CreditNoteTypeCode").Value);
        XNamespace cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";
        XNamespace cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
        var totals = xml.Root.Element(cac + "LegalMonetaryTotal")!;
        Assert.Equal(5_950m, (decimal)totals.Element(cbc + "TaxInclusiveAmount")!);
        Assert.Equal(.2m, (decimal)totals.Element(cbc + "PayableRoundingAmount")!);
        Assert.Equal(5_950.2m, (decimal)totals.Element(cbc + "PayableAmount")!);
        Assert.Equal(valueOnly ? "3" : "1", xml.Descendants().Single(element =>
            element.Name.LocalName == "ResponseCode").Value);
        var creditReceipt = new DianInvoicePdfRenderer().ReadReceipt(
            await ArtifactAsync(returnId, FiscalArtifactTypeCodes.SignedXml));
        Assert.Equal(valueOnly ? 1m : .5m, Assert.Single(creditReceipt.Lines).Quantity);
        Assert.Equal(valueOnly ? 0 : 1, await ScalarIntAsync(
            "SELECT COUNT(*) FROM dbo.InventoryMovements WHERE DocumentId=@DocumentId", returnId));
        var rendered = new DianInvoicePdfRenderer().RenderHtml(creditReceipt);
        Assert.Contains(valueOnly ? "Descuento" : "Cantidad devuelta", rendered);
        Assert.Equal(2, await ScalarIntAsync(
            "SELECT COUNT(*) FROM dbo.FiscalArtifacts WHERE DocumentId=@DocumentId", returnId));

        var trackId = $"credit-track-{returnId:N}";
        var transport = new SequenceTransport(
            new DianSubmissionResult(
                DianSubmissionDisposition.Received, trackId, "Received", "Queued",
                null, Encoding.UTF8.GetBytes("received"), true),
            new DianSubmissionResult(
                DianSubmissionDisposition.Accepted, trackId, "2",
                "Set de prueba se encuentra Aceptado.",
                Encoding.UTF8.GetBytes("<ApplicationResponse />"),
                Encoding.UTF8.GetBytes("accepted"), true));
        var submitter = new FiscalSubmissionWorker(
            new SqlFiscalSubmissionWorkStore(connections, ids), transport, transport,
            new FiscalSubmissionPackageBuilder(),
            new FixedTimeProvider(generatedAt.AddSeconds(1)));
        Assert.True((await submitter.ProcessAsync(
            fixture.BusinessId, returnId, "credit-submitter")).WorkFound);
        var statusQuery = new FiscalSubmissionWorker(
            new SqlFiscalSubmissionWorkStore(connections, ids), transport, transport,
            new FiscalSubmissionPackageBuilder(),
            new FixedTimeProvider(generatedAt.AddSeconds(10)));
        Assert.True((await statusQuery.ProcessAsync(
            fixture.BusinessId, returnId, "credit-submitter")).WorkFound);
        Assert.False((await statusQuery.ProcessAsync(
            fixture.BusinessId, returnId, "credit-submitter")).WorkFound);

        Assert.Equal(FiscalDocumentStatusCodes.DianAccepted,
            await ScalarStringAsync(
                "SELECT FiscalStatus FROM dbo.FiscalDocuments WHERE DocumentId=@DocumentId", returnId));
        Assert.Equal(FiscalDocumentStatusCodes.DianAccepted,
            await ScalarStringAsync(
                "SELECT FiscalStatus FROM dbo.SalesReturns WHERE ReturnId=@DocumentId", returnId));
        Assert.Equal(2, await ScalarIntAsync(
            "SELECT COUNT(*) FROM dbo.FiscalTransmissionAttempts WHERE DocumentId=@DocumentId", returnId));
        Assert.Equal(1, await ScalarIntAsync(
            "SELECT COUNT(*) FROM dbo.FiscalTransmissionAttempts WHERE DocumentId=@DocumentId AND Operation='SendTestSetAsync'", returnId));
        Assert.Equal(1, await ScalarIntAsync(
            "SELECT COUNT(*) FROM dbo.FiscalTransmissionAttempts WHERE DocumentId=@DocumentId AND Operation='GetStatusZip' AND StatusCode='2'", returnId));
        Assert.Equal(1, await ScalarIntAsync(
            "SELECT COUNT(*) FROM dbo.FiscalArtifacts WHERE DocumentId=@DocumentId AND ArtifactType='SubmissionZip'", returnId));
        Assert.Equal(1, await ScalarIntAsync(
            "SELECT COUNT(*) FROM dbo.ServerOutboxMessages WHERE DocumentId=@DocumentId AND Type='FiscalDocument.DianAccepted'", returnId));
        Assert.Equal(1, await ScalarIntAsync("""
            SELECT COUNT(*) FROM dbo.FiscalDocuments fiscal
            JOIN dbo.TenantProvisioningOutboxMessages message
              ON message.MessageId=fiscal.DeliveryOutboxMessageId
            WHERE fiscal.DocumentId=@DocumentId
              AND message.Type=N'FiscalInvoiceDelivery' AND message.ProcessedAt IS NULL
            """, returnId));
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var recipient = new SqlCommand("""
                DECLARE @MessageId uniqueidentifier=(SELECT DeliveryOutboxMessageId
                  FROM dbo.FiscalDocuments WHERE DocumentId=@DocumentId);
                EXEC dbo.FiscalInvoiceDeliveryRecipientGet @DocumentId,@MessageId,@TenantId;
                """, connection);
            recipient.Parameters.AddWithValue("@DocumentId", returnId);
            recipient.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            await using var reader = await recipient.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("SalesReturn", reader.GetString(22));
            Assert.Equal((decimal)accepted.TotalAmount, reader.GetDecimal(5));
            Assert.True(((byte[])reader[6]).Length > 0);
            Assert.False(reader.IsDBNull(21));
            Assert.False(await reader.ReadAsync());
        }
        Assert.Equal(1, transport.SendCalls);
        Assert.Equal(1, transport.TestSetCalls);
        Assert.Equal(0, transport.ProductionCalls);
        Assert.Equal(1, transport.QueryCalls);

        using var fiscalUser = fixture.CreateAdminClient(FiscalPermissionCodes.DocumentsRead);
        using var documentResponse = await fiscalUser.GetAsync(
            $"/api/commerce/v1/fiscal/documents/{returnId}");
        Assert.Equal(HttpStatusCode.OK, documentResponse.StatusCode);
        var document = await documentResponse.Content.ReadFromJsonAsync<FiscalDocumentView>();
        Assert.NotNull(document);
        Assert.Equal("SalesReturn", document.SourceDocumentType);
        Assert.Equal(FiscalDocumentTypeCodes.CreditNote, document.FiscalDocumentType);
        Assert.Equal("CUDE", document.UniqueCodeType);
        Assert.Equal(cude, document.UniqueCode);
        Assert.Null(document.DeviceId);
        using var pageResponse = await fiscalUser.GetAsync(
            $"/api/commerce/v1/fiscal/documents?page=1&pageSize=10&uniqueCode={cude}");
        Assert.Equal(HttpStatusCode.OK, pageResponse.StatusCode);
        var page = await pageResponse.Content.ReadFromJsonAsync<FiscalDocumentPage>();
        Assert.NotNull(page);
        Assert.Contains(page.Items, item => item.DocumentId == returnId);
    }

    [Fact]
    public async Task Accepted_duplicate_creates_one_fiscal_only_credit_note_without_second_sale()
    {
        fixture.DrainDocumentSignals();
        var orderId = Guid.NewGuid();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var order = new SqlCommand("""
                INSERT dbo.Orders(OrderId,BusinessId,CostCenterId,OrdersWarehouseId,Status,
                  CustomerConfirmed,Subtotal,Total,CreatedAt)
                VALUES(@OrderId,@BusinessId,@BusinessId,@WarehouseId,2,1,10000,11900,SYSDATETIMEOFFSET());
                """, connection);
            order.Parameters.AddWithValue("@OrderId", orderId);
            order.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
            order.Parameters.AddWithValue("@WarehouseId", fixture.WarehouseId);
            Assert.Equal(1, await order.ExecuteNonQueryAsync());
        }
        var retained = WithUblSnapshot(fixture.CreateValidRequest(9130) with
        {
            DeviceId = Guid.Empty,
            SourceMode = SaleSourceModes.Online,
            SourceOrderId = orderId
        });
        var duplicate = WithUblSnapshot(fixture.CreateValidRequest(9131) with
        {
            DeviceId = Guid.Empty,
            SourceMode = SaleSourceModes.Online,
            SourceOrderId = orderId
        });
        await SeedAcceptedOnlineSaleAsync(retained, blocked: false);
        await SeedAcceptedOnlineSaleAsync(duplicate, blocked: true);
        Assert.Equal("Posted", await ScalarStringAsync("""
            SELECT Status FROM dbo.AccountingPostingJobs
            WHERE SourceDocumentId=@DocumentId AND SourceDocumentType=N'SalesInvoice'
            """, retained.DocumentId));
        Assert.Equal(0, await ScalarIntAsync(
            "SELECT COUNT(*) FROM dbo.SalesDocumentLines WHERE DocumentId=@DocumentId",
            duplicate.DocumentId));

        var originalDeliveryId = Guid.NewGuid();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var delivery = new SqlCommand("""
                INSERT dbo.TenantProvisioningOutboxMessages(
                  MessageId,TenantId,Type,Payload,OccurredAt,AvailableAt)
                VALUES(@MessageId,@TenantId,N'FiscalInvoiceDelivery',N'{}',
                  SYSDATETIMEOFFSET(),SYSDATETIMEOFFSET());
                UPDATE dbo.FiscalDocuments SET DeliveryOutboxMessageId=@MessageId,
                  DeliveryEmail=N'duplicate@auraly.test'
                WHERE DocumentId=@DocumentId;
                """, connection);
            delivery.Parameters.AddWithValue("@MessageId", originalDeliveryId);
            delivery.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            delivery.Parameters.AddWithValue("@DocumentId", duplicate.DocumentId);
            Assert.Equal(2, await delivery.ExecuteNonQueryAsync());
        }

        using (var denied = fixture.CreateAdminClient())
        using (var response = await denied.PostAsJsonAsync(
                   $"/api/commerce/v1/fiscal/documents/{duplicate.DocumentId}/correct-duplicate",
                   new { RetainedDocumentId = retained.DocumentId }))
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        using var admin = fixture.CreateAdminClient(FiscalPermissionCodes.Correct);
        var requestTime = System.Diagnostics.Stopwatch.StartNew();
        using var createdResponse = await admin.PostAsJsonAsync(
            $"/api/commerce/v1/fiscal/documents/{duplicate.DocumentId}/correct-duplicate",
            new { RetainedDocumentId = retained.DocumentId });
        requestTime.Stop();
        Assert.True(createdResponse.StatusCode == HttpStatusCode.OK,
            await createdResponse.Content.ReadAsStringAsync());
        Assert.True(requestTime.Elapsed < TimeSpan.FromSeconds(1),
            $"La creación fiscal tardó {requestTime.Elapsed.TotalMilliseconds:N0} ms.");
        var created = await createdResponse.Content
            .ReadFromJsonAsync<DuplicateFiscalCorrectionResult>();
        Assert.NotNull(created);
        Assert.True(created.Created);
        Assert.Equal(FiscalDocumentStatusCodes.PendingGeneration, created.FiscalStatus);
        var correctionId = created.CorrectionId;
        Assert.Equal(1, await ScalarIntAsync("""
            SELECT COUNT(*) FROM dbo.TenantProvisioningOutboxMessages
            WHERE MessageId=@DocumentId AND ProcessedAt IS NOT NULL
            """, originalDeliveryId));

        var connections = new SqlServerConnectionFactory(
            new AuralySqlConnectionSource(fixture.ConnectionString));
        var ids = new TestIds();
        var generatedAt = DateTimeOffset.UtcNow.AddMinutes(5);
        var generator = CreateWorker(new SqlFiscalGenerationWorkStore(connections, ids),
            new FixedTimeProvider(generatedAt));
        var generated = await generator.ProcessAsync(fixture.BusinessId, correctionId,
            "duplicate-generator");
        Assert.True(generated, await ScalarStringAsync("""
            SELECT CONCAT(Status,N': ',LastErrorMessage)
            FROM dbo.FiscalDocumentProcesses WHERE DocumentId=@DocumentId
            """, correctionId));
        Assert.False(await generator.ProcessAsync(fixture.BusinessId, correctionId, "duplicate-generator"));
        var xml = XDocument.Parse(Encoding.UTF8.GetString(
            await ArtifactAsync(correctionId, FiscalArtifactTypeCodes.UnsignedXml)));
        Assert.Equal("CreditNote", xml.Root!.Name.LocalName);
        Assert.Equal("2", xml.Descendants().Single(element =>
            element.Name.LocalName == "ResponseCode").Value);
        Assert.Contains(duplicate.FiscalSnapshot!.FiscalNumber,
            xml.Descendants().Where(element => element.Name.LocalName == "ID")
                .Select(element => element.Value));
        Assert.Contains(duplicate.FiscalSnapshot.Cufe,
            xml.Descendants().Where(element => element.Name.LocalName == "UUID")
                .Select(element => element.Value));
        var noteReceipt = new DianInvoicePdfRenderer().ReadReceipt(
            await ArtifactAsync(correctionId, FiscalArtifactTypeCodes.SignedXml));
        Assert.Equal(duplicate.Lines.Count, noteReceipt.Lines.Count);

        var transport = new SequenceTransport(
            new DianSubmissionResult(
                DianSubmissionDisposition.Received, "duplicate-track", "Received", "Queued",
                null, Encoding.UTF8.GetBytes("received"), true),
            new DianSubmissionResult(
                DianSubmissionDisposition.Accepted, "duplicate-track", "2",
                "Set de prueba se encuentra Aceptado.",
                Encoding.UTF8.GetBytes("<ApplicationResponse />"),
                Encoding.UTF8.GetBytes("accepted"), true));
        var submitter = new FiscalSubmissionWorker(
            new SqlFiscalSubmissionWorkStore(connections, ids), transport, transport,
            new FiscalSubmissionPackageBuilder(),
            new FixedTimeProvider(generatedAt.AddSeconds(1)));
        Assert.True((await submitter.ProcessAsync(
            fixture.BusinessId, correctionId, "duplicate-submitter")).WorkFound);
        var statusQuery = new FiscalSubmissionWorker(
            new SqlFiscalSubmissionWorkStore(connections, ids), transport, transport,
            new FiscalSubmissionPackageBuilder(),
            new FixedTimeProvider(generatedAt.AddSeconds(10)));
        Assert.True((await statusQuery.ProcessAsync(
            fixture.BusinessId, correctionId, "duplicate-submitter")).WorkFound);
        Assert.Equal(FiscalDocumentStatusCodes.DianAccepted,
            await ScalarStringAsync("""
                SELECT FiscalStatus FROM fiscal.FiscalSaleCorrections
                WHERE CorrectionId=@DocumentId
                """, correctionId));

        var noteDeliveryId = Guid.NewGuid();
        await using (var connection = new SqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using (var delivery = new SqlCommand("""
                INSERT dbo.TenantProvisioningOutboxMessages(
                  MessageId,TenantId,Type,Payload,OccurredAt,AvailableAt)
                VALUES(@MessageId,@TenantId,N'FiscalInvoiceDelivery',N'{}',
                  SYSDATETIMEOFFSET(),SYSDATETIMEOFFSET());
                UPDATE dbo.FiscalDocuments
                SET DeliveryOutboxMessageId=@MessageId,
                    DeliveryEmail=N'customer@auraly.test'
                WHERE DocumentId=@DocumentId;
                """, connection))
            {
                delivery.Parameters.AddWithValue("@MessageId", noteDeliveryId);
                delivery.Parameters.AddWithValue("@TenantId", fixture.TenantId);
                delivery.Parameters.AddWithValue("@DocumentId", correctionId);
                Assert.Equal(2, await delivery.ExecuteNonQueryAsync());
            }
            await using var recipient = new SqlCommand(
                "dbo.FiscalInvoiceDeliveryRecipientGet", connection)
            {
                CommandType = System.Data.CommandType.StoredProcedure
            };
            recipient.Parameters.AddWithValue("@DocumentId", correctionId);
            recipient.Parameters.AddWithValue("@MessageId", noteDeliveryId);
            recipient.Parameters.AddWithValue("@TenantId", fixture.TenantId);
            await using var reader = await recipient.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("FiscalSaleCorrection", reader.GetString(reader.GetOrdinal("DocumentType")));
            Assert.Equal(duplicate.CommercialSnapshot.PayableAmount,
                reader.GetDecimal(5));
            Assert.NotEmpty(reader.GetFieldValue<byte[]>(6));
            Assert.Contains(duplicate.FiscalSnapshot!.FiscalNumber,
                reader.GetString(reader.GetOrdinal("SnapshotJson")));
            Assert.False(await reader.ReadAsync());
        }

        using var replayResponse = await admin.PostAsJsonAsync(
            $"/api/commerce/v1/fiscal/documents/{duplicate.DocumentId}/correct-duplicate",
            new { RetainedDocumentId = retained.DocumentId });
        Assert.Equal(HttpStatusCode.OK, replayResponse.StatusCode);
        var replay = await replayResponse.Content
            .ReadFromJsonAsync<DuplicateFiscalCorrectionResult>();
        Assert.NotNull(replay);
        Assert.False(replay.Created);
        Assert.Equal(correctionId, replay.CorrectionId);
        Assert.Equal(1, await ScalarIntAsync(
            "SELECT COUNT(*) FROM fiscal.FiscalSaleCorrections WHERE OriginalDocumentId=@DocumentId",
            duplicate.DocumentId));
        Assert.Equal(1, await ScalarIntAsync(
            "SELECT COUNT(*) FROM dbo.FiscalTransmissionAttempts WHERE DocumentId=@DocumentId",
            duplicate.DocumentId));
        Assert.Equal(0, await ScalarIntAsync(
            "SELECT COUNT(*) FROM dbo.DocumentProcessingJobs WHERE DocumentId=@DocumentId",
            correctionId));
        Assert.Equal(0, await ScalarIntAsync(
            "SELECT COUNT(*) FROM dbo.InventoryMovements WHERE DocumentId=@DocumentId",
            correctionId));
        Assert.Equal(0, await ScalarIntAsync(
            "SELECT COUNT(*) FROM dbo.AccountingPostingJobs WHERE SourceDocumentId=@DocumentId",
            correctionId));
    }

    private async Task SeedAcceptedOnlineSaleAsync(PosSaleUploadRequest request, bool blocked)
    {
        using (var scope = fixture.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IPosSaleServerStore>();
            var verifier = scope.ServiceProvider.GetRequiredService<IFiscalSnapshotVerifier>();
            var verified = await verifier.VerifyAsync(request, CancellationToken.None);
            Assert.True(verified.IsVerified, verified.ConflictReason);
            var stored = await store.StoreReceptionAsync(
                new StorePosSaleReceptionCommand(
                    request, $"online:{request.DocumentId:N}",
                    PosSaleContractSerializer.Serialize(request),
                    PosSaleContractSerializer.Hash(request),
                    blocked ? verified with
                    {
                        IsVerified = false,
                        ConflictReason = "Defecto histórico simulado"
                    } : verified,
                    DateTimeOffset.UtcNow), CancellationToken.None);
            if (!blocked)
            {
                Assert.NotNull(stored.MovementId);
                await fixture.DocumentSignals.PublishAsync(new DocumentProcessingSignal(
                    stored.MovementId.Value, request.BusinessId, request.DocumentId,
                    PosSaleDocumentTypes.Invoice));
                Assert.Equal("Completed", await ScalarStringAsync(
                    "SELECT ProcessingStatus FROM dbo.SalesDocuments WHERE DocumentId=@DocumentId",
                    request.DocumentId));
            }
            else Assert.Equal("Blocked", stored.ProcessingStatus);
        }
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var accepted = new SqlCommand("""
            UPDATE dbo.FiscalSnapshots
            SET IntegrityStatus=N'FiscalVerified',VerifiedAt=SYSDATETIMEOFFSET(),ConflictReason=NULL
            WHERE DocumentId=@DocumentId;
            UPDATE dbo.SalesDocuments SET FiscalStatus=N'DianAccepted'
            WHERE DocumentId=@DocumentId;
            UPDATE dbo.FiscalDocuments SET FiscalStatus=N'DianAccepted'
            WHERE DocumentId=@DocumentId;
            UPDATE dbo.FiscalDocumentProcesses
            SET Status=N'DianAccepted',TrackId=@TrackId
            WHERE DocumentId=@DocumentId;
            INSERT dbo.FiscalTransmissionAttempts(
              FiscalTransmissionAttemptId,DocumentId,AttemptNumber,Operation,
              CorrelationId,TrackId,StartedAt,CompletedAt,Disposition,
              StatusCode,MayHaveReachedDian)
            VALUES(NEWID(),@DocumentId,1,N'SendBillSync',@CorrelationId,@TrackId,
              SYSDATETIMEOFFSET(),SYSDATETIMEOFFSET(),N'Accepted',N'00',1);
            """, connection);
        accepted.Parameters.AddWithValue("@DocumentId", request.DocumentId);
        accepted.Parameters.AddWithValue("@TrackId", request.FiscalSnapshot!.Cufe);
        accepted.Parameters.AddWithValue("@CorrelationId", $"test-{request.DocumentId:N}");
        Assert.Equal(5, await accepted.ExecuteNonQueryAsync());
    }

    private FiscalGenerationWorker CreateWorker(IFiscalGenerationWorkStore store, TimeProvider clock) =>
        new(store, new TestPin(), new DianInvoiceUblBuilder(),
            new DianSupportDocumentUblBuilder(), new DianCreditNoteUblBuilder(),
            new DianDebitNoteUblBuilder(), new DianSchemaValidator(),
            new DianPayrollXmlBuilder(), new DianPayrollSchemaValidator(),
            new TestSigner(), clock);

    private PosSaleUploadRequest WithUblSnapshot(PosSaleUploadRequest request)
    {
        var address = new PosSaleUblAddressContract("11001", "Bogotá", "Bogotá D.C.", "11", "CL 1 2 3");
        var supplier = new PosSaleUblPartyContract(ServerSliceFixture.SupplierTaxId, "0", "31", "1",
            "EMISOR HISTORICO", "EMISOR HISTORICO", "R-99-PN", "01", "IVA", address);
        var customer = new PosSaleUblPartyContract("222222222", "0", "13", "2",
            "CLIENTE HISTORICO", "CLIENTE HISTORICO", "R-99-PN", "ZZ", "No aplica", address);
        return request with
        {
            UblSnapshot = new PosSaleUblSnapshotContract(fixture.FiscalIssuerConfigurationId,
                "COP", "01", supplier, customer,
                new PosSaleUblAuthorizationContract(ServerSliceFixture.AuthorizationNumber,
                    new DateOnly(2026, 1, 1), new DateOnly(2028, 12, 31),
                    ServerSliceFixture.Prefix, 1, 20000),
                "auraly-test-software",
                [new PosSaleUblLineContract(1, "P-E2E", "999", "EA", "IVA", 19m)],
                "1", "10", DateOnly.FromDateTime(request.FiscalSnapshot!.IssuedAt.Date), null)
        };
    }

    private async Task ChangeMasterNamesAsync()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE dbo.Businesses SET Name=N'MAESTRO CAMBIADO' WHERE BusinessId=@BusinessId;
            UPDATE dbo.FiscalIssuerConfigurations SET LegalName=N'MAESTRO CAMBIADO',TradeName=N'MAESTRO CAMBIADO'
            WHERE FiscalIssuerConfigurationId=@ConfigurationId;
            """;
        command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        command.Parameters.AddWithValue("@ConfigurationId", fixture.FiscalIssuerConfigurationId);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<string> ScalarStringAsync(string sql, Guid documentId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@DocumentId", documentId);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private async Task<string> FiscalProcessStateAsync(Guid documentId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT CONCAT(N'Estado=',Status,N'; Código=',COALESCE(LastErrorCode,N'<null>'),
              N'; Error=',COALESCE(LastErrorMessage,N'<null>'))
            FROM dbo.FiscalDocumentProcesses WHERE DocumentId=@DocumentId;
            """;
        command.Parameters.AddWithValue("@DocumentId", documentId);
        return (string?)await command.ExecuteScalarAsync() ?? "No existe el proceso fiscal.";
    }

    private async Task<int> ScalarIntAsync(string sql, Guid documentId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@DocumentId", documentId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private async Task<DateTimeOffset> ScalarDateTimeOffsetAsync(string sql, Guid documentId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@DocumentId", documentId);
        return (DateTimeOffset)(await command.ExecuteScalarAsync())!;
    }

    private async Task<byte[]> ArtifactAsync(Guid documentId, string type)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Content FROM dbo.FiscalArtifacts WHERE DocumentId=@DocumentId AND ArtifactType=@Type";
        command.Parameters.AddWithValue("@DocumentId", documentId);
        command.Parameters.AddWithValue("@Type", type);
        return (byte[])(await command.ExecuteScalarAsync())!;
    }

    private async Task QuarantineOtherPendingFiscalWorkAsync(Guid documentId)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE dbo.FiscalDocumentProcesses
            SET Status='PermanentFailure',NextAttemptAt=NULL,LockedAt=NULL,LockedBy=NULL
            WHERE DocumentId<>@DocumentId
              AND Status IN ('PendingSubmission','PendingDianResult','RetryScheduled');
            """;
        command.Parameters.AddWithValue("@DocumentId", documentId);
        await command.ExecuteNonQueryAsync();
    }

    private sealed class TestIds : IAuralyIdGenerator
    {
        public Guid NewId() => Guid.NewGuid();
    }
    private sealed class TestPin : IFiscalSoftwarePinProvider
    {
        public Task<string> ResolveAsync(Guid businessId, string secretReference,
            CancellationToken cancellationToken) => Task.FromResult("test-pin");
    }
    private sealed class TestSigner : IFiscalXmlSigner
    {
        public Task<FiscalSigningResult> SignAsync(FiscalSigningRequest request,
            CancellationToken cancellationToken = default)
        {
            var hash=Convert.ToHexString(SHA256.HashData(request.UnsignedXml)).ToLowerInvariant();
            return Task.FromResult(new FiscalSigningResult(request.UnsignedXml,hash,"TEST",request.SigningTime));
        }
    }
    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {

        public override DateTimeOffset GetUtcNow() => now;
    }
    private sealed class SequenceTransport(params DianSubmissionResult[] results)
        : IDianHabilitationTransport, IDianProductionTransport
    {
        public Task<DianSubmissionResult> GetStatusAsync(
            DianSubmissionRequest request,
            CancellationToken cancellationToken = default)
        {
            QueryCalls++;
            Assert.False(string.IsNullOrWhiteSpace(request.TrackId));
            return Next();
        }

        private int index;
        public int SendCalls { get; private set; }
        public int TestSetCalls { get; private set; }
        public int ProductionCalls { get; private set; }
        public int QueryCalls { get; private set; }

        public Task<DianSubmissionResult> SubmitTestSetAsync(
            DianSubmissionRequest request,
            CancellationToken cancellationToken = default)
        {
            SendCalls++;
            TestSetCalls++;
            return Next();
        }

        public Task<DianSubmissionResult> GetStatusZipAsync(
            DianSubmissionRequest request,
            CancellationToken cancellationToken = default)
        {
            QueryCalls++;
            Assert.False(string.IsNullOrWhiteSpace(request.TrackId));
            return Next();
        }

        public Task<DianSubmissionResult> SubmitBillSyncAsync(
            DianSubmissionRequest request,
            CancellationToken cancellationToken = default)
        {
            SendCalls++;
            ProductionCalls++;
            return Next();
        }

        public Task<DianSubmissionResult> SubmitPayrollSyncAsync(
            DianSubmissionRequest request,
            CancellationToken cancellationToken = default)
        {
            SendCalls++;
            ProductionCalls++;
            return Next();
        }

        private Task<DianSubmissionResult> Next()
        {
            if (index >= results.Length)
                throw new InvalidOperationException("The deterministic DIAN response sequence is exhausted.");
            return Task.FromResult(results[index++]);
        }
    }

    private sealed class InventoryCheckpoint(
        string connectionString,
        Guid businessId,
        Guid warehouseId,
        Guid productId,
        decimal quantity,
        decimal averageCost,
        decimal inventoryValue,
        bool existed) : IAsyncDisposable
    {
        public static async Task<InventoryCheckpoint> CaptureAsync(
            string connectionString, Guid businessId, Guid warehouseId, Guid productId)
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT QuantityOnHand,AverageUnitCost,InventoryValue
                FROM dbo.InventoryBalances
                WHERE BusinessId=@BusinessId AND WarehouseId=@WarehouseId
                  AND ProductId=@ProductId;
                """;
            command.Parameters.AddWithValue("@BusinessId", businessId);
            command.Parameters.AddWithValue("@WarehouseId", warehouseId);
            command.Parameters.AddWithValue("@ProductId", productId);
            await using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
                return new InventoryCheckpoint(
                    connectionString, businessId, warehouseId, productId, 0m, 0m, 0m, false);
            return new InventoryCheckpoint(
                connectionString, businessId, warehouseId, productId,
                reader.GetDecimal(0), reader.GetDecimal(1), reader.GetDecimal(2), true);
        }

        public async ValueTask DisposeAsync()
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = existed
                ? """
                  UPDATE dbo.InventoryBalances
                  SET QuantityOnHand=@Quantity,AverageUnitCost=@AverageCost,
                       InventoryValue=@InventoryValue,OriginContextId=NULL,
                       OriginSnapshotSequence=NULL,UpdatedAt=SYSUTCDATETIME()
                  WHERE BusinessId=@BusinessId AND WarehouseId=@WarehouseId
                    AND ProductId=@ProductId;
                  """
                : """
                  DELETE dbo.InventoryBalances
                  WHERE BusinessId=@BusinessId AND WarehouseId=@WarehouseId
                    AND ProductId=@ProductId;
                  """;
            command.Parameters.AddWithValue("@Quantity", quantity);
            command.Parameters.AddWithValue("@AverageCost", averageCost);
            command.Parameters.AddWithValue("@InventoryValue", inventoryValue);
            command.Parameters.AddWithValue("@BusinessId", businessId);
            command.Parameters.AddWithValue("@WarehouseId", warehouseId);
            command.Parameters.AddWithValue("@ProductId", productId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
    }

}
