using Auraly.Commerce.Accounting.Contracts;
using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.BuildingBlocks.Domain.Payments;
using Auraly.Contracts.Expenses;
using Auraly.Contracts.Payables;
using Auraly.Contracts.Receivables;
using Auraly.Contracts.WorkSessions;
using Auraly.Commerce.Accounting.Domain;

namespace Auraly.Commerce.Accounting.Application;

public sealed record AccountingPostingAttempt(AccountingPostingView Posting, int Count);

public interface IAccountingStore
{
    Task<VoucherDraftPreparation> GetSupportCancellationCaptureAsync(AccountingUserIdentity user, Guid payableId,
        CancellationToken cancellationToken);
    Task<UnapplicationCandidate?> GetUnapplicationAsync(AccountingUserIdentity user, string kind,
        Guid positionId, Guid transactionId, CancellationToken cancellationToken);
    Task<PaymentCorrectionCandidate?> GetPaymentCorrectionAsync(AccountingUserIdentity user,
        string kind, Guid paymentId, CancellationToken cancellationToken, Guid? allocationVersionId = null);
    Task<AccountingOpenPositionPage> OpenPositionsAsync(AccountingUserIdentity user, AccountingOpenPositionQuery query, CancellationToken cancellationToken);
    Task<AccountingAccountOptionPage> AccountOptionsAsync(AccountingUserIdentity user, AccountingAccountOptionQuery query, CancellationToken cancellationToken);
    Task<IReadOnlyList<AccountingAccountView>> ListAccountsAsync(AccountingUserIdentity user, CancellationToken cancellationToken);
    Task<IReadOnlyList<BankAccountView>> ListBankAccountsAsync(AccountingUserIdentity user, bool includeInactive, CancellationToken cancellationToken);
    Task<BankAccountOptionPage> PageBankAccountOptionsAsync(AccountingUserIdentity user,int page,int pageSize,string? search,CancellationToken cancellationToken);
    Task<IReadOnlyList<BankAccountView>> ListActiveBankAccountsForTenantAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<bool> IsAccountingEnabledAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<BankAccountView> SaveBankAccountAsync(AccountingUserIdentity user, SaveBankAccountRequest request, CancellationToken cancellationToken);
    Task<AccountingCostCenterPage> ListCostCentersAsync(AccountingUserIdentity user, AccountingCostCenterQuery query, CancellationToken cancellationToken);
    Task<IReadOnlyList<AccountingPeriodView>> ListPeriodsAsync(AccountingUserIdentity user, CancellationToken cancellationToken);
    Task<IReadOnlyList<AccountingMappingView>> ListMappingsAsync(AccountingUserIdentity user, CancellationToken cancellationToken);
    Task<IReadOnlyList<AccountingCategoryDefinition>> ListCategoryDefinitionsAsync(AccountingUserIdentity user, CancellationToken cancellationToken);
    Task<AccountingDefaultsResult> EnsureDefaultsAsync(AccountingUserIdentity user, CancellationToken cancellationToken);
    Task<AccountingReadinessView> GetReadinessAsync(AccountingUserIdentity user, DateOnly? effectiveFrom, string? openingBalanceMode, CancellationToken cancellationToken);
    Task<AccountingReadinessView> ActivateAsync(AccountingUserIdentity user, ActivateAccountingRequest request, CancellationToken cancellationToken);
    Task<AccountingOpeningBalanceView?> GetOpeningBalanceAsync(AccountingUserIdentity user, DateOnly effectiveOn, CancellationToken cancellationToken);
    Task<AccountingOpeningBalanceView> SaveOpeningBalanceAsync(AccountingUserIdentity user, SaveAccountingOpeningBalanceRequest request, CancellationToken cancellationToken);
    Task<AccountingOpeningBalanceView> ApproveOpeningBalanceAsync(AccountingUserIdentity user, Guid batchId, CancellationToken cancellationToken);
    Task<IReadOnlyList<AccountingOpeningBalancePosting>> ListPendingOpeningPostingsAsync(AccountingUserIdentity user, CancellationToken cancellationToken);
    Task ValidateVoucherEditAsync(AccountingUserIdentity user, Guid documentId, Guid versionId, CancellationToken token);
    Task<VoucherDraftView?> GetVoucherDraftAsync(AccountingUserIdentity user, Guid documentId, CancellationToken cancellationToken);
    Task<VoucherDraftView> SaveVoucherDraftAsync(AccountingUserIdentity user, SaveVoucherDraftRequest request, CancellationToken cancellationToken);
    Task<bool> DeleteVoucherDraftAsync(AccountingUserIdentity user, Guid documentId, string rowVersion, CancellationToken cancellationToken);
    Task<VoucherFiscalPreview> PreviewFiscalVoucherAsync(AccountingUserIdentity user,
        ConfirmManualAccountingVoucherRequest request, CancellationToken cancellationToken);
    Task<AccountingManualDocumentAcceptance> ConfirmAccountAdjustmentAsync(AccountingUserIdentity user, ConfirmAccountAdjustmentRequest request, CancellationToken cancellationToken, string? draftVersion = null);
    Task<AccountingManualDocumentAcceptance> ConfirmManualVoucherAsync(AccountingUserIdentity user, ConfirmManualAccountingVoucherRequest request, CancellationToken cancellationToken, string? draftVersion = null);
    Task<AccountingAccountView> CreateAccountAsync(AccountingUserIdentity user, CreateAccountingAccountRequest request, CancellationToken cancellationToken);
    Task<AccountingAccountView> UpdateAccountAsync(AccountingUserIdentity user, Guid accountId, UpdateAccountingAccountRequest request, CancellationToken cancellationToken);
    Task<AccountingCostCenterView> CreateCostCenterAsync(AccountingUserIdentity user, CreateCostCenterRequest request, CancellationToken cancellationToken);
    Task<AccountingCostCenterView> UpdateCostCenterAsync(AccountingUserIdentity user, Guid costCenterId, UpdateCostCenterRequest request, CancellationToken cancellationToken);
    Task<AccountingCostCenterView> SetCostCenterStatusAsync(AccountingUserIdentity user, Guid costCenterId, SetAccountingCostCenterStatusRequest request, CancellationToken cancellationToken);
    Task<AccountingPeriodView> CreatePeriodAsync(AccountingUserIdentity user, CreateAccountingPeriodRequest request, CancellationToken cancellationToken);
    Task SetMappingAsync(AccountingUserIdentity user, SetAccountMappingRequest request, CancellationToken cancellationToken);
    Task ClosePeriodAsync(AccountingUserIdentity user, Guid periodId, CancellationToken cancellationToken);
    Task<AccountingPostingAttempt?> ReadPostingAttemptAsync(
        AccountingUserIdentity user, Guid documentId, CancellationToken cancellationToken, bool recoverMissing = false);
    Task<AccountingPostingView?> ConfirmPostingRetryAsync(
        AccountingUserIdentity user, AccountingPostingAttempt attempt, CancellationToken cancellationToken);
    Task<AccountingEntryView?> GetEntryAsync(AccountingUserIdentity user, Guid documentId, CancellationToken cancellationToken);
    Task<IReadOnlyList<TrialBalanceRow>> GetTrialBalanceAsync(AccountingUserIdentity user, DateOnly from, DateOnly to, CancellationToken cancellationToken);
    Task<AccountMovementPage> GetAccountMovementsPageAsync(AccountingUserIdentity user, AccountMovementQuery query, CancellationToken cancellationToken, int? maximumRows = null);
    Task<IReadOnlyList<AccountingJournalRow>> GetJournalAsync(AccountingUserIdentity user, DateOnly from, DateOnly to, CancellationToken cancellationToken);
    Task<IReadOnlyList<GeneralLedgerRow>> GetGeneralLedgerAsync(AccountingUserIdentity user, DateOnly from, DateOnly to, CancellationToken cancellationToken);
    Task<IReadOnlyList<FinancialStatementRow>> GetBalanceSheetAsync(AccountingUserIdentity user, DateOnly asOf, CancellationToken cancellationToken);
    Task<IReadOnlyList<FinancialStatementRow>> GetIncomeStatementAsync(AccountingUserIdentity user, DateOnly from, DateOnly to, CancellationToken cancellationToken);
    Task<IReadOnlyList<AccountingExceptionRow>> GetExceptionsAsync(AccountingUserIdentity user, DateOnly from, DateOnly to, CancellationToken cancellationToken);
    Task<AccountingDocumentPage> ListDocumentsAsync(AccountingUserIdentity user, DateOnly from, DateOnly to, string? documentType, string? status, string? search, int page, int pageSize, CancellationToken cancellationToken, Guid? partyId = null, string? voucherTypeCode = null,Guid? financialConceptId=null, int dateRangeVersion=1);
    Task<FinancialTraceabilityLinePage> ListFinancialTraceabilityLinesAsync(AccountingUserIdentity user, DateOnly from, DateOnly to, string? documentType, string? status, string? search, int page, int pageSize, CancellationToken cancellationToken, Guid? partyId = null, string? voucherTypeCode = null,Guid? financialConceptId=null, int dateRangeVersion=1);
}

