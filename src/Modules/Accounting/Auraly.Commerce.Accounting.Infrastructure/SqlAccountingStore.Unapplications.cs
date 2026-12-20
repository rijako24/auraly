using System.Data;
using System.Text.Json;
using Auraly.Commerce.Accounting.Application;
using Auraly.Commerce.Accounting.Contracts;
using Microsoft.Data.SqlClient;

namespace Auraly.Commerce.Accounting.Infrastructure;

public sealed partial class SqlAccountingStore
{
    private async Task<ConfirmManualAccountingVoucherRequest> PrepareReceiptReallocationAsync(SqlConnection connection,
        SqlTransaction transaction, AccountingUserIdentity user, ConfirmManualAccountingVoucherRequest request,
        CancellationToken token)
    {
        var paymentId = request.ReallocatedReceiptId!.Value;
        if (request.ReversesDocumentId != paymentId || request.MainPartyId is not { } partyId)
            throw new AccountingValidationException("Identifica el recaudo original y su tercero.");
        var context = await ValidateVoucherDimensionsAsync(connection, transaction, user,
            request.Lines.Select(ToCapturedVoucherLine).ToArray(), request.OccurredAt, request.ConceptCode,
            final: true, token, mainPartyId: partyId, financialCapture: true, voucherTypeCode: "Accounting");
        var positions = context!.Positions.ToDictionary(item => item.PositionId);
        var reversals = new List<VoucherFinancialUnapplication>();
        var applications = new List<VoucherFinancialPositionEffect>();
        foreach (var line in request.Lines)
        {
            if (line.ExistingPosition is not { SubledgerKind: "Receivable" } link || !positions.TryGetValue(link.SubledgerId, out var position) ||
                position.OpeningIssue is not null || position.PartyId != partyId || line.PartyId != partyId ||
                position.CurrencyCode != "COP" || position.AccountId != line.AccountId)
                throw new AccountingConflictException("Selecciona obligaciones del tercero con su auxiliar original en esta sede.");
            if (position.OccurredAt.ToOffset(request.OccurredAt.Offset).Date > request.OccurredAt.Date)
                throw new AccountingConflictException("La fecha de corrección debe ser igual o posterior a la apertura contable de cada documento.");
            var lineId = line.LineId!.Value;
            if (link.ReversesTransactionId is { } originId)
                reversals.Add(new(ids.NewId(), request.VoucherId, "Receivable", position.PositionId, originId, lineId,
                    null, null, line.Debit, "ReceiptReallocation"));
            else
                applications.Add(new(ids.NewId(), request.VoucherId, "Reapplication", "Receivable", lineId,
                    position.PositionId, line.AccountId, partyId, position.RoleId, position.PartySiteId, line.Credit, null));
        }
        await using var command = new SqlCommand("""
            DECLARE @EntryId uniqueidentifier,@Total decimal(19,4),@SessionId uniqueidentifier,@PeriodId uniqueidentifier,
              @PaidAt datetimeoffset(7);
            SELECT @EntryId=entry.EntryId,@Total=payment.TotalAmount,@SessionId=payment.WorkSessionId,
              @PeriodId=entry.PeriodId,@PaidAt=payment.PaidAt
            FROM dbo.CustomerPayments payment WITH(UPDLOCK,HOLDLOCK)
            JOIN accounting.PortfolioPaymentOrigins origin ON origin.PaymentId=payment.PaymentId AND origin.SubledgerKind=N'Receivable'
              AND origin.BusinessId=@BusinessId AND origin.TenantId=@TenantId
            JOIN dbo.AccountingEntries entry ON entry.TenantId=@TenantId AND entry.BusinessId=@BusinessId
              AND entry.SourceDocumentId=origin.SourceDocumentId AND entry.SourceDocumentType=origin.SourceDocumentType
            WHERE payment.PaymentId=@PaymentId AND payment.BusinessId=@BusinessId AND payment.Status=N'Processed';
            IF @EntryId IS NULL OR CONVERT(date,SWITCHOFFSET(@PaidAt,DATEPART(TZOFFSET,@Date)))>CONVERT(date,@Date)
              THROW 51848,N'El recaudo original debe estar contabilizado y tener una fecha anterior o igual.',1;
            IF NOT EXISTS(SELECT 1 FROM dbo.AccountingPeriods WHERE TenantId=@TenantId AND PeriodId=@PeriodId AND Status=N'Open')
              THROW 51848,N'El período del recaudo original está cerrado.',1;
            IF @SessionId IS NOT NULL AND NOT EXISTS(SELECT 1 FROM dbo.WorkSessions WITH(UPDLOCK,HOLDLOCK)
              WHERE WorkSessionId=@SessionId AND BusinessId=@BusinessId AND Status=N'Open')
              THROW 51848,N'La sesión original del recaudo está cerrada.',1;
            IF EXISTS(SELECT 1 FROM accounting.BankReconciliationAllocations WHERE EntryId=@EntryId AND ReversedAt IS NULL)
              THROW 51848,N'El recaudo tiene una conciliación bancaria vigente.',1;
            IF EXISTS(SELECT 1 FROM dbo.AccountingEntryLines line
              WHERE line.EntryId=@EntryId AND line.Credit>0
                AND (line.CostCenterId IS NULL OR line.CostCenterId<>@CostCenterId))
              THROW 51848,N'Usa el centro de costo de las aplicaciones del recibo original. Las aplicaciones con varios centros requieren una corrección por separado.',1;
            DECLARE @Reversals TABLE(TransactionId uniqueidentifier PRIMARY KEY,PositionId uniqueidentifier,Amount decimal(19,4));
            INSERT @Reversals SELECT ReversesTransactionId,PositionId,Amount FROM OPENJSON(@ReversalsJson)
              WITH(ReversesTransactionId uniqueidentifier,PositionId uniqueidentifier,Amount decimal(19,4));
            IF @Total<>@TotalApplications OR @Total<>COALESCE((SELECT SUM(Amount) FROM @Reversals),0)
              OR EXISTS(SELECT 1 FROM @Reversals input WHERE NOT EXISTS(SELECT 1 FROM accounting.AppliedPortfolioPayments original
                WHERE original.PaymentId=@PaymentId AND original.SubledgerKind=N'Receivable' AND original.BusinessId=@BusinessId
                  AND original.TenantId=@TenantId AND original.TransactionId=input.TransactionId
                  AND original.PositionId=input.PositionId AND original.Amount=input.Amount))
              THROW 51848,N'El importe del recibo o sus aplicaciones originales cambió.',1;
            """, connection, transaction);
        command.Parameters.AddWithValue("@TenantId", user.TenantId);
        command.Parameters.AddWithValue("@BusinessId", user.BusinessId);
        command.Parameters.AddWithValue("@PaymentId", paymentId);
        command.Parameters.AddWithValue("@Date", request.OccurredAt);
        command.Parameters.AddWithValue("@CostCenterId", request.Lines[0].CostCenterId!.Value);
        command.Parameters.AddWithValue("@TotalApplications", applications.Sum(item => item.Amount));
        command.Parameters.Add("@ReversalsJson", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(reversals);
        await command.ExecuteNonQueryAsync(token);
        return request with { FinancialEffects = new(user.UserId, [], applications, [], [], reversals) };
    }

    public async Task<PaymentCorrectionCandidate?> GetPaymentCorrectionAsync(AccountingUserIdentity user,
        string kind, Guid paymentId, CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("""
            SELECT TOP (101) original.PositionId,original.TransactionId,opening.AccountId,account.Code,account.Name,
              original.PartyId,original.PartyName,original.PartyIdentification,original.PartySiteId,
              original.DocumentNumber,original.CurrencyCode,available.AvailableAmount,opening.Issue,
              obligation.PendingCancellationCount,obligation.SourceCancelled,
              CASE WHEN @Kind=N'Payable' AND EXISTS(
                SELECT 1 FROM dbo.SupplierPaymentApplications application
                WHERE application.PaymentId=@PaymentId AND application.PayableId=original.PositionId
                  AND application.FinancialDiscountEarned IS NOT NULL)
                THEN CONVERT(bit,1) ELSE CONVERT(bit,0) END FinancialDiscountDecided,
              original.Amount,origin.DocumentNumber
            FROM accounting.AppliedPortfolioPayments original
            JOIN accounting.PortfolioPaymentOrigins origin ON origin.PaymentId=original.PaymentId
              AND origin.SubledgerKind=original.SubledgerKind AND origin.BusinessId=original.BusinessId
              AND origin.TenantId=original.TenantId
            CROSS APPLY accounting.ObligationOpeningAccount(@TenantId,@BusinessId,@Kind,
              original.OpeningEntryId,original.OpeningEntryLineNumber,original.PartyId) opening
            LEFT JOIN dbo.AccountingAccounts account ON account.AccountId=opening.AccountId AND account.TenantId=@TenantId
            CROSS APPLY accounting.UnapplicationAvailability(@BusinessId,@Kind,original.TransactionId,original.Amount) available
            CROSS APPLY accounting.ObligationAvailability(@BusinessId,@Kind,original.PositionId,0,NULL) obligation
            WHERE original.PaymentId=@PaymentId AND original.SubledgerKind=@Kind
              AND original.BusinessId=@BusinessId AND original.TenantId=@TenantId
              AND original.PositionStatus<>N'Cancelled'
            ORDER BY original.PositionId,original.TransactionId;

            SELECT TOP (101) tender.AccountId,account.Code,account.Name,tender.MethodCode,tender.Amount,tender.LineNumber
            FROM dbo.SupplierPaymentTenders tender
            JOIN dbo.SupplierPayments payment ON payment.PaymentId=tender.PaymentId AND payment.BusinessId=@BusinessId
            LEFT JOIN dbo.AccountingAccounts account ON account.AccountId=tender.AccountId AND account.TenantId=@TenantId
            WHERE @Kind=N'Payable' AND tender.PaymentId=@PaymentId
            UNION ALL
            SELECT TOP (101) tender.AccountId,account.Code,account.Name,tender.MethodCode,tender.Amount,tender.LineNumber
            FROM dbo.CustomerPaymentTenders tender
            JOIN dbo.CustomerPayments payment ON payment.PaymentId=tender.PaymentId AND payment.BusinessId=@BusinessId
            LEFT JOIN dbo.AccountingAccounts account ON account.AccountId=tender.AccountId AND account.TenantId=@TenantId
            WHERE @Kind=N'Receivable' AND tender.PaymentId=@PaymentId
            ORDER BY LineNumber;

            IF @Kind=N'Receivable'
              SELECT payment.PaidAt, center.CostCenterId, center.Name, origin.SourceDocumentId
              FROM dbo.CustomerPayments payment
              JOIN accounting.PortfolioPaymentOrigins origin ON origin.PaymentId=payment.PaymentId
                AND origin.TenantId=@TenantId AND origin.BusinessId=@BusinessId AND origin.SubledgerKind=N'Receivable'
              JOIN dbo.AccountingEntries entry ON entry.TenantId=origin.TenantId AND entry.BusinessId=origin.BusinessId
                AND entry.SourceDocumentId=origin.SourceDocumentId AND entry.SourceDocumentType=origin.SourceDocumentType
              CROSS APPLY (SELECT MIN(CONVERT(char(36),line.CostCenterId)) CenterKey
                FROM dbo.AccountingEntryLines line WHERE line.EntryId=entry.EntryId AND line.Credit>0
                HAVING COUNT(*)=COUNT(line.CostCenterId) AND COUNT(DISTINCT line.CostCenterId)=1) original
              JOIN dbo.AccountingCostCenters center ON center.TenantId=@TenantId
                AND center.CostCenterId=CONVERT(uniqueidentifier,original.CenterKey)
              WHERE payment.PaymentId=@PaymentId AND payment.BusinessId=@BusinessId AND payment.Status=N'Processed';
            """, connection);
        command.Parameters.AddWithValue("@TenantId", user.TenantId);
        command.Parameters.AddWithValue("@BusinessId", user.BusinessId);
        command.Parameters.AddWithValue("@Kind", kind);
        command.Parameters.AddWithValue("@PaymentId", paymentId);
        var applications = new List<PaymentCorrectionApplication>();
        var tenders = new List<PaymentCorrectionTender>();
        decimal originalTotal = 0;
        string? documentNumber = null;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var original = new UnapplicationCandidate(NullableId(reader, 2), NullableText(reader, 3), NullableText(reader, 4),
                reader.GetGuid(5), reader.GetString(6), NullableText(reader, 7), NullableId(reader, 8),
                reader.GetString(9), reader.GetString(10), reader.GetDecimal(11), NullableText(reader, 12),
                CancellationPending: reader.GetInt32(13) > 0, SourceCancelled: reader.GetBoolean(14),
                FinancialDiscountDecided: reader.GetBoolean(15));
            applications.Add(new(reader.GetGuid(0), reader.GetGuid(1), original, reader.GetDecimal(16)));
            originalTotal += reader.GetDecimal(16);
            documentNumber = reader.GetString(17);
        }
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            tenders.Add(new(NullableId(reader, 0), NullableText(reader, 1), NullableText(reader, 2),
                reader.GetString(3), reader.GetDecimal(4)));
        if (await reader.NextResultAsync(cancellationToken) && await reader.ReadAsync(cancellationToken))
            return applications.Count == 0 ? null : new(paymentId, documentNumber!, originalTotal, applications, tenders,
                reader.GetDateTimeOffset(0), reader.GetGuid(1), reader.GetString(2), reader.GetGuid(3));
        return applications.Count == 0 ? null : new(paymentId, documentNumber!, originalTotal, applications, tenders);
    }

