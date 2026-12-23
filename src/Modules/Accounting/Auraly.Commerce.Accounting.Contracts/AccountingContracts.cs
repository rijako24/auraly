using System.Text.Json.Serialization;

namespace Auraly.Commerce.Accounting.Contracts;

public static class AccountingPermissionCodes
{
    public const string Read = "accounting.read";
    public const string Configure = "accounting.configure";
    public const string PeriodsManage = "accounting.periods.manage";
    public const string Retry = "accounting.postings.retry";
    public const string Activate = "accounting.activate";
    public const string ManualCreate = "accounting.manual.create";
    public const string ManualSend = "accounting.manual.send";
    public const string CorrectJournalVoucher = "accounting.manual.correct-journal";
    public const string BankReconciliationRead = "accounting.bank-reconciliation.read";
    public const string BankReconciliationManage = "accounting.bank-reconciliation.manage";
    public const string BankReconciliationClose = "accounting.bank-reconciliation.close";
}

public static class AccountingCategories
{
    public const string Cash = "Cash";
    public const string Bank = "Bank";
    public const string DebitCardClearing = "DebitCardClearing";
    public const string CreditCardClearing = "CreditCardClearing";
    public const string SupplierDebitCard = "SupplierDebitCard";
    public const string SupplierCreditCard = "SupplierCreditCard";
    public const string TransferClearing = "TransferClearing";
    public const string CardClearing = "CardClearing";
    public const string CashClosureDifferencesPending = "CashClosureDifferencesPending";
    public const string RestaurantTipsPayable = "RestaurantTipsPayable";
    public const string AccountsReceivable = "AccountsReceivable";
    public const string SalesRevenue = "SalesRevenue";
    public const string ServiceRevenue = "ServiceRevenue";
    public const string RoundingGain = "RoundingGain";
    public const string RoundingLoss = "RoundingLoss";
    public const string SalesReturns = "SalesReturns";
    public const string OutputVat = "OutputVat";
    public const string Inventory = "Inventory";
    public const string CostOfGoodsSold = "CostOfGoodsSold";
    public const string CustomerCreditsPayable = "CustomerCreditsPayable";
    public const string AccountsPayable = "AccountsPayable";
    public const string SupplierCreditsReceivable = "SupplierCreditsReceivable";
    public const string InputVat = "InputVat";
    public const string PurchasesExpense = "PurchasesExpense";
    public const string PurchaseFreightExpense = "PurchaseFreightExpense";
    public const string PurchaseInsuranceExpense = "PurchaseInsuranceExpense";
    public const string CustomsExpense = "CustomsExpense";
    public const string PurchaseHandlingExpense = "PurchaseHandlingExpense";
    public const string OtherPurchaseDirectExpense = "OtherPurchaseDirectExpense";
    public const string WithholdingIncomeTaxPayable = "WithholdingIncomeTaxPayable";
    public const string WithholdingVatPayable = "WithholdingVatPayable";
    public const string WithholdingIcaPayable = "WithholdingIcaPayable";
    public const string WithholdingIncomeTaxReceivable = "WithholdingIncomeTaxReceivable";
    public const string WithholdingVatReceivable = "WithholdingVatReceivable";
    public const string WithholdingIcaReceivable = "WithholdingIcaReceivable";
    public const string OtherIncome = "OtherIncome";
    public const string SupplierFinancialDiscountEarned = "SupplierFinancialDiscountEarned";
    public const string SupplierFinancialDiscountLost = "SupplierFinancialDiscountLost";
    public const string OwnerContributions = "OwnerContributions";
    public const string OperatingExpense = "OperatingExpense";
    public const string OtherExpense = "OtherExpense";
    public const string CashOverageIncome = "CashOverageIncome";
    public const string CashShortageExpense = "CashShortageExpense";
    public const string EmployeeShortagesReceivable = "EmployeeShortagesReceivable";
    public const string DispatchCashOverageIncome = "DispatchCashOverageIncome";
    public const string DispatchCashShortageExpense = "DispatchCashShortageExpense";
    public const string InventoryDifferences = "InventoryDifferences";
    public const string PurchaseReturnValuationDifference = "PurchaseReturnValuationDifference";
    public const string SupplierCommercialDiscount = "SupplierCommercialDiscount";
    public const string DamagedInventoryExpense = "DamagedInventoryExpense";
    public const string ConversionLossExpense = "ConversionLossExpense";
    public const string TransferLossExpense = "TransferLossExpense";

}

