using System.Text.Json.Serialization;
using System.Text.Json;
using Auraly.BuildingBlocks.Domain.Documents;
using Auraly.BuildingBlocks.Domain.Payments;

namespace Auraly.Contracts.Payables;

public static class PayablesPermissionCodes
{
    public const string Read = "payables.read";
    public const string RegisterPayment = "payables.payments.create";
    public const string RegisterPosPayment = "pos.payables.payments.create";
}

public static class PayablesDocumentTypes
{
    public const string Payment = AuralyDocumentTypes.PayablePayment;
}

public static class SupplierPaymentMethods
{
    public const string Cash = PortfolioPaymentMethods.Cash;
    public const string Transfer = PortfolioPaymentMethods.Transfer;
    public const string DebitCard = PortfolioPaymentMethods.DebitCard;
    public const string CreditCard = PortfolioPaymentMethods.CreditCard;
    public static bool IsSupported(string value) => PortfolioPaymentMethods.IsSupported(value);
}

public sealed record PayablesUserIdentity(
    Guid UserId,
    Guid TenantId,
    Guid BusinessId,
    IReadOnlySet<string> Permissions);

public sealed record PayableQuery(
    int Page,
    int PageSize,
    string? Search,
    Guid? SupplierId,
    string? Status,
    bool? Overdue,
    bool OutstandingOnly = false,
    DateOnly? From = null, DateOnly? To = null, Guid? ConceptId = null,
    Guid? PartySiteId = null, string? SortBy = null, string? SortDirection = null, Guid? PayableId = null, int DateRangeVersion = 1);

public sealed record PayableListItem(
    Guid PayableId,
    Guid SupplierId,
    string SupplierName,
    string DocumentNumber,
    string CurrencyCode,
    decimal OriginalAmount,
    decimal OutstandingAmount,
    DateTimeOffset DueDate,
    string Status,
    bool IsOverdue,
    DateTimeOffset CreatedAt,
    string? ExpenseConceptName = null,
    decimal PaidAmount = 0,
    Guid? PartySiteId = null, string? PartySiteName = null,
    decimal? FinancialDiscountEligibleAmount = null,
    bool? FinancialDiscountAnticipated = null,
    bool FinancialDiscountPendingReturn = false,int OverdueDays=0,string AgingBandCode="NotDue",DateTimeOffset? IssuedAt=null)
{
    public decimal AdjustmentAmount=>OriginalAmount-PaidAmount-OutstandingAmount;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceDocumentType { get; init; }
    public string? InternalDocumentNumber { get; init; }
    public string? FiscalNumber { get; init; }
    public string? Observation { get; init; }
    public DateOnly? DueOn { get; init; }
    public DateOnly? IssuedOn { get; init; }
}

public sealed record PayablePage(
    IReadOnlyList<PayableListItem> Items,
    int Page,
    int PageSize,
    int TotalCount,
    decimal TotalOutstanding,
    decimal TotalOverdue)
{
    public DateOnly? ReferenceDate {get;init;}
    public IReadOnlyList<PayableCurrencyTotal> CurrencyTotals { get; init; } = [];
    public int TotalPages => TotalCount == 0
        ? 0
        : (int)Math.Ceiling(TotalCount / (decimal)PageSize);
}

public sealed record PayableCurrencyTotal(string CurrencyCode, decimal OutstandingAmount,
    decimal OverdueAmount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? OriginalAmount=null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? PaidAmount=null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? AdjustmentAmount=>OriginalAmount-PaidAmount-OutstandingAmount;
}

public sealed record PayableExpenseConceptOption(Guid ConceptId, string Name);
public sealed record PayableExpenseConceptPage(
    IReadOnlyList<PayableExpenseConceptOption> Items, int Page, int PageSize, int TotalCount)
{
    public int TotalPages => TotalCount == 0 ? 0 : (int)Math.Ceiling(TotalCount / (decimal)PageSize);
}

public sealed record PayableTransactionView(
    Guid TransactionId,
    string Type,
    decimal Amount,
    Guid SourceDocumentId,
    DateTimeOffset OccurredAt, decimal? BalanceChange = null);

