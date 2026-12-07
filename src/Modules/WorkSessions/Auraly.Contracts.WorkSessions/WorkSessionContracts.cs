using System.Text.Json;
using System.Text.Json.Serialization;
using Auraly.BuildingBlocks.Domain.Documents;

namespace Auraly.Contracts.WorkSessions;

public static class WorkSessionPermissionCodes
{
    public const string Read = "work-sessions.read";
    public const string Close = "work-sessions.close";
    public const string CloseWithPausedSales = "work-sessions.close-with-paused-sales";
    public const string ManageCash = "work-sessions.cash.manage";
    public const string OpenCashDrawer = "work-sessions.cash.drawer.open";
    public const string ConfigureCashReasons = "work-sessions.cash-reasons.configure";
    public const string ReadCashDifferences = "work-sessions.differences.read";
    public const string ReconcileClosures = "work-sessions.closures.reconcile";
}

public static class WorkSessionAccountingDocumentTypes
{
    public const string CashDifference = "WorkSessionCashDifference";
    public const string ClosureReconciliation = "WorkSessionClosureReconciliation";
}

public sealed record WorkSessionIdentity(
    Guid UserId,
    Guid TenantId,
    IReadOnlySet<string> Permissions,
    Guid? BusinessId = null);

public sealed record OpenWorkSessionRequest(
    Guid BusinessId,
    Guid? WarehouseId = null,
    Guid? DeviceId = null,
    decimal OpeningCash = 0);

public sealed record RegisterDeviceWorkSessionRequest(
    Guid UserId,
    Guid WorkSessionId,
    Guid BusinessId,
    DateTimeOffset OpenedAt);

public sealed record DeviceWorkSessionSnapshot(Guid WorkSessionId, Guid UserId, DateTimeOffset OpenedAt);

public sealed record CloseWorkSessionRequest(
    decimal? CountedCash,
    string? Note,
    Guid? ClosedByUserId = null,
    IReadOnlyList<WorkSessionPaymentCount>? PaymentCounts = null,
    [property: JsonIgnore] int ReceiptTemplateVersion = 1);

public sealed record WorkSessionPaymentCount(
    string PaymentMethodCode,
    decimal CountedAmount);

public sealed record DeviceCloseWorkSessionRequest(
    Guid UserId,
    Guid WorkSessionId,
    decimal? CountedCash,
    string? Note,
    Guid AuthorizedByUserId,
    IReadOnlyList<WorkSessionPaymentCount>? PaymentCounts = null,
    bool AuthorizedToCloseWithPausedSales = false);

public sealed record WorkSessionView(
    Guid WorkSessionId,
    Guid BusinessId,
    string BusinessName,
    Guid? WarehouseId,
    string? WarehouseName,
    Guid UserId,
    string UserName,
    Guid? DeviceId,
    DateTimeOffset OpenedAt,
    DateTimeOffset LastActivityAt,
    string Status,
    Guid TenantId);

public sealed record WorkSessionPaymentTotal(
    string PaymentMethodCode,
    decimal SalesAmount,
    decimal RefundAmount,
    decimal OtherAmount,
    decimal NetAmount,
    decimal? CountedAmount = null,
    decimal? Difference = null,
    bool RequiresCount = false,
    decimal CashEntryAmount = 0,
    decimal CashExitAmount = 0,
    decimal ReceivableAmount = 0,
    decimal PayableAmount = 0,
    decimal? ReconciledDifference = null);

public sealed record WorkSessionCreditSale(
    string CustomerName,
    string DocumentNumber,
    decimal Amount);

public sealed record WorkSessionPortfolioApplication(string DocumentNumber,decimal Amount);
public sealed record WorkSessionPortfolioPayment(Guid PaymentId,string PaymentDocumentNumber,
    string PartyName,decimal TotalAmount,DateTimeOffset PaidAt,
    IReadOnlyList<WorkSessionPortfolioApplication> Applications);

public sealed record WorkSessionCashMovementDetail(
    Guid DocumentId,
    string Direction,
    string DocumentNumber,
    string ReasonName,
    decimal Amount,
    DateTimeOffset OccurredAt,
    string ResponsibleName,
    string? Reference = null,
    string? Notes = null,
    Guid? WorkSessionMovementId = null,
    string? MovementType = null);

