using System.Text.Json.Serialization;

namespace Auraly.Commerce.Taxation.Contracts;

public static class TaxationPermissionCodes
{
    public const string ViewWithholdingRules = "commerce.taxation.withholdings.view";
    public const string ManageWithholdingRules = "commerce.taxation.withholdings.manage";
}

public static class WithholdingKinds
{
    public const string IncomeTax = "IncomeTax";
    public const string Vat = "Vat";
    public const string IndustryCommerce = "IndustryCommerce";
}

public static class WithholdingDirections
{
    public const string Purchase = "Purchase";
    public const string Sale = "Sale";
}
public static class WithholdingRecognitionMoments
{
    public const string Accrual = "Accrual";
    public const string Payment = "Payment";
}


public static class WithholdingBaseKinds
{
    public const string TaxExclusiveAmount = "TaxExclusiveAmount";
    public const string VatAmount = "VatAmount";
}

public sealed record TaxationUserIdentity(
    Guid TenantId, Guid BusinessId, Guid UserId, IReadOnlySet<string> Permissions);

public sealed record WithholdingRuleView(
    Guid RuleId, Guid BusinessId, int Version, string Code, string Name,
    string Kind, string BaseKind, string? JurisdictionCode, decimal Rate, decimal MinimumBase,
    bool IsActive, Guid? PurchaseAccountId, Guid? SaleAccountId,
    string? PurchaseAccountCode, string? PurchaseAccountName, string? SaleAccountCode, string? SaleAccountName);

public sealed record SaveWithholdingRuleRequest(
    Guid BusinessId, string Code, string Name, string Kind, string? JurisdictionCode,
    decimal Rate, decimal MinimumBase, bool IsActive, Guid? PurchaseAccountId, Guid? SaleAccountId,
    int? Version = null);

public sealed record CounterpartyTaxProfileView(
    Guid BusinessId, Guid CounterpartyId,
    IReadOnlyList<string> Responsibilities, string? JurisdictionCode,
    DateTimeOffset UpdatedAt);

public sealed record SaveCounterpartyTaxProfileRequest(
    Guid BusinessId, Guid CounterpartyId,
    IReadOnlyCollection<string> Responsibilities, string? JurisdictionCode);

public sealed record WithholdingLineSnapshot(
    Guid RuleId, int RuleVersion, string RuleCode, string Name, string Kind,
    string BaseKind, decimal TaxableBase, decimal Rate, decimal Amount,
    string? JurisdictionCode, Guid? AccountId = null, Guid? ManualLineId = null);

public sealed record WithholdingAdjustmentRequest(
    Guid RuleId, int RuleVersion, Guid ManualLineId, decimal? TaxableBase = null,
    decimal? Amount = null, string? Reason = null);

public sealed record WithholdingAdjustmentSnapshot(
    Guid RuleId, int RuleVersion, string Action, decimal? AutomaticTaxableBase,
    decimal? AutomaticAmount, decimal? TaxableBase, decimal? Amount,
    string Reason, Guid AdjustedByUserId, Guid? ManualLineId = null, Guid? AccountId = null,
    decimal? MinimumBase = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool HasExplicitBase = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool HasExplicitAmount = false);

public sealed record WithholdingCalculationSnapshot(
    decimal GrossAmount, decimal WithholdingTotal, decimal NetAmount,
    IReadOnlyList<WithholdingLineSnapshot> Lines,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<WithholdingAdjustmentSnapshot>? Adjustments = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ReviewHash = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ReviewBasisHash = null);

public sealed record AppliedWithholdingLineView(
    Guid DocumentId, string DocumentType, int LineNumber, DateTimeOffset RecognizedAt,
    string DocumentNumber, string SupplierName, string SupplierIdentification,
    string Kind, string Name, string RuleCode, string? JurisdictionCode,
    decimal TaxableBase, decimal Rate, decimal Amount, bool IsManual,
    string? DocumentTypeLabel = null, string? KindLabel = null);

public sealed record AppliedWithholdingReportView(
    DateOnly From, DateOnly To, int Page, int PageSize, long TotalCount,
    decimal IncomeTaxTotal, decimal VatTotal, decimal IndustryCommerceTotal,
    IReadOnlyList<AppliedWithholdingLineView> Items);