public sealed record PayableDetail(
    Guid PayableId,
    Guid SupplierId,
    string SupplierName,
    string SupplierIdentification,
    Guid SourceDocumentId,
    string SourceDocumentType,
    string DocumentNumber,
    string CurrencyCode,
    decimal OriginalAmount,
    decimal OutstandingAmount,
    DateTimeOffset DueDate,
    string Status,
    IReadOnlyList<PayableTransactionView> Transactions,
    string? ExpenseConceptName = null,
    string? ExpenseDescription = null,
    string? SourceInvoiceNumber = null,
    Guid? GoodsReceiptId = null,
    Guid? PartySiteId = null, string? PartySiteName = null)
{
    public string? InternalDocumentNumber { get; init; }
    public string? FiscalNumber { get; init; }
    public string? SourceInvoiceFiscalNumber { get; init; }
}

public sealed record SupplierPaymentAllocationRequest(
    Guid PayableId,
    decimal Amount,
    bool? FinancialDiscountEarned = null);

public sealed record SupplierPaymentTenderRequest(string MethodCode, decimal Amount,
    decimal? TenderedAmount = null, Guid? BankAccountId = null, string? Reference = null,
    string? Notes = null, string? CardFranchiseCode = null, string? ApprovalNumber = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? PaymentMethodId = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PaymentMethodVersion = null);

public sealed record ConfirmSupplierPaymentRequest(
    Guid PaymentId,
    Guid BusinessId,
    Guid SupplierId,
    DateTimeOffset PaidAt,
    string CurrencyCode,
    string? Notes,
    IReadOnlyCollection<SupplierPaymentAllocationRequest> Allocations,
    IReadOnlyCollection<SupplierPaymentTenderRequest> Payments,
    Guid? WorkSessionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateOnly? PaidOn = null, Guid? CostCenterId = null);

public sealed record SupplierPaymentAllocationSnapshot(
    int LineNumber,
    Guid PayableId,
    decimal Amount,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    bool? FinancialDiscountEarned = null);

public sealed record SupplierPaymentTenderSnapshot(int LineNumber, string MethodCode, decimal Amount,
    decimal? TenderedAmount = null, Guid? BankAccountId = null, string? Reference = null,
    string? Notes = null, string? CardFranchiseCode = null, string? ApprovalNumber = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? PaymentMethodId = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PaymentMethodVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PaymentMethodCode = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PaymentMethodName = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? AccountId = null);

public sealed record SupplierPaymentDocumentPayload(
    Guid TenantId,
    Guid BusinessId,
    Guid PaymentId,
    Guid SupplierId,
    Guid ConfirmedByUserId,
    string DocumentNumber,
    Guid DocumentSeriesId,
    string DocumentPrefix,
    string DocumentSeriesCode,
    long DocumentConsecutive,
    DateTimeOffset PaidAt,
    string CurrencyCode,
    string? Notes,
    decimal TotalAmount,
    IReadOnlyList<SupplierPaymentAllocationSnapshot> Allocations,
    IReadOnlyList<SupplierPaymentTenderSnapshot> Payments,
    Guid? WorkSessionId = null, Guid? CostCenterId = null);

public sealed record SupplierPaymentAcceptance(
    Guid PaymentId,
    Guid AccountingJobId,
    string DocumentNumber,
    string Status,
    bool IdempotentReplay, DateTimeOffset? PaidAt = null);
public sealed record SupplierPaymentHistoryItem(Guid PaymentId, string DocumentNumber,
    DateTimeOffset PaidAt, string CurrencyCode, decimal TotalAmount, string Status,
    int AppliedDocumentCount, IReadOnlyList<SupplierPaymentTenderSnapshot> Payments,
    IReadOnlyList<SupplierPaymentHistoryApplication> Applications,
    Guid? SupplierId = null, string? SupplierName = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? SourceDocumentId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? SourceDocumentType = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    Guid? SourceGroupId = null,
    decimal? NetAppliedAmount = null);
public sealed record SupplierPaymentHistoryApplication(Guid PayableId,string DocumentNumber,decimal Amount)
{
    public string? InternalDocumentNumber { get; init; }
    public string? FiscalNumber { get; init; }
}
public sealed record SupplierPaymentHistoryQuery(int Page,int PageSize,string? Search,Guid? SupplierId,
    string? Status = null, bool? Overdue = null, DateOnly? From = null, DateOnly? To = null,
    Guid? PartySiteId = null, string? SortBy = null, string? SortDirection = null, int DateRangeVersion = 1);
public sealed record SupplierPaymentHistoryPage(IReadOnlyList<SupplierPaymentHistoryItem> Items,
    int Page, int PageSize, int TotalCount)
{
    public int TotalPages => TotalCount == 0 ? 0 : (int)Math.Ceiling(TotalCount / (decimal)PageSize);
}
public sealed record SupplierPortfolioQuery(int Page, int PageSize, string? Search, bool? Overdue,
    Guid? SupplierId = null, string? Status = null, DateOnly? From = null, DateOnly? To = null,
    Guid? PartySiteId = null, string? SortBy = null, string? SortDirection = null, int DateRangeVersion = 1);
