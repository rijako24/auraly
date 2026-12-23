using System.Text.Json;
using Auraly.Commerce.Accounting.Application;
using Auraly.Commerce.Accounting.Contracts;
using Microsoft.Data.SqlClient;

namespace Auraly.Commerce.Accounting.Infrastructure;

public sealed partial class SqlAccountingStore
{
    private async Task<ConfirmManualAccountingVoucherRequest> PrepareOpeningCorrectionAsync(SqlConnection connection,
        SqlTransaction transaction, AccountingUserIdentity user, ConfirmManualAccountingVoucherRequest request,
        CancellationToken token)
    {
        var (inverseCount, originalOpenings, inverses, version, reversedMovements) = await ValidateJournalCancellationAsync(connection, transaction, user, request, token);
        if (request.PaymentRevision is { } revision)
            request = request with
            {
                Lines = [.. inverses, .. request.Lines],
                PaymentRevision = revision with { Number = version + 1, ReversedLineCount = inverseCount }
            };
        await ValidateVoucherDimensionsAsync(connection, transaction, user,
            request.Lines.Take(inverseCount).Select(ToCapturedVoucherLine).ToArray(),
            request.OccurredAt, request.ConceptCode, final: true, token, historicalReversal: true);
        var replacement = AccountingVoucherFinancialValidation.BindSourceReferences(
            request with { Lines = request.Lines.Skip(inverseCount).ToArray() });
        var context = await ValidateVoucherDimensionsAsync(connection, transaction, user,
            replacement.Lines.Select(ToCapturedVoucherLine).ToArray(), request.OccurredAt, request.ConceptCode,
            final: true, token, mainPartyId: request.MainPartyId, financialCapture: true, voucherTypeCode: "Accounting");
        if (request.PaymentRevision is null && context!.Accounts.Any(account => account.Function is not ("General" or "Payable" or "Receivable")))
            throw new AccountingConflictException("La corrección de la obligación admite auxiliares de diario y cartera.");
        var effects = AccountingVoucherFinancialValidation.Normalize(user, replacement, context!, ids);
        if (effects.Payments.Count > 0 || effects.CreditApplications.Count > 0 || request.PaymentRevision is null && effects.DirectMovements.Count > 0 ||
            effects.Unapplications?.Count > 0 || effects.Positions.Any(item => item.EffectKind != "Open" ||
                item.SubledgerKind is not ("Payable" or "Receivable")))
            throw new AccountingConflictException("La corrección de una obligación admite nuevas aperturas y partidas de diario.");
        var reversals = originalOpenings.Select(opening => opening with
        {
            EffectId = ids.NewId(), GroupId = opening.SourceLineId, EffectKind = "Cancellation", DueDate = null,
            DocumentReference = null, SupplierTermDays = null
        });
        return request with
        {
            Lines = [.. request.Lines.Take(inverseCount), .. replacement.Lines],
            FinancialEffects = effects with
            {
                Positions = [.. reversals, .. effects.Positions],
                DirectMovements = [.. reversedMovements, .. effects.DirectMovements]
            }
        };
    }