public sealed record WorkSessionInvoiceChargePayment(int PaymentNumber, string PaymentMethodCode, decimal Amount);

public sealed record WorkSessionInvoiceCharge(Guid DocumentId, string DocumentNumber, Guid AppliedChargeId,
    Guid ChargeId, string Code, string Name, string SupplierName, decimal Amount, decimal InvoicedAmount,
    decimal ExpenseAmount, decimal WithholdingAmount, IReadOnlyList<WorkSessionInvoiceChargePayment> Payments);

public sealed record WorkSessionInvoiceChargeMethodSummary(string PaymentMethodCode, int Count, decimal Amount);

// Closure-wide summary is distinct from the filtered page's count and amount.
public sealed record WorkSessionInvoiceChargeSummary(int Count, decimal InvoicedAmount, decimal ExpenseAmount,
    IReadOnlyList<WorkSessionInvoiceChargeMethodSummary> PaymentMethods);

public sealed record WorkSessionInvoiceChargePage(IReadOnlyList<WorkSessionInvoiceCharge> Items,
    int Page, int PageSize, int TotalItems, decimal TotalAmount, WorkSessionInvoiceChargeSummary ClosureSummary);

public sealed record WorkSessionWaiterSale(
    Guid? UserId, string UserName, decimal Quantity, decimal Amount);

public sealed record WorkSessionClosureView(
    Guid WorkSessionClosureId,
    Guid WorkSessionId,
    Guid BusinessId,
    string BusinessName,
    Guid? WarehouseId,
    string? WarehouseName,
    Guid UserId,
    string UserName,
    Guid? DeviceId,
    DateTimeOffset OpenedAt,
    DateTimeOffset ClosedAt,
    decimal TotalSales,
    decimal TotalRefunds,
    decimal TotalOther,
    decimal NetAmount,
    decimal ExpectedCash,
    decimal? CountedCash,
    decimal? CashDifference,
    string? Note,
    IReadOnlyList<WorkSessionPaymentTotal> PaymentTotals,
    long SalesCount = 0,
    int CreditSalesCount = 0,
    decimal CreditSalesAmount = 0,
    long ReturnCount = 0,
    IReadOnlyList<WorkSessionCreditSale>? CreditSales = null,
    int ReceiptTemplateVersion = 1,
    IReadOnlyList<WorkSessionCashMovementDetail>? CashMovements = null,
    IReadOnlyList<WorkSessionInvoiceCharge>? InvoiceCharges = null,
    IReadOnlyList<WorkSessionPortfolioPayment>? ReceivablePayments = null,
    IReadOnlyList<WorkSessionPortfolioPayment>? PayablePayments = null,
    IReadOnlyList<WorkSessionWaiterSale>? WaiterSales = null);

public sealed record WorkSessionClosureReceiptRequest(
    string? CompanyName = null,
    string? CompanyLogoSource = null,
    int PaperWidthMillimeters = 80);

public sealed record WorkSessionClosureReceiptView(string Html);

public sealed record WorkSessionClosurePreviewView(
    Guid WorkSessionId,
    Guid BusinessId,
    string BusinessName,
    Guid? WarehouseId,
    string? WarehouseName,
    Guid UserId,
    string UserName,
    DateTimeOffset OpenedAt,
    DateTimeOffset LastActivityAt,
    decimal TotalSales,
    decimal TotalRefunds,
    decimal TotalOther,
    decimal NetAmount,
    decimal ExpectedCash,
    IReadOnlyList<WorkSessionPaymentTotal> PaymentTotals,
    long SalesCount = 0,
    int CreditSalesCount = 0,
    decimal CreditSalesAmount = 0,
    long ReturnCount = 0,
    IReadOnlyList<WorkSessionCreditSale>? CreditSales = null,
    IReadOnlyList<WorkSessionCashMovementDetail>? CashMovements = null,
    IReadOnlyList<WorkSessionInvoiceCharge>? InvoiceCharges = null,
    IReadOnlyList<WorkSessionPortfolioPayment>? ReceivablePayments = null,
    IReadOnlyList<WorkSessionPortfolioPayment>? PayablePayments = null);

public sealed record WorkSessionCashDifferencePayload(
    Guid WorkSessionClosureId,
    Guid WorkSessionId,
    Guid TenantId,
    Guid BusinessId,
    Guid? WarehouseId,
    Guid UserId,
    string UserName,
    decimal ExpectedCash,
    decimal CountedCash,
    decimal Difference,
    DateTimeOffset ClosedAt);

