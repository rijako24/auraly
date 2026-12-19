using Auraly.Commerce.Taxation.Contracts;
using Auraly.Commerce.Taxation.Domain;
using Auraly.BuildingBlocks.Application.Synchronization;

namespace Auraly.Commerce.Taxation.Application;
public interface IWithholdingRuleStore
{
    Task<AppliedWithholdingReportView> ListAppliedAsync(
        Guid tenantId, Guid businessId, DateOnly from, DateOnly to,
        int page, int pageSize, CancellationToken ct, bool sales);
    Task<IReadOnlyList<WithholdingRule>> ListAsync(Guid tenantId, Guid businessId, bool includeInactive, CancellationToken ct);
    Task<WithholdingRule> SaveVersionAsync(Guid tenantId, Guid userId, Guid? ruleId, WithholdingRule proposed, CancellationToken ct);
    Task<CounterpartyTaxProfileView?> GetProfileAsync(
        Guid tenantId, Guid businessId, Guid counterpartyId, CancellationToken ct);
    Task<CounterpartyTaxProfileView> SaveProfileAsync(
        Guid tenantId, Guid userId, SaveCounterpartyTaxProfileRequest request, CancellationToken ct);
    Task<IReadOnlySet<string>> GetActiveResponsibilityCodesAsync(CancellationToken ct);
}

public sealed record WithholdingCalculationPlan(
    Guid BusinessId, IReadOnlyDictionary<Guid, WithholdingRule> Rules);

