namespace Auraly.Domain.Returns;

public sealed record SalesReturnAmounts(
    decimal DiscountAmount,
    decimal UntaxedAmount,
    decimal TaxAmount,
    decimal LineTotal);

public static class SalesReturnAmountCalculator
{
    public static SalesReturnAmounts AllocateValue(decimal amount, decimal remainingUntaxed, decimal remainingTax)
    {
        var remaining = remainingUntaxed + remainingTax;
        if (remainingUntaxed < 0 || remainingTax < 0 || amount <= 0 || amount > remaining)
            throw new ArgumentException("El valor de la nota supera el importe disponible de la venta.");
        var untaxed = Math.Clamp(decimal.Round(amount * remainingUntaxed / remaining, 4,
            MidpointRounding.AwayFromZero), Math.Max(0, amount - remainingTax), remainingUntaxed);
        return new(0m, untaxed, amount - untaxed, amount);
    }

    // A reversal of an uncollected sale cancels its logical tenders in their
    // original order. This does not allocate money received from the customer.
    public static IReadOnlyDictionary<int, decimal> AllocateUncollectedReversal(
        IReadOnlyDictionary<int, decimal> availablePayments, decimal amount)
    {
        if (amount <= 0 || availablePayments.Any(item => item.Key <= 0 || item.Value < 0) ||
            availablePayments.Values.Sum() < amount)
            throw new ArgumentException("El valor supera los recaudos pendientes de la venta.");
        var remaining = amount;
        var result = new Dictionary<int, decimal>();
        foreach (var payment in availablePayments.OrderBy(item => item.Key))
        {
            var reversed = decimal.Min(remaining, payment.Value);
            if (reversed > 0) result.Add(payment.Key, reversed);
            remaining -= reversed;
            if (remaining == 0) break;
        }
        return result;
    }

    public static decimal AllocatePaymentRounding(
        decimal originalUnrounded,
        decimal originalRounding,
        decimal alreadyReturnedUnrounded,
        decimal alreadyReturnedRounding,
        decimal returnUnrounded)
    {
        if (originalUnrounded <= 0 || returnUnrounded <= 0 ||
            alreadyReturnedUnrounded < 0 ||
            alreadyReturnedUnrounded + returnUnrounded > originalUnrounded)
            throw new ArgumentOutOfRangeException(nameof(returnUnrounded));

        var cumulativeUnrounded = alreadyReturnedUnrounded + returnUnrounded;
        var cumulativeRounding = cumulativeUnrounded == originalUnrounded
            ? originalRounding
            : decimal.Round(originalRounding * cumulativeUnrounded / originalUnrounded,
                4, MidpointRounding.AwayFromZero);
        return cumulativeRounding - alreadyReturnedRounding;
    }

    public static SalesReturnAmounts Calculate(
        decimal originalQuantity,
        decimal originalDiscount,
        decimal originalUntaxed,
        decimal originalTax,
        decimal originalTotal,
        decimal alreadyReturnedQuantity,
        decimal alreadyReturnedDiscount,
        decimal alreadyReturnedUntaxed,
        decimal alreadyReturnedTax,
        decimal alreadyReturnedTotal,
        decimal requestedQuantity,
        bool hasValueAdjustment = false)
    {
        if (originalQuantity <= 0) throw new ArgumentOutOfRangeException(nameof(originalQuantity));
        if (requestedQuantity <= 0) throw new ArgumentOutOfRangeException(nameof(requestedQuantity));
        if (alreadyReturnedQuantity < 0 || alreadyReturnedQuantity + requestedQuantity > originalQuantity)
            throw new ArgumentException("La cantidad acumulada de devoluciones excede la cantidad de la venta original.");
        if (new[] { originalDiscount, originalUntaxed, originalTax, originalTotal,
                    alreadyReturnedDiscount, alreadyReturnedUntaxed,
                    alreadyReturnedTax, alreadyReturnedTotal }.Any(value => value < 0))
            throw new ArgumentException("Los importes de la devolución no pueden ser negativos.");

        var completesLine = alreadyReturnedQuantity + requestedQuantity == originalQuantity;
        var discount = Amount(originalDiscount, alreadyReturnedDiscount, requestedQuantity,
            originalQuantity, completesLine);
        if (hasValueAdjustment)
        {
            var remainingTotal = originalTotal - alreadyReturnedTotal;
            var value = decimal.Round(remainingTotal * requestedQuantity / (originalQuantity - alreadyReturnedQuantity),
                4, MidpointRounding.AwayFromZero);
            return AllocateValue(value, originalUntaxed - alreadyReturnedUntaxed, originalTax - alreadyReturnedTax)
                with { DiscountAmount = discount };
        }
        return new SalesReturnAmounts(
            discount,
            Amount(originalUntaxed, alreadyReturnedUntaxed, requestedQuantity,
                originalQuantity, completesLine),
            Amount(originalTax, alreadyReturnedTax, requestedQuantity,
                originalQuantity, completesLine),
            Amount(originalTotal, alreadyReturnedTotal, requestedQuantity,
                originalQuantity, completesLine));
    }

    private static decimal Amount(
        decimal original,
        decimal alreadyReturned,
        decimal requestedQuantity,
        decimal originalQuantity,
        bool completesLine)
    {
        if (completesLine) return original - alreadyReturned;
        var amount = decimal.Round(
            original * requestedQuantity / originalQuantity,
            4,
            MidpointRounding.AwayFromZero);
        if (alreadyReturned + amount > original) return original - alreadyReturned;
        return amount;
    }
}