public sealed record WorkSessionClosureDifferenceLine(
    string PaymentMethodCode,
    string AccountingCategory,
    decimal ExpectedAmount,
    decimal CountedAmount,
    decimal Difference);

public sealed record WorkSessionClosureDifferencePayload(
    Guid WorkSessionClosureId,
    Guid WorkSessionId,
    Guid TenantId,
    Guid BusinessId,
    Guid? WarehouseId,
    Guid UserId,
    string UserName,
    IReadOnlyList<WorkSessionClosureDifferenceLine> Lines,
    DateTimeOffset ClosedAt);

public sealed record WorkSessionCashDifferenceView(
    Guid WorkSessionClosureId,
    Guid WorkSessionId,
    Guid BusinessId,
    string BusinessName,
    Guid? WarehouseId,
    string? WarehouseName,
    Guid UserId,
    string UserName,
    DateTimeOffset ClosedAt,
    decimal ExpectedCash,
    decimal CountedCash,
    decimal Difference,
    string Treatment,
    string AccountingStatus,
    Guid? AccountingEntryId,
    string? AccountingEntryNumber);

public sealed record WorkSessionClosureListItem(
    Guid WorkSessionClosureId,
    Guid WorkSessionId,
    Guid BusinessId,
    string BusinessName,
    Guid? WarehouseId,
    string? WarehouseName,
    Guid UserId,
    string UserName,
    DateTimeOffset OpenedAt,
    DateTimeOffset ClosedAt,
    long SalesCount,
    int CreditSalesCount,
    long ReturnCount,
    decimal TotalSales,
    decimal TotalRefunds,
    decimal NetAmount,
    string ReconciliationStatus,
    string AccountingStatus,
    IReadOnlyList<WorkSessionPaymentTotal> PaymentTotals,
    decimal? ExpectedCash = null);

public sealed record WorkSessionClosurePage(
    IReadOnlyList<WorkSessionClosureListItem> Items,
    int Page,
    int PageSize,
    int TotalItems);

// The inbox combines existing closures; each origin retains its own identity and commands.
public sealed record CashClosureInboxItem(
    Guid ClosureId, string Type, WorkSessionClosureListItem? CashClosure,
    DispatchClosureInboxItem? DispatchClosure);

public sealed record DispatchClosureInboxItem(
    Guid DispatchId, string DispatchNumber, Guid BusinessId, string BusinessName,
    string DriverName, DateTimeOffset ClosedAt, string Status,
    decimal ExpectedCash, decimal DeclaredCash, decimal? CashReceived, decimal Difference, DateTimeOffset OpenedAt);

public sealed record CashClosureInboxPage(
    IReadOnlyList<CashClosureInboxItem> Items, int Page, int PageSize, int TotalItems);

public sealed record WorkSessionPaymentVerificationItem(
    string VerificationKey,
    string PaymentMethodCode,
    string MovementType,
    Guid SourceId,
    string DocumentNumber,
    int SourceNumber,
    decimal Amount,
    string? Reference,
    string? CardFranchiseCode,
    string? ApprovalNumber,
    DateTimeOffset OccurredAt,
    string SourceDocumentType,
    string? CustomerName,
    string? Status,
    string? ReasonName = null,
    string? Notes = null,
    string? CorrectedPaymentMethodCode = null,
    decimal? CorrectedAmount = null,
    string? CorrectionReason = null,
    string? TenderMethodCode = null,
    string? CorrectedTenderMethodCode = null,
    string? CorrectedCardFranchiseCode = null,
    string? CorrectedApprovalNumber = null,
    string? CorrectedReference = null,
    string? CounterpartyName = null,
    Guid? CorrectedPaymentMethodId = null,
    int? CorrectedPaymentMethodVersion = null,
    string? CorrectedPaymentMethodName = null,
    decimal? CollectibleAmount = null,
    Guid? AppliedCorrectionId = null,
    string? CorrectionAccountingStatus = null)
{
    public string? FiscalNumber { get; init; }
}

public sealed record WorkSessionPaymentVerificationGroup(
    string PaymentMethodCode,
    string MovementType,
    int Count,
    decimal TotalAmount,
    int ReviewedCount = 0,
    decimal ReviewedAmount = 0,
    int EffectiveCount = 0,
    decimal EffectiveTotalAmount = 0,
    int EffectiveReviewedCount = 0,
    decimal EffectiveReviewedAmount = 0);

