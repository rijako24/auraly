using System.Data;
using System.Text.Json;
using Auraly.Contracts.Sales;
using Microsoft.EntityFrameworkCore;

namespace Auraly.Pos.Edge.Infrastructure;

public sealed record PosOrderInvoiceAttempt(Guid Id, string IdempotencyKey, string Request, bool Created);

public sealed record PosAcceptedOrderSale(
    PosSaleUploadRequest Sale, string OrderNumber, string? FiscalStatus);

public sealed partial class PosEdgeSaleStore
{
    private sealed record PendingOrderInvoice(string IdempotencyKey, string Request);

    public async Task<PosOrderInvoiceAttempt?> PrepareOrderInvoiceAsync(
        Guid workSessionId, string? idempotencyKey, string? request, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var context = new PosEdgeDbContext(_options);
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);
        var markers = await context.Outbox.AsNoTracking()
            .Where(row => row.WorkSessionId == workSessionId &&
                (row.Type == PosOutboxMessageTypes.OrderInvoiceConfirmation ||
                 row.Type == PosOutboxMessageTypes.WorkSessionClosure))
            .ToArrayAsync(cancellationToken);
        if (markers.Any(row => row.Type == PosOutboxMessageTypes.WorkSessionClosure))
            throw new InvalidOperationException("La sesión de esta caja ya está cerrada.");

        var existing = markers.SingleOrDefault();
        if (existing is not null)
        {
            var pending = JsonSerializer.Deserialize<PendingOrderInvoice>(existing.Payload)
                ?? throw new InvalidDataException("La facturación pendiente no conserva su solicitud.");
            if (request is not null && !string.Equals(request, pending.Request, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "Hay un pedido pendiente de confirmar en este turno. Reintenta con los mismos datos.");
            await transaction.CommitAsync(cancellationToken);
            return new(existing.MessageId, pending.IdempotencyKey, pending.Request, false);
        }
        if (request is null || idempotencyKey is null) return null;

        var operationId = Guid.NewGuid();
        context.Outbox.Add(new PosOutboxRow
        {
            MessageId = operationId,
            DocumentId = operationId,
            WorkSessionId = workSessionId,
            Type = PosOutboxMessageTypes.OrderInvoiceConfirmation,
            Payload = JsonSerializer.Serialize(new PendingOrderInvoice(idempotencyKey, request)),
            Status = PosOutboxStatus.AwaitingConfirmation,
            CreatedAt = now
        });
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(operationId, idempotencyKey, request, true);
    }

    public async Task<bool> HasPendingOrderInvoiceAsync(
        Guid workSessionId, CancellationToken cancellationToken)
    {
        await using var context = new PosEdgeDbContext(_options);
        return await context.Outbox.AsNoTracking().AnyAsync(row =>
            row.WorkSessionId == workSessionId && row.Type == PosOutboxMessageTypes.OrderInvoiceConfirmation,
            cancellationToken);
    }

    public async Task FinishOrderInvoiceAsync(
        Guid workSessionId, Guid attemptId, IReadOnlyList<PosAcceptedOrderSale> accepted,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var context = new PosEdgeDbContext(_options);
        await using var transaction = await context.Database.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);
        var marker = await context.Outbox.SingleAsync(row =>
            row.MessageId == attemptId && row.WorkSessionId == workSessionId &&
            row.Type == PosOutboxMessageTypes.OrderInvoiceConfirmation, cancellationToken);
        if (accepted.Count > 0)
        {
            var ids = accepted.Select(item => item.Sale.DocumentId).Distinct().ToArray();
            if (ids.Length != accepted.Count)
                throw new InvalidDataException("La confirmación repitió un identificador de factura.");

            var existing = await (
                from sale in context.IssuedSales.AsNoTracking()
                join outbox in context.Outbox.AsNoTracking() on sale.DocumentId equals outbox.DocumentId
                where ids.Contains(sale.DocumentId)
                select new { sale.DocumentId, sale.FiscalSnapshotJson, outbox.WorkSessionId }
            ).ToDictionaryAsync(row => row.DocumentId, cancellationToken);
            foreach (var item in accepted)
            {
                var document = item.Sale;
                var snapshot = PosSaleContractSerializer.Serialize(document);
                if (existing.TryGetValue(document.DocumentId, out var previous))
                {
                    if (previous.WorkSessionId != workSessionId || previous.FiscalSnapshotJson != snapshot)
                        throw new InvalidDataException("La factura confirmada difiere de la guardada en esta caja.");
                    continue;
                }

                context.IssuedSales.Add(new IssuedSaleRow
                {
                    DocumentId = document.DocumentId,
                    DocumentNumber = document.DocumentNumber.FullNumber,
                    FiscalNumber = document.FiscalSnapshot?.FiscalNumber ?? string.Empty,
                    Cufe = document.FiscalSnapshot?.Cufe ?? string.Empty,
                    Total = document.CommercialSnapshot.PayableAmount,
                    IssuedAt = document.CommercialSnapshot.IssuedAt,
                    FiscalSnapshotJson = snapshot,
                    SourceOrderNumber = item.OrderNumber,
                    RemoteFiscalStatus = item.FiscalStatus ?? PosSaleRemoteStatuses.CommercialAccepted,
                    RemoteFiscalUpdatedAt = now
                });
                context.Outbox.Add(new PosOutboxRow
                {
                    MessageId = Guid.NewGuid(),
                    DocumentId = document.DocumentId,
                    WorkSessionId = workSessionId,
                    Type = document.FiscalSnapshot is null ? "sales.receipt.confirmed" : "sales.invoice.confirmed",
                    Payload = snapshot,
                    Status = PosOutboxStatus.Uploaded,
                    CreatedAt = document.CommercialSnapshot.IssuedAt,
                    UploadedAt = now
                });
            }
        }

        context.Outbox.Remove(marker);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }
}
