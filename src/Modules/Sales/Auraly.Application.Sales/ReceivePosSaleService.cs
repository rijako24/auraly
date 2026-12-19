using Auraly.BuildingBlocks.Domain.Payments;
using System.Security.Cryptography;
using Auraly.Application.DocumentProcessing;
using Auraly.BuildingBlocks.Domain.Documents;
using Auraly.Contracts.Authorization;
using Auraly.Contracts.Fiscal;
using Auraly.Contracts.Sales;

namespace Auraly.Application.Sales;

public sealed record PosDeviceIdentity(
    Guid DeviceId,
    Guid TenantId);

public sealed record PosSaleContextValidation(bool IsValid, string? Reason)
{
    public static PosSaleContextValidation Valid() => new(true, null);
    public static PosSaleContextValidation Invalid(string reason) => new(false, reason);
}

public sealed record StoredPosSale(
    Guid DocumentId,
    Guid? MovementId,
    Guid TenantId,
    string IdempotencyKey,
    byte[] PayloadHash,
    string? FiscalStatus,
    string ProcessingStatus,
    string? CufeReceived,
    string? CufeCalculated,
    Guid? ReceiptId,
    DateTimeOffset ReceivedAt,
    DateTimeOffset? ProcessedAt,
    string? Detail);

public sealed record StorePosSaleReceptionCommand(
    PosSaleUploadRequest Request,
    string IdempotencyKey,
    string SnapshotJson,
    byte[] PayloadHash,
    FiscalSnapshotVerificationResult Verification,
    DateTimeOffset ReceivedAt);

public sealed record StoredFiscalIntegrityConflict(
    string IdempotencyKey,
    string SnapshotJson);

public sealed record StoredAcceptedBlockedSale(
    string IdempotencyKey,
    string SnapshotJson);

public sealed record AcceptedOnlineSaleRecovery(
    Guid DocumentId,
    string ProcessingStatus,
    bool Enqueued);

public interface IPosSaleServerStore
{
    Task<PosSaleContextValidation> ValidateContextAsync(
        PosSaleUploadRequest request,
        CancellationToken cancellationToken);

    Task<StoredPosSale?> FindAsync(
        Guid businessId,
        Guid documentId,
        string idempotencyKey,
        CancellationToken cancellationToken);

    Task<StoredPosSale> StoreReceptionAsync(
        StorePosSaleReceptionCommand command,
        CancellationToken cancellationToken);

    Task<StoredPosSale> RecoverFiscalIntegrityConflictAsync(
        StorePosSaleReceptionCommand command,
        CancellationToken cancellationToken);

    Task<StoredFiscalIntegrityConflict?> LoadFiscalIntegrityConflictAsync(
        Guid businessId,
        Guid documentId,
        CancellationToken cancellationToken);

    Task<StoredAcceptedBlockedSale?> LoadAcceptedBlockedSaleAsync(
        Guid businessId,
        Guid documentId,
        CancellationToken cancellationToken);

    Task<(StoredPosSale Sale, bool Enqueued)> RecoverAcceptedBlockedSaleAsync(
        StorePosSaleReceptionCommand command,
        CancellationToken cancellationToken);
}

public interface IPosSaleCustomerResolver
{
    Task<Guid?> ResolveForBusinessAsync(
        Guid tenantId,
        Guid businessId,
        Guid sourceCustomerId,
        Guid actorId,
        DateTimeOffset now,
        CancellationToken ct);
}

public sealed class PosSaleForbiddenException(string message) : Exception(message);
public sealed class PosSaleInvalidException(string message) : Exception(message);
public sealed class PosSaleIdempotencyConflictException(string message) : Exception(message);
public sealed class PosSaleProcessingBusyException(string message) : Exception(message);

