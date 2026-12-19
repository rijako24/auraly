using Auraly.Application.Sales;
using Auraly.Commerce.Taxation.Application;
using Auraly.Commerce.Taxation.Contracts;

namespace Auraly.Infrastructure.Persistence;

public sealed class OnlineSaleWithholdingCalculator(
    WithholdingService withholdings) : IOnlineSaleWithholdingCalculator
{
    public async Task<WithholdingCalculationSnapshot> CalculateAsync(
        Guid tenantId, OnlineSaleSettlementContext context, CancellationToken cancellationToken)
    {
        var gross = decimal.Round(context.TaxExclusiveAmount + context.VatAmount, 4, MidpointRounding.AwayFromZero);
        if (context.Selections is not { Count: > 0 }) return new(gross, 0m, gross, []);
        var plan = await withholdings.PrepareCalculationPlanAsync(tenantId, context.BusinessId, true, cancellationToken);
        try
        {
            var result = withholdings.Calculate(plan, Auraly.Commerce.Taxation.Domain.WithholdingDirection.Sale,
                context.TaxExclusiveAmount, context.EligibleVat ?? 0m, context.Selections, context.OperatorId);
            return result with { GrossAmount = gross, NetAmount = gross - result.WithholdingTotal };
        }
        catch (TaxationValidationException error) { throw new OnlineSalesDraftValidationException(error.Message); }
    }
}
