namespace Auraly.Contracts.Pricing;

public static class PricingPermissionCodes
{
    public const string Read = "pricing.read";
    public const string ReadCostBasis = "pricing.cost-basis.read";
    public const string ReviewProposals = "pricing.proposals.review";
    public const string PreparePrices = "pricing.prices.prepare";
    public const string PublishPrices = "pricing.prices.publish";
    public const string BulkPublish = "pricing.bulk-publish";
    public const string ManageRounding = "pricing.rounding.manage";
    public const string ReadHistory = "pricing.history.read";
    public const string ReadSegments = "pricing.segments.read";
    public const string ManageSegments = "pricing.segments.manage";
}

public static class PriceInputModes
{
    public const string Margin = "Margin";
    public const string SalePrice = "SalePrice";
    public static bool IsSupported(string value) => value is Margin or SalePrice;
}

public static class PriceChannelStrategies
{
    public const string TieredProductPrice = "TieredProductPrice";
    public const string PercentageOverBasePrice = "PercentageOverBasePrice";
    public const string MarginOverLatestCost = "MarginOverLatestCost";
    public const string FixedMarginOverAverageCost = "FixedMarginOverAverageCost";
    public const string SellAtAverageCost = "SellAtAverageCost";
    public const string ProductMarginAdjustment = "ProductMarginAdjustment";

    public static bool IsSupported(string value) => value is
        TieredProductPrice or
        PercentageOverBasePrice or
        MarginOverLatestCost or
        FixedMarginOverAverageCost or
        SellAtAverageCost or
        ProductMarginAdjustment;
}

public static class PricingRoundingModes
{
    public const string Nearest = "Nearest";
    public const string Up = "Up";
    public const string Down = "Down";
    public static bool IsSupported(string value) => value is Nearest or Up or Down;
}

public sealed record PricingUserIdentity(
    Guid UserId,
    Guid TenantId,
    Guid BusinessId,
    IReadOnlySet<string> Permissions);

public sealed record PriceCalculationRequest(
    decimal CostBasisAmount,
    string InputMode,
    decimal? TargetMarginPercent,
    decimal? SalePrice,
    decimal RoundingIncrement = 1m,
    string RoundingMode = PricingRoundingModes.Nearest,
    decimal SalesTaxRate = 0m);

public sealed record PriceCalculationResult(
    decimal CostBasisAmount,
    string InputMode,
    decimal? TargetMarginPercent,
    decimal UnroundedSalePrice,
    decimal RoundedSalePrice,
    decimal? EffectiveMarginPercent,
    decimal RoundingIncrement,
    string RoundingMode);

public sealed record PriceRevisionQuery(
    int Page = 1,
    int PageSize = 25,
    string? Search = null,
    string? Status = null,
    Guid? SupplierId = null,
    Guid? SourceDocumentId = null);

public sealed record PriceRevisionListItem(
    Guid ProposalId,
    Guid ProductId,
    string ProductCode,
    string ProductName,
    Guid SourceDocumentId,
    int SourceLineNumber,
    string SupplierName,
    decimal? PreviousObservedUnitCost,
    decimal ObservedUnitCost,
    decimal CurrentSalePrice,
    DateTimeOffset? CurrentPricePublishedAt,
    decimal? CurrentMarginPercent,
    decimal? TargetMarginPercent,
    decimal SuggestedSalePrice,
    decimal SalesTaxRate,
    decimal? EffectiveMarginAfterRounding,
    string Status,
    DateTimeOffset CreatedAt,
    string ConcurrencyToken,
    string Origin,
    decimal? AverageUnitCost,
    decimal? LatestUnitCost,
    decimal? LatestLandedUnitCost,
    string? CostBasisType = null);

public sealed record PriceRevisionPage(
    IReadOnlyList<PriceRevisionListItem> Items,
    int Page,
    int PageSize,
    int TotalCount)
{
    public int TotalPages => TotalCount == 0 ? 0 :
        (int)Math.Ceiling(TotalCount / (decimal)PageSize);
}

