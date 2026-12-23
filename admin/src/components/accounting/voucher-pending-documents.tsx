"use client";

import { useEffect, useMemo, useState, type ReactNode } from "react";
import { ArrowDownToLine, X } from "lucide-react";
import { useQuery } from "@tanstack/react-query";
import { accountingApi, type AccountingOpenPosition, type VoucherDraftLineView } from "@/services/api/accounting";
import { createVoucherPositionLines, voucherDiscountAdjustment, type VoucherDiscountDecision as DiscountDecision } from "@/lib/voucher-payment-preparation";
import { useReferenceOptions } from "@/hooks/use-reference-options";
import { AccountSelect } from "./account-select";
import { AccountingDocumentDialog } from "./accounting-document-dialog";
import { Button } from "@/components/ui/button";
import { DatePicker } from "@/components/ui/date-picker";
import { FormattedNumberInput } from "@/components/ui/formatted-number-input";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";

type Kind = AccountingOpenPosition["subledgerKind"];
type LinkedPosition = { subledgerKind: Kind; subledgerId: string; amount: number; financialDiscountEarned?: boolean | null; creditCrossing?: boolean };
export type VoucherCreditTarget = VoucherDraftLineView & { availableForCreditAmount: number };
type WithholdingAction = { disabled: boolean; active: boolean; setOpen: (open: boolean) => void; content?: ReactNode };
type GetWithholding = (position: AccountingOpenPosition, documentLabel: string) => WithholdingAction | undefined;

const supportedKind = (value: string): value is Kind =>
  value === "Payable" || value === "Receivable" || value === "SupplierCredit" || value === "CustomerCredit";

