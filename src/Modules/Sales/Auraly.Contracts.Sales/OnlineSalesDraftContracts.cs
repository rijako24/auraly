using Auraly.Contracts.Catalog;

namespace Auraly.Contracts.Sales;

public sealed record OnlineSalesDraftContext(
    Guid BusinessId,
    Guid WarehouseId,
    Guid WorkSessionId);

public sealed record OpenOnlineSalesDraftRequest(OnlineSalesDraftContext Context);

public sealed record AddOnlineSalesDraftItemRequest(
    string Selector,
    decimal Quantity,
    long ExpectedVersion);

public sealed record ChangeOnlineSalesDraftQuantityRequest(
    decimal Quantity,
    long ExpectedVersion);

public sealed record SetOnlineSalesDraftDiscountRequest(
    decimal Discount,
    long ExpectedVersion);

public sealed record UpdateOnlineSalesDraftLinesRequest(
    IReadOnlyList<UpdateSalesDraftLineRequest> Lines,
    long ExpectedVersion,
    bool IncludesProratedDiscount = false);

public sealed record UpdateSalesDraftLineRequest(
    Guid LineId,
    string Description,
    decimal PublicUnitPrice,
    decimal Discount,
    decimal DocumentUnitCost = 0);

public sealed record SelectSalesPriceChannelRequest(Guid? PriceChannelId, long ExpectedVersion);
public sealed record SetOrderObservationRequest(string? Observation, long ExpectedVersion);

public sealed record SelectOnlineSalesDraftSellerRequest(Guid? SellerId, long ExpectedVersion);

public sealed record SelectOnlineSalesDraftCustomerRequest(
    Guid? CustomerId,
    long ExpectedVersion,
    Guid? PartySiteId = null);

public sealed record RemoveOnlineSalesDraftLineRequest(long ExpectedVersion);

public sealed record ResetOnlineSalesDraftRequest(long ExpectedVersion);

public sealed record CompleteOnlineSalesOrderDraftRequest(
    Guid OrderId,
    long ExpectedVersion);

public sealed record PauseOnlineSalesDraftRequest(
    string Name,
    string? Reference,
    string? Observation,
    long ExpectedVersion);

public sealed record RecoverOnlineSalesDraftRequest(
    long ExpectedTemporaryVersion,
    long ExpectedActiveVersion);

public sealed record RemoveOnlineSalesTemporaryRequest(long ExpectedVersion);

public sealed record SearchOnlineSalesRequest(
    OnlineSalesDraftContext Context,
    string? Search = null,
    int Skip = 0,
    int Take = 50,
    Guid? CustomerId = null,
    bool PublicPriceOnly = false,
    Guid? CategoryId = null, Guid? FamilyProductId = null);

public sealed record OnlineSalesProduct(
    Guid ProductId,
    string ProductCode,
    string? Reference,
    string Name,
    string BaseUnitCode,
    string TaxCode,
    decimal TaxRate,
    decimal UnitPrice,
    string CurrencyCode,
    bool IsActive,
    bool IsWeighable,
    bool AllowsFractionalSale,
    string PriceSource,
    decimal PromotionDiscount = 0,
    Guid? ProductCategoryId = null,
    string? CategoryName = null,
    string? ImageUrl = null,
    ProductPresentation? Presentation = null);

public sealed record OnlineSalesProductPage(
    IReadOnlyList<OnlineSalesProduct> Items,
    bool HasMore,
    int? NextOffset);

public sealed record OnlineSalesCustomerPage(
    IReadOnlyList<OnlineSalesCustomer> Items,
    bool HasMore,
    int? NextOffset);

public sealed record OnlineSalesCustomer(
    Guid CustomerId,
    string Identification,
    string Name,
    Guid? PriceChannelId,
    bool RequiresElectronicInvoice,
    bool IsCreditEnabled,
    decimal? AvailableCredit,
    Guid? PartySiteId = null,
    string? PartySiteName = null,
    string? PartySiteAddress = null);

public sealed record OnlineSalesCustomerSelection(
    OnlineSalesDraft Draft,
    OnlineSalesCustomer? Customer);

