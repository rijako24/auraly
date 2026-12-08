using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Auraly.BuildingBlocks.Domain.Identity;
using Auraly.BuildingBlocks.Domain.Documents;
using Auraly.Commerce.Taxation.Contracts;

namespace Auraly.Contracts.Sales;

public static class PosSaleDocumentTypes
{
    public const string Invoice = AuralyDocumentTypes.SalesInvoice;
    public const string Receipt = AuralyDocumentTypes.SalesReceipt;

    public static bool IsSupported(string value) => value is Invoice or Receipt;
    public static bool IsFiscal(string value) => value == Invoice;
}

public static class PosSaleRemoteStatuses
{
    public const string FiscalVerified = "FiscalVerified";
    public const string FiscalIntegrityConflict = "FiscalIntegrityConflict";
    public const string AlreadyProcessed = "AlreadyProcessed";
    public const string CommercialAccepted = "CommercialAccepted";
}

public static class SaleSourceModes
{
    public const string PosEdge = "PosEdge";
    public const string Online = "Online";
}

public sealed record PosSaleTaxContract(string Code, decimal Amount);

public static class PosSaleTaxSummary
{
    public static IReadOnlyList<PosSaleTaxContract> Calculate(IEnumerable<PosSaleTaxContract> productTaxes,
        IReadOnlyList<AppliedInvoiceCharge>? charges = null) =>
        productTaxes.Concat((charges ?? []).Where(charge => charge.InvoicedAmount > 0)
                .Select(charge => new PosSaleTaxContract(charge.TaxCode, charge.InvoicedTaxAmount)))
            .GroupBy(tax => tax.Code, StringComparer.Ordinal)
            .Select(group => new PosSaleTaxContract(group.Key, group.Sum(tax => tax.Amount)))
            .OrderBy(tax => tax.Code, StringComparer.Ordinal).ToArray();
}

public sealed record PosSaleLineContract(
    int LineNumber,
    Guid ProductId,
    string Description,
    string TaxCode,
    decimal Quantity,
    decimal UnitPrice,
    decimal DiscountAmount,
    decimal TaxAmount,
    decimal UntaxedAmount,
    decimal LineTotal,
    decimal TaxRate,
    decimal DocumentUnitCost,
    decimal PromotionDiscountAmount = 0m,
    bool IsGenericProductSnapshot = false,
    string ProductCodeSnapshot = "",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Guid? AddedByUserId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    DateTimeOffset? AddedAt = null);

public sealed record PosSalePaymentContract(
    int PaymentNumber,
    string MethodCode,
    decimal Amount,
    string? Reference,
    string? CardFranchiseCode = null,
    string? ApprovalNumber = null,
    Guid? BankAccountId = null,
    string? Notes = null,
    decimal? TenderedAmount = null,
    decimal RoundingAdjustment = 0m,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? PaymentMethodId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? PaymentMethodVersion = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? PaymentMethodCode = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? PaymentMethodName = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? AccountId = null)
{
    public decimal CollectedAmount => Amount + RoundingAdjustment;
}

public static class PosPaymentRoundingPolicy
{
    public static decimal Adjustment(decimal netAmount) =>
        decimal.Round(netAmount / 100m, 0, MidpointRounding.AwayFromZero) * 100m - netAmount;

    public static decimal RoundedTotal(decimal netAmount) =>
        netAmount + Adjustment(netAmount);

    public static bool IsValidAdjustment(decimal netAmount, IEnumerable<decimal> adjustments)
    {
        var values = adjustments.ToArray();
        return values.Count(value => value != 0m) <= 1 &&
            values.All(value => value is > -50m and <= 50m) &&
            (values.Length == 0 || values.Sum() == Adjustment(netAmount));
    }

    public static bool IsValid(
        decimal netAmount,
        IEnumerable<PosSalePaymentContract> payments) => IsValid(netAmount, payments, null);

    public static bool IsValid(
        decimal netAmount,
        IEnumerable<PosSalePaymentContract> payments,
        decimal? recordedRestaurantAdjustment)
    {
        // Only server-prepared restaurant receipts may supply their recorded
        // aggregate. Ordinary online/edge sales retain the single-rounding rule.
        var values = payments.ToArray();
        var adjustment = values.Sum(payment => payment.RoundingAdjustment);
        return (recordedRestaurantAdjustment.HasValue ||
                IsValidAdjustment(netAmount, values.Select(payment => payment.RoundingAdjustment))) &&
            values.All(payment => payment.CollectedAmount > 0m &&
                (payment.TenderedAmount is null ||
                 payment.MethodCode == "Cash" && payment.TenderedAmount >= payment.CollectedAmount)) &&
            (values.Length == 0 || adjustment == (recordedRestaurantAdjustment ?? Adjustment(netAmount)));
    }
}

