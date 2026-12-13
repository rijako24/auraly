using System.Text.Json;
using Auraly.Application.Sales;
using Auraly.BuildingBlocks.Domain.Money;
using Auraly.Contracts.Catalog;
using Auraly.Domain.Pricing;
using Auraly.Platform.Domain.Enums;
using Auraly.Platform.Domain.Pricing;
using Auraly.Platform.Domain.Promotions;
using Microsoft.Data.SqlClient;

namespace Auraly.Infrastructure.Persistence;

public sealed record CommercePriceRequest(string Key, Guid ProductId, decimal Quantity);
public sealed record CommercePriceResolution(
    Guid ProductId, decimal UnitPrice, string CurrencyCode, string PriceSource,
    Guid? PriceChannelId, decimal PromotionDiscount, decimal ReferenceUnitPrice);

public sealed partial class SqlOnlineSalesDraftStore
{
    public static async Task<IReadOnlyDictionary<string, CommercePriceResolution>> ResolveCommercePricesAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid businessId,
        Guid warehouseId,
        Guid? customerId,
        IReadOnlyCollection<CommercePriceRequest> requests,
        CancellationToken ct,
        bool independentLines = false, Guid? selectedChannelId = null)
    {
        var resolved = await ResolveProductPricesAsync(
            connection,transaction,businessId,warehouseId,customerId,
            requests.Select(value => new SalePriceRequest(
                value.Key,value.ProductId,value.Quantity)).ToArray(),ct,independentLines,
            selectedChannelId);
        return resolved.ToDictionary(
            pair => pair.Key,
            pair => new CommercePriceResolution(
                pair.Value.Input.ProductId!.Value,pair.Value.EffectiveUnitPrice,
                pair.Value.Input.CurrencyCode,pair.Value.PriceSource,
                pair.Value.PriceChannelId,pair.Value.DiscountAmount,
                pair.Value.ReferenceUnitPrice),
            StringComparer.OrdinalIgnoreCase);
    }

    private static async Task<IReadOnlyDictionary<string, PromotionPriceLineResult>> ResolveProductPricesAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid businessId,
        Guid warehouseId,
        Guid? customerId,
        IReadOnlyCollection<SalePriceRequest> requests,
        CancellationToken ct,
        bool independentLines = false, Guid? selectedChannelId = null)
    {
        if (requests.Count == 0)
            return new Dictionary<string, PromotionPriceLineResult>(StringComparer.OrdinalIgnoreCase);
        var channelConfiguration = await LoadChannelConfigurationAsync(
            connection,transaction,businessId,customerId,
            requests.Select(value => value.ProductId).Distinct().ToArray(),ct,
            selectedChannelId);
        var products = await ReadProductsAsync(
            connection,
            transaction,
            businessId,
            warehouseId,
            requests.Select(value => value.ProductId).Distinct().ToArray(),
            ct);
        var inputs = new List<CommercePriceLineInput>(requests.Count);
        foreach (var request in requests)
        {
            if (!products.TryGetValue(request.ProductId, out var product))
                throw new OnlineSalesDraftValidationException(
                    "El producto no está disponible para este negocio.");
            inputs.Add(new(
                request.Key, product.Name, product.UnitPrice, request.Quantity,
                new PriceChannelProductContext(
                    request.ProductId,product.ProductCategoryId,product.ProductBrandId,
                    product.ProductCategoryAncestorIds,product.CurrencyCode,product.UnitCost,product.LatestUnitCost,
                    product.TargetMarginPercent),
                EligibleForPromotion: request.EligibleForPromotion));
        }

        var configuration = await LoadPromotionConfigurationAsync(
            connection, transaction, businessId, ct);
        var resolvedLines = CommercePriceResolver.Resolve(
            inputs,
            new CommercePricePolicy(
                channelConfiguration.PriceChannelId,
                channelConfiguration.Channels,
                channelConfiguration.Tiers,
                channelConfiguration.Exclusions,
                configuration.AllowChannelCombination,
                configuration.Promotions),
            independentLines).Lines;
        return resolvedLines.ToDictionary(line => line.Input.Key, StringComparer.OrdinalIgnoreCase);
    }

    private static async Task RepriceDraftAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        DraftState state,
        Guid draftId,
        Guid? customerId,
        CancellationToken ct, bool resetManualPrices = false)
    {
        var lines = await ReadLineProductsAsync(connection, transaction, draftId, ct);
        if (lines.Count == 0)
        {
            await ExecuteAsync(connection, transaction,
                "DELETE sales.InvoiceChargeDraftSelections WHERE DraftId=@DraftId;",
                [P("@DraftId", draftId)], ct);
            return;
        }
        var prices = await ResolveProductPricesAsync(
            connection, transaction, state.BusinessId, state.WarehouseId, customerId,
            lines.Select(line => new SalePriceRequest(
                line.LineId.ToString("D"), line.ProductId, line.Quantity,
                resetManualPrices || line.PriceSource != "Manual")).ToArray(), ct,
            selectedChannelId: state.SelectedPriceChannelId);
        var updates = lines
            .Where(line => resetManualPrices || line.PriceSource != "Manual")
            .Select(line =>
            {
                var price = prices[line.LineId.ToString("D")];
                var publicUnitPrice = MonetaryRounding.CeilingLineUnitPrice(
                    price.ReferenceUnitPrice);
                var unitPrice = MonetaryRounding.CeilingLineUnitPrice(
                    TaxExclusive(publicUnitPrice, line.TaxRate));
                return new
                {
                    line.LineId,
                    BaseUnitPrice = price.Input.BaseUnitPrice,
                    UnitPrice = unitPrice,
                    PublicUnitPrice = publicUnitPrice,
                    PublicLineTotal = MonetaryRounding.RoundLineAmount(price.LineTotal),
                    price.Input.CurrencyCode,
                    price.PriceSource,
                    price.PriceChannelId,
                    PromotionDiscount = MonetaryRounding.RoundLineAmount(price.DiscountAmount)
                };
            })
            .ToArray();
        if (updates.Length == 0) return;
        await ExecuteAsync(connection, transaction, """
            UPDATE line
            SET BaseUnitPrice=input.BaseUnitPrice,UnitPrice=input.UnitPrice,
                PublicUnitPrice=input.PublicUnitPrice,
                PublicLineTotal=input.PublicLineTotal,
                CurrencyCode=input.CurrencyCode,PriceSource=input.PriceSource,
                PriceChannelId=input.PriceChannelId,
                DiscountAmount=0,PromotionDiscountAmount=input.PromotionDiscount
            FROM dbo.SalesDraftLines line
            INNER JOIN OPENJSON(@UpdatesJson) WITH(
              LineId uniqueidentifier '$.LineId',
              BaseUnitPrice decimal(18,2) '$.BaseUnitPrice',
              UnitPrice decimal(18,2) '$.UnitPrice',
              PublicUnitPrice decimal(18,2) '$.PublicUnitPrice',
              PublicLineTotal decimal(18,2) '$.PublicLineTotal',
              CurrencyCode nvarchar(3) '$.CurrencyCode',
              PriceSource nvarchar(24) '$.PriceSource',
              PriceChannelId uniqueidentifier '$.PriceChannelId',
              PromotionDiscount decimal(18,2) '$.PromotionDiscount') input
              ON input.LineId=line.SalesDraftLineId
            WHERE line.SalesDraftId=@DraftId;
            """,
            [P("@UpdatesJson", JsonSerializer.Serialize(updates)), P("@DraftId", draftId)], ct);
    }

    private static async Task<PromotionConfiguration> LoadPromotionConfigurationAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid businessId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT tenant.AllowPromotionChannelCombination
            FROM dbo.Businesses business
            JOIN dbo.Tenants tenant ON tenant.TenantId=business.TenantId
            WHERE business.BusinessId=@BusinessId;

            SELECT promotion.PromotionId,promotion.Name,promotion.Priority,promotion.IsCombinable,
                   promotion.CouponCode,promotion.CreatedAt,
                   COALESCE((
                     SELECT CONVERT(INT,c.ItemType) ItemType,c.ProductId,c.ServiceId,
                            c.ProductCategoryId,c.ServiceCategoryId,
                            c.MinQuantity MinimumQuantity,c.MinSubtotal MinimumSubtotal
                     FROM dbo.PromotionConditions c
                     WHERE c.PromotionId=promotion.PromotionId
                     ORDER BY c.PromotionConditionId FOR JSON PATH),N'[]'),
                   COALESCE((
                     SELECT CONVERT(INT,b.BenefitType) BenefitType,CONVERT(INT,b.TargetItemType) TargetItemType,
                            b.ProductId,b.ServiceId,b.ProductCategoryId,b.ServiceCategoryId,
                            b.DiscountPercentage,b.DiscountAmount,
                            b.FixedUnitPrice,b.AppliesToQuantity
                     FROM dbo.PromotionBenefits b
                     WHERE b.PromotionId=promotion.PromotionId
                     ORDER BY b.PromotionBenefitId FOR JSON PATH),N'[]')
            FROM dbo.Promotions promotion
            JOIN dbo.Businesses targetBusiness ON targetBusiness.BusinessId=@BusinessId
            WHERE promotion.TenantId=targetBusiness.TenantId
              AND (promotion.AppliesToAllBusinesses=1
                   OR EXISTS(SELECT 1 FROM pricing.PromotionBusinessScopes scope
                             WHERE scope.PromotionId=promotion.PromotionId AND scope.BusinessId=@BusinessId))
              AND promotion.IsActive=1
              AND (promotion.StartsAtUtc IS NULL OR promotion.StartsAtUtc<=SYSUTCDATETIME())
              AND (promotion.EndsAtUtc IS NULL OR promotion.EndsAtUtc>=SYSUTCDATETIME())
            ORDER BY promotion.Priority DESC,promotion.CreatedAt,promotion.PromotionId;
            """;
        command.Parameters.Add(P("@BusinessId", businessId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new OnlineSalesDraftValidationException("El negocio no tiene una configuración de precios válida.");
        var allowCombination = reader.GetBoolean(0);
        await reader.NextResultAsync(ct);
        var promotions = new List<PromotionRule>();
        while (await reader.ReadAsync(ct))
        {
            var conditions = JsonSerializer.Deserialize<PosPromotionCondition[]>(reader.GetString(6)) ?? [];
            var benefits = JsonSerializer.Deserialize<PosPromotionBenefit[]>(reader.GetString(7)) ?? [];
            promotions.Add(new(
                reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2), reader.GetBoolean(3),
                reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetDateTime(5),
                conditions.Select(value => new PromotionConditionRule(
                    (PromotionItemType)value.ItemType, value.ProductId, value.ServiceId,
                    value.MinimumQuantity, value.MinimumSubtotal,
                    value.ProductCategoryId, value.ServiceCategoryId)).ToArray(),
                benefits.Select(value => new PromotionBenefitRule(
                    (PromotionBenefitType)value.BenefitType, (PromotionItemType)value.TargetItemType,
                    value.ProductId, value.ServiceId, value.DiscountPercentage,
                    value.DiscountAmount, value.FixedUnitPrice, value.AppliesToQuantity,
                    value.ProductCategoryId, value.ServiceCategoryId)).ToArray()));
        }
        return new(allowCombination, promotions);
    }

    private static async Task<ChannelConfiguration> LoadChannelConfigurationAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        Guid businessId,
        Guid? customerId,
        IReadOnlyCollection<Guid> productIds,
        CancellationToken ct,
        Guid? selectedChannelId = null)
    {
        if (customerId is null && selectedChannelId is null)
            return new(null,[],[],[]);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DECLARE @SelectedPriceChannelId UNIQUEIDENTIFIER;
            DECLARE @TenantId UNIQUEIDENTIFIER=(SELECT TenantId FROM dbo.Businesses WHERE BusinessId=@BusinessId);
            SELECT @SelectedPriceChannelId=CASE WHEN (setting.ValidFrom IS NULL OR setting.ValidFrom<=SYSDATETIMEOFFSET())
                              AND (setting.ValidUntil IS NULL OR setting.ValidUntil>SYSDATETIMEOFFSET())
                        THEN setting.PriceChannelId END
            FROM dbo.Customers customer
            LEFT JOIN dbo.CustomerPricingSettings setting ON setting.CustomerId=customer.CustomerId
            WHERE @SelectedChannelId IS NULL AND customer.CustomerId=@CustomerId AND customer.TenantId=(SELECT TenantId FROM dbo.Businesses WHERE BusinessId=@BusinessId)
              AND customer.IsActive=1;

            IF @SelectedChannelId IS NOT NULL
              SET @SelectedPriceChannelId=@SelectedChannelId;

            IF @SelectedPriceChannelId IS NOT NULL AND NOT EXISTS (
                SELECT 1 FROM dbo.EffectivePriceChannelBusinesses
                WHERE PriceChannelId=@SelectedPriceChannelId AND BusinessId=@BusinessId AND TenantId=@TenantId)
                SET @SelectedPriceChannelId=NULL;
            SELECT @SelectedPriceChannelId;

            SELECT PriceChannelId,Strategy,Value FROM dbo.PriceChannels
            WHERE IsActive=1 AND TenantId=@TenantId AND PriceChannelId=@SelectedPriceChannelId;

            SELECT item.PriceChannelId,item.ProductId,item.MinimumQuantity,item.Amount,item.CurrencyCode
            FROM dbo.PriceChannelItems item
            JOIN dbo.PriceChannels channelValue ON channelValue.PriceChannelId=item.PriceChannelId
            WHERE channelValue.TenantId=@TenantId AND channelValue.IsActive=1 AND item.IsActive=1
              AND item.PriceChannelId=@SelectedPriceChannelId
              AND item.ProductId IN (
                SELECT TRY_CONVERT(UNIQUEIDENTIFIER,[value]) FROM OPENJSON(@ProductIdsJson));

            SELECT exclusion.PriceChannelId,exclusion.ProductId,
                   exclusion.ProductCategoryId,exclusion.ProductBrandId
            FROM dbo.PriceChannelExclusions exclusion
            JOIN dbo.PriceChannels channelValue ON channelValue.PriceChannelId=exclusion.PriceChannelId
            WHERE channelValue.TenantId=@TenantId AND channelValue.IsActive=1
              AND exclusion.PriceChannelId=@SelectedPriceChannelId
              AND (exclusion.ProductId IS NULL OR exclusion.ProductId IN (
                SELECT TRY_CONVERT(UNIQUEIDENTIFIER,[value]) FROM OPENJSON(@ProductIdsJson)));
            """;
        command.Parameters.AddRange([
            P("@BusinessId",businessId),P("@CustomerId",customerId),
            P("@SelectedChannelId",selectedChannelId),
            P("@ProductIdsJson",JsonSerializer.Serialize(productIds))]);
        await using var reader = await command.ExecuteReaderAsync(ct);
        Guid? channelId = null;
        if (await reader.ReadAsync(ct) && !reader.IsDBNull(0)) channelId=reader.GetGuid(0);
        var channels = new List<PriceChannelRule>();
        await reader.NextResultAsync(ct);
        while (await reader.ReadAsync(ct))
            channels.Add(new(reader.GetGuid(0),reader.GetString(1),reader.IsDBNull(2) ? null : reader.GetDecimal(2)));
        var tiers = new List<PriceChannelTierRule>();
        await reader.NextResultAsync(ct);
        while (await reader.ReadAsync(ct))
            tiers.Add(new(reader.GetGuid(0),reader.GetGuid(1),reader.GetDecimal(2),reader.GetDecimal(3),reader.GetString(4)));
        var exclusions = new List<PriceChannelExclusionRule>();
        await reader.NextResultAsync(ct);
        while (await reader.ReadAsync(ct))
            exclusions.Add(new(reader.GetGuid(0),reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),reader.IsDBNull(3) ? null : reader.GetGuid(3)));
        return new(channelId,channels,tiers,exclusions);
    }

    private sealed record SalePriceRequest(
        string Key, Guid ProductId, decimal Quantity, bool EligibleForPromotion = true);
    private sealed record PromotionConfiguration(
        bool AllowChannelCombination, IReadOnlyList<PromotionRule> Promotions);
    private sealed record ChannelConfiguration(
        Guid? PriceChannelId,
        IReadOnlyCollection<PriceChannelRule> Channels,
        IReadOnlyCollection<PriceChannelTierRule> Tiers,
        IReadOnlyCollection<PriceChannelExclusionRule> Exclusions);
}
