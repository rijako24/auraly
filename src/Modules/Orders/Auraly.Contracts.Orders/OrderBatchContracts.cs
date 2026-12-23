using Auraly.Contracts.Sales;
using System.Text.Json.Serialization;

namespace Auraly.Contracts.Orders;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InvoiceOrdersRequest(
    Guid WorkSessionId,
    Guid WarehouseId,
    Guid UserId,
    IReadOnlyList<Guid> OrderIds,
    string PaymentMethodCode,
    string? PaymentReference,
    string DocumentType = "SalesInvoice",
    Guid? BankAccountId = null,
    string? PaymentNotes = null,
    IReadOnlyList<OrderInvoiceChargeSelection>? Charges = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? PaymentMethodId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PaymentMethodVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PaymentFormCode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PaymentFormName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? AccountId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CardFranchiseCode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ApprovalNumber = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? CostCenterId = null);

public sealed record OrderInvoiceChargeSelection(
    Guid ChargeId,
    long ChargeVersion,
    Guid SupplierId,
    decimal? ManualAmount = null);

public sealed record InvoiceOrderResult(
    Guid OrderId,
    string OrderNumber,
    string Status,
    Guid? DocumentId,
    string? DocumentNumber,
    string? Error,
    OnlineSalesReceipt? Receipt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    DeviceOrderInvoiceSale? LocalSale = null);

public sealed record DeviceOrderInvoiceSale(PosSaleUploadRequest Snapshot, string? FiscalStatus);

public sealed record OrderCreditValidationIssue(
    Guid? CustomerId,
    string CustomerName,
    string? CustomerIdentification,
    decimal RequestedAmount,
    decimal? AvailableCredit,
    string Reason,
    int? OverdueInvoiceCount = null,
    int? MaximumOverdueInvoices = null);

public sealed record InvoiceOrdersResponse(
    Guid OperationId,
    string Status,
    int RequestedCount,
    int CompletedCount,
    int FailedCount,
    bool IsReplay,
    IReadOnlyList<InvoiceOrderResult> Results,
    string? PrintStatus = null,
    string? PrintError = null,
    IReadOnlyList<OrderCreditValidationIssue>? CreditValidationIssues = null);
