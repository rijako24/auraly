using Auraly.BuildingBlocks.Domain.Identifiers;

namespace Auraly.Application.Sales;

public sealed record SalesReportingProcessingSignal(
    Guid SignalId,
    Guid BusinessId,
    Guid DocumentId,
    string DocumentType,
    long SourceVersion = 1);

public interface ISalesReportingProcessingSignalPublisher
{
    Task PublishAsync(
        SalesReportingProcessingSignal signal,
        CancellationToken cancellationToken = default);
}

public sealed class SalesReportingProcessingCoordinator(
    ISalesReportingProcessingSignalPublisher publisher,
    IAuralyIdGenerator ids)
{
    public Task RequestProjectionAsync(
        Guid businessId,
        Guid documentId,
        string documentType,
        CancellationToken cancellationToken = default,
        long sourceVersion = 1)
    {
        if (businessId == Guid.Empty || documentId == Guid.Empty ||
            sourceVersion <= 0 || !SalesReportingProcessingPolicy.Supports(documentType))
            throw new ArgumentException(
                "Se requieren una sede, un documento y un tipo de documento válido para proyectar.");

        return publisher.PublishAsync(
            new SalesReportingProcessingSignal(
                ids.NewId(), businessId, documentId, documentType.Trim(),sourceVersion),
            cancellationToken);
    }
}

public static class SalesReportingProcessingPolicy
{
    public static bool Supports(string? documentType) => SupportsCommercial(documentType) || IsPaymentCorrection(documentType);

    public static bool IsPaymentCorrection(string? documentType) =>
        documentType is "WorkSessionClosureReconciliation" or "DispatchCashDifference";

    public static bool SupportsCommercial(string? documentType) =>
        documentType is "SalesInvoice" or "SalesReceipt" or "SalesReturn" or
            "GoodsReceipt" or "GoodsReceiptCostRevision" or "PurchaseReturn" or "ServiceInvoice";
}
