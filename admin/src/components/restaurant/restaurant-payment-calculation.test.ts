import { strict as assert } from "node:assert";
import { test } from "node:test";
import { finalRestaurantPayments, settleRestaurantPayment } from "./restaurant-payment-calculation";

test("un solo efectivo conserva el orden y los datos de los cobros guardados", () => {
  const card = { methodCode: "DebitCard", amount: 27_370, reference: null,
    cardFranchiseCode: "Visa", approvalNumber: "12345", tenderedAmount: null };
  const cash = { methodCode: "Cash", amount: 2_500, reference: null,
    tenderedAmount: 2_530, roundingAdjustment: 30 };
  assert.deepEqual(finalRestaurantPayments([
    { payments: [card] }, { payments: [cash] },
  ]), [card, cash]);
  assert.deepEqual(finalRestaurantPayments([{ payments: [card, cash] }]), [card, cash]);
});

test("varios efectivos se consolidan una vez sin alterar el orden de los otros medios", () => {
  const debit = { methodCode: "DebitCard", amount: 10_000, reference: null,
    cardFranchiseCode: "Visa", approvalNumber: "12345" };
  const transfer = { methodCode: "Transfer", amount: 5_000, reference: "TR-1" };
  assert.deepEqual(finalRestaurantPayments([
    { payments: [debit, { methodCode: "Cash", amount: 1_000, reference: null }] },
    { payments: [transfer, { methodCode: "Cash", amount: 2_500, reference: null,
      tenderedAmount: 3_000, roundingAdjustment: 30 }] },
  ]), [{ methodCode: "Cash", amount: 3_500, reference: null,
    tenderedAmount: 4_000, roundingAdjustment: 30 }, debit, transfer]);
});

test("los cobros parciales conservan cada caja y las aprobaciones de una misma tarjeta", () => {
  const first = { methodCode: "Cash", amount: 100, reference: null,
    paymentMethodId: "cash-a", paymentMethodVersion: 1, paymentMethodCode: "A", paymentMethodName: "Caja A", accountId: "account-a" };
  const other = { ...first, amount: 200, paymentMethodId: "cash-b", paymentMethodCode: "B", accountId: "account-b" };
  const card = { methodCode: "DebitCard", amount: 300, reference: null, paymentMethodId: "card-a", approvalNumber: "ONE" };
  const nextCard = { ...card, amount: 400, approvalNumber: "TWO" };
  assert.deepEqual(finalRestaurantPayments([
    { payments: [first, card] }, { payments: [other, { ...first, amount: 50 }, nextCard] },
  ]), [{ ...first, amount: 150, tenderedAmount: 150 }, { ...other, tenderedAmount: 200 }, card, nextCard]);
});

test("los ajustes de signo contrario no conservan el ajuste de la primera cuota", () => {
  assert.deepEqual(finalRestaurantPayments([
    { payments: [{ methodCode: "Cash", amount: 90, reference: null, roundingAdjustment: 10 }] },
    { payments: [{ methodCode: "Cash", amount: 110, reference: null, roundingAdjustment: -10 }] },
  ]), [{ methodCode: "Cash", amount: 200, reference: null, tenderedAmount: 200 }]);
});

test("al emitir la factura tras pagos parciales la propina no entra en los medios de venta", () => {
  const salePayments = finalRestaurantPayments([
    { payments: [{ methodCode: "Cash", amount: 80_000, reference: null, tenderedAmount: 90_000 }] },
    { payments: [{ methodCode: "Cash", amount: 110_000, reference: null, tenderedAmount: 110_000 }] },
  ]);
  assert.deepEqual(salePayments, [{ methodCode: "Cash", amount: 190_000,
    reference: null, tenderedAmount: 200_000 }]);
});

test("el último cobro conserva el ajuste al peso de venta directa y agrega los efectivos sin duplicar propina", () => {
  const salePayments = finalRestaurantPayments([
    { payments: [{ methodCode: "Cash", amount: 373_284, reference: null,
      tenderedAmount: 378_284 }] },
    { payments: [{ methodCode: "Cash", amount: 373_284, reference: null,
      tenderedAmount: 373_316, roundingAdjustment: 32 }] },
  ]);
  assert.deepEqual(salePayments, [{ methodCode: "Cash", amount: 746_568,
    reference: null, tenderedAmount: 751_600, roundingAdjustment: 32 }]);
  const cash = { methodCode: "Cash", amount: "443316" };
  assert.equal(settleRestaurantPayment(373_284, [cash], 32, { row: cash, amount: 70_000 }).due, 0);
});

test("el ajuste negativo reduce el cobro final y calcula el cambio sobre el total redondeado", () => {
  assert.deepEqual(settleRestaurantPayment(10_749,
    [{ methodCode: "Cash", amount: "11000" }], -49), {
    cashSaleTendered: 11_000, cashApplied: 10_700, due: 0, change: 300,
    tipCovered: 0, missingIncludedTip: 0,
  });
});

test("un efectivo mayor al consumo se aplica solo por el total y produce cambio", () => {
  assert.deepEqual(settleRestaurantPayment(76_000, [{ methodCode: "Cash", amount: "100000" }]), {
    cashSaleTendered: 100_000, cashApplied: 76_000, due: 0, change: 24_000,
    tipCovered: 0, missingIncludedTip: 0,
  });
});

