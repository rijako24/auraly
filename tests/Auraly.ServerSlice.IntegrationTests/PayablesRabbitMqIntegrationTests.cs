using System.Net;
using System.Net.Http.Json;
using Auraly.Api;
using Auraly.Application.Fiscal;
using Auraly.Commerce.Accounting.Application;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.Contracts.Payables;
using Auraly.Contracts.Purchasing;
using Auraly.Application.Sales;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;

namespace Auraly.ServerSlice.IntegrationTests;

[Collection(ServerSliceCollection.Name)]
public sealed class PayablesRabbitMqIntegrationTests(ServerSliceFixture fixture)
{
    [Fact]
    public async Task Real_broker_replays_a_supplier_payment_through_the_accounting_queue_once()
    {
        var rabbitConnection = Environment.GetEnvironmentVariable("AURALY_TEST_RABBITMQ");
        if (string.IsNullOrWhiteSpace(rabbitConnection))
        {
            Assert.False(
                string.Equals(Environment.GetEnvironmentVariable("AURALY_REQUIRE_RABBITMQ_TEST"),
                    "1", StringComparison.Ordinal),
                "AURALY_TEST_RABBITMQ is required for the explicit RabbitMQ E2E run.");
            return;
        }

        var suffix = Guid.NewGuid().ToString("N");
        var documentQueue = $"auraly-tests-payables-{suffix}";
        var fiscalQueue = $"auraly-tests-payables-fiscal-{suffix}";
        var accountingQueue = $"auraly-tests-payables-accounting-{suffix}";
        var options = new RabbitMqProcessingOptions(
            rabbitConnection, documentQueue, fiscalQueue, accountingQueue,
            $"auraly-tests-payables-reporting-{suffix}");
        await using var connection = new RabbitMqProcessingConnection(options);
        await using var transport = new RabbitMqProcessingTransport(
            connection, options, TimeProvider.System);
        using var service = new RabbitMqDocumentProcessingHostedService(
            connection,
            transport,
            options,
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<RabbitMqDocumentProcessingHostedService>.Instance);
        using var accountingService = new RabbitMqAccountingProcessingHostedService(
            connection, transport, options,
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<RabbitMqAccountingProcessingHostedService>.Instance);

        fixture.PauseDocumentProcessing();
        try
        {
            using var client = fixture.CreateAdminClient(
                PurchasingPermissionCodes.CreateGoodsReceipts,
                PurchasingPermissionCodes.ConfirmGoodsReceipts,
                PayablesPermissionCodes.Read,
                PayablesPermissionCodes.RegisterPayment);
            var receivedAt = DateTimeOffset.UtcNow;
            var receipt = new ConfirmGoodsReceiptRequest(
                Guid.NewGuid(), fixture.BusinessId, fixture.WarehouseId,
                fixture.SupplierId, $"PAY-RABBIT-{Guid.NewGuid():N}",
                receivedAt.AddDays(-1), receivedAt, true, receivedAt.AddDays(29),
                "COP", "Obligacion para pago por RabbitMQ",
                [new GoodsReceiptLineRequest(
                    1, fixture.ProductId, "Producto de cartera RabbitMQ", 1m,
                    5_000m, 0m, "00", 0m,
                    PurchasingTaxTreatments.NotApplicable)], CostCenterId: fixture.BusinessId);
            await ConfirmReceiptAsync(client, receipt);
            var receiptSignal = Assert.Single(fixture.DrainDocumentSignals());
            await transport.PublishAsync(receiptSignal);
            await service.StartAsync(CancellationToken.None);
            await WaitUntilAsync(async () =>
                await ReadScalarAsync<string>(
                    "SELECT Status FROM dbo.GoodsReceipts WHERE GoodsReceiptId=@Id",
                    receipt.DocumentId) == "Processed");

            var payableId = await ReadScalarAsync<Guid>(
                "SELECT PayableId FROM dbo.Payables WHERE SourceDocumentId=@Id",
                receipt.DocumentId);
            await SeedPaymentSeriesAsync();
            var payment = new ConfirmSupplierPaymentRequest(
                Guid.NewGuid(), fixture.BusinessId, fixture.SupplierId,
                receivedAt.AddHours(1), "COP", "Pago procesado por el broker real",
                [new SupplierPaymentAllocationRequest(payableId, 2_000m)],
                [new SupplierPaymentTenderRequest(SupplierPaymentMethods.Cash,2_000m,2_000m,Reference:"RABBIT-CASH")], CostCenterId: fixture.BusinessId);
            await ConfirmPaymentAsync(client, payment);
            Assert.Empty(fixture.DrainDocumentSignals());
            await WaitUntilAsync(async () =>
                await ReadScalarAsync<string>(
                    "SELECT Status FROM dbo.SupplierPayments WHERE PaymentId=@Id",
                    payment.PaymentId) == "Processed");

            var paymentSignal = new AccountingProcessingSignal(
                Guid.NewGuid(), fixture.BusinessId, payment.PaymentId, PayablesDocumentTypes.Payment);
            await accountingService.StartAsync(CancellationToken.None);
            await transport.PublishAsync(paymentSignal);
            await WaitUntilAsync(async () =>
                await QueueCountAsync(connection, accountingQueue) == 0);

            Assert.Equal(3_000m, await ReadScalarAsync<decimal>(
                "SELECT OutstandingAmount FROM dbo.Payables WHERE PayableId=@Id",
                payableId));
            Assert.Equal(1, await CountAsync(
                "PayableTransactions", "SourceDocumentId", payment.PaymentId));
            Assert.Equal(1, await CountAsync(
                "SupplierPaymentApplications", "PaymentId", payment.PaymentId));

            await transport.PublishAsync(paymentSignal);
            await WaitUntilAsync(async () =>
                await QueueCountAsync(connection, accountingQueue) == 0);
            Assert.Equal(3_000m, await ReadScalarAsync<decimal>(
                "SELECT OutstandingAmount FROM dbo.Payables WHERE PayableId=@Id",
                payableId));
            Assert.Equal(1, await CountAsync(
                "PayableTransactions", "SourceDocumentId", payment.PaymentId));
        }
        finally
        {
            fixture.ResumeDocumentProcessing();
            fixture.DrainDocumentSignals();
            try
            {
                await accountingService.StopAsync(CancellationToken.None);
                await service.StopAsync(CancellationToken.None);
            }
            finally
            {
                await DeleteQueuesAsync(connection, documentQueue, fiscalQueue, accountingQueue);
            }
        }
    }

