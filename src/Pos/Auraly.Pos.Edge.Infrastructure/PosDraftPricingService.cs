using Auraly.BuildingBlocks.Domain.Identifiers;
using Auraly.BuildingBlocks.Domain.Money;

namespace Auraly.Pos.Edge.Infrastructure;

/// <summary>Mechanical draft repricing adapter; all pricing decisions belong to PromotionPriceResolver.</summary>
public sealed class PosDraftPricingService(PosCatalogStore catalog, PosDraftStore drafts)
{
    public async Task<PosDraft> RepriceAsync(
        DraftId draftId, Guid? customerId, Guid? partySiteId, CancellationToken ct = default)
    {
        var draft = await drafts.GetAsync(draftId, ct)
            ?? throw new KeyNotFoundException("The draft does not exist.");
        return await ApplyAsync(draft, customerId, partySiteId, draft.SelectedPriceChannelId, false, ct);
    }

    public async Task<PosDraft> SelectPriceChannelAsync(PosDraftScope scope, DraftId draftId,
        Guid? channelId, CancellationToken ct = default)
    {
        var draft = await drafts.GetAsync(draftId, ct)
            ?? throw new InvalidOperationException("La venta ya no está disponible.");
        if (draft.Scope != scope) throw new UnauthorizedAccessException("La venta no pertenece a esta sesión.");
        return await ApplyAsync(draft, draft.CustomerId, draft.CustomerPartySiteId, channelId, true, ct);
    }

    private async Task<PosDraft> ApplyAsync(PosDraft draft, Guid? customerId, Guid? partySiteId,
        Guid? channelId, bool changeChannel, CancellationToken ct)
    {
        var prices = await catalog.ResolvePricesAsync(
            draft.Lines.Select(line => new PosPriceLineRequest(
                line.LineId.ToString("D"), line.ProductId.Value, line.Quantity,
                changeChannel || !line.IsPriceOverridden)).ToArray(),
            customerId,
            ct, selectedChannelId:channelId);
        return await drafts.AssignCustomerAndPricesAsync(
            draft.DraftId,
            customerId,
            partySiteId,
            draft.Lines.Select(line =>
            {
                var price = prices[line.LineId.ToString("D")];
                if (!changeChannel && line.IsPriceOverridden)
                    return new PosDraftLinePriceUpdate(
                        line.LineId, line.BaseUnitPrice, line.UnitPrice, line.CurrencyCode,
                        line.PriceSource, line.PriceChannelId, line.PromotionDiscount);
                return new PosDraftLinePriceUpdate(
                    line.LineId,
                    MonetaryRounding.CeilingLineUnitPrice(price.BaseAmount),
                    MonetaryRounding.CeilingLineUnitPrice(price.ReferenceAmount ?? price.Amount),
                    price.CurrencyCode,
                    price.Source, price.PriceChannelId, price.PromotionDiscount);
            }).ToArray(),
            ct, draft.UpdatedAt, changeChannel, channelId);
    }
}