function PendingDocumentRow({ position, kind, voucherTypeCode, details, linked, remainingLineCapacity, crossTargets, onCross, onAdd, onOpenOrigin, addBlockReason, getWithholding }: {
  position: AccountingOpenPosition; kind: Kind; voucherTypeCode?: string | null;
  details: boolean;
  linked: LinkedPosition[]; remainingLineCapacity: number;
  crossTargets: ReadonlyArray<VoucherCreditTarget>;
  onCross: (position: AccountingOpenPosition, targetLineId: string, amount: number) => void;
  onAdd?: (lines: VoucherDraftLineView[], position: AccountingOpenPosition) => void; onOpenOrigin: (id: string) => void;
  addBlockReason?: string;
  getWithholding?: GetWithholding;
}) {
  const money = useMemo(() => new Intl.NumberFormat("es-CO", {
    ...(position.currencyCode && /^[A-Z]{3}$/.test(position.currencyCode)
      ? { style: "currency", currency: position.currencyCode } as const : {}),
    maximumFractionDigits: 4,
  }), [position.currencyCode]);
  const documentLabel = position.supplierInvoiceNumber?.trim() || position.fiscalNumber?.trim() || position.documentNumber;
  const observation = position.observation?.trim();
  const withholding = getWithholding?.(position, documentLabel);
  const assistedCredit = (voucherTypeCode === "CashReceipt" || voucherTypeCode === "Disbursement") &&
    (kind === "CustomerCredit" || kind === "SupplierCredit");
  const linkedAmount = linked.length === 0 ? null : linked.reduce((total, item) => total + item.amount, 0);
  const editableLinked = linked.filter(item => !item.creditCrossing);
  const crossAmount = linked.filter(item => item.creditCrossing).reduce((total, item) => total + item.amount, 0);
  const availableForMoney = Math.max(0, Number((position.availableAmount - crossAmount).toFixed(4)));
  const remainingCredit = Math.max(0, Number((position.availableAmount - (linkedAmount ?? 0)).toFixed(4)));
  const fullAmount = assistedCredit ? remainingCredit : availableForMoney;
  const suggestedAmount = !assistedCredit && editableLinked.length === 1 ? editableLinked[0].amount : null;
  const [amount, setAmount] = useState<number | null>(suggestedAmount);
  const [crossOpen, setCrossOpen] = useState(false);
  const [targetId, setTargetId] = useState("");
  const targets = crossTargets.filter(line => line.value.existingPosition?.subledgerKind ===
    (kind === "SupplierCredit" ? "Payable" : "Receivable") &&
    (kind !== "SupplierCredit" || line.value.partySiteId == null || line.value.partySiteId === position.partySiteId));
  const target = targets.find(line => line.value.lineId === targetId);
  const targetAmount = target?.availableForCreditAmount ?? 0;
  const capturedTargetAmount = target ? target.value.debit + target.value.credit : 0;
  const [decision, setDecision] = useState<DiscountDecision>("pending");
  useEffect(() => { setAmount(suggestedAmount); }, [suggestedAmount]);
  const canCross = assistedCredit && !!position.accountId && !position.openingLinkIssue && position.currencyCode === "COP" &&
    ((position.openingDebit ?? 0) > 0 || (position.openingCredit ?? 0) > 0) &&
    !!target && amount !== null && amount > 0 && amount <= remainingCredit && amount <= targetAmount &&
    remainingLineCapacity >= (amount === capturedTargetAmount ? 1 : 2);
  const discountAvailable = voucherTypeCode === "Disbursement" && kind === "Payable" &&
    !!position.financialDiscountEligibleAmount && position.financialDiscountAnticipated != null &&
    !position.financialDiscountDecided && !position.financialDiscountPendingReturn && crossAmount === 0;
  const adjustment = discountAvailable ? voucherDiscountAdjustment(position, decision) : 0;
  const discountAccountId = adjustment > 0 ? position.financialDiscountEarnedAccountId
    : adjustment < 0 ? position.financialDiscountLostAccountId : null;
  const canAdd = !!position.accountId && !position.openingLinkIssue && position.currencyCode === "COP" &&
    editableLinked.length < 2 && !linked.some(item => item.financialDiscountEarned != null) &&
    (editableLinked.length > 0 || remainingLineCapacity >= (adjustment === 0 ? 1 : 2)) &&
    amount !== null && amount > 0 && amount <= availableForMoney &&
    ((position.openingDebit ?? 0) > 0 || (position.openingCredit ?? 0) > 0) &&
    (decision === "pending" || discountAvailable && linked.length === 0 && amount > adjustment &&
      (adjustment === 0 || !!discountAccountId));

  function add() {
    if (!onAdd || !canAdd || addBlockReason || amount === null) return;
    onAdd(createVoucherPositionLines(position, amount, decision), position);
  }

  return <><tr className={`border-t align-top text-sm ${details ? "" : "grid grid-cols-2 items-start sm:table-row"}`} aria-label={`Documento ${documentLabel}`}>
    <td className={details ? "p-2" : "col-span-2 min-w-0 p-2"}><button type="button" className="font-medium text-primary underline-offset-2 hover:underline" onClick={() => onOpenOrigin(position.sourceDocumentId)}>{documentLabel}</button>
      <p className="text-xs text-muted-foreground">{documentLabel !== position.documentNumber && [position.documentNumber, " · "]}{position.occurredAt.slice(0, 10)}</p>
      {observation && <p className="mt-1 line-clamp-2 max-w-sm whitespace-pre-line break-words text-xs text-muted-foreground" title={observation}>{observation}</p>}
      {details && <p className="text-xs text-muted-foreground">{position.partyName}{position.partyIdentification ? ` · ${position.partyIdentification}` : ""}</p>}
      {position.creditNature === "Advance" && <p className="text-xs font-medium text-primary">Anticipo</p>}
      {position.currencyCode !== "COP" && <p className="text-xs text-muted-foreground">Moneda: {position.currencyCode ?? "Por conciliar"}</p>}
      {details && <p className="text-xs text-muted-foreground">Vence: {position.dueDate?.slice(0, 10) ?? "Sin vencimiento"}</p>}</td>
    {details && <><td className="p-2">{position.accountCode ? `${position.accountCode} · ${position.accountName}` : "Sin cuenta conciliada"}
      <p className="text-xs text-muted-foreground">D origen: {position.openingDebit == null ? "—" : money.format(position.openingDebit)} · C origen: {position.openingCredit == null ? "—" : money.format(position.openingCredit)}</p></td>
    <td className="p-2 text-right">{money.format(position.originalAmount)}</td>
    <td className="p-2 text-right">{position.paidAmount == null ? "—" : money.format(position.paidAmount)}</td>
    <td className="p-2 text-right">{position.otherMovementsAmount == null ? "—" : money.format(position.otherMovementsAmount)}</td></>}
    <td className="p-2 text-right">{!details && <span className="block text-xs text-muted-foreground sm:hidden">Saldo</span>}
      <span className="flex min-h-9 items-center justify-end tabular-nums">{money.format(position.outstandingAmount)}</span>
      {(details || position.availableAmount !== position.outstandingAmount) && <p className="text-xs text-muted-foreground">Disponible: {money.format(position.availableAmount)}</p>}
      {linkedAmount !== null && linkedAmount !== amount && <p className="text-xs text-primary">En este comprobante: {money.format(linkedAmount)}</p>}</td>
    {details && <td className="p-2 whitespace-nowrap">{position.overdueDays == null ? "—" : position.overdueDays === 0 ? "Al día" : `${position.overdueDays} días`}</td>}
    {onAdd && <><td className="min-w-0 p-2">{!details && <span className="block text-xs text-muted-foreground sm:hidden">Abono</span>}<div className="flex w-full min-w-0 max-w-44 items-center gap-1">
        <div className="min-w-0 flex-1"><FormattedNumberInput kind="currency" placeholder="0" ariaLabel={`Abono a ${documentLabel}`} value={amount ?? ""} onValueChange={setAmount} /></div>
        <Button type="button" size="icon" variant="outline" className="shrink-0" title="Usar saldo disponible"
          aria-label={"Usar saldo disponible de " + documentLabel}
          disabled={fullAmount <= 0 || !!addBlockReason || !!position.openingLinkIssue || position.currencyCode !== "COP" || !position.accountId}
          onClick={() => setAmount(fullAmount)}><ArrowDownToLine className="size-4" /></Button>
      </div>
      {amount !== null && amount > (assistedCredit ? remainingCredit : availableForMoney) && <p role="alert" className="text-xs text-destructive">Supera el disponible.</p>}
      {assistedCredit && remainingCredit !== amount && remainingCredit !== position.availableAmount && <p className="text-xs text-muted-foreground">Por aplicar aquí: {money.format(remainingCredit)}</p>}</td>
    <td className={details ? "p-2" : "col-span-2 p-2"}>
      <div className={`flex flex-wrap items-center gap-1.5 ${details ? "" : "justify-end sm:justify-start"}`}>{assistedCredit
      ? <Button size="sm" disabled={remainingCredit <= 0 || !!position.openingLinkIssue || position.currencyCode !== "COP" || !position.accountId}
          onClick={() => setCrossOpen(current => !current)}>Cruzar</Button>
      : <Button size="sm" disabled={!canAdd || !!addBlockReason} onClick={add}>{editableLinked.length === 1 ? "Actualizar abono" : "Agregar a partidas"}</Button>}
      {withholding && <Button type="button" size="sm" variant="ghost" disabled={withholding.disabled}
        aria-expanded={withholding.active} aria-controls={withholding.active ? `retencion-${position.subledgerId}` : undefined}
        onClick={() => withholding.setOpen(!withholding.active)}>{withholding.active ? "Ocultar retenciones" :
          voucherTypeCode === "CashReceipt" ? "Retención del cliente" : "Agregar retención"}</Button>}</div>
      {addBlockReason && <p className="mt-1 max-w-56 text-xs text-muted-foreground">{addBlockReason}</p>}</td></>}
  </tr>
  {onAdd && withholding?.active && <tr className={`border-t bg-muted/20 ${details ? "" : "block sm:table-row"}`}>
    <td id={`retencion-${position.subledgerId}`} colSpan={details ? 9 : 4}
      className={`min-w-0 p-3 ${details ? "" : "block sm:table-cell"}`}>{withholding.content}</td>
  </tr>}
  {onAdd && crossOpen && assistedCredit && <tr className="border-t bg-muted/20"><td colSpan={details ? 9 : 4} className="space-y-2 px-3 py-3 text-sm">
    <p>Selecciona la obligación que cubrirá este saldo a favor. El cruce agrega sus dos partidas y reduce el importe pendiente de cubrir con dinero nuevo; no cambia el dinero registrado.</p>
    {targets.length === 0 ? <p>Agrega primero la factura que quieres cubrir desde esta lista.</p> : <div className="flex flex-wrap items-center gap-3">
      <Select value={target ? targetId : ""} onValueChange={setTargetId}><SelectTrigger className="w-full max-w-80" aria-label={`Factura para cruzar ${position.documentNumber}`}><SelectValue placeholder="Seleccionar factura agregada" /></SelectTrigger>
        <SelectContent>{targets.map(line => <SelectItem key={line.value.lineId} value={line.value.lineId!}>{line.value.reference ?? line.value.description} · {money.format(line.availableForCreditAmount)}</SelectItem>)}</SelectContent></Select>
      <Button size="sm" disabled={!canCross} onClick={() => { if (canCross && amount !== null) { onCross(position, targetId, amount); setCrossOpen(false); setTargetId(""); setAmount(null); } }}>Agregar cruce</Button>
      {target && amount !== null && amount > targetAmount && <p role="alert" className="text-xs text-destructive">El cruce supera el abono seleccionado para esa factura.</p>}
    </div>}
  </td></tr>}
  {onAdd && (discountAvailable || position.openingLinkIssue || position.currencyCode !== "COP" || !assistedCredit && editableLinked.length > 1 || linked.some(item => item.financialDiscountEarned != null)) &&
    <tr className="border-t bg-muted/20"><td colSpan={details ? 9 : 4} className="px-3 py-2 text-xs">
      {position.openingLinkIssue && <p role="alert" className="text-destructive">{position.openingLinkIssue}</p>}
      {position.currencyCode !== "COP" && <p role="alert" className="text-destructive">Este saldo requiere conciliación de moneda antes de aplicarse en COP.</p>}
      {!assistedCredit && editableLinked.length > 1 && <p role="alert" className="text-destructive">Este documento tiene varias partidas. Corrige sus valores en el comprobante.</p>}
      {linked.some(item => item.financialDiscountEarned != null) && <p role="alert" className="text-destructive">Este documento ya tiene una decisión de descuento. Corrige o retira el grupo completo antes de agregarlo.</p>}
      {discountAvailable && <div className="flex flex-wrap items-center gap-3"><Label>Descuento financiero</Label>
        <Select value={decision} onValueChange={value => setDecision(value as DiscountDecision)}>
          <SelectTrigger className="w-48" aria-label={`Decisión del descuento financiero de ${position.documentNumber}`}><SelectValue /></SelectTrigger>
          <SelectContent><SelectItem value="pending">Decidir después</SelectItem><SelectItem value="earned">Sí lo obtuve</SelectItem><SelectItem value="lost">No lo obtuve</SelectItem></SelectContent>
        </Select><span>Elegible: {money.format(position.financialDiscountEligibleAmount!)}.</span>
        {decision !== "pending" && <span>Salida de dinero requerida: {money.format((amount ?? 0) - adjustment)}.</span>}
        {decision !== "pending" && adjustment !== 0 && !discountAccountId && <span role="alert" className="text-destructive">Configura la cuenta de descuento antes de agregar.</span>}
      </div>}
    </td></tr>}
  </>;
}