    private static async Task ConfirmReceiptAsync(
        HttpClient client, ConfirmGoodsReceiptRequest request)
    {
        using var message = new HttpRequestMessage(
            HttpMethod.Post, "/api/commerce/v1/goods-receipts/confirm")
        { Content = JsonContent.Create(request) };
        message.Headers.Add("Idempotency-Key", $"rabbit-receipt-{request.DocumentId:N}");
        using var response = await client.SendAsync(message);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    private static async Task ConfirmPaymentAsync(
        HttpClient client, ConfirmSupplierPaymentRequest request)
    {
        using var message = new HttpRequestMessage(
            HttpMethod.Post, "/api/commerce/v1/payable-payments/confirm")
        { Content = JsonContent.Create(request) };
        message.Headers.Add("Idempotency-Key", $"rabbit-payment-{request.PaymentId:N}");
        using var response = await client.SendAsync(message);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    private async Task SeedPaymentSeriesAsync()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            IF NOT EXISTS(
                SELECT 1 FROM dbo.DocumentSeries
                WHERE BusinessId=@BusinessId AND DocumentType=N'PayablePayment'
                  AND DeviceId IS NULL AND IsActive=1)
              INSERT dbo.DocumentSeries
                (DocumentSeriesId,BusinessId,DeviceId,DocumentType,Prefix,SeriesCode,
                 Padding,RangeStart,RangeEnd,IsOfflineCapable,IsActive,CreatedAt)
              VALUES(NEWID(),@BusinessId,NULL,N'PayablePayment',N'PGP',N'00',
                 8,1,99999999,0,1,SYSDATETIMEOFFSET());
            """;
        command.Parameters.AddWithValue("@BusinessId", fixture.BusinessId);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<T> ReadScalarAsync<T>(string sql, Guid id)
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddWithValue("@Id", id);
        return (T)Convert.ChangeType(
            await command.ExecuteScalarAsync()
            ?? throw new InvalidOperationException("Expected persisted test evidence."),
            typeof(T));
    }

    private async Task<int> CountAsync(string table, string column, Guid id)
    {
        Assert.Contains($"{table}:{column}", new[]
        {
            "PayableTransactions:SourceDocumentId",
            "SupplierPaymentApplications:PaymentId"
        });
        return await ReadScalarAsync<int>(
            $"SELECT COUNT(*) FROM dbo.[{table}] WHERE [{column}]=@Id", id);
    }

    private static async Task<uint> QueueCountAsync(
        RabbitMqProcessingConnection connection, string queue)
    {
        await using var channel = await connection.CreateChannelAsync(false, default);
        return (await channel.QueueDeclarePassiveAsync(queue)).MessageCount;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!await condition())
            await Task.Delay(100, cancellation.Token);
    }

    private static async Task DeleteQueuesAsync(
        RabbitMqProcessingConnection connection, params string[] mainQueues)
    {
        await using var channel = await connection.CreateChannelAsync(false, default);
        foreach (var main in mainQueues)
        {
            foreach (var queue in new[] { main, $"{main}.dead" })
                await channel.QueueDeleteAsync(
                    queue, ifUnused: false, ifEmpty: false, noWait: false);
        }
    }
}