public sealed record OnlineSalesDraftLine(
    Guid LineId,
    Guid ProductId,
    string ProductCode,
    string Description,
    string UnitCode,
    string TaxCode,
    decimal TaxRate,
    decimal Quantity,
    decimal BaseUnitPrice,
    decimal UnitPrice,
    string CurrencyCode,
    string PriceSource,
    decimal Discount,
    decimal DocumentUnitCost,
    bool AllowsDocumentCostOverride,
    bool AllowsFractionalSale,
    decimal Net,
    decimal Tax,
    decimal Total,
    decimal PromotionDiscount = 0,
    decimal PublicUnitPrice = 0,
    decimal PublicLineTotal = 0,
    Guid? SourceOrderItemId = null)
{
    public decimal TotalDiscount => Discount + PromotionDiscount;
}

public sealed record OnlineSalesDraft(
    Guid DraftId,
    Guid BusinessId,
    Guid WarehouseId,
    Guid WorkSessionId,
    Guid UserId,
    Guid? CustomerId,
    Guid? SellerId,
    string Status,
    string? Name,
    string? Reference,
    string? Observation,
    long Version,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<OnlineSalesDraftLine> Lines,
    decimal UntaxedAmount,
    decimal TaxAmount,
    decimal PayableAmount,
    Guid? SourceOrderId = null,
    Guid? CustomerPartySiteId = null,
    IReadOnlyList<AppliedInvoiceCharge>? Charges = null,
    string? SellerName = null,
    Guid? OrderRecoveryClaimId = null,
    Guid? SelectedPriceChannelId = null,
    string? SelectedPriceChannelName = null);

public sealed record OnlineSalesInventoryIssue(
    Guid LineId,
    Guid ProductId,
    string ProductCode,
    string Description,
    decimal RequestedQuantity,
    decimal AvailableQuantity);

public sealed record OnlineSalesInventoryValidation(
    bool IsValid,
    bool WasValidated,
    IReadOnlyList<OnlineSalesInventoryIssue> Issues);

public sealed record GetOnlineSalesCustomerRequest(
    OnlineSalesDraftContext Context,
    Guid CustomerId,
    Guid? PartySiteId = null);

public sealed record OnlineSalesHistoryContext(Guid BusinessId);
public sealed record OnlineSalesDispatchReprintAuditRequest(Guid BusinessId, IReadOnlyList<Guid> DocumentIds);

public sealed record SearchOnlineSalesHistoryRoleOptionsRequest(OnlineSalesHistoryContext Context, string Role,
    string? Search = null, int Page = 1, int PageSize = 20);

public sealed record SearchOnlineSalesHistoryOptionsRequest(
    OnlineSalesHistoryContext Context,
    string? Search = null,
    int Skip = 0,
    int Take = 50);

public sealed record SearchOnlineSalesIssuedSalesRequest(
    OnlineSalesHistoryContext Context,
    string? Search = null,
    int Skip = 0,
    int Take = 50,
    Guid? CustomerId = null,
    Guid? PartySiteId = null,
    DateOnly? From = null,
    DateOnly? To = null,
    Guid? ProductId = null,
    decimal? MinimumTotal = null,
    decimal? MaximumTotal = null,
    int DateRangeVersion = 1,
    Guid? SellerId = null,
    Guid? BilledByUserId = null);

public sealed record OnlineSalesIssuedSale(
    Guid DocumentId,
    string DocumentType,
    string DocumentNumber,
    string? FiscalNumber,
    DateTimeOffset IssuedAt,
    decimal Total,
    string CustomerIdentification,
    string CustomerName,
    string? FiscalStatus,
    IReadOnlyList<OnlineSalesHistoryPayment>? Payments = null,
    Guid? ClosureId = null,
    Guid? DispatchId = null,
    string? SellerName = null);

public sealed record OnlineSalesHistoryPayment(int PaymentNumber,string MethodCode,decimal Amount,string? FormName);



public sealed record OnlineSalesIssuedSalePage(
    IReadOnlyList<OnlineSalesIssuedSale> Items,
    bool HasMore,
    int? NextOffset);
