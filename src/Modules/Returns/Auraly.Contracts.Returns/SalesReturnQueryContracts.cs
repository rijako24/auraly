using Auraly.Contracts.Sales;

namespace Auraly.Contracts.Returns;

public static class SalesReturnRefundMethods
{
    public const string Cash = "Cash";
    public const string Transfer = "Transfer";
    public const string DebitCard = "DebitCard";
    public const string CreditCard = "CreditCard";
    public static readonly IReadOnlySet<string> All = new HashSet<string>(
        [Cash, Transfer, DebitCard, CreditCard], StringComparer.Ordinal);
}

public sealed record ReturnableSalesQuery(
    int Page,
    int PageSize,
    string? Search,
    string? Customer,
    DateOnly? From,
    DateOnly? To,
    bool? WithAvailableQuantity,
    Guid? CustomerId = null);

public sealed record ReturnableSaleListItem(
    Guid DocumentId,
    string DocumentNumber,
    string FiscalNumber,
    string Cufe,
    DateTimeOffset IssuedAt,
    Guid? CustomerId,
    string CustomerName,
    string CustomerIdentification,
    Guid WarehouseId,
    string WarehouseName,
    decimal TotalAmount,
    decimal ReturnedAmount,
    bool HasAvailableQuantity,
    string FiscalStatus);

public sealed record ReturnableSalePage(
    IReadOnlyList<ReturnableSaleListItem> Items,
    int Page,
    int PageSize,
    int TotalCount)
{
    public int TotalPages => TotalCount == 0 ? 0 : (int)Math.Ceiling(TotalCount / (decimal)PageSize);
}

public sealed record ReturnableSalePayment(
    int PaymentNumber,
    string MethodCode,
    decimal OriginalAmount,
    decimal RefundedAmount,
    decimal AvailableAmount,
    string? CardFranchiseCode,
    string? ApprovalNumber,
    Guid? OriginalDispatchPaymentId = null);

public sealed record ReturnableSaleLine(
    int OriginalLineNumber,
    Guid ProductId,
    string ProductCode,
    string? Reference,
    string Description,
    decimal SoldQuantity,
    decimal ReturnedQuantity,
    decimal AvailableQuantity,
    decimal UnitPrice,
    decimal DiscountAmount,
    string TaxCode,
    decimal TaxRate,
    decimal UntaxedAmount,
    decimal TaxAmount,
    decimal LineTotal,
    string Barcodes, decimal ReturnedLineTotal = 0m, bool HasValueAdjustment = false);

public sealed record ReturnableSaleCharge(
    Guid AppliedChargeId,
    string Code,
    string Name,
    decimal Amount,
    decimal InvoicedAmount,
    decimal ExpenseAmount,
    bool IsReturned,
    string ExpenseStatus);

public sealed record ReturnableSale(
    Guid DocumentId,
    string DocumentNumber,
    string FiscalNumber,
    string Cufe,
    DateTimeOffset IssuedAt,
    Guid? CustomerId,
    string CustomerName,
    string CustomerIdentification,
    Guid WarehouseId,
    string WarehouseName,
    decimal TotalAmount,
    decimal ReturnedAmount,
    decimal ReceivableOutstanding,
    string FiscalStatus,
    IReadOnlyList<ReturnableSalePayment> Payments,
    IReadOnlyList<ReturnableSaleLine> Lines,
    IReadOnlyList<ReturnableSaleCharge> Charges,
    decimal OriginalUnrounded = 0m,
    decimal OriginalRounding = 0m,
    decimal UnroundedOutstanding = 0m,
    decimal RemainingRounding = 0m,
    bool IsRestaurant = false,
    decimal? RefundAvailable = null,
    bool HasWithholdings = false,
    string? CostCenterLabel = null,
    Guid? ActiveCostCenterId = null);

public sealed record SalesReturnQuery(
    int Page,
    int PageSize,
    string? Search,
    string? Status,
    DateOnly? From,
    DateOnly? To,
    Guid? CustomerId = null,
    Guid? OriginalDocumentId = null);

public sealed record SalesReturnListItem(
    Guid ReturnId,
    string DocumentNumber,
    Guid OriginalDocumentId,
    string OriginalDocumentNumber,
    string CustomerName,
    DateTimeOffset ReturnedAt,
    string EconomicResolution,
    decimal TotalAmount,
    string Status,
    string? FiscalStatus,
    string ReasonCode, string? OriginalFiscalNumber = null, string? CorrectionCode = null);

public sealed record SalesReturnPage(
    IReadOnlyList<SalesReturnListItem> Items,
    int Page,
    int PageSize,
    int TotalCount)
{
    public int TotalPages => TotalCount == 0 ? 0 : (int)Math.Ceiling(TotalCount / (decimal)PageSize);
}

public sealed record SalesReturnDetail(
    Guid ReturnId,
    string DocumentNumber,
    Guid OriginalDocumentId,
    string OriginalDocumentNumber,
    string CustomerName,
    string CustomerIdentification,
    Guid WarehouseId,
    string WarehouseName,
    DateTimeOffset ReturnedAt,
    string EconomicResolution,
    string? RefundMethodCode,
    decimal UntaxedAmount,
    decimal TaxAmount,
    decimal TotalAmount,
    string Status,
    string? FiscalStatus,
    string ReasonCode,
    string ReasonDescription,
    string? Notes,
    IReadOnlyList<SalesReturnLineSnapshot> Lines,
    IReadOnlyList<SalesReturnChargeSnapshot>? Charges = null,
    string? BusinessName = null,
    string? CompanyName = null,
    OnlineSalesReceipt? Receipt = null,
    int PrintTemplateVersion = 1)
{
    public string? OriginalFiscalNumber { get; init; }
    public string? CorrectionCode { get; init; }
    public decimal? ReceivableReversalAmount { get; init; }
    public decimal? NetSettlementAmount { get; init; }
    public decimal RoundingAmount => TotalAmount - UntaxedAmount - TaxAmount;
}