public static class AccountingPostingStatuses
{
    public const string Pending = "Pending";
    public const string PendingConfiguration = "AccountingPendingConfiguration";
    public const string CommercialEffectsApplied = "CommercialEffectsApplied";
    public const string Posted = "Posted";
}

public sealed record AccountingUserIdentity(
    Guid UserId,
    Guid TenantId,
    Guid BusinessId,
    IReadOnlySet<string> Permissions);

public sealed record CreateAccountingAccountRequest(
    Guid AccountId,
    Guid TenantId,
    string Code,
    string Name,
    string AccountType,
    bool AllowsPosting,
    bool RequiresParty,
    AccountingAccountSemantics? Semantics = null);

public sealed record AccountingAccountView(
    Guid AccountId,
    string Code,
    string Name,
    string AccountType,
    bool AllowsPosting,
    bool RequiresParty,
    bool IsActive,
    string Level,
    string? RowVersion = null,
    AccountingAccountSemantics? Semantics = null,
    bool ConfigurationLocked = false);

public sealed record UpdateAccountingAccountRequest(string Name, bool RequiresParty, string RowVersion,
    AccountingAccountSemantics? Semantics = null, string? Code = null);

public sealed record SaveBankAccountRequest(
    Guid BankAccountId,
    Guid? AccountingAccountId,
    Guid AccountTypeOptionId,
    string BankName,
    string AccountNumber,
    string DisplayName,
    bool IsPrimary,
    bool IsActive,
    string? RowVersion);

public sealed record BankAccountOption(Guid BankAccountId,string DisplayName,string BankName,string AccountNumber,bool IsActive);
public sealed record BankAccountOptionPage(IReadOnlyList<BankAccountOption> Items,int Page,int PageSize,int TotalCount,int TotalPages);

public sealed record BankAccountView(
    Guid BankAccountId,
    Guid? AccountingAccountId,
    string? AccountingAccountCode,
    string? AccountingAccountName,
    Guid AccountTypeOptionId,
    string AccountTypeCode,
    string AccountTypeName,
    string BankName,
    string AccountNumber,
    string DisplayName,
    string CurrencyCode,
    bool IsPrimary,
    bool IsActive,
    string RowVersion,
    int AuxiliaryCount = 0);

public static class BankReconciliationStatuses
{
    public const string Preparation = "Preparation";
    public const string Closed = "Closed";
    public const string Reopened = "Reopened";
}

public sealed record BankStatementLineImport(
    int LineNumber, DateOnly TransactionDate, string Description,
    string? Reference, decimal Amount, decimal? Balance);

public sealed record ImportBankReconciliationRequest(
    Guid ReconciliationId, Guid BankAccountId, DateOnly PeriodFrom, DateOnly PeriodTo,
    decimal OpeningBalance, decimal ClosingBalance, string FileName,
    string FileSha256, string OriginalFileBase64,
    IReadOnlyList<BankStatementLineImport> Lines);

public sealed record BankReconciliationQuery(
    int Page = 1, int PageSize = 20, Guid? BankAccountId = null,
    string? Search = null, string SortBy = "periodTo", string SortDirection = "desc");

public sealed record BankReconciliationPage(
    IReadOnlyList<BankReconciliationSummaryView> Items, int Page, int PageSize, int TotalCount);

public sealed record BankReconciliationDetailQuery(
    int StatementPage = 1, int BookPage = 1, int AllocationPage = 1, int EventPage = 1,
    int PageSize = 50, string? StatementSearch = null, string? BookSearch = null);

public sealed record BankReconciliationPaging(
    BankReconciliationDetailQuery Query, int StatementCount, int BookCount,
    int AllocationCount, int EventCount, int UnmatchedBookCount);

