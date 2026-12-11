using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Auraly.Contracts.Pricing;
using Auraly.Domain.Pricing;

namespace Auraly.Infrastructure.Persistence;

public sealed record PriceSegmentTierCost(decimal Amount, decimal SalesTaxRate,
    decimal? CurrentMarginPercent);

public sealed record PriceChannelTierInput(Guid ProductId, decimal Amount,
        decimal MinimumQuantity, decimal? TargetMarginPercent,
        bool AutoUpdatePrice, string? InputMode);
public sealed record NormalizedTierItem(Guid ProductId, decimal Amount,
        decimal MinimumQuantity, decimal? TargetMarginPercent, bool AutoUpdatePrice, decimal? CostBasisAmount, decimal SalesTaxRate);

public static class SqlPriceSegmentCostStore
{
    public static async Task<Dictionary<Guid, PriceSegmentTierCost>> LoadAsync(
        SqlConnection connection, SqlTransaction? transaction, Guid businessId,
        IReadOnlyCollection<Guid> productIds, DateTimeOffset asOf, CancellationToken ct)
    {
        await using var command = new SqlCommand("""
            WITH Requested AS (
              SELECT DISTINCT TRY_CONVERT(uniqueidentifier,[value]) ProductId
              FROM OPENJSON(@ProductIdsJson)
            )
            SELECT product.ProductId,
              COALESCE(CASE WHEN costLink.ProductLinkId IS NOT NULL
                THEN ROUND(parentCost.CostBasisAmount*costLink.PriceFactor,6)
                ELSE COALESCE(CASE WHEN preparation.PreparationOrigin=N'Composition' THEN preparation.CostBasisAmount END,
                    price.CostBasisAmount,preparation.CostBasisAmount,latestCost.LatestUnitCost) END,0),
              COALESCE(tax.Rate,0),
              COALESCE(preparation.EffectiveMarginPercent,price.EffectiveMarginPercent)
            FROM Requested requested
            JOIN dbo.Businesses businessValue ON businessValue.BusinessId=@BusinessId
            JOIN dbo.Products product ON product.ProductId=requested.ProductId
              AND product.TenantId=businessValue.TenantId AND product.IsActive=1
            LEFT JOIN dbo.TaxProfiles tax ON tax.TaxProfileId=product.TaxProfileId
              AND tax.TenantId=businessValue.TenantId AND tax.IsActive=1
            LEFT JOIN dbo.ProductLinks costLink ON costLink.TenantId=businessValue.TenantId
              AND costLink.ChildProductId=product.ProductId
              AND costLink.SharesPrice=1 AND costLink.IsActive=1
            OUTER APPLY (
              SELECT TOP(1) value.CostBasisAmount,value.EffectiveMarginPercent
              FROM dbo.ProductPrices value
              WHERE value.BusinessId=@BusinessId AND value.ProductId=product.ProductId
                AND (value.IsActive=1 OR value.ValidUntil IS NOT NULL)
                AND value.ValidFrom<=@AsOf
                AND (value.ValidUntil IS NULL OR value.ValidUntil>@AsOf)
              ORDER BY value.ValidFrom DESC,value.ProductPriceId
            ) price
            OUTER APPLY (
              SELECT TOP(1) value.CostBasisAmount,value.EffectiveMarginPercent,value.PreparationOrigin
              FROM dbo.ProductPricePreparations value
              WHERE value.BusinessId=@BusinessId AND value.ProductId=product.ProductId
                AND value.Status=N'Pending'
              ORDER BY value.PreparedAt DESC,value.ProductPricePreparationId DESC
            ) preparation
            OUTER APPLY (
              SELECT TOP(1) latest.LatestUnitCost
              FROM dbo.SupplierProductLatestCosts latest
              LEFT JOIN dbo.SupplierProducts association
                ON association.TenantId=businessValue.TenantId
                AND association.SupplierId=latest.SupplierId
                AND association.ProductId=latest.ProductId
              WHERE latest.ProductId=product.ProductId
                AND (businessValue.SharesProductPrices=1 AND latest.BusinessId IN (
                       SELECT shared.BusinessId FROM dbo.Businesses shared
                       WHERE shared.TenantId=businessValue.TenantId
                         AND shared.SharesProductPrices=1 AND shared.IsActive=1)
                     OR businessValue.SharesProductPrices=0
                       AND latest.BusinessId=@BusinessId)
              ORDER BY CASE WHEN association.IsPrimary=1 AND association.IsActive=1
                THEN 0 ELSE 1 END,latest.ObservedAt DESC,latest.SupplierId
            ) latestCost
            OUTER APPLY (
              SELECT COALESCE(CASE WHEN parentPreparation.PreparationOrigin=N'Composition' THEN parentPreparation.CostBasisAmount END,
                parentPrice.CostBasisAmount,parentPreparation.CostBasisAmount,
                parentLatest.LatestUnitCost) CostBasisAmount
              FROM (SELECT 1 AS Anchor) source
              OUTER APPLY (
                SELECT TOP(1) value.CostBasisAmount,value.PreparationOrigin
                FROM dbo.ProductPricePreparations value
                WHERE value.BusinessId=@BusinessId
                  AND value.ProductId=costLink.ParentProductId
                  AND value.Status=N'Pending'
                ORDER BY value.PreparedAt DESC,value.ProductPricePreparationId DESC
              ) parentPreparation
              OUTER APPLY (
                SELECT TOP(1) value.LatestUnitCost
                FROM dbo.SupplierProductLatestCosts value
                WHERE value.BusinessId=@BusinessId
                  AND value.ProductId=costLink.ParentProductId
                ORDER BY value.ObservedAt DESC,value.SupplierId
              ) parentLatest
              OUTER APPLY (
                SELECT TOP(1) value.CostBasisAmount
                FROM dbo.ProductPrices value
                WHERE value.BusinessId=@BusinessId
                  AND value.ProductId=costLink.ParentProductId
                  AND (value.IsActive=1 OR value.ValidUntil IS NOT NULL)
                  AND value.ValidFrom<=@AsOf
                  AND (value.ValidUntil IS NULL OR value.ValidUntil>@AsOf)
                ORDER BY value.ValidFrom DESC,value.ProductPriceId
              ) parentPrice
            ) parentCost;
            """, connection, transaction);
        command.Parameters.AddWithValue("@BusinessId", businessId);
        var referenceTime = command.Parameters.Add("@AsOf", SqlDbType.DateTimeOffset);
        referenceTime.Scale = 7;
        referenceTime.Value = asOf;
        command.Parameters.AddWithValue("@ProductIdsJson",
            JsonSerializer.Serialize(productIds));
        var costs = new Dictionary<Guid, PriceSegmentTierCost>();
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                costs.Add(reader.GetGuid(0), new(reader.GetDecimal(1), reader.GetDecimal(2),
                    reader.IsDBNull(3) ? null : reader.GetDecimal(3)));
        return costs;
    }

