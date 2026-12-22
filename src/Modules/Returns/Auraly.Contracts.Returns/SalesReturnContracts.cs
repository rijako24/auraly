using System.Text.Json;
using System.Text.Json.Serialization;
using Auraly.BuildingBlocks.Domain.Documents;

namespace Auraly.Contracts.Returns;

public static class SalesReturnPermissionCodes
{
    public const string Read = "sales.returns.read";
    public const string Create = "sales.returns.create";
    public const string Confirm = "sales.returns.confirm";
}

public static class SalesReturnDocumentTypes
{
    public const string SalesReturn = AuralyDocumentTypes.SalesReturn;
}

public static class ReturnInventoryDispositions
{
    public const string Sellable = "Sellable";
    public const string Inspection = "Inspection";
    public const string Damaged = "Damaged";
    public const string NotReturned = "NotReturned";
    public const string ValueAdjustment = "ValueAdjustment";
    public static readonly IReadOnlySet<string> All = new HashSet<string>(
        [Sellable, Inspection, Damaged, NotReturned], StringComparer.Ordinal);
}

public static class SalesReturnReasonCodes
{
    public const string RestaurantPreparedCancellation = "RESTAURANT_PREPARED_CANCEL";
}

public static class ReturnEconomicResolutions
{
    public const string Refund = "Refund";
    public const string CustomerCredit = "CustomerCredit";
    public const string ReverseUncollected = "ReverseUncollected";
    public static readonly IReadOnlySet<string> All = new HashSet<string>(
        [Refund, CustomerCredit, ReverseUncollected], StringComparer.Ordinal);
}

public static class SalesReturnScopes
{
    public const string FullCancellation = "FullCancellation";
    public const string Partial = "Partial";
    public static readonly IReadOnlySet<string> All = new HashSet<string>(
        [FullCancellation, Partial], StringComparer.Ordinal);
}

public static class SalesReturnCorrectionCodes
{
    public const string ProductReturn = "1";
    public const string ValueAdjustment = "3";
}

public sealed record ConfirmSalesReturnLineRequest(
    int OriginalLineNumber,
    decimal Quantity,
    string InventoryDisposition);

public sealed record ConfirmSalesReturnRequest(
    Guid ReturnId,
    Guid BusinessId,
    Guid WarehouseId,
    Guid OriginalDocumentId,
    DateTimeOffset ReturnedAt,
    string EconomicResolution,
    string? RefundMethodCode,
    string ReasonDescription,
    IReadOnlyCollection<ConfirmSalesReturnLineRequest> Lines,
    Guid? WorkSessionId = null,
    int? OriginalPaymentNumber = null,
    string ReasonCode = "",
    string? Notes = null,
    string ReturnScopeCode = SalesReturnScopes.Partial,
    Guid? BankAccountId = null,
    string? SettlementReference = null,
    string? SettlementNotes = null,
    IReadOnlyCollection<Guid>? ReturnedChargeIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? DispatchId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? OriginalDispatchPaymentId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? ValueAdjustmentAmount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? ExpectedReceivableOutstanding = null);

public sealed record UncollectedPaymentReversal(int OriginalPaymentNumber, decimal Amount);

public sealed record SalesReturnChargeSnapshot(
    Guid AppliedChargeId,
    Guid ChargeId,
    string Code,
    string Name,
    decimal Amount,
    decimal InvoicedAmount,
    decimal ExpenseAmount,
    decimal InvoicedUntaxedAmount,
    decimal InvoicedTaxAmount,
    string TaxCode,
    decimal TaxRate,
    decimal SupplierUntaxedAmount,
    decimal SupplierVatAmount,
    Guid SupplierId,
    Guid ExpenseAccountId,
    Guid? CostCenterId);

public sealed record SalesReturnLineSnapshot(
    int LineNumber,
    int OriginalLineNumber,
    Guid ProductId,
    string Description,
    decimal Quantity,
    decimal UnitPrice,
    decimal DiscountAmount,
    string TaxCode,
    decimal TaxRate,
    decimal UntaxedAmount,
    decimal TaxAmount,
    decimal LineTotal,
    decimal RecognizedUnitCost,
    string InventoryDisposition,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool FollowsValueAdjustment = false);

public sealed record SalesReturnDocumentPayload(
    Guid TenantId,
    Guid BusinessId,
    Guid ReturnId,
    Guid WarehouseId,
    Guid OriginalDocumentId,
    Guid CreatedByUserId,
    string DocumentNumber,
    Guid DocumentSeriesId,
    string DocumentPrefix,
    string DocumentSeriesCode,
    long DocumentConsecutive,
    DateTimeOffset ReturnedAt,
    string EconomicResolution,
    string? RefundMethodCode,
    string CorrectionCode,
    string ReasonDescription,
    Guid? CustomerId,
    string CustomerIdentification,
    decimal UntaxedAmount,
    decimal TaxAmount,
    decimal TotalAmount,
    IReadOnlyList<SalesReturnLineSnapshot> Lines,
    Guid? WorkSessionId = null,
    int? OriginalPaymentNumber = null,
    string ReasonCode = "",
    string? Notes = null,
    string ReturnScopeCode = SalesReturnScopes.Partial,
    string? CardFranchiseCode = null,
    string? ApprovalNumber = null,
    Guid? BankAccountId = null,
    string? SettlementReference = null,
    string? SettlementNotes = null,
    IReadOnlyList<SalesReturnChargeSnapshot>? Charges = null,
    int PrintTemplateVersion = 1,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? DispatchId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<UncollectedPaymentReversal>? UncollectedPaymentReversals = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? ReceivableReversalAmount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? OriginalDispatchPaymentId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? SettlementAmount = null)
{
    [JsonIgnore]
    public decimal RefundAmount => EconomicResolution == ReturnEconomicResolutions.Refund
        ? (SettlementAmount ?? TotalAmount) - (ReceivableReversalAmount ?? 0) : 0;
}

public sealed record SalesReturnAcceptance(
    Guid ReturnId,
    Guid MovementId,
    string DocumentNumber,
    string Status,
    long ProcessingSequence,
    bool IdempotentReplay,
    decimal TotalAmount = 0,
    string? RefundMethodCode = null,
    Guid? WorkSessionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? SettlementAmount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? ReceivableReversalAmount = null);

public sealed record SalesReturnUserIdentity(
    Guid UserId,
    Guid TenantId,
    Guid BusinessId,
    IReadOnlySet<string> Permissions,
    Guid? DeviceId = null);

public static class SalesReturnContractSerializer
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    public static string Serialize(SalesReturnDocumentPayload payload) =>
        JsonSerializer.Serialize(payload, Options);

    public static SalesReturnDocumentPayload Deserialize(string payload) =>
        JsonSerializer.Deserialize<SalesReturnDocumentPayload>(payload, Options)
        ?? throw new InvalidOperationException("The sales return payload is invalid.");
}