public sealed record BankReconciliationSummaryView(
    Guid ReconciliationId, Guid BankAccountId, string BankDisplayName,
    string? AccountingAccountCode, string? AccountingAccountName,
    DateOnly PeriodFrom, DateOnly PeriodTo, decimal OpeningBalance,
    decimal ClosingBalance, string FileName, string FileSha256, string Status,
    int StatementLineCount, int MatchedLineCount, decimal StatementMovementTotal,
    decimal BookMovementTotal, decimal Difference, bool RequiresReview, string RowVersion,
    DateTimeOffset UpdatedAt);

public sealed record BankStatementLineView(
    Guid StatementLineId, int LineNumber, DateOnly TransactionDate,
    string Description, string? Reference, decimal Amount, decimal? Balance,
    decimal AllocatedAmount, bool IsMatched);

public sealed record BankBookLineView(
    Guid EntryId, int EntryLineNumber, string EntryNumber, DateTimeOffset OccurredAt,
    Guid BusinessId, string BusinessName, string SourceDocumentType, Guid SourceDocumentId, string Description,
    decimal Amount, decimal AllocatedAmount, decimal AvailableAmount);

public sealed record BankReconciliationAllocationView(
    Guid MatchId, Guid StatementLineId, Guid EntryId, int EntryLineNumber,
    decimal Amount, DateTimeOffset CreatedAt);

public sealed record BankReconciliationStatusEventView(
    Guid StatusEventId, string Status, string? Reason, Guid ActorUserId,
    string ActorName, DateTimeOffset OccurredAt, decimal? StatementClosingBalance,
    decimal? BookClosingBalance, DateTimeOffset? AccountingCutoffPostedAt);

public sealed record BankReconciliationDetailView(
    BankReconciliationSummaryView Summary,
    IReadOnlyList<BankStatementLineView> StatementLines,
    IReadOnlyList<BankBookLineView> BookLines,
    IReadOnlyList<BankReconciliationAllocationView> Allocations,
    IReadOnlyList<BankReconciliationStatusEventView> StatusEvents,
    BankReconciliationPaging Paging);

public sealed record CreateBankReconciliationAllocationRequest(
    Guid MatchId, Guid StatementLineId, Guid EntryId,
    int EntryLineNumber, decimal Amount, string RowVersion);

public sealed record ReverseBankReconciliationAllocationRequest(
    string Reason, string RowVersion);

public sealed record ChangeBankReconciliationStatusRequest(
    string RowVersion, string? Reason = null);

public sealed record CreateCostCenterRequest(
    Guid CostCenterId,
    Guid TenantId,
    string Code,
    string Name);

public sealed record AccountingCostCenterView(
    Guid CostCenterId,
    Guid TenantId,
    string Code,
    string Name,
    bool IsActive,
    string RowVersion = "");

public sealed record AccountingCostCenterQuery(
    string? Search = null, bool? IsActive = null,
    Guid? CostCenterId = null, int Page = 1, int PageSize = 50,
    string SortBy = "code", string SortDirection = "asc", IReadOnlyList<Guid>? Ids = null);

public sealed record AccountingCostCenterPage(
    IReadOnlyList<AccountingCostCenterView> Items, int Page, int PageSize, int TotalCount)
{
    public int TotalPages => (int)Math.Ceiling((double)TotalCount / PageSize);
}

public sealed record UpdateCostCenterRequest(
    string Code, string Name, bool IsActive, string RowVersion);

public sealed record SetAccountingCostCenterStatusRequest(bool IsActive, string? RowVersion = null);

public sealed record CreateAccountingPeriodRequest(
    Guid PeriodId,
    Guid TenantId,
    DateOnly StartsOn,
    DateOnly EndsOn,
    string Name);

public sealed record AccountingPeriodView(
    Guid PeriodId,
    DateOnly StartsOn,
    DateOnly EndsOn,
    string Name,
    string Status);

public sealed record SetAccountMappingRequest(
    Guid TenantId,
    Guid? BusinessId,
    string Category,
    Guid AccountId,
    DateOnly EffectiveFrom,
    DateOnly? EffectiveTo);
public sealed record AccountingMappingView(
    Guid MappingId,
    Guid TenantId,
    Guid? BusinessId,
    string Category,
    Guid AccountId,
    DateOnly EffectiveFrom,
    DateOnly? EffectiveTo,
    string? AccountCode = null,
    string? AccountName = null);