    public async Task<UnapplicationCandidate?> GetUnapplicationAsync(AccountingUserIdentity user,
        string kind, Guid positionId, Guid transactionId, CancellationToken cancellationToken)
    {
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("""
            SELECT opening.AccountId,account.Code,account.Name,original.PartyId,original.PartyName,original.PartyIdentification,
              original.PartySiteId,original.DocumentNumber,original.CurrencyCode,available.AvailableAmount,opening.Issue,
              original.CreditId,creditOpening.AccountId,creditAccount.Code,creditAccount.Name,creditOpening.Issue,
              obligation.PendingCancellationCount,obligation.SourceCancelled,
              CASE WHEN @Kind=N'Payable' AND EXISTS(
                SELECT 1 FROM dbo.PayableTransactions transactionValue
                JOIN dbo.SupplierPayments payment ON payment.PaymentId=transactionValue.SourceDocumentId
                  AND payment.BusinessId=@BusinessId
                JOIN dbo.SupplierPaymentApplications application ON application.PaymentId=payment.PaymentId
                  AND application.PayableId=original.PositionId
                WHERE transactionValue.PayableTransactionId=original.TransactionId
                  AND transactionValue.PayableId=original.PositionId
                  AND application.FinancialDiscountEarned IS NOT NULL)
                THEN CONVERT(bit,1) ELSE CONVERT(bit,0) END FinancialDiscountDecided
            FROM accounting.AppliedPortfolioSettlements original
            CROSS APPLY accounting.ObligationOpeningAccount(@TenantId,@BusinessId,@Kind,
              original.OpeningEntryId,original.OpeningEntryLineNumber,original.PartyId) opening
            LEFT JOIN dbo.AccountingAccounts account ON account.AccountId=opening.AccountId AND account.TenantId=@TenantId
            OUTER APPLY (SELECT selected.* FROM accounting.ObligationOpeningAccount(@TenantId,@BusinessId,
              CASE @Kind WHEN N'Payable' THEN N'SupplierCredit' ELSE N'CustomerCredit' END,
              original.CreditOpeningEntryId,original.CreditOpeningEntryLineNumber,original.PartyId) selected
              WHERE original.CreditId IS NOT NULL) creditOpening
            LEFT JOIN dbo.AccountingAccounts creditAccount ON creditAccount.AccountId=creditOpening.AccountId AND creditAccount.TenantId=@TenantId
            CROSS APPLY accounting.UnapplicationAvailability(@BusinessId,@Kind,original.TransactionId,original.Amount) available
            CROSS APPLY accounting.ObligationAvailability(@BusinessId,@Kind,original.PositionId,0,NULL) obligation
            WHERE original.TransactionId=@TransactionId AND original.PositionId=@PositionId AND original.SubledgerKind=@Kind
              AND original.BusinessId=@BusinessId AND original.TenantId=@TenantId AND original.PositionStatus<>N'Cancelled';
            """, connection);
        command.Parameters.AddWithValue("@TenantId", user.TenantId);
        command.Parameters.AddWithValue("@BusinessId", user.BusinessId);
        command.Parameters.AddWithValue("@Kind", kind);
        command.Parameters.AddWithValue("@PositionId", positionId);
        command.Parameters.AddWithValue("@TransactionId", transactionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var result = new UnapplicationCandidate(NullableId(reader, 0),
            NullableText(reader, 1), NullableText(reader, 2), reader.GetGuid(3), reader.GetString(4),
            NullableText(reader, 5), NullableId(reader, 6), reader.GetString(7), reader.GetString(8), reader.GetDecimal(9), NullableText(reader, 10),
            reader.IsDBNull(11) ? null : new(reader.GetGuid(11), NullableId(reader, 12), NullableText(reader, 13), NullableText(reader, 14), NullableText(reader, 15)),
            reader.GetInt32(16) > 0, reader.GetBoolean(17), reader.GetBoolean(18));
        if (await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("The applied payment transaction has ambiguous opening or application evidence.");
        return result;
    }
}