public sealed record WorkSessionPaymentVerificationPage(
    IReadOnlyList<WorkSessionPaymentVerificationItem> Items,
    IReadOnlyList<WorkSessionPaymentVerificationGroup> Groups,
    int Page,
    int PageSize,
    int TotalItems,
    IReadOnlyList<WorkSessionManualReconciliationMovement>? ManualMovements = null,
    WorkSessionCashShortageClaim? CashShortageClaim = null,
    string? ReconciliationNote = null);

public sealed record WorkSessionCashShortageClaim(Guid ReceivableId, Guid EmployeePartyId, decimal Amount);

// An omitted item in the cashier's count is evidence for reconciliation, not a new sale or payment.
public sealed record WorkSessionManualReconciliationMovement(
    Guid MovementId,
    string PaymentMethodCode,
    string MovementType,
    decimal Amount,
    string Observation);

public sealed record WorkSessionPaymentVerificationDecision(
    string VerificationKey,
    string Status);

public sealed record ReconcileWorkSessionClosureLine(
    string PaymentMethodCode,
    decimal VerifiedAmount,
    bool IsConfirmed,
    string? ReasonCode);

public sealed record WorkSessionPaymentReclassification(
    string FromPaymentMethodCode,
    string ToPaymentMethodCode,
    decimal Amount);

public sealed record WorkSessionPaymentCorrection(
    string VerificationKey,
    string PaymentMethodCode,
    decimal Amount,
    string Reason,
    string? TenderMethodCode = null,
    string? CardFranchiseCode = null,
    string? ApprovalNumber = null,
    string? Reference = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? PaymentMethodId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PaymentMethodVersion = null);

public sealed record WorkSessionAppliedPaymentCorrection(
    string VerificationKey,
    string MovementType,
    Guid SourceId,
    int SourceNumber,
    string OriginalPaymentMethodCode,
    decimal OriginalAmount,
    string PaymentMethodCode,
    decimal Amount,
    string Reason,
    Guid? PartyId,
    Guid? CustomerId,
    Guid? SubledgerId,
    string? CounterpartCategory,
    string? OriginalTenderMethodCode = null,
    string? TenderMethodCode = null,
    string? CardFranchiseCode = null,
    string? ApprovalNumber = null,
    string? Reference = null,
    string? OriginalTenderCategory = null,
    string? TenderCategory = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? PaymentMethodId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PaymentMethodVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? CorrectionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PaymentMethodName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SourceDocumentType = null);

public sealed record ReconcileWorkSessionClosureRequest(
    IReadOnlyList<ReconcileWorkSessionClosureLine> Lines,
    IReadOnlyList<WorkSessionPaymentReclassification> Reclassifications,
    string? Note,
    IReadOnlyList<WorkSessionPaymentVerificationDecision>? PaymentVerifications = null,
    IReadOnlyList<WorkSessionPaymentCorrection>? PaymentCorrections = null,
    IReadOnlyList<WorkSessionManualReconciliationMovement>? ManualMovements = null,
    bool ChargeCashShortageToEmployee = false);

public sealed record WorkSessionClosureReconciliationView(
    Guid ReconciliationId,
    Guid WorkSessionClosureId,
    Guid BusinessId,
    string Status,
    DateTimeOffset ReconciledAt,
    Guid ReconciledByUserId,
    IReadOnlyList<ReconcileWorkSessionClosureLine> Lines,
    IReadOnlyList<WorkSessionPaymentReclassification> Reclassifications,
    string? Note,
    string AccountingStatus,
    bool IdempotentReplay = false);

public sealed record WorkSessionClosureReconciliationAccountingLine(
    string PaymentMethodCode,
    string AccountingCategory,
    decimal ExpectedAmount,
    decimal CountedAmount,
    decimal VerifiedAmount,
    decimal Difference,
    string? ReasonCode);

