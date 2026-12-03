using Auraly.Platform.Infrastructure.Processing;
using Auraly.Infrastructure.Persistence;
using Auraly.Application.Fiscal;
using Microsoft.Azure.Functions.Worker;

namespace Auraly.Commerce.Worker;

public sealed class DocumentInitialSignalRecoveryFunction(
    ServiceBusDocumentProcessingPublisher publisher,
    SqlDispatchSettlementActivation dispatches,
    SqlFiscalGenerationWorkStore fiscalGeneration,
    FiscalProcessingCoordinator fiscal,
    TimeProvider time)
{
    [Function("RecoverDocumentInitialSignals")]
    public async Task RunAsync(
        [TimerTrigger("%DocumentInitialSignalRecoverySchedule%", UseMonitor = false)]
        TimerInfo timer,
        CancellationToken cancellationToken)
    {
        await publisher.RecoverInitialSignalsAsync(cancellationToken);
        await publisher.RecoverContinuationSignalsAsync(cancellationToken);
        await dispatches.RecoverAsync(cancellationToken);
        foreach (var signal in await fiscalGeneration.ClaimQuotaRecoverySignalsAsync(time.GetUtcNow(), cancellationToken))
            await fiscal.RequestGenerationAsync(signal.BusinessId, signal.DocumentId, cancellationToken);
    }
}