public sealed record AccountingDefaultsResult(
    int AccountCount,
    int MappingCount,
    bool HasActiveCostCenter,
    bool HasOpenPeriod,
    bool IsReady);

public static class AccountingActivationStatuses
{
    public const string Disabled = "Disabled";
    public const string Configuring = "Configuring";
    public const string Ready = "Ready";
}

public sealed record ActivateAccountingRequest(
    DateOnly EffectiveFrom,
    string FunctionalCurrencyCode,
    string OpeningBalanceMode);

public sealed record AccountingReadinessView(
    string Status,
    string FunctionalCurrencyCode,
    DateOnly? EffectiveFrom,
    string? OpeningBalanceMode,
    DateTimeOffset? ActivatedAt,
    IReadOnlyList<string> BlockingIssues,
    bool CanEditOpeningBalances);

public sealed record PosAccountingSettlementConfiguration(
    bool IsAccountingEnabled,
    IReadOnlyList<BankAccountView> BankAccounts,
    Auraly.Contracts.Catalog.PaymentMethodCatalogSnapshot? PaymentMethods = null);

public static class AccountingOpeningBalanceStatuses
{
    public const string Draft = "Draft";
    public const string Approved = "Approved";
    public const string Posted = "Posted";
}

public sealed record AccountingOpeningBalanceLineRequest(
    Guid AccountId, Guid? PartyId, Guid? CostCenterId, string Description,
    decimal Debit, decimal Credit,
    Guid? LineId = null, AccountingOpeningPositionReference? ExistingPosition = null,
    AccountingOpeningInvoice? NewInvoice = null, AccountingOpeningAdvance? NewAdvance = null);

public sealed record AccountingOpeningInvoice(string DocumentNumber, DateOnly IssuedOn,
    DateOnly DueOn, Guid PartySiteId);

public sealed record AccountingOpeningAdvance(string Reference, DateOnly IssuedOn, Guid PartySiteId);

public sealed record AccountingOpeningAdvancePosting(Guid PositionId, Guid TransactionId,
    string SubledgerKind, Guid CounterpartyRoleId, Guid PartySiteId, string Reference,
    DateTimeOffset IssuedAt);

// Acceptance generates these effect identities once. They are not another
// configuration snapshot or an independently writable portfolio operation.
public sealed record AccountingOpeningInvoicePosting(Guid PositionId, Guid TransactionId,
    string SubledgerKind, Guid CounterpartyRoleId, Guid PartySiteId, string DocumentNumber,
    DateTimeOffset IssuedAt, DateTimeOffset DueDate);

public sealed record AccountingOpeningPositionReference(string SubledgerKind, Guid SubledgerId,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? ReversesTransactionId = null);

public sealed record SaveAccountingOpeningBalanceRequest(
    Guid BatchId, Guid BusinessId, DateOnly EffectiveOn, string CurrencyCode,
    string Description, string? RowVersion,
    IReadOnlyList<AccountingOpeningBalanceLineRequest> Lines);

public sealed record AccountingOpeningBalanceLineView(
    int LineNumber, Guid AccountId, Guid? PartyId, Guid? CostCenterId,
    string Description, decimal Debit, decimal Credit,
    Guid? LineId = null, AccountingOpeningPositionReference? ExistingPosition = null,
    string? ExistingPositionDocumentNumber = null, AccountingOpeningInvoice? NewInvoice = null,
    string? NewInvoicePartySiteName = null, string? PartyName = null, string? PartyIdentification = null,
    AccountingOpeningAdvance? NewAdvance = null, string? NewAdvancePartySiteName = null);

// Version 3 links existing debts; version 4 carries initial invoices; version 5
// also opens or links advances. Accepted historical payloads remain unchanged.
// Older workers reject these contracts instead of silently dropping their effects.
public sealed record AccountingReconciledOpeningPayload(
    Guid VoucherId, Guid BusinessId, DateTimeOffset OccurredAt, string ConceptCode,
    string Description, IReadOnlyList<AccountingReconciledOpeningLine> Lines, int PayloadVersion = 3,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    bool? HistoricalCatchup = null);

