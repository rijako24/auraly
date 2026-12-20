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
        var (inverseCount, originalOpenings) = await ValidateJournalCancellationAsync(connection, transaction, user, request, token);
        await ValidateVoucherDimensionsAsync(connection, transaction, user,
            request.Lines.Take(inverseCount).Select(ToCapturedVoucherLine).ToArray(),
            request.OccurredAt, request.ConceptCode, final: true, token, historicalReversal: true);
        var replacement = request with { Lines = request.Lines.Skip(inverseCount).ToArray() };
        var context = await ValidateVoucherDimensionsAsync(connection, transaction, user,
            replacement.Lines.Select(ToCapturedVoucherLine).ToArray(), request.OccurredAt, request.ConceptCode,
            final: true, token, mainPartyId: request.MainPartyId, financialCapture: true, voucherTypeCode: "Accounting");
        if (context!.Accounts.Any(account => account.Function is not ("General" or "Payable" or "Receivable")))
            throw new AccountingConflictException("La corrección de la obligación admite auxiliares de diario y cartera.");
        var effects = AccountingVoucherFinancialValidation.Normalize(user, replacement, context, ids);
        if (effects.Payments.Count > 0 || effects.CreditApplications.Count > 0 || effects.DirectMovements.Count > 0 ||
            effects.Unapplications?.Count > 0 || effects.Positions.Any(item => item.EffectKind != "Open" ||
                item.SubledgerKind is not ("Payable" or "Receivable")))
            throw new AccountingConflictException("La corrección de una obligación admite nuevas aperturas y partidas de diario.");
        var reversals = originalOpenings.Select(opening => opening with
        {
            EffectId = ids.NewId(), GroupId = opening.SourceLineId, EffectKind = "Cancellation", DueDate = null,
            DocumentReference = null, SupplierTermDays = null
        });
        return request with { FinancialEffects = effects with { Positions = [.. reversals, .. effects.Positions] } };
    }

    private static async Task<(int InverseCount, IReadOnlyList<VoucherFinancialPositionEffect> Openings)> ValidateJournalCancellationAsync(SqlConnection connection,
        SqlTransaction transaction, AccountingUserIdentity user,
        ConfirmManualAccountingVoucherRequest request, CancellationToken token)
    {
        await using var command = new SqlCommand("""
            SELECT source.PayloadJson,entry.EntryId,job.Status,source.OccurredAt,
                   CONVERT(bit,CASE WHEN EXISTS(
                     SELECT 1 FROM dbo.AccountingPeriods period WITH(HOLDLOCK)
                     WHERE period.TenantId=source.TenantId AND period.Status=N'Open'
                       AND CONVERT(date,source.OccurredAt) BETWEEN period.StartsOn AND period.EndsOn
                   ) THEN 1 ELSE 0 END)
            FROM dbo.AccountingSourceDocuments source
            JOIN dbo.AccountingPostingJobs job ON job.SourceDocumentId=source.SourceDocumentId
              AND job.SourceDocumentType=source.SourceDocumentType AND job.TenantId=source.TenantId
              AND job.BusinessId=source.BusinessId
            JOIN dbo.AccountingEntries entry ON entry.SourceDocumentId=source.SourceDocumentId
              AND entry.SourceDocumentType=source.SourceDocumentType AND entry.TenantId=source.TenantId
              AND entry.BusinessId=source.BusinessId
            WHERE source.SourceDocumentId=@OriginalId AND source.SourceDocumentType=N'ManualAccountingVoucher'
              AND source.TenantId=@TenantId AND source.BusinessId=@BusinessId
              AND source.ReversesDocumentId IS NULL;
            SELECT line.AccountId,line.PartyId,line.CostCenterId,line.Description,line.Debit,line.Credit,line.BaseAmount,line.SourceLineId
            FROM dbo.AccountingEntryLines line
            JOIN dbo.AccountingEntries entry ON entry.EntryId=line.EntryId
              AND entry.SourceDocumentId=@OriginalId AND entry.SourceDocumentType=N'ManualAccountingVoucher'
              AND entry.TenantId=@TenantId AND entry.BusinessId=@BusinessId
            ORDER BY line.LineNumber;
            """, connection, transaction);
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
        if (original is not { PayloadVersion: 4, VoucherTypeCode: "Accounting", FiscalCapture: null } ||
            original.BusinessId != user.BusinessId || original.VoucherId != request.ReversesDocumentId ||
            original.MainPartyId != request.MainPartyId || reader.GetString(2) != "Posted" ||
            request.OccurredAt < reader.GetDateTimeOffset(3) || effects is null ||
            (financial ? effects.Positions.Count == 0 || effects.Positions.Any(item => item.EffectKind != "Open" ||
                item.SubledgerKind is not ("Payable" or "Receivable")) : effects.Positions.Count != 0) || effects.Payments.Count != 0 ||
            effects.CreditApplications.Count != 0 || effects.DirectMovements.Count != 0 ||
            effects.Unapplications?.Count > 0)
            throw new AccountingConflictException("El original tiene efectos financieros o fiscales, o su asiento no permite anulación contable simple.");
        var openings = effects.Positions.ToDictionary(item => item.SourceLineId);
        await reader.NextResultAsync(token);
        var number = 0;
        while (await reader.ReadAsync(token))
        {
            if (number >= request.Lines.Count)
                throw new AccountingConflictException("Las partidas de la anulación no coinciden con el asiento original.");
            var inverse = request.Lines[number++];
            var sourceLineId = reader.IsDBNull(7) ? (Guid?)null : reader.GetGuid(7);
            var opening = sourceLineId is { } id ? openings.GetValueOrDefault(id) : null;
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
        if (number < 2 || (correction ? request.Lines.Count - number < 2 : number != request.Lines.Count))
            throw new AccountingConflictException("La reversión requiere todas las partidas del asiento original.");
        return (number, effects.Positions);
    }
}
