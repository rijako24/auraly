using System.Data;
using System.Text.Json;
using Auraly.Commerce.Accounting.Application;
using Auraly.Commerce.Accounting.Contracts;
using Microsoft.Data.SqlClient;

namespace Auraly.Commerce.Accounting.Infrastructure;

public sealed partial class SqlAccountingStore
{
    private async Task<ConfirmManualAccountingVoucherRequest> PrepareVoucherPaymentCorrectionAsync(SqlConnection connection,
        SqlTransaction transaction, AccountingUserIdentity user, ConfirmManualAccountingVoucherRequest request, CancellationToken token)
    {
        var payable = request.VoucherTypeCode == "Disbursement";
        var kind = payable ? AccountingSubledgerKinds.Payable : AccountingSubledgerKinds.Receivable;
        await using var command = new SqlCommand("""
            DECLARE @EntryId uniqueidentifier,@RootEntryId uniqueidentifier,@Payload nvarchar(max),@PreviousRevision int;
            SELECT @EntryId=entry.EntryId,@RootEntryId=rootEntry.EntryId,@Payload=source.PayloadJson,
                @PreviousRevision=COALESCE(source.VoucherRevisionNumber,CASE WHEN source.ReversesDocumentId IS NULL THEN 0 ELSE 1 END)
            FROM dbo.AccountingSourceDocuments source WITH(UPDLOCK,HOLDLOCK)
            JOIN dbo.AccountingPostingJobs job ON job.AccountingPostingJobId=source.AccountingPostingJobId AND job.Status=N'Posted'
            JOIN dbo.AccountingEntries entry ON entry.SourceDocumentId=source.SourceDocumentId
              AND entry.SourceDocumentType=source.SourceDocumentType AND entry.TenantId=source.TenantId AND entry.BusinessId=source.BusinessId
            JOIN dbo.AccountingPeriods period WITH(HOLDLOCK) ON period.TenantId=entry.TenantId AND period.PeriodId=entry.PeriodId
              AND period.Status=N'Open'
            JOIN dbo.AccountingEntries rootEntry ON rootEntry.SourceDocumentId=@Root AND rootEntry.TenantId=@Tenant
              AND rootEntry.BusinessId=@Business AND rootEntry.SourceDocumentType=source.SourceDocumentType
            JOIN dbo.AccountingPeriods rootPeriod WITH(HOLDLOCK) ON rootPeriod.TenantId=@Tenant AND rootPeriod.PeriodId=rootEntry.PeriodId
              AND rootPeriod.Status=N'Open'
            WHERE source.SourceDocumentId=@Original AND source.SourceDocumentType=N'ManualAccountingVoucher'
              AND source.TenantId=@Tenant AND source.BusinessId=@Business AND source.VoucherTypeCode=@VoucherType
              AND @Root=COALESCE(source.VoucherRevisionRootId,
                CASE WHEN JSON_QUERY(source.PayloadJson,'$.DisbursementReversal') IS NOT NULL THEN source.ReversesDocumentId END,
                source.SourceDocumentId);
            IF @EntryId IS NULL
              THROW 51848,N'La versión del comprobante debe estar contabilizada en un período abierto.',1;
            IF EXISTS(SELECT 1 FROM dbo.AccountingSourceDocuments nextVersion WITH(UPDLOCK,HOLDLOCK)
              WHERE nextVersion.TenantId=@Tenant AND nextVersion.BusinessId=@Business AND nextVersion.ReversesDocumentId=@Original)
              THROW 51848,N'Ya existe una corrección para esta versión. Actualiza el comprobante antes de editarlo.',1;
            IF EXISTS(SELECT 1 FROM accounting.BankReconciliationAllocations WITH(UPDLOCK,HOLDLOCK)
              WHERE EntryId IN(@EntryId,@RootEntryId) AND ReversedAt IS NULL)
              THROW 51848,N'El comprobante tiene una conciliación bancaria vigente.',1;
            IF @Kind=N'Receivable' AND EXISTS(
              SELECT 1 FROM OPENJSON(@Payload,'$.FinancialEffects.Payments') WITH(PaymentId uniqueidentifier) payment
              JOIN dbo.AccountingSourceDocuments reallocation WITH(UPDLOCK,HOLDLOCK)
                ON reallocation.TenantId=@Tenant AND reallocation.BusinessId=@Business AND reallocation.ReversesDocumentId=payment.PaymentId)
              THROW 51848,N'El recaudo ya tiene una reasignación de cartera con otro asiento.',1;
            SELECT @Payload,@PreviousRevision;
            SELECT AccountId,PartyId,CostCenterId,Description,Debit,Credit,BaseAmount,SourceLineId
              FROM dbo.AccountingEntryLines WHERE EntryId=@EntryId
                AND LineNumber>COALESCE(TRY_CONVERT(int,JSON_VALUE(@Payload,'$.DisbursementReversal.LineCount')),0)
              ORDER BY LineNumber;
            SELECT allocation.SourceLineId,applied.TransactionId,applied.PositionId,applied.Amount
            FROM OPENJSON(@Payload,'$.FinancialEffects.Payments')
              WITH(PaymentId uniqueidentifier,Allocations nvarchar(max) AS JSON) captured
            CROSS APPLY OPENJSON(captured.Allocations)
              WITH(SourceLineId uniqueidentifier,SubledgerId uniqueidentifier,Amount decimal(19,4)) allocation
            JOIN accounting.AppliedPortfolioPayments applied ON applied.PaymentId=captured.PaymentId
              AND applied.PositionId=allocation.SubledgerId AND applied.Amount=allocation.Amount AND applied.SubledgerKind=@Kind
              AND applied.BusinessId=@Business AND applied.TenantId=@Tenant;
            """, connection, transaction);
        command.Parameters.AddWithValue("@Original", request.ReversesDocumentId!.Value);
        command.Parameters.AddWithValue("@Root", request.PaymentRevision!.RootDocumentId);
        command.Parameters.AddWithValue("@VoucherType", request.VoucherTypeCode!);
        command.Parameters.AddWithValue("@Kind", kind);
        command.Parameters.AddWithValue("@Tenant", user.TenantId);
        command.Parameters.AddWithValue("@Business", user.BusinessId);

        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token))
            throw new AccountingConflictException("No se encontró la versión del comprobante.");
        var revisionNumber = reader.GetInt32(1) + 1;
        var original = JsonSerializer.Deserialize<ConfirmManualAccountingVoucherRequest>(reader.GetString(0));
        if (original is not { PayloadVersion: 4, CurrencyCode: "COP",
                FiscalCapture: null, FinancialEffects: { } oldEffects } ||
            original.MainPartyId != request.MainPartyId || original.OccurredAt != request.OccurredAt ||
            original.WorkSessionId is not null || request.WorkSessionId is not null ||
            oldEffects.Positions.Any(item => item.EffectKind != "Adjustment" || item.SubledgerKind != kind) ||
            (oldEffects.Unapplications?.Count > 0 && original.DisbursementReversal is null) || oldEffects.CreditApplications.Count > 0 ||
            oldEffects.Payments.Any(group => group.SubledgerKind != kind ||
                group.AdvancePositionId is not null || group.Allocations.Any(item => item.FinancialDiscountEarned is not null)))
            throw new AccountingConflictException("Este comprobante requiere la corrección de su sesión de caja, anticipos, cruces o descuentos.");

        var originalLines = original.Lines.Skip(original.DisbursementReversal?.LineCount ?? 0).ToArray();
        if (originalLines.Any(line => line.Withholding is not null) &&
            !user.Permissions.Contains(Auraly.Commerce.Taxation.Contracts.TaxationPermissionCodes.ManageWithholdingRules))
            throw new AccountingForbiddenException("No tienes permiso para corregir las retenciones del egreso.");

        var applied = oldEffects.Payments.SelectMany(group => group.Allocations).ToDictionary(item => item.SourceLineId);
        var inverses = new List<ManualVoucherLineRequest>();
        await reader.NextResultAsync(token);
        while (await reader.ReadAsync(token))
        {
            var sourceLineId = NullableId(reader, 7)
                ?? throw new AccountingConflictException("El asiento original tiene una partida sin identidad de origen.");
            inverses.Add(new(reader.GetGuid(0), NullableId(reader, 1), NullableId(reader, 2), reader.GetString(3),
                reader.GetDecimal(5), reader.GetDecimal(4), LineId: sourceLineId,
                BaseAmount: reader.IsDBNull(6) ? null : -reader.GetDecimal(6)));
        }
        if (inverses.Count < 2 || inverses.Count != originalLines.Length || inverses.Count + request.Lines.Count > 500 ||
            request.Lines.Select(line => line.LineId).Intersect(inverses.Select(line => line.LineId)).Any())
            throw new AccountingValidationException("Las partidas originales y corregidas requieren identidades distintas y un máximo de 500 en total.");

        var reversalGroupId = inverses[0].LineId!.Value;
        var unapplications = new List<VoucherFinancialUnapplication>();
        await reader.NextResultAsync(token);
        while (await reader.ReadAsync(token))
        {
            var lineId = reader.GetGuid(0);
            if (!applied.Remove(lineId, out var allocation) ||
                allocation.SubledgerId != reader.GetGuid(2) || allocation.Amount != reader.GetDecimal(3))
                throw new AccountingConflictException("La aplicación original del egreso ya no coincide con su asiento.");
            unapplications.Add(new(ids.NewId(), reversalGroupId, kind,
                allocation.SubledgerId, reader.GetGuid(1), lineId, null, null, allocation.Amount,
                payable ? "DisbursementCorrection" : "ReceiptCorrection"));
        }
        await reader.DisposeAsync();
        if (applied.Count > 0)
            throw new AccountingConflictException("El egreso original tiene aplicaciones incompletas.");

        var reversedAllocations = unapplications.ToDictionary(item => item.PositionSourceLineId);
        var oldAdjustments = oldEffects.Positions.Select(item => item with { EffectId = ids.NewId() }).ToArray();
        var adjustmentsByTarget = oldAdjustments.ToLookup(item => item.TargetSourceLineId);
        var inverseAccounts = inverses.ToDictionary(line => line.LineId!.Value, line => line.AccountId);
        var reversedTenders = oldEffects.Payments.SelectMany(group => group.Tenders.Select(tender =>
                new VoucherFinancialMoneyMovement(reversalGroupId, tender.SourceLineId, tender.AccountId,
                    tender.MethodCode, tender.BankAccountId, payable ? tender.Amount : -tender.Amount, tender.Reference, ids.NewId())))
                .Concat(oldEffects.DirectMovements.Where(movement => inverseAccounts.ContainsKey(movement.SourceLineId)).Select(movement => movement with
                { GroupId = reversalGroupId, Amount = -movement.Amount, MovementId = ids.NewId() }))
            .ToDictionary(movement => movement.SourceLineId, movement =>
                movement with { AccountId = inverseAccounts[movement.SourceLineId] });
        for (var index = 0; index < inverses.Count; index++)
        {
            var inverse = inverses[index];
            var lineId = inverse.LineId!.Value;
            if (reversedAllocations.TryGetValue(lineId, out var reversed))
            {
                if ((payable ? inverse.Credit : inverse.Debit) != reversed.Amount + adjustmentsByTarget[lineId].Sum(item => item.Amount))
                    throw new AccountingConflictException("La obligación original tiene otros efectos que requieren su propia corrección.");
                inverse = inverse with { ExistingPosition = new(kind,
                    reversed.PositionId, reversed.ReversesTransactionId) };
            }
            if (reversedTenders.TryGetValue(lineId, out var tender))
                inverse = inverse with { Reference = tender.Reference };
            inverses[index] = inverse;
        }

        var replacement = AccountingVoucherFinancialValidation.BindSourceReferences(request);
        var context = await ValidateVoucherDimensionsAsync(connection, transaction, user,
            replacement.Lines.Select(ToCapturedVoucherLine).ToArray(), replacement.OccurredAt, replacement.ConceptCode,
            final: true, token, mainPartyId: replacement.MainPartyId, financialCapture: true, voucherTypeCode: request.VoucherTypeCode);
        var effects = AccountingVoucherFinancialValidation.Normalize(user, replacement with { ReversesDocumentId = null }, context!, ids);
        if (effects.Positions.Any(item => item.EffectKind != "Adjustment") || effects.CreditApplications.Count > 0 ||
            effects.Unapplications?.Count > 0 || effects.Payments.Any(group => group.SubledgerKind != kind ||
                group.AdvancePositionId is not null || group.Allocations.Any(item => item.FinancialDiscountEarned is not null)))
            throw new AccountingValidationException("La corrección admite pagos y retenciones sin anticipos, cruces ni decisiones de descuento.");

        // The inverse and its replacement share the existing manual posting
        // transaction. Each financial effect still uses its canonical writer.
        return replacement with
        {
            Lines = [.. inverses, .. replacement.Lines],
            PaymentRevision = request.PaymentRevision with { Number = revisionNumber },
            DisbursementReversal = new(inverses.Count, oldAdjustments),
            FinancialEffects = effects with
            {
                Unapplications = unapplications,
                DirectMovements = [.. reversedTenders.Values, .. effects.DirectMovements]
            }
        };
    }
}