public sealed record ReviewPriceProposalRequest(
    string InputMode,
    decimal? TargetMarginPercent,
    decimal? SalePrice,
    decimal RoundingIncrement,
    string RoundingMode,
    string ConcurrencyToken);

public sealed record ReviewedPricePreparation(
    Guid ProposalId,
    Guid ProductId,
    decimal PreparedAmount,
    decimal? TargetMarginPercent,
    decimal? EffectiveMarginPercent,
    string Status,
    string ConcurrencyToken);

public sealed record PricePublicationFilter(
    string? Search,
    Guid? SupplierId,
    Guid? SourceDocumentId);

public sealed record PublishPricesRequest(
    IReadOnlyList<Guid>? ProductIds = null,
    PricePublicationFilter? AllMatching = null);

public sealed record ProductPriceSnapshot(decimal Price, decimal? Cost, decimal? MarginPercent);
public sealed record ProductPublicationComparison(ProductPriceSnapshot? Published, ProductPriceSnapshot Pending);

public sealed record ProductPricingContext(
    Guid ProductId,
    string ProductName,
    decimal PreparedSalePrice,
    decimal PublicSalePrice,
    decimal? CostBasisAmount,
    string? CostBasisOrigin,
    decimal? CurrentMarginPercent,
    decimal SalesTaxRate,
    decimal RoundingIncrement,
    string RoundingMode,
    bool IsCostLinked,
    Guid? CostSourceProductId,
    string? CostSourceProductName,
    decimal? CostFactor,
    string InputMode,
    ProductPublicationComparison? PublicationComparison = null);

public sealed record PublishProductPriceRequest(
    string InputMode,
    decimal? TargetMarginPercent,
    decimal? SalePrice,
    decimal RoundingIncrement = 1m,
    string RoundingMode = PricingRoundingModes.Nearest,
    decimal? CostBasisAmount = null);

public sealed record PreparedProductPrice(
    Guid ProductPriceId,
    Guid ProductId,
    decimal PreparedAmount,
    decimal PublicAmount,
    decimal? CostBasisAmount,
    decimal? EffectiveMarginPercent,
    DateTimeOffset SavedAt);
public sealed record RejectPriceProposalRequest(string ConcurrencyToken, string? Reason);

public sealed record PublishedPrice(
    Guid ProductPriceId,
    Guid ProposalId,
    Guid ProductId,
    decimal Amount,
    decimal? EffectiveMarginPercent,
    long CatalogCursor,
    DateTimeOffset PublishedAt);

public sealed record PublishPricesResult(IReadOnlyList<PublishedPrice> Items, long CatalogCursor);

public sealed record ProductPriceHistoryItem(
    Guid ActivityId,
    Guid ProductId,
    string ActivityType,
    string Origin,
    string Status,
    decimal PublicAmount,
    decimal PreparedAmount,
    decimal? CostBasisAmount,
    string? CostBasisType,
    decimal? TargetMarginPercent,
    decimal? EffectiveMarginPercent,
    string? InputMode,
    decimal? RoundingIncrement,
    string? RoundingMode,
    Guid? SourceDocumentId,
    int? SourceLineNumber,
    Guid? SourceProductId,
    Guid? UserId,
    string UserName,
    DateTimeOffset OccurredAt);

public sealed record ProductPriceHistoryPage(
    IReadOnlyList<ProductPriceHistoryItem> Items,
    int Page,
    int PageSize,
    int TotalCount)
{
    public int TotalPages => TotalCount == 0 ? 0 :
        (int)Math.Ceiling(TotalCount / (decimal)PageSize);
}

public sealed record PriceChannelProductReport(
    Guid PriceChannelId,
    string Code,
    string Name,
    string Strategy,
    bool IsActive,
    IReadOnlyList<PriceChannelProductReportRow> Items);

public sealed record PriceChannelProductReportRow(
    Guid ProductId,
    string ProductCode,
    string ProductName,
    decimal MinimumQuantity,
    decimal PublicAmount,
    decimal ChannelAmount,
    string CurrencyCode,
    string PriceSource);
