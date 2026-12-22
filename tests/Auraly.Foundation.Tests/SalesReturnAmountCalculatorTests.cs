using Auraly.Domain.Returns;

namespace Auraly.Foundation.Tests;

public sealed class SalesReturnAmountCalculatorTests
{
    [Fact]
    public void Uncollected_reversal_preserves_tender_order_and_exact_remaining_budget()
    {
        var result = SalesReturnAmountCalculator.AllocateUncollectedReversal(
            new Dictionary<int,decimal>{{2,20m},{1,3.3333m},{3,0m}},10m);
        Assert.Equal(3.3333m,result[1]);
        Assert.Equal(6.6667m,result[2]);
        Assert.Equal(10m,result.Values.Sum());
        Assert.Throws<ArgumentException>(() => SalesReturnAmountCalculator.AllocateUncollectedReversal(
            new Dictionary<int,decimal>{{1,2m}},2.0001m));
    }

    [Fact]
    public void Final_partial_return_uses_the_exact_original_remainder()
    {
        var result = SalesReturnAmountCalculator.Calculate(
            3m, 1m, 10m, 1.9m, 11.9m,
            2m, .6666m, 6.6666m, 1.2666m, 7.9332m,
            1m);

        Assert.Equal(.3334m, result.DiscountAmount);
        Assert.Equal(3.3334m, result.UntaxedAmount);
        Assert.Equal(.6334m, result.TaxAmount);
        Assert.Equal(3.9668m, result.LineTotal);
    }

    [Fact]
    public void Partial_quantity_after_a_value_note_uses_the_remaining_price_and_tax()
    {
        var partial = SalesReturnAmountCalculator.Calculate(
            2m, 0m, 100m, 19m, 119m, 0m, 0m, 20m, 3.8m, 23.8m, 1m, hasValueAdjustment: true);
        var final = SalesReturnAmountCalculator.Calculate(
            2m, 0m, 100m, 19m, 119m, 1m, 0m, 60m, 11.4m, 71.4m, 1m, hasValueAdjustment: true);

        Assert.Equal(new SalesReturnAmounts(0m, 40m, 7.6m, 47.6m), partial);
        Assert.Equal(partial, final);
    }

    [Fact]
    public void Cumulative_quantity_cannot_exceed_the_original_sale()
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            SalesReturnAmountCalculator.Calculate(
                3m, 0m, 30m, 5.7m, 35.7m,
                2m, 0m, 20m, 3.8m, 23.8m,
                2m));

        Assert.Contains("excede", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(30, "13.5", "16.5")]
    [InlineData(-40, "-18", "-22")]
    public void Partial_returns_allocate_the_original_payment_rounding_without_residual(
        int originalRounding, string firstExpected, string secondExpected)
    {
        const decimal original = 2770m;
        var first = SalesReturnAmountCalculator.AllocatePaymentRounding(
            original, originalRounding, 0m, 0m, 1246.5m);
        var second = SalesReturnAmountCalculator.AllocatePaymentRounding(
            original, originalRounding, 1246.5m, first, 1523.5m);

        Assert.Equal(decimal.Parse(firstExpected, System.Globalization.CultureInfo.InvariantCulture), first);
        Assert.Equal(decimal.Parse(secondExpected, System.Globalization.CultureInfo.InvariantCulture), second);
        Assert.Equal(original + originalRounding,
            1246.5m + first + 1523.5m + second);
    }

    [Fact]
    public void A_small_final_return_never_receives_the_entire_negative_rounding()
    {
        var first = SalesReturnAmountCalculator.AllocatePaymentRounding(
            11940m, -40m, 0m, 0m, 11930m);
        var last = SalesReturnAmountCalculator.AllocatePaymentRounding(
            11940m, -40m, 11930m, first, 10m);

        Assert.True(10m + last > 0m);
        Assert.Equal(11900m, 11930m + first + 10m + last);
    }
}