public sealed class WithholdingService(
    IWithholdingRuleStore store,
    WithholdingEngine engine,
    IPosSynchronizationOutboxDispatcher synchronization)
{
    public Task<AppliedWithholdingReportView> ListAppliedAsync(
        TaxationUserIdentity user, DateOnly from, DateOnly to,
        int page, int pageSize, CancellationToken ct = default, bool sales = false)
    {
        Require(user, TaxationPermissionCodes.ViewWithholdingRules);
        if (to < from || to.DayNumber - from.DayNumber > 365 || to == DateOnly.MaxValue ||
            page is < 1 or > 100000 || pageSize is < 1 or > 100)
            throw new TaxationValidationException("Indica un rango de hasta un año, página y tamaño válidos.");
        return store.ListAppliedAsync(user.TenantId, user.BusinessId, from, to, page, pageSize, ct, sales);
    }

    public async Task<IReadOnlyList<WithholdingRuleView>> ListAsync(
        TaxationUserIdentity user, bool includeInactive, CancellationToken ct = default)
    {
        if (includeInactive || !user.Permissions.Contains(TaxationPermissionCodes.ManageWithholdingRules))
            Require(user, TaxationPermissionCodes.ViewWithholdingRules);
        return (await store.ListAsync(user.TenantId, user.BusinessId, includeInactive, ct))
            .Select(ToView).ToArray();
    }

    public async Task<WithholdingRuleView> SaveAsync(
        TaxationUserIdentity user, Guid? ruleId, SaveWithholdingRuleRequest request,
        CancellationToken ct = default)
    {
        Require(user, TaxationPermissionCodes.ManageWithholdingRules);
        if (request.BusinessId != user.BusinessId)
            throw new TaxationForbiddenException("La regla pertenece a otra sede.");
        if (ruleId.HasValue != request.Version.HasValue || request.Version is < 1 or int.MaxValue)
            throw new TaxationValidationException("Verifica la versión de la retención.");
        var proposed = WithholdingRule.Create(
            ruleId ?? Guid.NewGuid(), user.BusinessId, (request.Version ?? 0) + 1,
            request.Code, request.Name, Parse<WithholdingKind>(request.Kind, "tipo de retención"),
            request.JurisdictionCode, request.Rate, request.MinimumBase,
            request.IsActive, request.PurchaseAccountId, request.SaleAccountId);
        var saved = ToView(await store.SaveVersionAsync(
            user.TenantId, user.UserId, ruleId, proposed, ct));
        await synchronization.DispatchPendingAsync(
                user.TenantId, user.BusinessId, CancellationToken.None);
        return saved;
    }

    public async Task<CounterpartyTaxProfileView?> GetProfileAsync(
        TaxationUserIdentity user, Guid counterpartyId, CancellationToken ct = default)
    {
        if (!user.Permissions.Contains(TaxationPermissionCodes.ManageWithholdingRules))
            Require(user, TaxationPermissionCodes.ViewWithholdingRules);
        if (counterpartyId == Guid.Empty)
            throw new TaxationValidationException("Se requiere un tercero válido.");
        return await store.GetProfileAsync(
            user.TenantId, user.BusinessId, counterpartyId, ct);
    }

    public async Task<CounterpartyTaxProfileView> SaveProfileAsync(
        TaxationUserIdentity user, SaveCounterpartyTaxProfileRequest request,
        CancellationToken ct = default)
    {
        Require(user, TaxationPermissionCodes.ManageWithholdingRules);
        if (request.BusinessId != user.BusinessId || request.CounterpartyId == Guid.Empty)
            throw new TaxationForbiddenException("El perfil tributario pertenece a otra sede.");
        if (request.Responsibilities is null)
            throw new TaxationValidationException("Selecciona las responsabilidades tributarias.");
        if (request.Responsibilities.Count > 20)
            throw new TaxationValidationException("Se permiten máximo 20 responsabilidades tributarias.");
        if (request.Responsibilities.Any(value => value?.Trim().Length > 32))
            throw new TaxationValidationException("Cada responsabilidad tributaria admite máximo 32 caracteres.");
        if (request.Withholdings is { } choices && (choices.Count > 3 ||
            choices.Any(choice => choice is null || choice.Kind is not ("IncomeTax" or "Vat" or "IndustryCommerce") ||
                choice.Mode is not ("AboveBase" or "Always" or "SelfWithholding" or "NotApplicable") ||
                choice.RuleId == Guid.Empty || choice.RuleId.HasValue != (choice.Mode is "AboveBase" or "Always")) ||
            choices.DistinctBy(choice => choice.Kind).Count() != choices.Count))
            throw new TaxationValidationException("Selecciona una modalidad y una retención válida por impuesto.");
        var normalized = request with
        {
            Responsibilities = await ValidateResponsibilitiesAsync(request.Responsibilities, ct),
            JurisdictionCode = string.IsNullOrWhiteSpace(request.JurisdictionCode)
                ? null : request.JurisdictionCode.Trim().ToUpperInvariant()
        };
        if (normalized.JurisdictionCode?.Length > 16)
            throw new TaxationValidationException(
                "El código de jurisdicción admite máximo 16 caracteres.");
        var saved = await store.SaveProfileAsync(
            user.TenantId, user.UserId, normalized, ct);
        await synchronization.DispatchTenantPendingAsync(
            user.TenantId, CancellationToken.None);
        return saved;
    }

    private async Task<IReadOnlyCollection<string>> ValidateResponsibilitiesAsync(
        IEnumerable<string> values, CancellationToken ct)
    {
        var normalized = values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(Normalize)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var active = await store.GetActiveResponsibilityCodesAsync(ct);
        var invalid = normalized.Where(value => !active.Contains(value)).ToArray();
        if (invalid.Length > 0)
            throw new TaxationValidationException(
                $"Las responsabilidades tributarias no existen o están inactivas: {string.Join(", ", invalid)}.");
        return normalized;
    }

    public async Task<WithholdingCalculationPlan> PrepareCalculationPlanAsync(
        Guid tenantId, Guid businessId, bool hasSelections, CancellationToken ct)
    {
        if (!hasSelections) return new(businessId, new Dictionary<Guid, WithholdingRule>());
        var rules = await store.ListAsync(tenantId, businessId, false, ct);
        return new(businessId, rules.ToDictionary(rule => rule.RuleId));
    }

    public WithholdingCalculationSnapshot Calculate(WithholdingCalculationPlan plan,
        WithholdingDirection direction, decimal subtotal, decimal vat,
        IReadOnlyList<WithholdingAdjustmentRequest>? selections, Guid userId)
        => Calculate(engine, plan, direction, subtotal, vat, selections, userId);

    // Online and enrolled registers share selection validation and the immutable snapshot.
    public static WithholdingCalculationSnapshot Calculate(WithholdingEngine calculator,
        WithholdingCalculationPlan plan, WithholdingDirection direction, decimal subtotal, decimal vat,
        IReadOnlyList<WithholdingAdjustmentRequest>? selections, Guid userId)
    {
        if (selections is { Count: > 0 } && (userId == Guid.Empty || selections.Any(item => item is null)))
            throw new TaxationValidationException("Verifica el usuario y las retenciones seleccionadas.");
        WithholdingCalculation result;
        try
        {
            result = calculator.Calculate(plan.BusinessId, direction, subtotal, vat,
                (selections ?? []).Select(item => new WithholdingSelection(item.RuleId, item.RuleVersion,
                    item.ManualLineId, item.TaxableBase, item.Amount, item.Reason)).ToArray(), plan.Rules);
        }
        catch (WithholdingRuleException error) { throw new TaxationValidationException(error.Message); }

        return new(result.GrossAmount, result.WithholdingTotal, result.NetAmount,
            result.Lines.Select(item => new WithholdingLineSnapshot(item.Rule.RuleId, item.Rule.Version,
                item.Rule.Code, item.Rule.Name, item.Rule.Kind.ToString(), item.Rule.BaseKind.ToString(),
                item.TaxableBase, item.Rule.Rate, item.Amount, item.Rule.JurisdictionCode, item.AccountId,
                item.LineId)).ToArray(),
            result.Lines.Count == 0 ? null : result.Lines.Select((item, index) => new WithholdingAdjustmentSnapshot(
                item.Rule.RuleId, item.Rule.Version, "Manual", null, null, item.TaxableBase, item.Amount,
                item.Reason, userId, item.LineId, item.AccountId, item.Rule.MinimumBase,
                selections![index].TaxableBase.HasValue, selections[index].Amount.HasValue)).ToArray());
    }

    private static WithholdingRuleView ToView(WithholdingRule rule) => new(
        rule.RuleId, rule.BusinessId, rule.Version, rule.Code, rule.Name, rule.Kind.ToString(),
        rule.BaseKind.ToString(), rule.JurisdictionCode, rule.Rate, rule.MinimumBase, rule.IsActive,
        rule.PurchaseAccountId, rule.SaleAccountId, rule.PurchaseAccountCode, rule.PurchaseAccountName,
        rule.SaleAccountCode, rule.SaleAccountName);

    private static T Parse<T>(string value, string field) where T : struct, Enum =>
        Enum.TryParse<T>(value, false, out var parsed) && Enum.IsDefined(parsed)
            ? parsed : throw new TaxationValidationException($"El valor indicado para «{field}» no está permitido.");
    private static string Normalize(string value) => value.Trim().ToUpperInvariant();
    private static void Require(TaxationUserIdentity user, string permission)
    {
        if (!user.Permissions.Contains(permission))
            throw new TaxationForbiddenException($"No tienes permiso para realizar esta acción.");
    }
}

public sealed class TaxationValidationException(string message) : Exception(message);
public sealed class TaxationForbiddenException(string message) : Exception(message);
public sealed class TaxationConflictException(string message) : Exception(message);