public sealed record PosSaleDocumentNumberContract(
    Guid SeriesId,
    string DocumentType,
    string Prefix,
    string SeriesCode,
    long Consecutive,
    int Padding,
    string FullNumber);

public sealed record PosSaleFiscalSnapshotContract(
    Guid SeriesId,
    Guid FiscalAuthorizationId,
    string AuthorizationNumber,
    string DocumentType,
    string FiscalNumber,
    string Prefix,
    long Consecutive,
    DateTimeOffset IssuedAt,
    string SupplierTaxId,
    string CustomerIdentification,
    int Environment,
    string TechnicalKeyVersion,
    IReadOnlyList<PosSaleTaxContract> Taxes,
    decimal UntaxedAmount,
    decimal TaxAmount,
    decimal PayableAmount,
    string Cufe,
    string QrPayload,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    decimal PayableRoundingAmount = 0m);

public sealed record PosSaleCommercialSnapshotContract(
    string DocumentType,
    DateTimeOffset IssuedAt,
    string CustomerIdentification,
    IReadOnlyList<PosSaleTaxContract> Taxes,
    decimal UntaxedAmount,
    decimal TaxAmount,
    decimal PayableAmount,
    WithholdingCalculationSnapshot? Withholding = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    decimal PayableRoundingAmount = 0m,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? CustomerName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? CustomerAddress = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? CustomerPhone = null)
{
    public decimal NetPayableAmount =>
        Withholding is null
            ? PayableAmount
            : Withholding.NetAmount + PayableRoundingAmount;
}

public sealed record PosSaleUblAddressContract(
    string MunicipalityCode,
    string CityName,
    string DepartmentName,
    string DepartmentCode,
    string AddressLine,
    string CountryCode = "CO",
    string CountryName = "Colombia");

public sealed record PosSaleUblPartyContract(
    string Identification,
    string CheckDigit,
    string IdentificationTypeCode,
    string OrganizationTypeCode,
    string RegistrationName,
    string TradeName,
    string TaxResponsibilityCode,
    string TaxSchemeId,
    string TaxSchemeName,
    PosSaleUblAddressContract Address,
    string? Email = null,
    string? Telephone = null);

public sealed record PosSaleUblLineContract(
    int LineNumber,
    string ProductCode,
    string ProductCodeScheme,
    string UnitCode,
    string TaxName,
    decimal TaxPercent,
    string DiscountReasonCode = "00",
    string DiscountReason = "Descuento");

public sealed record PosSaleUblAuthorizationContract(
    string Number,
    DateOnly ValidFrom,
    DateOnly ValidUntil,
    string Prefix,
    long RangeStart,
    long RangeEnd);

public sealed record PosSaleUblSnapshotContract(
    Guid FiscalIssuerConfigurationId,
    string CurrencyCode,
    string InvoiceTypeCode,
    PosSaleUblPartyContract Supplier,
    PosSaleUblPartyContract Customer,
    PosSaleUblAuthorizationContract Authorization,
    string SoftwareIdentificationCode,
    IReadOnlyList<PosSaleUblLineContract> Lines,
    string PaymentFormCode,
    string PaymentMeansCode,
    DateOnly DueDate,
    string? PaymentReference);

public sealed record PosSaleCreditContract(
    Guid CustomerId,
    decimal Amount,
    DateTimeOffset DueDate,
    decimal? RemainingCredit = null,
    string? SoldByName = null,
    Guid? PartySiteId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? PaymentMethodId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PaymentMethodVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PaymentMethodCode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PaymentMethodName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? AccountId = null);

public sealed record PosCreditValidationRequest(
    Guid BusinessId,
    Guid CustomerId,
    decimal Amount,
    int? FiscalEnvironment = null,
    Guid? PartySiteId = null);

public sealed record PosCreditFiscalMaterial(
    Guid FiscalIssuerConfigurationId,
    string SoftwareIdentificationCode,
    PosSaleUblPartyContract Supplier,
    PosSaleUblPartyContract Customer);

public sealed record PosCreditValidationResult(
    Guid CustomerId,
    decimal Amount,
    decimal? AvailableCredit,
    bool IsAllowed,
    string? RejectionReason,
    PosCreditFiscalMaterial? FiscalMaterial = null,
    DateTimeOffset? DueDate = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? OverdueInvoiceCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? MaximumOverdueInvoices = null);

public static class PosSaleFiscalMappings
{
    public const string FinalConsumerIdentification = "222222222222";

    // DIAN annex 1.9, FAK21: the buyer's identifier has 3..30 characters.
    // A Colombian citizenship card is numeric; foreign identifiers may contain letters.
    public static string? DianCustomerIdentificationError(
        string? identification, string? identificationTypeCode)
    {
        if (string.IsNullOrWhiteSpace(identification) || identification.Length is < 3 or > 30)
            return "La identificación del adquirente debe tener entre 3 y 30 caracteres. Corrige el tercero antes de facturar.";
        if (identificationTypeCode == "13" && identification.Any(character => character is < '0' or > '9'))
            return "La cédula de ciudadanía del adquirente debe contener solo números. Corrige el tercero antes de facturar.";
        return null;
    }