public sealed record AccountingReconciledOpeningLine(
    int LineNumber, Guid AccountId, Guid? PartyId, Guid? CostCenterId,
    string Description, decimal Debit, decimal Credit, Guid? LineId,
    AccountingOpeningPositionReference? ExistingPosition,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    AccountingOpeningInvoicePosting? NewInvoice = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    AccountingOpeningAdvancePosting? NewAdvance = null);

public sealed record AccountingOpeningBalanceView(
    Guid BatchId, Guid BusinessId, DateOnly EffectiveOn, string CurrencyCode,
    string Description, string Status, decimal DebitTotal, decimal CreditTotal,
    string RowVersion, DateTimeOffset UpdatedAt, DateTimeOffset? ApprovedAt,
    DateTimeOffset? PostedAt, IReadOnlyList<AccountingOpeningBalanceLineView> Lines);

public sealed record AccountingOpeningBalancePosting(
    Guid BatchId, Guid BusinessId);

public static class AccountingManualDocumentTypes
{
    public const string AccountAdjustment = "AccountAdjustment";
    public const string ManualVoucher = "ManualAccountingVoucher";
    public const string OpeningBalance = "AccountingOpeningBalance";
}

public static class AccountingSubledgerKinds
{
    public const string Receivable = "Receivable";
    public const string Payable = "Payable";
    public const string SupplierCredit = "SupplierCredit";
    public const string CustomerCredit = "CustomerCredit";
}

public static class AccountingAdjustmentDirections
{
    public const string Increase = "Increase";
    public const string Decrease = "Decrease";
}

public sealed record ConfirmAccountAdjustmentRequest(
    Guid AdjustmentId, Guid BusinessId, string SubledgerKind, Guid SubledgerId,
    string Direction, decimal Amount, Guid CounterpartAccountId,
    Guid? CostCenterId, DateTimeOffset OccurredAt, string ConceptCode,
    string Description,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Reference = null);

public sealed record ManualVoucherLineRequest(
    Guid AccountId, Guid? PartyId, Guid? CostCenterId, string Description,
    decimal Debit, decimal Credit,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? LineId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    decimal? BaseAmount = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    AccountingOpeningPositionReference? ExistingPosition = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? FinancialGroupId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    DateTimeOffset? DueDate = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? PartySiteId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    VoucherPaymentEvidence? PaymentEvidence = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Reference = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    bool? FinancialDiscountEarned = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? FinancialConceptId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? FinancialConceptTargetLineId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Auraly.Commerce.Taxation.Contracts.WithholdingAdjustmentRequest? Withholding = null);

public sealed record ConfirmManualAccountingVoucherRequest(
    Guid VoucherId, Guid BusinessId, DateTimeOffset OccurredAt,
    string ConceptCode, string Description,
    IReadOnlyList<ManualVoucherLineRequest> Lines,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? MainPartyId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? PayloadVersion = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Reference = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? VoucherTypeCode = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? WorkSessionId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? CurrencyCode = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    VoucherFinancialEffects? FinancialEffects = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    VoucherFiscalCapture? FiscalCapture = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? ReversesDocumentId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? CorrectionReason = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? ReallocatedReceiptId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    DisbursementReversal? DisbursementReversal = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    VoucherPaymentRevision? PaymentRevision = null);

public sealed record DisbursementReversal(int LineCount, IReadOnlyList<VoucherFinancialPositionEffect> Adjustments);
public sealed record VoucherPaymentRevision(Guid RootDocumentId, int Number,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    int? ReversedLineCount = null);

public sealed record CancelManualAccountingVoucherRequest(Guid CancellationId, DateTimeOffset OccurredAt);

public sealed record CorrectJournalVoucherRequest(
    Guid CorrectionId, DateTimeOffset OccurredAt, string Reason, string Description,
    IReadOnlyList<JournalCorrectionLine> Lines, Guid? ExpectedVersionId = null);

public sealed record CorrectVoucherPaymentRequest(Guid CorrectionId, string Description,
    IReadOnlyList<ManualVoucherLineRequest> Lines, Guid? ExpectedVersionId = null);

