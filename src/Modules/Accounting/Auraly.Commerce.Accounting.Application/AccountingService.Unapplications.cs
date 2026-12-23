using Auraly.Commerce.Accounting.Contracts;

namespace Auraly.Commerce.Accounting.Application;

public sealed record UnapplicationCreditCandidate(Guid PositionId, Guid? AccountId, string? AccountCode,
    string? AccountName, string? Issue);

public sealed record UnapplicationCandidate(Guid? AccountId, string? AccountCode, string? AccountName,
    Guid PartyId, string PartyName, string? PartyIdentification, Guid? PartySiteId,
    string DocumentNumber, string CurrencyCode, decimal AvailableAmount, string? Issue,
    UnapplicationCreditCandidate? RestoredCredit = null, bool CancellationPending = false, bool SourceCancelled = false,
    bool FinancialDiscountDecided = false);

public sealed record PaymentCorrectionTender(Guid? AccountId, string? AccountCode, string? AccountName,
    string MethodCode, decimal Amount, string? Reference, string? CardFranchiseCode, string? ApprovalNumber);

public sealed record PaymentCorrectionApplication(Guid PositionId, Guid TransactionId, UnapplicationCandidate Original, decimal Amount);

public sealed record PaymentCorrectionCandidate(Guid PaymentId, string DocumentNumber, decimal TotalAmount,
    IReadOnlyList<PaymentCorrectionApplication> Applications,
    IReadOnlyList<PaymentCorrectionTender> Tenders, DateTimeOffset? PaidAt = null,
    Guid? CostCenterId = null, string? CostCenterName = null, Guid? OriginDocumentId = null, string? ReallocationBlockReason = null,
    Guid? AllocationVersionId = null, bool HasBankReconciliation = false);

public sealed partial class AccountingService
{
    public async Task<ReceiptCorrectionCapture?> GetReceiptReallocationCaptureAsync(AccountingUserIdentity user,
        Guid paymentId, CancellationToken token)
    {
        DemandReceiptReallocation(user);
        var payment = await store.GetPaymentCorrectionAsync(user, "Receivable", paymentId, token);
        if (payment is null) return null;
        if (payment.ReallocationBlockReason is { } reason) throw new AccountingConflictException(reason);
        var party = ValidateReceiptReallocationShape(payment);
        foreach (var application in payment.Applications) ValidateUnapplicationCandidate(application.Original);
        if (payment.Applications.Any(item => item.Original.AvailableAmount != item.Amount))
            throw new AccountingConflictException("El recibo tiene aplicaciones previamente corregidas.");
        if (payment.CostCenterId is not { } centerId || payment.PaidAt is not { } paidAt || payment.OriginDocumentId is not { } originId)
            throw new AccountingConflictException("El recibo requiere un centro de costo único en sus aplicaciones originales.");
        if (payment.Applications.Sum(item => item.Amount) != payment.TotalAmount)
            throw new AccountingConflictException("Las aplicaciones no coinciden con el recaudo. Revisa sus anticipos y retenciones.");
        var tenders = payment.Tenders.Select(tender => new VoucherDraftLineView(
            new(tender.AccountId, party.PartyId, centerId, tender.MethodCode, tender.Amount, 0m),
            tender.AccountCode, tender.AccountName, party.PartyName, party.PartyIdentification, payment.CostCenterName));
        var originalLines = payment.Applications.Select(item => new VoucherDraftLineView(
            new(item.Original.AccountId, party.PartyId, centerId, item.Original.DocumentNumber, 0m, item.Amount,
                item.Original.DocumentNumber, LineId: item.TransactionId, ExistingPosition: new("Receivable", item.PositionId)),
            item.Original.AccountCode, item.Original.AccountName, party.PartyName, party.PartyIdentification, payment.CostCenterName));
        return new(party.PartyId, party.PartyName, payment.DocumentNumber, payment.TotalAmount,
            payment.Applications.Select(item => new ReceiptOriginalApplication(item.PositionId, item.Original.DocumentNumber, item.Amount)).ToArray(),
            paidAt, centerId, payment.CostCenterName, originId,
            new($"Recibo de caja {payment.DocumentNumber}", payment.DocumentNumber, party.PartyId,
                party.PartyName, party.PartyIdentification, [.. tenders, .. originalLines]), payment.AllocationVersionId);
    }

