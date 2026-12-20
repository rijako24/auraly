import assert from "node:assert/strict";
import test from "node:test";
import { displayRate, preferredWithholdings, selectedWithholdings, withholdingValues, type ManualRule } from "./manual-withholdings";

const vat: ManualRule = { ruleId: "iva", version: 1, name: "IVA", kind: "Vat", rate: 15,
  minimumBase: 100000, jurisdictionCode: null };
const selection = { ruleId: "iva", ruleVersion: 1, manualLineId: "one", taxableBase: null, amount: null, reason: "" };
const bases = { subtotal: 100000, vat: 19000 };

test("el catálogo no aplica retenciones por sí solo", () => {
  assert.deepEqual(selectedWithholdings([vat], [], bases), []);
});
test("el mínimo se compara con la operación y ReteIVA se calcula sobre el IVA", () => {
  const result = withholdingValues(vat, selection, bases);
  assert.equal(result.amount, 2850);
  assert.equal(result.needsReason, false);
  assert.equal(withholdingValues(vat, selection, { ...bases, subtotal: 99999 }).needsReason, true);
});
test("la tarifa ICA se muestra por mil y se aplica una vez", () => {
  const ica: ManualRule = { ...vat, kind: "IndustryCommerce", rate: 0.966 };
  assert.equal(displayRate(ica), 9.66);
  assert.equal(withholdingValues(ica, selection, bases).amount, 966);
});
test("recalcula la base vinculada y distingue los ajustes y versiones obsoletas", () => {
  assert.equal(withholdingValues(vat, selection, { ...bases, vat: 38000 }).amount, 5700);
  assert.equal(withholdingValues(vat, { ...selection, amount: 2849 }, bases).needsReason, true);
  assert.equal(selectedWithholdings([vat], [{ ...selection, ruleVersion: 2 }], bases)[0].values, null);
});

test("la ficha del proveedor aplica la regla al alcanzar la base sin intervenir la selección manual", () => {
  const rule = { ...vat, purchaseAccountId: "retention-payable" };
  const choices = [{ kind: "Vat", ruleId: rule.ruleId, mode: "AboveBase" }] as const;
  assert.deepEqual(preferredWithholdings(choices, [rule], "purchase", { ...bases, subtotal: 99999 }).items, []);
  const { items, error } = preferredWithholdings(choices, [rule], "purchase", bases);
  assert.equal(error, "");
  assert.equal(items.length, 1);
  assert.equal(selectedWithholdings([rule], items, bases)[0].values?.amount, 2850);
  assert.deepEqual(selectedWithholdings([rule], [], bases), []);
});

test("la ficha del cliente propone una retención permanente debajo de la base y excluye las deshabilitadas", () => {
  const rule = { ...vat, saleAccountId: "retention-receivable" };
  const below = { ...bases, subtotal: 99999 };
  const always = [{ kind: "Vat", ruleId: rule.ruleId, mode: "Always" }] as const;
  const { items, error } = preferredWithholdings(always, [rule], "sale", below);
  assert.equal(error, "");
  assert.match(items[0].reason, /permanente/);
  assert.equal(selectedWithholdings([rule], items, below)[0].values?.amount, 2850);
  assert.notEqual(preferredWithholdings(always, [rule], "purchase", below).error, "");
  assert.notEqual(preferredWithholdings(always, [], "sale", below).error, "");
  for (const mode of ["NotApplicable", "SelfWithholding"] as const) {
    assert.deepEqual(preferredWithholdings([{ kind: "Vat", ruleId: null, mode }], [rule], "sale", below),
      { items: [], error: "" });
  }
});