public sealed record WorkSessionClosureReconciliationPayload(
    Guid ReconciliationId,
    Guid WorkSessionClosureId,
    Guid TenantId,
    Guid BusinessId,
    Guid ReconciledByUserId,
    DateTimeOffset ReconciledAt,
    IReadOnlyList<WorkSessionClosureReconciliationAccountingLine> Lines,
    IReadOnlyList<WorkSessionPaymentReclassification> Reclassifications,
    IReadOnlyList<WorkSessionAppliedPaymentCorrection>? PaymentCorrections = null,
    WorkSessionCashShortageClaim? CashShortageClaim = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? DirectSaleDocumentId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DirectRequestHash = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<WorkSessionMethodChange>? ClosureAllocations = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<WorkSessionMethodChange>? PreviouslyAppliedMethodChanges = null);

public sealed record WorkSessionMethodChange(string PaymentMethodCode, decimal Amount);

public sealed record SalePaymentCorrectionContext(Guid DocumentId, string DocumentNumber,
    Guid WorkSessionClosureId, IReadOnlyList<WorkSessionPaymentVerificationItem> Items,
    IReadOnlyList<string> CountableMethods);

public sealed record CorrectSalePaymentRequest(Guid CorrectionId, WorkSessionPaymentCorrection Correction);

public sealed record SalePaymentCorrectionAcceptance(Guid CorrectionId, Guid DocumentId,
    Guid BusinessId, string AccountingStatus, bool IdempotentReplay = false);
public static class CashMovementDirections
{
    public const string In = "In";
    public const string Out = "Out";

    public static bool IsSupported(string value) => value is In or Out;
}

public static class CashMovementDocumentTypes
{
    public const string Receipt = AuralyDocumentTypes.CashReceipt;
    public const string Disbursement = AuralyDocumentTypes.CashDisbursement;

    public static string FromDirection(string direction) =>
        direction == CashMovementDirections.In ? Receipt : Disbursement;
}

public sealed record CashMovementReasonView(
    Guid ReasonId,
    Guid BusinessId,
    string Code,
    string Name,
    string Direction,
    string? CounterpartAccountingCategory,
    Guid? DefaultCostCenterId,
    string? DefaultCostCenterName,
    string? AccountCode,
    string? AccountName,
    bool IsAccountingConfigured,
    bool RequiresReference,
    bool IsActive,
    Guid? CounterpartAccountId = null,
    Guid? EffectiveAccountId = null,
    bool IsAccountingRequired = false);

public sealed record UpsertCashMovementReasonRequest(
    Guid ReasonId,
    Guid BusinessId,
    string Code,
    string Name,
    string Direction,
    string? CounterpartAccountingCategory,
    Guid? DefaultCostCenterId,
    bool RequiresReference,
    bool IsActive,
    Guid? CounterpartAccountId = null);

public sealed record ConfirmCashMovementRequest(
    Guid DocumentId,
    Guid BusinessId,
    Guid WorkSessionId,
    Guid ReasonId,
    decimal Amount,
    DateTimeOffset OccurredAt,
    string? Reference,
    string? Notes,
    Guid? CostCenterId);

public sealed record CashMovementDocumentPayload(
    Guid TenantId,
    Guid BusinessId,
    Guid DocumentId,
    Guid WorkSessionId,
    Guid ReasonId,
    string ReasonCode,
    string ReasonName,
    string Direction,
    string? CounterpartAccountingCategory,
    Guid? CostCenterId,
    Guid ConfirmedByUserId,
    string DocumentNumber,
    Guid DocumentSeriesId,
    string DocumentPrefix,
    string DocumentSeriesCode,
    long DocumentConsecutive,
    decimal Amount,
    DateTimeOffset OccurredAt,
    string? Reference,
    string? Notes);
public sealed record DeviceCashMovementRequest(
    Guid UserId,
    ConfirmCashMovementRequest Movement);


public sealed record CashMovementAcceptance(
    Guid DocumentId,
    Guid MovementId,
    string DocumentType,
    string DocumentNumber,
    string Status,
    long ProcessingSequence,
    bool IdempotentReplay);

public static class CashMovementContractSerializer
{
    private static readonly JsonSerializerOptions Options =
        new(JsonSerializerDefaults.Web) { WriteIndented = false };

    public static string Serialize(CashMovementDocumentPayload payload) =>
        JsonSerializer.Serialize(payload, Options);

    public static CashMovementDocumentPayload Deserialize(string payload) =>
        JsonSerializer.Deserialize<CashMovementDocumentPayload>(payload, Options)
        ?? throw new InvalidOperationException(
            "The cash movement payload is invalid.");
}