export function VoucherPendingDocuments({ businessId, documentId, occurredAt, voucherTypeCode, partyId,
  remainingLineCapacity, linkedPositions, crossTargets, onCross, onAdd, receivableSelectionLimit,
  getWithholding, onDocumentViewChange, editingPaymentVersionId }: {
  businessId: string; documentId: string; occurredAt: string; voucherTypeCode?: string | null; partyId: string;
  remainingLineCapacity: number; linkedPositions: ReadonlyArray<LinkedPosition>;
  crossTargets: ReadonlyArray<VoucherCreditTarget>;
  onCross: (position: AccountingOpenPosition, targetLineId: string, amount: number) => void;
  onAdd?: (lines: VoucherDraftLineView[], position: AccountingOpenPosition) => void;
  receivableSelectionLimit?: number;
  editingPaymentVersionId?: string;
  getWithholding?: GetWithholding;
  onDocumentViewChange?: () => void;
}) {
  const [details, setDetails] = useState(false);
  const [filtersOpen, setFiltersOpen] = useState(false);
  const kinds = useReferenceOptions("accounting-subledger-kind", filtersOpen);
  const [kind, setKind] = useState<Kind | "All">("All");
  const cashReceipt = voucherTypeCode === "CashReceipt";
  const disbursement = voucherTypeCode === "Disbursement";
  const eligibleKind = (code: string) => (!cashReceipt || code === "Receivable" || code === "CustomerCredit") &&
    (!disbursement || code === "Payable" || code === "SupplierCredit");
  const effectiveKind = editingPaymentVersionId && cashReceipt ? "Receivable" : editingPaymentVersionId ? "Payable"
    : kind !== "All" && !eligibleKind(kind) ? "All" : kind;
  const [searchInput, setSearchInput] = useState("");
  const [search, setSearch] = useState("");
  const [page, setPage] = useState(1);
  const [accountId, setAccountId] = useState("");
  const [dueFrom, setDueFrom] = useState("");
  const [dueTo, setDueTo] = useState("");
  const [originId, setOriginId] = useState<string | null>(null);
  useEffect(() => { const timer = window.setTimeout(() => { setSearch(searchInput); setPage(1); }, 300); return () => window.clearTimeout(timer); }, [searchInput]);
  const positions = useQuery({ queryKey: ["voucher-position-options", businessId, documentId, effectiveKind, cashReceipt, disbursement, partyId, accountId, dueFrom, dueTo, search, page, occurredAt.slice(0, 10), editingPaymentVersionId],
    queryFn: () => accountingApi.openPositions({ subledgerKind: effectiveKind, partyId, page, pageSize: 10, search: search || undefined,
      accountId: accountId || undefined, dueFrom: dueFrom || undefined, dueTo: dueTo || undefined,
      effectiveOn: editingPaymentVersionId ? undefined : occurredAt.slice(0, 10),
      voucherTypeCode: cashReceipt ? "CashReceipt" : disbursement ? "Disbursement" : undefined, editingPaymentVersionId }), enabled: !!partyId, staleTime: 60_000 });
  const totalPages = Math.ceil((positions.data?.totalCount ?? 0) / 10);
  const selectedReceivables = new Set(linkedPositions.filter(item => item.subledgerKind === "Receivable" && item.amount > 0).map(item => item.subledgerId));

  function changeFilter(apply: () => void) {
    onDocumentViewChange?.();
    apply();
    setPage(1);
  }

  return <section aria-label="Documentos pendientes del tercero" className="min-w-0 space-y-2 border-t p-3">
    <div>
      <p className="text-xs text-muted-foreground">{onAdd ? "Escribe el abono en cada documento y pulsa Agregar a partidas. El saldo se actualiza al contabilizar." : "Consulta los saldos del tercero mientras editas el comprobante."}</p>
      {details && positions.data?.referenceDate && <p className="text-xs text-muted-foreground">Saldos y edad consultados al {positions.data.referenceDate.split("-").reverse().join("/")}. La fecha del pago se registra por separado.</p>}</div>
    <div className="flex items-start justify-between gap-2">
    <details className="min-w-0 flex-1 text-sm" onToggle={event => setFiltersOpen(event.currentTarget.open)}><summary className="cursor-pointer font-medium">Filtros</summary>
      <div className="mt-3 grid gap-3 sm:grid-cols-2">
        {!editingPaymentVersionId && <div className="space-y-1"><Label>Tipo de saldo</Label><div className="flex gap-1"><Select value={effectiveKind === "All" ? "" : effectiveKind} onValueChange={value => { if (supportedKind(value)) changeFilter(() => setKind(value)); }}>
          <SelectTrigger aria-label="Tipo de saldo pendiente"><SelectValue placeholder="Todos los saldos" /></SelectTrigger>
          <SelectContent>{kinds.data?.filter(item => supportedKind(item.code) && eligibleKind(item.code)).map(item =>
            <SelectItem key={item.id} value={item.code}>{item.label}</SelectItem>)}</SelectContent>
        </Select>{kind !== "All" && <Button type="button" variant="ghost" size="icon" aria-label="Limpiar tipo de saldo" onClick={() => changeFilter(() => setKind("All"))}><X className="h-4 w-4" /></Button>}</div></div>}
        <div className="space-y-1"><Label htmlFor="pending-document-search">Buscar documento</Label>
          <Input id="pending-document-search" value={searchInput} onChange={event => { onDocumentViewChange?.(); setSearchInput(event.target.value); }} placeholder="Número o referencia" /></div>
        <div className="space-y-1"><Label>Cuenta (opcional)</Label><AccountSelect value={accountId} onChange={value => changeFilter(() => setAccountId(value))} /></div>
        <div className="space-y-1"><Label>Vence desde</Label><DatePicker value={dueFrom} onChange={value => changeFilter(() => setDueFrom(value))} /></div>
        <div className="space-y-1"><Label>Vence hasta</Label><DatePicker value={dueTo} onChange={value => changeFilter(() => setDueTo(value))} /></div>
      </div>
      {kinds.isError && <p role="alert" className="mt-2 text-sm text-destructive">No se pudieron cargar los tipos de saldo. <Button variant="link" onClick={() => void kinds.refetch()}>Reintentar tipos de saldo</Button></p>}
    </details>
      <Button type="button" size="sm" variant="ghost" aria-expanded={details} onClick={() => setDetails(current => !current)}>
        {details ? "Ocultar detalle" : "Ver detalle"}
      </Button>
    </div>
    {positions.isPending && <p role="status" className="text-sm">Consultando documentos…</p>}
    {positions.isError && <p role="alert" className="text-sm text-destructive">No se pudieron consultar los documentos. <Button variant="link" onClick={() => void positions.refetch()}>Reintentar</Button></p>}
    {positions.data && <><div className="overflow-x-auto"><table className={`w-full text-left ${details ? "min-w-[1020px]" : "block sm:table"}`}>
      <thead className={`bg-muted/50 text-xs ${details ? "" : "sr-only sm:not-sr-only sm:table-header-group"}`}><tr><th className="p-2">Documento</th>{details && <><th className="p-2">Cuenta</th>
        <th className="p-2 text-right">Original</th><th className="p-2 text-right">Abonado / pagado</th><th className="p-2 text-right">Otros movimientos</th></>}
        <th className="p-2 text-right">Saldo</th>
        {details && <th className="p-2">Edad de cartera</th>}
        {onAdd && <><th className="p-2">Valor a aplicar</th><th className="p-2">Acción</th></>}</tr></thead><tbody className={details ? undefined : "block sm:table-row-group"}>
        {positions.data.items.map(position => {
          return <PendingDocumentRow key={`${position.subledgerKind}:${position.subledgerId}`} position={position} details={details} kind={position.subledgerKind}
          voucherTypeCode={voucherTypeCode} remainingLineCapacity={remainingLineCapacity}
          addBlockReason={position.subledgerKind === "Receivable" && receivableSelectionLimit !== undefined &&
            !selectedReceivables.has(position.subledgerId) && selectedReceivables.size >= receivableSelectionLimit
            ? "El recibo tiene varias formas de pago. Retira las formas adicionales para agregar otra factura." : undefined}
          crossTargets={crossTargets} onCross={onCross}
          linked={linkedPositions.filter(item => item.subledgerKind === position.subledgerKind && item.subledgerId === position.subledgerId)}
          getWithholding={getWithholding}
          onAdd={onAdd} onOpenOrigin={setOriginId} />;
        })}
      </tbody></table></div>
      {positions.data.items.length === 0 && <p className="text-sm text-muted-foreground">No hay documentos pendientes para este tercero y filtro.</p>}
      {totalPages > 1 && <div className="flex items-center justify-end gap-2 text-sm"><Button variant="outline" size="sm" disabled={page <= 1} onClick={() => { onDocumentViewChange?.(); setPage(value => value - 1); }}>Anterior</Button>
        <span>Página {page} de {totalPages}</span><Button variant="outline" size="sm" disabled={page >= totalPages} onClick={() => { onDocumentViewChange?.(); setPage(value => value + 1); }}>Siguiente</Button></div>}
    </>}
    {originId && <AccountingDocumentDialog documentId={originId} onClose={() => setOriginId(null)} />}
  </section>;
}