    public static PosSaleUblPartyContract FinalConsumer(
        PosSaleUblAddressContract address, string? email = null, string? telephone = null) =>
        new(FinalConsumerIdentification, "0", "13", "2", "Consumidor final", "Consumidor final",
            "R-99-PN", "ZZ", "No aplica", address, email, telephone);

    public static PosSaleUblPartyContract DianCustomer(PosSaleUblPartyContract customer) =>
        customer.Identification == FinalConsumerIdentification
            ? FinalConsumer(customer.Address, customer.Email, customer.Telephone)
            : customer;

    public static string? DianIdentificationTypeCode(string identificationTypeCode) =>
        identificationTypeCode.Trim().ToUpperInvariant() switch
        {
            "CC" or "13" => "13",
            "CE" or "22" => "22",
            "TI" or "12" => "12",
            "NIT" or "31" => "31",
            "PA" or "41" => "41",
            "DE" or "42" => "42",
            "PPT" or "48" => "48",
            _ => null
        };

    public static string DianCheckDigit(
        string dianIdentificationTypeCode,
        string identification,
        string? storedCheckDigit)
    {
        if (!string.Equals(dianIdentificationTypeCode, "31", StringComparison.Ordinal))
            return string.IsNullOrWhiteSpace(storedCheckDigit) ? "0" : storedCheckDigit.Trim();
        if (!ColombianNit.TryCalculateVerificationDigit(
                identification?.Trim(), out var verificationDigit))
            throw new ArgumentException(
                "A DIAN NIT must contain between 3 and 15 digits.",
                nameof(identification));
        return verificationDigit.ToString();
    }

    public static string? PaymentMeansCode(string methodCode) => methodCode switch
    {
        "Cash" => "10",
        "DebitCard" => "49",
        "CreditCard" => "48",
        "Transfer" => "42",
        _ => null
    };

    public static string TaxName(string taxCode) => taxCode switch
    {
        "01" => "IVA",
        "04" => "INC",
        _ => "Impuesto"
    };
}

public sealed record PosSaleUploadRequest(
    Guid TenantId,
    Guid BusinessId,
    Guid WarehouseId,
    Guid DeviceId,
    Guid WorkSessionId,
    Guid SoldByUserId,
    Guid DocumentId,
    PosSaleDocumentNumberContract DocumentNumber,
    PosSaleCommercialSnapshotContract CommercialSnapshot,
    PosSaleFiscalSnapshotContract? FiscalSnapshot,
    IReadOnlyList<PosSaleLineContract> Lines,
    IReadOnlyList<PosSalePaymentContract> Payments,
    PosSaleUblSnapshotContract? UblSnapshot = null,
    Guid? CustomerId = null,
    string SourceMode = SaleSourceModes.PosEdge,
    Guid? SourceOrderId = null,
    PosSaleCreditContract? Credit = null,
    Guid? CustomerPartySiteId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<AppliedInvoiceCharge>? Charges = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Guid? TableId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    decimal RestaurantTipAmount = 0m,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    SaleCollectionMode CollectionMode = SaleCollectionMode.Session,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Guid? SellerId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Guid? CostCenterId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    Guid? OrderRecoveryClaimId = null);

public sealed record PosSaleUploadResponse(
    Guid ReceiptId,
    Guid DocumentId,
    string Status,
    string? CufeReceived,
    string? CufeCalculated,
    bool IsDuplicate,
    DateTimeOffset ReceivedAt,
    DateTimeOffset? ProcessedAt,
    string? Detail);

public static class PosSaleContractSerializer
{
    private static readonly JsonSerializerOptions Options = CreateOptions();

    public static string Serialize(PosSaleUploadRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return JsonSerializer.Serialize(request, Options);
    }

    public static PosSaleUploadRequest Deserialize(string payload) => Deserialize<PosSaleUploadRequest>(payload);

    public static TSnapshot Deserialize<TSnapshot>(string payload) where TSnapshot : class
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            throw new ArgumentException("A POS sale payload is required.", nameof(payload));
        }

        return JsonSerializer.Deserialize<TSnapshot>(payload, Options)
            ?? throw new JsonException("The POS sale payload is empty.");
    }

    public static byte[] Hash(PosSaleUploadRequest request) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(Serialize(request)));

    public static string HashHex(PosSaleUploadRequest request) =>
        Convert.ToHexString(Hash(request)).ToLowerInvariant();

    private static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = false,
            NumberHandling = JsonNumberHandling.Strict
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}