public interface IBankReconciliationStore
{
    Task<BankReconciliationPage> ListAsync(AccountingUserIdentity user, BankReconciliationQuery query, CancellationToken cancellationToken);
    Task<BankReconciliationDetailView?> GetAsync(AccountingUserIdentity user, Guid reconciliationId, BankReconciliationDetailQuery query, CancellationToken cancellationToken);
    Task<BankReconciliationDetailView> ImportAsync(AccountingUserIdentity user, ImportBankReconciliationRequest request, CancellationToken cancellationToken);
    Task<BankReconciliationDetailView> AllocateAsync(AccountingUserIdentity user, Guid reconciliationId, CreateBankReconciliationAllocationRequest request, CancellationToken cancellationToken);
    Task<BankReconciliationDetailView> ReverseAllocationAsync(AccountingUserIdentity user, Guid reconciliationId, Guid matchId, ReverseBankReconciliationAllocationRequest request, CancellationToken cancellationToken);
    Task<BankReconciliationDetailView> CloseAsync(AccountingUserIdentity user, Guid reconciliationId, ChangeBankReconciliationStatusRequest request, CancellationToken cancellationToken);
    Task<BankReconciliationDetailView> ReopenAsync(AccountingUserIdentity user, Guid reconciliationId, ChangeBankReconciliationStatusRequest request, CancellationToken cancellationToken);
}

