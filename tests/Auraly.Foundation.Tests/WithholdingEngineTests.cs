using Auraly.Commerce.Taxation.Domain;
using Auraly.Commerce.Taxation.Application;
using Auraly.Commerce.Taxation.Contracts;

namespace Auraly.Foundation.Tests;

public sealed class WithholdingEngineTests
{
    private readonly Guid business = Guid.NewGuid();
    private readonly Guid purchase = Guid.NewGuid();
    private readonly Guid sale = Guid.NewGuid();
    private readonly Guid user = Guid.NewGuid();

    private WithholdingRule Rule(WithholdingKind kind = WithholdingKind.IncomeTax,
        decimal minimum = 0, decimal rate = 2.5m) =>
        WithholdingRule.Create(Guid.NewGuid(), business, 3, "TEST", "Retención", kind,
            kind == WithholdingKind.IndustryCommerce ? "11001" : null, rate, minimum, true, purchase, sale);

    private WithholdingCalculationSnapshot Calculate(WithholdingRule rule,
        params WithholdingAdjustmentRequest[] items) =>
        WithholdingService.Calculate(new WithholdingEngine(),
            new(business, new Dictionary<Guid, WithholdingRule> { [rule.RuleId] = rule }),
            WithholdingDirection.Purchase, 100_000m, 19_000m, items, user);

    [Fact]
    public void Empty_selection_does_not_read_catalog_or_apply_tax()
    {
        var plan = new WithholdingService(null!, new WithholdingEngine(), null!)
            .PrepareCalculationPlanAsync(Guid.NewGuid(), business, false, default);
        Assert.True(plan.IsCompletedSuccessfully);
        var result = Calculate(Rule());
        Assert.Empty(result.Lines);
        Assert.Equal(119_000m, result.NetAmount);
        Assert.Null(result.Adjustments);
    }

    [Theory]
    [InlineData(WithholdingKind.IncomeTax, 2.5, 2500)]
    [InlineData(WithholdingKind.Vat, 15, 2850)]
    [InlineData(WithholdingKind.IndustryCommerce, 0.966, 966)]
    public void Threshold_is_on_subtotal_and_account_is_directional(WithholdingKind kind, decimal rate, decimal amount)
    {
        var rule = Rule(kind, 100_000m, rate);
        var item = new WithholdingAdjustmentRequest(rule.RuleId, rule.Version, Guid.NewGuid());
        var result = Calculate(rule, item);
        Assert.Equal(amount, result.WithholdingTotal);
        Assert.Equal(119_000m - amount, result.NetAmount);
        Assert.Equal(purchase, Assert.Single(result.Lines).AccountId);
        var adjustment = Assert.Single(result.Adjustments!);
        Assert.Equal(user, adjustment.AdjustedByUserId);
        Assert.Equal(100_000m, adjustment.MinimumBase);
        var other = WithholdingService.Calculate(new WithholdingEngine(),
            new(business, new Dictionary<Guid, WithholdingRule> { [rule.RuleId] = rule }),
            WithholdingDirection.Sale, 100_000m, 19_000m, [item], user);
        Assert.Equal(sale, Assert.Single(other.Lines).AccountId);
        Assert.Equal(amount, other.WithholdingTotal);
    }

    [Fact]
    public void Below_minimum_or_override_requires_explanation()
    {
        var rule = Rule(minimum: 100_001m);
        var item = new WithholdingAdjustmentRequest(rule.RuleId, rule.Version, Guid.NewGuid());
        Assert.Throws<TaxationValidationException>(() => Calculate(rule, item));
        Assert.Throws<TaxationValidationException>(() => Calculate(rule with { MinimumBase = 0 }, item with { Amount = 123 }));
        var result = Calculate(rule, item with { Reason = "Base parcial", TaxableBase = 80_000m });
        Assert.Equal(2_000m, result.WithholdingTotal);
        Assert.Equal("Base parcial", Assert.Single(result.Adjustments!).Reason);
    }

    [Fact]
    public void Rejects_duplicate_stale_cross_business_and_inactive_selections()
    {
        var rule = Rule();
        var item = new WithholdingAdjustmentRequest(rule.RuleId, rule.Version, Guid.NewGuid());
        Assert.Throws<TaxationValidationException>(() => Calculate(rule, item, item with { ManualLineId = Guid.NewGuid() }));
        Assert.Throws<TaxationValidationException>(() => Calculate(rule, item with { RuleVersion = 2 }));
        Assert.Throws<TaxationValidationException>(() => Calculate(rule with { BusinessId = Guid.NewGuid() }, item));
        Assert.Throws<TaxationValidationException>(() => Calculate(rule with { IsActive = false }, item));
        Assert.Throws<TaxationValidationException>(() => Calculate(rule with { PurchaseAccountId = null }, item));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-1, 1)]
    [InlineData(19001, 1)]
    [InlineData(19000, 19001)]
    [InlineData(1, -1)]
    [InlineData(1, 0.001)]
    public void Invalid_vat_cannot_be_overridden(decimal basis, decimal amount)
    {
        var rule = Rule(WithholdingKind.Vat);
        Assert.Throws<TaxationValidationException>(() => Calculate(rule,
            new WithholdingAdjustmentRequest(rule.RuleId, rule.Version, Guid.NewGuid(), basis, amount, "Ajuste")));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    [InlineData(-1)]
    [InlineData(0.0000001)]
    public void Rejects_invalid_rate(decimal rate) => Assert.Throws<WithholdingRuleException>(() => Rule(rate: rate));

    [Fact]
    public void Requires_valid_city_and_account()
    {
        Assert.Throws<WithholdingRuleException>(() => WithholdingRule.Create(Guid.NewGuid(), business, 1,
            "ICA", "ICA", WithholdingKind.IndustryCommerce, null, 1, 0, true, purchase, null));
        Assert.Throws<WithholdingRuleException>(() => WithholdingRule.Create(Guid.NewGuid(), business, 1,
            "RF", "RF", WithholdingKind.IncomeTax, null, 1, 0, true, null, null));
    }
}