    public async Task<AccountingManualDocumentAcceptance> ReallocateReceiptAsync(AccountingUserIdentity user,
        Guid paymentId, ReceiptAllocationCorrectionRequest request, CancellationToken token)
    {
        DemandReceiptReallocation(user);
        if (paymentId == Guid.Empty || request.CorrectionId == Guid.Empty || paymentId == request.CorrectionId ||
            request.OccurredAt == default || request.CostCenterId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length > 500 ||
            request.Allocations is not { Count: >= 1 and <= 100 } || request.Allocations.Any(item => item is null || item.Amount <= 0 ||
                item.LineId == Guid.Empty || item.ReceivableId == Guid.Empty || item.AccountId == Guid.Empty) ||
            request.Allocations.Select(item => item.ReceivableId).Distinct().Count() != request.Allocations.Count)
            throw new AccountingValidationException("Indica el motivo, los documentos de destino y el valor que se aplicará a cada uno.");
        var expected = request.ExpectedVersionId ?? paymentId;
        if (expected == Guid.Empty || expected == request.CorrectionId)
            throw new AccountingValidationException("Identifica la versión del recibo que quieres editar.");
        var payment = await store.GetPaymentCorrectionAsync(user, "Receivable", paymentId, token, expected)
            ?? throw new AccountingConflictException("El recaudo original no tiene aplicaciones contabilizadas en esta sede.");
        var party = ValidateReceiptReallocationShape(payment);
        if (request.Allocations.Any(item => item.Amount > payment.TotalAmount) ||
            request.Allocations.Sum(item => item.Amount) != payment.TotalAmount)
            throw new AccountingValidationException("Las aplicaciones deben sumar el importe registrado en el recibo.");
        var originalPositions = payment.Applications.Select(item => item.PositionId).ToHashSet();
        if (request.Allocations.Any(item => originalPositions.Contains(item.ReceivableId)))
            throw new AccountingValidationException("Selecciona documentos distintos de los que figuran en el recibo original.");
        var inverse = payment.Applications.Select(item => new ManualVoucherLineRequest(item.Original.AccountId!.Value,
            party.PartyId, request.CostCenterId, "Reabrir documento del recibo", item.Amount, 0m, LineId: item.TransactionId,
            ExistingPosition: new("Receivable", item.PositionId, item.TransactionId)));
        var destinations = request.Allocations.Select(item => new ManualVoucherLineRequest(item.AccountId, party.PartyId,
            request.CostCenterId, "Aplicar recibo al documento", 0m, item.Amount, LineId: item.LineId,
            ExistingPosition: new("Receivable", item.ReceivableId)));
        return await AcceptJournalAsync(user, new ConfirmManualAccountingVoucherRequest(request.CorrectionId, user.BusinessId,
            request.OccurredAt, "MANUAL_VOUCHER", "Corrección de aplicaciones del recibo", [.. inverse, .. destinations],
            party.PartyId, Reference: payment.DocumentNumber, PayloadVersion: 4, VoucherTypeCode: "Accounting", CurrencyCode: "COP",
            ReversesDocumentId: expected, CorrectionReason: request.Reason.Trim(), ReallocatedReceiptId: paymentId,
            PaymentRevision: expected == paymentId ? null : new(paymentId, 0)), token);
    }

    private static void DemandReceiptReallocation(AccountingUserIdentity user)
    {
        Demand(user, AccountingPermissionCodes.Read);
        Demand(user, AccountingPermissionCodes.CorrectJournalVoucher);
        Demand(user, AccountingPermissionCodes.ManualSend);
        AccountingVoucherFinancialValidation.DemandPaymentPermission(user, payable: false);
    }

    private static UnapplicationCandidate ValidateReceiptReallocationShape(PaymentCorrectionCandidate payment)
    {
        if (payment.Applications.Count is < 1 or > 100 || payment.Tenders.Count is < 1 or > 100 ||
            payment.Applications.Select(item => item.Original.PartyId).Distinct().Count() != 1 ||
            payment.Applications.Any(item => item.Original.AccountId is null || item.Original.CurrencyCode != "COP") ||
            payment.Tenders.Sum(item => item.Amount) != payment.TotalAmount)
            throw new AccountingConflictException("Este recibo requiere la corrección propia de sus anticipos, moneda o distribución de medios.");
        return payment.Applications[0].Original;
    }