public sealed record JournalCorrectionLine(
    Guid AccountId, Guid? PartyId, Guid? CostCenterId, string Description,
    decimal Debit, decimal Credit, decimal? BaseAmount, Guid? LineId = null,
    DateTimeOffset? DueDate = null, string? Reference = null, Guid? PartySiteId = null,
    Guid? FinancialGroupId = null, VoucherPaymentEvidence? PaymentEvidence = null);

public sealed record ReceiptAllocationCorrectionRequest(Guid CorrectionId, DateTimeOffset OccurredAt,
    string Reason, Guid CostCenterId, IReadOnlyList<ReceiptCorrectionAllocation> Allocations, Guid? ExpectedVersionId = null);

public sealed record ReceiptCorrectionAllocation(Guid LineId, Guid ReceivableId, Guid AccountId, decimal Amount);

public sealed record ReceiptCorrectionCapture(Guid PartyId, string PartyName, string DocumentNumber, decimal Amount,
    IReadOnlyList<ReceiptOriginalApplication> Applications, DateTimeOffset PaidAt, Guid CostCenterId,
    string? CostCenterName, Guid OriginDocumentId, VoucherDraftPreparation Preparation, Guid? VersionId = null);

public sealed record ReceiptOriginalApplication(Guid ReceivableId, string DocumentNumber, decimal Amount);

public sealed record AccountingManualDocumentAcceptance(
    Guid DocumentId, string DocumentType, string Status, bool IsDuplicate);

public sealed record AccountingCategoryDefinition(
    string Category,
    string DisplayName,
    string AccountType,
    bool IsRequired,
    int DisplayOrder);

public sealed record AccountingEntryLineView(
    int LineNumber,
    string AccountCode,
    string AccountName,
    decimal Debit,
    decimal Credit,
    Guid? PartyId,
    string? PartyIdentification,
    string? PartyName,
    Guid? CostCenterId,
    string? CostCenterCode,
    string? CostCenterName,
    string Description,
    Guid AccountId = default, Guid? SourceLineId = null, decimal? BaseAmount = null);

public sealed record AccountingEntryView(
    Guid EntryId,
    string EntryNumber,
    Guid SourceDocumentId,
    string SourceDocumentType,
    DateTimeOffset OccurredAt,
    DateTimeOffset PostedAt,
    string Description,
    decimal DebitTotal,
    decimal CreditTotal,
    IReadOnlyList<AccountingEntryLineView> Lines,
    Guid? MainPartyId = null);

public sealed record TrialBalanceRow(
    string AccountCode,
    string AccountName,
    string Level,
    decimal OpeningDebit,
    decimal OpeningCredit,
    decimal Debit,
    decimal Credit,
    decimal ClosingDebit,
    decimal ClosingCredit,
    bool HasOwnAndDescendantMovements = false);

public sealed record AccountMovementRow(
    Guid EntryId,
    string EntryNumber,
    Guid SourceDocumentId,
    string SourceDocumentType,
    DateTimeOffset OccurredAt,
    string Description,
    decimal Debit,
    decimal Credit,
    decimal Balance,
    int LineNumber = 0, Guid? CostCenterId = null,
    string? CostCenterCode = null, string? CostCenterName = null,
    string? AccountCode = null, string? AccountName = null,
    Guid? PartyId = null, string? PartyIdentification = null, string? PartyName = null,
    string? SourceDocumentNumber = null, string? Reference = null, decimal? BaseAmount = null);

public sealed record AccountMovementQuery(
    DateOnly From, DateOnly To, int Page = 1, int PageSize = 50,
    string? AccountFrom = null, string? AccountTo = null,
    Guid? PartyId = null, Guid? CostCenterId = null, string? AccountRootCode = null);

public sealed record AccountMovementTotal(
    string AccountCode, string AccountName, decimal OpeningBalance,
    decimal Debit, decimal Credit, decimal ClosingBalance, int MovementCount,
    decimal? BaseAmount = null);

