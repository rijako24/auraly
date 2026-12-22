using System.Data;
using System.Text.Json;
using Auraly.Application.DocumentProcessing;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.BuildingBlocks.Application.Synchronization;
using Auraly.Commerce.Accounting.Application;
using Auraly.Commerce.Accounting.Contracts;
using Auraly.Commerce.Accounting.Domain;
using Auraly.Commerce.Payroll.Contracts;
using Auraly.Contracts.Inventory;
using Auraly.Contracts.Dispatching;
using Auraly.Contracts.Expenses;
using Auraly.Contracts.Payables;
using Auraly.Contracts.Purchasing;
using Auraly.Contracts.Receivables;
using Auraly.Contracts.Returns;
using Auraly.Contracts.Sales;
using Auraly.Contracts.WorkSessions;
using Microsoft.Data.SqlClient;

namespace Auraly.Commerce.Accounting.Infrastructure;

public sealed partial class SqlAccountingPostingProcessor(
    AccountingSqlConnectionFactory connections,
    IAuralyIdGenerator ids,
    TimeProvider timeProvider,
    IPosSynchronizationOutboxDispatcher synchronization,
    IAccountingPostingCompletionObserver completion)
{
    public async Task<Guid?> ProcessAsync(
        Guid documentId,
        string documentType,
        Guid businessId,
        CancellationToken cancellationToken)
    {
        if (!AccountingProcessingPolicy.Supports(documentType)) return null;
        await using var connection = connections.Create();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(
            IsolationLevel.Serializable, cancellationToken);
        try
        {
            var source = await LoadSourceEnvelopeAsync(
                connection, transaction, documentId, documentType, businessId,
                cancellationToken);
            if (source is null)
                throw new InvalidOperationException(
                    "The completed document has no immutable accounting source.");

            if (source.IsHeldForDispatch)
            {
                await transaction.CommitAsync(cancellationToken);
                return null;
            }
            var status = source.PostingStatus;
            if (status is AccountingPostingStatuses.Posted or
                AccountingPostingStatuses.CommercialEffectsApplied)
            {
                await transaction.CommitAsync(cancellationToken);
                await synchronization.DispatchPendingAsync(
                    source.TenantId, source.BusinessId, CancellationToken.None);
                await completion.ObserveAsync(source.TenantId, source.BusinessId, source.DocumentId, source.DocumentType, CancellationToken.None);
                return null;
            }

            if (!source.AccountingEntryRequired)
            {
                var commercialSource = await ResolveConfiguredPaymentMethodsAsync(connection, transaction, source, timeProvider.GetUtcNow(), cancellationToken);
                if (commercialSource is null)
                {
                    await MarkPendingConfigurationAsync(connection, transaction, source,
                        "PaymentMethodConfigurationMissing", "La forma de pago no tiene una cuenta vigente válida para esta operación.", cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return null;
                }
                source = commercialSource;
                await ApplyFinancialEffectsAsync(
                    connection, transaction, source, cancellationToken);
                var readyDispatch = await CompletePostingAsync(connection, transaction, source,
                    AccountingPostingStatuses.CommercialEffectsApplied, timeProvider.GetUtcNow(), cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                await synchronization.DispatchPendingAsync(
                    source.TenantId, source.BusinessId, CancellationToken.None);
                await completion.ObserveAsync(source.TenantId, source.BusinessId, source.DocumentId, source.DocumentType, CancellationToken.None);
                return readyDispatch;
            }

            var bankResolution = await ResolveBankAccountsAsync(connection, transaction, source, cancellationToken);
            source = bankResolution.Source;
            if (bankResolution.Missing)
            {
                await MarkPendingConfigurationAsync(connection, transaction, source, "BankAccountConfigurationMissing",
                    source.DocumentType is "PayablePayment" or "ReceivablePayment"
                        ? "No se aplicó el pago/recaudo. La cuenta bancaria no tiene un auxiliar único y válido para esta sede y transferencia. Revisa el PUC y vuelve a procesar."
                        : "El documento no se contabilizó: falta un auxiliar bancario único y válido para la sede y transferencia. Revisa el PUC y vuelve a procesar.",
                    cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return null;
            }

            // Freeze before validation/savepoint so configuration retries keep their classification.
            var costCenterId = await ResolveAndFreezeCostCenterAsync(
                connection, transaction, source, cancellationToken);
            var periodId = await FindOpenPeriodAsync(
                connection, transaction, source.TenantId,
                DateOnly.FromDateTime(source.OccurredAt.Date), cancellationToken);
            if (periodId is null)
            {
                await MarkPendingConfigurationAsync(connection, transaction, source,
                    "OpenPeriodMissing",
                    "No hay un período contable abierto que incluya la fecha del documento.",
                    cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return null;
            }

            transaction.Save("BeforeFinancialEffects");
            var configuredSource = await ResolveConfiguredPaymentMethodsAsync(connection, transaction, source, timeProvider.GetUtcNow(), cancellationToken);
            if (configuredSource is null)
            {
                transaction.Rollback("BeforeFinancialEffects");
                await MarkPendingConfigurationAsync(connection, transaction, source,
                    "PaymentMethodConfigurationMissing", source.DocumentType == WorkSessionAccountingDocumentTypes.ClosureReconciliation
                        ? "No se aplicó la conciliación. Revisa las formas de pago y la contabilización del cierre original."
                        : source.DocumentType == DispatchAccountingDocumentTypes.CashDifference
                            ? "No se aplicó la conciliación del despacho. Revisa sus formas de pago y la contabilización de las ventas y devoluciones originales."
                        : "La forma de pago no tiene una cuenta vigente válida para esta operación.", cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return null;
            }
            source = configuredSource;
            await ApplyFinancialEffectsAsync(
                connection, transaction, source, cancellationToken);

            var factsResult = source.DocumentType switch
            {
                "SalesInvoice" => FinancialFactsResult.Ready(
                    await LoadInvoiceFactsAsync(
                        connection, transaction, source, cancellationToken)),
                "ServiceInvoice" => FinancialFactsResult.Ready(
                    await LoadInvoiceFactsAsync(
                        connection, transaction, source, cancellationToken,
                        AccountingCategories.ServiceRevenue)),
                "SalesReceipt" => FinancialFactsResult.Ready(
                    await LoadInvoiceFactsAsync(
                        connection, transaction, source, cancellationToken)),
                "SalesReturn" => await LoadReturnFactsAsync(
                    connection, transaction, source, cancellationToken),
                "SalesDebitNote" => FinancialFactsResult.Ready(
                    await LoadDebitNoteFactsAsync(
                        connection, transaction, source, cancellationToken)),
                "GoodsReceipt" => await LoadGoodsReceiptFactsAsync(
                    connection, transaction, source, cancellationToken),
                "GoodsReceiptCostDocument" => await LoadGoodsReceiptCostDocumentFactsAsync(
                    connection, transaction, source, cancellationToken),
                "GoodsReceiptCostRevision" => await LoadGoodsReceiptCostRevisionFactsAsync(
                    connection, transaction, source, cancellationToken),
                "Expense" => await LoadExpenseFactsAsync(
                    connection, transaction, source, cancellationToken),
                "ExpenseCancellation" => await LoadExpenseCancellationFactsAsync(
                    connection, transaction, source, cancellationToken),
                "PurchaseReturn" => await LoadPurchaseReturnFactsAsync(
                    connection, transaction, source, cancellationToken),
                "PayablePayment" => await LoadPayablePaymentFactsAsync(
                    connection, transaction, source, cancellationToken),
                "ReceivablePayment" => await LoadReceivablePaymentFactsAsync(
                    connection, transaction, source, cancellationToken),
                "PreexistingReceivable" =>
                    await LoadPreexistingReceivableFactsAsync(connection,transaction,source,cancellationToken),
                "CashReceipt" or "CashDisbursement" =>
                    await LoadCashMovementFactsAsync(
                        connection, transaction, source, cancellationToken),
                "RestaurantTip" or "RestaurantTipReversal" =>
                    await LoadRestaurantTipFactsAsync(
                        connection, transaction, source, cancellationToken),
                "RestaurantTipSettlement" =>
                    FinancialFactsResult.Ready(await LoadRestaurantTipSettlementFactsAsync(
                        connection, transaction, source, cancellationToken)),
                AccountingManualDocumentTypes.AccountAdjustment =>
                    await LoadAccountAdjustmentFactsAsync(
                        connection, transaction, source, cancellationToken),
                AccountingManualDocumentTypes.ManualVoucher =>
                    await LoadManualVoucherFactsAsync(connection, transaction, source, cancellationToken),
                AccountingManualDocumentTypes.OpeningBalance =>
                    await LoadOpeningBalanceFactsAsync(connection, transaction, source, cancellationToken),
                WorkSessionAccountingDocumentTypes.CashDifference =>
                    FinancialFactsResult.Ready(LoadWorkSessionCashDifferenceFacts(source)),
                WorkSessionAccountingDocumentTypes.ClosureReconciliation =>
                    FinancialFactsResult.Ready(LoadWorkSessionClosureReconciliationFacts(source)),
                DispatchAccountingDocumentTypes.CashDifference =>
                    FinancialFactsResult.Ready(LoadDispatchCashDifferenceFacts(source)),
                PayrollAccountingDocumentTypes.Accrual or
                PayrollAccountingDocumentTypes.Adjustment =>
                    await LoadPayrollFactsAsync(connection,transaction,source,cancellationToken),
                PayrollAccountingDocumentTypes.Payment =>
                    await LoadPayrollPaymentFactsAsync(connection, transaction, source, cancellationToken),
                PayrollAccountingDocumentTypes.ContributionPayment =>
                    await LoadPayrollContributionPaymentFactsAsync(connection, transaction, source, cancellationToken),
                InventoryDocumentTypes.StockCount or
                InventoryDocumentTypes.Adjustment or
                InventoryDocumentTypes.Damage or
                InventoryDocumentTypes.Conversion or
                InventoryDocumentTypes.Production =>
                    await LoadInventoryOperationFactsAsync(
                        connection, transaction, source, cancellationToken),
                InventoryDocumentTypes.TransferReceipt =>
                    await LoadTransferLossFactsAsync(
                        connection, transaction, source, cancellationToken),
                _ => throw new InvalidOperationException(
                    $"Document type '{source.DocumentType}' is not supported for accounting.")
            };
            if (factsResult.Facts is null)
            {
                transaction.Rollback("BeforeFinancialEffects");
                await MarkPendingConfigurationAsync(
                    connection, transaction, source,
                    factsResult.ErrorCode!, factsResult.ErrorMessage!,
                    cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return null;
            }

            var facts = factsResult.Facts;
            var accountIds = await ResolveAccountsAsync(
                connection, transaction, source, facts.RequiredCategories,
                cancellationToken);
            var missing = facts.RequiredCategories
                .Where(category => !accountIds.ContainsKey(category))
                .OrderBy(category => category, StringComparer.Ordinal)
                .ToArray();
            if (missing.Length > 0)
            {
                transaction.Rollback("BeforeFinancialEffects");
                await MarkPendingConfigurationAsync(connection, transaction, source,
                    "AccountMappingMissing",
                    (source.DocumentType == "PayablePayment" ? "El pago no se realizó. " :
                        source.DocumentType == "ReceivablePayment" ? "El recaudo no se realizó. " : "") +
                    $"Faltan cuentas contables válidas para: {string.Join(", ", missing)}. Revisa la configuración y vuelve a procesar.",
                    cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return null;
            }

            var proposedLines = facts.BuildLines(accountIds, costCenterId).ToArray();
            if ((source.DocumentType is WorkSessionAccountingDocumentTypes.ClosureReconciliation or DispatchAccountingDocumentTypes.CashDifference) && proposedLines.Length == 0)
            {
                // Evidence-only corrections, including another form using the
                // same account, have no journal. Still complete their one job
                // and retain the actual form binding for audit and replay.
                await CompletePostingAsync(connection, transaction, source,
                    AccountingPostingStatuses.CommercialEffectsApplied, timeProvider.GetUtcNow(), cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                await synchronization.DispatchPendingAsync(
                    source.TenantId, source.BusinessId, CancellationToken.None);
                await completion.ObserveAsync(source.TenantId, source.BusinessId, source.DocumentId, source.DocumentType, CancellationToken.None);
                return null;
            }
            // A free receipt can move physical units without a monetary effect.
            // Complete its existing job; never fabricate zero-valued journal lines.
            if ((source.DocumentType is PurchasingDocumentTypes.GoodsReceipt or
                PurchasingDocumentTypes.GoodsReceiptCostRevision) &&
                facts.Total == 0m && proposedLines.Length == 0)
            {
                await CompletePostingAsync(connection, transaction, source,
                    AccountingPostingStatuses.CommercialEffectsApplied, timeProvider.GetUtcNow(), cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                await synchronization.DispatchPendingAsync(
                    source.TenantId, source.BusinessId, CancellationToken.None);
                await completion.ObserveAsync(source.TenantId, source.BusinessId, source.DocumentId, source.DocumentType, CancellationToken.None);
                return null;
            }
            if (proposedLines.Any(line => line.CostCenterId is null || line.CostCenterId == Guid.Empty))
            {
                transaction.Rollback("BeforeFinancialEffects");
                var original = source.DocumentType is "SalesReturn" or "PurchaseReturn" or "RestaurantTipReversal";
                await MarkPendingConfigurationAsync(connection, transaction, source,
                    original ? "OriginalCostCenterMissing" : "CostCenterMissing",
                    original ? "Revisa el centro de costo del documento original."
                        : "Hay partidas sin centro de costo en el documento de origen.", cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return null;
            }
            if (source.DocumentType == "PurchaseReturn" &&
                PurchaseReturnContractSerializer.Deserialize(source.PayloadJson).ReplacesReturnId is { } previousReturnId)
            {
                var reversal = await LoadPurchaseReturnReversalAsync(connection, transaction, source,
                    previousReturnId, proposedLines.Length, cancellationToken);
                proposedLines = [.. proposedLines, .. reversal];
            }
            var lines = AccountingJournal.Validate(proposedLines);
            var readyDispatchOperationId = await InsertEntryAsync(
                connection, transaction, source, periodId.Value, facts.Description,
                lines, cancellationToken);
            if (source.DocumentType == AccountingManualDocumentTypes.OpeningBalance)
                await CompleteOpeningActivationAsync(
                    connection, transaction, source, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            await synchronization.DispatchPendingAsync(
                source.TenantId, source.BusinessId, CancellationToken.None);
            await completion.ObserveAsync(source.TenantId, source.BusinessId, source.DocumentId, source.DocumentType, CancellationToken.None);
            return readyDispatchOperationId;
        }
        catch (Exception error)
        {
            if (transaction.Connection is not null)
                await transaction.RollbackAsync(CancellationToken.None);
            await RecordTechnicalFailureAsync(
                documentId, documentType, businessId, error, CancellationToken.None);
            throw;
        }
    }

    private async Task RecordTechnicalFailureAsync(
        Guid documentId, string documentType, Guid businessId, Exception error,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = connections.Create();
            await connection.OpenAsync(cancellationToken);
            await using var command = new SqlCommand("""
                UPDATE dbo.AccountingPostingJobs
                SET Status=N'Pending',AttemptCount=AttemptCount+1,
                    LastAttemptAt=@Now,LastErrorCode=N'TechnicalProcessingFailure',
                    LastErrorMessage=@Message
                WHERE SourceDocumentId=@DocumentId
                  AND SourceDocumentType=@DocumentType
                  AND BusinessId=@BusinessId
                  AND Status NOT IN(N'Posted',N'CommercialEffectsApplied');
                """, connection);
            command.Parameters.AddWithValue("@Now", timeProvider.GetUtcNow());
            var summary = documentType switch
            {
                "PayablePayment" => "No se aplicó el pago ni sus movimientos. ",
                "ReceivablePayment" => "No se aplicó el recaudo ni sus movimientos. ",
                AccountingManualDocumentTypes.ManualVoucher => "El comprobante no se aplicó; sus movimientos se revirtieron. ",
                _ => ""
            };
            var message = summary + SafeErrorMessage(error);
            command.Parameters.AddWithValue("@Message", message.Length <= 1000 ? message : message[..1000]);
            command.Parameters.AddWithValue("@DocumentId", documentId);
            command.Parameters.AddWithValue("@DocumentType", documentType);
            command.Parameters.AddWithValue("@BusinessId", businessId);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (Exception recordingError)
        {
            // Preserve the original processing exception. The transport still
            // retries/dead-letters it and operational logs retain both failures.
            error.Data["AccountingFailurePersistence"] = recordingError.GetType().Name;
        }
    }

    private static string SafeErrorMessage(Exception error)
    {
        var message = string.IsNullOrWhiteSpace(error.Message)
            ? error.GetType().Name
            : error.Message.Trim();
        return message.Length <= 1000 ? message : message[..1000];
    }

    private static async Task<SourceEnvelope?> LoadSourceEnvelopeAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid documentId,
        string documentType,
        Guid businessId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT a.TenantId,a.BusinessId,a.SourceDocumentId,
                   a.SourceDocumentType,a.SourcePayloadHash,a.OccurredAt,s.PayloadJson,
                   a.ResolvedCostCenterId,a.AccountingEntryRequired,
                   CONVERT(bit,CASE WHEN a.AccountingEntryRequired=1 AND a.Status IN(N'Pending',N'AccountingPendingConfiguration') AND
                     (a.SourceDocumentType=N'RestaurantTipReversal' OR EXISTS(
                       SELECT 1 FROM accounting.AccountingBankReferences(s.PayloadJson))) THEN 1 ELSE 0 END),a.Status,
                   CONVERT(bit,CASE WHEN a.SourceDocumentType=N'Expense' AND EXISTS(
                     SELECT 1 FROM dispatch.UnreleasedExpenses held
                     WHERE held.BusinessId=a.BusinessId AND held.ExpenseId=a.SourceDocumentId) THEN 1 ELSE 0 END)
            FROM dbo.AccountingPostingJobs a WITH (UPDLOCK,HOLDLOCK)
            INNER JOIN dbo.AccountingSourceDocuments s
              ON s.SourceDocumentId=a.SourceDocumentId
             AND s.SourceDocumentType=a.SourceDocumentType
             AND s.BusinessId=a.BusinessId
             AND s.TenantId=a.TenantId
             AND s.PayloadHash=a.SourcePayloadHash
            WHERE a.SourceDocumentId=@DocumentId
              AND a.SourceDocumentType=@DocumentType
              AND a.BusinessId=@BusinessId;
            """;
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@DocumentId", documentId);
        command.Parameters.AddWithValue("@DocumentType", documentType);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        // A large payroll source must not be buffered as an entire asynchronous
        // SQL row. Stream its one payload field, in column order, in this read.
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess,cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var tenantId=reader.GetGuid(0);var sourceBusinessId=reader.GetGuid(1);var sourceId=reader.GetGuid(2);
        var sourceType=reader.GetString(3);var hash=(byte[])reader[4];
        if(reader.IsDBNull(5))return null;
        var occurredAt=reader.GetDateTimeOffset(5);
        using var payloadReader=reader.GetTextReader(6);
        var payload=await payloadReader.ReadToEndAsync(cancellationToken);
        return new SourceEnvelope(tenantId,sourceBusinessId,sourceId,sourceType,hash,occurredAt,
            payload,reader.IsDBNull(7)?null:reader.GetGuid(7),reader.GetBoolean(8),reader.GetBoolean(9),reader.GetString(10))
        { IsHeldForDispatch = reader.GetBoolean(11) };
    }

    private static async Task<(SourceEnvelope Source, bool Missing)> ResolveBankAccountsAsync(
        SqlConnection connection, SqlTransaction transaction, SourceEnvelope source, CancellationToken token)
    {
        // The source read uses the canonical SQL reference parser. A document
        // without bank references needs no configuration query or cached choice.
        if (!source.HasBankReferences) return (source with { ResolvedBankAccountsJson = "[]" }, false);
        await using var command = new SqlCommand("accounting.BankAccountsResolve", connection, transaction)
            { CommandType = CommandType.StoredProcedure };
        command.Parameters.AddWithValue("@TenantId", source.TenantId);
        command.Parameters.Add("@SourcesJson", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(new[] {
            new { source.DocumentId, DocumentType = source.DocumentType, source.BusinessId }
        });
        var missing = command.Parameters.Add("@MissingCount", SqlDbType.Int);
        missing.Direction = ParameterDirection.Output;
        var resolved = command.Parameters.Add("@SingleResolvedJson", SqlDbType.NVarChar, -1);
        resolved.Direction = ParameterDirection.Output;
        await command.ExecuteNonQueryAsync(token);
        return (source with { ResolvedBankAccountsJson = resolved.Value as string
            ?? throw new InvalidOperationException("The active accounting source has no treasury resolution.") }, (int)missing.Value != 0);
    }

    private sealed record BankAccountResolution(Guid BankAccountId, Guid? AccountId);

    private static FinancialFacts LoadWorkSessionCashDifferenceFacts(
        SourceEnvelope source)
    {
        var payload = JsonSerializer.Deserialize<WorkSessionClosureDifferencePayload>(
            source.PayloadJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException(
                "The work-session cash-difference payload is invalid.");
        if (payload.WorkSessionClosureId != source.DocumentId ||
            payload.BusinessId != source.BusinessId || payload.TenantId != source.TenantId ||
            payload.Lines.Count == 0 || payload.Lines.Any(line =>
                line.Difference == 0 || string.IsNullOrWhiteSpace(line.AccountingCategory) ||
                decimal.Round(line.CountedAmount-line.ExpectedAmount,4) != decimal.Round(line.Difference,4)))
            throw new InvalidOperationException(
                "The work-session cash-difference payload is inconsistent.");
        return FinancialFacts.ClosureDifferences(
            $"Diferencias pendientes del cierre {payload.WorkSessionClosureId:D} · {payload.UserName}",
            payload.Lines);
    }

    private static FinancialFacts LoadDispatchCashDifferenceFacts(SourceEnvelope source)
    {
        var payload = JsonSerializer.Deserialize<DispatchCashDifferencePayload>(
            source.PayloadJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException(
                "La fuente de conciliación del despacho no es válida.");
        if (payload.DispatchSettlementId != source.DocumentId ||
            payload.BusinessId != source.BusinessId || payload.TenantId != source.TenantId ||
            payload.DispatchId == Guid.Empty || (payload.Difference == 0 && payload.Collections is null) ||
            decimal.Round(payload.CashReceived - payload.ExpectedCash, 4) !=
            decimal.Round(payload.Difference, 4))
            throw new InvalidOperationException(
                "Los valores de la conciliación del despacho no son consistentes.");
        var description = $"Conciliación del recaudo del despacho {payload.DispatchNumber} · {payload.TransporterName}";
        if (payload.Collections is null)
        {
            return FinancialFacts.CashDifference(description, payload.Difference > 0, Math.Abs(payload.Difference),
                AccountingCategories.DispatchCashOverageIncome, AccountingCategories.DispatchCashShortageExpense);
        }
        var lines = new List<CategoryLineSpec>(source.DispatchCollectionLines ?? []);
        if (!payload.DifferenceReportOnly && payload.Difference != 0)
        {
            var surplus = payload.Difference > 0;
            var amount = Math.Abs(payload.Difference);
            var cashAccount=source.DispatchCashDifferenceAccountId??throw new InvalidOperationException("Falta el auxiliar de efectivo de la diferencia del despacho.");
            lines.Add(new($"PostedAccount:{cashAccount:D}", surplus ? amount : 0, surplus ? 0 : amount, null, description));
            lines.Add(new(surplus ? AccountingCategories.DispatchCashOverageIncome : AccountingCategories.DispatchCashShortageExpense,
                surplus ? 0 : amount, surplus ? amount : 0, null, description));
        }
        var net = lines.GroupBy(line => (line.Category, line.CostCenterId)).Select(group => {
            var balance = group.Sum(line => line.Debit - line.Credit);
            return new CategoryLineSpec(group.Key.Category, Math.Max(balance, 0), Math.Max(-balance, 0), null,
                description, CostCenterId: group.Key.CostCenterId);
        }).Where(line => line.Debit != 0 || line.Credit != 0).ToArray();
        return new FinancialFacts(description, null, 0, 0, 0, 0, [], false, false, false, false, DirectCategoryLines: net);
    }

    private static FinancialFacts LoadWorkSessionClosureReconciliationFacts(SourceEnvelope source)
    {
        var payload = ReadClosureReconciliation(source);
        return FinancialFacts.ClosureReconciliation(
            payload.DirectSaleDocumentId is { } saleId
                ? $"Corrección del medio de recaudo del comprobante {saleId:D}"
                : $"Conciliación del cierre {payload.WorkSessionClosureId:D}", payload);
    }

    private static WorkSessionClosureReconciliationPayload ReadClosureReconciliation(SourceEnvelope source)
    {
        var payload = JsonSerializer.Deserialize<WorkSessionClosureReconciliationPayload>(
            source.PayloadJson,new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException("The work-session reconciliation payload is invalid.");
        if (payload.ReconciliationId!=source.DocumentId || payload.BusinessId!=source.BusinessId ||
            payload.TenantId!=source.TenantId || payload.Lines.Count==0 || payload.Lines.Any(line=>
                string.IsNullOrWhiteSpace(line.AccountingCategory) ||
                (line.PaymentMethodCode.Equals("Cash",StringComparison.OrdinalIgnoreCase) &&
                  (line.CountedAmount<0 || line.VerifiedAmount<0)) ||
                decimal.Round(line.VerifiedAmount-line.ExpectedAmount,4)!=decimal.Round(line.Difference,4)) ||
            (payload.PaymentCorrections?.Any(correction =>
                correction.Amount == 0 || Math.Sign(correction.Amount) != Math.Sign(correction.OriginalAmount) ||
                (correction.Amount != correction.OriginalAmount &&
                  string.IsNullOrWhiteSpace(correction.CounterpartCategory))) == true))
            throw new InvalidOperationException("The work-session reconciliation payload is inconsistent.");
        if (payload.DirectSaleDocumentId is { } saleId && (saleId == Guid.Empty ||
            string.IsNullOrWhiteSpace(payload.DirectRequestHash) || payload.PaymentCorrections is not { Count: 1 } ||
            payload.PaymentCorrections[0].SourceId != saleId || payload.PaymentCorrections[0].SourceDocumentType != "SalesReceipt" ||
            payload.PaymentCorrections[0].MovementType is not ("Sale" or "CreditSale") ||
            payload.PreviouslyAppliedMethodChanges is not null))
            throw new InvalidOperationException("La corrección individual no coincide con su comprobante y evidencia aceptados.");
        if (payload.CashShortageClaim is { } claim)
        {
            var cashLine = payload.Lines.SingleOrDefault(line =>
                line.PaymentMethodCode.Equals("Cash", StringComparison.OrdinalIgnoreCase));
            var cashResidual = cashLine?.Difference ?? 0;
            cashResidual += payload.Reclassifications.Where(item => item.FromPaymentMethodCode.Equals(
                "Cash", StringComparison.OrdinalIgnoreCase)).Sum(item => item.Amount);
            cashResidual -= payload.Reclassifications.Where(item => item.ToPaymentMethodCode.Equals(
                "Cash", StringComparison.OrdinalIgnoreCase)).Sum(item => item.Amount);
            cashResidual += (payload.PaymentCorrections ?? []).Where(item =>
                item.OriginalPaymentMethodCode.Equals("Cash", StringComparison.OrdinalIgnoreCase))
                .Sum(item => item.OriginalAmount);
            cashResidual -= (payload.PaymentCorrections ?? []).Where(item =>
                item.PaymentMethodCode.Equals("Cash", StringComparison.OrdinalIgnoreCase))
                .Sum(item => item.Amount);
            if (claim.ReceivableId == Guid.Empty || claim.EmployeePartyId == Guid.Empty ||
                cashResidual >= 0 || claim.Amount != -cashResidual)
                throw new InvalidOperationException("The cashier shortage receivable does not match the cash reconciliation.");
        }
        return payload;
    }

    private static PayrollAccountingPayload LoadPayrollPayload(SourceEnvelope source)
    {
        var payload = PayrollContractSerializer.DeserializeAccounting(source.PayloadJson);
        if(payload.Lines is null || payload.Lines.Any(line=>line is null))
            throw new InvalidOperationException("The payroll accounting lines are missing.");
        var contextual=payload.Employees is not null || payload.Concepts is not null;
        if(contextual)
        {
            if(payload.Employees is null || payload.Concepts is null || payload.Employees.Count is <1 or >PayrollPaymentLimits.MaximumEmployees ||
                payload.Concepts.Count<1 || payload.Concepts.Count>payload.Lines.Count ||
                payload.Employees.Any(employee=>employee is null || employee.EmploymentId==Guid.Empty || employee.ProfileId is null || employee.ProfileId==Guid.Empty || employee.CostCenterId==Guid.Empty) ||
                payload.Employees.Select(employee=>employee.EmploymentId).Distinct().Count()!=payload.Employees.Count ||
                payload.Concepts.Any(concept=>concept is null || concept.ConceptId==Guid.Empty || string.IsNullOrWhiteSpace(concept.Description)) ||
                payload.Lines.Any(line=>line.EmployeeIndex is not int worker || worker<0 || worker>=payload.Employees.Count ||
                    line.CostCenterId==Guid.Empty ||
                    line.ConceptIndex is not int concept || concept<0 || concept>=payload.Concepts.Count ||
                    line.Description is not null && line.Description!=payload.Concepts[concept].Description ||
                    payload.Concepts[concept].ConceptId is null && line.Category!=PayrollAccountingCategories.NetPayable))
                throw new InvalidOperationException("Las referencias de clasificación contable de nómina no son consistentes.");
            var concepts=payload.Concepts;
            payload=payload with{Lines=payload.Lines.Select(line=>line with{Description=concepts[line.ConceptIndex!.Value].Description}).ToArray()};
        }
        else if(payload.Lines.Any(line=>line.EmployeeIndex is not null || line.ConceptIndex is not null || line.CostCenterId is not null))
            throw new InvalidOperationException("Faltan las referencias de clasificación contable de nómina.");
        if (payload.PayrollRunId != source.DocumentId ||
            payload.BusinessId != source.BusinessId || payload.TenantId != source.TenantId ||
            payload.Lines.Count == 0 || payload.Lines.Any(line =>
                string.IsNullOrWhiteSpace(line.Category) || line.Category.Length > 64 || string.IsNullOrWhiteSpace(line.Description) ||
                line.Debit < 0 || line.Credit < 0 ||
                (line.Debit == 0) == (line.Credit == 0)) ||
            decimal.Round(payload.Lines.Sum(line => line.Debit), 4) !=
            decimal.Round(payload.Lines.Sum(line => line.Credit), 4))
            throw new InvalidOperationException("The payroll accounting payload is inconsistent.");

        return payload;
    }

    private static PayrollAccountingEmployee? ReadPayrollEmployeeContext(PayrollAccountingPayload payload,PayrollAccountingLine line)
    {
        if(line.EmployeeIndex is not int index)return null;
        var employee=payload.Employees![index];
        return line.CostCenterId is {} center?employee with{CostCenterId=center}:employee;
    }

    private static async Task<FinancialFactsResult> LoadInventoryOperationFactsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        SourceEnvelope source,
        CancellationToken cancellationToken)
    {
        var payload = InventoryOperationContractSerializer.Deserialize(source.PayloadJson);
        if (payload.DocumentId != source.DocumentId ||
            payload.BusinessId != source.BusinessId || payload.TenantId != source.TenantId ||
            payload.DocumentType != source.DocumentType)
            throw new InvalidOperationException(
                "The inventory accounting payload is inconsistent.");
        if (string.IsNullOrWhiteSpace(payload.CounterpartAccountingCategory))
            return FinancialFactsResult.Pending(
                "InventoryReasonAccountingCategoryMissing",
                "The inventory reason does not have an accounting counterpart category.");
        var counterpart = payload.CounterpartAccountingCategory.Trim();
        if (counterpart.Length > 64 ||
            StringComparer.Ordinal.Equals(counterpart, AccountingCategories.Inventory))
            return FinancialFactsResult.Pending(
                "InventoryReasonAccountingCategoryInvalid",
                "The inventory counterpart category must be different from Inventory.");

        const string sql = """
            SELECT o.DocumentNumber,o.Status,
                   COALESCE(SUM(CASE WHEN l.ProcessedValue>0 THEN l.ProcessedValue ELSE 0 END),0),
                   COALESCE(SUM(CASE WHEN l.ProcessedValue<0 THEN -l.ProcessedValue ELSE 0 END),0)
            FROM dbo.InventoryOperations o WITH(UPDLOCK,HOLDLOCK)
            INNER JOIN dbo.InventoryOperationLines l WITH(UPDLOCK,HOLDLOCK)
              ON l.InventoryOperationId=o.InventoryOperationId
            WHERE o.InventoryOperationId=@DocumentId AND o.BusinessId=@BusinessId
              AND o.DocumentType=@DocumentType
            GROUP BY o.DocumentNumber,o.Status;
            """;
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@DocumentId", source.DocumentId);
        command.Parameters.AddWithValue("@BusinessId", source.BusinessId);
        command.Parameters.AddWithValue("@DocumentType", source.DocumentType);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || reader.GetString(1) != "Processed")
            throw new InvalidOperationException(
                "The inventory operation is not available for accounting.");
        var number = reader.GetString(0);
        var increase = reader.GetDecimal(2);
        var decrease = reader.GetDecimal(3);
        if (increase == 0 && decrease == 0)
            throw new InvalidOperationException(
                "The inventory operation has no recognized accounting value.");
        var description = source.DocumentType switch
        {
            InventoryDocumentTypes.StockCount => $"Diferencia de conteo {number}",
            InventoryDocumentTypes.Damage => $"Baja de inventario {number}",
            InventoryDocumentTypes.Conversion => $"Merma de conversión {number}",
            InventoryDocumentTypes.Production => $"Diferencia de producción {number}",
            _ => $"Ajuste de inventario {number}"
        };
        return FinancialFactsResult.Ready(FinancialFacts.InventoryOperation(
            description, counterpart, increase, decrease));
    }

    private static async Task<FinancialFactsResult> LoadTransferLossFactsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        SourceEnvelope source,
        CancellationToken cancellationToken)
    {
        var payload = InventoryOperationContractSerializer.Deserialize(source.PayloadJson);
        if (payload.DocumentId != source.DocumentId ||
            payload.BusinessId != source.BusinessId || payload.TenantId != source.TenantId ||
            payload.DocumentType != source.DocumentType)
            throw new InvalidOperationException("The transfer-loss accounting payload is inconsistent.");
        if (string.IsNullOrWhiteSpace(payload.CounterpartAccountingCategory))
            return FinancialFactsResult.Pending(
                "TransferLossAccountingCategoryMissing",
                "The transfer-difference reason does not have an accounting counterpart category.");
        var counterpart = payload.CounterpartAccountingCategory.Trim();
        if (counterpart.Length > 64 ||
            StringComparer.Ordinal.Equals(counterpart, AccountingCategories.Inventory))
            return FinancialFactsResult.Pending(
                "TransferLossAccountingCategoryInvalid",
                "The transfer-loss counterpart category must be different from Inventory.");

        const string sql = """
            SELECT transfer.DocumentNumber,receipt.Status,COALESCE(SUM(line.ProcessedLossValue),0)
            FROM dbo.InventoryTransferReceipts receipt WITH(UPDLOCK,HOLDLOCK)
            INNER JOIN dbo.InventoryTransferReceiptLines line WITH(UPDLOCK,HOLDLOCK)
              ON line.InventoryTransferReceiptId=receipt.InventoryTransferReceiptId
            INNER JOIN dbo.InventoryOperations transfer WITH(UPDLOCK,HOLDLOCK)
              ON transfer.InventoryOperationId=receipt.TransferId
            WHERE receipt.InventoryTransferReceiptId=@ReceiptId AND receipt.BusinessId=@BusinessId
            GROUP BY transfer.DocumentNumber,receipt.Status;
            """;
        await using var command = new SqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@ReceiptId", source.DocumentId);
        command.Parameters.AddWithValue("@BusinessId", source.BusinessId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || reader.GetString(1) != "Processed")
            throw new InvalidOperationException("The transfer loss is not available for accounting.");
        var loss = reader.GetDecimal(2);
        if (loss <= 0)
            throw new InvalidOperationException("The transfer receipt has no recognized loss value.");
        var description = $"Faltante en traslado {reader.GetString(0)}";
        return FinancialFactsResult.Ready(FinancialFacts.InventoryOperation(
            description, counterpart, 0, loss));
    }

    private static async Task<Guid?> FindOpenPeriodAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid tenantId,
        DateOnly occurredOn,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("""
            SELECT PeriodId FROM dbo.AccountingPeriods WITH (UPDLOCK,HOLDLOCK)
            WHERE TenantId=@TenantId AND Status=N'Open'
              AND StartsOn<=@OccurredOn AND EndsOn>=@OccurredOn;
            """, connection, transaction);
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@OccurredOn", occurredOn.ToDateTime(TimeOnly.MinValue));
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is Guid id ? id : null;
    }

    private static async Task<Guid?> ResolveAndFreezeCostCenterAsync(
        SqlConnection connection, SqlTransaction transaction, SourceEnvelope source,
        CancellationToken cancellationToken)
    {
        if (source.ResolvedCostCenterId is not null) return source.ResolvedCostCenterId;
        Guid? explicitCenter = source.DocumentType is InventoryDocumentTypes.StockCount or
            InventoryDocumentTypes.Adjustment or InventoryDocumentTypes.Damage or
            InventoryDocumentTypes.Conversion or InventoryDocumentTypes.Production or
            InventoryDocumentTypes.TransferReceipt
            ? InventoryOperationContractSerializer.Deserialize(source.PayloadJson).AccountingCostCenterId
            : null;
        if (source.DocumentType == "PurchaseReturn")
        {
            var purchaseReturn = PurchaseReturnContractSerializer.Deserialize(source.PayloadJson);
            explicitCenter = purchaseReturn.Discount?.CostCenterId ?? purchaseReturn.UnlinkedCostCenterId;
        }
        if (source.DocumentType == "RestaurantTipSettlement")
            explicitCenter = JsonSerializer.Deserialize<RestaurantTipSettlementAccountingPayload>(source.PayloadJson)?.CostCenterId;
        Guid? closureId = source.DocumentType == WorkSessionAccountingDocumentTypes.ClosureReconciliation
            ? ReadClosureReconciliation(source).WorkSessionClosureId : source.DocumentId;
        if (source.DocumentType == "PreexistingReceivable")
            explicitCenter = PreexistingReceivableContractSerializer.Deserialize(source.PayloadJson).CostCenterId;
        if (source.DocumentType == "PayablePayment")
            explicitCenter = SupplierPaymentContractSerializer.Deserialize(source.PayloadJson).CostCenterId;
        if (source.DocumentType == "ReceivablePayment")
            explicitCenter = CustomerPaymentContractSerializer.Deserialize(source.PayloadJson).CostCenterId;
        await using var command = new SqlCommand("""
            DECLARE @Resolved uniqueidentifier=@ExplicitCenter;
            IF @DocumentType IN(N'SalesInvoice',N'SalesReceipt',N'ServiceInvoice')
              SELECT @Resolved=CostCenterId FROM dbo.SalesDocuments WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId;
            ELSE IF @DocumentType=N'RestaurantTip'
              SELECT @Resolved=s.CostCenterId FROM sales.RestaurantAccountCollections c
              JOIN dbo.WorkSessions s ON s.WorkSessionId=c.WorkSessionId AND s.BusinessId=c.BusinessId
              WHERE c.CollectionId=@DocumentId AND c.BusinessId=@BusinessId AND c.TenantId=@TenantId;
            ELSE IF @DocumentType IN (N'WorkSessionCashDifference',N'WorkSessionClosureReconciliation',N'DispatchCashDifference')
              SELECT @Resolved=s.CostCenterId FROM dbo.WorkSessionClosures c
              JOIN dbo.WorkSessions s ON s.WorkSessionId=c.WorkSessionId
              WHERE c.WorkSessionClosureId=@ClosureId AND s.BusinessId=@BusinessId AND s.TenantId=@TenantId;
            ELSE IF @DocumentType=N'SalesDebitNote'
              SELECT @Resolved=s.CostCenterId FROM dbo.SalesDebitNotes n
              JOIN dbo.SalesDocuments s ON s.DocumentId=n.OriginalDocumentId AND s.BusinessId=n.BusinessId
              WHERE n.DebitNoteId=@DocumentId AND n.BusinessId=@BusinessId;
            ELSE IF @DocumentType=N'GoodsReceipt'
              SELECT @Resolved=CostCenterId FROM dbo.GoodsReceipts WHERE GoodsReceiptId=@DocumentId AND BusinessId=@BusinessId;
            ELSE IF @DocumentType=N'GoodsReceiptCostRevision'
              SELECT @Resolved=r.CostCenterId FROM purchasing.GoodsReceiptCostRevisions v
              JOIN dbo.GoodsReceipts r ON r.GoodsReceiptId=v.GoodsReceiptId
              WHERE v.RevisionId=@DocumentId AND r.BusinessId=@BusinessId;
            ELSE IF @DocumentType=N'GoodsReceiptCostDocument'
              SELECT @Resolved=r.CostCenterId FROM purchasing.GoodsReceiptCostDocuments d
              JOIN dbo.GoodsReceipts r ON r.GoodsReceiptId=d.GoodsReceiptId
              WHERE d.CostDocumentId=@DocumentId AND r.BusinessId=@BusinessId;
            ELSE IF @DocumentType=N'Expense'
              SELECT @Resolved=CostCenterId FROM dbo.Expenses WHERE ExpenseId=@DocumentId AND BusinessId=@BusinessId;
            ELSE IF @DocumentType=N'ExpenseCancellation'
              SELECT @Resolved=CostCenterId FROM dbo.Expenses WHERE CancellationId=@DocumentId AND BusinessId=@BusinessId;
            ELSE IF @DocumentType IN (N'CashReceipt',N'CashDisbursement')
              SELECT @Resolved=CostCenterId FROM dbo.CashMovementDocuments
              WHERE DocumentId=@DocumentId AND BusinessId=@BusinessId AND DocumentType=@DocumentType;
            IF @Resolved IS NULL AND @DocumentType IN (N'SalesReturn',N'PurchaseReturn',N'RestaurantTipReversal')
            BEGIN
              DECLARE @OriginalId uniqueidentifier,@OriginalType nvarchar(64);
              IF @DocumentType=N'SalesReturn'
                SELECT @OriginalId=r.OriginalDocumentId,@OriginalType=sale.DocumentType FROM dbo.SalesReturns r
                JOIN dbo.SalesDocuments sale ON sale.DocumentId=r.OriginalDocumentId AND sale.BusinessId=r.BusinessId
                WHERE r.ReturnId=@DocumentId AND r.BusinessId=@BusinessId;
              ELSE IF @DocumentType=N'PurchaseReturn'
                SELECT @OriginalId=OriginalGoodsReceiptId,@OriginalType=N'GoodsReceipt'
                FROM dbo.PurchaseReturns WHERE PurchaseReturnId=@DocumentId AND BusinessId=@BusinessId;
              ELSE SELECT @OriginalId=@DocumentId,@OriginalType=N'RestaurantTip';
              SELECT @Resolved=center.CostCenterId
              FROM accounting.ReturnSourceCostCenter(@TenantId,@BusinessId,@OriginalId,@OriginalType) center;
              IF @Resolved IS NULL BEGIN SELECT CAST(NULL AS uniqueidentifier); RETURN; END;
            END;
            IF @Resolved IS NOT NULL
            BEGIN
              IF NOT EXISTS(SELECT 1 FROM dbo.AccountingCostCenters WHERE CostCenterId=@Resolved AND TenantId=@TenantId)
                THROW 51410,'The accepted cost center does not belong to the source legal entity.',1;
              UPDATE dbo.AccountingPostingJobs SET ResolvedCostCenterId=@Resolved
                WHERE SourceDocumentId=@DocumentId AND SourceDocumentType=@DocumentType AND BusinessId=@BusinessId
                  AND ResolvedCostCenterId IS NULL;
            END;
            SELECT @Resolved;
            """, connection, transaction);
        command.Parameters.AddWithValue("@TenantId", source.TenantId);
        command.Parameters.AddWithValue("@BusinessId", source.BusinessId);
        command.Parameters.AddWithValue("@DocumentId", source.DocumentId);
        command.Parameters.AddWithValue("@DocumentType", source.DocumentType);
        command.Parameters.AddWithValue("@ClosureId", (object?)closureId ?? DBNull.Value);
        command.Parameters.AddWithValue("@ExplicitCenter", (object?)explicitCenter ?? DBNull.Value);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is Guid id ? id : null;
    }

    private static async Task<FinancialFacts> LoadInvoiceFactsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        SourceEnvelope source,
        CancellationToken cancellationToken,
        string revenueCategory = AccountingCategories.SalesRevenue)
    {
        Guid? partyId;
        decimal untaxed;
        decimal tax;
        decimal total;
        string number;
        Guid? creditAccountId;
        await using (var command = new SqlCommand("""
            SELECT s.DocumentNumber,s.UntaxedAmount,s.TaxAmount,s.PayableAmount,c.PartyId,s.CreditAccountId
            FROM dbo.SalesDocuments s
            LEFT JOIN dbo.Customers c ON c.CustomerId=s.CustomerId
            WHERE s.DocumentId=@DocumentId AND s.BusinessId=@BusinessId;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("@DocumentId", source.DocumentId);
            command.Parameters.AddWithValue("@BusinessId", source.BusinessId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw new InvalidOperationException("The sale was not found for accounting.");
            number = reader.GetString(0); untaxed = reader.GetDecimal(1); tax = reader.GetDecimal(2); total = reader.GetDecimal(3);
            partyId = reader.IsDBNull(4) ? null : reader.GetGuid(4);
            creditAccountId = reader.IsDBNull(5) ? null : reader.GetGuid(5);
        }
        var paymentSources = new List<(string MethodCode, Guid? BankAccountId, decimal AppliedAmount, decimal RoundingAdjustment,Guid? AccountId)>();
        await using (var command = new SqlCommand("""
            SELECT MethodCode,BankAccountId,SUM(Amount),SUM(RoundingAdjustment),AccountId FROM dbo.SalesPayments
            WHERE DocumentId=@DocumentId GROUP BY MethodCode,BankAccountId,AccountId ORDER BY MethodCode;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("@DocumentId", source.DocumentId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                paymentSources.Add((reader.GetString(0),
                    reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.GetDecimal(2), reader.GetDecimal(3),reader.IsDBNull(4)?null:reader.GetGuid(4)));
        }
        var withholdingSources = new List<(string Kind, decimal Amount, Guid? AccountId)>();
        await using (var command = new SqlCommand("""
            SELECT Kind,SUM(Amount),AccountId FROM dbo.DocumentWithholdingLines
            WHERE DocumentId=@DocumentId AND DocumentType=@DocumentType
            GROUP BY Kind,AccountId ORDER BY Kind,AccountId;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("@DocumentId", source.DocumentId);
            command.Parameters.AddWithValue("@DocumentType", source.DocumentType);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                withholdingSources.Add((reader.GetString(0), reader.GetDecimal(1), reader.IsDBNull(2) ? null : reader.GetGuid(2)));
        }
        var sourceKeys = paymentSources.Select(payment => new { SourceType = "PosPaymentMethod", SourceCode = payment.MethodCode })
            .Concat(withholdingSources.Where(item => item.AccountId is null).Select(item => new { SourceType = "SaleWithholdingKind", SourceCode = item.Kind })).Distinct().ToArray();
        var categories = new Dictionary<(string Type, string Code), string>();
        await using (var mapping = new SqlCommand("""
            SELECT m.SourceType,m.SourceCode,m.Category FROM dbo.AccountingConfigurationProfiles p
            JOIN dbo.AccountingSourceCategoryMappings m ON m.ProfileCode=p.ProfileCode
            JOIN OPENJSON(@Keys) WITH(SourceType nvarchar(64),SourceCode nvarchar(64)) requested
              ON requested.SourceType=m.SourceType AND requested.SourceCode=m.SourceCode
            WHERE p.IsDefault=1 AND p.IsActive=1;
            """, connection, transaction))
        {
            mapping.Parameters.AddWithValue("@Keys", JsonSerializer.Serialize(sourceKeys));
            await using var reader = await mapping.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) categories.Add((reader.GetString(0), reader.GetString(1)), reader.GetString(2));
        }
        string Category(string type, string code) => categories.TryGetValue((type, code), out var value) ? value
            : throw new InvalidOperationException($"Source '{type}:{code}' has no accounting category mapping.");
        var payments = new List<(string Category, decimal Amount)>();
        var directPaymentLines=paymentSources.Where(payment=>payment.AccountId.HasValue)
            .Select(payment=>new ManualLineSpec(payment.AccountId!.Value,payment.AppliedAmount+payment.RoundingAdjustment,0,partyId,null,$"Pago {number}",
                OpeningKind:payment.MethodCode=="Credit"?JournalOpeningKind.Receivable:JournalOpeningKind.None)).ToList();
        foreach (var payment in paymentSources.Where(payment=>!payment.AccountId.HasValue))
            payments.Add((payment.MethodCode == "Transfer" && payment.BankAccountId is { } bankId
                ? BankAccountCategory(bankId)
                : Category("PosPaymentMethod", payment.MethodCode),
                payment.AppliedAmount + payment.RoundingAdjustment));
        foreach (var withholding in withholdingSources)
        {
            if (withholding.AccountId is Guid accountId)
                directPaymentLines.Add(new(accountId, withholding.Amount, 0, partyId, null, $"Retención {number}"));
            else
                payments.Add((Category("SaleWithholdingKind", withholding.Kind), withholding.Amount));
        }
        var applied = paymentSources.Sum(payment =>
                payment.AppliedAmount + payment.RoundingAdjustment) +
            withholdingSources.Sum(item => item.Amount);
        if (applied > total) throw new InvalidOperationException("Payments exceed the immutable invoice total.");
        if (applied < total)
        {
            if (creditAccountId is {} account)
                directPaymentLines.Add(new(account,total-applied,0,partyId,null,$"Crédito {number}",OpeningKind:JournalOpeningKind.Receivable));
            else
                payments.Add((AccountingCategories.AccountsReceivable, total - applied));
        }
        var cost = await InventoryCostAsync(connection, transaction, source.DocumentId, source.DocumentType, cancellationToken);
        var roundingAdjustment = decimal.Round(total - untaxed - tax,
            4, MidpointRounding.AwayFromZero);
        return FinancialFacts.Invoice(number, partyId, untaxed, tax, total, cost,
            payments, revenueCategory, roundingAdjustment,directPaymentLines);
    }

    private static async Task<FinancialFactsResult> LoadReturnFactsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        SourceEnvelope source,
        CancellationToken cancellationToken)
    {
        string number; decimal untaxed; decimal tax; decimal total;
        var snapshot = SalesReturnContractSerializer.Deserialize(source.PayloadJson);
        string originalType;
        string resolution; string? refundMethod; Guid? bankAccountId; Guid? partyId;
        string reasonCode;
        decimal receivableApplication; decimal customerCredit;
        Guid? originalPositionAccountId; string? originalPositionIssue;
        int? originalPaymentNumber;Guid? originalDispatchPaymentId;
        await using (var command = new SqlCommand("""
                SELECT r.DocumentNumber,r.UntaxedAmount,r.TaxAmount,r.TotalAmount,
                       r.EconomicResolution,r.RefundMethodCode,r.BankAccountId,c.PartyId,
                       COALESCE((SELECT SUM(a.Amount)
                         FROM dbo.SalesReturnReceivableApplications a
                         WHERE a.ReturnId=r.ReturnId),0),
                       COALESCE((SELECT SUM(cc.OriginalAmount)
                         FROM dbo.CustomerCredits cc
                         WHERE cc.SourceReturnId=r.ReturnId),0),r.ReasonCode,opening.AccountId,opening.Issue,
                       r.OriginalPaymentNumber,r.OriginalDispatchPaymentId,originalSale.DocumentType
                FROM dbo.SalesReturns r
                LEFT JOIN dbo.Customers c ON c.CustomerId=r.CustomerId AND c.TenantId=@TenantId
                LEFT JOIN dbo.SalesDocuments originalSale ON originalSale.DocumentId=r.OriginalDocumentId AND originalSale.BusinessId=r.BusinessId
                LEFT JOIN dbo.Receivables originalBalance ON originalBalance.SourceDocumentId=originalSale.DocumentId
                  AND originalBalance.SourceDocumentType=originalSale.DocumentType AND originalBalance.SourceLineId IS NULL
                  AND originalBalance.BusinessId=r.BusinessId
                CROSS APPLY accounting.ObligationOpeningAccount(@TenantId,@BusinessId,N'Receivable',
                  originalBalance.OpeningEntryId,originalBalance.OpeningEntryLineNumber,COALESCE(originalBalance.PartyId,c.PartyId)) opening
                WHERE r.ReturnId=@DocumentId AND r.BusinessId=@BusinessId;
                """, connection, transaction))
        {
            command.Parameters.AddWithValue("@DocumentId", source.DocumentId);
            command.Parameters.AddWithValue("@BusinessId", source.BusinessId);
            command.Parameters.AddWithValue("@TenantId", source.TenantId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("The sales return was not found for accounting.");
            number=reader.GetString(0); untaxed=reader.GetDecimal(1); tax=reader.GetDecimal(2);
            total=reader.GetDecimal(3); resolution=reader.GetString(4);
            refundMethod=reader.IsDBNull(5)?null:reader.GetString(5);
            bankAccountId=reader.IsDBNull(6)?null:reader.GetGuid(6);
            partyId=reader.IsDBNull(7)?null:reader.GetGuid(7);
            receivableApplication=reader.GetDecimal(8); customerCredit=reader.GetDecimal(9);
            reasonCode=reader.GetString(10);
            originalPositionAccountId=reader.IsDBNull(11)?null:reader.GetGuid(11);
            originalPositionIssue=reader.IsDBNull(12)?null:reader.GetString(12);
            originalPaymentNumber=reader.IsDBNull(13)?null:reader.GetInt32(13);
            originalDispatchPaymentId=reader.IsDBNull(14)?null:reader.GetGuid(14);
            originalType=reader.GetString(15);
        }
        var settlementAmount = snapshot.SettlementAmount ?? total;
        var withholdings = await LoadReturnWithholdingLinesAsync(connection, transaction, source,
            snapshot.OriginalDocumentId, originalType, partyId, false, total - settlementAmount, cancellationToken);
        if (withholdings is null)
            return FinancialFactsResult.Pending("OriginalWithholdingAccountMissing", "Revisa los auxiliares contabilizados de las retenciones de la venta original.");
        if (receivableApplication>0 && (originalPositionAccountId is null || originalPositionIssue is not null))
            return FinancialFactsResult.Pending("OriginalPositionAccountMissing",
                $"No se aplicó la devolución a cartera. {originalPositionIssue ?? "Falta identificar el auxiliar original."}");
        var settlements = new List<(string Category, decimal Amount)>();
        if (resolution == "ReverseUncollected")
        {
            await using var originalPayments = new SqlCommand("""
                SELECT settlement.Amount,original.AccountId,original.PostingStatus,original.AccountingEntryRequired
                FROM dbo.SalesReturnSettlements settlement
                JOIN dbo.SalesReturns returned ON returned.ReturnId=settlement.ReturnId AND returned.BusinessId=@Business
                CROSS APPLY accounting.SalePaymentPostingFacts(@Tenant,@Business,settlement.OriginalDocumentId) original
                WHERE settlement.ReturnId=@Return AND settlement.SettlementType=N'ReverseUncollected'
                  AND original.PaymentNumber=settlement.OriginalPaymentNumber;
                """, connection, transaction);
            originalPayments.Parameters.AddWithValue("@Return", source.DocumentId);
            originalPayments.Parameters.AddWithValue("@Tenant", source.TenantId);
            originalPayments.Parameters.AddWithValue("@Business", source.BusinessId);
            await using var reader = await originalPayments.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (reader.IsDBNull(1) || reader.IsDBNull(2) || reader.GetString(2) != "Posted" ||
                    reader.IsDBNull(3) || !reader.GetBoolean(3))
                    return FinancialFactsResult.Pending("OriginalPaymentAccountMissing",
                        "La devolución requiere los auxiliares realmente contabilizados de la venta original.");
                settlements.Add(($"PostedAccount:{reader.GetGuid(1):D}", reader.GetDecimal(0)));
            }
            if(receivableApplication>0) settlements.Add((AccountingCategories.AccountsReceivable,receivableApplication));
        }
        else if (resolution == "Refund" && refundMethod is "DebitCard" or "CreditCard")
        {
            var originalAccount=await ReadOriginalCardRefundAccountAsync(connection,transaction,source,
                originalPaymentNumber,originalDispatchPaymentId,cancellationToken);
            if(originalAccount is null) return FinancialFactsResult.Pending("OriginalPaymentAccountMissing",
                "La reversión de tarjeta requiere el auxiliar realmente aplicado al recaudo original.");
            settlements.Add(($"PostedAccount:{originalAccount:D}",snapshot.RefundAmount));
        }
        else if (resolution == "Refund")
            settlements.Add((refundMethod == "Transfer" && bankAccountId is { } bankId
                ? BankAccountCategory(bankId)
                : await ResolveSourceCategoryAsync(connection, transaction,
                    "PosPaymentMethod", refundMethod!, cancellationToken), snapshot.RefundAmount));
        else
        {
            if (receivableApplication > 0)
                settlements.Add((AccountingCategories.AccountsReceivable, receivableApplication));
            if (customerCredit > 0)
                settlements.Add((AccountingCategories.CustomerCreditsPayable, customerCredit));
        }
        if (resolution == ReturnEconomicResolutions.Refund && receivableApplication > 0)
            settlements.Add((AccountingCategories.AccountsReceivable, receivableApplication));
        if (decimal.Round(settlements.Sum(item => item.Amount),4) != decimal.Round(settlementAmount,4))
            throw new InvalidOperationException("The sales return settlement does not reconcile with its total.");
        var cost = await InventoryCostAsync(connection, transaction, source.DocumentId, source.DocumentType, cancellationToken);
        decimal restaurantLossCost = 0m;
        if (reasonCode == "RESTAURANT_PREPARED_CANCEL")
        {
            await using var loss = new SqlCommand("""
                WITH Prior AS
                (
                  SELECT previousLine.OriginalLineNumber,
                         SUM(previousLine.Quantity) Quantity
                  FROM dbo.SalesReturns currentReturn
                  JOIN dbo.DocumentProcessingJobs currentJob
                    ON currentJob.DocumentId=currentReturn.ReturnId
                   AND currentJob.DocumentType=N'SalesReturn'
                  JOIN dbo.SalesReturnLines previousLine
                    ON previousLine.OriginalDocumentId=currentReturn.OriginalDocumentId
                  JOIN dbo.SalesReturns previousReturn
                    ON previousReturn.ReturnId=previousLine.ReturnId
                   AND previousReturn.BusinessId=currentReturn.BusinessId
                  JOIN dbo.DocumentProcessingJobs previousJob
                    ON previousJob.DocumentId=previousReturn.ReturnId
                   AND previousJob.DocumentType=N'SalesReturn'
                   AND previousJob.ProcessingSequence<currentJob.ProcessingSequence
                  WHERE currentReturn.ReturnId=@DocumentId
                    AND currentReturn.BusinessId=@BusinessId
                  GROUP BY previousLine.OriginalLineNumber
                )
                SELECT line.Quantity,original.Quantity,
                       checkout.RecognizedCostAmount,
                       COALESCE(prior.Quantity,0),checkout.DocumentId
                FROM dbo.SalesReturns returned
                JOIN dbo.SalesReturnLines line ON line.ReturnId=returned.ReturnId
                JOIN dbo.SalesDocumentLines original
                  ON original.DocumentId=line.OriginalDocumentId
                 AND original.LineNumber=line.OriginalLineNumber
                LEFT JOIN sales.RestaurantCheckoutLines checkout
                  ON checkout.DocumentId=original.DocumentId
                 AND checkout.LineNumber=original.LineNumber
                LEFT JOIN Prior prior
                  ON prior.OriginalLineNumber=line.OriginalLineNumber
                WHERE returned.ReturnId=@DocumentId
                  AND returned.BusinessId=@BusinessId
                  AND line.InventoryDisposition=N'NotReturned';
                """, connection, transaction);
            loss.Parameters.AddWithValue("@DocumentId", source.DocumentId);
            loss.Parameters.AddWithValue("@BusinessId", source.BusinessId);
            await using var reader = await loss.ExecuteReaderAsync(cancellationToken);
            var count = 0;
            while (await reader.ReadAsync(cancellationToken))
            {
                count++;
                if (reader.IsDBNull(4))
                    throw new InvalidOperationException(
                        "La línea devuelta no proviene de una cuenta de restaurante.");
                if (reader.IsDBNull(2))
                    return FinancialFactsResult.Pending("RestaurantOriginalCostPending",
                        "El costo original de la venta de restaurante aún no está confirmado.");
                var returnedQuantity = reader.GetDecimal(0);
                var originalQuantity = reader.GetDecimal(1);
                var originalCost = reader.GetDecimal(2);
                var priorQuantity = reader.GetDecimal(3);
                if (originalQuantity <= 0 || priorQuantity < 0 ||
                    priorQuantity + returnedQuantity > originalQuantity)
                    throw new InvalidOperationException(
                        "La cantidad devuelta del restaurante no concilia con la factura original.");
                restaurantLossCost += decimal.Round(originalCost *
                    (priorQuantity + returnedQuantity) / originalQuantity, 4,
                    MidpointRounding.AwayFromZero) - decimal.Round(originalCost *
                    priorQuantity / originalQuantity, 4,
                    MidpointRounding.AwayFromZero);
            }
            if (count == 0)
                throw new InvalidOperationException(
                    "La devolución gastronómica no tiene productos preparados válidos.");
        }
        var chargeReversals = new List<ManualLineSpec>(withholdings);
        var supplierCreditLines = new List<(decimal Amount, Guid? PartyId, Guid? CostCenterId, string Description, Guid OriginId)>();
        await using (var chargeLines = new SqlCommand("""
            SELECT COUNT_BIG(*),COUNT_BIG(entry.SourceDocumentId),COUNT_BIG(effect.ReturnId),
              COALESCE(SUM(CASE WHEN expense.Status=N'Cancelled' THEN CONVERT(bigint,1) ELSE CONVERT(bigint,0) END),0)
            FROM dbo.SalesReturnCharges charge
            JOIN dbo.Expenses expense ON expense.ExpenseId=charge.AppliedChargeId
              AND expense.BusinessId=@BusinessId
            LEFT JOIN dbo.AccountingEntries entry
              ON entry.SourceDocumentId=charge.AppliedChargeId AND entry.SourceDocumentType=N'Expense'
             AND entry.BusinessId=@BusinessId AND entry.TenantId=@TenantId
            LEFT JOIN dbo.SalesReturnChargeFinancialEffects effect
              ON effect.ReturnId=charge.ReturnId AND effect.AppliedChargeId=charge.AppliedChargeId
            WHERE charge.ReturnId=@DocumentId;

            SELECT charge.AppliedChargeId,charge.SupplierVatAmount,
                   effect.PayableCreditAmount,effect.SupplierCreditAmount,
                   line.LineNumber,line.AccountId,line.Credit,line.Debit,
                   line.PartyId,line.CostCenterId,CONCAT(N'Reversión de cargo: ',charge.Name)
            FROM dbo.SalesReturnCharges charge
            JOIN dbo.SalesReturnChargeFinancialEffects effect
              ON effect.ReturnId=charge.ReturnId AND effect.AppliedChargeId=charge.AppliedChargeId
            JOIN dbo.AccountingEntries entry
              ON entry.SourceDocumentId=charge.AppliedChargeId AND entry.SourceDocumentType=N'Expense'
             AND entry.BusinessId=@BusinessId AND entry.TenantId=@TenantId
            JOIN dbo.AccountingEntryLines line ON line.EntryId=entry.EntryId
            WHERE charge.ReturnId=@DocumentId
            ORDER BY charge.AppliedChargeId,line.LineNumber;
            """, connection, transaction))
        {
            chargeLines.Parameters.AddWithValue("@DocumentId", source.DocumentId);
            chargeLines.Parameters.AddWithValue("@BusinessId", source.BusinessId);
            chargeLines.Parameters.AddWithValue("@TenantId", source.TenantId);
            await using var reader = await chargeLines.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken) ||
                reader.GetInt64(0) != reader.GetInt64(1) || reader.GetInt64(0) != reader.GetInt64(2) + reader.GetInt64(3))
                throw new InvalidOperationException(
                    "The returned invoice charge has no original accounting entry or financial effect to reverse.");
            var chargeCount = reader.GetInt64(2);
            await reader.NextResultAsync(cancellationToken);
            var payableLines = new HashSet<Guid>();
            while (await reader.ReadAsync(cancellationToken))
            {
                var chargeId = reader.GetGuid(0);
                var payableLineNumber = reader.GetDecimal(1) > 0 ? 3 : 2;
                var payableCredit = reader.GetDecimal(2);
                var supplierCredit = reader.GetDecimal(3);
                var lineNumber = reader.GetInt32(4);
                var accountId = reader.GetGuid(5);
                var originalCredit = reader.GetDecimal(6);
                var originalDebit = reader.GetDecimal(7);
                Guid? lineParty = reader.IsDBNull(8) ? null : reader.GetGuid(8);
                Guid? costCenter = reader.IsDBNull(9) ? null : reader.GetGuid(9);
                var description = reader.GetString(10);
                if (lineNumber == payableLineNumber)
                {
                    if (!payableLines.Add(chargeId) || originalDebit != 0 ||
                        originalCredit != payableCredit + supplierCredit)
                        throw new InvalidOperationException(
                            "The returned invoice charge payable does not reconcile with its financial effect.");
                    if (payableCredit > 0)
                        chargeReversals.Add(new(accountId, payableCredit, 0,
                            lineParty, costCenter, description));
                    if (supplierCredit > 0)
                        supplierCreditLines.Add((supplierCredit, lineParty, costCenter, description, chargeId));
                }
                else
                    chargeReversals.Add(new(accountId, originalCredit, originalDebit,
                        lineParty, costCenter, description));
            }
            if (payableLines.Count != chargeCount)
                throw new InvalidOperationException(
                    "The returned invoice charge payable line is missing.");
        }
        if (supplierCreditLines.Count > 0)
        {
            var accounts = await ResolveAccountsAsync(connection, transaction, source,
                new HashSet<string>(StringComparer.Ordinal)
                    { AccountingCategories.SupplierCreditsReceivable }, cancellationToken);
            if (!accounts.TryGetValue(AccountingCategories.SupplierCreditsReceivable, out var accountId))
                return FinancialFactsResult.Pending("MissingAccountMapping",
                    "Supplier credits receivable has no active accounting mapping.");
            chargeReversals.AddRange(supplierCreditLines.Select(line =>
                new ManualLineSpec(accountId, line.Amount, 0,
                    line.PartyId, line.CostCenterId, line.Description,
                    OpeningKind: JournalOpeningKind.SupplierCredit, OpeningDocumentId: line.OriginId)));
        }
        return FinancialFactsResult.Ready(FinancialFacts.Return(number, partyId, untaxed,
            tax, total, cost, settlements, chargeReversals, total - untaxed - tax,
            restaurantLossCost, customerCredit > 0 ? source.DocumentId : null,
            receivableApplication>0 ? originalPositionAccountId : null));
    }

    private static async Task<FinancialFactsResult> LoadGoodsReceiptFactsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        SourceEnvelope source,
        CancellationToken cancellationToken)
    {
        var receiptSnapshot = GoodsReceiptContractSerializer.Deserialize(source.PayloadJson);
        var stockLines = new HashSet<int>();
        var anticipatedDiscount = receiptSnapshot.FinancialDiscount is { AnticipatedInCost: true }
            ? receiptSnapshot.FinancialDiscount : null;
        if (anticipatedDiscount is not null &&
            (anticipatedDiscount.FunctionalAmount != anticipatedDiscount.Lines.Sum(line => line.FunctionalAmount) ||
             anticipatedDiscount.Amount != anticipatedDiscount.Lines.Sum(line => line.Amount)))
            throw new InvalidOperationException("The frozen financial discount does not reconcile with its receipt lines.");
        string number;
        string currencyCode;
        decimal total;
        bool createsPayable;
        Guid partyId;
        await using (var command = new SqlCommand("""
            SELECT r.DocumentNumber,r.CurrencyCode,r.FunctionalGrandTotal,r.CreatesPayable,s.PartyId
            FROM dbo.GoodsReceipts r
            INNER JOIN dbo.Suppliers s ON s.SupplierId=r.SupplierId
            WHERE r.GoodsReceiptId=@DocumentId AND r.BusinessId=@BusinessId;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("@DocumentId", source.DocumentId);
            command.Parameters.AddWithValue("@BusinessId", source.BusinessId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException(
                    "The goods receipt was not found for accounting.");
            number = reader.GetString(0);
            currencyCode = reader.GetString(1);
            total = reader.GetDecimal(2);
            createsPayable = reader.GetBoolean(3);
            partyId = reader.GetGuid(4);
        }

        if (!createsPayable)
            return FinancialFactsResult.Pending(
                "SettlementSourceMissing",
                "The goods receipt has no payable and no settlement evidence to credit.");
        decimal deductibleVat;
        decimal acquisitionAmount;
        decimal inventory;
        decimal inventoryMovementValue;
        decimal capitalizedCostInInventoryMovements;
        await using (var command = new SqlCommand("""
            SELECT
              COALESCE(SUM(CASE WHEN TaxTreatment=N'DeductibleInputVat'
                                THEN FunctionalTaxAmount ELSE 0 END),0),
              COALESCE(SUM(FunctionalNetAmount +
                    CASE WHEN TaxTreatment=N'CapitalizedCost'
                         THEN FunctionalTaxAmount ELSE 0 END),0),
              COALESCE(SUM(CASE WHEN movement.LineNumber IS NOT NULL
                THEN FunctionalNetAmount + CASE WHEN TaxTreatment=N'CapitalizedCost'
                         THEN FunctionalTaxAmount ELSE 0 END ELSE 0 END),0),
              COALESCE(SUM(movement.ValueChange),0),
              COALESCE(SUM(CASE WHEN movement.LineNumber IS NOT NULL
                THEN l.AllocatedLandedCostAmount ELSE 0 END),0)
            FROM dbo.GoodsReceiptLines l
            LEFT JOIN (SELECT DocumentId,LineNumber,SUM(ValueChange) ValueChange
                       FROM dbo.InventoryMovements WHERE DocumentType=N'GoodsReceipt'
                         AND DocumentId=@DocumentId GROUP BY DocumentId,LineNumber) movement
              ON movement.DocumentId=l.GoodsReceiptId AND movement.LineNumber=l.LineNumber
            WHERE GoodsReceiptId=@DocumentId;
            IF @ReadStockLines=1
              SELECT DISTINCT LineNumber FROM dbo.InventoryMovements
              WHERE DocumentId=@DocumentId AND DocumentType=N'GoodsReceipt' AND BusinessId=@BusinessId;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("@DocumentId", source.DocumentId);
            command.Parameters.AddWithValue("@BusinessId", source.BusinessId);
            command.Parameters.AddWithValue("@ReadStockLines",
                receiptSnapshot.ReferencedCostDocuments is { Count: > 0 } || anticipatedDiscount is not null);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException(
                    "The goods receipt lines were not found for accounting.");
            deductibleVat = reader.GetDecimal(0);
            acquisitionAmount = reader.GetDecimal(1);
            inventory = reader.GetDecimal(2);
            inventoryMovementValue = reader.GetDecimal(3);
            capitalizedCostInInventoryMovements = reader.GetDecimal(4);
            if (receiptSnapshot.ReferencedCostDocuments is { Count: > 0 } || anticipatedDiscount is not null)
            {
                await reader.NextResultAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) stockLines.Add(reader.GetInt32(0));
            }
        }
        if (anticipatedDiscount is not null)
        {
            var discountedStock = anticipatedDiscount.Lines
                .Where(line => stockLines.Contains(line.ReceiptLineNumber))
                .Sum(line => line.FunctionalAmount);
            acquisitionAmount -= anticipatedDiscount.FunctionalAmount;
            inventory -= discountedStock;
        }
        var expense = decimal.Round(
            acquisitionAmount - inventory, 4, MidpointRounding.AwayFromZero);
        var accountedTotal = decimal.Round(
            inventory + expense + deductibleVat, 4,
            MidpointRounding.AwayFromZero);
        var settledTotal = total - (anticipatedDiscount?.FunctionalAmount ?? 0m);
        if (expense < 0 || accountedTotal != decimal.Round(settledTotal, 4))
            throw new InvalidOperationException(
                "The immutable goods receipt does not reconcile with its inventory, expense and tax effects.");

        var settlements = await LoadPurchaseWithholdingSettlementsAsync(
            connection, transaction, source, total, cancellationToken,
            anticipatedDiscount?.FunctionalAmount ?? 0m);
        if(settlements.Issue is { } issue) return FinancialFactsResult.Pending("AccountMappingMissing",issue);
        var referencedCredits = new List<ManualLineSpec>();
        if (receiptSnapshot.ReferencedCostDocuments is { Count: > 0 })
        {
            foreach (var document in receiptSnapshot.ReferencedCostDocuments)
            {
                var amounts = new Dictionary<(Guid AccountId, Guid? PartyId, Guid? CostCenterId), decimal>();
                foreach (var line in document.Lines)
                {
                    if (line.FunctionalAmount != line.Allocations.Sum(allocation => allocation.FunctionalAmount))
                        throw new InvalidOperationException("The referenced receipt cost does not reconcile with its allocations.");
                    var capitalized = line.Allocations.Where(allocation => stockLines.Contains(allocation.ReceiptLineNumber))
                        .Sum(allocation => allocation.FunctionalAmount);
                    if (capitalized > 0)
                    {
                        var key = (line.AccountId, line.PartyId, line.CostCenterId);
                        amounts[key] = amounts.GetValueOrDefault(key) + capitalized;
                    }
                }
                // Keep each source, account and dimension; the detailed cost
                // assignments remain in Purchasing instead of duplicating the
                // same reclassification line for every source concept.
                foreach (var amount in amounts)
                    referencedCredits.Add(new(amount.Key.AccountId, 0, amount.Value, amount.Key.PartyId, amount.Key.CostCenterId,
                        $"Costo de {document.EntryNumber} aplicado a {number}"));
            }
        }
        return FinancialFactsResult.Ready(FinancialFacts.Purchase(
            number, partyId, inventory, expense, deductibleVat, settledTotal, settlements.Categories,
            decimal.Round(inventory + capitalizedCostInInventoryMovements -
                inventoryMovementValue, 4, MidpointRounding.AwayFromZero), settlements.Manual, referencedCredits));
    }

    private static async Task<FinancialFactsResult> LoadGoodsReceiptCostDocumentFactsAsync(
        SqlConnection connection, SqlTransaction transaction, SourceEnvelope source,
        CancellationToken cancellationToken)
    {
        var payload = GoodsReceiptContractSerializer.DeserializeCostDocument(source.PayloadJson);
        var document = payload.Document;
        if (payload.TenantId != source.TenantId || payload.BusinessId != source.BusinessId ||
            document.CostDocumentId != source.DocumentId)
            throw new InvalidOperationException(
                "El documento de costo adicional no coincide con el origen contable autenticado.");
        Guid partyId;
        await using (var party = new SqlCommand("""
            SELECT PartyId FROM dbo.Suppliers
            WHERE SupplierId=@SupplierId AND TenantId=(SELECT TenantId FROM dbo.Businesses WHERE BusinessId=@BusinessId);
            """, connection, transaction))
        {
            party.Parameters.AddWithValue("@SupplierId", document.SupplierId);
            party.Parameters.AddWithValue("@BusinessId", source.BusinessId);
            partyId = (Guid)(await party.ExecuteScalarAsync(cancellationToken)
                ?? throw new InvalidOperationException("The additional-cost supplier was not found for accounting."));
        }

        var stockReceiptLines = new HashSet<int>();
        bool postConfirmation;
        await using (var command = new SqlCommand("""
            SELECT CONVERT(bit,CASE WHEN cost.CostRevisionId IS NULL THEN 0 ELSE 1 END)
            FROM purchasing.GoodsReceiptCostDocuments cost
            JOIN dbo.GoodsReceipts receipt ON receipt.GoodsReceiptId=cost.GoodsReceiptId
              AND receipt.BusinessId=@BusinessId
            WHERE cost.CostDocumentId=@CostDocumentId AND cost.GoodsReceiptId=@ReceiptId;
            SELECT DISTINCT movement.LineNumber
            FROM dbo.InventoryMovements movement
            JOIN dbo.GoodsReceipts receipt ON receipt.GoodsReceiptId=movement.DocumentId
              AND receipt.BusinessId=@BusinessId
            WHERE movement.DocumentId=@ReceiptId AND movement.DocumentType=N'GoodsReceipt';
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("@ReceiptId", payload.GoodsReceiptId);
            command.Parameters.AddWithValue("@BusinessId", source.BusinessId);
            command.Parameters.AddWithValue("@CostDocumentId", document.CostDocumentId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("La factura de costo no pertenece a esta recepción.");
            postConfirmation = reader.GetBoolean(0);
            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) stockReceiptLines.Add(reader.GetInt32(0));
        }

        var expenseKinds = document.Lines.Where(line =>
                line.CostTreatment == PurchaseCostTreatments.Expense
                    ? line.FunctionalAmount + (line.TaxTreatment == PurchasingTaxTreatments.CapitalizedCost
                        ? line.FunctionalTaxAmount : 0m) > 0
                    : !postConfirmation && line.Allocations.Any(value => !stockReceiptLines.Contains(value.ReceiptLineNumber)
                        && value.FunctionalAmount > 0))
            .Select(line => line.CostKind).Distinct(StringComparer.Ordinal).ToArray();
        var expenseCategories = new Dictionary<string, string>(StringComparer.Ordinal);
        if (expenseKinds.Length > 0)
        {
            await using var categories = new SqlCommand("""
                SELECT m.SourceCode,m.Category
                FROM dbo.AccountingConfigurationProfiles p
                JOIN dbo.AccountingSourceCategoryMappings m ON m.ProfileCode=p.ProfileCode
                JOIN OPENJSON(@Kinds) requested ON requested.value=m.SourceCode
                WHERE p.IsDefault=1 AND p.IsActive=1
                  AND m.SourceType=N'PurchaseCostKind';
                """, connection, transaction);
            categories.Parameters.AddWithValue("@Kinds", JsonSerializer.Serialize(expenseKinds));
            await using var reader = await categories.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                if (!expenseCategories.TryAdd(reader.GetString(0), reader.GetString(1)))
                    throw new InvalidOperationException(
                        $"Source 'PurchaseCostKind:{reader.GetString(0)}' has multiple accounting category mappings.");
            foreach (var kind in expenseKinds)
                if (!expenseCategories.ContainsKey(kind))
                    throw new InvalidOperationException(
                        $"Source 'PurchaseCostKind:{kind}' has no accounting category mapping.");
        }

        var debitByCategory = new Dictionary<string, decimal>(StringComparer.Ordinal);
        static void Add(IDictionary<string, decimal> values, string category, decimal amount)
        {
            if (amount == 0) return;
            values[category] = (values.TryGetValue(category, out var current) ? current : 0m) + amount;
        }
        foreach (var line in document.Lines)
        {
            var inventory = postConfirmation ? 0m : line.Allocations
                .Where(value => stockReceiptLines.Contains(value.ReceiptLineNumber))
                .Sum(value => value.FunctionalAmount);
            Add(debitByCategory, AccountingCategories.Inventory, inventory);
            var expensed = line.CostTreatment == PurchaseCostTreatments.Expense
                ? line.FunctionalAmount + (line.TaxTreatment == PurchasingTaxTreatments.CapitalizedCost
                    ? line.FunctionalTaxAmount : 0m)
                : postConfirmation ? 0m : line.Allocations.Where(value => !stockReceiptLines.Contains(value.ReceiptLineNumber))
                    .Sum(value => value.FunctionalAmount);
            if (expensed > 0)
                Add(debitByCategory, expenseCategories[line.CostKind], expensed);
            if (postConfirmation)
                Add(debitByCategory, AccountingCategories.PurchasesExpense,
                    line.Allocations.Sum(value => value.FunctionalAmount));
            if (line.TaxTreatment == PurchasingTaxTreatments.DeductibleInputVat)
                Add(debitByCategory, AccountingCategories.InputVat, line.FunctionalTaxAmount);
        }

        var settlements = await LoadPurchaseWithholdingSettlementsAsync(
            connection, transaction, source, document.FunctionalGrandTotal, cancellationToken);
        if(settlements.Issue is { } issue) return FinancialFactsResult.Pending("AccountMappingMissing",issue);
        var lines = debitByCategory.Select(value => new CategoryLineSpec(
                value.Key, value.Value, 0, partyId, $"Costo de compra {document.DocumentNumber}"))
            .Concat(settlements.Categories.Select(value => new CategoryLineSpec(
                value.Category, 0, value.Amount, partyId, $"Costo de compra {document.DocumentNumber}")))
            .ToArray();
        if (decimal.Round(lines.Sum(value => value.Debit), 4) != document.FunctionalGrandTotal ||
            decimal.Round(lines.Sum(value => value.Credit) + settlements.Manual.Sum(value => value.Amount), 4)
                != document.FunctionalGrandTotal)
            throw new InvalidOperationException("The additional cost document does not reconcile for accounting.");
        return FinancialFactsResult.Ready(FinancialFacts.PurchaseCostDocument(
            document.DocumentNumber, lines, settlements.Manual, partyId));
    }

    private static async Task<FinancialFactsResult> LoadGoodsReceiptCostRevisionFactsAsync(
        SqlConnection connection, SqlTransaction transaction, SourceEnvelope source,
        CancellationToken cancellationToken)
    {
        var revision = GoodsReceiptContractSerializer.DeserializeCostRevision(source.PayloadJson);
        if (revision.TenantId != source.TenantId || revision.BusinessId != source.BusinessId ||
            revision.RevisionId != source.DocumentId)
            throw new InvalidOperationException("The cost revision does not match its accounting source.");
        Guid partyId;
        decimal inventoryChange;
        await using (var command = new SqlCommand("""
            SELECT supplier.PartyId,
              COALESCE((SELECT SUM(movement.ValueChange) FROM dbo.InventoryMovements movement
                WHERE movement.DocumentId=@RevisionId AND movement.DocumentType=N'GoodsReceiptCostRevision'
                  AND movement.BusinessId=@BusinessId
                  AND movement.MovementType IN(N'GoodsReceiptCostRevision',N'GoodsReceiptQuantityCorrection')),0)
            FROM purchasing.GoodsReceiptCostRevisions revision
            JOIN dbo.GoodsReceipts receipt ON receipt.GoodsReceiptId=revision.GoodsReceiptId
              AND receipt.BusinessId=revision.BusinessId
            JOIN dbo.Suppliers supplier ON supplier.SupplierId=receipt.SupplierId
              AND supplier.TenantId=@TenantId
            WHERE revision.RevisionId=@RevisionId AND revision.BusinessId=@BusinessId
              AND revision.GoodsReceiptId=@ReceiptId AND revision.Status=N'Processed';
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("@TenantId", source.TenantId);
            command.Parameters.AddWithValue("@BusinessId", source.BusinessId);
            command.Parameters.AddWithValue("@RevisionId", source.DocumentId);
            command.Parameters.AddWithValue("@ReceiptId", revision.GoodsReceiptId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("The accepted cost revision was not processed.");
            partyId = reader.GetGuid(0);
            inventoryChange = reader.GetDecimal(1);
        }
        if (revision.CostEdit is { } edit)
            return await LoadGoodsReceiptCostEditFactsAsync(connection, transaction,
                revision, edit, partyId, inventoryChange, cancellationToken);
        var credits = revision.ReferencedCostDocuments.SelectMany(document =>
            document.Lines.Select(line => new ManualLineSpec(line.AccountId, 0,
                line.FunctionalAmount, line.PartyId, line.CostCenterId,
                $"Costo de {document.EntryNumber} aplicado a {revision.ReceiptNumber}"))).ToArray();
        if (credits.Length == 0 || credits.Any(line => line.Credit <= 0))
            throw new InvalidOperationException("The cost revision has no distributable amount.");
        var total = decimal.Round(credits.Sum(line => line.Credit), 4,
            MidpointRounding.AwayFromZero);
        var currentExpense = total - inventoryChange;
        var lines = new List<CategoryLineSpec>(2);
        if (inventoryChange != 0)
            lines.Add(new(AccountingCategories.Inventory,
                Math.Max(0m, inventoryChange), Math.Max(0m, -inventoryChange),
                partyId, $"Inventario ajustado por {revision.ReceiptNumber}"));
        if (currentExpense != 0)
            lines.Add(new(AccountingCategories.CostOfGoodsSold,
                Math.Max(0m, currentExpense), Math.Max(0m, -currentExpense),
                partyId, $"Costo corriente asociado a {revision.ReceiptNumber}"));
        if (decimal.Round(lines.Sum(line => line.Debit) - lines.Sum(line => line.Credit), 4) != total)
            throw new InvalidOperationException("The cost revision does not balance with its source voucher.");
        return FinancialFactsResult.Ready(FinancialFacts.PurchaseCostRevision(
            revision.ReceiptNumber, partyId, lines, credits));
    }

    private static async Task<FinancialFactsResult> LoadGoodsReceiptCostEditFactsAsync(
        SqlConnection connection, SqlTransaction transaction,
        GoodsReceiptCostRevisionPayload revision, GoodsReceiptCostEditSnapshot edit,
        Guid partyId, decimal inventoryChange, CancellationToken cancellationToken)
    {
        var activeIds = edit.CurrentReferencedDocuments.Select(item => item.AssociationId).ToHashSet();
        var removed = edit.PreviousReferencedDocuments
            .Where(item => !activeIds.Contains(item.AssociationId)).ToArray();
        var activeAdditionalIds = edit.CurrentAdditionalDocuments
            .Select(item => item.CostDocumentId).ToHashSet();
        var removedAdditional = edit.PreviousAdditionalDocuments
            .Where(item => !activeAdditionalIds.Contains(item.CostDocumentId)).ToArray();
        var removedIds = removed.Select(item => item.AssociationId)
            .Concat(removedAdditional.Select(item => item.CostDocumentId)).ToArray();
        if (removedIds.Length > 0)
        {
            await using var removal = new SqlCommand("""
                UPDATE assignment SET RemovedByRevisionId=@RevisionId
                FROM purchasing.GoodsReceiptCostDocuments assignment
                JOIN OPENJSON(@Removed) WITH(AssociationId uniqueidentifier '$') requested
                  ON requested.AssociationId=assignment.CostDocumentId
                JOIN dbo.GoodsReceipts receipt ON receipt.GoodsReceiptId=assignment.GoodsReceiptId
                  AND receipt.BusinessId=@BusinessId
                WHERE assignment.GoodsReceiptId=@ReceiptId
                  AND assignment.RemovedByRevisionId IS NULL;
                """, connection, transaction);
            removal.Parameters.AddWithValue("@RevisionId", revision.RevisionId);
            removal.Parameters.AddWithValue("@ReceiptId", revision.GoodsReceiptId);
            removal.Parameters.AddWithValue("@BusinessId", revision.BusinessId);
            removal.Parameters.Add("@Removed", SqlDbType.NVarChar, -1).Value =
                JsonSerializer.Serialize(removedIds);
            if (await removal.ExecuteNonQueryAsync(cancellationToken) != removedIds.Length)
                throw new InvalidOperationException(
                    "Una factura o comprobante de costo cambió antes de aplicar su retiro.");
        }
        var costChange = edit.CurrentLines.Sum(line => line.RecognizedInventoryCostAmount) -
            edit.PreviousLines.Sum(line => line.RecognizedInventoryCostAmount);
        var stockLines = new HashSet<int>();
        await using (var stock = new SqlCommand("""
            SELECT DISTINCT entry.LineNumber
            FROM purchasing.ReceiptLineEntries(@ReceiptId,@BusinessId) entry;
            """, connection, transaction))
        {
            stock.Parameters.AddWithValue("@ReceiptId", revision.GoodsReceiptId);
            stock.Parameters.AddWithValue("@BusinessId", revision.BusinessId);
            await using var reader = await stock.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) stockLines.Add(reader.GetInt32(0));
        }
        var managedChange = edit.CurrentLines.Where(line => stockLines.Contains(line.LineNumber))
            .Sum(line => line.RecognizedInventoryCostAmount) - edit.PreviousLines
            .Where(line => stockLines.Contains(line.LineNumber)).Sum(line => line.RecognizedInventoryCostAmount);
        var vatChange = DeductiblePurchaseVat(edit.CurrentLines) - DeductiblePurchaseVat(edit.PreviousLines);
        var payableChange = edit.CurrentPayable - edit.PreviousPayable;
        Guid? originalPositionAccountId = null;
        if (payableChange != 0m)
        {
            await using var original = new SqlCommand("""
                SELECT opening.AccountId,opening.Issue
                FROM dbo.Payables payable
                CROSS APPLY accounting.ObligationOpeningAccount(@TenantId,@BusinessId,N'Payable',
                  payable.OpeningEntryId,payable.OpeningEntryLineNumber,@PartyId) opening
                WHERE payable.SourceDocumentId=@ReceiptId AND payable.SourceDocumentType=N'GoodsReceipt'
                  AND payable.SourceLineId IS NULL AND payable.BusinessId=@BusinessId;
                """, connection, transaction);
            original.Parameters.AddWithValue("@TenantId", revision.TenantId);
            original.Parameters.AddWithValue("@BusinessId", revision.BusinessId);
            original.Parameters.AddWithValue("@ReceiptId", revision.GoodsReceiptId);
            original.Parameters.AddWithValue("@PartyId", partyId);
            await using var reader = await original.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken) || reader.IsDBNull(0) || !reader.IsDBNull(1))
                return FinancialFactsResult.Pending("OriginalPositionAccountMissing",
                    "La corrección requiere identificar el auxiliar de apertura de la obligación original.");
            originalPositionAccountId = reader.GetGuid(0);
            if (await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("The receipt has more than one original payable.");
        }
        var categoryChanges = new Dictionary<string, decimal>(StringComparer.Ordinal);
        void AddCategory(string category, decimal amount)
        {
            if (amount != 0m)
                categoryChanges[category] = categoryChanges.GetValueOrDefault(category) + amount;
        }
        AddCategory(AccountingCategories.Inventory, inventoryChange);
        AddCategory(AccountingCategories.CostOfGoodsSold, managedChange - inventoryChange);
        AddCategory(AccountingCategories.PurchasesExpense, costChange - managedChange);
        AddCategory(AccountingCategories.PurchasesExpense,
            removedAdditional.SelectMany(item => item.Lines)
                .SelectMany(item => item.Allocations)
                .Sum(item => item.FunctionalAmount) -
            (revision.NewAdditionalCostDocuments ?? []).SelectMany(item => item.Lines)
                .SelectMany(item => item.Allocations)
                .Sum(item => item.FunctionalAmount));
        AddCategory(AccountingCategories.InputVat, vatChange);
        AddCategory(AccountingCategories.AccountsPayable, -payableChange);

        var withheld = edit.CurrentWithholding.Lines
            .GroupBy(line => (line.Kind, line.AccountId))
            .ToDictionary(group => group.Key, group => group.Sum(line => line.Amount));
        foreach (var old in edit.PreviousWithholding.Lines.GroupBy(line => (line.Kind, line.AccountId)))
            withheld[old.Key] = withheld.GetValueOrDefault(old.Key) - old.Sum(line => line.Amount);
        var kinds = withheld.Where(item => item.Key.AccountId is null && item.Value != 0m)
            .Select(item => item.Key.Kind).Distinct().ToArray();
        var mappings = new Dictionary<string, string>(StringComparer.Ordinal);
        if (kinds.Length > 0)
        {
            await using var lookup = new SqlCommand("""
                SELECT optionValue.value,mapping.Category
                FROM OPENJSON(@Kinds) optionValue
                JOIN dbo.AccountingSourceCategoryMappings mapping
                  ON mapping.SourceType=N'PurchaseWithholdingKind'
                 AND mapping.SourceCode=optionValue.value
                JOIN dbo.AccountingConfigurationProfiles profile
                  ON profile.ProfileCode=mapping.ProfileCode
                 AND profile.IsDefault=1 AND profile.IsActive=1;
                """, connection, transaction);
            lookup.Parameters.Add("@Kinds", SqlDbType.NVarChar, -1).Value =
                JsonSerializer.Serialize(kinds);
            await using var reader = await lookup.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                mappings.Add(reader.GetString(0), reader.GetString(1));
            if (mappings.Count != kinds.Length)
                return FinancialFactsResult.Pending("MissingAccountMapping",
                    "Una retención de compra no tiene categoría contable configurada.");
        }
        var direct = new List<ManualLineSpec>();
        foreach (var document in removed)
            foreach (var line in document.Lines)
                direct.Add(new(line.AccountId, line.FunctionalAmount, 0m,
                    line.PartyId, line.CostCenterId,
                    $"Costo de {document.EntryNumber} retirado de {revision.ReceiptNumber}"));
        foreach (var document in revision.ReferencedCostDocuments)
            foreach (var line in document.Lines)
                direct.Add(new(line.AccountId, 0m, line.FunctionalAmount,
                    line.PartyId, line.CostCenterId,
                    $"Costo de {document.EntryNumber} aplicado a {revision.ReceiptNumber}"));
        foreach (var change in withheld.Where(item => item.Value != 0m))
        {
            var signed = -change.Value;
            if (change.Key.AccountId is { } accountId)
                direct.Add(new(accountId, Math.Max(0m, signed), Math.Max(0m, -signed),
                    partyId, null, $"Retención corregida de {revision.ReceiptNumber}"));
            else
                AddCategory(mappings[change.Key.Kind], signed);
        }
        var categories = categoryChanges.Where(item => item.Value != 0m)
            .Select(item => new CategoryLineSpec(item.Key,
                Math.Max(0m, item.Value), Math.Max(0m, -item.Value),
                partyId, $"Costos corregidos de {revision.ReceiptNumber}"))
            .ToArray();
        if (decimal.Round(categories.Sum(item => item.Debit - item.Credit) +
            direct.Sum(item => item.Debit - item.Credit), 4) != 0m)
            throw new InvalidOperationException(
                "El ajuste de costos y la cuenta por pagar no concilian.");
        return FinancialFactsResult.Ready(FinancialFacts.PurchaseCostRevision(
            revision.ReceiptNumber, partyId, categories, direct) with
        {
            OriginalPositionAccountId = originalPositionAccountId
        });
    }

    private sealed record PurchaseWithholdingSettlements(
        IReadOnlyList<(string Category, decimal Amount)> Categories,
        IReadOnlyList<(Guid AccountId, decimal Amount)> Manual,string? Issue=null);

    private static async Task<PurchaseWithholdingSettlements>
        LoadPurchaseWithholdingSettlementsAsync(
            SqlConnection connection, SqlTransaction transaction, SourceEnvelope source,
            decimal grossTotal, CancellationToken cancellationToken,
            decimal anticipatedDiscount = 0m)
    {
        await using var command = new SqlCommand("""
            SELECT NetAmount FROM dbo.DocumentWithholdingSnapshots
            WHERE DocumentId=@DocumentId AND DocumentType=@DocumentType AND BusinessId=@BusinessId;
            SELECT w.Kind,SUM(w.Amount),m.Category,w.AccountId,
                   MIN(CASE WHEN w.AccountId IS NULL OR
                     eligible.AccountId IS NOT NULL
                     THEN 1 ELSE 0 END)
            FROM dbo.DocumentWithholdingLines w
            JOIN dbo.DocumentWithholdingSnapshots snapshot
              ON snapshot.DocumentId=w.DocumentId AND snapshot.DocumentType=w.DocumentType
              AND snapshot.BusinessId=@BusinessId
            LEFT JOIN (dbo.AccountingSourceCategoryMappings m
              INNER JOIN dbo.AccountingConfigurationProfiles p ON p.ProfileCode=m.ProfileCode
                AND p.IsDefault=1 AND p.IsActive=1)
              ON m.SourceType=N'PurchaseWithholdingKind' AND m.SourceCode=w.Kind
            OUTER APPLY accounting.PostingAccountReadiness(@TenantId,m.Category,w.AccountId) eligible
            WHERE w.DocumentId=@DocumentId AND w.DocumentType=@DocumentType
            GROUP BY w.Kind,m.Category,w.AccountId ORDER BY w.Kind,w.AccountId;
            """, connection, transaction);
        command.Parameters.AddWithValue("@DocumentId", source.DocumentId);
        command.Parameters.AddWithValue("@DocumentType", source.DocumentType);
        command.Parameters.AddWithValue("@BusinessId", source.BusinessId);
        command.Parameters.AddWithValue("@TenantId", source.TenantId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return new([(AccountingCategories.AccountsPayable, grossTotal - anticipatedDiscount)], []);
        var netAmount = reader.GetDecimal(0) - anticipatedDiscount;
        if (netAmount < 0m)
            throw new InvalidOperationException("The anticipated financial discount exceeds the payable after withholding.");
        var settlements = new List<(string Category, decimal Amount)>();
        var manual = new List<(Guid AccountId, decimal Amount)>();
        if (netAmount > 0) settlements.Add((AccountingCategories.AccountsPayable, netAmount));
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (reader.GetInt32(4) != 1)
                return new([],[],"El auxiliar de una retención puntual no está disponible o no corresponde a su propósito y sede. Revisa la configuración antes de reintentar.");
            if (!reader.IsDBNull(3)) manual.Add((reader.GetGuid(3), reader.GetDecimal(1)));
            else if (!reader.IsDBNull(2)) settlements.Add((reader.GetString(2), reader.GetDecimal(1)));
            else return new([],[],"Falta la parametrización contable del tipo de retención. Revisa la configuración antes de reintentar.");
        }
        if (decimal.Round(settlements.Sum(item => item.Amount) + manual.Sum(item => item.Amount), 4) !=
            decimal.Round(grossTotal - anticipatedDiscount, 4))
            throw new InvalidOperationException("The payable and withholding settlements do not reconcile.");
        return new(settlements, manual);
    }

    private static async Task<FinancialFactsResult> LoadExpenseFactsAsync(
        SqlConnection connection, SqlTransaction transaction, SourceEnvelope source,
        CancellationToken cancellationToken)
    {
        var expense = ReadExpenseSource(source);
        // Account selection is automatic only when a concept is present. Read
        // all current concept accounts with the supplier in the existing trip.
        var concepts = (expense.Lines is { Count: > 0 }
            ? expense.Lines.Where(line => line.ConceptId.HasValue).Select(line => line.ConceptId!.Value)
            : expense.ConceptId.HasValue ? Enumerable.Repeat(expense.ConceptId.Value,1) : Enumerable.Empty<Guid>())
            .Distinct().ToArray();
        var explicitAccounts=(expense.Lines is { Count: > 0 }
            ? expense.Lines.Where(line=>!line.ConceptId.HasValue).Select(line=>line.ExpenseAccountId)
            : !expense.ConceptId.HasValue ? Enumerable.Repeat(expense.ExpenseAccountId,1) : Enumerable.Empty<Guid>())
            .Distinct().ToArray();
        await using var command = new SqlCommand("""
            SELECT PartyId FROM dbo.Suppliers WHERE SupplierId=@SupplierId AND TenantId=@TenantId;
            SELECT input.ConceptId,ready.AccountId
            FROM OPENJSON(@Concepts) WITH(ConceptId uniqueidentifier '$') input
            LEFT JOIN dbo.ExpenseConcepts concept WITH(HOLDLOCK)
              ON concept.ExpenseConceptId=input.ConceptId AND concept.BusinessId=@BusinessId AND concept.IsActive=1
            OUTER APPLY accounting.PostingAccountReadiness(@TenantId,N'PurchasesExpense',concept.ExpenseAccountId) ready;
            SELECT input.AccountId,ready.AccountId
            FROM OPENJSON(@ExplicitAccounts) WITH(AccountId uniqueidentifier '$') input
            OUTER APPLY accounting.PostingAccountReadiness(@TenantId,N'PurchasesExpense',input.AccountId) ready;
            """, connection, transaction);
        command.Parameters.AddWithValue("@SupplierId", expense.SupplierId);
        command.Parameters.AddWithValue("@TenantId", source.TenantId);
        command.Parameters.AddWithValue("@BusinessId", source.BusinessId);
        command.Parameters.Add("@Concepts",SqlDbType.NVarChar,-1).Value=JsonSerializer.Serialize(concepts);
        command.Parameters.Add("@ExplicitAccounts",SqlDbType.NVarChar,-1).Value=JsonSerializer.Serialize(explicitAccounts);
        var validExplicitCount=0;
        Guid? party;
        var currentAccounts=new Dictionary<Guid,Guid>();
        await using(var reader=await command.ExecuteReaderAsync(cancellationToken))
        {
            if(!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("The expense supplier was not found for accounting.");
            party=reader.IsDBNull(0)?null:reader.GetGuid(0);
            await reader.NextResultAsync(cancellationToken);
            while(await reader.ReadAsync(cancellationToken))
                if(!reader.IsDBNull(1)) currentAccounts.Add(reader.GetGuid(0),reader.GetGuid(1));
            await reader.NextResultAsync(cancellationToken);
            while(await reader.ReadAsync(cancellationToken))
                if(!reader.IsDBNull(1)) validExplicitCount++;
        }
        if(currentAccounts.Count!=concepts.Length || validExplicitCount!=explicitAccounts.Length)
            return FinancialFactsResult.Pending("AccountMappingMissing",
                "No se contabilizó el gasto. Revisa los auxiliares explícitos y los conceptos vigentes: debe estar activo, ser contabilizable y corresponder a gasto o costo en esta sede.");
        foreach(var item in currentAccounts)
            source.AppliedAccountMappings[$"ExpenseConcept:{item.Key:D}"]=item.Value;
        var accountId=expense.Lines is not { Count: > 0 } && expense.ConceptId is { } conceptId
            ? currentAccounts[conceptId] : expense.ExpenseAccountId;
        var lines=expense.Lines?.Select(line=>line.ConceptId is { } id
            ? line with {ExpenseAccountId=currentAccounts[id]} : line).ToArray();
        var settlements = await LoadPurchaseWithholdingSettlementsAsync(connection, transaction,
            source, expense.GrossAmount, cancellationToken);
        if(settlements.Issue is { } issue) return FinancialFactsResult.Pending("AccountMappingMissing",issue);
        ManualLineSpec? paidCash = null;
        if (expense.Payment is {} payment)
        {
            var applied = source.AppliedPaymentMethods is {Count:1} methods ? methods[0] : null;
            if (applied is null || applied.PaymentMethodId != payment.PaymentMethodId || applied.MethodCode != payment.MethodCode)
                return FinancialFactsResult.Pending("AccountMappingMissing","No fue posible resolver la forma de efectivo del gasto pagado.");
            paidCash = new(applied.AccountId,0,payment.Amount,party,expense.CostCenterId,$"Pago de gasto {expense.DocumentNumber}");
        }
        return FinancialFactsResult.Ready(FinancialFacts.Expense(expense.DocumentNumber, party,
            expense.TaxExclusiveAmount, expense.VatAmount, expense.GrossAmount,
            paidCash is null ? settlements.Categories : settlements.Categories.Where(item=>item.Category!=AccountingCategories.AccountsPayable).ToArray(),
            accountId, lines, settlements.Manual,paidCash));
    }

    private static ExpenseDocumentPayload ReadExpenseSource(SourceEnvelope source)
    {
        var expense=ExpenseContractSerializer.Deserialize(source.PayloadJson);
        if(expense.ExpenseId!=source.DocumentId||expense.BusinessId!=source.BusinessId||expense.TenantId!=source.TenantId)
            throw new InvalidOperationException("El gasto no coincide con su fuente contable.");
        if(expense.Payment is {} payment && (payment.MethodCode!="Cash"||payment.Amount<=0||payment.Amount!=expense.Withholding.NetAmount
            ||payment.PaymentMethodId is null||payment.PaymentMethodId==Guid.Empty||payment.PaymentMethodVersion is null or <=0||payment.AccountId is not null))
            throw new InvalidOperationException("El pago de efectivo del gasto no coincide con su valor neto y forma configurada.");
        return expense;
    }

    private static async Task<FinancialFactsResult> LoadExpenseCancellationFactsAsync(
        SqlConnection connection, SqlTransaction transaction, SourceEnvelope source,
        CancellationToken cancellationToken)
    {
        var cancellation = Auraly.Contracts.Expenses.ExpenseCancellationSerializer.Deserialize(source.PayloadJson);
        var original = cancellation.Original;
        if (cancellation.CancellationId != source.DocumentId || cancellation.BusinessId != source.BusinessId ||
            original.BusinessId != source.BusinessId || original.TenantId != source.TenantId ||
            cancellation.PayableCredit + cancellation.SupplierCredit != original.Withholding.NetAmount)
            throw new InvalidOperationException("The expense cancellation does not reconcile with its accounting source.");
        await using var command = new SqlCommand("""
            SELECT PartyId FROM dbo.Suppliers WHERE SupplierId=@SupplierId AND TenantId=(SELECT TenantId FROM dbo.Businesses WHERE BusinessId=@BusinessId);
            SELECT l.AccountId,l.Debit,l.Credit,l.PartyId,l.CostCenterId
            FROM dbo.AccountingEntries e
            JOIN dbo.AccountingSourceDocuments captured ON captured.SourceDocumentId=e.SourceDocumentId
              AND captured.SourceDocumentType=e.SourceDocumentType AND captured.TenantId=e.TenantId
              AND captured.BusinessId=e.BusinessId AND captured.PayloadHash=e.SourcePayloadHash
            JOIN dbo.AccountingPostingJobs posted ON posted.SourceDocumentId=captured.SourceDocumentId
              AND posted.SourceDocumentType=captured.SourceDocumentType AND posted.TenantId=captured.TenantId
              AND posted.BusinessId=captured.BusinessId AND posted.SourcePayloadHash=captured.PayloadHash
              AND posted.Status=N'Posted' AND posted.AccountingEntryRequired=1
            JOIN dbo.AccountingEntryLines l ON l.EntryId=e.EntryId
            WHERE e.SourceDocumentId=@ExpenseId AND e.SourceDocumentType=N'Expense'
              AND e.BusinessId=@BusinessId AND e.TenantId=@TenantId
            ORDER BY l.LineNumber;
            """, connection, transaction);
        command.Parameters.AddWithValue("@SupplierId", original.SupplierId);
        command.Parameters.AddWithValue("@BusinessId", source.BusinessId);
        command.Parameters.AddWithValue("@ExpenseId", original.ExpenseId);
        command.Parameters.AddWithValue("@TenantId", source.TenantId);
        var originalLines = new List<ManualLineSpec>();
        Guid party;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("The cancelled expense supplier was not found for accounting.");
            party = reader.GetGuid(0);
            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                originalLines.Add(new(reader.GetGuid(0), reader.GetDecimal(1), reader.GetDecimal(2),
                    reader.IsDBNull(3) ? null : reader.GetGuid(3),
                    reader.IsDBNull(4) ? null : reader.GetGuid(4), ""));
        }
        var firstCapturedLine=original.Lines is {Count:>0}?original.Lines[0]:null;
        var firstIsExplicit=firstCapturedLine is not null?firstCapturedLine.ConceptId is null:original.ConceptId is null;
        var firstCapturedAccount=firstCapturedLine?.ExpenseAccountId??original.ExpenseAccountId;
        if (originalLines.Sum(line => line.Debit) != original.GrossAmount ||
            originalLines.Sum(line => line.Credit) != original.GrossAmount ||
            originalLines.Count == 0 || (firstIsExplicit && originalLines[0].AccountId != firstCapturedAccount) ||
            (original.Lines is null && originalLines[0].Debit != original.TaxExclusiveAmount))
            throw new InvalidOperationException("The original expense journal does not reconcile with the cancellation.");
        // The immutable journal, not today's mappings, owns the reversal. Expense
        // debits precede settlements; the first credit is the net payable.
        var payableLineIndex = originalLines.FindIndex(line => line.Credit > 0);
        if (original.Withholding.NetAmount > 0 &&
            (payableLineIndex < 0 || originalLines.Count <= payableLineIndex ||
             originalLines[payableLineIndex].Credit != original.Withholding.NetAmount ||
             originalLines[payableLineIndex].Debit != 0))
            throw new InvalidOperationException("The original expense payable line is missing.");
        var description = $"Anulación gasto {original.DocumentNumber}";
        var reversed = new List<ManualLineSpec>(originalLines.Count + 1);
        for (var i = 0; i < originalLines.Count; i++)
        {
            var line = originalLines[i];
            if (i == payableLineIndex && original.Withholding.NetAmount > 0)
            {
                if (cancellation.PayableCredit > 0)
                    reversed.Add(new(line.AccountId, cancellation.PayableCredit, 0,
                        line.PartyId, line.CostCenterId, description));
                continue;
            }
            reversed.Add(new(line.AccountId, line.Credit, line.Debit,
                line.PartyId, line.CostCenterId, description));
        }
        if (cancellation.SupplierCredit > 0)
        {
            var accounts = await ResolveAccountsAsync(connection, transaction, source,
                new HashSet<string>(StringComparer.Ordinal)
                    { AccountingCategories.SupplierCreditsReceivable }, cancellationToken);
            if (!accounts.TryGetValue(AccountingCategories.SupplierCreditsReceivable, out var accountId))
                return FinancialFactsResult.Pending("MissingAccountMapping",
                    "Supplier credits receivable has no active accounting mapping.");
            reversed.Add(new(accountId, cancellation.SupplierCredit, 0,
                party, original.CostCenterId, description, OpeningKind: JournalOpeningKind.SupplierCredit,
                OpeningDocumentId: cancellation.CancellationId));
        }
        if (reversed.Sum(line => line.Debit) != reversed.Sum(line => line.Credit))
            throw new InvalidOperationException("The expense cancellation journal does not balance.");
        return FinancialFactsResult.Ready(FinancialFacts.ExpenseCancellation(
            original.DocumentNumber, party, reversed));
    }

    private static async Task<List<JournalLine>> LoadPurchaseReturnReversalAsync(
        SqlConnection connection, SqlTransaction transaction, SourceEnvelope source, Guid previous,
        int replacementLineCount, CancellationToken token)
    {
        // Prior revisions also contain a reversal. Only undo their own replacement lines.
        await using var command = new SqlCommand("""
            UPDATE dbo.PurchaseReturnFinancialEffects SET ReplacementLineCount=@Count
              WHERE PurchaseReturnId=@Current AND ReplacementLineCount IS NULL;
            IF @@ROWCOUNT<>1 THROW 51683,N'No se encontró la corrección de la nota.',1;
            SELECT l.AccountId,l.Credit,l.Debit,l.PartyId,l.CostCenterId,r.DocumentNumber,l.BaseAmount
            FROM dbo.AccountingEntries e JOIN dbo.AccountingEntryLines l ON l.EntryId=e.EntryId
            JOIN dbo.AccountingPeriods period WITH(UPDLOCK,HOLDLOCK)
              ON period.PeriodId=e.PeriodId AND period.TenantId=e.TenantId AND period.Status=N'Open'
            JOIN dbo.PurchaseReturns r ON r.PurchaseReturnId=e.SourceDocumentId AND r.BusinessId=e.BusinessId
            JOIN dbo.PurchaseReturnFinancialEffects f ON f.PurchaseReturnId=r.PurchaseReturnId
            WHERE e.SourceDocumentId=@Previous AND e.SourceDocumentType=N'PurchaseReturn'
              AND e.BusinessId=@Business AND e.TenantId=@Tenant
              AND (f.ReplacementLineCount IS NULL OR l.LineNumber<=f.ReplacementLineCount)
            ORDER BY l.LineNumber;
            """,connection,transaction);
        command.Parameters.AddWithValue("@Current",source.DocumentId);
        command.Parameters.AddWithValue("@Previous",previous);
        command.Parameters.AddWithValue("@Business",source.BusinessId);
        command.Parameters.AddWithValue("@Tenant",source.TenantId);
        command.Parameters.AddWithValue("@Count",replacementLineCount);
        var reversal = new List<JournalLine>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            reversal.Add(new(reader.GetGuid(0),reader.GetDecimal(1),reader.GetDecimal(2),
                reader.IsDBNull(3) ? null : reader.GetGuid(3),reader.GetGuid(4),
                $"Reversión de nota {reader.GetString(5)}", BaseAmount: reader.IsDBNull(6) ? null : reader.GetDecimal(6)));
        if (reversal.Count < 2)
            throw new InvalidOperationException("El asiento original no está disponible en un período abierto.");
        return reversal;
    }

    private static async Task<FinancialFactsResult> LoadPurchaseReturnFactsAsync(
        SqlConnection connection, SqlTransaction transaction, SourceEnvelope source,
        CancellationToken cancellationToken)
    {
        var returnSnapshot = PurchaseReturnContractSerializer.Deserialize(source.PayloadJson);
        if (returnSnapshot.ReturnId != source.DocumentId || returnSnapshot.BusinessId != source.BusinessId)
            throw new InvalidOperationException("The purchase return snapshot does not match its accounting source.");
        var netSettlement = PurchaseReturnSupplierSettlement(returnSnapshot);
        var anticipatedFinancialDiscount = returnSnapshot.Lines.Sum(line => line.FinancialDiscountAmount);
        var financialDiscountAdjustment = returnSnapshot.Lines.Sum(line => line.FinancialDiscountAdjustment);
        string number; string currency; decimal total; decimal payableCredit;
        decimal supplierCredit; Guid partyId;
        Guid? originalPositionAccountId; string? originalPositionIssue;
        await using (var command = new SqlCommand("""
            SELECT r.DocumentNumber,r.CurrencyCode,r.TotalAmount,
                   e.PayableCreditAmount,e.SupplierCreditAmount,s.PartyId,opening.AccountId,opening.Issue
            FROM dbo.PurchaseReturns r
            INNER JOIN dbo.PurchaseReturnFinancialEffects e
              ON e.PurchaseReturnId=r.PurchaseReturnId
            INNER JOIN dbo.Suppliers s ON s.SupplierId=r.SupplierId AND s.TenantId=@TenantId
            LEFT JOIN dbo.Payables originalBalance ON originalBalance.PayableId=e.PayableId AND originalBalance.BusinessId=r.BusinessId
            CROSS APPLY accounting.ObligationOpeningAccount(@TenantId,@BusinessId,N'Payable',
              originalBalance.OpeningEntryId,originalBalance.OpeningEntryLineNumber,s.PartyId) opening
            WHERE r.PurchaseReturnId=@DocumentId AND r.BusinessId=@BusinessId;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("@DocumentId", source.DocumentId);
            command.Parameters.AddWithValue("@BusinessId", source.BusinessId);
            command.Parameters.AddWithValue("@TenantId", source.TenantId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException(
                    "The purchase return financial effects were not found for accounting.");
            number=reader.GetString(0); currency=reader.GetString(1);
            total=reader.GetDecimal(2); payableCredit=reader.GetDecimal(3);
            supplierCredit=reader.GetDecimal(4); partyId=reader.GetGuid(5);
            originalPositionAccountId=reader.IsDBNull(6)?null:reader.GetGuid(6);
            originalPositionIssue=reader.IsDBNull(7)?null:reader.GetString(7);
        }
        if (currency != "COP")
            return FinancialFactsResult.Pending("ForeignCurrencyUnsupported",
                $"Currency '{currency}' requires an exchange-rate accounting policy.");
        if (payableCredit>0 && (originalPositionAccountId is null || originalPositionIssue is not null))
            return FinancialFactsResult.Pending("OriginalPositionAccountMissing",
                $"No se aplicó la devolución a la obligación. {originalPositionIssue ?? "Falta identificar el auxiliar original."}");
        var creditAccount = supplierCredit > 0 ? returnSnapshot.SupplierCreditAccountId : null;
        if (creditAccount is { } accountId)
        {
            await using var account = new SqlCommand("""
                SELECT 1 FROM accounting.PostingAccountReadiness(@Tenant,@Category,@Account);
                """, connection, transaction);
            account.Parameters.AddWithValue("@Tenant",source.TenantId);
            account.Parameters.AddWithValue("@Category",AccountingCategories.SupplierCreditsReceivable);
            account.Parameters.AddWithValue("@Account",accountId);
            if (await account.ExecuteScalarAsync(cancellationToken) is null)
                return FinancialFactsResult.Pending("SupplierCreditAccountUnavailable",
                    "El auxiliar de saldo a favor elegido en la devolución ya no está disponible.");
        }
        if (returnSnapshot.Discount is { } discount)
        {
            if (payableCredit + supplierCredit != total || total != discount.Amount ||
                (discount.PayableId is null && payableCredit != 0))
                throw new InvalidOperationException("La nota de descuento no concilia con el crédito del proveedor.");
            var description = $"Nota crédito por valor {number}";
            var lines = new List<CategoryLineSpec>
            {
                new(AccountingCategories.SupplierCommercialDiscount, 0, total, partyId, description,
                    AccountId: discount.AccountId),
            };
            if (payableCredit > 0)
                lines.Add(new(AccountingCategories.AccountsPayable, payableCredit, 0, partyId, description));
            if (supplierCredit > 0)
                lines.Add(new(AccountingCategories.SupplierCreditsReceivable, supplierCredit, 0, partyId, description,
                    JournalOpeningKind.SupplierCredit, source.DocumentId));
            return FinancialFactsResult.Ready(new(description, partyId, 0, 0, 0, 0, [], true, true, false, false,
                DirectCategoryLines: lines, OriginalPositionAccountId: originalPositionAccountId, SupplierCreditAccountId: creditAccount));
        }
        if (returnSnapshot.UnlinkedPartySiteId.HasValue)
        {
            if (!returnSnapshot.UnlinkedCostCenterId.HasValue || payableCredit != 0 || supplierCredit != total ||
                returnSnapshot.TotalAmount != total || returnSnapshot.TaxAmount != 0)
                throw new InvalidOperationException("La devolución sin compra no concilia con el saldo a favor.");
            var value = await InventoryCostAsync(connection, transaction, source.DocumentId, source.DocumentType,
                cancellationToken, "PurchaseReturn");
            var description = $"Devolución de proveedor sin compra {number}";
            var lines = new List<CategoryLineSpec>
            {
                new(AccountingCategories.SupplierCreditsReceivable, total, 0, partyId, description,
                    JournalOpeningKind.SupplierCredit, source.DocumentId),
            };
            if (value > 0) lines.Add(new(AccountingCategories.Inventory, 0, value, partyId, description));
            if (value != total) lines.Add(new(AccountingCategories.PurchaseReturnValuationDifference,
                Math.Max(0, value - total), Math.Max(0, total - value), partyId, description));
            return FinancialFactsResult.Ready(new(description, partyId, 0, 0, 0, 0, [], true, true, false, false,
                DirectCategoryLines: lines, SupplierCreditAccountId: creditAccount));
        }
        if (returnSnapshot.OriginalGoodsReceiptId is not { } originalReceiptId)
            throw new InvalidOperationException("La devolución física no identifica la compra original.");
        decimal deductibleVat; decimal acquisitionAmount;
        await using (var command = new SqlCommand("""
            DECLARE @DeductibleVat decimal(19,4),@AcquisitionAmount decimal(19,4);
            SELECT @DeductibleVat=COALESCE(SUM(CASE WHEN TaxTreatment=N'DeductibleInputVat'
                       THEN TaxAmount ELSE 0 END),0),
                   @AcquisitionAmount=COALESCE(SUM(NetAmount+CASE WHEN TaxTreatment=N'CapitalizedCost'
                       THEN TaxAmount ELSE 0 END),0)
            FROM dbo.PurchaseReturnLines WHERE PurchaseReturnId=@DocumentId;
            SELECT @DeductibleVat,@AcquisitionAmount;
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("@DocumentId", source.DocumentId);
            await using var reader=await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            deductibleVat=reader.GetDecimal(0); acquisitionAmount=reader.GetDecimal(1);
        }
        Guid? originalInputVatAccountId = null;
        if (deductibleVat > 0m)
        {
            var originalVat = await LoadAcquisitionVatAccountAsync(connection, transaction,
                source.TenantId, source.BusinessId, originalReceiptId, cancellationToken);
            if (originalVat.Issue is not null || originalVat.AccountId is null)
                return FinancialFactsResult.Pending("OriginalInputVatAccountMissing",
                    originalVat.Issue ?? "Falta identificar el auxiliar del IVA de la adquisición original.");
            originalInputVatAccountId = originalVat.AccountId;
        }
        var inventory=await InventoryCostAsync(connection,transaction,
            source.DocumentId,source.DocumentType,cancellationToken,"PurchaseReturn");
        if (total != returnSnapshot.TotalAmount)
            throw new InvalidOperationException("The purchase return total changed after acceptance.");
        var netTotal = netSettlement;
        var expense=decimal.Round(acquisitionAmount-anticipatedFinancialDiscount-inventory,4,
            MidpointRounding.AwayFromZero);
        var withholdingTotal = returnSnapshot.Withholding?.WithholdingTotal ?? 0;
        var withholdings = await LoadReturnWithholdingLinesAsync(connection, transaction, source,
            originalReceiptId, "GoodsReceipt", partyId, true, withholdingTotal, cancellationToken);
        if (withholdings is null)
            return FinancialFactsResult.Pending("OriginalWithholdingAccountMissing", "Revisa los auxiliares contabilizados de las retenciones de la compra original.");
        if(decimal.Round(inventory+expense+deductibleVat-financialDiscountAdjustment-withholdingTotal,4)!=netTotal ||
           decimal.Round(payableCredit+supplierCredit,4)!=netTotal)
            throw new InvalidOperationException(
                "The purchase return does not reconcile with its inventory, tax and financial effects.");
        var settlements=new List<(string Category,decimal Amount)>();
        if(payableCredit>0)settlements.Add((AccountingCategories.AccountsPayable,payableCredit));
        if(supplierCredit>0)settlements.Add((AccountingCategories.SupplierCreditsReceivable,supplierCredit));
        var facts=expense >= 0
            ? FinancialFacts.PurchaseReturn(number,partyId,inventory,expense,deductibleVat,netTotal,settlements,
                supplierCredit > 0 ? source.DocumentId : null, payableCredit>0 ? originalPositionAccountId : null,
                financialDiscountAdjustment)
            : FinancialFacts.PurchaseReturnWithUnrefundedLandedCost(
                number, partyId, inventory, -expense, deductibleVat, settlements,
                supplierCredit > 0 ? source.DocumentId : null, payableCredit>0 ? originalPositionAccountId : null,
                financialDiscountAdjustment);
        return FinancialFactsResult.Ready(facts with {OriginalInputVatAccountId=originalInputVatAccountId, ReturnWithholdingLines=withholdings,
            SupplierCreditAccountId=creditAccount});
    }
    private static Task<FinancialFactsResult> LoadPayablePaymentFactsAsync(
        SqlConnection connection, SqlTransaction transaction, SourceEnvelope source,
        CancellationToken cancellationToken)
    {
        var payment = SupplierPaymentContractSerializer.Deserialize(source.PayloadJson);
        return LoadPortfolioPaymentFactsAsync(connection, transaction, source, false,
            payment.Allocations.Count, payment.Payments.Select(value =>
                (value.MethodCode, value.Amount, value.BankAccountId, value.PaymentMethodId)).ToArray(), cancellationToken);
    }

    private static Task<FinancialFactsResult> LoadReceivablePaymentFactsAsync(
        SqlConnection connection, SqlTransaction transaction, SourceEnvelope source,
        CancellationToken cancellationToken)
    {
        var payment = CustomerPaymentContractSerializer.Deserialize(source.PayloadJson);
        return LoadPortfolioPaymentFactsAsync(connection, transaction, source, true,
            payment.Allocations.Count, payment.Payments.Select(value =>
                (value.MethodCode, value.Amount, value.BankAccountId, value.PaymentMethodId)).ToArray(), cancellationToken);
    }

    private static async Task<FinancialFactsResult> LoadPortfolioPaymentFactsAsync(
        SqlConnection connection, SqlTransaction transaction, SourceEnvelope source, bool receivable,
        int allocationCount, IReadOnlyCollection<(string MethodCode, decimal Amount, Guid? BankAccountId, Guid? PaymentMethodId)> payments,
        CancellationToken cancellationToken)
    {
        // Closed technical table names, selected by the already validated source
        // type. Header and all original opening lines share one bounded read.
        var paymentPrefix = receivable ? "Customer" : "Supplier";
        var roleTable = receivable ? "Customers" : "Suppliers";
        var roleId = receivable ? "CustomerId" : "SupplierId";
        var positionTable = receivable ? "Receivables" : "Payables";
        var positionId = receivable ? "ReceivableId" : "PayableId";
        var kind = receivable ? "Receivable" : "Payable";
        var positionParty = receivable ? "COALESCE(position.PartyId,party.PartyId)" : "party.PartyId";
        var discountColumn = receivable ? "CONVERT(decimal(19,4),NULL)" : "application.FinancialDiscountAdjustment";
        await using var command = new SqlCommand($"""
            SELECT party.PartyId,payment.DocumentNumber,payment.CurrencyCode,payment.TotalAmount
            FROM dbo.{paymentPrefix}Payments payment
            JOIN dbo.{roleTable} party ON party.{roleId}=payment.{roleId} AND party.TenantId=@TenantId
            WHERE payment.PaymentId=@DocumentId AND payment.BusinessId=@BusinessId AND payment.Status=N'Processed';
            SELECT application.Amount,position.DocumentNumber,opening.AccountId,
              {positionParty},CASE WHEN position.{positionId} IS NULL THEN N'La obligación no está disponible en esta sede.'
                WHEN position.CurrencyCode<>N'COP' THEN N'La obligación no está conciliada en COP.'
                ELSE opening.Issue END,{discountColumn}
            FROM dbo.{paymentPrefix}PaymentApplications application
            LEFT JOIN dbo.{positionTable} position ON position.{positionId}=application.{positionId}
              AND position.BusinessId=@BusinessId
            LEFT JOIN dbo.{roleTable} party ON party.{roleId}=position.{roleId} AND party.TenantId=@TenantId
            CROSS APPLY accounting.ObligationOpeningAccount(@TenantId,@BusinessId,@Kind,
              position.OpeningEntryId,position.OpeningEntryLineNumber,{positionParty}) opening
            WHERE application.PaymentId=@DocumentId ORDER BY application.LineNumber;
            SELECT tender.LineNumber,tender.MethodCode,tender.Amount,tender.BankAccountId,
              CASE WHEN tender.PaymentMethodId IS NOT NULL THEN tender.AccountId
                WHEN tender.BankAccountId IS NOT NULL THEN bank.AccountId ELSE configured.AccountId END,
              tender.SourceLineId,tender.PaymentMethodId
            FROM dbo.{paymentPrefix}PaymentTenders tender
            JOIN dbo.{paymentPrefix}Payments payment ON payment.PaymentId=tender.PaymentId AND payment.BusinessId=@BusinessId
            OUTER APPLY accounting.PaymentPostingCategory(
              CASE WHEN @Kind=N'Receivable' THEN N'CustomerPaymentMethod' ELSE N'SupplierPaymentMethod' END,tender.MethodCode) category
            OUTER APPLY accounting.ConfiguredPostingAccount(@TenantId,@BusinessId,
              CASE WHEN tender.PaymentMethodId IS NULL AND tender.BankAccountId IS NULL THEN category.Category END,CONVERT(date,@OccurredAt)) configured
            OUTER APPLY(SELECT value.AccountId FROM OPENJSON(@Banks)
              WITH(BankAccountId uniqueidentifier,AccountId uniqueidentifier) value WHERE value.BankAccountId=tender.BankAccountId) bank
            WHERE payment.PaymentId=@DocumentId AND payment.ParentSourceDocumentId IS NULL ORDER BY tender.LineNumber;
            """, connection, transaction);
        command.Parameters.AddWithValue("@TenantId", source.TenantId);
        command.Parameters.AddWithValue("@BusinessId", source.BusinessId);
        command.Parameters.AddWithValue("@DocumentId", source.DocumentId);
        command.Parameters.AddWithValue("@Kind", kind);
        command.Parameters.AddWithValue("@OccurredAt", source.OccurredAt);
        command.Parameters.Add("@Banks", SqlDbType.NVarChar, -1).Value = source.ResolvedBankAccountsJson ?? "[]";
        Guid partyId;
        string number;
        decimal amount;
        var lines = new List<ManualLineSpec>(allocationCount);
        var tenders = new List<(Guid? AccountId, Guid? LineId, decimal Amount)>();
        string? issue = null;
        var count = 0;
        var discountAdjustment = 0m;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("The processed portfolio payment was not found in its authenticated scope.");
            partyId = reader.GetGuid(0);
            number = reader.GetString(1);
            if (reader.GetString(2) != "COP")
                throw new InvalidOperationException("Portfolio payment accounting currently requires COP.");
            amount = reader.GetDecimal(3);
            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                count++;
                var rowIssue = reader.IsDBNull(4) ? null : reader.GetString(4);
                if (rowIssue is not null || reader.IsDBNull(3) || reader.GetGuid(3) != partyId)
                {
                    issue ??= rowIssue ?? "El tercero de la obligación no coincide con el pago.";
                    continue;
                }
                var adjustment = reader.IsDBNull(5) ? 0m : reader.GetDecimal(5);
                discountAdjustment += adjustment;
                var value = reader.GetDecimal(0) + adjustment;
                lines.Add(new(reader.GetGuid(2), receivable ? 0 : value, receivable ? value : 0, partyId,
                    null,
                    $"{(receivable ? "Recaudo" : "Abono")} a {reader.GetString(1)}"));
            }
            await reader.NextResultAsync(cancellationToken);
            var acceptedMethods = payments.ToArray();
            while (await reader.ReadAsync(cancellationToken))
            {
                var index = tenders.Count;
                if (index >= acceptedMethods.Length || reader.GetInt32(0) != index + 1 ||
                    reader.GetString(1) != acceptedMethods[index].MethodCode ||
                    reader.GetDecimal(2) != acceptedMethods[index].Amount ||
                    (reader.IsDBNull(6) ? (Guid?)null : reader.GetGuid(6)) != acceptedMethods[index].PaymentMethodId ||
                    acceptedMethods[index].PaymentMethodId is null &&
                        (reader.IsDBNull(3) ? (Guid?)null : reader.GetGuid(3)) != acceptedMethods[index].BankAccountId)
                    throw new InvalidOperationException("The accepted payment tender changed after acceptance.");
                tenders.Add((reader.IsDBNull(4) ? null : reader.GetGuid(4),
                    reader.IsDBNull(5) ? null : reader.GetGuid(5), reader.GetDecimal(2)));
            }
            if (tenders.Count != acceptedMethods.Length)
                throw new InvalidOperationException("The accepted payment tender is incomplete.");
        }
        if (issue is not null || count != allocationCount || lines.Count != allocationCount)
            return FinancialFactsResult.Pending("OriginalPositionAccountMissing",
                $"No se aplicó el {(receivable ? "recaudo" : "pago")}. Revisa la conciliación de la cuenta de apertura: " +
                (issue ?? "Faltan partidas de las obligaciones seleccionadas."));
        if (lines.Sum(line => receivable ? line.Credit : line.Debit) != amount + discountAdjustment)
            throw new InvalidOperationException("The original position amounts do not match the accepted payment.");
        if (tenders.Any(tender => tender.LineId.HasValue))
        {
            if (tenders.Any(tender => !tender.LineId.HasValue))
                throw new InvalidOperationException("The payment mixes historical and current tender contracts.");
            if (tenders.Any(tender => !tender.AccountId.HasValue))
                return FinancialFactsResult.Pending("AccountMappingMissing",
                    $"El {(receivable ? "recaudo" : "pago")} no se realizó. Falta un auxiliar válido para los medios de pago aceptados. Revisa la configuración y vuelve a procesar.");
            var description = $"{(receivable ? "Recaudo de cartera" : "Pago a proveedor")} {number}";
            lines.AddRange(tenders.Select(tender => new ManualLineSpec(tender.AccountId!.Value,
                receivable ? tender.Amount : 0, receivable ? 0 : tender.Amount, partyId, null, description, tender.LineId)));
            return FinancialFactsResult.Ready(!receivable && discountAdjustment != 0m
                ? FinancialFacts.PayablePaymentWithAccounts(description, partyId, amount, lines, discountAdjustment)
                : FinancialFacts.Manual(description, lines));
        }
        var settlements = await ResolvePaymentSettlementsAsync(connection, transaction, source.TenantId,
            receivable ? "CustomerPaymentMethod" : "SupplierPaymentMethod",
            payments.Select(payment => (payment.MethodCode,payment.Amount,payment.BankAccountId)).ToArray(), cancellationToken);
        return FinancialFactsResult.Ready(receivable
            ? FinancialFacts.ReceivablePayment(number, partyId, amount, settlements, lines)
            : FinancialFacts.PayablePayment(number, partyId, amount, settlements, lines, discountAdjustment));
    }

    private static async Task<IReadOnlyList<(string Category, decimal Amount)>> ResolvePaymentSettlementsAsync(
        SqlConnection connection, SqlTransaction transaction, Guid tenantId, string sourceType,
        IReadOnlyCollection<(string MethodCode, decimal Amount, Guid? BankAccountId)> payments,
        CancellationToken cancellationToken)
    {
        var input = payments.Select((payment, index) => new
        {
            LineNumber = index + 1, payment.MethodCode, payment.Amount, payment.BankAccountId
        }).ToArray();
        await using var command = new SqlCommand("""
            SELECT input.LineNumber,
              CASE WHEN input.BankAccountId IS NOT NULL
                   THEN CONCAT(N'BankAccount:',CONVERT(nvarchar(36),bank.BankAccountId))
                   ELSE mapping.Category END,
              input.Amount
            FROM OPENJSON(@Payments) WITH(
              LineNumber int,MethodCode nvarchar(32),Amount decimal(19,4),BankAccountId uniqueidentifier) input
            LEFT JOIN accounting.BankAccounts bank ON bank.BankAccountId=input.BankAccountId
              AND bank.TenantId=@TenantId
            OUTER APPLY accounting.PaymentPostingCategory(@SourceType,input.MethodCode) mapping
            WHERE (input.BankAccountId IS NOT NULL AND bank.BankAccountId IS NOT NULL)
               OR (input.BankAccountId IS NULL AND mapping.Category IS NOT NULL)
            ORDER BY input.LineNumber;
            """, connection, transaction);
        command.Parameters.AddWithValue("@Payments", JsonSerializer.Serialize(input));
        command.Parameters.AddWithValue("@TenantId", tenantId);
        command.Parameters.AddWithValue("@SourceType", sourceType);
        var result = new List<(string Category, decimal Amount)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add((reader.GetString(1), reader.GetDecimal(2)));
        if (result.Count != input.Length || decimal.Round(result.Sum(value => value.Amount), 4) !=
            decimal.Round(input.Sum(value => value.Amount), 4))
            throw new InvalidOperationException("The payment breakdown could not resolve every accounting destination.");
        return result;
    }

    private static async Task<FinancialFactsResult> LoadRestaurantTipFactsAsync(
        SqlConnection connection, SqlTransaction transaction,
        SourceEnvelope source, CancellationToken cancellationToken)
    {
        var value = JsonSerializer.Deserialize<RestaurantTipAccountingPayload>(source.PayloadJson)
            ?? throw new InvalidOperationException("The restaurant-tip payload is invalid.");
        if (value.CollectionId != source.DocumentId ||
            value.BusinessId != source.BusinessId ||
            value.TenantId != source.TenantId ||
            value.IsReversal != (source.DocumentType == "RestaurantTipReversal") ||
            value.Payment.Amount <= 0)
            throw new InvalidOperationException("The restaurant-tip source is inconsistent.");
        await using var command = new SqlCommand("""
            SELECT TipAmount,TipPaymentsJson,WorkSessionId
            FROM sales.RestaurantAccountCollections
            WHERE CollectionId=@CollectionId AND AccountId=@AccountId
              AND BusinessId=@BusinessId AND TenantId=@TenantId;
            SELECT line.AccountId,line.Credit,line.Debit,line.PartyId,line.CostCenterId
            FROM dbo.AccountingEntries entry JOIN dbo.AccountingEntryLines line ON line.EntryId=entry.EntryId
            WHERE @IsReversal=1 AND entry.SourceDocumentId=@CollectionId AND entry.SourceDocumentType=N'RestaurantTip'
              AND entry.BusinessId=@BusinessId AND entry.TenantId=@TenantId ORDER BY line.LineNumber;
            """, connection, transaction);
        command.Parameters.AddWithValue("@CollectionId", value.CollectionId);
        command.Parameters.AddWithValue("@AccountId", value.AccountId);
        command.Parameters.AddWithValue("@BusinessId", value.BusinessId);
        command.Parameters.AddWithValue("@TenantId", value.TenantId);
        command.Parameters.AddWithValue("@IsReversal", value.IsReversal);
        var description = value.IsReversal
            ? $"Anulación de propina de mesa {value.AccountId:D}"
            : $"Propina de mesa {value.AccountId:D}";
        var reversed = new List<ManualLineSpec>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken) ||
                reader.GetDecimal(0) != value.Payment.Amount ||
                reader.GetGuid(2) != value.WorkSessionId ||
                JsonSerializer.Deserialize<OnlineSalesPayment[]>(reader.GetString(1))
                    ?.SingleOrDefault() is not { } stored ||
                JsonSerializer.Serialize(stored) != JsonSerializer.Serialize(value.Payment))
                throw new InvalidOperationException("The restaurant-tip collection changed.");
            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                reversed.Add(new(reader.GetGuid(0), reader.GetDecimal(1), reader.GetDecimal(2),
                    reader.IsDBNull(3) ? null : reader.GetGuid(3), reader.IsDBNull(4) ? null : reader.GetGuid(4), description));
        }
        if (value.IsReversal)
            return reversed.Count > 0 && reversed.Sum(line => line.Debit) == value.Payment.Amount &&
                reversed.Sum(line => line.Credit) == value.Payment.Amount
                ? FinancialFactsResult.Ready(FinancialFacts.Manual(description, reversed))
                : FinancialFactsResult.Pending("OriginalTipJournalMissing",
                    "La propina no se anuló contablemente: falta el asiento original completo. Contabiliza o concilia el original y vuelve a procesar.");
        if (source.AppliedPaymentMethods is { Count: 1 } configuredTip)
            return FinancialFactsResult.Ready(FinancialFacts.RestaurantTip(description, null,
                value.Payment.Amount, false, configuredTip[0].AccountId));
        var settlement = (await ResolvePaymentSettlementsAsync(
            connection, transaction, source.TenantId, "PosPaymentMethod",
            [(value.Payment.MethodCode, value.Payment.Amount,
              value.Payment.BankAccountId)], cancellationToken)).Single();
        return FinancialFactsResult.Ready(FinancialFacts.RestaurantTip(description, settlement.Category,
            value.Payment.Amount, false));
    }

    private static async Task<FinancialFacts> LoadRestaurantTipSettlementFactsAsync(
        SqlConnection connection, SqlTransaction transaction,
        SourceEnvelope source, CancellationToken cancellationToken)
    {
        var value = JsonSerializer.Deserialize<RestaurantTipSettlementAccountingPayload>(
            source.PayloadJson) ?? throw new InvalidOperationException(
                "The restaurant-tip settlement payload is invalid.");
        if (value.SettlementId != source.DocumentId ||
            value.BusinessId != source.BusinessId ||
            value.TenantId != source.TenantId || value.Amount <= 0)
            throw new InvalidOperationException(
                "The restaurant-tip settlement source is inconsistent.");
        await using var command = new SqlCommand("""
            SELECT TotalAmount,PaymentMethodCode,BankAccountId,
              (SELECT COALESCE(SUM(recipient.Amount),0)
               FROM sales.RestaurantTipSettlementRecipients recipient
               WHERE recipient.SettlementId=settlement.SettlementId),
              (SELECT COALESCE(SUM(collection.TipAmount),0)
               FROM sales.RestaurantTipSettlementCollections collection
               WHERE collection.SettlementId=settlement.SettlementId)
            FROM sales.RestaurantTipSettlements settlement
            WHERE SettlementId=@SettlementId AND BusinessId=@BusinessId
              AND TenantId=@TenantId;
            """, connection, transaction);
        command.Parameters.AddWithValue("@SettlementId", value.SettlementId);
        command.Parameters.AddWithValue("@BusinessId", value.BusinessId);
        command.Parameters.AddWithValue("@TenantId", value.TenantId);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken) ||
                reader.GetDecimal(0) != value.Amount ||
                reader.GetString(1) != value.PaymentMethodCode ||
                (reader.IsDBNull(2) ? (Guid?)null : reader.GetGuid(2)) !=
                    value.BankAccountId ||
                reader.GetDecimal(3) != value.Amount ||
                reader.GetDecimal(4) != value.Amount)
                throw new InvalidOperationException(
                    "The restaurant-tip settlement changed.");
        }
        if (source.AppliedPaymentMethods is { Count: 1 } configuredPayment)
            return FinancialFacts.RestaurantTip($"Entrega de propinas {value.SettlementId:D}",
                null, value.Amount, true, configuredPayment[0].AccountId);
        var payment = (await ResolvePaymentSettlementsAsync(
            connection, transaction, source.TenantId, "PosPaymentMethod",
            [(value.PaymentMethodCode, value.Amount, value.BankAccountId)],
            cancellationToken)).Single();
        return FinancialFacts.RestaurantTip(
            $"Entrega de propinas {value.SettlementId:D}",
            payment.Category, value.Amount, reverse: true);
    }

    private static async Task<decimal> InventoryCostAsync(
        SqlConnection connection, SqlTransaction transaction, Guid documentId,
        string documentType, CancellationToken cancellationToken, string? movementType = null)
    {
        await using var command = new SqlCommand("""
            SELECT COALESCE(ABS(SUM(ValueChange)),0) FROM dbo.InventoryMovements
            WHERE DocumentId=@DocumentId AND DocumentType=@DocumentType
              AND (@MovementType IS NULL OR MovementType=@MovementType);
            """, connection, transaction);
        command.Parameters.AddWithValue("@DocumentId", documentId);
        command.Parameters.AddWithValue("@DocumentType", documentType);
        command.Parameters.Add("@MovementType", SqlDbType.NVarChar, 32).Value = (object?)movementType ?? DBNull.Value;
        return Convert.ToDecimal(await command.ExecuteScalarAsync(cancellationToken));
    }

    private static async Task<string> ResolveSourceCategoryAsync(
        SqlConnection connection, SqlTransaction transaction, string sourceType,
        string sourceCode, CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("""
            SELECT m.Category
            FROM dbo.AccountingConfigurationProfiles p
            INNER JOIN dbo.AccountingSourceCategoryMappings m ON m.ProfileCode=p.ProfileCode
            WHERE p.IsDefault=1 AND p.IsActive=1
              AND m.SourceType=@SourceType AND m.SourceCode=@SourceCode;
            """, connection, transaction);
        command.Parameters.AddWithValue("@SourceType", sourceType);
        command.Parameters.AddWithValue("@SourceCode", sourceCode);
        var category = await command.ExecuteScalarAsync(cancellationToken) as string;
        return category ?? throw new InvalidOperationException(
            $"Source '{sourceType}:{sourceCode}' has no accounting category mapping.");
    }

    private static async Task<FinancialFactsResult> LoadCashMovementFactsAsync(
        SqlConnection connection, SqlTransaction transaction, SourceEnvelope source,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("""
            SELECT d.DocumentNumber,d.Direction,d.Amount,account.AccountId
            FROM dbo.CashMovementDocuments d
            JOIN dbo.Businesses b ON b.BusinessId=d.BusinessId AND b.TenantId=@TenantId
            JOIN reference.Options side ON side.CatalogCode=N'accounting-balance-side'
              AND side.Code=CASE WHEN d.Direction=N'In' THEN N'Credit' ELSE N'Debit' END
            OUTER APPLY accounting.CashConceptAccount(@TenantId,d.CounterpartAccountId,side.OptionId) account
            WHERE d.DocumentId=@DocumentId AND d.BusinessId=@BusinessId
              AND d.DocumentType=@DocumentType;
            """, connection, transaction);
        command.Parameters.AddWithValue("@TenantId", source.TenantId);
        command.Parameters.AddWithValue("@DocumentId", source.DocumentId);
        command.Parameters.AddWithValue("@BusinessId", source.BusinessId);
        command.Parameters.AddWithValue("@DocumentType", source.DocumentType);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException(
                "The cash movement was not found for accounting.");
        if (reader.IsDBNull(3))
            return FinancialFactsResult.Pending(
                "CashConceptAccountUnavailable",
                "La contrapartida registrada para el concepto de caja ya no está disponible.");
        return FinancialFactsResult.Ready(FinancialFacts.CashMovement(
            reader.GetString(0), reader.GetString(1) == "In", reader.GetDecimal(2), reader.GetGuid(3)));
    }

    private static async Task<FinancialFactsResult> LoadAccountAdjustmentFactsAsync(
        SqlConnection connection, SqlTransaction transaction, SourceEnvelope source,
        CancellationToken cancellationToken)
    {
        var request = JsonSerializer.Deserialize<ConfirmAccountAdjustmentRequest>(source.PayloadJson)
            ?? throw new InvalidOperationException("The account adjustment payload is invalid.");
        var receivable = request.SubledgerKind == AccountingSubledgerKinds.Receivable;
        var table = receivable ? "Receivables" : "Payables";
        var key = receivable ? "ReceivableId" : "PayableId";
        var roleTable = receivable ? "Customers" : "Suppliers";
        var roleKey = receivable ? "CustomerId" : "SupplierId";
        var party = receivable ? "COALESCE(position.PartyId,role.PartyId)" : "role.PartyId";
        await using var command = new SqlCommand($"""
            SELECT {party},opening.AccountId,
              CASE WHEN position.CurrencyCode<>N'COP' THEN N'La obligación no está conciliada en COP.'
                ELSE opening.Issue END
            FROM dbo.{table} position
            JOIN dbo.Businesses business ON business.BusinessId=position.BusinessId AND business.TenantId=@TenantId
            LEFT JOIN dbo.{roleTable} role ON role.{roleKey}=position.{roleKey} AND role.TenantId=@TenantId
            CROSS APPLY accounting.ObligationOpeningAccount(@TenantId,@BusinessId,@Kind,
              position.OpeningEntryId,position.OpeningEntryLineNumber,{party}) opening
            WHERE position.{key}=@SubledgerId AND position.BusinessId=@BusinessId;
            """, connection, transaction);
        command.Parameters.AddWithValue("@TenantId", source.TenantId);
        command.Parameters.AddWithValue("@BusinessId", source.BusinessId);
        command.Parameters.AddWithValue("@SubledgerId", request.SubledgerId);
        command.Parameters.AddWithValue("@Kind", request.SubledgerKind);
        Guid partyId;
        Guid controlAccountId;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                throw new InvalidOperationException("The adjustment obligation was not found in its authenticated scope.");
            if (!reader.IsDBNull(2))
                return FinancialFactsResult.Pending("OriginalPositionAccountMissing",
                    "No se aplicó el ajuste. Revisa la conciliación de la cuenta de apertura: " + reader.GetString(2));
            partyId = reader.GetGuid(0);
            controlAccountId = reader.GetGuid(1);
        }
        var controlIsDebit = request.SubledgerKind == AccountingSubledgerKinds.Receivable
            ? request.Direction == AccountingAdjustmentDirections.Increase
            : request.Direction == AccountingAdjustmentDirections.Decrease;
        var lines = new[]
        {
            new ManualLineSpec(controlAccountId,
                controlIsDebit ? request.Amount : 0,
                controlIsDebit ? 0 : request.Amount,
                partyId, request.CostCenterId, request.Description),
            new ManualLineSpec(request.CounterpartAccountId,
                controlIsDebit ? 0 : request.Amount,
                controlIsDebit ? request.Amount : 0,
                partyId, request.CostCenterId, request.Description)
        };
        return FinancialFactsResult.Ready(FinancialFacts.Manual(request.Description, lines));
    }

    private static FinancialFacts LoadManualVoucherFacts(SourceEnvelope source)
    {
        var request = JsonSerializer.Deserialize<ConfirmManualAccountingVoucherRequest>(source.PayloadJson)
            ?? throw new InvalidOperationException("The manual voucher payload is invalid.");
        if (request.PayloadVersion == 4)
        {
            AccountingJournal.ValidateIdentifiedSourceLines(request.Lines.Select(line => line.LineId));
            if (request.FinancialEffects is null) throw new InvalidOperationException("The financial voucher has no accepted effects.");
        }
        else AccountingJournal.ValidateSourceLineIdentities(request.PayloadVersion, request.Lines.Select(line => line.LineId));
        var openingKinds = request.PayloadVersion == 4
            ? request.FinancialEffects!.Positions.Where(item => item.EffectKind == "Open")
                .ToDictionary(item => item.SourceLineId, item => item.SubledgerKind switch
                {
                    AccountingSubledgerKinds.Payable => JournalOpeningKind.Payable,
                    AccountingSubledgerKinds.Receivable => JournalOpeningKind.Receivable,
                    "SupplierCredit" => JournalOpeningKind.SupplierCredit,
                    "CustomerCredit" => JournalOpeningKind.CustomerCredit,
                    _ => throw new InvalidOperationException("The accepted opening kind is not supported.")
                })
            : [];
        var appliedPayments = source.AppliedPaymentMethods?.ToDictionary(item => item.SourceLineId);
        return FinancialFacts.Manual(request.Description, request.Lines.Select(line =>
            new ManualLineSpec(line.LineId is { } sourceLine && appliedPayments is not null && appliedPayments.TryGetValue(sourceLine, out var applied)
                    ? applied.AccountId : line.AccountId, line.Debit, line.Credit, line.PartyId,
                line.CostCenterId, line.Description, line.LineId,
                OpeningKind: line.LineId is { } id && openingKinds.TryGetValue(id, out var kind) ? kind : JournalOpeningKind.None,
                BaseAmount: line.BaseAmount)).ToArray());
    }

    private async Task<FinancialFactsResult> LoadOpeningBalanceFactsAsync(
        SqlConnection connection, SqlTransaction transaction, SourceEnvelope source, CancellationToken token)
    {
        using var document = JsonDocument.Parse(source.PayloadJson);
        if (!document.RootElement.TryGetProperty("PayloadVersion", out var version) || version.ValueKind == JsonValueKind.Null || version.GetInt32() is not (3 or 4 or 5))
            return FinancialFactsResult.Ready(LoadManualVoucherFacts(source));
        var opening = JsonSerializer.Deserialize<AccountingReconciledOpeningPayload>(source.PayloadJson)
            ?? throw new InvalidOperationException("The reconciled opening source is invalid.");
        if (opening.VoucherId != source.DocumentId || opening.BusinessId != source.BusinessId || opening.OccurredAt != source.OccurredAt)
            throw new InvalidOperationException("The reconciled opening identity does not match its accepted source.");
        AccountingJournal.ValidateIdentifiedSourceLines(opening.Lines.Select(line => line.LineId));
        var invoices = opening.Lines.Where(line=>line.NewInvoice is not null).ToArray();
        var advances = opening.Lines.Where(line => line.NewAdvance is not null).ToArray();
        var positionIds = invoices.Select(line=>line.NewInvoice!.PositionId).Concat(advances.Select(line=>line.NewAdvance!.PositionId)).ToArray();
        var transactionIds = invoices.Select(line=>line.NewInvoice!.TransactionId).Concat(advances.Select(line=>line.NewAdvance!.TransactionId)).ToArray();
        if (opening.PayloadVersion != 5 && (advances.Length != 0 || opening.Lines.Any(line=>line.ExistingPosition?.SubledgerKind is "SupplierCredit" or "CustomerCredit"))
            || advances.Any(line=>line.NewAdvance!.PositionId==Guid.Empty || line.NewAdvance.TransactionId==Guid.Empty ||
                line.NewAdvance.CounterpartyRoleId==Guid.Empty || line.NewAdvance.SubledgerKind is not ("SupplierCredit" or "CustomerCredit") ||
                line.NewInvoice is not null || line.ExistingPosition is not null)
            || positionIds.Distinct().Count()!=positionIds.Length || transactionIds.Distinct().Count()!=transactionIds.Length)
            throw new InvalidOperationException("La evidencia del anticipo inicial o sus identidades aceptadas no son válidas.");
        if (opening.PayloadVersion == 3 && invoices.Length != 0 || opening.PayloadVersion >= 4 &&
            (opening.PayloadVersion == 4 && invoices.Length == 0 || opening.HistoricalCatchup == true || invoices.Any(line=>line.NewInvoice!.PositionId==Guid.Empty ||
                line.NewInvoice.TransactionId==Guid.Empty || line.NewInvoice.CounterpartyRoleId==Guid.Empty ||
                line.NewInvoice.SubledgerKind is not ("Receivable" or "Payable")) ||
                invoices.Select(line=>line.NewInvoice!.PositionId).Distinct().Count()!=invoices.Length ||
                invoices.Select(line=>line.NewInvoice!.TransactionId).Distinct().Count()!=invoices.Length))
            throw new InvalidOperationException("La evidencia de la factura inicial o las identidades de sus efectos aceptados no son válidas.");
        await using var validate = new SqlCommand("accounting.OpeningPositionsValidate", connection, transaction)
            { CommandType = CommandType.StoredProcedure };
        validate.Parameters.AddWithValue("@TenantId", source.TenantId);
        validate.Parameters.AddWithValue("@BusinessId", source.BusinessId);
        validate.Parameters.AddWithValue("@EffectiveOn", source.OccurredAt.Date);
        validate.Parameters.AddWithValue("@EffectiveAt", source.OccurredAt);
        validate.Parameters.AddWithValue("@HistoricalCatchup", opening.HistoricalCatchup == true);
        validate.Parameters.Add("@LinesJson", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(opening.Lines.Select(line => new
        {
            line.LineNumber, line.AccountId, line.PartyId, line.Debit, line.Credit, line.LineId,
            ExistingPayableId = line.ExistingPosition?.SubledgerKind == "Payable" ? line.ExistingPosition.SubledgerId : (Guid?)null,
            ExistingReceivableId = line.ExistingPosition?.SubledgerKind == "Receivable" ? line.ExistingPosition.SubledgerId : (Guid?)null,
            OpeningDocumentNumber=line.NewInvoice?.DocumentNumber,
            OpeningIssuedOn=line.NewInvoice is {} issued ? DateOnly.FromDateTime(issued.IssuedAt.DateTime) : (DateOnly?)null,
            OpeningDueOn=line.NewInvoice is {} due ? DateOnly.FromDateTime(due.DueDate.DateTime) : (DateOnly?)null,
            OpeningPartySiteId=line.NewInvoice?.PartySiteId,OpeningRoleId=line.NewInvoice?.CounterpartyRoleId,
            OpeningKind=line.NewInvoice?.SubledgerKind,
            ExistingSupplierCreditId=line.ExistingPosition?.SubledgerKind=="SupplierCredit"?line.ExistingPosition.SubledgerId:(Guid?)null,
            ExistingCustomerCreditId=line.ExistingPosition?.SubledgerKind=="CustomerCredit"?line.ExistingPosition.SubledgerId:(Guid?)null,
            OpeningAdvanceReference=line.NewAdvance?.Reference,
            OpeningAdvanceOn=line.NewAdvance is {} advance?DateOnly.FromDateTime(advance.IssuedAt.DateTime):(DateOnly?)null,
            OpeningAdvancePartySiteId=line.NewAdvance?.PartySiteId,OpeningAdvanceRoleId=line.NewAdvance?.CounterpartyRoleId,
            OpeningAdvanceKind=line.NewAdvance?.SubledgerKind
        }));
        try { await validate.ExecuteNonQueryAsync(token); }
        catch (SqlException error) when (error.Number == 51408)
        { return FinancialFactsResult.Pending("OpeningReconciliationRequired", error.Message); }
        // These are the same batched opening writers as ordinary invoices and
        // manual vouchers. Both the new obligations and journal commit together.
        var payableInvoices=invoices.Where(line=>line.NewInvoice!.SubledgerKind=="Payable").ToArray();
        if(payableInvoices.Length>0)
            await OpenPayablesAsync(connection,transaction,source.BusinessId,payableInvoices.Select(line=>
                new PayableOpening(line.NewInvoice!.PositionId,line.NewInvoice.TransactionId,line.NewInvoice.CounterpartyRoleId,
                    line.NewInvoice.PartySiteId,source.DocumentId,source.DocumentType,line.LineId,line.NewInvoice.DocumentNumber,
                    "COP",line.Credit,line.Credit,1m,null,line.NewInvoice.DueDate,source.OccurredAt,line.NewInvoice.IssuedAt)).ToArray(),token);
        var receivableInvoices=invoices.Where(line=>line.NewInvoice!.SubledgerKind=="Receivable").ToArray();
        if(receivableInvoices.Length>0)
        {
            await OpenManualReceivablesAsync(connection,transaction,source,receivableInvoices.Select(line=>
                new VoucherFinancialPositionEffect(line.NewInvoice!.TransactionId,line.LineId!.Value,"Open","Receivable",line.LineId.Value,
                    line.NewInvoice.PositionId,line.AccountId,line.PartyId!.Value,line.NewInvoice.CounterpartyRoleId,
                    line.NewInvoice.PartySiteId,line.Debit,line.NewInvoice.DueDate,line.NewInvoice.DocumentNumber)).ToArray(),token,
                receivableInvoices.ToDictionary(line=>line.LineId!.Value,line=>line.NewInvoice!.IssuedAt));
        }
        if (advances.Length>0)
            await OpenCreditsAsync(connection,transaction,source,advances.Select(line=>
                new VoucherFinancialPositionEffect(line.NewAdvance!.TransactionId,line.LineId!.Value,"Open",line.NewAdvance.SubledgerKind,
                    line.LineId.Value,line.NewAdvance.PositionId,line.AccountId,line.PartyId!.Value,line.NewAdvance.CounterpartyRoleId,
                    line.NewAdvance.PartySiteId,line.NewAdvance.SubledgerKind=="SupplierCredit"?line.Debit:line.Credit,null,line.NewAdvance.Reference)).ToArray(),token);
        var customers=receivableInvoices.Select(line=>line.NewInvoice!.CounterpartyRoleId)
            .Concat(advances.Where(line=>line.NewAdvance!.SubledgerKind=="CustomerCredit").Select(line=>line.NewAdvance!.CounterpartyRoleId)).Distinct().ToArray();
        if(customers.Length>0)
            await SqlAccountingPosSynchronizationOutbox.InsertPortfolioNoticesAsync(connection,transaction,source.BusinessId,
                customers,ids,timeProvider.GetUtcNow(),token);
        return FinancialFactsResult.Ready(FinancialFacts.Manual(opening.Description, opening.Lines.Select(line =>
            new ManualLineSpec(line.AccountId, line.Debit, line.Credit, line.PartyId, line.CostCenterId,
                line.Description, line.LineId, OpeningKind: (line.ExistingPosition?.SubledgerKind ?? line.NewInvoice?.SubledgerKind ?? line.NewAdvance?.SubledgerKind) switch
                {
                    null => JournalOpeningKind.None,
                    "Payable" => JournalOpeningKind.Payable,
                    "Receivable" => JournalOpeningKind.Receivable,
                    "SupplierCredit" => JournalOpeningKind.SupplierCredit,
                    "CustomerCredit" => JournalOpeningKind.CustomerCredit,
                    _ => throw new InvalidOperationException("The reconciled opening position kind is invalid.")
                }, ExistingPositionId: line.ExistingPosition?.SubledgerId)).ToArray()));
    }

    private static async Task<FinancialFactsResult> LoadPreexistingReceivableFactsAsync(
        SqlConnection connection,SqlTransaction transaction,SourceEnvelope source,CancellationToken token)
    {
        var payload=PreexistingReceivableContractSerializer.Deserialize(source.PayloadJson);
        await using var command=new SqlCommand("""
            SELECT mapping.AccountId,customer.PartyId
            FROM dbo.Customers customer
            OUTER APPLY accounting.ConfiguredPostingAccount(@TenantId,@BusinessId,
              N'AccountsReceivable',CONVERT(date,@OccurredAt)) mapping
            WHERE customer.CustomerId=@CustomerId AND customer.TenantId=@TenantId;
            """,connection,transaction);
        command.Parameters.AddWithValue("@TenantId",source.TenantId);command.Parameters.AddWithValue("@BusinessId",source.BusinessId);
        command.Parameters.AddWithValue("@OccurredAt",source.OccurredAt);command.Parameters.AddWithValue("@CustomerId",payload.CustomerId);
        await using var reader=await command.ExecuteReaderAsync(token);
        if(!await reader.ReadAsync(token))throw new InvalidOperationException("The imported portfolio customer was not found in its tenant.");
        if(reader.IsDBNull(0))
            return FinancialFactsResult.Pending("AccountMappingMissing",
                "No se registró la cartera importada ni su asiento. Falta un auxiliar válido para AccountsReceivable; revisa la configuración y vuelve a procesar.");
        var control=reader.GetGuid(0);var party=reader.GetGuid(1);var description=$"Cartera preexistente {payload.DocumentNumber}";
        source.AppliedAccountMappings[AccountingCategories.AccountsReceivable] = control;
        return FinancialFactsResult.Ready(FinancialFacts.Manual(description,[
            new ManualLineSpec(control,payload.Amount,0,party,null,description,
                OpeningKind: JournalOpeningKind.Receivable),
            new ManualLineSpec(payload.CounterpartAccountId,0,payload.Amount,party,null,description)]));
    }

    private static async Task<Dictionary<string, Guid>> ResolveAccountsAsync(
        SqlConnection connection, SqlTransaction transaction, SourceEnvelope source,
        IReadOnlySet<string> categories, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var occurredOn = DateOnly.FromDateTime(source.OccurredAt.Date).ToDateTime(TimeOnly.MinValue);
        if (categories.Count == 0) return result;
        await using var command = new SqlCommand("""
            SELECT input.Category,CASE WHEN input.PostedAccountId IS NOT NULL THEN posted.AccountId
              WHEN input.BankAccountId IS NOT NULL THEN bank.AccountId
              ELSE resolved.AccountId END
            FROM OPENJSON(@Categories) WITH(Category nvarchar(128),BankAccountId uniqueidentifier,PostedAccountId uniqueidentifier) input
            LEFT JOIN dbo.AccountingAccounts posted ON posted.AccountId=input.PostedAccountId
              AND posted.TenantId=@TenantId
            OUTER APPLY (
              SELECT applied.AccountId FROM OPENJSON(@BankAccounts)
                WITH(BankAccountId uniqueidentifier,AccountId uniqueidentifier) applied
              WHERE applied.BankAccountId=input.BankAccountId
            ) bank
            OUTER APPLY accounting.ConfiguredPostingAccount(@TenantId,@BusinessId,
              CASE WHEN input.BankAccountId IS NULL AND input.PostedAccountId IS NULL THEN input.Category END,@OccurredOn) resolved;
            """, connection, transaction);
        command.Parameters.AddWithValue("@TenantId", source.TenantId);
        command.Parameters.AddWithValue("@BusinessId", source.BusinessId);
        command.Parameters.AddWithValue("@OccurredOn", occurredOn);
        command.Parameters.Add("@BankAccounts", SqlDbType.NVarChar, -1).Value = source.ResolvedBankAccountsJson
            ?? throw new InvalidOperationException("Treasury accounts must be resolved before posting.");
        command.Parameters.Add("@Categories", SqlDbType.NVarChar, -1).Value = System.Text.Json.JsonSerializer.Serialize(
            categories.Select(category => new { Category = category,
                BankAccountId = TryParseBankAccountCategory(category, out var id) ? (Guid?)id : null,
                PostedAccountId = TryParsePostedAccountCategory(category, out var posted) ? (Guid?)posted : null }));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (reader.IsDBNull(1)) continue;
            var category = reader.GetString(0);
            var accountId = reader.GetGuid(1);
            result.Add(category, accountId);
            if (!TryParseBankAccountCategory(category, out _) && !TryParsePostedAccountCategory(category, out _))
                source.AppliedAccountMappings[category] = accountId;
        }
        return result;
    }

    private static string BankAccountCategory(Guid bankAccountId) =>
        $"BankAccount:{bankAccountId:D}";

    private static bool TryParseBankAccountCategory(string category, out Guid bankAccountId)
    {
        bankAccountId = Guid.Empty;
        return category.StartsWith("BankAccount:", StringComparison.Ordinal) &&
            Guid.TryParse(category.AsSpan("BankAccount:".Length), out bankAccountId);
    }

    // An internal correction reference to an accepted/posted tender, not a new
    // configurable mapping. Scope is checked in the same set-based resolver.
    private static bool TryParsePostedAccountCategory(string category, out Guid accountId)
    {
        accountId = Guid.Empty;
        return category.StartsWith("PostedAccount:", StringComparison.Ordinal) &&
            Guid.TryParse(category.AsSpan("PostedAccount:".Length), out accountId);
    }

    // This is only the transient SQL transport for the journal. Missing nullable
    // properties project to SQL NULL, without changing immutable source hashes.
    private static readonly JsonSerializerOptions JournalTransportJson = new()
    {
        DefaultIgnoreCondition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private async Task<Guid?> InsertEntryAsync(
        SqlConnection connection, SqlTransaction transaction, SourceEnvelope source,
        Guid periodId, string description, IReadOnlyList<JournalLine> lines,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var number = source.ManualEntryNumber ?? await NextVoucherNumberAsync(connection, transaction, source.TenantId, now, cancellationToken);
        var entryId = ids.NewId();
        var debit = decimal.Round(lines.Sum(line => line.Debit), 4);
        await using (var command = new SqlCommand("""
            INSERT dbo.AccountingEntries
            (EntryId,TenantId,BusinessId,PeriodId,SourceDocumentId,SourceDocumentType,
             EntryNumber,OccurredAt,PostedAt,Description,DebitTotal,CreditTotal,
             SourcePayloadHash,RuleVersion)
            VALUES(@EntryId,@TenantId,@BusinessId,@PeriodId,@DocumentId,@DocumentType,
                   @Number,@OccurredAt,@PostedAt,@Description,@Total,@Total,@PayloadHash,1);
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("@EntryId", entryId); command.Parameters.AddWithValue("@PeriodId", periodId);
            AddSource(command, source); command.Parameters.AddWithValue("@Number", number); command.Parameters.AddWithValue("@PostedAt", now);
            command.Parameters.AddWithValue("@Description", description); AddMoney(command, "@Total", debit);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var command = new SqlCommand("""
            DECLARE @BankBindings TABLE(AccountId uniqueidentifier PRIMARY KEY,BankAccountId uniqueidentifier);
            IF EXISTS(SELECT AccountId FROM OPENJSON(@Banks) WITH(AccountId uniqueidentifier,BankAccountId uniqueidentifier)
                WHERE AccountId IS NOT NULL AND BankAccountId IS NOT NULL GROUP BY AccountId HAVING COUNT(DISTINCT BankAccountId)>1)
              THROW 51607,N'Un auxiliar bancario no puede representar dos cuentas bancarias en el mismo comprobante.',1;
            INSERT @BankBindings SELECT AccountId,CONVERT(uniqueidentifier,MAX(CONVERT(nvarchar(36),BankAccountId)))
            FROM OPENJSON(@Banks) WITH(AccountId uniqueidentifier,BankAccountId uniqueidentifier)
            WHERE AccountId IS NOT NULL AND BankAccountId IS NOT NULL GROUP BY AccountId;
            DECLARE @JournalLines TABLE(LineNumber int PRIMARY KEY,
              AccountId uniqueidentifier,PartyId uniqueidentifier,CostCenterId uniqueidentifier,
              Description nvarchar(max),Debit decimal(19,4),Credit decimal(19,4),
              SourceLineId uniqueidentifier,OpeningKind int,BaseAmount decimal(19,4),OpeningDocumentId uniqueidentifier,ExistingPositionId uniqueidentifier);
            INSERT @JournalLines
            SELECT LineNumber,AccountId,PartyId,CostCenterId,Description,Debit,Credit,SourceLineId,OpeningKind,BaseAmount,OpeningDocumentId,ExistingPositionId
            FROM OPENJSON(@Lines) WITH(LineNumber int,
              AccountId uniqueidentifier,PartyId uniqueidentifier,CostCenterId uniqueidentifier,
              Description nvarchar(max),Debit decimal(19,4),Credit decimal(19,4),
              SourceLineId uniqueidentifier,OpeningKind int,BaseAmount decimal(19,4),OpeningDocumentId uniqueidentifier,ExistingPositionId uniqueidentifier);

            -- A correction can cancel the original bank auxiliary after its form
            -- was remapped. Its bank is evidence of the existing journal, never
            -- a new selection from the current form or an arbitrary bank.
            DECLARE @OriginalBankAccounts TABLE(AccountId uniqueidentifier PRIMARY KEY,LegacyBankAccountId uniqueidentifier);
            INSERT @OriginalBankAccounts SELECT DISTINCT line.AccountId,account.BankAccountId FROM @JournalLines line
              JOIN dbo.AccountingAccounts account ON account.AccountId=line.AccountId AND account.TenantId=@TenantId AND account.FinancialFunction=N'Bank'
              WHERE NOT EXISTS(SELECT 1 FROM @BankBindings binding WHERE binding.AccountId=line.AccountId);
            INSERT @BankBindings SELECT AccountId,LegacyBankAccountId FROM @OriginalBankAccounts WHERE LegacyBankAccountId IS NOT NULL;
            DECLARE @HistoricalBanks TABLE(AccountId uniqueidentifier PRIMARY KEY,BankAccountId uniqueidentifier,BankCount int);
            IF EXISTS(SELECT 1 FROM @OriginalBankAccounts WHERE LegacyBankAccountId IS NULL)
            INSERT @HistoricalBanks
            SELECT requested.AccountId,CONVERT(uniqueidentifier,MAX(CONVERT(nvarchar(36),history.BankAccountId))),COUNT(DISTINCT history.BankAccountId)
            FROM @OriginalBankAccounts requested
            JOIN dbo.AccountingEntryLines history WITH(INDEX(IX_AccountingEntryLines_Account_Bank)) ON history.AccountId=requested.AccountId AND history.BankAccountId IS NOT NULL
            WHERE requested.LegacyBankAccountId IS NULL
            GROUP BY requested.AccountId OPTION(LOOP JOIN,FORCE ORDER,MAXDOP 1,RECOMPILE);
            IF EXISTS(SELECT 1 FROM @HistoricalBanks WHERE BankCount<>1)
              THROW 51607,N'El auxiliar original tiene una atribución bancaria ambigua. Revisa el comprobante original.',1;
            INSERT @BankBindings SELECT AccountId,BankAccountId FROM @HistoricalBanks;
            IF EXISTS(SELECT 1 FROM @BankBindings binding LEFT JOIN accounting.BankAccounts bank
                ON bank.BankAccountId=binding.BankAccountId AND bank.TenantId=@TenantId WHERE bank.BankAccountId IS NULL)
              THROW 51607,N'La cuenta bancaria del comprobante no pertenece a esta empresa.',1;

            -- Choose joins and index maintenance for this batch's real line
            -- count, rather than reuse the plan of a small earlier document.
            INSERT dbo.AccountingEntryLines
            (EntryId,LineNumber,AccountId,PartyId,PartyIdentificationSnapshot,
             PartyNameSnapshot,CostCenterId,CostCenterCodeSnapshot,
             CostCenterNameSnapshot,Description,Debit,Credit,SourceLineId,BaseAmount,BankAccountId)
            SELECT @EntryId,line.LineNumber,line.AccountId,line.PartyId,
                   party.Identification,party.DisplayName,line.CostCenterId,
                   center.Code,center.Name,line.Description,line.Debit,line.Credit,line.SourceLineId,line.BaseAmount,
                   CASE WHEN account.FinancialFunction=N'Bank' THEN binding.BankAccountId END
            FROM @JournalLines line
            JOIN dbo.AccountingAccounts account ON account.AccountId=line.AccountId AND account.TenantId=@TenantId
            LEFT JOIN @BankBindings binding ON binding.AccountId=line.AccountId
            LEFT JOIN dbo.Parties party ON party.PartyId=line.PartyId AND party.TenantId=@TenantId
            LEFT JOIN dbo.AccountingCostCenters center ON center.CostCenterId=line.CostCenterId AND center.TenantId=@TenantId
            OPTION(RECOMPILE);
            DECLARE @PersistedLineCount int=@@ROWCOUNT;
            -- Native tender accounts are derived from this journal. Manual groups
            -- and configured forms retain their existing financial participant.
            IF @DocumentType=N'PayablePayment'
            BEGIN
            UPDATE tender SET AccountId=line.AccountId
            FROM dbo.SupplierPaymentTenders tender
            JOIN dbo.SupplierPayments payment ON payment.PaymentId=tender.PaymentId
              AND payment.PaymentId=@DocumentId AND payment.BusinessId=@BusinessId
              AND payment.ParentSourceDocumentId IS NULL
            JOIN @JournalLines line ON line.SourceLineId=tender.SourceLineId
            WHERE tender.PaymentMethodId IS NULL;
            END;
            IF @DocumentType=N'ReceivablePayment'
            BEGIN
            UPDATE tender SET AccountId=line.AccountId
            FROM dbo.CustomerPaymentTenders tender
            JOIN dbo.CustomerPayments payment ON payment.PaymentId=tender.PaymentId
              AND payment.PaymentId=@DocumentId AND payment.BusinessId=@BusinessId
              AND payment.ParentSourceDocumentId IS NULL
            JOIN @JournalLines line ON line.SourceLineId=tender.SourceLineId
            WHERE tender.PaymentMethodId IS NULL;
            END;
            UPDATE account SET ConfigurationLockedAt=@ConfigurationLockedAt
            FROM dbo.AccountingAccounts account JOIN (SELECT DISTINCT AccountId FROM @JournalLines) line
              ON line.AccountId=account.AccountId
            WHERE account.TenantId=@TenantId AND account.ConfigurationLockedAt IS NULL;
            """ + BindSourceOpeningLinesSql + " SELECT @PersistedLineCount,COALESCE((SELECT binding.BankAccountId,binding.AccountId FROM @BankBindings binding WHERE EXISTS(SELECT 1 FROM @JournalLines line WHERE line.AccountId=binding.AccountId) FOR JSON PATH),N'[]');", connection, transaction))
        {
            command.Parameters.AddWithValue("@EntryId", entryId);
            command.Parameters.AddWithValue("@ConfigurationLockedAt", now);
            var banks=JsonSerializer.Deserialize<BankAccountResolution[]>(source.ResolvedBankAccountsJson??"[]")!
                .Concat((source.AppliedPaymentMethods??[]).Where(method=>method.BankAccountId.HasValue)
                    .Select(method=>new BankAccountResolution(method.BankAccountId!.Value,method.AccountId)));
            command.Parameters.Add("@Banks",SqlDbType.NVarChar,-1).Value=JsonSerializer.Serialize(banks);
            AddSource(command, source);
            command.Parameters.AddWithValue("@PayableOpening", (int)JournalOpeningKind.Payable);
            command.Parameters.AddWithValue("@ReceivableOpening", (int)JournalOpeningKind.Receivable);
            command.Parameters.AddWithValue("@SupplierCreditOpening", (int)JournalOpeningKind.SupplierCredit);
            command.Parameters.AddWithValue("@CustomerCreditOpening", (int)JournalOpeningKind.CustomerCredit);
            command.Parameters.Add("@Lines", SqlDbType.NVarChar, -1).Value = System.Text.Json.JsonSerializer.Serialize(
                lines.Select((line, index) => new { LineNumber = index + 1, line.AccountId, line.PartyId,
                    line.CostCenterId, line.Description, line.Debit, line.Credit, line.SourceLineId, line.OpeningKind, line.BaseAmount,
                    line.OpeningDocumentId, line.ExistingPositionId }),JournalTransportJson);
            await using var persisted=await command.ExecuteReaderAsync(cancellationToken);
            if(!await persisted.ReadAsync(cancellationToken) || persisted.GetInt32(0)!=lines.Count)
                throw new DBConcurrencyException("No se guardaron todas las partidas del asiento contable.");
            source=source with{ResolvedBankAccountsJson=persisted.GetString(1)};
        }
        return await CompletePostingAsync(connection, transaction, source, AccountingPostingStatuses.Posted, now, cancellationToken, lines);
    }

    private async Task<Guid?> CompletePostingAsync(SqlConnection connection,
        SqlTransaction transaction, SourceEnvelope source, string status, DateTimeOffset now,
        CancellationToken cancellationToken, IReadOnlyList<JournalLine>? lines = null)
    {
        if (status is not (AccountingPostingStatuses.Posted or AccountingPostingStatuses.CommercialEffectsApplied))
            throw new InvalidOperationException("The accounting completion status is invalid.");
        await using var complete = new SqlCommand("""
            UPDATE dbo.AccountingPostingJobs SET Status=@Status,AttemptCount=AttemptCount+1,
                LastAttemptAt=@Now,CompletedAt=@Now,LastErrorCode=NULL,LastErrorMessage=NULL,AppliedPaymentMethodsJson=@AppliedPayments,
                ResolvedAccountMappingsJson=@AppliedMappings,ResolvedBankAccountsJson=@AppliedBanks
            WHERE SourceDocumentId=@DocumentId AND SourceDocumentType=@DocumentType
              AND TenantId=@TenantId AND BusinessId=@BusinessId
              AND Status IN(N'Pending',N'AccountingPendingConfiguration');
            DECLARE @Completed int=@@ROWCOUNT;
            IF @Completed=1 AND @DocumentType=N'DispatchCashDifference'
            BEGIN
              DECLARE @Operation uniqueidentifier,@Dispatch uniqueidentifier,@Actor uniqueidentifier;
              SELECT @Operation=operation.DispatchSettlementOperationId,@Dispatch=operation.DispatchId,@Actor=operation.RequestedBy
              FROM dbo.DispatchSettlementOperations operation
              JOIN dispatch.Closures closure ON closure.DispatchId=operation.DispatchId AND closure.BusinessId=operation.BusinessId
              WHERE closure.DispatchSettlementId=@DocumentId AND operation.BusinessId=@BusinessId;
              IF @Operation IS NULL THROW 51607,N'La conciliación no tiene una operación de despacho válida.',1;
              EXEC dbo.DispatchSettlementOperationComplete @Operation,@Dispatch,@Actor;
            END;
            IF @Completed=1 AND @DocumentType IN(N'SalesReturn',N'ReceivablePayment')
              EXEC dbo.DispatchSettlementChildChanged @BusinessId,@DocumentId,@DocumentType,@ReadyDispatchOperationId OUTPUT;
            SELECT @Completed;
            """, connection, transaction);
        complete.Parameters.AddWithValue("@Now", now);
        complete.Parameters.AddWithValue("@Status", status);
        complete.Parameters.Add("@AppliedPayments", SqlDbType.NVarChar, -1).Value = source.AppliedPaymentMethods is null
            ? DBNull.Value : JsonSerializer.Serialize(source.AppliedPaymentMethods);
        // These are facts of the completed journal, never configuration for a future attempt.
        var usedAccounts = lines?.Select(line => line.AccountId).ToHashSet() ?? [];
        var appliedMappings = source.AppliedAccountMappings.Where(pair => usedAccounts.Contains(pair.Value))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new { Category = pair.Key, AccountId = pair.Value }).ToArray();
        complete.Parameters.Add("@AppliedMappings", SqlDbType.NVarChar, -1).Value = appliedMappings.Length == 0
            ? DBNull.Value : JsonSerializer.Serialize(appliedMappings);
        var appliedBanks = JsonSerializer.Deserialize<BankAccountResolution[]>(source.ResolvedBankAccountsJson ?? "[]")!
            .Where(bank => bank.AccountId.HasValue && usedAccounts.Contains(bank.AccountId.Value)).ToArray();
        complete.Parameters.Add("@AppliedBanks", SqlDbType.NVarChar, -1).Value = lines is null
            ? DBNull.Value : JsonSerializer.Serialize(appliedBanks);
        AddSource(complete, source);
        var readyDispatch = complete.Parameters.Add("@ReadyDispatchOperationId", SqlDbType.UniqueIdentifier);
        readyDispatch.Direction = ParameterDirection.Output;
        if (Convert.ToInt32(await complete.ExecuteScalarAsync(cancellationToken)) != 1)
            throw new DBConcurrencyException("The accounting posting could not be completed.");
        return readyDispatch.Value is Guid operationId ? operationId : null;
    }

    private static async Task<string> NextVoucherNumberAsync(SqlConnection connection, SqlTransaction transaction, Guid tenantId, DateTimeOffset now, CancellationToken token)
    {
        await using var command = new SqlCommand("""
            IF NOT EXISTS(SELECT 1 FROM dbo.AccountingVoucherCursors WITH(UPDLOCK,HOLDLOCK) WHERE TenantId=@TenantId)
              INSERT dbo.AccountingVoucherCursors(TenantId,LastAssignedNumber,UpdatedAt) VALUES(@TenantId,0,@Now);
            UPDATE dbo.AccountingVoucherCursors SET LastAssignedNumber=LastAssignedNumber+1,UpdatedAt=@Now
              OUTPUT inserted.LastAssignedNumber WHERE TenantId=@TenantId;
            """, connection, transaction);
        command.Parameters.AddWithValue("@TenantId", tenantId); command.Parameters.AddWithValue("@Now", now);
        var value = Convert.ToInt64(await command.ExecuteScalarAsync(token));
        return $"ASI-{value:D10}";
    }

    private static async Task MarkPendingConfigurationAsync(SqlConnection connection, SqlTransaction transaction, SourceEnvelope source, string code, string message, CancellationToken token)
    {
        await using var command = new SqlCommand("""
            UPDATE dbo.AccountingPostingJobs
            SET Status=N'AccountingPendingConfiguration',AttemptCount=AttemptCount+1,
                LastAttemptAt=SYSDATETIMEOFFSET(),LastErrorCode=@Code,LastErrorMessage=@Message
            WHERE SourceDocumentId=@DocumentId AND SourceDocumentType=@DocumentType
              AND TenantId=@TenantId AND BusinessId=@BusinessId;
            IF @DocumentType=N'DispatchCashDifference'
            BEGIN
              DECLARE @Operation uniqueidentifier,@Dispatch uniqueidentifier;
              SELECT @Operation=operation.DispatchSettlementOperationId,@Dispatch=operation.DispatchId
              FROM dbo.DispatchSettlementOperations operation
              JOIN dispatch.Closures closure ON closure.DispatchId=operation.DispatchId AND closure.BusinessId=operation.BusinessId
              WHERE closure.DispatchSettlementId=@DocumentId AND operation.BusinessId=@BusinessId;
              IF @Operation IS NOT NULL
                EXEC dbo.DispatchSettlementOperationReschedule @Operation,@Dispatch,N'NeedsAttention',N'SettlementAttention',N'Attention',@Message;
            END;
            IF @DocumentType IN(N'SalesReturn',N'ReceivablePayment')
              EXEC dbo.DispatchSettlementChildChanged @BusinessId,@DocumentId,@DocumentType;
            """, connection, transaction);
        command.Parameters.AddWithValue("@TenantId", source.TenantId);
        command.Parameters.AddWithValue("@BusinessId", source.BusinessId);
        command.Parameters.AddWithValue("@Code", code); command.Parameters.AddWithValue("@Message", message);
        command.Parameters.AddWithValue("@DocumentId", source.DocumentId); command.Parameters.AddWithValue("@DocumentType", source.DocumentType);
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task<FinancialFacts> LoadDebitNoteFactsAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        SourceEnvelope source,
        CancellationToken cancellationToken)
    {
        await using var command = new SqlCommand("""
            SELECT n.DocumentNumber,n.UntaxedAmount,n.TaxAmount,n.TotalAmount,c.PartyId
            FROM dbo.SalesDebitNotes n
            INNER JOIN dbo.Customers c ON c.CustomerId=n.CustomerId
            WHERE n.DebitNoteId=@DocumentId AND n.BusinessId=@BusinessId;
            """, connection, transaction);
        command.Parameters.AddWithValue("@DocumentId", source.DocumentId);
        command.Parameters.AddWithValue("@BusinessId", source.BusinessId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidOperationException("The sales debit note was not found for accounting.");
        return FinancialFacts.DebitNote(
            reader.GetString(0), reader.GetGuid(4), reader.GetDecimal(1),
            reader.GetDecimal(2), reader.GetDecimal(3));
    }

    private async Task CompleteOpeningActivationAsync(
        SqlConnection connection, SqlTransaction transaction, SourceEnvelope source,
        CancellationToken token)
    {
        await using (var command = new SqlCommand("""
            UPDATE dbo.AccountingOpeningBalanceBatches
            SET Status=N'Posted',PostedAt=SYSDATETIMEOFFSET(),UpdatedAt=SYSDATETIMEOFFSET()
            WHERE BatchId=@DocumentId AND TenantId=@TenantId AND BusinessId=@BusinessId
              AND Status=N'Approved';
            IF @@ROWCOUNT<>1 THROW 51407,N'The opening balance approval is no longer valid.',1;

            """, connection, transaction))
        {
            command.Parameters.AddWithValue("@DocumentId", source.DocumentId);
            command.Parameters.AddWithValue("@TenantId", source.TenantId);
            command.Parameters.AddWithValue("@BusinessId", source.BusinessId);
            await command.ExecuteNonQueryAsync(token);
        }
        await using var activation = new SqlCommand("""
            UPDATE settings
            SET Status=N'Ready',ActivatedAt=SYSDATETIMEOFFSET(),
                ActivatedByUserId=settings.ActivationRequestedByUserId,
                UpdatedAt=SYSDATETIMEOFFSET()
            FROM dbo.AccountingTenantSettings settings
            WHERE settings.TenantId=@TenantId AND settings.Status=N'Configuring'
              AND settings.OpeningBalanceMode=N'ImportedAndApproved'
              AND NOT EXISTS(
                SELECT 1 FROM dbo.Businesses b
                WHERE b.TenantId=@TenantId AND b.IsActive=1 AND NOT EXISTS(
                  SELECT 1 FROM dbo.AccountingOpeningBalanceBatches openingBatch
                  WHERE openingBatch.TenantId=@TenantId AND openingBatch.BusinessId=b.BusinessId
                    AND openingBatch.EffectiveOn=settings.EffectiveFrom
                    AND openingBatch.Status=N'Posted'));
            """, connection, transaction);
        activation.Parameters.AddWithValue("@TenantId", source.TenantId);
        if (await activation.ExecuteNonQueryAsync(token) != 1) return;

        await SqlAccountingPosSynchronizationOutbox.InsertTenantConfigurationAsync(
            connection, transaction, source.TenantId, ids, timeProvider.GetUtcNow(), token);
    }

    private static void AddSource(SqlCommand command, SourceEnvelope source)
    {
        command.Parameters.AddWithValue("@TenantId", source.TenantId); command.Parameters.AddWithValue("@BusinessId", source.BusinessId);
        command.Parameters.AddWithValue("@DocumentId", source.DocumentId); command.Parameters.AddWithValue("@DocumentType", source.DocumentType);
        command.Parameters.AddWithValue("@PayloadHash", source.PayloadHash); command.Parameters.AddWithValue("@OccurredAt", source.OccurredAt);
    }
    private static void AddMoney(SqlCommand command, string name, decimal value) { var parameter = command.Parameters.Add(name, SqlDbType.Decimal); parameter.Precision = 19; parameter.Scale = 4; parameter.Value = value; }
    private sealed record SourceEnvelope(
        Guid TenantId,
        Guid BusinessId,
        Guid DocumentId,
        string DocumentType,
        byte[] PayloadHash,
        DateTimeOffset OccurredAt,
        string PayloadJson,
        Guid? ResolvedCostCenterId,
        bool AccountingEntryRequired,
        bool HasBankReferences,
        string PostingStatus,
        string? ResolvedBankAccountsJson = null,
        IReadOnlyList<VoucherAppliedPaymentMethod>? AppliedPaymentMethods = null,
        IReadOnlyList<CategoryLineSpec>? DispatchCollectionLines = null, Guid? DispatchCashDifferenceAccountId = null)
    {
        public bool IsHeldForDispatch { get; init; }
        public string? ManualEntryNumber { get; set; }
        // Attempt-local evidence shared by record copies; persisted only with a successful journal.
        public Dictionary<string, Guid> AppliedAccountMappings { get; } = new(StringComparer.Ordinal);
    }

    private sealed record FinancialFactsResult(
        FinancialFacts? Facts,
        string? ErrorCode,
        string? ErrorMessage)
    {
        public static FinancialFactsResult Ready(FinancialFacts facts) =>
            new(facts, null, null);

        public static FinancialFactsResult Pending(string code, string message) =>
            new(null, code, message);
    }

    private sealed record FinancialFacts(string Description, Guid? PartyId,
        decimal Untaxed, decimal Tax, decimal Total, decimal Cost,
        IReadOnlyList<(string Category, decimal Amount)> Settlements,
        bool IsReturn, bool IsPurchase, bool IsPayablePayment, bool IsReceivablePayment,
        bool IsCashMovement = false, bool CashIsIn = false,
        Guid? DirectExpenseAccountId = null,
        IReadOnlyList<ManualLineSpec>? DirectLines = null,
        IReadOnlyList<CategoryLineSpec>? DirectCategoryLines = null,
        string RevenueCategory = AccountingCategories.SalesRevenue,
        decimal RoundingAdjustment = 0m,
        IReadOnlyList<ManualLineSpec>? AdditionalDirectLines = null,
        decimal PurchaseInventoryCostAdjustment = 0m,
        IReadOnlyList<Auraly.Contracts.Expenses.ExpenseLineSnapshot>? ExpenseLines = null,
        IReadOnlyList<(Guid AccountId, decimal Amount)>? ManualWithholdingCredits = null,
        decimal RestaurantLossCost = 0m, Guid? SupplierCreditOpeningDocumentId = null,
        Guid? CustomerCreditOpeningDocumentId = null, Guid? OriginalPositionAccountId = null,
        decimal SupplierDiscountAdjustment = 0m, Guid? OriginalInputVatAccountId = null, Guid? SupplierCreditAccountId = null,
        ManualLineSpec? ExpenseCashPayment = null, Guid? CashCounterpartAccountId = null,
        IReadOnlyList<ManualLineSpec>? ReturnWithholdingLines = null)
    {
        public IReadOnlySet<string> RequiredCategories
        {
            get
            {
                if (DirectLines is not null)
                    return new HashSet<string>(StringComparer.Ordinal);
                if (DirectCategoryLines is not null)
                    return DirectCategoryLines.Where(line=>line.AccountId is null).Select(line => line.Category).Where(RequiresConfiguredAccount)
                        .ToHashSet(StringComparer.Ordinal);
                var values = new HashSet<string>(Settlements.Select(item => item.Category).Where(RequiresConfiguredAccount), StringComparer.Ordinal);
                if (ExpenseLines is not null)
                {
                    if (ExpenseLines.Any(line => line.VatAmount > 0 && line.TaxTreatment == PurchasingTaxTreatments.DeductibleInputVat))
                        values.Add(AccountingCategories.InputVat);
                    return values;
                }
                if (IsCashMovement)
                {
                    values.Add(AccountingCategories.Cash);
                    return values;
                }
                if (IsPayablePayment && SupplierDiscountAdjustment != 0m)
                    values.Add(SupplierDiscountAdjustment > 0m
                        ? AccountingCategories.SupplierFinancialDiscountEarned
                        : AccountingCategories.SupplierFinancialDiscountLost);
                if (IsPayablePayment || IsReceivablePayment) return values;
                if (IsPurchase)
                {
                    if (IsReturn && SupplierDiscountAdjustment != 0m)
                        values.Add(SupplierDiscountAdjustment > 0m
                            ? AccountingCategories.SupplierFinancialDiscountEarned
                            : AccountingCategories.SupplierFinancialDiscountLost);
                    if (Cost > 0 || AdditionalDirectLines is { Count: > 0 }) values.Add(AccountingCategories.Inventory);
                    if (PurchaseInventoryCostAdjustment != 0m)
                    {
                        values.Add(AccountingCategories.Inventory);
                        values.Add(AccountingCategories.CostOfGoodsSold);
                    }
                    if (Untaxed > 0 && DirectExpenseAccountId is null) values.Add(AccountingCategories.PurchasesExpense);
                    if (Tax > 0 && RequiresConfiguredAccount(AccountingCategories.InputVat)) values.Add(AccountingCategories.InputVat);
                    foreach (var settlement in Settlements.Where(item => RequiresConfiguredAccount(item.Category))) values.Add(settlement.Category);
                    return values;
                }
                values.Add(IsReturn ? AccountingCategories.SalesReturns : RevenueCategory);
                if (Tax > 0) values.Add(AccountingCategories.OutputVat);
                if (RoundingAdjustment > 0) values.Add(AccountingCategories.RoundingGain);
                if (RoundingAdjustment < 0) values.Add(AccountingCategories.RoundingLoss);
                if (Cost > 0) { values.Add(AccountingCategories.Inventory); values.Add(AccountingCategories.CostOfGoodsSold); }
                if (RestaurantLossCost > 0)
                {
                    values.Add(AccountingCategories.DamagedInventoryExpense);
                    values.Add(AccountingCategories.CostOfGoodsSold);
                }
                return values;
            }
        }
        public IEnumerable<JournalLine> BuildLines(IReadOnlyDictionary<string, Guid> accounts, Guid? costCenter)
        {
            foreach(var line in BuildCoreLines(accounts,costCenter)) yield return line;
            foreach (var line in ReturnWithholdingLines ?? [])
                yield return new(line.AccountId,line.Debit,line.Credit,line.PartyId,line.CostCenterId ?? costCenter,
                    line.Description, BaseAmount: line.BaseAmount);
            if (ExpenseCashPayment is {} paid)
                yield return new(paid.AccountId,paid.Debit,paid.Credit,paid.PartyId,paid.CostCenterId??costCenter,paid.Description);
        }
        private IEnumerable<JournalLine> BuildCoreLines(IReadOnlyDictionary<string, Guid> accounts, Guid? costCenter)
        {
            if (ExpenseLines is not null)
            {
                foreach (var line in ExpenseLines)
                {
                    var deductible = line.TaxTreatment == PurchasingTaxTreatments.DeductibleInputVat;
                    yield return new(line.ExpenseAccountId, line.TaxExclusiveAmount + (deductible ? 0 : line.VatAmount),
                        0, PartyId, line.CostCenterId ?? costCenter, line.Description);
                    if (deductible && line.VatAmount > 0)
                        yield return new(accounts[AccountingCategories.InputVat], line.VatAmount, 0,
                            PartyId, line.CostCenterId ?? costCenter, line.Description);
                }
                foreach (var settlement in Settlements)
                    yield return new(accounts[settlement.Category], 0, settlement.Amount, PartyId, costCenter, Description,
                        OpeningKind: OpeningKind(settlement.Category, 0, settlement.Amount));
                foreach (var withholding in ManualWithholdingCredits ?? [])
                    yield return new(withholding.AccountId, 0, withholding.Amount, PartyId, costCenter, Description);
                yield break;
            }
            if (DirectLines is not null)
            {
                foreach (var line in DirectLines)
                    yield return new JournalLine(line.AccountId, line.Debit, line.Credit,
                        line.PartyId, line.CostCenterId ?? costCenter, line.Description, line.SourceLineId,
                        line.OpeningKind, line.BaseAmount, OpeningDocumentId: line.OpeningDocumentId, ExistingPositionId: line.ExistingPositionId);
                yield break;
            }
            if (DirectCategoryLines is not null)
            {
                foreach (var line in DirectCategoryLines)
                    yield return new JournalLine(line.AccountId??AccountForCategory(line.Category, accounts), line.Debit,
                        line.Credit, line.PartyId, line.CostCenterId??costCenter, line.Description,
                        OpeningKind: line.OpeningKind, OpeningDocumentId: line.OpeningDocumentId);
                foreach (var line in AdditionalDirectLines ?? [])
                    yield return new JournalLine(line.AccountId, line.Debit, line.Credit,
                        line.PartyId, line.CostCenterId ?? costCenter, line.Description);
                foreach (var withholding in ManualWithholdingCredits ?? [])
                    yield return new(withholding.AccountId, 0, withholding.Amount, PartyId, costCenter, Description);
                yield break;
            }
            if (IsCashMovement)
            {
                var counterpart = CashCounterpartAccountId ?? throw new InvalidOperationException("Falta la contrapartida de caja.");
                if (CashIsIn)
                {
                    yield return new(accounts[AccountingCategories.Cash], Total, 0,
                        PartyId, costCenter, Description);
                    yield return new(counterpart, 0, Total,
                        PartyId, costCenter, Description);
                }
                else
                {
                    yield return new(counterpart, Total, 0,
                        PartyId, costCenter, Description);
                    yield return new(accounts[AccountingCategories.Cash], 0, Total,
                        PartyId, costCenter, Description);
                }
                yield break;
            }
            if (IsPayablePayment)
            {
                foreach (var line in AdditionalDirectLines ?? throw new InvalidOperationException("The payment requires original position lines."))
                    yield return new(line.AccountId, line.Debit, line.Credit, line.PartyId,
                        line.CostCenterId ?? costCenter, line.Description);
                foreach (var settlement in Settlements)
                    yield return new(accounts[settlement.Category], 0, settlement.Amount, PartyId, costCenter, Description);
                if (SupplierDiscountAdjustment > 0m)
                    yield return new(accounts[AccountingCategories.SupplierFinancialDiscountEarned], 0,
                        SupplierDiscountAdjustment, PartyId, costCenter, "Descuento financiero obtenido: " + Description);
                else if (SupplierDiscountAdjustment < 0m)
                    yield return new(accounts[AccountingCategories.SupplierFinancialDiscountLost],
                        -SupplierDiscountAdjustment, 0, PartyId, costCenter,
                        "Descuento financiero anticipado no obtenido: " + Description);
                yield break;
            }
            if (IsReceivablePayment)
            {
                foreach (var settlement in Settlements)
                    yield return new(accounts[settlement.Category], settlement.Amount, 0, PartyId, costCenter, Description);
                foreach (var line in AdditionalDirectLines ?? throw new InvalidOperationException("The receipt requires original position lines."))
                    yield return new(line.AccountId, line.Debit, line.Credit, line.PartyId,
                        line.CostCenterId ?? costCenter, line.Description);
                yield break;
            }

            if (IsPurchase)
            {
                if (IsReturn)
                {
                    foreach (var settlement in Settlements)
                        yield return new(AccountForCategory(settlement.Category, accounts), settlement.Amount, 0, PartyId, costCenter, Description,
                            OpeningKind: settlement.Category == AccountingCategories.SupplierCreditsReceivable ? JournalOpeningKind.SupplierCredit : JournalOpeningKind.None,
                            OpeningDocumentId: settlement.Category == AccountingCategories.SupplierCreditsReceivable ? SupplierCreditOpeningDocumentId : null);
                    if (Cost > 0) yield return new(accounts[AccountingCategories.Inventory], 0, Cost, PartyId, costCenter, Description);
                    if (Untaxed > 0) yield return new(DirectExpenseAccountId ?? accounts[AccountingCategories.PurchasesExpense], 0, Untaxed, PartyId, costCenter, Description);
                    if (Tax > 0) yield return new(AccountForCategory(AccountingCategories.InputVat, accounts), 0, Tax, PartyId, costCenter, Description);
                    if (SupplierDiscountAdjustment > 0m)
                        yield return new(accounts[AccountingCategories.SupplierFinancialDiscountEarned],
                            SupplierDiscountAdjustment, 0, PartyId, costCenter,
                            "Reversión de descuento financiero obtenido: " + Description);
                    else if (SupplierDiscountAdjustment < 0m)
                        yield return new(accounts[AccountingCategories.SupplierFinancialDiscountLost],
                            0, -SupplierDiscountAdjustment, PartyId, costCenter,
                            "Reversión de descuento financiero no obtenido: " + Description);
                }
                else
                {
                    if (Cost > 0) yield return new(accounts[AccountingCategories.Inventory], Cost, 0, PartyId, costCenter, Description);
                    foreach (var cost in AdditionalDirectLines ?? [])
                    {
                        yield return new(accounts[AccountingCategories.Inventory], cost.Credit, 0,
                            cost.PartyId ?? PartyId, cost.CostCenterId ?? costCenter, cost.Description);
                        yield return new(cost.AccountId, 0, cost.Credit,
                            cost.PartyId, cost.CostCenterId ?? costCenter, cost.Description);
                    }
                    if (PurchaseInventoryCostAdjustment > 0m)
                    {
                        yield return new(accounts[AccountingCategories.CostOfGoodsSold], PurchaseInventoryCostAdjustment, 0, PartyId, costCenter, "Ajuste de costo por inventario negativo: " + Description);
                        yield return new(accounts[AccountingCategories.Inventory], 0, PurchaseInventoryCostAdjustment, PartyId, costCenter, "Ajuste de costo por inventario negativo: " + Description);
                    }
                    else if (PurchaseInventoryCostAdjustment < 0m)
                    {
                        yield return new(accounts[AccountingCategories.Inventory], -PurchaseInventoryCostAdjustment, 0, PartyId, costCenter, "Ajuste de costo por inventario negativo: " + Description);
                        yield return new(accounts[AccountingCategories.CostOfGoodsSold], 0, -PurchaseInventoryCostAdjustment, PartyId, costCenter, "Ajuste de costo por inventario negativo: " + Description);
                    }
                    if (Untaxed > 0) yield return new(DirectExpenseAccountId ?? accounts[AccountingCategories.PurchasesExpense], Untaxed, 0, PartyId, costCenter, Description);
                    if (Tax > 0) yield return new(accounts[AccountingCategories.InputVat], Tax, 0, PartyId, costCenter, Description);
                    foreach (var settlement in Settlements)
                        yield return new(accounts[settlement.Category], 0, settlement.Amount, PartyId, costCenter, Description,
                            OpeningKind: OpeningKind(settlement.Category, 0, settlement.Amount));
                    foreach (var withholding in ManualWithholdingCredits ?? [])
                        yield return new(withholding.AccountId, 0, withholding.Amount, PartyId, costCenter, Description);
                }
                yield break;
            }
            if (!IsReturn)
            {
                foreach (var settlement in Settlements)
                    yield return new(accounts[settlement.Category], settlement.Amount, 0, PartyId, costCenter, Description,
                        OpeningKind: OpeningKind(settlement.Category, settlement.Amount, 0));
                yield return new(accounts[RevenueCategory], 0, Untaxed, PartyId, costCenter, Description);
                if (Tax > 0) yield return new(accounts[AccountingCategories.OutputVat], 0, Tax, PartyId, costCenter, Description);
                if (RoundingAdjustment > 0)
                    yield return new(accounts[AccountingCategories.RoundingGain], 0,
                        RoundingAdjustment, PartyId, costCenter, Description);
                if (RoundingAdjustment < 0)
                    yield return new(accounts[AccountingCategories.RoundingLoss],
                        -RoundingAdjustment, 0, PartyId, costCenter, Description);
                if (Cost > 0) { yield return new(accounts[AccountingCategories.CostOfGoodsSold], Cost, 0, PartyId, costCenter, Description); yield return new(accounts[AccountingCategories.Inventory], 0, Cost, PartyId, costCenter, Description); }
            }
            else
            {
                yield return new(accounts[AccountingCategories.SalesReturns], Untaxed, 0, PartyId, costCenter, Description);
                if (Tax > 0) yield return new(accounts[AccountingCategories.OutputVat], Tax, 0, PartyId, costCenter, Description);
                if (RoundingAdjustment > 0)
                    yield return new(accounts[AccountingCategories.RoundingGain], RoundingAdjustment,
                        0, PartyId, costCenter, Description);
                if (RoundingAdjustment < 0)
                    yield return new(accounts[AccountingCategories.RoundingLoss], 0,
                        -RoundingAdjustment, PartyId, costCenter, Description);
                foreach (var settlement in Settlements) yield return new(AccountForCategory(settlement.Category, accounts), 0, settlement.Amount, PartyId, costCenter, Description,
                    OpeningKind: settlement.Category == AccountingCategories.CustomerCreditsPayable ? JournalOpeningKind.CustomerCredit : JournalOpeningKind.None,
                    OpeningDocumentId: settlement.Category == AccountingCategories.CustomerCreditsPayable ? CustomerCreditOpeningDocumentId : null);
                if (Cost > 0) { yield return new(accounts[AccountingCategories.Inventory], Cost, 0, PartyId, costCenter, Description); yield return new(accounts[AccountingCategories.CostOfGoodsSold], 0, Cost, PartyId, costCenter, Description); }
            }
            if (AdditionalDirectLines is not null)
                foreach (var line in AdditionalDirectLines)
                    yield return new(line.AccountId, line.Debit, line.Credit, line.PartyId,
                        line.CostCenterId ?? costCenter, line.Description, line.SourceLineId,
                        line.OpeningKind, line.BaseAmount, line.OpeningDocumentId, line.ExistingPositionId);
            if (RestaurantLossCost > 0)
            {
                yield return new(accounts[AccountingCategories.DamagedInventoryExpense],
                    RestaurantLossCost, 0, PartyId, costCenter,
                    "Pérdida por plato preparado cancelado");
                yield return new(accounts[AccountingCategories.CostOfGoodsSold],
                    0, RestaurantLossCost, PartyId, costCenter,
                    "Reclasificación del costo del plato cancelado");
            }
        }
        private static JournalOpeningKind OpeningKind(string category, decimal debit, decimal credit) =>
            category switch
            {
                AccountingCategories.AccountsPayable when credit > 0 => JournalOpeningKind.Payable,
                AccountingCategories.AccountsReceivable or AccountingCategories.EmployeeShortagesReceivable
                    when debit > 0 => JournalOpeningKind.Receivable,
                _ => JournalOpeningKind.None
            };

        private Guid? OriginalAccount(string category) => category switch
        {
            AccountingCategories.AccountsPayable or AccountingCategories.AccountsReceivable => OriginalPositionAccountId,
            AccountingCategories.InputVat => OriginalInputVatAccountId,
            AccountingCategories.SupplierCreditsReceivable => SupplierCreditAccountId,
            _ => null
        };

        private bool RequiresConfiguredAccount(string category) => OriginalAccount(category) is null;

        private Guid AccountForCategory(string category, IReadOnlyDictionary<string, Guid> accounts) =>
            OriginalAccount(category) ?? accounts[category];

        public static FinancialFacts Invoice(string number, Guid? party, decimal untaxed,
            decimal tax, decimal total, decimal cost,
            IReadOnlyList<(string Category, decimal Amount)> settlements,
            string revenueCategory = AccountingCategories.SalesRevenue,
            decimal roundingAdjustment = 0m,IReadOnlyList<ManualLineSpec>? directPaymentLines=null) => new($"Factura de venta {number}", party,
                untaxed, tax, total, cost, settlements, false, false, false, false,
                RevenueCategory: revenueCategory, RoundingAdjustment: roundingAdjustment,AdditionalDirectLines:directPaymentLines);
        public static FinancialFacts Return(string number, Guid? party, decimal untaxed, decimal tax, decimal total, decimal cost, IReadOnlyList<(string Category, decimal Amount)> settlements, IReadOnlyList<ManualLineSpec>? chargeReversals = null, decimal roundingAdjustment = 0m, decimal restaurantLossCost = 0m, Guid? customerCreditOpeningDocumentId = null, Guid? originalPositionAccountId = null) => new($"Devolucion de venta {number}", party, untaxed, tax, total, cost, settlements, true, false, false, false, RoundingAdjustment: roundingAdjustment, AdditionalDirectLines: chargeReversals, RestaurantLossCost: restaurantLossCost, CustomerCreditOpeningDocumentId: customerCreditOpeningDocumentId, OriginalPositionAccountId: originalPositionAccountId);
        public static FinancialFacts DebitNote(string number, Guid party, decimal untaxed, decimal tax, decimal total) =>
            new($"Nota débito de venta {number}", party, untaxed, tax, total, 0,
                [(AccountingCategories.AccountsReceivable, total)], false, false, false, false);
        public static FinancialFacts Purchase(string number, Guid party, decimal inventory, decimal expense, decimal deductibleVat, decimal total, IReadOnlyList<(string Category, decimal Amount)> settlements, decimal inventoryCostAdjustment,
            IReadOnlyList<(Guid AccountId, decimal Amount)>? manualWithholdingCredits = null,
            IReadOnlyList<ManualLineSpec>? referencedCostCredits = null) =>
            new($"Entrada de mercancia {number}", party, expense, deductibleVat, total, inventory, settlements, false, true, false, false,
                PurchaseInventoryCostAdjustment: inventoryCostAdjustment,
                ManualWithholdingCredits: manualWithholdingCredits, AdditionalDirectLines: referencedCostCredits);
        public static FinancialFacts PurchaseCostDocument(
            string number, IReadOnlyList<CategoryLineSpec> lines,
            IReadOnlyList<(Guid AccountId, decimal Amount)>? manualWithholdingCredits = null,
            Guid? partyId = null) =>
            new($"Costo asociado a compra {number}", partyId, 0, 0, 0, 0, [],
                false, false, false, false, DirectCategoryLines: lines.Select(line => line with
                {
                    OpeningKind = OpeningKind(line.Category, line.Debit, line.Credit)
                }).ToArray(),
                ManualWithholdingCredits: manualWithholdingCredits);
        public static FinancialFacts PurchaseCostRevision(string receiptNumber,
            Guid partyId, IReadOnlyList<CategoryLineSpec> revaluation,
            IReadOnlyList<ManualLineSpec> sourceCredits) =>
            new($"Ajuste de costo de compra {receiptNumber}", partyId, 0, 0, 0, 0, [],
                false, false, false, false,
                DirectCategoryLines: revaluation,
                AdditionalDirectLines: sourceCredits);
        public static FinancialFacts Expense(string number, Guid? party, decimal untaxed, decimal vat,
            decimal total, IReadOnlyList<(string Category, decimal Amount)> settlements,
            Guid accountId, IReadOnlyList<Auraly.Contracts.Expenses.ExpenseLineSnapshot>? lines = null,
            IReadOnlyList<(Guid AccountId, decimal Amount)>? manualWithholdingCredits = null,ManualLineSpec? cashPayment = null) =>
                new($"Gasto {number}", party, untaxed, vat,
                    total, 0, settlements, false, true, false, false, DirectExpenseAccountId: accountId,
                    ExpenseLines: lines, ManualWithholdingCredits: manualWithholdingCredits,ExpenseCashPayment:cashPayment);
        public static FinancialFacts ExpenseCancellation(string number, Guid party,
            IReadOnlyList<ManualLineSpec> lines) =>
            new($"Anulación gasto {number}", party, 0, 0, 0, 0,
                [], false, false, false, false, DirectLines: lines);
        public static FinancialFacts PurchaseReturn(string number, Guid party, decimal inventory, decimal expense, decimal deductibleVat, decimal total, IReadOnlyList<(string Category, decimal Amount)> settlements, Guid? supplierCreditOpeningDocumentId = null, Guid? originalPositionAccountId = null, decimal financialDiscountAdjustment = 0m) => new($"Devolucion de compra {number}", party, expense, deductibleVat, total, inventory, settlements, true, true, false, false, SupplierCreditOpeningDocumentId: supplierCreditOpeningDocumentId, OriginalPositionAccountId: originalPositionAccountId, SupplierDiscountAdjustment: financialDiscountAdjustment);
        public static FinancialFacts PurchaseReturnWithUnrefundedLandedCost(
            string number, Guid party, decimal inventory, decimal landedCost,
            decimal deductibleVat, IReadOnlyList<(string Category, decimal Amount)> settlements, Guid? supplierCreditOpeningDocumentId = null,
            Guid? originalPositionAccountId = null, decimal financialDiscountAdjustment = 0m)
        {
            var description = $"Devolucion de compra {number}";
            var lines = settlements.Select(value => new CategoryLineSpec(
                    value.Category, value.Amount, 0, party, description,
                    OpeningKind: value.Category == AccountingCategories.SupplierCreditsReceivable ? JournalOpeningKind.SupplierCredit : JournalOpeningKind.None,
                    OpeningDocumentId: value.Category == AccountingCategories.SupplierCreditsReceivable ? supplierCreditOpeningDocumentId : null))
                .Concat([
                    new CategoryLineSpec(AccountingCategories.PurchasesExpense, landedCost, 0, party, description),
                    new CategoryLineSpec(AccountingCategories.Inventory, 0, inventory, party, description)
                ])
                .Concat(deductibleVat > 0
                    ? [new CategoryLineSpec(AccountingCategories.InputVat, 0, deductibleVat, party, description)]
                    : [])
                .Concat(financialDiscountAdjustment > 0m
                    ? [new CategoryLineSpec(AccountingCategories.SupplierFinancialDiscountEarned,
                        financialDiscountAdjustment, 0, party, description)]
                    : financialDiscountAdjustment < 0m
                        ? [new CategoryLineSpec(AccountingCategories.SupplierFinancialDiscountLost,
                            0, -financialDiscountAdjustment, party, description)]
                        : [])
                .ToArray();
            return new(description, party, 0, 0, 0, 0, [], false, false, false, false,
                DirectCategoryLines: lines, OriginalPositionAccountId: originalPositionAccountId);
        }
        public static FinancialFacts PayablePayment(string number, Guid party, decimal total,
            IReadOnlyList<(string Category, decimal Amount)> settlements, IReadOnlyList<ManualLineSpec> positions,
            decimal discountAdjustment = 0m) =>
            new($"Pago a proveedor {number}", party, 0, 0, total, 0, settlements, false, false, true, false,
                AdditionalDirectLines: positions, SupplierDiscountAdjustment: discountAdjustment);
        public static FinancialFacts PayablePaymentWithAccounts(string description, Guid party, decimal total,
            IReadOnlyList<ManualLineSpec> positionsAndTenders, decimal discountAdjustment) =>
            new(description, party, 0, 0, total, 0, [], false, false, true, false,
                AdditionalDirectLines: positionsAndTenders, SupplierDiscountAdjustment: discountAdjustment);
        public static FinancialFacts ReceivablePayment(string number, Guid partyId, decimal total,
            IReadOnlyList<(string Category, decimal Amount)> settlements, IReadOnlyList<ManualLineSpec> positions) =>
            new($"Recaudo de cartera {number}", partyId, 0, 0, total, 0, settlements, false, false, false, true,
                AdditionalDirectLines: positions);
        public static FinancialFacts CashMovement(
            string number, bool isIn, decimal amount, Guid counterpartAccountId) =>
            new($"{(isIn ? "Ingreso" : "Egreso")} de caja {number}", null, 0, 0,
                amount, 0, [],
                false, false, false, false, IsCashMovement: true, CashIsIn: isIn, CashCounterpartAccountId: counterpartAccountId);
        public static FinancialFacts RestaurantTip(
            string description, string? paymentCategory, decimal amount, bool reverse, Guid? paymentAccountId = null) =>
            new(description, null, 0, 0, 0, 0, [], false, false, false, false,
                DirectCategoryLines: paymentAccountId is not null
                    ? [new CategoryLineSpec(AccountingCategories.RestaurantTipsPayable,
                        reverse ? amount : 0, reverse ? 0 : amount, null, description)]
                    : reverse
                    ? [new CategoryLineSpec(AccountingCategories.RestaurantTipsPayable,
                        amount, 0, null, description),
                       new CategoryLineSpec(paymentCategory!, 0, amount, null, description)]
                    : [new CategoryLineSpec(paymentCategory!, amount, 0, null, description),
                       new CategoryLineSpec(AccountingCategories.RestaurantTipsPayable,
                        0, amount, null, description)],
                AdditionalDirectLines: paymentAccountId is { } account
                    ? [new ManualLineSpec(account, reverse ? 0 : amount, reverse ? amount : 0, null, null, description)] : null);
        public static FinancialFacts CashDifference(
            string description,
            bool surplus,
            decimal amount,
            string overageCategory = AccountingCategories.CashOverageIncome,
            string shortageCategory = AccountingCategories.CashShortageExpense) =>
            new(
                description,
                null, 0, 0, amount, 0,
                [(surplus ? overageCategory : shortageCategory, amount)],
                false, false, false, false, true, surplus);
        public static FinancialFacts ClosureDifferences(
            string description,
            IReadOnlyList<WorkSessionClosureDifferenceLine> differences)
        {
            var lines = new List<CategoryLineSpec>(differences.Count * 2);
            foreach (var difference in differences)
            {
                var amount = Math.Abs(difference.Difference);
                if (difference.Difference > 0)
                {
                    lines.Add(new(difference.AccountingCategory, amount, 0, null, description));
                    lines.Add(new(AccountingCategories.CashClosureDifferencesPending, 0, amount, null, description));
                }
                else
                {
                    lines.Add(new(AccountingCategories.CashClosureDifferencesPending, amount, 0, null, description));
                    lines.Add(new(difference.AccountingCategory, 0, amount, null, description));
                }
            }
            return new(description, null, 0, 0, 0, 0, [], false, false, false, false,
                DirectCategoryLines: lines);
        }
        public static FinancialFacts ClosureReconciliation(
            string description, WorkSessionClosureReconciliationPayload payload)
        {
            var lines=new List<CategoryLineSpec>();
            var residual=payload.Lines.ToDictionary(line=>line.PaymentMethodCode,line=>line.Difference,StringComparer.OrdinalIgnoreCase);
            foreach(var line in payload.Lines)
            {
                var alreadyApplied = payload.PreviouslyAppliedMethodChanges?
                    .Where(item => item.PaymentMethodCode.Equals(line.PaymentMethodCode, StringComparison.OrdinalIgnoreCase))
                    .Sum(item => item.Amount) ?? 0;
                var correction=decimal.Round(line.VerifiedAmount-line.CountedAmount-alreadyApplied,4);
                if(correction>0)
                {
                    lines.Add(new(line.AccountingCategory,correction,0,null,description));
                    lines.Add(new(AccountingCategories.CashClosureDifferencesPending,0,correction,null,description));
                }
                else if(correction<0)
                {
                    lines.Add(new(AccountingCategories.CashClosureDifferencesPending,-correction,0,null,description));
                    lines.Add(new(line.AccountingCategory,0,-correction,null,description));
                }
            }
            foreach(var reclassification in payload.Reclassifications)
            {
                residual[reclassification.FromPaymentMethodCode]+=reclassification.Amount;
                residual[reclassification.ToPaymentMethodCode]-=reclassification.Amount;
            }
            foreach(var correction in payload.PaymentCorrections ?? [])
            {
                if (correction.MovementType == "CreditSale")
                {
                    if (correction.SubledgerId is null || correction.CorrectionId is null || correction.Amount <= 0 ||
                        correction.Amount > correction.OriginalAmount || correction.PaymentMethodId is null ||
                        correction.OriginalTenderCategory is null)
                        throw new InvalidOperationException("La corrección de crédito no conserva la obligación, importe e identidad aceptados.");
                    residual[correction.PaymentMethodCode] -= correction.Amount;
                    // The blind count already moved the real money against the
                    // pending-difference account. Clear that account against the
                    // original receivable, without recognizing the cash twice.
                    lines.Add(new(AccountingCategories.CashClosureDifferencesPending, correction.Amount, 0, null, description));
                    lines.Add(new(correction.OriginalTenderCategory, 0, correction.Amount, correction.PartyId, description));
                    var group = payload.Lines.Single(line => line.PaymentMethodCode.Equals(
                        correction.PaymentMethodCode, StringComparison.OrdinalIgnoreCase)).AccountingCategory;
                    if (correction.TenderCategory is { } destination && !destination.Equals(group, StringComparison.OrdinalIgnoreCase))
                    {
                        lines.Add(new(destination, correction.Amount, 0, correction.PartyId, description));
                        lines.Add(new(group, 0, correction.Amount, null, description));
                    }
                    continue;
                }
                residual[correction.OriginalPaymentMethodCode]+=correction.OriginalAmount;
                residual[correction.PaymentMethodCode]-=correction.Amount;
                var delta=correction.Amount-correction.OriginalAmount;
                var opensSaleBalance = correction.MovementType == "Sale" && correction.SubledgerId is null;
                if(!correction.OriginalPaymentMethodCode.Equals(correction.PaymentMethodCode,StringComparison.OrdinalIgnoreCase))
                {
                    var originalGroup=payload.Lines.Single(line=>line.PaymentMethodCode.Equals(
                        correction.OriginalPaymentMethodCode,StringComparison.OrdinalIgnoreCase)).AccountingCategory;
                    var correctedGroup=payload.Lines.Single(line=>line.PaymentMethodCode.Equals(
                        correction.PaymentMethodCode,StringComparison.OrdinalIgnoreCase)).AccountingCategory;
                    var originalDestination=correction.OriginalTenderCategory ?? originalGroup;
                    var correctedDestination=correction.TenderCategory ?? correctedGroup;
                    if(!originalDestination.Equals(originalGroup,StringComparison.OrdinalIgnoreCase))
                    {
                        var value=Math.Abs(correction.OriginalAmount);
                        if(correction.OriginalAmount>0)
                        {
                            lines.Add(new(originalGroup,value,0,null,description));
                            lines.Add(new(originalDestination,0,value,correction.PartyId,description));
                        }
                        else
                        {
                            lines.Add(new(originalDestination,value,0,correction.PartyId,description));
                            lines.Add(new(originalGroup,0,value,null,description));
                        }
                    }
                    if(!correctedDestination.Equals(correctedGroup,StringComparison.OrdinalIgnoreCase))
                    {
                        var value=Math.Abs(correction.Amount);
                        if(correction.Amount>0)
                        {
                            lines.Add(new(correctedDestination,value,0,correction.PartyId,description));
                            lines.Add(new(correctedGroup,0,value,null,description));
                        }
                        else
                        {
                            lines.Add(new(correctedGroup,value,0,null,description));
                            lines.Add(new(correctedDestination,0,value,correction.PartyId,description));
                        }
                    }
                }
                if(correction.OriginalPaymentMethodCode.Equals(correction.PaymentMethodCode,StringComparison.OrdinalIgnoreCase) &&
                    correction.OriginalTenderCategory is { } originalCategory &&
                    correction.TenderCategory is { } correctedCategory &&
                    !originalCategory.Equals(correctedCategory,StringComparison.OrdinalIgnoreCase))
                {
                    var groupCategory=payload.Lines.Single(line=>line.PaymentMethodCode.Equals(
                        correction.PaymentMethodCode,StringComparison.OrdinalIgnoreCase)).AccountingCategory;
                    if(correction.OriginalAmount>0)
                        lines.Add(new(originalCategory,0,correction.OriginalAmount,correction.PartyId,description));
                    else
                        lines.Add(new(originalCategory,-correction.OriginalAmount,0,correction.PartyId,description));
                    if(correction.Amount>0)
                        lines.Add(new(correctedCategory,correction.Amount,0,correction.PartyId,description));
                    else
                        lines.Add(new(correctedCategory,0,-correction.Amount,correction.PartyId,description));
                    if(delta>0)
                        lines.Add(new(groupCategory,0,delta,null,description));
                    else if(delta<0)
                        lines.Add(new(groupCategory,-delta,0,null,description));
                }
                // The closure records differences against its aggregate method
                // account. An amount-only correction must move that difference
                // to the actual original auxiliary, even when the method stays.
                if (delta != 0 && correction.OriginalPaymentMethodCode.Equals(correction.PaymentMethodCode, StringComparison.OrdinalIgnoreCase) &&
                    correction.OriginalTenderCategory is { } unchangedCategory &&
                    unchangedCategory.Equals(correction.TenderCategory, StringComparison.OrdinalIgnoreCase))
                {
                    var groupCategory = payload.Lines.Single(line => line.PaymentMethodCode.Equals(
                        correction.PaymentMethodCode, StringComparison.OrdinalIgnoreCase)).AccountingCategory;
                    if (!unchangedCategory.Equals(groupCategory, StringComparison.OrdinalIgnoreCase))
                    {
                        lines.Add(new(unchangedCategory, Math.Max(delta, 0), Math.Max(-delta, 0), correction.PartyId, description));
                        lines.Add(new(groupCategory, Math.Max(-delta, 0), Math.Max(delta, 0), null, description));
                    }
                }
                if(delta>0)
                {
                    lines.Add(new(AccountingCategories.CashClosureDifferencesPending,delta,0,null,description));
                    if (!opensSaleBalance)
                        lines.Add(new(correction.CounterpartCategory!,0,delta,correction.PartyId,description,
                            OpeningKind: correction.MovementType == "Refund" ? JournalOpeningKind.CustomerCredit : JournalOpeningKind.None,
                            OpeningDocumentId: correction.MovementType == "Refund" ? correction.SourceId : null));
                }
                else if(delta<0)
                {
                    if (!opensSaleBalance)
                        lines.Add(new(correction.CounterpartCategory!,-delta,0,correction.PartyId,description));
                    lines.Add(new(AccountingCategories.CashClosureDifferencesPending,0,-delta,null,description));
                }
            }
            // A sale can have several corrected tenders. Its single new position
            // opens for their net delta; the source sale disambiguates customers
            // with several balances in this same reconciliation.
            foreach (var sale in (payload.PaymentCorrections ?? [])
                .Where(item => item.MovementType == "Sale" && item.SubledgerId is null && item.Amount != item.OriginalAmount)
                .GroupBy(item => item.SourceId))
            {
                var amount = sale.Sum(item => item.OriginalAmount - item.Amount);
                if (amount == 0) continue;
                var identities = sale.Select(item => (item.PartyId, item.CounterpartCategory)).Distinct().ToArray();
                if (identities.Length != 1)
                    throw new InvalidOperationException("The corrected sale has conflicting opening identities.");
                var identity = identities[0];
                lines.Add(new(identity.CounterpartCategory!, amount > 0 ? amount : 0,
                    amount < 0 ? -amount : 0, identity.PartyId, description,
                    OpeningKind: amount > 0 ? JournalOpeningKind.Receivable : JournalOpeningKind.None,
                    OpeningDocumentId: amount > 0 ? sale.Key : null));
            }
            foreach(var item in residual)
            {
                var difference = decimal.Round(item.Value,4,MidpointRounding.AwayFromZero);
                if(difference>0)
                {
                    lines.Add(new(AccountingCategories.CashClosureDifferencesPending,difference,0,null,description));
                    lines.Add(new(AccountingCategories.CashOverageIncome,0,difference,null,description));
                }
                else if(difference<0)
                {
                    var cashClaim = item.Key.Equals("Cash",StringComparison.OrdinalIgnoreCase) &&
                        payload.CashShortageClaim?.Amount == -difference;
                    lines.Add(new(cashClaim ? AccountingCategories.EmployeeShortagesReceivable :
                        AccountingCategories.CashShortageExpense,-difference,0,
                        cashClaim ? payload.CashShortageClaim!.EmployeePartyId : null,description,
                        OpeningKind: cashClaim ? JournalOpeningKind.Receivable : JournalOpeningKind.None));
                    lines.Add(new(AccountingCategories.CashClosureDifferencesPending,0,-difference,null,description));
                }
            }
            return new(description,null,0,0,0,0,[],false,false,false,false,DirectCategoryLines:lines);
        }
        public static FinancialFacts Manual(string description, IReadOnlyList<ManualLineSpec> lines) =>
            new(description, null, 0, 0, 0, 0, [], false, false, false, false,
                DirectLines: lines);
        public static FinancialFacts Payroll(string description, IReadOnlyList<CategoryLineSpec> lines,
            IReadOnlyList<ManualLineSpec>? originalPayables = null) =>
            new(description, null, 0, 0, 0, 0, [], false, false, false, false,
                DirectCategoryLines: lines, AdditionalDirectLines: originalPayables);
        public static FinancialFacts InventoryOperation(
            string description,
            string counterpartCategory,
            decimal increase,
            decimal decrease)
        {
            var lines = new List<CategoryLineSpec>(4);
            if (increase > 0)
            {
                lines.Add(new(AccountingCategories.Inventory, increase, 0, null, description));
                lines.Add(new(counterpartCategory, 0, increase, null, description));
            }
            if (decrease > 0)
            {
                lines.Add(new(counterpartCategory, decrease, 0, null, description));
                lines.Add(new(AccountingCategories.Inventory, 0, decrease, null, description));
            }
            return new(description, null, 0, 0, 0, 0, [], false, false, false, false,
                DirectCategoryLines: lines);
        }
    }

    private sealed record ManualLineSpec(
        Guid AccountId, decimal Debit, decimal Credit, Guid? PartyId,
        Guid? CostCenterId, string Description, Guid? SourceLineId = null,
        JournalOpeningKind OpeningKind = JournalOpeningKind.None, decimal? BaseAmount = null,
        Guid? ExistingPositionId = null, Guid? OpeningDocumentId = null);

    private sealed record CategoryLineSpec(
        string Category, decimal Debit, decimal Credit, Guid? PartyId,
        string Description, JournalOpeningKind OpeningKind = JournalOpeningKind.None,
        Guid? OpeningDocumentId = null,Guid? AccountId=null,Guid? CostCenterId=null);
}
