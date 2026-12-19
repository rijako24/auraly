"use client";

import { useSaleWithholdings } from "@/components/taxation/sale-withholdings";
import type { WithholdingAdjustment } from "@/services/api/taxation";

import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { Banknote, Check, CheckCircle2, ChevronDown, CreditCard,
  FileText, Pencil, ReceiptText, RotateCcw, Trash2, X } from "lucide-react";
import { CardPaymentDetailsDialog, TransferPaymentDetailsDialog } from "@/components/payments/payment-details-dialogs";
import { PaymentTypeButtons } from "@/components/payments/payment-type-buttons";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Dialog, DialogContent, DialogDescription, DialogTitle } from "@/components/ui/dialog";
import { formatMoneyDraft, formatMoneyValue, parseMoneyDraft } from "@/lib/money-input";
import { Input } from "@/components/ui/input";
import { useBodyScrollLock } from "@/hooks/use-body-scroll-lock";
import { SearchableSelect } from "@/components/forms/searchable-select";
import { finalRestaurantPayments, settleRestaurantPayment } from "@/components/restaurant/restaurant-payment-calculation";
import { roundToNearestHundred, shouldReplacePaymentMethod } from "@/app/(pos)/pos/pos-payment-settlement";
import type { RestaurantAccountDraft, RestaurantCollectionAllocation,
  RestaurantCollectionSummary } from "@/services/api/restaurant-account";
import type { OnlinePosClient } from "@/services/pos/online-pos-client";
import type { PosPaymentInput, PosSaleDocumentType,
  PosPrintTemplateFormat } from "@/services/pos/pos-edge-client";
import type { PaymentMethod } from "@/services/api/payment-methods";
import { PAYMENT_PRINT_SHORTCUTS } from "@/app/(pos)/pos/pos-payment-keyboard";

const money = new Intl.NumberFormat("es-CO", {
  style: "currency", currency: "COP", minimumFractionDigits: 0, maximumFractionDigits: 4,
});
const round = (value: number) => Math.round(value * 10000) / 10000;
const methods = ["Cash", "DebitCard", "CreditCard", "Transfer"] as const;
type Method = typeof methods[number];
const shortPaymentLabels: Record<string, string | undefined> = { DebitCard: "T débito", CreditCard: "T crédito" };
const maxPaymentRows = 10;
type PaymentRow = { id: string; methodCode: Method; amount: string;
  reference: string; franchise: string; approval: string; paymentMethodId?: string;
  keepAmount?: boolean };
const newRow = (amount: number, methodCode: Method = "Cash"): PaymentRow => ({ id: crypto.randomUUID(),
  methodCode, amount: formatMoneyValue(amount, 4), reference: "", franchise: "",
  approval: "" });