test("el efectivo y la tarjeta completan una sola cuenta sin duplicar cobro", () => {
  assert.deepEqual(settleRestaurantPayment(76_000, [
    { methodCode: "Cash", amount: "50000" },
    { methodCode: "DebitCard", amount: "30000" },
  ]), { cashSaleTendered: 50_000, cashApplied: 46_000, due: 0, change: 4_000,
    tipCovered: 0, missingIncludedTip: 0 });
});

test("un pago electrónico excesivo no se interpreta como vuelto", () => {
  assert.deepEqual(settleRestaurantPayment(76_000, [
    { methodCode: "CreditCard", amount: "80000" },
  ]), { cashSaleTendered: 0, cashApplied: 0, due: -4_000, change: 0,
    tipCovered: 0, missingIncludedTip: 0 });
});

test("la propina escrita se separa del efectivo entregado antes de calcular el cambio", () => {
  const exact = { methodCode: "Cash", amount: "200000" };
  assert.deepEqual(settleRestaurantPayment(190_000, [exact], 0, { row: exact, amount: 10_000 }), {
    cashSaleTendered: 190_000, cashApplied: 190_000, due: 0, change: 0,
    tipCovered: 10_000, missingIncludedTip: 0,
  });
  const extra = { methodCode: "Cash", amount: "220000" };
  assert.deepEqual(settleRestaurantPayment(190_000, [extra], 0, { row: extra, amount: 20_000 }), {
    cashSaleTendered: 200_000, cashApplied: 190_000, due: 0, change: 10_000,
    tipCovered: 20_000, missingIncludedTip: 0,
  });
});

test("la propina en efectivo no altera un cobro de consumo por tarjeta", () => {
  assert.deepEqual(settleRestaurantPayment(190_000,
    [{ methodCode: "DebitCard", amount: "190000" }]), {
    cashSaleTendered: 0, cashApplied: 0, due: 0, change: 0,
    tipCovered: 0, missingIncludedTip: 0,
  });
});

test("dos medios cubren el consumo y el efectivo incluye propina sin aumentar la factura", () => {
  const card = { methodCode: "DebitCard", amount: "50000" };
  const cash = { methodCode: "Cash", amount: "60000" };
  assert.deepEqual(settleRestaurantPayment(100_000, [cash, card], 0, { row: cash, amount: 10_000 }), {
    cashSaleTendered: 50_000, cashApplied: 50_000, due: 0, change: 0,
    tipCovered: 10_000, missingIncludedTip: 0 });
  const higherCash = { ...cash, amount: "70000" };
  assert.deepEqual(settleRestaurantPayment(100_000, [higherCash, card], 0, { row: higherCash, amount: 20_000 }), {
    cashSaleTendered: 50_000, cashApplied: 50_000, due: 0, change: 0,
    tipCovered: 20_000, missingIncludedTip: 0 });
});

test("el efectivo puede cubrir solo la propina mientras la tarjeta cubre el consumo", () => {
  const cash = { methodCode: "Cash", amount: "10000" };
  assert.deepEqual(settleRestaurantPayment(100_000, [cash,
    { methodCode: "DebitCard", amount: "100000" },
  ], 0, { row: cash, amount: 10_000 }), { cashSaleTendered: 0, cashApplied: 0, due: 0, change: 0,
    tipCovered: 10_000, missingIncludedTip: 0 });
});


test("el saldo con ajuste decimal acepta tarjeta exacta sin sumar la propina en efectivo al consumo", () => {
  const payment = settleRestaurantPayment(7_540,
    [{ methodCode: "DebitCard", amount: "7.545,60" }], 5.6);
  assert.equal(payment.due, 0);
  assert.equal(payment.change, 0);
  assert.equal(payment.cashSaleTendered, 0);
  assert.equal(settleRestaurantPayment(7_540,
    [{ methodCode: "DebitCard", amount: "7.546" }], 5.6).due, -0.4);
});

test("conserva los cuatro decimales monetarios y el cambio separado de la propina", () => {
  assert.equal(settleRestaurantPayment(10.1234,
    [{ methodCode: "DebitCard", amount: "10,1234" }]).due, 0);
  const cash = { methodCode: "Cash", amount: "10.000" };
  const payment = settleRestaurantPayment(7_540, [cash], 5.6, { row: cash, amount: 1_000 });
  assert.equal(payment.due, 0);
  assert.equal(payment.change, 1_454.4);
});

test("el mismo medio electrónico debe cubrir el consumo y la propina, sin usar el saldo de otro medio", () => {
  const card = { methodCode: "DebitCard", amount: "6.700" };
  assert.deepEqual(settleRestaurantPayment(6700, [card], 0, { row: card, amount: 10000 }), {
    cashSaleTendered: 0, cashApplied: 0, due: 6700, change: 0,
    tipCovered: 6700, missingIncludedTip: 3300 });
  const fullCard = { ...card, amount: "16.700" };
  assert.equal(settleRestaurantPayment(6700, [fullCard], 0, { row: fullCard, amount: 10000 }).due, 0);
  const transfer = { methodCode: "Transfer", amount: "10.000" };
  const mixed = settleRestaurantPayment(6700, [card, transfer], 0, { row: card, amount: 10000 });
  assert.equal(mixed.missingIncludedTip, 3300);
  assert.equal(mixed.due, -3300);
});
