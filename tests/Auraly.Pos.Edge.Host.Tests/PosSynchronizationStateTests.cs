using Auraly.Pos.Edge.Host;
using Auraly.Pos.Edge.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Auraly.Pos.Edge.Host.Tests;

public sealed class PosSynchronizationStateTests
{
    [Fact]
    public async Task Retrying_an_interrupted_channel_wakes_the_existing_connection_loop()
    {
        var signal = new PosSynchronizationSignal();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        signal.OnConnectivityAvailable(pushConnected: false);
        await signal.WaitForPushReconnectAsync(deadline.Token);
        Assert.Equal(PosSynchronizationTrigger.LocalOutbox | PosSynchronizationTrigger.ConnectionRestored,
            await signal.ReadAsync(deadline.Token));

        signal.OnConnectivityAvailable(pushConnected: true);
        Assert.Equal(PosSynchronizationTrigger.All | PosSynchronizationTrigger.ConnectionRestored,
            await signal.ReadAsync(deadline.Token));

        signal.OnConnectivityAvailable(pushConnected: true, manual: true);
        Assert.Equal(PosSynchronizationTrigger.All | PosSynchronizationTrigger.ConnectionRestored | PosSynchronizationTrigger.Manual,
            await signal.ReadAsync(deadline.Token));
    }

    [Fact]
    public async Task Recovering_connectivity_makes_offline_sales_due_without_releasing_server_backoff()
    {
        var connectionString = $"Data Source=outbox-{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await PosUnifiedOutboxSchema.EnsureCreatedAsync(connectionString);
        var dispatcher = new PosUnifiedOutboxDispatcher(connectionString, TimeProvider.System);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Outbox(MessageId,LocalSequence,DocumentId,WorkSessionId,Type,Payload,Status,CreatedAt,NextAttemptAt,LastError)
            VALUES('first',1,'sale-1','session-1','sale','{}','RetryScheduled',$now,$retry,$transport),
                  ('second',2,'sale-2','session-2','sale','{}','RetryScheduled',$now,$retry,'Server returned HTTP 429.');
            """;
        var now = DateTimeOffset.UtcNow;
        command.Parameters.AddWithValue("$now", now.ToString("O"));
        command.Parameters.AddWithValue("$retry", now.AddMinutes(5).ToString("O"));
        command.Parameters.AddWithValue("$transport", HttpPosSaleUploadClient.ConnectionRetryReason);
        await command.ExecuteNonQueryAsync();

        Assert.Null(await dispatcher.NextAsync());
        await dispatcher.RetryAfterConnectionRestoredAsync(CancellationToken.None);
        Assert.Equal(PosUnifiedOutboxRoute.Sale, await dispatcher.NextAsync());
        command.CommandText = "SELECT NextAttemptAt FROM Outbox WHERE MessageId='second';";
        Assert.Equal(now.AddMinutes(5).ToString("O"), await command.ExecuteScalarAsync());
    }

    [Fact]
    public void Approval_push_wakes_the_local_cashier()
    {
        var state = new PosUiStateSignal();
        var synchronization = new PosSynchronizationSignal();
        var (subscriptionId, reader) = state.Subscribe();

        PosWebPubSubConnection.RouteBusinessInvalidation(
            Auraly.BuildingBlocks.Application.Synchronization.PosSynchronizationStreams.Approvals,
            synchronization, state);

        Assert.True(reader.TryRead(out var notification));
        Assert.Equal("state", notification);
        state.Unsubscribe(subscriptionId);
    }

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(1, true, true)]
    [InlineData(2, false, true)]
    [InlineData(5, true, true)]
    public void A_subscription_after_a_read_started_rechecks_the_durable_cursors(
        int connectionNumber,
        bool catchUpStarted,
        bool expected)
    {
        Assert.Equal(
            expected,
            PosSynchronizationConnectionPolicy.RequiresCatchUp(connectionNumber, catchUpStarted));
    }

    [Fact]
    public void Failed_stage_explains_manual_retry_and_clears_when_user_retries()
    {
        var state = new PosSynchronizationState();

        state.Begin();
        state.StageStarted("usuarios y permisos");
        Assert.Contains("usuarios y permisos", state.Current.ActiveStages);

        state.StageFailed(
            "usuarios y permisos",
            "No fue posible preparar usuarios y permisos. Pulsa Reintentar.");
        state.Failed();
        Assert.True(state.Current.LastAttemptFailed);
        Assert.Equal("usuarios y permisos", state.Current.FailedStage);
        Assert.Contains("Pulsa Reintentar", state.Current.LastError);

        state.Begin();
        Assert.Null(state.Current.FailedStage);
        Assert.Null(state.Current.LastError);
        state.StageStarted("usuarios y permisos");
        state.StageSucceeded("usuarios y permisos");
        state.Succeeded();

        Assert.False(state.Current.LastAttemptFailed);
        Assert.Null(state.Current.FailedStage);
        Assert.Null(state.Current.LastError);
    }

    [Fact]
    public void Operational_work_does_not_hide_a_paused_preparation_failure()
    {
        var state = new PosSynchronizationState();
        state.Begin();
        state.StageFailed("catálogo", "La descarga falló. Pulsa Reintentar.");
        state.Failed();

        state.Begin(preserveFailure: true);
        state.StageStarted("subida de documentos");
        state.StageSucceeded("subida de documentos");
        state.Succeeded(preserveFailure: true);

        Assert.True(state.Current.LastAttemptFailed);
        Assert.Equal("catálogo", state.Current.FailedStage);
        Assert.Equal("La descarga falló. Pulsa Reintentar.", state.Current.LastError);
        Assert.Empty(state.Current.ActiveStages);
    }
}