public sealed record SupplierPortfolioItem(Guid SupplierId, string SupplierName,
    string Identification, int InvoiceCount, decimal OriginalAmount, decimal PaidAmount,
    decimal OutstandingAmount, decimal OverdueAmount, decimal SupplierCreditAmount = 0,
    string CurrencyCode = "COP", Guid? PartySiteId = null, string? PartySiteName = null);
public sealed record SupplierPortfolioPage(IReadOnlyList<SupplierPortfolioItem> Items,
    int Page, int PageSize, int TotalCount, decimal TotalOutstanding, decimal TotalOverdue,
    int TotalInvoiceCount = 0, decimal TotalSupplierCredit = 0)
{
    public IReadOnlyList<PayableCurrencyTotal> CurrencyTotals { get; init; } = [];
    public int TotalPages => TotalCount == 0 ? 0 : (int)Math.Ceiling(TotalCount / (decimal)PageSize);
}
public sealed record PayablesReportQuery(int Page, int PageSize, bool Consolidated,
    DateOnly Cutoff, Guid? SupplierId = null, Guid? PartySiteId = null,
    DateOnly? From = null, DateOnly? To = null, string? Status = null,
    bool OutstandingOnly = false, bool OverdueOnly = false,
    string? SortBy = null, string? SortDirection = null, string? Search = null,
    Guid? ConceptId = null, bool IncludeApplications = true, int DateRangeVersion = 1);
public sealed record PayablesReportApplication(string DocumentNumber, DateTimeOffset AppliedAt,
    decimal Amount);
public sealed record PayablesReportItem(Guid SupplierId, string SupplierName,
    string Identification, Guid? PartySiteId, string? PartySiteName, string CurrencyCode,
    int InvoiceCount, decimal OriginalAmount, decimal PaidAmount, decimal OutstandingAmount,
    decimal OverdueAmount, Guid? PayableId = null, string? DocumentNumber = null,
    DateTimeOffset? IssuedAt = null, DateTimeOffset? DueDate = null,
    IReadOnlyList<PayablesReportApplication>? Applications = null)
{
    public string? InternalDocumentNumber { get; init; }
    public string? FiscalNumber { get; init; }
    public int? DaysPastDue { get; init; }
    public decimal ReturnedAmount { get; init; }
    public decimal ReturnCreditAmount { get; init; }
    public decimal ReturnAppliedAmount => ReturnedAmount - ReturnCreditAmount;
    public decimal OtherImpact => OriginalAmount - PaidAmount - OutstandingAmount;
    public decimal NotDueAmount { get; init; }
    public decimal Overdue1To30Amount { get; init; }
    public decimal Overdue31To60Amount { get; init; }
    public decimal Overdue61To90Amount { get; init; }
    public decimal OverdueOver90Amount { get; init; }
}
public sealed record PayablesReportCurrencyTotal(string CurrencyCode, int InvoiceCount,
    decimal OriginalAmount, decimal PaidAmount, decimal OutstandingAmount, decimal OverdueAmount)
{
    public decimal OtherImpact => OriginalAmount - PaidAmount - OutstandingAmount;
    public decimal NotDueAmount { get; init; }
    public decimal Overdue1To30Amount { get; init; }
    public decimal Overdue31To60Amount { get; init; }
    public decimal Overdue61To90Amount { get; init; }
    public decimal OverdueOver90Amount { get; init; }
}
public sealed record PayablesReportPage(IReadOnlyList<PayablesReportItem> Items,
    IReadOnlyList<PayablesReportCurrencyTotal> CurrencyTotals,
    int Page, int PageSize, int TotalCount)
{
    public int TotalPages => TotalCount == 0 ? 0 : (int)Math.Ceiling(TotalCount / (decimal)PageSize);
}

public static class SupplierPaymentContractSerializer
{
    private static readonly JsonSerializerOptions Options =
        new(JsonSerializerDefaults.Web) { WriteIndented = false };

    public static string Serialize(SupplierPaymentDocumentPayload payload) =>
        JsonSerializer.Serialize(payload, Options);

    public static SupplierPaymentDocumentPayload Deserialize(string payload) =>
        JsonSerializer.Deserialize<SupplierPaymentDocumentPayload>(payload, Options)
        ?? throw new InvalidOperationException("The supplier payment payload is invalid.");
}