    public static async Task<IReadOnlyList<NormalizedTierItem>?> NormalizeTierItemsAsync(
        SqlConnection connection, SqlTransaction transaction, Guid businessId,
        IReadOnlyList<PriceChannelTierInput> inputs, DateTimeOffset asOf, CancellationToken ct)
    {
        if (inputs.Count == 0) return [];
        var costs = await SqlPriceSegmentCostStore.LoadAsync(connection, transaction, businessId,
            inputs.Select(item => item.ProductId).Distinct().ToArray(), asOf, ct);
        return Normalize(inputs, costs);
    }

    public static IReadOnlyList<NormalizedTierItem>? Normalize(
        IReadOnlyList<PriceChannelTierInput> inputs, IReadOnlyDictionary<Guid, PriceSegmentTierCost> costs)
    {
        if (inputs.Any(item => !costs.ContainsKey(item.ProductId))) return null;

        var result = new List<NormalizedTierItem>(inputs.Count);
        foreach (var input in inputs)
        {
            var costInfo = costs[input.ProductId];
            var cost = costInfo.Amount;
            if (input.MinimumQuantity <= 0 || input.MinimumQuantity > 9999999999999.999999m ||
                decimal.Round(input.MinimumQuantity, 6) != input.MinimumQuantity ||
                input.InputMode != PriceInputModes.Margin && input.Amount <= 0 ||
                input.InputMode is not (null or PriceInputModes.SalePrice or PriceInputModes.Margin))
                return null;
            decimal amount;
            decimal? margin;
            try
            {
                if (input.InputMode == PriceInputModes.Margin)
                {
                    if (cost <= 0 || input.TargetMarginPercent is null or < 0 or >= 100)
                        return null;
                    margin = input.TargetMarginPercent;
                    amount = PriceMargin.CalculateGrossSalePrice(cost, margin.Value,
                        costInfo.SalesTaxRate);
                }
                else
                {
                    amount = input.Amount;
                    margin = cost > 0 ? PriceMargin.CalculateMarginPercentFromGross(
                        cost, amount, costInfo.SalesTaxRate) : null;
                }
            }
            catch (OverflowException) { return null; }
            if (amount < cost || amount <= 0 || margin is < 0 ||
                amount > 999999999999999.9999m ||
                input.AutoUpdatePrice && (cost <= 0 || margin is null or < 0 or >= 100))
                return null;
            result.Add(new(input.ProductId, amount, input.MinimumQuantity,
                margin, input.AutoUpdatePrice, cost, costInfo.SalesTaxRate));
        }
        return result;
    }
}