public sealed class ReceivePosSaleService(
    IPosSaleServerStore store,
    IPosSaleCustomerResolver customers,
    IFiscalSnapshotVerifier fiscalVerifier,
    IDocumentProcessingSignalPublisher signalPublisher,
    TimeProvider timeProvider)
{
    public async Task<PosSaleUploadResponse> ReceiveAsync(
        PosDeviceIdentity device,
        string idempotencyKey,
        PosSaleUploadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(request);
        ValidateIdempotencyKey(idempotencyKey);
        if (!string.Equals(
                request.SourceMode,
                SaleSourceModes.PosEdge,
                StringComparison.Ordinal))
            throw new PosSaleInvalidException(
                "Esta recepción de ventas solo admite documentos de una caja instalada.");
        if (HasRestaurantMetadata(request))
            throw new PosSaleInvalidException(
                "Los datos de mesa solo pueden proceder de una cuenta preparada en el servidor.");
        DemandDeviceContext(device, request);
        if (request.CustomerId is Guid sourceCustomerId)
        {
            request = request with
            {
                CustomerId = await customers.ResolveForBusinessAsync(
                    request.TenantId,
                    request.BusinessId,
                    sourceCustomerId,
                    device.DeviceId,
                    timeProvider.GetUtcNow(),
                    cancellationToken)
            };
        }
        return await ReceiveCoreAsync(
            idempotencyKey, request, validateDeviceContext: true,
            lookupExisting: true, cancellationToken);
    }

    public async Task<PosSaleUploadResponse> ReceiveOnlineAsync(
        OnlineSalesUserIdentity user,
        string idempotencyKey,
        PosSaleUploadRequest request,
        CancellationToken cancellationToken = default)
    {
        ValidateOnlineRequest(user, idempotencyKey, request);
        if (HasRestaurantMetadata(request))
            throw new PosSaleInvalidException(
                "Los datos de mesa solo pueden proceder de una cuenta preparada en el servidor.");
        return await ReceiveCoreAsync(
            idempotencyKey, request, validateDeviceContext: false,
            lookupExisting: true, cancellationToken);
    }

    public async Task<PosSaleUploadResponse> ReceivePreparedOnlineAsync(
        OnlineSalesUserIdentity user,
        string idempotencyKey,
        PosSaleUploadRequest request,
        bool isCheckoutReplay,
        CancellationToken cancellationToken = default)
    {
        ValidateOnlineRequest(user, idempotencyKey, request);
        return await ReceiveCoreAsync(
            idempotencyKey, request, validateDeviceContext: false,
            lookupExisting: isCheckoutReplay, cancellationToken);
    }

    public async Task<bool> RecoverStoredFiscalIntegrityConflictAsync(
        Guid businessId,
        Guid documentId,
        CancellationToken cancellationToken = default)
    {
        var conflict = await store.LoadFiscalIntegrityConflictAsync(
            businessId, documentId, cancellationToken);
        if (conflict is null) return false;

        PosSaleUploadRequest request;
        try
        {
            request = PosSaleContractSerializer.Deserialize(conflict.SnapshotJson);
        }
        catch (Exception exception) when (exception is ArgumentException or System.Text.Json.JsonException)
        {
            throw new PosSaleInvalidException(
                $"No se puede recuperar la información fiscal guardada: {exception.Message}");
        }

        if (request.BusinessId != businessId || request.DocumentId != documentId)
            throw new PosSaleInvalidException(
                "The stored fiscal snapshot differs from the requested document context.");

        var response = await ReceiveCoreAsync(
            conflict.IdempotencyKey,
            request,
            validateDeviceContext: RequiresDeviceContext(request),
            lookupExisting: true,
            cancellationToken);
        return response.Status != PosSaleRemoteStatuses.FiscalIntegrityConflict;
    }

    public async Task<AcceptedOnlineSaleRecovery?> RecoverAcceptedBlockedOnlineSaleAsync(
        Guid businessId,
        Guid documentId,
        CancellationToken cancellationToken = default)
    {
        var blocked = await store.LoadAcceptedBlockedSaleAsync(
            businessId, documentId, cancellationToken);
        if (blocked is null) return null;

        PosSaleUploadRequest request;
        try
        {
            request = PosSaleContractSerializer.Deserialize(blocked.SnapshotJson);
        }
        catch (Exception exception) when (exception is ArgumentException or System.Text.Json.JsonException)
        {
            throw new PosSaleInvalidException(
                $"El snapshot de la factura aceptada no se puede recuperar: {exception.Message}");
        }

        if (request.BusinessId != businessId || request.DocumentId != documentId ||
            request.SourceMode != SaleSourceModes.Online ||
            request.CommercialSnapshot.DocumentType != PosSaleDocumentTypes.Invoice ||
            request.FiscalSnapshot is null)
            throw new PosSaleInvalidException(
                "La factura aceptada no corresponde a una venta electrónica en línea.");

        var verification = await fiscalVerifier.VerifyAsync(request, cancellationToken);
        if (!verification.IsVerified)
            throw new PosSaleInvalidException(
                $"El snapshot de la factura aceptada no supera la validación fiscal: {verification.ConflictReason}");

        var recovered = await store.RecoverAcceptedBlockedSaleAsync(
            new StorePosSaleReceptionCommand(
                request, blocked.IdempotencyKey, blocked.SnapshotJson,
                PosSaleContractSerializer.Hash(request), verification,
                timeProvider.GetUtcNow()), cancellationToken);
        if (recovered.Sale.ProcessingStatus == "Completed")
            return new(documentId, recovered.Sale.ProcessingStatus, false);
        if (recovered.Sale.MovementId is null)
            throw new InvalidOperationException(
                "La factura aceptada no tiene trabajo comercial para procesar.");

        // The job is durable even when publishing the first signal fails. A replay
        // may wake that same pending job without creating another commercial effect.
        await signalPublisher.PublishAsync(
            new DocumentProcessingSignal(recovered.Sale.MovementId.Value,
                businessId, documentId, PosSaleDocumentTypes.Invoice,
                EconomicEffectsEnabled: true), cancellationToken);
        return new(documentId, recovered.Sale.ProcessingStatus, recovered.Enqueued);
    }

    private static bool RequiresDeviceContext(PosSaleUploadRequest request) =>
        request.SourceMode switch
        {
            SaleSourceModes.PosEdge => true,
            SaleSourceModes.Online when request.DeviceId == Guid.Empty => false,
            SaleSourceModes.Online => throw new PosSaleInvalidException(
                "Una recuperación fiscal en línea no puede asociarse a un dispositivo de caja."),
            _ => throw new PosSaleInvalidException(
                $"El origen de la venta no está permitido.")
        };

    private async Task<PosSaleUploadResponse> ReceiveCoreAsync(
        string idempotencyKey,
        PosSaleUploadRequest request,
        bool validateDeviceContext,
        bool lookupExisting,
        CancellationToken cancellationToken)
    {
        if (request.CostCenterId == Guid.Empty)
            throw new PosSaleInvalidException("El centro de costo seleccionado no es válido.");
        ValidateDocumentNumber(request);
        ValidateRestaurantMetadata(request);
        ValidateSettlement(request);
        var snapshotJson = PosSaleContractSerializer.Serialize(request);
        var payloadHash = PosSaleContractSerializer.Hash(request);
        var existing = lookupExisting
            ? await store.FindAsync(
                request.BusinessId,
                request.DocumentId,
                idempotencyKey,
                cancellationToken)
            : null;
        if (existing is not null)
        {
            EnsureSameRequest(existing, request.DocumentId, idempotencyKey, payloadHash);
            if (existing.ProcessingStatus == "Completed")
                return ToResponse(existing, isDuplicate: true);
        }

        var context = validateDeviceContext
            ? await store.ValidateContextAsync(request, cancellationToken)
            : PosSaleContextValidation.Valid();
        var verification = request.FiscalSnapshot is null
            ? new FiscalSnapshotVerificationResult(true, string.Empty, null, null)
            : await fiscalVerifier.VerifyAsync(request, cancellationToken);
        if (!context.IsValid && verification.IsVerified)
        {
            verification = new FiscalSnapshotVerificationResult(
                false,
                request.FiscalSnapshot?.Cufe ?? string.Empty,
                verification.CufeCalculated,
                context.Reason ??
                "The fiscal series or authorization differs from server configuration.");
        }

        var receivedAt = timeProvider.GetUtcNow();
        var reception = new StorePosSaleReceptionCommand(
            request,
            idempotencyKey.Trim(),
            snapshotJson,
            payloadHash,
            verification,
            receivedAt);
        var stored = existing?.ProcessingStatus == "Blocked" && verification.IsVerified
            ? await store.RecoverFiscalIntegrityConflictAsync(reception, cancellationToken)
            : await store.StoreReceptionAsync(reception, cancellationToken);
        EnsureSameRequest(stored, request.DocumentId, idempotencyKey, payloadHash);

        if (!verification.IsVerified || stored.ProcessingStatus == "Blocked")
            return ToResponse(stored, isDuplicate: existing is not null);

        await signalPublisher.PublishAsync(
            new DocumentProcessingSignal(
                stored.MovementId ?? throw new InvalidOperationException(
                    "The accepted sale has no durable processing movement."),
                request.BusinessId,
                request.DocumentId,
                request.CommercialSnapshot.DocumentType,
                EconomicEffectsEnabled: true),
            cancellationToken);
        return ToResponse(stored, isDuplicate: existing is not null);
    }

    private static void ValidateOnlineRequest(
        OnlineSalesUserIdentity user,
        string idempotencyKey,
        PosSaleUploadRequest request)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(request);
        ValidateIdempotencyKey(idempotencyKey);
        if (!user.Permissions.Contains(CommercePermissionCodes.SalesCreate) ||
            request.TenantId != user.TenantId ||
            request.SoldByUserId != user.UserId ||
            request.DeviceId != Guid.Empty ||
            !string.Equals(
                request.SourceMode,
                SaleSourceModes.Online,
                StringComparison.Ordinal))
            throw new PosSaleForbiddenException(
                "The prepared online sale differs from the authenticated user context.");
    }

    private static void ValidateIdempotencyKey(string idempotencyKey)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
            throw new PosSaleInvalidException(
                "Se requiere una clave válida para identificar la operación.");
    }

    private static bool HasRestaurantMetadata(PosSaleUploadRequest request) =>
        request.TableId is not null || request.RestaurantTipAmount != 0 || request.Lines.Any(line =>
            line.AddedByUserId is not null || line.AddedAt is not null);

    private static void ValidateRestaurantMetadata(PosSaleUploadRequest request)
    {
        if (request.TableId is null)
        {
            if (request.RestaurantTipAmount != 0 ||
                request.Lines.Any(line => line.AddedByUserId is not null ||
                                          line.AddedAt is not null))
                throw new PosSaleInvalidException(
                    "La autoría de mesa requiere una mesa de origen.");
            return;
        }
        if (request.TableId == Guid.Empty ||
            request.RestaurantTipAmount < 0 ||
            request.SourceMode != SaleSourceModes.Online ||
            request.Lines.Count == 0 ||
            request.Lines.Any(line => !line.AddedByUserId.HasValue ||
                                      line.AddedByUserId == Guid.Empty ||
                                      !line.AddedAt.HasValue ||
                                      line.AddedAt.Value == default ||
                                      line.AddedAt.Value > request.CommercialSnapshot.IssuedAt))
            throw new PosSaleInvalidException(
                "La mesa o la autoría de sus productos no es válida.");
    }

    private static void DemandDeviceContext(
        PosDeviceIdentity device,
        PosSaleUploadRequest request)
    {
        if (device.DeviceId != request.DeviceId ||
            device.TenantId != request.TenantId)
            throw new PosSaleForbiddenException(
                "The uploaded tenant or device differs from the authenticated context.");
    }

    private static void ValidateSettlement(PosSaleUploadRequest request)
    {
        try { InvoiceChargeApplication.ValidateSnapshot(request.Lines.Sum(line => line.LineTotal), request.Charges); }
        catch (InvoiceChargeValidationException error) { throw new PosSaleInvalidException(error.Message); }
        if (request.Charges is { Count: > 0 } &&
            (request.CommercialSnapshot.UntaxedAmount != request.Lines.Sum(line => line.UntaxedAmount) + request.Charges.Sum(charge => charge.InvoicedUntaxedAmount) ||
             request.CommercialSnapshot.TaxAmount != request.Lines.Sum(line => line.TaxAmount) + request.Charges.Sum(charge => charge.InvoicedTaxAmount)))
            throw new PosSaleInvalidException("Los cargos y productos no coinciden con el total de la venta.");

        var paid = request.Payments.Sum(payment => payment.CollectedAmount);
        var credit = request.Credit?.Amount ?? 0m;
        var withholding = request.CommercialSnapshot.Withholding;
        var rounding = request.CommercialSnapshot.PayableRoundingAmount;
        if (decimal.Round(rounding, 4, MidpointRounding.AwayFromZero) != rounding ||
            request.CommercialSnapshot.PayableAmount !=
                request.CommercialSnapshot.UntaxedAmount +
                request.CommercialSnapshot.TaxAmount + rounding)
            throw new PosSaleInvalidException(
                "Los totales del ajuste al peso no concilian con el documento original.");
        if (request.Lines.Any(line =>
                line.PromotionDiscountAmount < 0 ||
                line.PromotionDiscountAmount > line.DiscountAmount))
            throw new PosSaleInvalidException(
                "El descuento de promoción no puede ser negativo ni superar el descuento de la línea.");
        if (withholding is not null &&
            (withholding.Lines is null || withholding.Lines.Any(line => line is null || line.Amount <= 0) ||
             (withholding.Adjustments?.Count ?? 0) != withholding.Lines.Count ||
             withholding.NetAmount <= 0 && withholding.Lines.Count > 0 ||
             withholding.GrossAmount != request.CommercialSnapshot.PayableAmount -
                 request.CommercialSnapshot.PayableRoundingAmount ||
             withholding.WithholdingTotal != withholding.Lines.Sum(line => line.Amount) ||
             withholding.NetAmount + withholding.WithholdingTotal != withholding.GrossAmount))
            throw new PosSaleInvalidException(
                "Las retenciones no concilian con la venta original.");
        if (!PaymentMethodEvidence.IsValidSale(request.Payments.Select(payment => new PaymentMethodEvidence(
                payment.PaymentMethodId, payment.PaymentMethodVersion, payment.PaymentMethodCode,
                payment.PaymentMethodName, payment.AccountId)), request.Credit is { } financed ?
                new PaymentMethodEvidence(financed.PaymentMethodId,financed.PaymentMethodVersion,
                    financed.PaymentMethodCode,financed.PaymentMethodName,financed.AccountId) : null))
            throw new PosSaleInvalidException("La identidad de las formas de pago no es válida.");
        if (request.Payments.Any(payment => payment.Amount <= 0) ||
            request.Payments.Select(payment => payment.PaymentNumber).Distinct().Count() != request.Payments.Count ||
            request.Payments.Count(payment => payment.MethodCode == "Cash" && payment.PaymentMethodId is null) > 1 ||
            !PosPaymentRoundingPolicy.IsValid(
                request.CommercialSnapshot.NetPayableAmount -
                    request.CommercialSnapshot.PayableRoundingAmount,
                request.Payments,
                request.SourceMode == SaleSourceModes.Online && request.TableId is not null
                    ? rounding : null) ||
            request.Payments.Any(payment =>
                payment.Reference?.Length > 160 || payment.Notes?.Length > 500 ||
                payment.CardFranchiseCode?.Length > 64 || payment.ApprovalNumber?.Length > 100 ||
                (payment.MethodCode is "Card" or "DebitCard" or "CreditCard") !=
                (!string.IsNullOrWhiteSpace(payment.CardFranchiseCode) && !string.IsNullOrWhiteSpace(payment.ApprovalNumber))) ||
            request.Payments.Any(payment =>
                (payment.MethodCode == "Transfer" && string.IsNullOrWhiteSpace(payment.Reference)) ||
                (payment.MethodCode != "Transfer" && (payment.BankAccountId is not null || payment.Notes is not null))) ||
            paid + credit != request.CommercialSnapshot.NetPayableAmount)
            throw new PosSaleInvalidException(
                "La suma de los pagos y el saldo financiado debe coincidir con el total neto de la venta.");
        if (request.Credit is null) return;
        if (request.Credit.CustomerId == Guid.Empty || request.CustomerId != request.Credit.CustomerId)
            throw new PosSaleInvalidException(
                "A credit sale requires the selected customer as debtor.");
        if (request.Credit.Amount <= 0)
            throw new PosSaleInvalidException("El saldo financiado no es válido.");
        if (request.FiscalSnapshot is not null &&
            (request.UblSnapshot is null || request.UblSnapshot.PaymentFormCode != "2" ||
             request.UblSnapshot.DueDate != DateOnly.FromDateTime(request.Credit.DueDate.Date)))
            throw new PosSaleInvalidException(
                "El documento fiscal debe identificar las condiciones del crédito.");
    }

    private static void ValidateDocumentNumber(PosSaleUploadRequest request)
    {
        var number = request.DocumentNumber;
        if (!string.Equals(number.DocumentType, request.CommercialSnapshot.DocumentType,
                StringComparison.Ordinal) ||
            (request.FiscalSnapshot is not null && !string.Equals(
                number.DocumentType, request.FiscalSnapshot.DocumentType,
                StringComparison.Ordinal)))
            throw new PosSaleInvalidException(
                "El tipo de documento de Auraly debe coincidir con el tipo de documento fiscal.");

        AuralyDocumentNumberAssignment expected;
        try
        {
            expected = AuralyDocumentNumberAssignment.Create(
                number.SeriesId,
                number.DocumentType,
                number.Prefix,
                number.SeriesCode,
                number.Consecutive,
                number.Padding);
        }
        catch (ArgumentException exception)
        {
            throw new PosSaleInvalidException(exception.Message);
        }

        if (!string.Equals(
                expected.FullNumber,
                number.FullNumber,
                StringComparison.Ordinal))
            throw new PosSaleInvalidException(
                "El número de documento de Auraly no coincide con su prefijo y consecutivo.");
    }

    private static void EnsureSameRequest(
        StoredPosSale existing,
        Guid documentId,
        string idempotencyKey,
        byte[] payloadHash)
    {
        if (existing.DocumentId != documentId ||
            !string.Equals(
                existing.IdempotencyKey,
                idempotencyKey.Trim(),
                StringComparison.Ordinal) ||
            existing.PayloadHash.Length != payloadHash.Length ||
            !CryptographicOperations.FixedTimeEquals(
                existing.PayloadHash,
                payloadHash))
            throw new PosSaleIdempotencyConflictException(
                "La identificación del documento o de la operación ya se usó con un contenido diferente.");
    }

    private static PosSaleUploadResponse ToResponse(
        StoredPosSale sale,
        bool isDuplicate) =>
        new(
            sale.ReceiptId ?? Guid.Empty,
            sale.DocumentId,
            sale.ProcessingStatus == "Blocked"
                ? PosSaleRemoteStatuses.FiscalIntegrityConflict
                : sale.FiscalStatus is null
                ? isDuplicate ? PosSaleRemoteStatuses.AlreadyProcessed : PosSaleRemoteStatuses.CommercialAccepted
                : sale.FiscalStatus == PosSaleRemoteStatuses.FiscalIntegrityConflict
                    ? PosSaleRemoteStatuses.FiscalIntegrityConflict
                    : isDuplicate
                        ? PosSaleRemoteStatuses.AlreadyProcessed
                        : PosSaleRemoteStatuses.FiscalVerified,
            sale.CufeReceived,
            sale.CufeCalculated,
            isDuplicate,
            sale.ReceivedAt,
            sale.ProcessedAt,
            sale.Detail);
}