public sealed record AccountMovementPage(
    IReadOnlyList<AccountMovementRow> Items, IReadOnlyList<AccountMovementTotal> Accounts,
    int Page, int PageSize, int TotalCount)
{
    public int TotalPages => TotalCount == 0 ? 0 : (int)Math.Ceiling(TotalCount / (decimal)PageSize);
}

public sealed record AccountingJournalRow(
    Guid EntryId, string EntryNumber, DateTimeOffset OccurredAt,
    Guid SourceDocumentId, string SourceDocumentType, int LineNumber,
    string AccountCode, string AccountName, Guid? PartyId, Guid? CostCenterId,
    string? CostCenterCode, string? CostCenterName,
    string Description, decimal Debit, decimal Credit);

public sealed record GeneralLedgerRow(
    string AccountCode, string AccountName, string AccountType,
    decimal OpeningBalance, decimal Debit, decimal Credit, decimal ClosingBalance);

public sealed record FinancialStatementRow(
    string Section, string AccountCode, string AccountName, decimal Amount);

public sealed record AccountingExceptionRow(
    Guid SourceDocumentId, string SourceDocumentType, DateTimeOffset OccurredAt,
    string Status, string? ErrorCode, string? ErrorMessage);

public sealed record AccountingDocumentRow(
    Guid SourceDocumentId, string SourceDocumentType, string? SourceDocumentNumber,
    DateTimeOffset OccurredAt, string Status, int AttemptCount,
    string? ErrorCode, string? ErrorMessage, Guid? EntryId, string? EntryNumber,
    decimal? DebitTotal, decimal? CreditTotal, DateTimeOffset? PostedAt,
    string? FiscalDocumentType, string? DianNumber, string? UniqueCodeType,
    string? UniqueCode, string? FiscalStatus, bool HasManualDraft = false,
    Guid? MainPartyId = null, string? MainPartyName = null, string? MainPartyIdentification = null,
    Guid? ReversalDocumentId = null, string? ReversalStatus = null,string? VoucherTypeCode = null,
    string? FiscalErrorMessage = null,
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool AccountingRetryQueued = false,
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool ReversalIsCorrection = false);

public sealed record AccountingDocumentPage(
    IReadOnlyList<AccountingDocumentRow> Items, int Page, int PageSize, int TotalCount)
{
    public int TotalPages => TotalCount == 0 ? 0 :
        (int)Math.Ceiling(TotalCount / (decimal)PageSize);
}

public sealed record FinancialTraceabilityLineRow(
    Guid SourceDocumentId, string SourceDocumentType, string? SourceDocumentNumber,
    DateTimeOffset OccurredAt, string Status, string? ErrorMessage,
    string? EntryNumber, DateTimeOffset? PostedAt,
    string? FiscalDocumentType, string? DianNumber, string? FiscalStatus,
    int? LineNumber, string? AccountCode, string? AccountName,
    string? PartyIdentification, string? PartyName,
    string? CostCenterCode, string? CostCenterName, string? Description,
    decimal? Debit, decimal? Credit);

public sealed record FinancialTraceabilityLinePage(
    IReadOnlyList<FinancialTraceabilityLineRow> Items, int Page, int PageSize, int TotalCount)
{
    public int TotalPages => TotalCount == 0 ? 0 :
        (int)Math.Ceiling(TotalCount / (decimal)PageSize);
}

public sealed record AccountingPostingView(
    Guid SourceDocumentId,
    string SourceDocumentType,
    string Status,
    string? ErrorCode,
    string? ErrorMessage,
    Guid? EntryId,
    [property: System.Text.Json.Serialization.JsonIgnore(
        Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool RetryQueued = false);

public sealed record AccountingAccountOptionQuery(int Page, int PageSize, string? Search, bool ExpenseOnly = false, Guid? AccountId = null,
    bool IncludeStructural = false, bool IncludeInactive = false, bool LiabilityOnly = false,
    string? PaymentType = null, Guid? PaymentBankId = null, bool AssetOnly = false,
    string? Category = null, string? FinancialFunction = null);
public sealed record AccountingAccountOptionPage(IReadOnlyList<AccountingAccountView> Items, int Page, int PageSize, int TotalCount)
{
    public int TotalPages => (int)Math.Ceiling(TotalCount / (decimal)PageSize);
}