export function RestaurantPaymentDialog({ draft, summary, client, bases, canWithhold,
  workSessionId, documentType, documentTypeBlockReason, busy,
  onChangeDocumentType, onClose, onCapture, onReverse, onFinalize }: {
  draft: RestaurantAccountDraft;
  summary: RestaurantCollectionSummary;
  bases: { subtotal: number; vat: number };
  canWithhold: boolean;
  client: OnlinePosClient;
  workSessionId: string;
  documentType: PosSaleDocumentType;
  documentTypeBlockReason: string | null;
  busy: boolean;
  onChangeDocumentType: (type: PosSaleDocumentType) => void;
  onClose: () => void;
  onCapture: (allocations: RestaurantCollectionAllocation[],
    payments: PosPaymentInput[], tipPayment: PosPaymentInput | null) => Promise<RestaurantCollectionSummary>;
  onReverse: (collectionId: string) => Promise<void>;
  onFinalize: (payments: PosPaymentInput[], version: number,
    printChoice: PosPrintTemplateFormat | "none", adjustments?: WithholdingAdjustment[]) => Promise<void>;
}) {
  useBodyScrollLock(true);
  const [selectionMode, setSelectionMode] = useState<"all" | "choose">("all");
  const [quantities, setQuantities] = useState<Record<string, number>>({});
  const [paymentRows, setPaymentRows] = useState<PaymentRow[]>([]);
  const [activePaymentId, setActivePaymentId] = useState<string | null>(null);
  const activePayment = paymentRows.find((row) => row.id === activePaymentId) ?? paymentRows[0];
  const [paymentDetails, setPaymentDetails] = useState<PaymentRow | null>(null);
  const [paymentDetailsHost, setPaymentDetailsHost] = useState<HTMLElement>();
  const captureDetailsHost = useCallback((element: HTMLDivElement | null) => {
    setPaymentDetailsHost(element?.closest<HTMLElement>("[role=dialog]") ?? undefined);
  }, []);
  const [tipAmount, setTipAmount] = useState<string | null>(null);
  const [payTipSeparately, setPayTipSeparately] = useState(false);
  const [tipSourceId, setTipSourceId] = useState("");
  const [separateTipCashReceived, setSeparateTipCashReceived] = useState<string | null>(null);
  const [separateTipRow, setSeparateTipRow] = useState<PaymentRow | null>(null);
  const [catalog, setCatalog] = useState<{ code: string; label: string }[]>([]);
  const [franchises, setFranchises] = useState<{ code: string; label: string }[]>([]);
  const [forms, setForms] = useState<PaymentMethod[]>([]);
  const [bankAccounts, setBankAccounts] = useState<Awaited<ReturnType<OnlinePosClient["settlementConfiguration"]>>["bankAccounts"]>([]);
  const [referencesReady, setReferencesReady] = useState(false);
  const [printChoice, setPrintChoice] = useState<PosPrintTemplateFormat | "none">("none");
  const [documentTypeOpen, setDocumentTypeOpen] = useState(false);
  const [confirmReverse, setConfirmReverse] = useState<string | null>(null);
  const [working, setWorking] = useState(false);
  const [error, setError] = useState("");
  const paymentAmountInputs = useRef(new Map<string, HTMLInputElement>());
  const tipDetailsButton = useRef<HTMLButtonElement>(null);
  const disabled = busy || working;
  const covered = useMemo(() => new Map(summary.coveredQuantities.map(
    (line) => [line.additionId, line.quantity])), [summary.coveredQuantities]);
  const available = useMemo(() => {
    const lines = draft.additions.filter((line) =>
      line.status === "Sent" || line.status === "Direct")
      .map((line) => ({ ...line,
      coveredQuantity: covered.get(line.additionId) ?? 0,
      remainingQuantity: Math.max(0, round(line.quantity - (covered.get(line.additionId) ?? 0))) }));
    return lines.filter((line) => line.remainingQuantity > 0);
  }, [draft.additions, covered]);
  const additionsById = useMemo(() => new Map(draft.additions.map(line =>
    [line.additionId, line])), [draft.additions]);
  const selection = useMemo(() => available.map((line) => ({
    additionId: line.additionId,
    quantity: selectionMode === "all" ? line.remainingQuantity :
      Math.min(line.remainingQuantity, quantities[line.additionId] ?? 0),
    unitPrice: line.publicUnitPrice - line.promotionDiscountPerUnit,
  })).filter((line) => line.quantity > 0), [available, quantities, selectionMode]);
  const grossSelected = round(selection.reduce((sum, line) =>
    sum + line.quantity * line.unitPrice, 0));
  const retentions = useSaleWithholdings([draft.account.accountId, draft.account.customerId].join(":"), client,
    canWithhold && !!draft.account.customerId && !summary.collections.length, bases, summary.remaining, draft.account.customerId);
  const selectedTotal = round(grossSelected - retentions.total);
  const remainingNet = round(summary.remaining - retentions.total);
  const currentAdjustment = selectedTotal > 0
    ? round(roundToNearestHundred(selectedTotal) - selectedTotal) : 0;
  const remainingAdjustment = summary.remaining > 0
    ? round(roundToNearestHundred(remainingNet) - remainingNet) : 0;
  const capturedAdjustment = round(summary.collections.reduce((sum, entry) =>
    sum + entry.payments.reduce((paymentSum, payment) =>
      paymentSum + (payment.roundingAdjustment ?? 0), 0), 0));
  const suggestedTip = Math.round(grossSelected * summary.suggestedTipPercent / 100);
  const tipValue = tipAmount ?? formatMoneyValue(suggestedTip, 4);
  const actualTip = tipValue.trim() === "" ? 0 : parseMoneyDraft(tipValue);
  const multiplePayments = paymentRows.length > 1;
  const separateTip = summary.remaining <= 0 || (multiplePayments ? !!separateTipRow : payTipSeparately);
  const consumptionTipRow = separateTip ? undefined : paymentRows.length === 1 ? paymentRows[0] :
    paymentRows.find((row) => row.id === tipSourceId);
  const tipRow = separateTip ? separateTipRow : consumptionTipRow;
  const invalidTip = !Number.isFinite(actualTip) || actualTip < 0 ||
    !Number.isInteger(actualTip) || actualTip > 1000000000;
  const includedTip = !separateTip && !invalidTip ? actualTip : 0;
  const separateCashTip = actualTip > 0 && !invalidTip && separateTip && tipRow?.methodCode === "Cash";
  const separateTipTendered = separateTipCashReceived === null
    ? actualTip : parseMoneyDraft(separateTipCashReceived);
  const invalidSeparateTipTendered = separateCashTip &&
    (!Number.isFinite(separateTipTendered) ||
      separateTipTendered < actualTip);
  const separateTipChange = separateCashTip && !invalidSeparateTipTendered
    ? round(separateTipTendered - actualTip) : 0;
  const { cashSaleTendered, cashApplied, due, change, tipCovered, missingIncludedTip } =
    settleRestaurantPayment(selectedTotal, paymentRows, currentAdjustment,
      { row: consumptionTipRow, amount: includedTip });
  const otherSession = summary.collections.some((item) =>
    item.workSessionId !== workSessionId);
  const rowForm = (row: PaymentRow) => {
    const eligible = forms.filter((form) => form.methodCode === row.methodCode);
    return row.paymentMethodId ? eligible.find((form) => form.paymentMethodId === row.paymentMethodId)
      : eligible.length === 1 ? eligible[0] : undefined;
  };
  const rowDetailsIncomplete = (row: PaymentRow) => {
    const form = rowForm(row);
    if (!form) return true;
    if (row.methodCode === "Cash") return false;
    return row.methodCode === "Transfer" ? !row.reference.trim() || !form.bankAccountId :
      !row.franchise || !row.approval.trim();
  };
  const formEvidence = (row: PaymentRow) => {
    const form = rowForm(row);
    return form ? { paymentMethodId: form.paymentMethodId, paymentMethodVersion: form.version,
      paymentMethodCode: form.code, paymentMethodName: form.name, accountId: form.accountId,
      bankAccountId: form.methodCode === "Transfer" ? form.bankAccountId : null } : {};
  };
  const incompletePaymentDetails = paymentRows.some(rowDetailsIncomplete);
  const invalidPaymentAmounts = paymentRows.some((row) => {
    const amount = parseMoneyDraft(row.amount);
    return !Number.isFinite(amount) || amount <= 0;
  });
  const incompleteTipDetails = actualTip > 0 && !invalidTip && tipRow && rowDetailsIncomplete(tipRow);
  const tipDetailsBlockReason = actualTip > 0 && !tipRow ? "Selecciona el medio que recibió la propina." :
    separateTip && incompleteTipDetails ? "Completa los datos de la forma de pago de la propina." : null;
  const missingSeparateTip = separateTip && !invalidTip && !tipRow ? actualTip :
    separateCashTip && invalidSeparateTipTendered
      ? Math.max(0, actualTip - (Number.isFinite(separateTipTendered) ? separateTipTendered : 0)) : 0;
  const missingTip = missingIncludedTip + missingSeparateTip;
  const displayedDue = missingTip > 0 ? round(Math.max(0, due) + missingTip) : due;
  const allocationBlockReason = displayedDue > 0
    ? `Faltan ${money.format(displayedDue)} por asignar a los medios de pago.`
    : displayedDue < 0 ? `Los medios de pago exceden el cobro por ${money.format(-displayedDue)}.` : null;
  const displayedChange = round(change + separateTipChange);
  const hasPaymentSelection = summary.remaining === 0 || selectedTotal > 0;
  const paymentStatusLabel = !hasPaymentSelection ? "Selecciona productos" :
    displayedDue > 0 ? "Faltan" : displayedDue < 0 ? "Excede" :
      displayedChange > 0 ? "Cambio a entregar" : "Pago completo";
  const paymentStatusAmount = !hasPaymentSelection || displayedDue === 0 && displayedChange === 0
    ? null : money.format(displayedDue !== 0 ? Math.abs(displayedDue) : displayedChange);
  const captureBlockReason = retentions.error || (retentions.total > 0 && (grossSelected !== summary.remaining || actualTip !== 0)
    ? "Para aplicar retenciones cobra toda la mesa sin propina. También puedes quitar la retención."
    : summary.remaining <= 0
    ? otherSession ? "Esta mesa tiene cobros de otra sesión de caja. Revísalos antes de continuar."
      : invalidTip ? "Ingresa un valor de propina válido o déjalo en cero."
        : invalidSeparateTipTendered ? "El efectivo entregado no cubre la propina indicada."
        : actualTip > 0 && !referencesReady ? "Cargando medios de pago…"
          : tipDetailsBlockReason ?? documentTypeBlockReason
    : otherSession
    ? "Esta mesa tiene cobros de otra sesión de caja. Revísalos antes de continuar."
    : !referencesReady ? error || "Cargando medios de pago…"
      : invalidTip ? "Ingresa un valor de propina válido o déjalo en cero."
      : invalidSeparateTipTendered ? "Escribe el efectivo entregado para cubrir la propina."
      : tipDetailsBlockReason ? tipDetailsBlockReason
      : selectedTotal <= 0 ? "Selecciona los productos que vas a cobrar."
        : selectedTotal + currentAdjustment <= 0 ? "El cobro redondeado debe ser mayor que cero. Selecciona más productos."
        : allocationBlockReason ?? (invalidPaymentAmounts ? "Ingresa un valor positivo en cada medio de pago." :
          incompletePaymentDetails ? "Completa los medios de pago." : documentTypeBlockReason));
  const paymentLabels = useMemo(() => new Map(catalog.map((item) =>
    [item.code, item.label])), [catalog]);
  const paymentOptions = useMemo(() => forms.map((form) => ({ value: form.paymentMethodId,
    methodCode: form.methodCode, label: form.code === form.name ? form.name : `${form.name} · ${form.code}` })), [forms]);
  const cashOptions = paymentOptions.filter((option) => option.methodCode === "Cash");
  const tipOptions = multiplePayments ? [
    ...paymentRows.map((row, index) => ({ value: `consumption:${row.id}`,
      label: `Pago ${index + 1} · ${rowForm(row)?.name ?? paymentLabels.get(row.methodCode)}` })),
    ...paymentOptions.map((option) => ({ ...option, label: `Por separado · ${option.label}` })),
  ] : paymentOptions;
  const currentTipOption = separateTip ? separateTipRow?.paymentMethodId :
    consumptionTipRow ? `consumption:${consumptionTipRow.id}` : undefined;
  const tipToCollect = invalidTip ? 0 : actualTip;
  const collectTotal = selectedTotal + currentAdjustment + tipToCollect;
  const tablePaid = summary.collected + capturedAdjustment + summary.tipsCollected;
  const tableDue = remainingNet + remainingAdjustment + tipToCollect;

  useEffect(() => {
    let active = true;
    void Promise.all([
      client.referenceOptions("payment-method"),
      client.referenceOptions("card-franchise"),
      client.settlementConfiguration(),
    ]).then(([paymentOptions, franchiseOptions, settlement]) => {
      if (!active) return;
      if (settlement.paymentMethods?.contractVersion !== 2)
        throw new Error("Actualiza la configuración de formas de pago antes de cobrar.");
      const supportedMethods = paymentOptions.filter((option) => methods.includes(option.code as Method));
      const salesForms = settlement.paymentMethods.forms.filter((form) => form.isActive && form.useForSales &&
        supportedMethods.some((method) => method.code === form.methodCode));
      setForms(salesForms);
      setCatalog(supportedMethods.filter((option) =>
        salesForms.some((form) => form.methodCode === option.code)));
      setFranchises(franchiseOptions);
      setBankAccounts(settlement.bankAccounts ?? []);
      setReferencesReady(true);
    }).catch(() => { if (active) setError("No pudimos cargar los medios de pago."); });
    return () => { active = false; };
  }, [client]);

  const suggestedTender = round(selectedTotal + currentAdjustment + includedTip);
  useEffect(() => {
    const amount = formatMoneyValue(suggestedTender, 4);
    setPaymentRows((rows) => {
      if (!rows.length) {
        const defaultMethod = methods.find((method) => catalog.some((option) => option.code === method));
        return selectedTotal > 0 && defaultMethod ? [newRow(suggestedTender, defaultMethod)] : rows;
      }
      if (rows.length !== 1 || rows[0].keepAmount || rows[0].amount === amount) return rows;
      return [{ ...rows[0], amount }];
    });
  }, [catalog, paymentRows.length, selectedTotal, suggestedTender]);

  function updateRow(id: string, patch: Partial<PaymentRow>) {
    setPaymentRows((rows) => rows.map((row) => row.id === id ?
      { ...row, ...patch } : row));
    setError("");
  }

  function focusPaymentAmount(id: string) {
    requestAnimationFrame(() => paymentAmountInputs.current.get(id)?.focus());
  }

  function selectPaymentType(code: string) {
    const methodCode = methods.find((method) => method === code);
    if (!methodCode || !referencesReady || disabled || selectedTotal <= 0) return;
    const current = activePayment;
    const replace = current && shouldReplacePaymentMethod(due, paymentRows.length, maxPaymentRows);
    const existingCash = methodCode === "Cash" && paymentRows.find((row) => row.methodCode === "Cash");
    if (existingCash && (!replace || existingCash.id !== current?.id)) {
      setActivePaymentId(existingCash.id);
      focusPaymentAmount(existingCash.id);
      return;
    }
    let row: PaymentRow;
    if (replace) {
      row = current;
      if (current.methodCode !== methodCode) {
        row = { ...current, methodCode, paymentMethodId: undefined, reference: "", franchise: "", approval: "" };
        setPaymentRows((rows) => rows.map((entry) => entry.id === row.id ? row : entry));
      }
    } else {
      row = newRow(Math.max(0, due), methodCode);
      setPaymentRows((rows) => [...rows, row]);
    }
    setActivePaymentId(row.id);
    if (row.methodCode === "Cash") focusPaymentAmount(row.id);
    else setPaymentDetails(row);
    setError("");
  }

  function closePaymentDetails() {
    if (paymentDetails && paymentDetails.id === separateTipRow?.id) {
      requestAnimationFrame(() => tipDetailsButton.current?.focus());
    } else if (paymentDetails) {
      focusPaymentAmount(paymentDetails.id);
    }
    setPaymentDetails(null);
  }

  function savePaymentDetails() {
    if (!paymentDetails || rowDetailsIncomplete(paymentDetails) || disabled) return;
    const { id, paymentMethodId, reference, franchise, approval } = paymentDetails;
    if (id === separateTipRow?.id) {
      setSeparateTipRow(paymentDetails);
      setError("");
    } else {
      updateRow(id, { paymentMethodId, reference, franchise, approval, keepAmount: true });
    }
    closePaymentDetails();
  }

  function selectTipOption(value: string | string[]) {
    if (typeof value !== "string") return;
    const source = multiplePayments ? paymentRows.find((row) => `consumption:${row.id}` === value) : undefined;
    if (source) {
      changeSeparateTip(false);
      setTipSourceId(source.id);
      setError("");
      return;
    }

    const form = forms.find((item) => item.paymentMethodId === value);
    const method = methods.find((code) => code === form?.methodCode);
    if (!form || !method || separateTipRow?.paymentMethodId === form.paymentMethodId) return;
    const row = { ...newRow(0, method), paymentMethodId: form.paymentMethodId };
    setSeparateTipRow(row);
    setSeparateTipCashReceived(null);
    setTipSourceId("");
    if (method !== "Cash") setPaymentDetails(row);
    setError("");
  }

  function removePayment(id: string) {
    setPaymentRows((rows) => rows.filter((row) => row.id !== id));
    if (paymentRows.length === 2) {
      setTipSourceId("");
      if (!payTipSeparately) changeSeparateTip(false);
    }
    setError("");
  }

  function changeSelection(additionId: string, quantity: number, max: number) {
    setQuantities((current) => ({ ...current,
      [additionId]: Math.max(0, Math.min(max, round(quantity))) }));
    setError("");
  }

  function changeSelectionMode(mode: "all" | "choose") {
    setSelectionMode(mode);
    if (mode === "choose") setQuantities({});
    setPaymentRows([]);
    resetTip();
    setError("");
  }

  function changeSeparateTip(checked: boolean) {
    setPayTipSeparately(checked);
    if (!checked) {
      if (paymentDetails && paymentDetails.id === separateTipRow?.id) setPaymentDetails(null);
      setSeparateTipRow(null);
      setSeparateTipCashReceived(null);
    }
  }

  function resetTip() {
    setTipAmount(null);
    setTipSourceId("");
    changeSeparateTip(false);
  }

  function paymentInputs(): PosPaymentInput[] | null {
    if (!referencesReady || selectedTotal <= 0 || due !== 0 ||
        missingIncludedTip > 0 ||
        invalidPaymentAmounts ||
        paymentRows.filter((row) => row.methodCode === "Cash").length > 1) {
      setError("El pago debe cubrir exactamente los productos seleccionados.");
      return null;
    }
    const rows = paymentRows.map((row): PosPaymentInput => ({
      methodCode: row.methodCode,
      ...formEvidence(row),
      amount: row.methodCode === "Cash" ? cashApplied :
        round(parseMoneyDraft(row.amount) - (row === consumptionTipRow ? tipCovered : 0)),
      reference: row.methodCode === "Transfer" ? row.reference.trim() || null : null,
      cardFranchiseCode: row.methodCode === "DebitCard" ||
        row.methodCode === "CreditCard" ? row.franchise || null : null,
      approvalNumber: row.methodCode === "DebitCard" ||
        row.methodCode === "CreditCard" ? row.approval.trim() || null : null,
      tenderedAmount: row.methodCode === "Cash" ? cashSaleTendered : null,
    })).filter((row) => row.amount > 0);
    if (incompletePaymentDetails || rows.some((row) =>
        row.methodCode === "Cash" && row.tenderedAmount != null &&
          row.tenderedAmount < row.amount)) {
      setError("Completa los datos de tarjeta, transferencia o efectivo.");
      return null;
    }
    if (currentAdjustment !== 0) {
      const index = rows.findLastIndex((row) =>
        row.amount > currentAdjustment);
      if (index < 0) {
        setError("Distribuye el pago para cubrir el ajuste al peso en un medio.");
        return null;
      }
      rows[index] = { ...rows[index],
        amount: round(rows[index].amount - currentAdjustment),
        roundingAdjustment: currentAdjustment };
    }
    return rows;
  }

  function tipPaymentInput(): PosPaymentInput | null | undefined {
    if (invalidTip) { setError("Ingresa un valor de propina válido."); return undefined; }
    if (actualTip === 0) return null;
    if (!tipRow) { setError("Selecciona el medio usado para la propina."); return undefined; }
    if (invalidSeparateTipTendered) {
      setError("Escribe el efectivo entregado para cubrir la propina.");
      return undefined;
    }
    if (incompleteTipDetails) {
      setError("Completa los datos del medio usado para la propina.");
      return undefined;
    }
    return { methodCode: tipRow.methodCode, ...formEvidence(tipRow), amount: actualTip,
      reference: tipRow.methodCode === "Transfer" ? tipRow.reference.trim() : null,
      cardFranchiseCode: tipRow.methodCode === "DebitCard" || tipRow.methodCode === "CreditCard" ? tipRow.franchise : null,
      approvalNumber: tipRow.methodCode === "DebitCard" || tipRow.methodCode === "CreditCard" ? tipRow.approval.trim() : null,
      tenderedAmount: tipRow.methodCode === "Cash"
        ? separateCashTip ? separateTipTendered : actualTip : null };
  }

  async function receivePayment() {
    if (disabled || captureBlockReason) return;
    const payments = summary.remaining > 0 ? paymentInputs() : [];
    if (!payments) return;
    const tipPayment = tipPaymentInput();
    if (tipPayment === undefined || summary.remaining <= 0 && !tipPayment) return;
    setWorking(true);
    setError("");
    try {
      if (retentions.adjustments) {
        await onFinalize(payments, summary.accountVersion, printChoice, retentions.adjustments);
        return;
      }
      const updated = await onCapture(selection.map(({ additionId, quantity }) =>
        ({ additionId, quantity })), payments, tipPayment);
      setPaymentRows([]);
      resetTip();
      setQuantities({});
      setSelectionMode("all");
      if (updated.remaining === 0)
        await onFinalize(finalRestaurantPayments(updated.collections), updated.accountVersion,
          printChoice);
    } catch (cause) {
      setError(cause instanceof Error ? cause.message :
        "No se pudo guardar el cobro. Revisa la mesa antes de intentarlo de nuevo.");
    } finally { setWorking(false); }
  }

  async function reversePayment(collectionId: string) {
    setWorking(true);
    setError("");
    try { await onReverse(collectionId); setConfirmReverse(null); }
    catch (cause) { setError(cause instanceof Error ? cause.message :
      "No se pudo anular el cobro."); }
    finally { setWorking(false); }
  }

  async function retryDocument() {
    if (disabled) return;
    setWorking(true);
    setError("");
    try {
      await onFinalize(finalRestaurantPayments(summary.collections), summary.accountVersion, printChoice);
    } catch (cause) {
      setError(cause instanceof Error ? cause.message :
        "El cobro está guardado, pero no se pudo emitir el documento. Reintenta sin cobrar de nuevo.");
    } finally { setWorking(false); }
  }

  const detailForm = paymentDetails ? rowForm(paymentDetails) : undefined;
  const transferAccount = detailForm?.bankAccountId
    ? bankAccounts.find((account) => account.bankAccountId === detailForm.bankAccountId) : undefined;
  const detailMethodField = paymentDetails && <div ref={captureDetailsHost}><SearchableSelect
    ariaLabel="Medio de pago" placeholder="Selecciona el medio de pago" searchPlaceholder="Buscar nombre o código…" wrapLabels showSelectionIndicator={false}
    portalContainer={paymentDetailsHost} className="h-auto min-h-10"
    options={paymentOptions.filter((option) => option.methodCode === paymentDetails.methodCode)}
    value={detailForm?.paymentMethodId} disabled={disabled}
    onChange={(value) => {
      if (typeof value !== "string" || value === detailForm?.paymentMethodId) return;
      setPaymentDetails({ ...paymentDetails, paymentMethodId: value, franchise: franchises[0]?.code ?? "", approval: "", reference: "" });
    }}/></div>;

  return <div className="fixed inset-0 z-50 flex items-center justify-center bg-slate-950/70 p-0 backdrop-blur-sm sm:p-4"
    role="dialog" aria-modal="true" aria-label="Cobrar mesa">
    <div className="relative flex h-[100dvh] w-full max-w-6xl flex-col overflow-hidden bg-[#f8f7f3] text-slate-950 shadow-2xl dark:bg-slate-950 dark:text-white sm:h-[min(92vh,900px)] sm:rounded-[2rem]">
      <Button variant="ghost" size="icon" className="absolute right-2 top-2 z-10 h-10 w-10 rounded-xl bg-background/95" aria-label="Cerrar cobro" disabled={disabled} onClick={onClose}><X className="h-5 w-5"/></Button>
      <div className="flex min-h-0 flex-1 flex-col overflow-y-auto overscroll-contain md:grid md:grid-cols-[minmax(0,1fr)_minmax(0,1.15fr)] md:overflow-hidden lg:grid-cols-[minmax(0,1fr)_500px]">
        <div className="shrink-0 p-4 sm:p-5 md:min-h-0 md:overflow-y-auto">
          <h2 className="mb-3 pr-10 text-2xl font-extrabold sm:text-[1.65rem] md:pr-0">Cobrar mesa</h2>
          <div className="grid grid-cols-2 gap-2 sm:grid-cols-3 sm:gap-3 md:grid-cols-2 lg:grid-cols-3">
            <div className="col-span-2 sm:col-span-1 md:col-span-2 lg:col-span-1"><Metric label="Total de la mesa" value={tablePaid + tableDue}/></div>
            <Metric label="Pagado" value={tablePaid} accent="teal"/>
            <Metric label="Por cobrar" value={tableDue} accent="amber"/>
          </div>
          {retentions.button && <div className="my-3 text-sm">
            <div className="flex items-center justify-between">
              <span>Total impuestos {retentions.button}</span><strong>{money.format(summary.remaining - bases.subtotal)}</strong>
            </div>
            {retentions.rows}
          </div>}
          {capturedAdjustment !== 0 && <p className="mt-3 text-sm font-semibold text-slate-600 dark:text-slate-300">Ajustes de cobros recibidos: {money.format(capturedAdjustment)}</p>}
          {summary.tipsCollected > 0 && <p className="mt-3 text-sm font-semibold text-teal-800">Propinas recibidas aparte: {money.format(summary.tipsCollected)}</p>}
          {summary.remaining > 0 && <><div className="mt-7 flex flex-wrap items-center justify-between gap-3"><div><h3 className="text-xl font-bold">¿Qué productos paga ahora?</h3><p className="mt-1 text-sm text-slate-500 dark:text-slate-400">Puedes cobrar todo o seleccionar cantidades por persona.</p></div></div>
            <div className="mt-4 grid grid-cols-2 gap-2 rounded-2xl bg-slate-200/70 p-1.5 dark:bg-slate-800" role="group" aria-label="Modo de cobro">
              <ModeButton active={selectionMode === "all"} onClick={() => changeSelectionMode("all")} label="Todo lo pendiente"/>
              <ModeButton active={selectionMode === "choose"} onClick={() => changeSelectionMode("choose")} label="Elegir productos"/>
            </div>
            <div className="mt-4 space-y-2"><h4 className="text-sm font-bold text-slate-600 dark:text-slate-300">Pendientes de pago</h4>{available.map(line => {
              const chosen = selectionMode === "all" ? line.remainingQuantity : quantities[line.additionId] ?? 0;
              const unit = line.publicUnitPrice - line.promotionDiscountPerUnit;
              return <div key={line.additionId} className={`flex min-h-20 items-center gap-3 rounded-2xl border px-4 py-3 transition ${chosen ? "border-teal-500 bg-teal-50 dark:bg-teal-950/40" : "border-slate-200 bg-white dark:border-slate-800 dark:bg-slate-900"}`}>
                <button type="button" disabled={disabled || selectionMode === "all"} onClick={() => changeSelection(line.additionId, chosen ? 0 : line.remainingQuantity, line.remainingQuantity)} className={`grid h-11 w-11 shrink-0 place-items-center rounded-xl border-2 ${chosen ? "border-teal-600 bg-teal-600 text-white" : "border-slate-300"}`} aria-label={`${chosen ? "Desmarcar" : "Marcar"} ${line.description}`}>{chosen > 0 && <Check className="h-5 w-5"/>}</button>
                <div className="min-w-0 flex-1"><p className="truncate font-semibold">{line.description}</p><p className="text-xs text-slate-500 dark:text-slate-400">{line.remainingQuantity} pendiente{line.remainingQuantity !== 1 ? "s" : ""} · {money.format(unit)} c/u</p></div>
                {selectionMode === "choose" && line.remainingQuantity > 1 && !line.allowsFractionalSale ? <div className="flex items-center gap-1"><Button variant="outline" size="icon" className="h-11 w-11 rounded-xl" onClick={() => changeSelection(line.additionId, chosen - 1, line.remainingQuantity)} disabled={disabled} aria-label={`Quitar ${line.description}`}>−</Button><span className="min-w-7 text-center font-bold">{chosen}</span><Button variant="outline" size="icon" className="h-11 w-11 rounded-xl" onClick={() => changeSelection(line.additionId, chosen + 1, line.remainingQuantity)} disabled={disabled} aria-label={`Agregar ${line.description}`}>+</Button></div> : <strong className="whitespace-nowrap">{money.format(chosen * unit)}</strong>}
              </div>;
            })}</div></>}
          {summary.collections.length > 0 && <section className="mt-8"><h3 className="text-lg font-bold">Cobros recibidos</h3><div className="mt-3 space-y-2">{summary.collections.map(entry => <div key={entry.collectionId} className="rounded-2xl border border-teal-200 bg-white dark:border-teal-900 dark:bg-slate-900">
            <div className="flex items-start gap-2 px-4 py-3"><details className="group min-w-0 flex-1">
              <summary className="flex min-h-12 cursor-pointer list-none items-center gap-3 rounded-lg focus-visible:outline-2 focus-visible:outline-teal-600 [&::-webkit-details-marker]:hidden">
                <CheckCircle2 className="h-6 w-6 shrink-0 text-teal-600"/><div className="min-w-0 flex-1"><p className="font-semibold">{money.format(entry.amount + entry.payments.reduce((sum, payment) => sum + (payment.roundingAdjustment ?? 0), 0))} · {entry.payments.map(payment => paymentLabels.get(payment.methodCode) ?? payment.methodCode).join(" + ")}</p>
                {entry.tipPayment && <p className="text-sm font-medium text-teal-700">Propina: {money.format(entry.tipPayment.amount)} · {paymentLabels.get(entry.tipPayment.methodCode) ?? entry.tipPayment.methodCode}</p>}
                <p className="text-xs text-slate-500">{new Date(entry.capturedAt).toLocaleString("es-CO")} · {entry.allocations.length} producto(s)</p><span className="text-xs font-semibold text-teal-700">Ver detalle del cobro</span></div><ChevronDown className="h-5 w-5 shrink-0 transition group-open:rotate-180"/>
              </summary>
              <div className="mt-3 space-y-2 border-t pt-3" aria-label="Detalle del cobro">
                {entry.payments.map((payment, index) => <p key={index} className="flex justify-between gap-3 text-sm"><span>{paymentLabels.get(payment.methodCode) ?? payment.methodCode}</span><strong>{money.format(payment.amount + (payment.roundingAdjustment ?? 0))}</strong></p>)}
                {entry.allocations.map(allocation => {
                  const line = additionsById.get(allocation.additionId);
                  return <div key={allocation.additionId} className="rounded-xl bg-teal-50 p-3 text-sm dark:bg-teal-950/30"><p className="font-semibold">{line?.description ?? "Producto no disponible"}</p><p className="mt-1 text-slate-600 dark:text-slate-300">{allocation.quantity} pagado{allocation.quantity !== 1 ? "s" : ""}{line && <> · {money.format(line.publicUnitPrice - line.promotionDiscountPerUnit)} c/u</>}</p></div>;
                })}
              </div>
            </details><Button variant="ghost" size="sm" className="min-h-11 shrink-0 text-red-700" disabled={disabled} onClick={() => setConfirmReverse(entry.collectionId)}><RotateCcw className="mr-1 h-4 w-4"/>Anular</Button></div>
          </div>)}</div></section>}
        </div>
        <aside className="flex shrink-0 flex-col border-t border-slate-200 bg-white dark:border-slate-800 dark:bg-slate-900 md:min-h-0 md:border-l md:border-t-0">
          <section className="shrink-0 border-b border-slate-200 bg-slate-50 px-4 py-2 dark:border-slate-800 dark:bg-slate-900 sm:px-5 md:pr-14" aria-label="Documento de venta">
            <div className="flex items-center justify-between gap-3"><div className="flex min-w-0 items-center gap-3"><span className="grid h-11 w-11 shrink-0 place-items-center rounded-xl bg-teal-100 text-teal-800 dark:bg-teal-900 dark:text-teal-100">{documentType === "SalesInvoice" ? <FileText className="h-5 w-5"/> : <ReceiptText className="h-5 w-5"/>}</span><div className="min-w-0"><p className="text-xs font-bold uppercase tracking-wide text-slate-500 dark:text-slate-400">Documento de venta</p><p className="font-bold leading-tight">{documentType === "SalesInvoice" ? "Factura electrónica" : "Comprobante de venta"}</p></div></div><Button variant="outline" aria-label="Cambiar documento" className="min-h-11 shrink-0 rounded-xl px-3 lg:px-4" disabled={disabled} onClick={() => setDocumentTypeOpen(true)}>Cambiar<span className="hidden sm:inline md:hidden lg:inline">documento</span></Button></div>
          </section>
          <div className="p-3 sm:p-4 md:min-h-0 md:flex-1 md:overflow-y-auto">
            <div role="group" aria-label="Pago de esta persona">
              <p className="flex flex-wrap items-baseline justify-between gap-x-3 gap-y-1 text-sm font-bold">
                <span>Total a cobrar <span className="text-xs font-medium text-muted-foreground">· Pago de esta persona</span></span>
                <strong className="text-xl tabular-nums">{money.format(collectTotal)}</strong>
              </p>
              {(tipToCollect > 0 || currentAdjustment !== 0) && <p className="text-xs text-muted-foreground">Consumo {money.format(selectedTotal)}{currentAdjustment !== 0 && <> · Ajuste {currentAdjustment > 0 ? "+" : ""}{money.format(currentAdjustment)}</>}</p>}
            </div>
            <div className="mt-2 rounded-xl border border-teal-200 bg-teal-50/70 px-3 py-2 dark:border-teal-900 dark:bg-teal-950/30">
              <div className="flex flex-wrap items-center justify-between gap-2">
                <div>
                  <label htmlFor="restaurant-actual-tip" className="text-sm font-semibold">Propina voluntaria recibida</label>
                  {summary.suggestedTipPercent > 0 && <span className="block text-xs font-normal text-muted-foreground">{summary.suggestedTipPercent} % sugerido</span>}
                </div>
                <Input id="restaurant-actual-tip" inputMode="decimal" className="h-9 w-28 max-w-full bg-white text-right font-semibold tabular-nums dark:bg-slate-900" placeholder="0" value={tipValue}
                  onChange={(event) => { setTipAmount(formatMoneyDraft(event.target.value, 4)); setError(""); }} disabled={disabled}/>
              </div>
              {invalidTip && <p className="mt-1 text-xs text-destructive">Ingresa un valor de propina válido o déjalo en cero.</p>}
              {actualTip > 0 && !invalidTip && <div className="space-y-1.5">
                {summary.remaining > 0 && !multiplePayments && <label htmlFor="restaurant-separate-tip" className="flex min-h-8 items-center gap-2 text-xs font-semibold sm:text-sm">
                  <Checkbox id="restaurant-separate-tip" checked={payTipSeparately} disabled={disabled}
                    onCheckedChange={(checked) => { changeSeparateTip(checked === true); setError(""); }}/>
                  Pagar propina con otro medio
                </label>}
                {(separateTip || multiplePayments) && <div className="space-y-1.5">
                  <div className="flex items-center gap-2">
                    <SearchableSelect ariaLabel="Medio de la propina" options={tipOptions} showSelectionIndicator={false}
                      placeholder="Medio de la propina" searchPlaceholder="Buscar nombre o código…" wrapLabels
                      className="h-auto min-h-9 min-w-0 flex-1 bg-white dark:bg-slate-900" value={currentTipOption}
                      disabled={disabled || !referencesReady} onChange={selectTipOption}/>
                    {separateTipRow && separateTipRow.methodCode !== "Cash" && <Button ref={tipDetailsButton} variant="outline" size="icon" className="h-9 w-9 shrink-0"
                      aria-label={incompleteTipDetails ? "Registrar datos de la propina" : "Editar datos de la propina"}
                      disabled={disabled} onClick={() => setPaymentDetails(separateTipRow)}><Pencil className="h-4 w-4"/></Button>}
                  </div>
                  {separateCashTip && <div>
                    {separateTipCashReceived !== null && <label className="block text-sm font-semibold">
                      Efectivo entregado para la propina
                      <Input inputMode="decimal" className="mt-1 h-12 bg-white text-lg font-bold dark:bg-slate-900"
                        value={separateTipCashReceived} disabled={disabled} onChange={(event) => {
                          setSeparateTipCashReceived(formatMoneyDraft(event.target.value, 4)); setError("");
                        }}/>
                    </label>}
                    <Button type="button" variant="ghost" size="sm" className="min-h-11 px-1" disabled={disabled}
                      onClick={() => { setSeparateTipCashReceived(separateTipCashReceived === null ? formatMoneyValue(actualTip, 4) : null); setError(""); }}>
                      {separateTipCashReceived === null ? "Dar cambio por la propina" : "La propina se pagó exacta"}
                    </Button>
                  </div>}
                </div>}
                {separateTip && tipRow && incompleteTipDetails && <p className="text-xs text-destructive">{tipDetailsBlockReason}</p>}
                {invalidSeparateTipTendered && <p className="text-xs text-destructive">El efectivo entregado debe cubrir la propina.</p>}
              </div>}
            </div>
            {summary.remaining > 0 && <section className="mt-3 space-y-2" aria-label="Medios de pago del consumo">
              <PaymentTypeButtons compact className="lg:grid-cols-4 lg:gap-1.5" onSelect={selectPaymentType}
                methods={catalog.map((method) => ({ ...method, shortLabel: shortPaymentLabels[method.code],
                  disabled: disabled || selectedTotal <= 0 }))}/>
              {paymentRows.map((row) => {
                const isCash = row.methodCode === "Cash";
                const form = rowForm(row);
                const methodLabel = paymentLabels.get(row.methodCode);
                const amountLabel = isCash ? "Efectivo entregado" : "Valor cobrado";
                const includesTip = row === consumptionTipRow && includedTip > 0;
                return <div key={row.id} onFocusCapture={() => setActivePaymentId(row.id)}
                  className={`grid min-w-0 items-center gap-x-2 gap-y-1 rounded-xl border bg-slate-50 p-2 dark:bg-slate-950 [grid-template-columns:minmax(0,1fr)_minmax(6rem,35%)_auto] ${paymentRows.length > 1 && activePayment?.id === row.id ? "border-teal-500" : ""}`}>
                  {isCash && cashOptions.length <= 1 ? <span className="min-w-0 break-words pl-1 text-sm font-semibold">{form?.name ?? methodLabel}</span> : isCash ?
                    <SearchableSelect ariaLabel="Medio de pago" options={cashOptions} value={form?.paymentMethodId}
                      placeholder="Selecciona el efectivo" searchPlaceholder="Buscar nombre o código…" wrapLabels showSelectionIndicator={false}
                      className="h-auto min-h-10 min-w-0 bg-white dark:bg-slate-900" disabled={disabled || !referencesReady}
                      onChange={(value) => { if (typeof value === "string") updateRow(row.id, { paymentMethodId: value }); }}/>
                    : <Button variant="outline" className="h-auto min-h-10 min-w-0 justify-start gap-2 whitespace-normal px-2 text-left"
                      aria-label={`${rowDetailsIncomplete(row) ? "Registrar datos de" : "Editar datos de"} ${methodLabel}`}
                      disabled={disabled} onClick={() => setPaymentDetails(row)}>
                      <Pencil aria-hidden="true" className="h-3.5 w-3.5 shrink-0 text-teal-700 dark:text-teal-300"/>
                      <span className="min-w-0 break-words leading-tight">{form?.name ?? methodLabel}</span>
                    </Button>}
                  <Input aria-label={`${amountLabel}${includesTip ? " (incluye propina)" : isCash ? "" : " por consumo"}`} inputMode="decimal" className="h-10 min-w-0 rounded-lg px-2 text-right font-bold tabular-nums" value={row.amount}
                    ref={(input) => { if (input) paymentAmountInputs.current.set(row.id, input); else paymentAmountInputs.current.delete(row.id); }}
                    disabled={disabled} onChange={(event) => updateRow(row.id, { amount: formatMoneyDraft(event.target.value, 4), keepAmount: true })}/>
                  {paymentRows.length > 1 && <Button variant="ghost" size="icon" className="h-9 w-9 shrink-0 rounded-lg text-slate-500" disabled={disabled}
                    onClick={() => removePayment(row.id)} aria-label="Quitar medio"><Trash2 className="h-4 w-4"/></Button>}
                </div>;
              })}
            </section>}
          </div>
          <footer className="shrink-0 border-t bg-white p-2.5 dark:bg-slate-900 sm:px-4">
            <div role="status" aria-live="polite" aria-atomic="true" aria-label="Estado del pago" className="mb-2 flex min-h-12 items-center gap-2 rounded-xl border border-slate-200 bg-slate-50 px-3 py-1.5 dark:border-slate-700 dark:bg-slate-950">
              {hasPaymentSelection && displayedDue === 0 && displayedChange === 0
                ? <CheckCircle2 aria-hidden="true" className="h-5 w-5 shrink-0 text-teal-700 dark:text-teal-300"/>
                : <Banknote aria-hidden="true" className="h-5 w-5 shrink-0 text-slate-500 dark:text-slate-400"/>}
              <div className="flex min-w-0 flex-1 flex-wrap items-baseline justify-between gap-x-2">
                <p className={`text-sm font-semibold ${hasPaymentSelection && displayedDue === 0 ? "text-teal-800 dark:text-teal-200" : "text-slate-700 dark:text-slate-200"}`}>{paymentStatusLabel}</p>
                {paymentStatusAmount !== null && <p className={`break-words text-lg font-extrabold tabular-nums ${displayedDue < 0 ? "text-red-700 dark:text-red-300" : displayedDue === 0 ? "text-teal-800 dark:text-teal-200" : "text-slate-950 dark:text-white"}`}>{paymentStatusAmount}</p>}
              </div>
            </div>{error && <p role="alert" className="mb-2 rounded-lg bg-red-50 p-2 text-sm text-red-800 dark:bg-red-950 dark:text-red-200">{error}</p>}{captureBlockReason && captureBlockReason !== error && captureBlockReason !== allocationBlockReason && captureBlockReason !== tipDetailsBlockReason && !invalidTip && !invalidSeparateTipTendered && <p role="status" className="mb-2 px-1 text-xs text-slate-700 dark:text-slate-200">{captureBlockReason}</p>}
            {summary.remaining > 0 || actualTip > 0 ? <Button className="min-h-16 w-full gap-2 whitespace-normal rounded-2xl bg-teal-700 px-3 text-base font-bold text-white hover:bg-teal-800 sm:px-4 sm:text-lg" disabled={disabled || !!captureBlockReason} onClick={() => void receivePayment()}><Banknote className="h-6 w-6 shrink-0"/><span className="min-w-0 text-center leading-snug">{summary.remaining === 0 ? "Guardar propina y emitir documento" : grossSelected === summary.remaining ? `Cobrar y emitir ${documentType === "SalesInvoice" ? "factura" : "documento"}` : "Guardar este pago"}</span></Button> : <Button className="min-h-16 w-full gap-2 whitespace-normal rounded-2xl bg-teal-700 px-3 text-base font-bold text-white hover:bg-teal-800 sm:px-4 sm:text-lg" disabled={disabled || !!documentTypeBlockReason || otherSession} onClick={() => void retryDocument()}><CreditCard className="h-6 w-6 shrink-0"/><span className="min-w-0 text-center leading-snug">Reintentar {documentType === "SalesInvoice" ? "factura" : "documento"} único</span></Button>}
            <div className="mt-3" role="group" aria-label="Imprimir al finalizar"><div className="flex flex-wrap gap-1.5">{PAYMENT_PRINT_SHORTCUTS.map(({ key, label, choice }) => <button key={key} type="button" aria-label={label} aria-pressed={printChoice === choice} disabled={disabled} onClick={() => setPrintChoice(choice)} className={`min-h-10 rounded-lg border px-2.5 py-2 text-xs font-medium transition-colors focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-teal-600/30 disabled:opacity-50 ${printChoice === choice ? "border-teal-600 bg-teal-50 text-teal-900 dark:bg-teal-950 dark:text-teal-200" : "border-slate-200 bg-slate-50 text-slate-600 hover:border-teal-300 hover:bg-teal-50 dark:border-slate-700 dark:bg-slate-800 dark:text-slate-300"}`}><span className="font-bold text-teal-700 underline decoration-teal-500/60 decoration-2 underline-offset-4 dark:text-teal-300">{key}</span>{label.slice(1)}</button>)}</div></div>
          </footer>
        </aside>
      </div>
    </div>
    {paymentDetails && (paymentDetails.methodCode === "Transfer" ? <TransferPaymentDetailsDialog useDialogHost showNotes={false}
      value={{ reference: paymentDetails.reference, notes: "" }} paymentMethodField={detailMethodField}
      onChange={({ reference }) => setPaymentDetails({ ...paymentDetails, reference })}
      accountLabel={transferAccount?.displayName ?? detailForm?.bankAccountName ?? (detailForm?.bankAccountId ? detailForm.name : detailForm ? "Esta forma requiere una cuenta bancaria." : "Selecciona la forma de pago")}
      canSave={!disabled && !!detailForm?.bankAccountId} onSave={savePaymentDetails} onClose={closePaymentDetails}/>
      : <CardPaymentDetailsDialog useDialogHost
        value={{ franchiseCode: paymentDetails.franchise || franchises[0]?.code || "", approvalNumber: paymentDetails.approval }}
        franchises={franchises} paymentMethodField={detailMethodField}
        onChange={({ franchiseCode, approvalNumber }) => setPaymentDetails({ ...paymentDetails, franchise: franchiseCode, approval: approvalNumber })}
        canSave={!disabled && !!detailForm} onSave={savePaymentDetails} onClose={closePaymentDetails}/>)}
    <Dialog open={documentTypeOpen} onOpenChange={(open) => { if (!disabled) setDocumentTypeOpen(open); }}>
      <DialogContent className="max-w-2xl overflow-hidden rounded-3xl p-0" aria-label="Tipo de documento">
        <div className="border-b px-6 py-5"><p className="text-xs font-bold uppercase tracking-[.18em] text-teal-700 dark:text-teal-400">Caja · Restaurante y bar</p><DialogTitle className="mt-1 text-2xl">Tipo de documento</DialogTitle><DialogDescription className="mt-2">Elige el documento que se emitirá al cobrar toda la mesa.</DialogDescription></div>
        <div className="grid gap-3 p-5 sm:grid-cols-2 sm:p-6">{([ ["SalesInvoice", "Factura electrónica", "Documento electrónico enviado a la DIAN.", FileText], ["SalesReceipt", "Comprobante de venta", "Comprobante de la venta de esta mesa.", ReceiptText] ] as const).map(([type, label, description, Icon]) => <button key={type} type="button" autoFocus={documentType === type} aria-pressed={documentType === type} disabled={disabled} onClick={() => { onChangeDocumentType(type); setDocumentTypeOpen(false); }} className={`relative min-h-40 rounded-2xl border-2 p-5 text-left transition-all focus-visible:outline-4 focus-visible:outline-teal-500/30 disabled:opacity-60 ${documentType === type ? "border-teal-500 bg-teal-50 shadow-sm dark:bg-teal-950/40" : "bg-card hover:border-teal-300 hover:shadow-md"}`}><span className={`grid h-11 w-11 place-items-center rounded-xl ${documentType === type ? "bg-teal-600 text-white" : "bg-slate-100 text-slate-700 dark:bg-slate-800 dark:text-slate-100"}`}><Icon className="h-5 w-5"/></span><span className="mt-4 block text-lg font-bold">{label}</span><span className="mt-1 block text-sm text-muted-foreground">{description}</span>{documentType === type && <span className="absolute right-4 top-4 grid h-7 w-7 place-items-center rounded-full bg-teal-600 text-white"><Check className="h-4 w-4"/></span>}</button>)}</div>
      </DialogContent>
    </Dialog>
    {confirmReverse && <div className="fixed inset-0 z-[60] grid place-items-center bg-slate-950/70 p-4" role="alertdialog" aria-modal="true" aria-label="Anular cobro"><div className="w-full max-w-md rounded-3xl bg-white p-6 text-slate-950 shadow-2xl"><h3 className="text-xl font-bold">¿Anular este cobro?</h3><p className="mt-2 text-sm text-slate-600">Confirma que devolviste el dinero. Las cantidades quedarán disponibles para cobrar otra vez y la acción quedará auditada.</p><div className="mt-6 flex justify-end gap-2"><Button variant="outline" className="min-h-12" disabled={disabled} onClick={() => setConfirmReverse(null)}>Volver</Button><Button className="min-h-12 bg-red-700 hover:bg-red-800" disabled={disabled} onClick={() => void reversePayment(confirmReverse)}>Anular cobro</Button></div></div></div>}
  </div>;
}

function Metric({ label, value, accent }: { label: string; value: number;
  accent?: "teal" | "amber" }) {
  return <div className={`min-w-0 rounded-2xl border p-2.5 sm:p-4 ${accent === "teal" ?
    "border-teal-200 bg-teal-50 dark:border-teal-900 dark:bg-teal-950/40" :
    accent === "amber" ? "border-amber-200 bg-amber-50 dark:border-amber-900 dark:bg-amber-950/40" :
      "border-slate-200 bg-white dark:border-slate-800 dark:bg-slate-900"}`}>
    <p className="text-xs font-semibold text-slate-500 dark:text-slate-400">{label}</p>
    <p className="mt-1 break-words text-xl font-extrabold">{money.format(value)}</p>
  </div>;
}

function ModeButton({ active, onClick, label }: { active: boolean;
  onClick: () => void; label: string }) {
  return <button type="button" onClick={onClick} className={`min-h-13 rounded-xl px-3 text-sm font-bold transition ${active ?
    "bg-white text-teal-800 shadow-sm dark:bg-slate-700 dark:text-teal-300" :
    "text-slate-600 hover:bg-white/60 dark:text-slate-300"}`}>{label}</button>;
}