public sealed partial class AccountingService(
    IAccountingStore store,
    IBankReconciliationStore bankReconciliations,
    AccountingProcessingCoordinator processing,
    IAuralyIdGenerator ids)
{
    public Task<AccountingOpenPositionPage> OpenPositionsAsync(AccountingUserIdentity user,
        AccountingOpenPositionQuery query, CancellationToken cancellationToken = default)
    {
        var selected = query.SubledgerIds;
        if (query.EditingPaymentVersionId is { } editingId)
        {
            Demand(user, AccountingPermissionCodes.CorrectJournalVoucher);
            if (editingId == Guid.Empty || query.PartyId is null || (query.VoucherTypeCode, query.SubledgerKind) is not
                (("Disbursement", AccountingSubledgerKinds.Payable) or ("CashReceipt", AccountingSubledgerKinds.Receivable)))
                throw new AccountingValidationException("Identifica la versión del comprobante y su tercero para consultar los documentos aplicados.");
        }
        var sourceReadPermission = query.VoucherTypeCode == "CashReceipt" ? ReceivablesPermissionCodes.Read
            : query.VoucherTypeCode == "Disbursement" ? PayablesPermissionCodes.Read : query.SubledgerKind switch
        {
            AccountingSubledgerKinds.Payable or AccountingSubledgerKinds.SupplierCredit => PayablesPermissionCodes.Read,
            AccountingSubledgerKinds.Receivable or AccountingSubledgerKinds.CustomerCredit => ReceivablesPermissionCodes.Read,
            _ => null
        };
        if (!user.Permissions.Contains(AccountingPermissionCodes.Read)
            && (sourceReadPermission is null || !user.Permissions.Contains(sourceReadPermission)))
            throw new AccountingForbiddenException("No tienes permiso para consultar estas obligaciones.");
        if (selected is not null && (selected.Count is < 1 or > PortfolioSettlement.MaximumAllocations
            || selected.Any(id => id == Guid.Empty) || selected.Distinct().Count() != selected.Count
            || query.SubledgerKind is not (AccountingSubledgerKinds.Payable or AccountingSubledgerKinds.Receivable)
            || query.CounterpartyRoleId is null || query.SubledgerId is not null
            || query.Page != 1 || query.PageSize != selected.Count))
            throw new AccountingValidationException($"Selecciona entre 1 y {PortfolioSettlement.MaximumAllocations} obligaciones distintas del mismo tercero.");
        if (query.SubledgerKind is not ("All" or AccountingSubledgerKinds.Payable or AccountingSubledgerKinds.Receivable or
            AccountingSubledgerKinds.SupplierCredit or AccountingSubledgerKinds.CustomerCredit)
            || query.Page < 1 || query.PageSize < 1 || query.PageSize > (selected is null ? 50 : PortfolioSettlement.MaximumAllocations) || query.PartyId == Guid.Empty
            || query.AccountId == Guid.Empty || query.SubledgerId == Guid.Empty || query.CounterpartyRoleId == Guid.Empty || query.Search?.Length > 120
            || query.DueFrom > query.DueTo || query.ManualSupportOnly && query.SubledgerKind != AccountingSubledgerKinds.Payable
            || query.SubledgerKind == "All" && query.PartyId is null
            || query.VoucherTypeCode is not (null or "CashReceipt" or "Disbursement")
            || query.VoucherTypeCode == "CashReceipt" && (query.PartyId is null ||
                query.SubledgerKind is not ("All" or AccountingSubledgerKinds.Receivable or AccountingSubledgerKinds.CustomerCredit))
            || query.VoucherTypeCode == "Disbursement" && (query.PartyId is null ||
                query.SubledgerKind is not ("All" or AccountingSubledgerKinds.Payable or AccountingSubledgerKinds.SupplierCredit)))
            throw new AccountingValidationException("Los filtros de documentos pendientes no son válidos.");
        return store.OpenPositionsAsync(user, query with { Search = string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim() }, cancellationToken);
    }

    public Task<BankReconciliationPage> ListBankReconciliationsAsync(
        AccountingUserIdentity user, BankReconciliationQuery query, CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.BankReconciliationRead);
        ValidateBankPage(query.Page, query.PageSize);
        if (query.BankAccountId == Guid.Empty || query.Search?.Length > 160 ||
            query.SortBy is not ("periodTo" or "updatedAt" or "bankDisplayName") ||
            query.SortDirection is not ("asc" or "desc"))
            throw new AccountingValidationException("Los filtros de conciliación no son válidos.");
        return bankReconciliations.ListAsync(user, query with { Search = query.Search?.Trim() }, cancellationToken);
    }

    public Task<BankReconciliationDetailView?> GetBankReconciliationAsync(
        AccountingUserIdentity user, Guid reconciliationId, BankReconciliationDetailQuery query, CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.BankReconciliationRead);
        foreach (var page in new[] { query.StatementPage, query.BookPage, query.AllocationPage, query.EventPage })
            ValidateBankPage(page, query.PageSize);
        if (query.StatementSearch?.Length > 160 || query.BookSearch?.Length > 160)
            throw new AccountingValidationException("La búsqueda de movimientos supera 160 caracteres.");
        return bankReconciliations.GetAsync(user, reconciliationId, query with
        { StatementSearch = query.StatementSearch?.Trim(), BookSearch = query.BookSearch?.Trim() }, cancellationToken);
    }

    private static void ValidateBankPage(int page, int pageSize)
    {
        if (page < 1 || page > 1_000_000 || pageSize is < 1 or > 100)
            throw new AccountingValidationException("La página debe ser positiva y admitir entre 1 y 100 filas.");
    }

    public Task<BankReconciliationDetailView> ImportBankReconciliationAsync(
        AccountingUserIdentity user, ImportBankReconciliationRequest request,
        CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.BankReconciliationManage);
        if (request.ReconciliationId == Guid.Empty || request.BankAccountId == Guid.Empty ||
            request.PeriodFrom == default || request.PeriodTo < request.PeriodFrom ||
            request.Lines is null || request.Lines.Count is 0 or > 100_000)
            throw new AccountingValidationException("El extracto y su periodo son obligatorios.");
        ValidateText(request.FileName, 260, "Nombre del archivo");
        if (request.Lines.Select(line => line.LineNumber).Distinct().Count() != request.Lines.Count ||
            request.Lines.Any(line => line.LineNumber <= 0 || line.Amount == 0 ||
                line.TransactionDate < request.PeriodFrom || line.TransactionDate > request.PeriodTo ||
                string.IsNullOrWhiteSpace(line.Description) || line.Description.Length > 500 || line.Reference?.Length > 160 ||
                !IsBankMoney(line.Amount) || (line.Balance.HasValue && !IsBankMoney(line.Balance.Value))) ||
            !IsBankMoney(request.OpeningBalance) || !IsBankMoney(request.ClosingBalance))
            throw new AccountingValidationException("Las líneas del extracto no son válidas para el periodo.");
        var orderedLines = request.Lines.OrderBy(line => line.LineNumber).ToArray();
        var runningBalance = request.OpeningBalance;
        var hasLineBalances = orderedLines.Any(line => line.Balance.HasValue);
        if (hasLineBalances && orderedLines.Any(line => !line.Balance.HasValue))
            throw new AccountingValidationException("El saldo por movimiento debe venir completo o no incluirse.");
        foreach (var line in orderedLines)
        {
            runningBalance += line.Amount;
            if (line.Balance.HasValue && Math.Abs(line.Balance.Value - runningBalance) > .0001m)
                throw new AccountingValidationException($"El saldo de la línea {line.LineNumber} no corresponde al movimiento.");
        }
        if (Math.Abs(runningBalance - request.ClosingBalance) > .0001m)
            throw new AccountingValidationException("El saldo inicial, los movimientos y el saldo final del extracto no cuadran.");
        return bankReconciliations.ImportAsync(user, request, cancellationToken);
    }

    private static bool IsBankMoney(decimal amount) =>
        amount is > -1_000_000_000_000_000m and < 1_000_000_000_000_000m && decimal.Round(amount, 4) == amount;

    public Task<BankReconciliationDetailView> AllocateBankReconciliationAsync(
        AccountingUserIdentity user, Guid reconciliationId,
        CreateBankReconciliationAllocationRequest request,
        CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.BankReconciliationManage);
        if (reconciliationId == Guid.Empty || request.MatchId == Guid.Empty ||
            request.StatementLineId == Guid.Empty || request.EntryId == Guid.Empty ||
            request.EntryLineNumber <= 0 || request.Amount <= 0 || !IsBankMoney(request.Amount) || string.IsNullOrWhiteSpace(request.RowVersion))
            throw new AccountingValidationException("El cruce bancario no es válido.");
        return bankReconciliations.AllocateAsync(user, reconciliationId, request, cancellationToken);
    }

    public Task<BankReconciliationDetailView> ReverseBankReconciliationAllocationAsync(
        AccountingUserIdentity user, Guid reconciliationId, Guid matchId,
        ReverseBankReconciliationAllocationRequest request,
        CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.BankReconciliationManage);
        ValidateText(request.Reason, 500, "Motivo");
        return bankReconciliations.ReverseAllocationAsync(user, reconciliationId, matchId, request, cancellationToken);
    }

    public Task<BankReconciliationDetailView> CloseBankReconciliationAsync(
        AccountingUserIdentity user, Guid reconciliationId,
        ChangeBankReconciliationStatusRequest request, CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.BankReconciliationClose);
        return bankReconciliations.CloseAsync(user, reconciliationId, request, cancellationToken);
    }

    public Task<BankReconciliationDetailView> ReopenBankReconciliationAsync(
        AccountingUserIdentity user, Guid reconciliationId,
        ChangeBankReconciliationStatusRequest request, CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.BankReconciliationClose);
        ValidateText(request.Reason ?? "", 500, "Motivo de reapertura");
        return bankReconciliations.ReopenAsync(user, reconciliationId, request, cancellationToken);
    }
    public async Task<AccountingManualDocumentAcceptance> ConfirmAccountAdjustmentAsync(
        AccountingUserIdentity user, ConfirmAccountAdjustmentRequest request,
        CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.ManualCreate);
        Demand(user, AccountingPermissionCodes.ManualSend);
        ValidateAccountAdjustment(user, request);
        var result = await store.ConfirmAccountAdjustmentAsync(user, request, cancellationToken);
        if (!result.IsDuplicate)
            await processing.RequestPostingAsync(user.BusinessId, result.DocumentId,
                result.DocumentType, cancellationToken);
        return result;
    }

    private static void ValidateAccountAdjustment(AccountingUserIdentity user, ConfirmAccountAdjustmentRequest request)
    {
        if (request.AdjustmentId == Guid.Empty || request.BusinessId != user.BusinessId ||
            request.SubledgerId == Guid.Empty || request.CounterpartAccountId == Guid.Empty)
            throw new AccountingValidationException("El ajuste de cartera no pertenece al alcance autorizado.");
        if (request.SubledgerKind is not (AccountingSubledgerKinds.Receivable or AccountingSubledgerKinds.Payable) ||
            request.Direction is not (AccountingAdjustmentDirections.Increase or AccountingAdjustmentDirections.Decrease))
            throw new AccountingValidationException("El tipo de ajuste de cartera no es válido.");
        if (request.Amount <= 0)
            throw new AccountingValidationException("El valor del ajuste debe ser positivo.");
        ValidateDraftReference(request.Reference);
        ValidateText(request.ConceptCode, 40, "Concept code");
        ValidateText(request.Description, 500, "Descripción");
    }

    public async Task<AccountingManualDocumentAcceptance> ConfirmManualVoucherAsync(
        AccountingUserIdentity user, ConfirmManualAccountingVoucherRequest request,
        CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.ManualCreate);
        Demand(user, AccountingPermissionCodes.ManualSend);
        if (request.PayloadVersion == 4)
            throw new AccountingValidationException("Guarda y envía la versión financiera desde la captura del comprobante; no admite aceptación directa sin su borrador.");
        if (request.CorrectionReason is not null || request.ReallocatedReceiptId is not null || request.DisbursementReversal is not null ||
            request.PaymentRevision is not null)
            throw new AccountingValidationException("Usa la acción de corrección del comprobante original.");
        return await AcceptJournalAsync(user, request, cancellationToken);
    }

    private async Task<AccountingManualDocumentAcceptance> AcceptJournalAsync(
        AccountingUserIdentity user, ConfirmManualAccountingVoucherRequest request, CancellationToken cancellationToken)
    {
        ValidateManualVoucher(user, request);
        var result = await store.ConfirmManualVoucherAsync(user, request, cancellationToken);
        if (!result.IsDuplicate)
            await processing.RequestPostingAsync(user.BusinessId, result.DocumentId,
                result.DocumentType, cancellationToken);
        return result;
    }

    public async Task<bool> ValidateVoucherEditAsync(AccountingUserIdentity user, Guid documentId, Guid versionId, CancellationToken token)
    {
        Demand(user, AccountingPermissionCodes.Read);
        Demand(user, AccountingPermissionCodes.CorrectJournalVoucher);
        Demand(user, AccountingPermissionCodes.ManualSend);
        await store.ValidateVoucherEditAsync(user, documentId, versionId, token);
        return true;
    }

    public async Task<AccountingManualDocumentAcceptance> CorrectJournalVoucherAsync(
        AccountingUserIdentity user, Guid originalDocumentId, CorrectJournalVoucherRequest request,
        CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Read);
        Demand(user, AccountingPermissionCodes.CorrectJournalVoucher);
        Demand(user, AccountingPermissionCodes.ManualSend);
        if (originalDocumentId == Guid.Empty || request.CorrectionId == Guid.Empty ||
            originalDocumentId == request.CorrectionId || request.OccurredAt == default ||
            string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Trim().Length > 500 ||
            request.Lines is not { Count: >= 2 and <= 498 } || request.Lines.Any(line => line is null))
            throw new AccountingValidationException("Indica la fecha, el motivo y las partidas corregidas.");
        var original = await store.GetVoucherDraftAsync(user, originalDocumentId, cancellationToken);
        if (request.ExpectedVersionId is { } expected)
        {
            if (expected == Guid.Empty || expected == request.CorrectionId ||
                original is not { Status: "Posted", PayloadVersion: 4, VoucherTypeCode: "Accounting",
                    FiscalCapture: null, WorkSessionId: null, MainPartyId: not null })
                throw new AccountingConflictException("Selecciona un comprobante contable interno de esta sede.");
            var lines = request.Lines.Select(line => new ManualVoucherLineRequest(line.AccountId, line.PartyId,
                line.CostCenterId, Normalize(line.Description) ?? request.Description, line.Debit, line.Credit,
                BaseAmount: line.BaseAmount, LineId: line.LineId, DueDate: line.DueDate, Reference: line.Reference,
                PartySiteId: line.PartySiteId, FinancialGroupId: line.FinancialGroupId, PaymentEvidence: line.PaymentEvidence)).ToArray();
            return await AcceptJournalAsync(user, new ConfirmManualAccountingVoucherRequest(request.CorrectionId,
                user.BusinessId, original.OccurredAt, original.ConceptCode, request.Description, lines,
                original.MainPartyId, Reference: original.Reference, PayloadVersion: 4, VoucherTypeCode: "Accounting",
                CurrencyCode: original.CurrencyCode, ReversesDocumentId: expected, CorrectionReason: request.Reason.Trim(),
                PaymentRevision: new(originalDocumentId, 0)), cancellationToken);
        }

        // Pre-version clients submit a first edit without a predecessor or stable line IDs.
        // Preserve the exact legacy payload for retries of already accepted documents.
        var entry = await store.GetEntryAsync(user, originalDocumentId, cancellationToken)
            ?? throw new AccountingConflictException("El comprobante original no está contabilizado en esta sede.");
        var openings = original?.FinancialEffects?.Positions ?? [];
        if (openings.Count > 0 && (original is not { Status: "Posted", VoucherTypeCode: "Accounting", PayloadVersion: 4,
                FiscalCapture: null } || original.Row.EntryId != entry.EntryId ||
            openings.Any(item => item.EffectKind != "Open" || item.SubledgerKind is not ("Payable" or "Receivable"))))
            throw new AccountingConflictException("Este comprobante requiere la corrección propia de sus efectos financieros.");
        var financial = openings.Count > 0;
        var corrected = request.Lines.Select(line => new ManualVoucherLineRequest(line.AccountId, line.PartyId,
            line.CostCenterId, Normalize(line.Description) ?? request.Description, line.Debit, line.Credit, BaseAmount: line.BaseAmount,
            LineId: financial ? line.LineId : null, DueDate: financial ? line.DueDate : null,
            Reference: financial ? line.Reference : null, PartySiteId: financial ? line.PartySiteId : null)).ToArray();
        var replacement = new ConfirmManualAccountingVoucherRequest(request.CorrectionId,
            user.BusinessId, request.OccurredAt, "MANUAL_VOUCHER", request.Description,
            corrected, entry.MainPartyId, Reference: financial ? original!.Reference : entry.EntryNumber,
            PayloadVersion: financial ? 4 : null, VoucherTypeCode: financial ? "Accounting" : null,
            CurrencyCode: financial ? "COP" : null);
        ValidateManualVoucher(user, replacement);
        var openingsByLine = openings.ToDictionary(item => item.SourceLineId);
        var inverse = entry.Lines.Select(line =>
        {
            var opening = line.SourceLineId is { } id ? openingsByLine.GetValueOrDefault(id) : null;
            return new ManualVoucherLineRequest(line.AccountId, line.PartyId, line.CostCenterId,
                line.Description, line.Credit, line.Debit, BaseAmount: -line.BaseAmount,
                LineId: financial ? line.SourceLineId : null, PartySiteId: opening?.PartySiteId,
                ExistingPosition: opening is null ? null : new(opening.SubledgerKind, opening.PositionId));
        });
        return await AcceptJournalAsync(user, replacement with
        {
            Lines = [.. inverse, .. corrected],
            ReversesDocumentId = originalDocumentId,
            CorrectionReason = request.Reason.Trim()
        }, cancellationToken);
    }

    public async Task<AccountingManualDocumentAcceptance> CorrectVoucherPaymentAsync(
        AccountingUserIdentity user, Guid originalId, CorrectVoucherPaymentRequest request, bool payable, CancellationToken token)
    {
        Demand(user, AccountingPermissionCodes.Read);
        Demand(user, AccountingPermissionCodes.CorrectJournalVoucher);
        Demand(user, AccountingPermissionCodes.ManualSend);
        AccountingVoucherFinancialValidation.DemandPaymentPermission(user, payable);
        var expectedVersion = request.ExpectedVersionId ?? originalId;
        if (originalId == Guid.Empty || expectedVersion == Guid.Empty || request.CorrectionId == Guid.Empty ||
            request.CorrectionId == originalId || request.CorrectionId == expectedVersion)
            throw new AccountingValidationException("Identifica el comprobante, su versión vigente y su corrección.");

        var voucherType = payable ? "Disbursement" : "CashReceipt";
        var original = await store.GetVoucherDraftAsync(user, originalId, token);
        if (original is not { Status: "Posted", PayloadVersion: 4, MainPartyId: not null } || original.VoucherTypeCode != voucherType)
            throw new AccountingConflictException("El comprobante original debe estar contabilizado en esta sede.");

        var replacement = new ConfirmManualAccountingVoucherRequest(request.CorrectionId, user.BusinessId,
            original.OccurredAt, original.ConceptCode, request.Description, request.Lines,
            MainPartyId: original.MainPartyId, PayloadVersion: 4, Reference: original.Reference,
            VoucherTypeCode: voucherType, WorkSessionId: original.WorkSessionId, CurrencyCode: original.CurrencyCode,
            ReversesDocumentId: expectedVersion,
            CorrectionReason: payable ? "Edición desde el comprobante de egreso" : "Edición desde el recibo de caja",
            PaymentRevision: new(originalId, 0));
        return await AcceptJournalAsync(user, replacement, token);
    }

    public async Task<AccountingManualDocumentAcceptance> CancelJournalVoucherAsync(
        AccountingUserIdentity user, Guid originalDocumentId, CancelManualAccountingVoucherRequest request,
        CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Read);
        Demand(user, AccountingPermissionCodes.ManualCreate);
        Demand(user, AccountingPermissionCodes.ManualSend);
        if (originalDocumentId == Guid.Empty || request.CancellationId == Guid.Empty ||
            originalDocumentId == request.CancellationId || request.OccurredAt == default)
            throw new AccountingValidationException("Selecciona un comprobante y una fecha válidos para anular.");
        var original = await store.GetVoucherDraftAsync(user, originalDocumentId, cancellationToken);
        var entry = await store.GetEntryAsync(user, originalDocumentId, cancellationToken);
        var effects = original?.FinancialEffects;
        if (original is not { Status: "Posted", VoucherTypeCode: "Accounting", PayloadVersion: 4,
                FiscalCapture: null } || original.SentAt is null || entry is null ||
            original.Row.EntryId != entry.EntryId || entry.MainPartyId is null ||
            effects is null || effects.Positions.Count != 0 || effects.Payments.Count != 0 ||
            effects.CreditApplications.Count != 0 || effects.DirectMovements.Count != 0 ||
            effects.Unapplications?.Count > 0)
            throw new AccountingConflictException("Este comprobante tiene efectos de cartera, tesorería o DIAN; requiere la anulación propia de ese tipo.");
        if (entry.Lines.Count is < 2 or > 500 || request.OccurredAt < entry.OccurredAt)
            throw new AccountingValidationException("La anulación requiere las partidas originales y una fecha no anterior al comprobante.");
        var cancellation = new ConfirmManualAccountingVoucherRequest(request.CancellationId,
            user.BusinessId, request.OccurredAt, "MANUAL_VOUCHER",
            $"Anulación de {entry.EntryNumber}", entry.Lines.Select(line =>
                new ManualVoucherLineRequest(line.AccountId, line.PartyId, line.CostCenterId,
                    line.Description, line.Credit, line.Debit)).ToArray(),
            entry.MainPartyId, Reference: entry.EntryNumber, ReversesDocumentId: originalDocumentId);
        return await ConfirmManualVoucherAsync(user, cancellation, cancellationToken);
    }

    private static void ValidateManualVoucher(AccountingUserIdentity user, ConfirmManualAccountingVoucherRequest request,
        bool requireFiscalReview = true)
    {
        var financialCorrection = request is { PayloadVersion: 4, VoucherTypeCode: "Accounting", CorrectionReason: not null,
            FinancialEffects: null, FiscalCapture: null, WorkSessionId: null };
        var paymentCorrection = request is { PayloadVersion: 4, VoucherTypeCode: "Disbursement" or "CashReceipt", CorrectionReason: not null,
            FinancialEffects: null, FiscalCapture: null, DisbursementReversal: null, ReallocatedReceiptId: null };
        if (request.ReversesDocumentId is not null && (request.ReversesDocumentId == Guid.Empty ||
            request.ReversesDocumentId == request.VoucherId || !financialCorrection && !paymentCorrection && (request.PayloadVersion is not null ||
            request.FinancialEffects is not null || request.FiscalCapture is not null || request.VoucherTypeCode is not null)))
            throw new AccountingValidationException("La anulación contable debe ser un asiento inverso sin efectos auxiliares nuevos.");
        if (request.PayloadVersion != 4 && (request.VoucherTypeCode is not null || request.WorkSessionId is not null ||
            request.CurrencyCode is not null || request.FinancialEffects is not null || request.FiscalCapture is not null ||
            request.Lines?.Any(line => line is not null && (line.ExistingPosition is not null || line.FinancialGroupId is not null ||
                line.DueDate is not null || line.PartySiteId is not null || line.PaymentEvidence is not null || line.Reference is not null || line.FinancialConceptId is not null || line.FinancialConceptTargetLineId is not null || line.Withholding is not null)) == true))
            throw new AccountingValidationException("Los vínculos y efectos financieros requieren la versión financiera del comprobante.");
        if (request.VoucherId == Guid.Empty || request.BusinessId != user.BusinessId || request.MainPartyId == Guid.Empty ||
            request.Lines is null || request.Lines.Count is < 2 or > 500)
            throw new AccountingValidationException("El comprobante manual requiere al menos dos partidas.");
        ValidateText(request.ConceptCode, 40, "Concept code");
        ValidateText(request.Description, 500, "Descripción");
        ValidateDraftReference(request.Reference);
        foreach (var line in request.Lines)
        {
            if (line is null)
                throw new AccountingValidationException("El comprobante contiene una partida vacía.");
            if(line.FinancialConceptId==Guid.Empty || line.FinancialConceptTargetLineId == Guid.Empty ||
                line.FinancialConceptTargetLineId is not null && line.FinancialConceptId is null && line.Withholding is null)
                throw new AccountingValidationException("La identidad del concepto financiero no es válida.");
            ValidateText(line.Description, 500, "Descripción de la partida");
        }
        try
        {
            if (request.PayloadVersion == 4)
                AccountingJournal.ValidateIdentifiedSourceLines(request.Lines.Select(line => line.LineId));
            else ValidateManualLineIdentities(request.PayloadVersion, request.Lines.Select(line => line.LineId));
            // Acceptance and posting use the same per-line precision, side and
            // balance rules. Keep the original request for legacy replay hashes.
            AccountingJournal.Validate(request.Lines.Select(line => new JournalLine(
                line.AccountId, line.Debit, line.Credit, line.PartyId, line.CostCenterId, line.Description,
                line.LineId, BaseAmount: line.BaseAmount)));
        }
        catch (AccountingRuleException error)
        {
            throw new AccountingValidationException(
                "Las partidas deben tener un solo lado positivo, cuadrar a cuatro decimales por partida y respetar el importe máximo contable.", error);
        }
        ValidateFiscalCapture(user, request.PayloadVersion, request.VoucherTypeCode,
            request.Lines.Select(line => line.LineId), request.FiscalCapture, requireReview: requireFiscalReview);
    }

    private static void ValidateManualLineIdentities(int? payloadVersion, IEnumerable<Guid?> source)
    {
        try { AccountingJournal.ValidateSourceLineIdentities(payloadVersion, source); }
        catch (AccountingRuleException error) { throw new AccountingValidationException("La versión del comprobante y las identidades únicas de sus partidas no son válidas.", error); }
    }
    public Task<AccountingReadinessView> GetReadinessAsync(
        AccountingUserIdentity user, DateOnly? effectiveFrom = null,
        string? openingBalanceMode = null,
        CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Read);
        return store.GetReadinessAsync(user, effectiveFrom, openingBalanceMode, cancellationToken);
    }

    public async Task<AccountingReadinessView> ActivateAsync(
        AccountingUserIdentity user, ActivateAccountingRequest request,
        CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Activate);
        if (request.EffectiveFrom == default)
            throw new AccountingValidationException("La fecha de inicio es obligatoria.");
        if (request.FunctionalCurrencyCode is not "COP")
            throw new AccountingValidationException(
                "La activación contable inicial admite COP como moneda funcional.");
        if (request.OpeningBalanceMode is not ("ZeroDeclared" or "ImportedAndApproved"))
            throw new AccountingValidationException("El modo de saldos iniciales no es válido.");
        var result = await store.ActivateAsync(user, request, cancellationToken);
        if (result.Status == AccountingActivationStatuses.Configuring &&
            request.OpeningBalanceMode == "ImportedAndApproved")
        {
            foreach (var pending in await store.ListPendingOpeningPostingsAsync(user, cancellationToken))
                await processing.RequestPostingAsync(pending.BusinessId, pending.BatchId,
                    AccountingManualDocumentTypes.OpeningBalance, cancellationToken);
            result = await store.GetReadinessAsync(user, request.EffectiveFrom,
                request.OpeningBalanceMode, cancellationToken);
        }
        return result;
    }

    public Task<AccountingOpeningBalanceView?> GetOpeningBalanceAsync(
        AccountingUserIdentity user, DateOnly effectiveOn,
        CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Read);
        if (effectiveOn == default) throw new AccountingValidationException("La fecha efectiva es obligatoria.");
        return store.GetOpeningBalanceAsync(user, effectiveOn, cancellationToken);
    }

    public Task<AccountingOpeningBalanceView> SaveOpeningBalanceAsync(
        AccountingUserIdentity user, SaveAccountingOpeningBalanceRequest request,
        CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Configure);
        if (request.BatchId == Guid.Empty || request.BusinessId != user.BusinessId || request.EffectiveOn == default)
            throw new AccountingForbiddenException("El saldo inicial no pertenece al alcance autorizado.");
        if (request.CurrencyCode is not "COP")
            throw new AccountingValidationException("El saldo inicial contable admite COP.");
        ValidateText(request.Description, 300, "Descripción");
        if (request.Lines is null || request.Lines.Count is < 1 or > 500)
            throw new AccountingValidationException("El saldo inicial requiere entre 1 y 500 partidas.");
        foreach (var line in request.Lines)
        {
            if (line.LineId == Guid.Empty || line.ExistingPosition is { } position &&
                (position.SubledgerId == Guid.Empty || position.ReversesTransactionId is not null || position.SubledgerKind is not ("Payable" or "Receivable" or "SupplierCredit" or "CustomerCredit")))
                throw new AccountingValidationException("La referencia de la obligación o la identidad de la partida no es válida.");
            if (line.NewInvoice is { } invoice && (line.ExistingPosition is not null || line.NewAdvance is not null || line.PartyId is null ||
                invoice.PartySiteId == Guid.Empty || string.IsNullOrWhiteSpace(invoice.DocumentNumber) || invoice.DocumentNumber.Length > 80 ||
                invoice.IssuedOn == default || invoice.DueOn == default || invoice.DueOn < invoice.IssuedOn || invoice.IssuedOn >= request.EffectiveOn))
                throw new AccountingValidationException("La factura inicial requiere tercero, sede, número, emisión anterior al corte y vencimiento válido; no puede vincular otra obligación al mismo tiempo.");
            if (line.NewAdvance is { } advance && (line.ExistingPosition is not null || line.NewInvoice is not null || line.PartyId is null ||
                advance.PartySiteId == Guid.Empty || string.IsNullOrWhiteSpace(advance.Reference) || advance.Reference.Length > 80 ||
                advance.IssuedOn == default || advance.IssuedOn >= request.EffectiveOn))
                throw new AccountingValidationException("El anticipo inicial requiere tercero, sede, referencia y fecha anterior al corte; no puede abrir o vincular otro saldo en la misma partida.");
            if (line.AccountId == Guid.Empty || line.Debit < 0 || line.Credit < 0 ||
                (line.Debit > 0) == (line.Credit > 0))
                throw new AccountingValidationException("Cada partida del saldo inicial requiere exactamente un débito o un crédito positivo.");
            ValidateText(line.Description, 300, "Descripción de la partida");
        }
        return store.SaveOpeningBalanceAsync(user, request, cancellationToken);
    }

    public Task<AccountingOpeningBalanceView> ApproveOpeningBalanceAsync(
        AccountingUserIdentity user, Guid batchId,
        CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Activate);
        if (batchId == Guid.Empty) throw new AccountingValidationException("El identificador del lote es obligatorio.");
        return store.ApproveOpeningBalanceAsync(user, batchId, cancellationToken);
    }

    public Task<AccountingAccountOptionPage> AccountOptionsAsync(
        AccountingUserIdentity user, AccountingAccountOptionQuery query, CancellationToken cancellationToken = default)
    {
        if (query.IncludeStructural || query.IncludeInactive || query.Category is not null)
            Demand(user, AccountingPermissionCodes.Read);
        var canRead = user.Permissions.Contains(AccountingPermissionCodes.Read) ||
            user.Permissions.Contains(AccountingPermissionCodes.ManualCreate);
        var canPickSupplierCredit = query is { FinancialFunction: "SupplierAdvance", AssetOnly: true } &&
            user.Permissions.Contains(Auraly.Contracts.Purchasing.PurchasingPermissionCodes.CreatePurchaseReturns);
        if (!canRead && !canPickSupplierCredit && !(query.ExpenseOnly && (user.Permissions.Contains(ExpensePermissionCodes.Create) || user.Permissions.Contains(ExpensePermissionCodes.Configure))) &&
            !((query.LiabilityOnly || query.AssetOnly) && user.Permissions.Contains(Auraly.Commerce.Taxation.Contracts.TaxationPermissionCodes.ManageWithholdingRules)))
            throw new AccountingForbiddenException("No tienes permiso para consultar estas cuentas.");
        if (query.Page < 1 || query.PageSize is < 1 or > 100 || query.Search?.Length > 160)
            throw new AccountingValidationException("La página o la búsqueda de cuentas no es válida.");
        if (query.PaymentType is not (null or "Cash" or "DebitCard" or "CreditCard" or "Transfer" or "Credit") ||
            query.PaymentBankId.HasValue && query.PaymentType != "Transfer" ||
            query.Category?.Length > 128 || query.FinancialFunction?.Length > 64)
            throw new AccountingValidationException("El filtro de auxiliares contables no es válido.");
        return store.AccountOptionsAsync(user, query with { Search = string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim() }, cancellationToken);
    }

    public Task<IReadOnlyList<AccountingAccountView>> ListAccountsAsync(
        AccountingUserIdentity user, CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Read);
        return store.ListAccountsAsync(user, cancellationToken);
    }

    public Task<IReadOnlyList<BankAccountView>> ListBankAccountsAsync(
        AccountingUserIdentity user, bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Read);
        return store.ListBankAccountsAsync(user, includeInactive, cancellationToken);
    }

    public Task<BankAccountOptionPage> PageBankAccountOptionsAsync(AccountingUserIdentity user,int page,int pageSize,string? search,CancellationToken cancellationToken=default)
    {
        Demand(user,AccountingPermissionCodes.Read);
        if(page<1 || pageSize is <1 or >50 || ((long)page-1)*pageSize>int.MaxValue || search?.Length>160)
            throw new AccountingValidationException("La página o búsqueda de cuentas bancarias no es válida.");
        return store.PageBankAccountOptionsAsync(user,page,pageSize,string.IsNullOrWhiteSpace(search)?null:search.Trim(),cancellationToken);
    }

    public async Task<PosAccountingSettlementConfiguration> GetPosSettlementConfigurationAsync(
        Guid tenantId, CancellationToken cancellationToken = default)
    {
        if (tenantId == Guid.Empty)
            throw new AccountingForbiddenException("El dispositivo inscrito no tiene una entidad legal asignada.");
        var enabled = await store.IsAccountingEnabledAsync(tenantId, cancellationToken);
        var accounts = enabled
            ? await store.ListActiveBankAccountsForTenantAsync(tenantId, cancellationToken)
            : [];
        return new(enabled, accounts);
    }

    public Task<BankAccountView> SaveBankAccountAsync(
        AccountingUserIdentity user, SaveBankAccountRequest request,
        CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Configure);
        if (request.BankAccountId == Guid.Empty || request.AccountingAccountId == Guid.Empty ||
            request.AccountTypeOptionId == Guid.Empty)
            throw new AccountingValidationException("La cuenta bancaria y el tipo de cuenta son obligatorios; si indicas un auxiliar, su identificador debe ser válido.");
        ValidateText(request.BankName, 120, "Banco");
        ValidateText(request.AccountNumber, 64, "Número de cuenta");
        ValidateText(request.DisplayName, 160, "Nombre para mostrar");
        return store.SaveBankAccountAsync(user, request with
        {
            BankName = request.BankName.Trim(),
            AccountNumber = request.AccountNumber.Trim(),
            DisplayName = request.DisplayName.Trim()
        }, cancellationToken);
    }

    public Task<AccountingCostCenterPage> ListCostCentersAsync(
        AccountingUserIdentity user, AccountingCostCenterQuery query, CancellationToken cancellationToken = default)
    {
        if (!user.Permissions.Contains(AccountingPermissionCodes.Read) &&
            !user.Permissions.Contains(Auraly.Commerce.Payroll.Contracts.PayrollPermissionCodes.Manage) &&
            !user.Permissions.Contains(Auraly.Commerce.Payroll.Contracts.PayrollPermissionCodes.Calculate) &&
            !user.Permissions.Contains("restaurant.attend") &&
            !user.Permissions.Contains(Auraly.Contracts.Sales.ServiceInvoicePermissionCodes.Issue) &&
            !user.Permissions.Contains(Auraly.Contracts.Purchasing.PurchasingPermissionCodes.CreateGoodsReceipts) &&
            !user.Permissions.Contains(Auraly.Contracts.Purchasing.PurchasingPermissionCodes.CreatePurchaseOrders) &&
            !user.Permissions.Contains(Auraly.Contracts.Authorization.CommercePermissionCodes.SalesCreate) &&
            !user.Permissions.Contains(AccountingPermissionCodes.ManualCreate) &&
            !user.Permissions.Contains(ExpensePermissionCodes.Create) &&
            !user.Permissions.Contains(ExpensePermissionCodes.Configure) &&
            !user.Permissions.Contains(Auraly.Contracts.Dispatching.DispatchPermissionCodes.Settle) &&
            !user.Permissions.Contains(Auraly.Contracts.Inventory.InventoryPermissionCodes.ManageReasons))
            throw new AccountingForbiddenException("No tienes permiso para consultar centros de costo.");
        if (query.Page < 1 || query.Page > 1_000_000 || query.PageSize is < 1 or > 100 ||
            query.Search?.Length > 160 || query.SortBy is not ("code" or "name") ||
            query.SortDirection is not ("asc" or "desc") || query.CostCenterId == Guid.Empty ||
            query.Ids is { Count: > 100 } || query.Ids?.Any(id => id == Guid.Empty) == true)
            throw new AccountingValidationException("Los filtros del centro de costo no son válidos.");
        return store.ListCostCentersAsync(user, query with { Search = query.Search?.Trim() }, cancellationToken);
    }

    public Task<IReadOnlyList<AccountingPeriodView>> ListPeriodsAsync(
        AccountingUserIdentity user, CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Read);
        return store.ListPeriodsAsync(user, cancellationToken);
    }

    public Task<IReadOnlyList<AccountingMappingView>> ListMappingsAsync(
        AccountingUserIdentity user, CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Read);
        return store.ListMappingsAsync(user, cancellationToken);
    }

    public Task<IReadOnlyList<AccountingCategoryDefinition>> ListCategoryDefinitionsAsync(
        AccountingUserIdentity user, CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Read);
        return store.ListCategoryDefinitionsAsync(user, cancellationToken);
    }

    public Task<AccountingDefaultsResult> EnsureDefaultsAsync(
        AccountingUserIdentity user, CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Configure);
        return store.EnsureDefaultsAsync(user, cancellationToken);
    }

    public Task<AccountingAccountView> CreateAccountAsync(AccountingUserIdentity user, CreateAccountingAccountRequest request, CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Configure);
        if (request.TenantId != user.TenantId || request.AccountId == Guid.Empty)
            throw new AccountingForbiddenException("La cuenta pertenece a otra entidad legal o no tiene identificador.");
        ValidateText(request.Code, 32, "Código de cuenta");
        ValidateText(request.Name, 200, "Nombre de cuenta");
        if (request.Semantics is { FinancialFunction: null } details)
            request = request with { Semantics = details with { FinancialFunction = "General" } };
        ValidateAccountSemantics(request.Semantics);
        var code = request.Code.Trim();
        ValidatePucCode(code, request.AccountType, request.AllowsPosting);
        return store.CreateAccountAsync(user, request with { Code = code, Name = request.Name.Trim() }, cancellationToken);
    }

    public static void ValidatePucCode(string code, string accountType, bool allowsPosting)
    {
        if (code.Any(character => !char.IsAsciiDigit(character)) ||
            code.Length is < 1 or 3 or 5 or > 32)
            throw new AccountingValidationException(
                "El código PUC debe tener 1 dígito para clase, 2 para grupo, 4 para cuenta, 6 para subcuenta o más de 6 para auxiliar.");
        if (allowsPosting && code.Length < 6)
            throw new AccountingValidationException("Las clases, grupos y cuentas son niveles de agrupación y no permiten movimientos.");
        if (accountType is not ("Asset" or "Liability" or "Equity" or "Revenue" or "Expense" or "Cost" or "ContraRevenue" or "OrderDebit" or "OrderCredit"))
            throw new AccountingValidationException("El tipo de cuenta no es válido.");
        var compatibleType = code[0] switch
        {
            '1' => accountType == "Asset",
            '2' => accountType == "Liability",
            '3' => accountType == "Equity",
            '4' => accountType is "Revenue" or "ContraRevenue",
            '5' => accountType == "Expense",
            // Expense remains valid for historical integrations and accounts.
            '6' or '7' => accountType is "Cost" or "Expense",
            '8' => accountType == "OrderDebit",
            '9' => accountType == "OrderCredit",
            _ => false
        };
        if (!compatibleType)
            throw new AccountingValidationException(
                "La naturaleza no corresponde a la clase PUC indicada por el primer dígito.");
    }

    public Task<AccountingAccountView> UpdateAccountAsync(AccountingUserIdentity user, Guid accountId,
        UpdateAccountingAccountRequest request, CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Configure);
        if (accountId == Guid.Empty)
            throw new AccountingValidationException("La cuenta es obligatoria.");
        ValidateText(request.Name, 200, "Nombre de cuenta");
        ValidateAccountSemantics(request.Semantics);
        if (request.Code is not null) ValidateText(request.Code, 32, "Código de cuenta");
        return store.UpdateAccountAsync(user, accountId, request with { Name = request.Name.Trim(), Code = request.Code?.Trim() }, cancellationToken);
    }

    private static void ValidateAccountSemantics(AccountingAccountSemantics? value)
    {
        if (value is null) return;
        if (value.BusinessId is not null)
            throw new AccountingValidationException("Las cuentas del PUC se comparten entre todas las sedes de la empresa; no admiten una sede propia.");
        if (value.FinancialFunction is not null)
            ValidateText(value.FinancialFunction, 64, "Uso del auxiliar");
        ValidateText(value.BalanceSide, 6, "Naturaleza del saldo");
        if (value.BankAccountId == Guid.Empty || value.PaymentMethodOptionId == Guid.Empty)
            throw new AccountingValidationException("Las relaciones de la cuenta deben tener identificadores válidos.");
    }

    public Task<AccountingCostCenterView> CreateCostCenterAsync(AccountingUserIdentity user, CreateCostCenterRequest request, CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Configure);
        if (request.TenantId != user.TenantId || request.CostCenterId == Guid.Empty)
            throw new AccountingForbiddenException("El centro de costo pertenece a otra empresa o no tiene identificador.");
        ValidateText(request.Code, 32, "Código del centro de costo");
        ValidateText(request.Name, 160, "Nombre del centro de costo");
        return store.CreateCostCenterAsync(user, request with { Code = request.Code.Trim(), Name = request.Name.Trim() }, cancellationToken);
    }

    public Task<AccountingCostCenterView> SetCostCenterStatusAsync(
        AccountingUserIdentity user, Guid costCenterId,
        SetAccountingCostCenterStatusRequest request,
        CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Configure);
        if (costCenterId == Guid.Empty)
            throw new AccountingValidationException("El identificador del centro de costo es obligatorio.");
        return store.SetCostCenterStatusAsync(user, costCenterId, request,
            cancellationToken);
    }

    public Task<AccountingCostCenterView> UpdateCostCenterAsync(
        AccountingUserIdentity user, Guid costCenterId, UpdateCostCenterRequest request,
        CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Configure);
        if (costCenterId == Guid.Empty)
            throw new AccountingValidationException("El identificador del centro de costo es obligatorio.");
        ValidateText(request.Code, 32, "Código del centro de costo");
        ValidateText(request.Name, 160, "Nombre del centro de costo");
        return store.UpdateCostCenterAsync(user, costCenterId,
            request with { Code = request.Code.Trim(), Name = request.Name.Trim() }, cancellationToken);
    }

    public Task<AccountingPeriodView> CreatePeriodAsync(AccountingUserIdentity user, CreateAccountingPeriodRequest request, CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.PeriodsManage);
        if (request.TenantId != user.TenantId || request.PeriodId == Guid.Empty)
            throw new AccountingForbiddenException("El periodo pertenece a otra entidad legal o no tiene identificador.");
        ValidateText(request.Name, 80, "Nombre del periodo");
        try { AccountingPeriodRules.Validate(request.StartsOn, request.EndsOn); }
        catch (AccountingRuleException exception) { throw new AccountingValidationException(exception.Message); }
        return store.CreatePeriodAsync(user, request with { Name = request.Name.Trim() }, cancellationToken);
    }

    public Task SetMappingAsync(AccountingUserIdentity user, SetAccountMappingRequest request, CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Configure);
        if (request.TenantId != user.TenantId || request.AccountId == Guid.Empty || request.BusinessId is { } businessId && businessId != user.BusinessId)
            throw new AccountingForbiddenException("La parametrización está fuera del alcance autorizado.");
        ValidateText(request.Category, 64, "Categoría contable");
        if (request.EffectiveTo < request.EffectiveFrom)
            throw new AccountingValidationException("El rango de vigencia de la parametrización no es válido.");
        return store.SetMappingAsync(user, request with { Category = request.Category.Trim() }, cancellationToken);
    }

    public Task ClosePeriodAsync(AccountingUserIdentity user, Guid periodId, CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.PeriodsManage);
        if (periodId == Guid.Empty) throw new AccountingValidationException("El identificador del periodo es obligatorio.");
        return store.ClosePeriodAsync(user, periodId, cancellationToken);
    }

    public async Task<AccountingPostingView?> RetryPostingAsync(AccountingUserIdentity user, Guid documentId, CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Retry);
        if (documentId == Guid.Empty) throw new AccountingValidationException("El identificador del documento es obligatorio.");
        var requested = await store.ReadPostingAttemptAsync(user, documentId, cancellationToken, recoverMissing: true);
        if (requested is null || requested.Posting.RetryQueued || IsCompleted(requested.Posting))
            return requested?.Posting;
        var published = await processing.RequestRetryAsync(
            user.BusinessId, documentId, requested.Posting.SourceDocumentType, requested.Count, cancellationToken);
        // A consumer can finish while the broker is confirming the send. The store marks
        // only the exact attempt the request observed and then returns the current result.
        return published
            ? await store.ConfirmPostingRetryAsync(user, requested, cancellationToken)
            : (await store.ReadPostingAttemptAsync(user, documentId, cancellationToken))?.Posting;
    }

    private static bool IsCompleted(AccountingPostingView posting) =>
        posting.Status is AccountingPostingStatuses.Posted or AccountingPostingStatuses.CommercialEffectsApplied;

    public async Task<AccountingPostingView?> GetPostingAsync(
        AccountingUserIdentity user, Guid documentId,
        CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Read);
        if (documentId == Guid.Empty)
            throw new AccountingValidationException("El identificador del documento es obligatorio.");
        return (await store.ReadPostingAttemptAsync(user, documentId, cancellationToken))?.Posting;
    }

    public Task<AccountingEntryView?> GetEntryAsync(AccountingUserIdentity user, Guid documentId, CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Read);
        if (documentId == Guid.Empty) throw new AccountingValidationException("El identificador del documento es obligatorio.");
        return store.GetEntryAsync(user, documentId, cancellationToken);
    }

    public Task<IReadOnlyList<TrialBalanceRow>> GetTrialBalanceAsync(AccountingUserIdentity user, DateOnly from, DateOnly to, CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Read);
        if (from == default || to < from) throw new AccountingValidationException("El rango de fechas del informe no es válido.");
        return store.GetTrialBalanceAsync(user, from, to, cancellationToken);
    }

    public async Task<IReadOnlyList<AccountMovementRow>> GetAccountMovementsAsync(AccountingUserIdentity user, string accountCode, DateOnly from, DateOnly to, CancellationToken cancellationToken = default, Guid? costCenterId = null)
    {
        ValidateReport(user, from, to);
        ValidateText(accountCode, 32, "Código de cuenta");
        // Preserve the pre-existing array contract while the admin consumes the
        // bounded page contract. Both adapters use the same journal query owner.
        var page = await store.GetAccountMovementsPageAsync(user,
            new(from, to, 1, int.MaxValue, CostCenterId: costCenterId, AccountRootCode: accountCode.Trim()), cancellationToken);
        return page.Items;
    }

    public Task<AccountMovementPage> GetAccountMovementsPageAsync(AccountingUserIdentity user,
        AccountMovementQuery query, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeAccountMovementQuery(user, query);
        if (query.Page < 1 || query.PageSize is < 1 or > 200 ||
            (long)(query.Page - 1) * query.PageSize > int.MaxValue)
            throw new AccountingValidationException("La paginación o fecha final del auxiliar no es válida.");
        return store.GetAccountMovementsPageAsync(user, normalized, cancellationToken);
    }

    // A bounded full report shares the journal reader with the page. The SQL
    // owner rejects an oversized snapshot before enriching movement details.
    public Task<AccountMovementPage> GetAccountMovementReportAsync(AccountingUserIdentity user,
        AccountMovementQuery query, CancellationToken cancellationToken = default)
    {
        const int maximumRows = 5000;
        var normalized = NormalizeAccountMovementQuery(user, query) with { Page = 1, PageSize = maximumRows };
        return store.GetAccountMovementsPageAsync(user, normalized, cancellationToken, maximumRows);
    }

    private static AccountMovementQuery NormalizeAccountMovementQuery(AccountingUserIdentity user, AccountMovementQuery query)
    {
        ValidateReport(user, query.From, query.To);
        var from = Normalize(query.AccountFrom);
        var to = Normalize(query.AccountTo);
        var root = Normalize(query.AccountRootCode);
        if (from?.Length > 32 || to?.Length > 32 || root?.Length > 32 ||
            from is not null && to is not null && string.CompareOrdinal(from, to) > 0 ||
            query.PartyId == Guid.Empty || query.CostCenterId == Guid.Empty)
            throw new AccountingValidationException("El rango de cuentas o los filtros del auxiliar no son válidos.");
        return query with { AccountFrom = from, AccountTo = to, AccountRootCode = root };
    }

    public Task<IReadOnlyList<AccountingJournalRow>> GetJournalAsync(
        AccountingUserIdentity user, DateOnly from, DateOnly to,
        CancellationToken cancellationToken = default)
    {
        ValidateReport(user, from, to);
        return store.GetJournalAsync(user, from, to, cancellationToken);
    }

    public Task<IReadOnlyList<GeneralLedgerRow>> GetGeneralLedgerAsync(
        AccountingUserIdentity user, DateOnly from, DateOnly to,
        CancellationToken cancellationToken = default)
    {
        ValidateReport(user, from, to);
        return store.GetGeneralLedgerAsync(user, from, to, cancellationToken);
    }

    public Task<IReadOnlyList<FinancialStatementRow>> GetBalanceSheetAsync(
        AccountingUserIdentity user, DateOnly asOf,
        CancellationToken cancellationToken = default)
    {
        Demand(user, AccountingPermissionCodes.Read);
        if (asOf == default) throw new AccountingValidationException("La fecha del informe no es válida.");
        return store.GetBalanceSheetAsync(user, asOf, cancellationToken);
    }

    public Task<IReadOnlyList<FinancialStatementRow>> GetIncomeStatementAsync(
        AccountingUserIdentity user, DateOnly from, DateOnly to,
        CancellationToken cancellationToken = default)
    {
        ValidateReport(user, from, to);
        return store.GetIncomeStatementAsync(user, from, to, cancellationToken);
    }

    public Task<IReadOnlyList<AccountingExceptionRow>> GetExceptionsAsync(
        AccountingUserIdentity user, DateOnly from, DateOnly to,
        CancellationToken cancellationToken = default)
    {
        ValidateReport(user, from, to);
        return store.GetExceptionsAsync(user, from, to, cancellationToken);
    }

    public Task<AccountingDocumentPage> ListDocumentsAsync(
        AccountingUserIdentity user, DateOnly from, DateOnly to, string? documentType,
        string? status, string? search, int page, int pageSize,
        CancellationToken cancellationToken = default, Guid? partyId = null, string? voucherTypeCode = null,Guid? financialConceptId=null, int dateRangeVersion=1)
    {
        ValidateReport(user, from, to);
        ValidateTraceabilityCalendar(dateRangeVersion, to);
        if (page < 1 || pageSize is < 1 or > 100)
            throw new AccountingValidationException("La paginación de documentos contables no es válida.");
        return store.ListDocumentsAsync(user, from, to, Normalize(documentType),
            Normalize(status), Normalize(search), page, pageSize, cancellationToken, partyId, Normalize(voucherTypeCode),financialConceptId,dateRangeVersion);
    }

    public Task<FinancialTraceabilityLinePage> ListFinancialTraceabilityLinesAsync(
        AccountingUserIdentity user, DateOnly from, DateOnly to, string? documentType,
        string? status, string? search, int page, int pageSize,
        CancellationToken cancellationToken = default, Guid? partyId = null, string? voucherTypeCode = null,Guid? financialConceptId=null, int dateRangeVersion=1)
    {
        ValidateReport(user, from, to);
        ValidateTraceabilityCalendar(dateRangeVersion, to);
        if (page < 1 || pageSize is < 1 or > 500)
            throw new AccountingValidationException("La paginación de la trazabilidad financiera no es válida.");
        return store.ListFinancialTraceabilityLinesAsync(user, from, to, Normalize(documentType),
            Normalize(status), Normalize(search), page, pageSize, cancellationToken, partyId, Normalize(voucherTypeCode),financialConceptId,dateRangeVersion);
    }

    private static void ValidateTraceabilityCalendar(int version, DateOnly to)
    {
        if (version is not (1 or 2))
            throw new AccountingValidationException("La versión del calendario de consulta no es válida.");
        if (version == 2 && to == DateOnly.MaxValue)
            throw new AccountingValidationException("La fecha final debe permitir calcular el límite del día siguiente.");
    }

    private static void ValidateReport(AccountingUserIdentity user, DateOnly from, DateOnly to)
    {
        Demand(user, AccountingPermissionCodes.Read);
        if (from == default || to < from)
            throw new AccountingValidationException("El rango de fechas del informe no es válido.");
    }

    private static void Demand(AccountingUserIdentity user, string permission)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!user.Permissions.Contains(permission)) throw new AccountingForbiddenException($"Se requiere el permiso '{permission}'.");
    }

    private static void ValidateText(string value, int maximum, string label)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim().Length > maximum)
            throw new AccountingValidationException($"{label} es obligatorio y admite máximo {maximum} caracteres.");
    }

    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed class AccountingForbiddenException(string message) : Exception(message);
public sealed class AccountingValidationException : Exception
{
    public AccountingValidationException(string message) : base(message) { }
    public AccountingValidationException(string message, Exception innerException) : base(message, innerException) { }
}
public sealed class AccountingConflictException(string message) : Exception(message);
