import assert from "node:assert/strict";
import test from "node:test";
import { displayRate, selectedWithholdings, withholdingValues, type ManualRule } from "./manual-withholdings";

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