    private async Task<(int InverseCount, IReadOnlyList<VoucherFinancialPositionEffect> Openings,
        List<ManualVoucherLineRequest> Inverses, int Version, List<VoucherFinancialMoneyMovement> ReversedMovements)> ValidateJournalCancellationAsync(SqlConnection connection,
        SqlTransaction transaction, AccountingUserIdentity user,
        ConfirmManualAccountingVoucherRequest request, CancellationToken token)
    {
        await using var command = new SqlCommand("""
            SELECT source.PayloadJson,entry.EntryId,job.Status,source.OccurredAt,
                   CONVERT(bit,CASE WHEN period.Status=N'Open' AND rootPeriod.Status=N'Open' THEN 1 ELSE 0 END),
                   COALESCE(source.VoucherRevisionNumber,CASE WHEN source.ReversesDocumentId IS NULL THEN 0 ELSE 1 END),
                   CASE WHEN source.ReversesDocumentId IS NOT NULL AND source.VoucherRevisionNumber IS NULL
                     THEN (SELECT COUNT(*) FROM accounting.VoucherDraftLines WHERE DocumentId=@RootId) ELSE 0 END,
                   CASE WHEN EXISTS(SELECT 1 FROM accounting.BankReconciliationAllocations WITH(UPDLOCK,HOLDLOCK)
                     WHERE EntryId IN(entry.EntryId,rootEntry.EntryId) AND ReversedAt IS NULL) THEN 1 ELSE 0 END,
                   CASE WHEN EXISTS(SELECT 1 FROM dbo.AccountingSourceDocuments successor WITH(UPDLOCK,HOLDLOCK)
                     WHERE successor.TenantId=@TenantId AND successor.BusinessId=@BusinessId
                       AND successor.ReversesDocumentId=@OriginalId AND successor.SourceDocumentId<>@CommandId) THEN 1 ELSE 0 END
            FROM dbo.AccountingSourceDocuments source WITH(UPDLOCK,HOLDLOCK)
            JOIN dbo.AccountingPostingJobs job ON job.SourceDocumentId=source.SourceDocumentId
              AND job.SourceDocumentType=source.SourceDocumentType AND job.TenantId=source.TenantId
              AND job.BusinessId=source.BusinessId
            JOIN dbo.AccountingEntries entry ON entry.SourceDocumentId=source.SourceDocumentId
              AND entry.SourceDocumentType=source.SourceDocumentType AND entry.TenantId=source.TenantId
              AND entry.BusinessId=source.BusinessId
            JOIN dbo.AccountingEntries rootEntry ON rootEntry.SourceDocumentId=@RootId
              AND rootEntry.SourceDocumentType=source.SourceDocumentType AND rootEntry.TenantId=source.TenantId
              AND rootEntry.BusinessId=source.BusinessId
            JOIN dbo.AccountingPeriods period WITH(HOLDLOCK) ON period.TenantId=@TenantId AND period.PeriodId=entry.PeriodId
            JOIN dbo.AccountingPeriods rootPeriod WITH(HOLDLOCK) ON rootPeriod.TenantId=@TenantId AND rootPeriod.PeriodId=rootEntry.PeriodId
            WHERE source.SourceDocumentId=@OriginalId AND source.SourceDocumentType=N'ManualAccountingVoucher'
              AND source.TenantId=@TenantId AND source.BusinessId=@BusinessId
              AND (@RootId=COALESCE(source.VoucherRevisionRootId,source.ReversesDocumentId,source.SourceDocumentId))
              AND (source.ReversesDocumentId IS NULL OR (@Versioned=1 AND JSON_VALUE(source.PayloadJson,'$.CorrectionReason') IS NOT NULL
                AND JSON_VALUE(source.PayloadJson,'$.ReallocatedReceiptId') IS NULL));
            SELECT line.AccountId,line.PartyId,line.CostCenterId,line.Description,line.Debit,line.Credit,line.BaseAmount,line.SourceLineId
            FROM dbo.AccountingEntryLines line
            JOIN dbo.AccountingEntries entry ON entry.EntryId=line.EntryId
              AND entry.SourceDocumentId=@OriginalId AND entry.SourceDocumentType=N'ManualAccountingVoucher'
              AND entry.TenantId=@TenantId AND entry.BusinessId=@BusinessId
            ORDER BY line.LineNumber;
            """, connection, transaction);
        var versioned = request.PaymentRevision is not null;
        command.Parameters.AddWithValue("@RootId", request.PaymentRevision?.RootDocumentId ?? request.ReversesDocumentId!.Value);
        command.Parameters.AddWithValue("@Versioned", versioned);
        command.Parameters.AddWithValue("@CommandId", request.VoucherId);
        command.Parameters.AddWithValue("@OriginalId", request.ReversesDocumentId!.Value);
        command.Parameters.AddWithValue("@TenantId", user.TenantId);
        command.Parameters.AddWithValue("@BusinessId", user.BusinessId);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token))
            throw new AccountingConflictException("El comprobante original no está contabilizado en esta sede o ya corresponde a una reversión.");
        var original = JsonSerializer.Deserialize<ConfirmManualAccountingVoucherRequest>(reader.GetString(0));
        var effects = original?.FinancialEffects;
        var correction = request.CorrectionReason is not null;
        var financial = correction && request.PayloadVersion == 4;
        if (correction && !reader.GetBoolean(4))
            throw new AccountingConflictException("El período del comprobante original está cerrado.");
        var version = reader.GetInt32(5);
        var skip = original?.PaymentRevision?.ReversedLineCount ?? reader.GetInt32(6);
        if (reader.GetInt32(7) != 0)
            throw new AccountingConflictException("El comprobante tiene una conciliación bancaria vigente.");
        if (reader.GetInt32(8) != 0)
            throw new AccountingConflictException("El comprobante cambió. Vuelve a abrirlo antes de editar.");
        var legacyJournal = versioned && version == 1 && original is
            { PayloadVersion: null, VoucherTypeCode: null, FinancialEffects: null, CorrectionReason: not null };
        if (original is not { FiscalCapture: null, WorkSessionId: null } ||
            !legacyJournal && original is not { PayloadVersion: 4, VoucherTypeCode: "Accounting" } ||
            original.BusinessId != user.BusinessId || original.VoucherId != request.ReversesDocumentId ||
            original.MainPartyId != request.MainPartyId || reader.GetString(2) != "Posted" ||
            !versioned && request.OccurredAt < reader.GetDateTimeOffset(3) ||
            versioned && original.Lines.Skip(skip).Any(line => line.Withholding is not null || line.FinancialConceptId is not null) ||
            !legacyJournal && (effects is null ||
                (financial ? !versioned && effects.Positions.Count == 0 || effects.Positions.Any(item =>
                    item.EffectKind != "Open" && !(versioned && version > 0 && item.EffectKind == "Cancellation") ||
                    item.SubledgerKind is not ("Payable" or "Receivable")) : effects.Positions.Count != 0) ||
                effects.Payments.Count != 0 || effects.CreditApplications.Count != 0 || !versioned && effects.DirectMovements.Count != 0 ||
                effects.Unapplications?.Count > 0))
            throw new AccountingConflictException("El original tiene efectos financieros o fiscales, o su asiento no permite anulación contable simple.");
        var openings = (effects?.Positions ?? []).Where(item => item.EffectKind == "Open").ToDictionary(item => item.SourceLineId);
        var movements = (effects?.DirectMovements ?? []).ToDictionary(item => item.SourceLineId);
        var reversedMovements = new List<VoucherFinancialMoneyMovement>();
        var inverses = new List<ManualVoucherLineRequest>();
        await reader.NextResultAsync(token);
        var number = 0;
        while (await reader.ReadAsync(token))
        {
            if (skip-- > 0) continue;
            if (!versioned && number >= request.Lines.Count)
                throw new AccountingConflictException("Las partidas de la anulación no coinciden con el asiento original.");
            var sourceLineId = reader.IsDBNull(7) ? (Guid?)null : reader.GetGuid(7);
            var opening = sourceLineId is { } id ? openings.GetValueOrDefault(id) : null;
            if (versioned)
            {
                var movement = sourceLineId is { } lineId ? movements.GetValueOrDefault(lineId) : null;
                if (movement is not null)
                    reversedMovements.Add(movement with { MovementId = ids.NewId(), AccountId = reader.GetGuid(0),
                        Amount = -movement.Amount, GroupId = movement.SourceLineId });
                inverses.Add(new(reader.GetGuid(0), NullableId(reader, 1), NullableId(reader, 2), reader.GetString(3),
                    reader.GetDecimal(5), reader.GetDecimal(4), BaseAmount: reader.IsDBNull(6) ? null : -reader.GetDecimal(6),
                    LineId: sourceLineId ?? ids.NewId(), PartySiteId: opening?.PartySiteId, Reference: movement?.Reference,
                    ExistingPosition: opening is null ? null : new(opening.SubledgerKind, opening.PositionId)));
                number++;
                continue;
            }
            var inverse = request.Lines[number++];
            if (inverse.AccountId != reader.GetGuid(0) ||
                inverse.PartyId != (reader.IsDBNull(1) ? null : reader.GetGuid(1)) ||
                inverse.CostCenterId != (reader.IsDBNull(2) ? null : reader.GetGuid(2)) ||
                inverse.Description != reader.GetString(3) ||
                inverse.Debit != reader.GetDecimal(5) || inverse.Credit != reader.GetDecimal(4) ||
                correction && inverse.BaseAmount != (reader.IsDBNull(6) ? (decimal?)null : -reader.GetDecimal(6)) ||
                financial && inverse.LineId != sourceLineId ||
                inverse.ExistingPosition != (opening is null ? null : new(opening.SubledgerKind, opening.PositionId)) ||
                inverse.PartySiteId != opening?.PartySiteId || inverse.FinancialGroupId is not null)
                throw new AccountingConflictException("La reversión debe invertir exactamente las partidas del asiento original.");
        }
        if (versioned && (number + request.Lines.Count > 500 ||
            inverses.Select(line => line.LineId).Intersect(request.Lines.Select(line => line.LineId)).Any()))
            throw new AccountingValidationException("Las partidas deben tener identificadores nuevos y no superar 500 entre ambas versiones.");
        if (number < 2 || !versioned && (correction ? request.Lines.Count - number < 2 : number != request.Lines.Count))
            throw new AccountingConflictException("La reversión requiere todas las partidas del asiento original.");
        return (number, openings.Values.ToArray(), inverses, version, reversedMovements);
    }
}
