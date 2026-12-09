import { parseMoneyDraft } from "../../lib/money-input";
import type { PosPaymentInput } from "@/services/pos/pos-edge-client";

const round = (value: number) => Math.round(value * 10000) / 10000;

export function finalRestaurantPayments(collections: ReadonlyArray<{
  payments: PosPaymentInput[];
}>): PosPaymentInput[] {
  const captured = collections.flatMap((entry) => entry.payments);
  const cash = captured.filter((payment) => payment.methodCode === "Cash");
  const other = captured.filter((payment) => payment.methodCode !== "Cash");
  if (cash.length <= 1) return captured;
  const groups = new Map<string | null, PosPaymentInput[]>();
  for (const payment of cash) {
    const key = payment.paymentMethodId ?? null;
    const group = groups.get(key);
    if (group) group.push(payment);
    else groups.set(key, [payment]);
  }
  return [...groups.values()].map<PosPaymentInput>((group) => {
    const roundingAdjustment = round(group.reduce((sum, item) => sum + (item.roundingAdjustment ?? 0), 0));
    const first = { ...group[0] };
    delete first.roundingAdjustment;
    return { ...first, amount: round(group.reduce((sum, item) => sum + item.amount, 0)),
      tenderedAmount: round(group.reduce((sum, item) =>
        sum + (item.tenderedAmount ?? item.amount + (item.roundingAdjustment ?? 0)), 0)),
      ...(roundingAdjustment !== 0 ? { roundingAdjustment } : {}) };
  }).concat(other);
}

type Tender = { methodCode: string; amount: string };

export function settleRestaurantPayment(total: number, rows: ReadonlyArray<Tender>,
  roundingAdjustment = 0, includedTip?: { row?: Tender; amount: number }) {
  const payable = round(total + roundingAdjustment);
  const tipTendered = includedTip?.row ? parseMoneyDraft(includedTip.row.amount) : 0;
  const tipCovered = round(Math.min(includedTip?.amount ?? 0,
    Number.isFinite(tipTendered) ? Math.max(0, tipTendered) : 0));
  const missingIncludedTip = round((includedTip?.amount ?? 0) - tipCovered);
  const cashTip = includedTip?.row?.methodCode === "Cash" ? tipCovered : 0;
  const nonCashReceived = round(rows.filter((row) => row.methodCode !== "Cash")
    .reduce((sum, row) => sum + parseMoneyDraft(row.amount), 0) - (tipCovered - cashTip));
  const cashTendered = round(rows.filter((row) => row.methodCode === "Cash")
    .reduce((sum, row) => sum + parseMoneyDraft(row.amount), 0));
  const cashSaleTendered = round(cashTendered - cashTip);
  const cashApplied = round(Math.min(Math.max(0, cashSaleTendered),
    Math.max(0, payable - nonCashReceived)));
  return {
    cashSaleTendered,
    cashApplied,
    due: round(payable - nonCashReceived - cashApplied),
    tipCovered,
    missingIncludedTip,
    change: round(nonCashReceived > payable ? 0 :
      Math.max(0, cashSaleTendered - (payable - nonCashReceived))),
  };
}
