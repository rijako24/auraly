namespace Auraly.Commerce.Taxation.Domain;

public enum WithholdingKind { IncomeTax, Vat, IndustryCommerce }
public enum WithholdingDirection { Purchase, Sale }
public enum WithholdingBaseKind { TaxExclusiveAmount, VatAmount }

public sealed record WithholdingRule(
    Guid RuleId, Guid BusinessId, int Version, string Code, string Name, WithholdingKind Kind,
    string? JurisdictionCode, decimal Rate, decimal MinimumBase, bool IsActive,
    Guid? PurchaseAccountId, Guid? SaleAccountId)
{
    public string? PurchaseAccountCode { get; init; }
    public string? PurchaseAccountName { get; init; }
    public string? SaleAccountCode { get; init; }
    public string? SaleAccountName { get; init; }

    public WithholdingBaseKind BaseKind => Kind == WithholdingKind.Vat
        ? WithholdingBaseKind.VatAmount : WithholdingBaseKind.TaxExclusiveAmount;

    public static WithholdingRule Create(
        Guid ruleId, Guid businessId, int version, string code, string name, WithholdingKind kind,
        string? jurisdictionCode, decimal rate, decimal minimumBase, bool isActive,
        Guid? purchaseAccountId, Guid? saleAccountId)
    {
        if (ruleId == Guid.Empty || businessId == Guid.Empty || version < 1 || !Enum.IsDefined(kind))
            throw new WithholdingRuleException("Identificación o versión de retención inválida.");
        if (string.IsNullOrWhiteSpace(code) || code.Trim().Length > 32 ||
            string.IsNullOrWhiteSpace(name) || name.Trim().Length > 120)
            throw new WithholdingRuleException("Indica un código de hasta 32 caracteres y un nombre de hasta 120.");
        // Rates persist as percentages, including ICA. Conversion from per mille is a display concern.
        if (rate is <= 0 or > 100 || decimal.Round(rate, 6) != rate)
            throw new WithholdingRuleException("La tarifa debe ser positiva, hasta el 100 % y con máximo seis decimales.");
        if (minimumBase is < 0 or >= 1_000_000_000_000_000m || decimal.Round(minimumBase, 4) != minimumBase)
            throw new WithholdingRuleException("La base mínima en pesos debe ser cero o un valor positivo válido.");
        var city = string.IsNullOrWhiteSpace(jurisdictionCode) ? null : jurisdictionCode.Trim();
        if (kind == WithholdingKind.IndustryCommerce && (city?.Length != 5 || !city.All(char.IsAsciiDigit)))
            throw new WithholdingRuleException("Selecciona el municipio de la ReteICA.");
        if (kind != WithholdingKind.IndustryCommerce && city is not null)
            throw new WithholdingRuleException("El municipio solo aplica a ReteICA.");
        if ((purchaseAccountId is null && saleAccountId is null) ||
            purchaseAccountId == Guid.Empty || saleAccountId == Guid.Empty)
            throw new WithholdingRuleException("Selecciona una cuenta para compras, ventas o ambas.");
        return new(ruleId, businessId, version, code.Trim().ToUpperInvariant(), name.Trim(),
            kind, city, rate, minimumBase, isActive, purchaseAccountId, saleAccountId);
    }
}

public sealed record WithholdingSelection(Guid RuleId, int RuleVersion, Guid LineId,
    decimal? TaxableBase, decimal? Amount, string? Reason);

public sealed record WithholdingCalculationLine(WithholdingRule Rule, Guid AccountId, Guid LineId,
    decimal TaxableBase, decimal Amount, string Reason);

public sealed record WithholdingCalculation(decimal GrossAmount, decimal WithholdingTotal,
    decimal NetAmount, IReadOnlyList<WithholdingCalculationLine> Lines);

public sealed class WithholdingEngine
{
    public WithholdingCalculation Calculate(Guid businessId, WithholdingDirection direction,
        decimal subtotal, decimal vat, IReadOnlyList<WithholdingSelection> selections,
        IReadOnlyDictionary<Guid, WithholdingRule> catalog)
    {
        if (businessId == Guid.Empty || !Enum.IsDefined(direction) || subtotal < 0 || vat < 0 ||
            subtotal >= 1_000_000_000_000_000m || vat >= 1_000_000_000_000_000m)
            throw new WithholdingRuleException("Revisa las bases de la operación.");
        var gross = decimal.Round(subtotal + vat, 4, MidpointRounding.AwayFromZero);
        if (selections.Count == 0) return new(gross, 0, gross, []);
        var lines = new List<WithholdingCalculationLine>();
        var rules = new HashSet<Guid>();
        var ids = new HashSet<Guid>();
        foreach (var item in selections)
        {
            if (item.LineId == Guid.Empty || !ids.Add(item.LineId) || !rules.Add(item.RuleId))
                throw new WithholdingRuleException("Cada retención debe aparecer una sola vez en el documento.");
            if (!catalog.TryGetValue(item.RuleId, out var rule) || rule.BusinessId != businessId ||
                !rule.IsActive || rule.Version != item.RuleVersion)
                throw new WithholdingRuleException("La retención cambió o está inactiva. Vuelve a seleccionarla.");
            var account = direction == WithholdingDirection.Purchase ? rule.PurchaseAccountId : rule.SaleAccountId;
            if (account is null || account == Guid.Empty)
                throw new WithholdingRuleException($"Revisa la cuenta de {rule.Name} para esta operación.");
            var available = rule.Kind == WithholdingKind.Vat ? vat : subtotal;
            var basis = item.TaxableBase ?? available;
            if (basis <= 0 || basis > available || decimal.Round(basis, 4) != basis)
                throw new WithholdingRuleException($"La base de {rule.Name} debe ser positiva y no superar la base disponible.");
            var expected = decimal.Round(basis * rule.Rate / 100m, 2, MidpointRounding.AwayFromZero);
            var amount = item.Amount ?? expected;
            if (amount <= 0 || amount > basis || decimal.Round(amount, 2) != amount)
                throw new WithholdingRuleException($"Revisa el valor de {rule.Name}. No puede superar su base.");
            var reason = item.Reason?.Trim() ?? "";
            if (reason.Length > 500 || (reason.Length == 0 &&
                (subtotal < rule.MinimumBase || basis != available || amount != expected)))
                throw new WithholdingRuleException("Indica el motivo del ajuste o de aplicar la retención por debajo de la base mínima.");
            lines.Add(new(rule, account.Value, item.LineId, basis, amount, reason));
        }
        var total = lines.Sum(line => line.Amount);
        if (total >= gross || lines.Where(line => line.Rule.Kind == WithholdingKind.Vat).Sum(line => line.Amount) > vat)
            throw new WithholdingRuleException("Las retenciones superan el IVA disponible o no dejan un saldo positivo.");
        return new(gross, total, gross - total, lines);
    }
}

public sealed class WithholdingRuleException(string message) : Exception(message);