    public async Task<VoucherDraftPreparation?> GetPaymentCorrectionCaptureAsync(AccountingUserIdentity user,
        string kind, Guid paymentId, CancellationToken token = default)
    {
        Demand(user, AccountingPermissionCodes.Read);
        Demand(user, AccountingPermissionCodes.ManualCreate);
        if (kind is not (AccountingSubledgerKinds.Payable or AccountingSubledgerKinds.Receivable) ||
            paymentId == Guid.Empty)
            throw new AccountingValidationException("Selecciona el pago o recaudo que vas a anular.");
        var payable = kind == AccountingSubledgerKinds.Payable;
        AccountingVoucherFinancialValidation.DemandPaymentPermission(user, payable);
        var payment = await store.GetPaymentCorrectionAsync(user, kind, paymentId, token);
        if (payment is null) return null;
        if (payment.HasBankReconciliation)
            throw new AccountingConflictException("El recaudo tiene una conciliación bancaria vigente. Desvincúlala antes de anularlo.");
        foreach (var item in payment.Applications) ValidateUnapplicationCandidate(item.Original);
        if (payment.Applications.Count > 100 || payment.Tenders.Count is < 1 or > 100 ||
            payment.Applications.Select(item => item.Original.PartyId).Distinct().Count() != 1 ||
            payment.Tenders.Sum(item => item.Amount) != payment.TotalAmount ||
            payment.Applications.Sum(item => item.Original.AvailableAmount) != payment.TotalAmount)
            throw new AccountingConflictException("Este pago ya tiene una corrección parcial o supera el límite de un comprobante. Corrige sus abonos desde cada obligación.");

        var first = payment.Applications[0].Original;
        var lines = new List<VoucherDraftLineView>();
        var tenderRemainders = payment.Tenders.Select(item => item.Amount).ToArray();
        foreach (var siteGroup in payment.Applications.GroupBy(item => item.Original.PartySiteId))
        {
            Guid? originLineId = null;
            var groupAmount = siteGroup.Sum(item => item.Original.AvailableAmount);
            foreach (var item in siteGroup)
            {
                var original = item.Original;
                var sourceLineId = ids.NewId();
                originLineId ??= sourceLineId;
                var line = new VoucherDraftLine(original.AccountId, original.PartyId, payment.CostCenterId,
                    $"Reabrir {original.DocumentNumber}", payable ? 0m : original.AvailableAmount,
                    payable ? original.AvailableAmount : 0m, original.DocumentNumber,
                    ExistingPosition: new(kind, item.PositionId, item.TransactionId),
                    LineId: sourceLineId, FinancialGroupId: originLineId, PartySiteId: siteGroup.Key);
                lines.Add(new(line, original.AccountCode, original.AccountName,
                    original.PartyName, original.PartyIdentification, payment.CostCenterName));
            }
            for (var index = 0; index < payment.Tenders.Count && groupAmount > 0; index++)
            {
                var amount = decimal.Min(groupAmount, tenderRemainders[index]);
                if (amount == 0) continue;
                var tender = payment.Tenders[index];
                var line = new VoucherDraftLine(tender.AccountId, first.PartyId, payment.CostCenterId,
                    $"Reversar {tender.MethodCode} registrado",
                    payable ? amount : 0m, payable ? 0m : amount, Reference: tender.Reference,
                    LineId: ids.NewId(), FinancialGroupId: originLineId, PartySiteId: siteGroup.Key,
                    PaymentEvidence: tender.CardFranchiseCode is not null || tender.ApprovalNumber is not null
                        ? new(tender.CardFranchiseCode, tender.ApprovalNumber) : null);
                lines.Add(new(line, tender.AccountCode, tender.AccountName,
                    first.PartyName, first.PartyIdentification, payment.CostCenterName));
                tenderRemainders[index] -= amount;
                groupAmount -= amount;
            }
            if (groupAmount != 0) throw new AccountingConflictException("Los medios del pago no cubren todas las obligaciones.");
        }
        return new($"Anulación de {payment.DocumentNumber}", payment.DocumentNumber,
            first.PartyId, first.PartyName, first.PartyIdentification, lines);
    }

