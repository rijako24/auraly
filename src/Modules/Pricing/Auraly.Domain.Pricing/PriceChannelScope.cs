namespace Auraly.Domain.Pricing;

public sealed record PriceChannelSite(Guid Id, bool SharesProductPrices);

public sealed record PriceChannelScope(string Kind, IReadOnlyList<Guid> BusinessIds)
{
    public Guid? IndependentBusinessId => Kind == "Independent" ? BusinessIds.Single() : null;

    public static PriceChannelScope? Resolve(
        bool tiered, Guid currentBusinessId, IReadOnlyCollection<PriceChannelSite> activeSites,
        IReadOnlyList<Guid>? selectedIds)
    {
        var current = activeSites.SingleOrDefault(site => site.Id == currentBusinessId);
        if (current is null) return null;
        if (!tiered && selectedIds is null)
            return new("All", activeSites.Select(site => site.Id).ToArray());

        var shared = activeSites.Where(site => site.SharesProductPrices).Select(site => site.Id).ToHashSet();
        var ids = selectedIds ?? (current.SharesProductPrices ? shared.ToArray() : [current.Id]);
        var selection = ids.ToHashSet();
        if (selection.Count == 0 || selection.Count != ids.Count ||
            !selection.IsSubsetOf(activeSites.Select(site => site.Id))) return null;
        if (!tiered) return new("Selected", ids);
        if (selection.SetEquals(shared)) return new("Shared", ids);
        if (ids.Count == 1 && !shared.Contains(ids[0])) return new("Independent", ids);
        return null;
    }
}
