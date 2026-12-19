import type { CounterpartyWithholding, WithholdingAdjustment, WithholdingRule } from "@/services/api/taxation";

export type WithholdingBases = { subtotal: number; vat: number };
export type ManualRule = Pick<WithholdingRule, "ruleId" | "version" | "name" | "kind" |
  "rate" | "jurisdictionCode" | "minimumBase"> & Partial<Pick<WithholdingRule, "purchaseAccountId" | "saleAccountId" |
  "purchaseAccountCode" | "purchaseAccountName" | "saleAccountCode" | "saleAccountName">>;

export function displayRate(rule: Pick<ManualRule, "kind" | "rate">) {
  return rule.kind === "IndustryCommerce" ? Number((rule.rate * 10).toFixed(5)) : rule.rate;
}

export function rateLabel(rule: Pick<ManualRule, "kind" | "rate">) {
  return displayRate(rule).toLocaleString("es-CO", { maximumFractionDigits: 6 }) +
    (rule.kind === "IndustryCommerce" ? " ‰" : " %");
}

export function withholdingValues(rule: ManualRule, item: Pick<WithholdingAdjustment, "taxableBase" | "amount">,
  { subtotal, vat }: WithholdingBases) {
  const available = Number((rule.kind === "Vat" ? vat : subtotal).toFixed(4));
  const basis = item.taxableBase ?? available;
  const expected = Math.round(basis * rule.rate + Number.EPSILON * Math.abs(basis * rule.rate)) / 100;
  const amount = item.amount ?? expected;
  const belowMinimum = Number(subtotal.toFixed(4)) < rule.minimumBase;
  return { basis, amount, expected, available, belowMinimum,
    needsReason: belowMinimum || basis !== available || amount !== expected };
}

export function selectedWithholdings(rules: ManualRule[], selections: WithholdingAdjustment[], bases: WithholdingBases) {
  return selections.map(item => {
    const rule = rules.find(value => value.ruleId === item.ruleId && value.version === item.ruleVersion);
    return { item, rule, values: rule ? withholdingValues(rule, item, bases) : null };
  });
}

// Only propose configured selections. The document owns any subsequent changes, including clearing all.
export function preferredWithholdings(choices: readonly CounterpartyWithholding[], rules: readonly ManualRule[],
  side: "purchase" | "sale", bases: WithholdingBases) {
  const items: WithholdingAdjustment[] = [];
  for (const choice of choices) {
    if (choice.mode !== "Always" && choice.mode !== "AboveBase") continue;
    const rule = rules.find(candidate => candidate.ruleId.toLowerCase() === choice.ruleId?.toLowerCase() && candidate.kind === choice.kind &&
      (side === "sale" ? candidate.saleAccountId : candidate.purchaseAccountId));
    if (!rule) return { items, error: "Revisa la retención del tercero. Su cuenta o tarifa ya no está disponible." };
    const values = withholdingValues(rule, { taxableBase: null, amount: null }, bases);
    if (values.amount <= 0 || (values.belowMinimum && choice.mode === "AboveBase")) continue;
    items.push({ ruleId: rule.ruleId, ruleVersion: rule.version, manualLineId: rule.ruleId,
      taxableBase: null, amount: null, reason: values.belowMinimum ? "Retención permanente configurada en el tercero" : "" });
  }
  return { items, error: "" };
}