    public async Task<VoucherDraftPreparation?> GetUnapplicationCaptureAsync(AccountingUserIdentity user,
        string kind, Guid positionId, Guid transactionId, CancellationToken token = default)
    {
        Demand(user, AccountingPermissionCodes.Read);
        Demand(user, AccountingPermissionCodes.ManualCreate);
        if (kind is not (AccountingSubledgerKinds.Payable or AccountingSubledgerKinds.Receivable) ||
            positionId == Guid.Empty || transactionId == Guid.Empty)
            throw new AccountingValidationException("Selecciona la obligación y la aplicación original.");
        var payable = kind == AccountingSubledgerKinds.Payable;
        AccountingVoucherFinancialValidation.DemandPaymentPermission(user, payable);
        var original = await store.GetUnapplicationAsync(user, kind, positionId, transactionId, token);
        if (original is null) return null;
        ValidateUnapplicationCandidate(original);
        var amount = original.AvailableAmount;
        var target = new VoucherDraftLine(original.AccountId, original.PartyId, null, "Reabrir obligación",
            payable ? 0m : amount, payable ? amount : 0m, original.DocumentNumber,
            ExistingPosition: new(kind, positionId, transactionId), PartySiteId: original.PartySiteId);
        if (original.RestoredCredit is { } credit)
        {
            if (credit.Issue is not null || credit.AccountId is not { } creditAccountId ||
                creditAccountId == Guid.Empty || string.IsNullOrWhiteSpace(credit.AccountCode) || string.IsNullOrWhiteSpace(credit.AccountName))
                throw new AccountingValidationException(credit.Issue ?? "Concilia la cuenta del saldo a favor original antes de restituirlo.");
            var restored = new VoucherDraftLine(creditAccountId, original.PartyId, null, "Restituir saldo a favor original",
                payable ? amount : 0m, payable ? 0m : amount,
                ExistingPosition: new(payable ? AccountingSubledgerKinds.SupplierCredit : AccountingSubledgerKinds.CustomerCredit, credit.PositionId));
            return new($"Desaplicar cruce de {original.DocumentNumber}", original.DocumentNumber,
                original.PartyId, original.PartyName, original.PartyIdentification,
                [new(target, original.AccountCode, original.AccountName, original.PartyName, original.PartyIdentification, null),
                 new(restored, credit.AccountCode, credit.AccountName, original.PartyName, original.PartyIdentification, null)]);
        }
        var advance = new VoucherDraftLine(null, original.PartyId, null, "Destino del dinero desaplicado",
            payable ? amount : 0m, payable ? 0m : amount, PartySiteId: original.PartySiteId);
        return new($"Desaplicar abono de {original.DocumentNumber}", original.DocumentNumber,
            original.PartyId, original.PartyName, original.PartyIdentification,
            [new(target, original.AccountCode, original.AccountName, original.PartyName, original.PartyIdentification, null),
             new(advance, null, null, original.PartyName, original.PartyIdentification, null)]);
    }

    private static void ValidateUnapplicationCandidate(UnapplicationCandidate original)
    {
        if (original.FinancialDiscountDecided)
            throw new AccountingConflictException("No se desaplicó el pago: tiene una decisión de descuento financiero. El pago y la obligación se conservan.");
        if (original.SourceCancelled)
            throw new AccountingConflictException("No se preparó la desaplicación: el documento de origen fue anulado. El abono y sus saldos se conservan.");
        if (original.CancellationPending)
            throw new AccountingConflictException("No se preparó la desaplicación: la obligación tiene una anulación aceptada pendiente. El abono y sus saldos se conservan.");
        if (original.Issue is not null || original.CurrencyCode != "COP")
            throw new AccountingValidationException(original.Issue ?? "La moneda del movimiento requiere conciliación antes de desaplicarlo.");
        if (original.AccountId is not { } accountId || accountId == Guid.Empty ||
            string.IsNullOrWhiteSpace(original.AccountCode) || string.IsNullOrWhiteSpace(original.AccountName))
            throw new AccountingValidationException("La cuenta original de la obligación requiere conciliación antes de preparar la desaplicación.");
        if (original.AvailableAmount <= 0)
            throw new AccountingConflictException("No se preparó la desaplicación: la aplicación original no tiene importe disponible, incluidas sus desaplicaciones pendientes.");
    }
}
