"use client";

import { CostCenterSelect, useCostCenterLabels, useSingleActiveCostCenter } from "@/components/accounting/cost-center-select";
import { useId, useRef, useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { Loader2, Pencil, Plus, Trash2, X } from "lucide-react";
import { toast } from "sonner";
import { SupplierSiteSelect, type SupplierSiteSelection } from "@/components/parties/supplier-site-select";
import { Button } from "@/components/ui/button";
import { DatePicker } from "@/components/ui/date-picker";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { FormattedNumberInput } from "@/components/ui/formatted-number-input";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { allowedPurchaseEvidenceTypes } from "@/lib/purchase-evidence-policy";
import { expensesApi, type ConfirmExpense, type ExpenseAcceptance, type ExpenseLineInput, type ExpenseOptions, type ExpensePreview } from "@/services/api/expenses";
import { PaymentMethodSelect } from "@/components/payments/payment-method-select";
import type { DispatchExpense } from "@/services/api/dispatches";
import type { PaymentMethod } from "@/services/api/payment-methods";
import { useTenantContextStore } from "@/stores/tenant-context-store";
import type { PurchaseEvidenceType } from "@/services/api/goods-receipts";
import { ExpenseBreakdown } from "./expense-breakdown";
import { WithholdingAdjustmentEditor } from "@/components/taxation/withholding-adjustment-editor";
import { taxationApi } from "@/services/api/taxation";
import { useAuthStore } from "@/stores/auth-store";
import { useBusinessDates } from "@/hooks/use-business-dates";
import { accountingDateAtNoon } from "@/lib/accounting-document-date";

type EditableLine = ExpenseLineInput & { key: string };
const money = new Intl.NumberFormat("es-CO", { style: "currency", currency: "COP", maximumFractionDigits: 4 });
function newLine(options: ExpenseOptions): EditableLine {
  return { key: crypto.randomUUID(), expenseAccountId: null, conceptId: null,
    costCenterId: null,
    description: "", taxExclusiveAmount: 0, taxProfileId: null,
    taxTreatment: options.taxTreatments?.[0]?.code ?? "", withholdingConceptCode: null };
}

export function ExpenseForm({ businessId, options, onSaved, onBusyChange, dispatchReport }: {
  businessId: string; options: ExpenseOptions; onSaved: (accepted:ExpenseAcceptance) => Promise<void>; onBusyChange: (busy: boolean) => void;
  dispatchReport?:DispatchExpense & {dispatchId:string};
}) {
  const { timeZone, today, dateInput } = useBusinessDates(businessId);
  const tenant=useTenantContextStore(state=>state.selectedTenantId);
  const [cashForm,setCashForm]=useState<PaymentMethod|null>(null);
  const issuedAt = (date: string) => date ? accountingDateAtNoon(date, timeZone) : "";
  const canAdjustWithholdings = useAuthStore(state =>
    state.user?.permissions?.includes("commerce.taxation.withholdings.manage") ?? false);
  const withholdingRules = useQuery({queryKey:["withholding-rules",businessId,"purchase-adjustments"],
    queryFn:() => taxationApi.listRules(false), enabled:canAdjustWithholdings});
  const [party, setParty] = useState<SupplierSiteSelection | null>(null);
  const [capturedLines, setLines] = useState<EditableLine[]>(()=>{
    if(!dispatchReport)return [];
    const concept=options.concepts.find(item=>item.conceptId===dispatchReport.conceptId&&item.isActive);
    return concept?[{...newLine(options),conceptId:concept.conceptId,
      withholdingConceptCode:concept.withholdingConceptCode,description:dispatchReport.description||dispatchReport.category,taxExclusiveAmount:dispatchReport.amount}]:[];
  });
  const [editingLine, setEditingLine] = useState<EditableLine | null>(null);
  const { sole } = useSingleActiveCostCenter(tenant);
  const [draft, setForm] = useState<ConfirmExpense>(() => {
    const date = issuedAt(dispatchReport?.occurredAt?dateInput(dispatchReport.occurredAt):today());
    return { expenseId: crypto.randomUUID(), businessId,
      supplierId: "", partySiteId: null, conceptId: null, costCenterId: dispatchReport?.costCenterId ?? null, supplierDocumentNumber: "", issuedAt: date,
      dueDate: date, currencyCode: "COP", description: "", taxExclusiveAmount: 0, vatAmount: 0,
      withholdingJurisdictionCode: null, evidenceUrl: dispatchReport?.evidenceUrl??null, purchaseEvidenceType: options.purchaseEvidenceTypes[0]?.code ?? "SupplierElectronicInvoice",
      ...(dispatchReport?{dispatchId:dispatchReport.dispatchId,dispatchExpenseId:dispatchReport.expenseId,description:dispatchReport.description||dispatchReport.category}:{}) };
  });
  const form = { ...draft, costCenterId: draft.costCenterId ?? sole?.costCenterId ?? null };
  // The reported line starts with a concept and an amount. It uses the
  // expense's selected center until the reviewer assigns one to that line.
  function withExpenseCenter(value: EditableLine[], costCenterId: string | null | undefined) {
    return dispatchReport && costCenterId
      ? value.map(line => line.costCenterId ? line : { ...line, costCenterId })
      : value;
  }
  const lines = withExpenseCenter(capturedLines, form.costCenterId);
  const centers=useCostCenterLabels([...lines.map(line=>line.costCenterId),editingLine?.costCenterId,form.costCenterId]);
  const [preview, setPreview] = useState<ExpensePreview | null>(null);
  const [phase, setPhase] = useState<"calculate" | "confirm" | null>(null);
  const [error, setError] = useState<string | null>(null);
  const calculationVersion = useRef(0);
  const pendingCalculations = useRef(0);
  const evidence = options.purchaseEvidenceTypes.filter(option => allowedPurchaseEvidenceTypes(party?.supplierPurchaseEvidencePolicy ?? null).includes(option.code));
  const supplierInvoice = form.purchaseEvidenceType === "SupplierElectronicInvoice";
  const support = form.purchaseEvidenceType === "BuyerElectronicSupportDocument";
  function invalidate() { calculationVersion.current++; setPreview(null); setError(null); }
  function change(patch: Partial<ConfirmExpense>) {
    const next = { ...form, ...patch };
    if ("supplierId" in patch || "partySiteId" in patch || "issuedAt" in patch || "dueDate" in patch || "purchaseEvidenceType" in patch)
      next.withholdingAdjustments = next.withholdingAdjustments?.filter(item => item.action !== "Review");
    setForm(next);
    if ("supplierId" in patch || "partySiteId" in patch || "issuedAt" in patch || "dueDate" in patch || "purchaseEvidenceType" in patch || "costCenterId" in patch || "withholdingAdjustments" in patch) {
      invalidate();
      const nextLines = withExpenseCenter(capturedLines, next.costCenterId);
      if (canPreview(nextLines, next)) void calculate(nextLines, next);
    } else setError(null);
  }
  function changeLine(patch: Partial<EditableLine>) { setEditingLine(current => current ? { ...current, ...patch } : null); }
  const validLine = (line: EditableLine) => !!line.costCenterId && !!line.conceptId && !!line.description.trim() &&
    line.taxExclusiveAmount > 0 && line.taxExclusiveAmount <= 999999999999 && !!line.taxTreatment;
  const existingLine = !!editingLine && lines.some(line => line.key === editingLine.key);
  function saveLine(event: React.FormEvent) {
    event.preventDefault();
    if (!editingLine || !validLine(editingLine) || phase || (!existingLine && lines.length >= 100)) return;
    const nextLines = existingLine
      ? capturedLines.map(line => line.key === editingLine.key ? editingLine : line)
      : [...capturedLines, editingLine];
    const nextForm = { ...form, withholdingAdjustments: form.withholdingAdjustments?.filter(item => item.action !== "Review") };
    invalidate();
    setForm(nextForm);
    setLines(nextLines);
    setEditingLine(null);
    const resolved = withExpenseCenter(nextLines, nextForm.costCenterId);
    if (canPreview(resolved, nextForm)) void calculate(resolved, nextForm);
  }
  function removeLine(key: string) {
    const remaining = capturedLines.filter(item => item.key !== key);
    const nextForm = { ...form, withholdingAdjustments: form.withholdingAdjustments?.filter(item => item.action !== "Review") };
    invalidate(); setLines(remaining); setForm(nextForm);
    const resolved = withExpenseCenter(remaining, nextForm.costCenterId);
    if (canPreview(resolved, nextForm)) void calculate(resolved, nextForm);
  }
  function canPreview(value: EditableLine[], header: ConfirmExpense = form) {
    return !!header.costCenterId && !!header.supplierId && !!header.issuedAt && !!header.dueDate && header.dueDate >= header.issuedAt &&
    value.length > 0 && value.every(validLine); }
  const valid = canPreview(lines) && !!form.partySiteId && evidence.some(option => option.code === form.purchaseEvidenceType) &&
    (!supplierInvoice || !!form.supplierDocumentNumber?.trim()) && !editingLine && (!dispatchReport||!!form.dispatchCashPaymentMethodId);
  function request(value: EditableLine[], hash: string | null, header: ConfirmExpense = form): ConfirmExpense {
    return { ...header, lines: value.map(line => ({ expenseAccountId:null,conceptId:line.conceptId,costCenterId:line.costCenterId,description:line.description,taxExclusiveAmount:line.taxExclusiveAmount,taxProfileId:line.taxProfileId,taxTreatment:line.taxTreatment,withholdingConceptCode:line.withholdingConceptCode })), calculationHash: hash };
  }
  async function calculate(value: EditableLine[], header: ConfirmExpense = form) {
    const version = ++calculationVersion.current;
    pendingCalculations.current++;
    setPhase("calculate"); setError(null); setPreview(null);
    try {
      const result = await expensesApi.preview(request(value, null, header));
      if (version === calculationVersion.current) { setPreview(result); return result; }
      return null;
    } catch (cause) {
      if (version === calculationVersion.current)
        setError(cause instanceof Error ? cause.message : "No fue posible calcular el gasto.");
      return null;
    } finally {
      pendingCalculations.current--;
      if (pendingCalculations.current === 0) setPhase(null);
    }
  }
  async function confirm(event: React.FormEvent) {
    event.preventDefault();
    if (!valid || phase) return;
    onBusyChange(true);
    try {
      const calculation = preview ?? await calculate(lines);
      if (!calculation?.canConfirm) return;
      setPhase("confirm"); setError(null);
      const accepted=await expensesApi.confirm(request(lines, calculation.calculationHash));
      toast.success("Gasto aceptado. Su comprobante y estado están en Trazabilidad financiera.");
      await onSaved(accepted);
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : "No fue posible confirmar el gasto.");
      if ((cause as { statusCode?: number }).statusCode === 409) setPreview(null);
    } finally { setPhase(null); onBusyChange(false); }
  }
  return <><form onSubmit={confirm} className="min-w-0 space-y-5">
    <fieldset disabled={!!phase} className="min-w-0 space-y-5 disabled:opacity-75">
      {dispatchReport&&<section className="space-y-3 rounded-xl border bg-muted/30 p-4"><p className="text-sm"><strong>Gasto reportado: {money.format(dispatchReport.amount)}</strong><span className="block text-muted-foreground">Al confirmar se aprueba este reporte y se registra el gasto con su proveedor real.</span></p><Label>Efectivo del que se pagó</Label><PaymentMethodSelect tenantId={tenant} businessId={businessId} usage="SupplierPayments" methodCode="Cash" autoSelectSingle
        value={form.dispatchCashPaymentMethodId??""} name={cashForm?.name} ariaLabel="Efectivo usado en el gasto del despacho" onChange={value=>{if(value.paymentMethodId===form.dispatchCashPaymentMethodId&&value.version===form.dispatchCashPaymentMethodVersion)return;setCashForm(value);change({dispatchCashPaymentMethodId:value.paymentMethodId,dispatchCashPaymentMethodVersion:value.version})}}/></section>}
      <section className="grid min-w-0 grid-cols-1 gap-4 rounded-xl border p-4 sm:grid-cols-2">
        <Field label="Centro de costo del gasto">{() => <CostCenterSelect value={form.costCenterId}
          onChange={value=>change({costCenterId:value})} selected={form.costCenterId?centers.data?.get(form.costCenterId):undefined}
          ariaLabel="Centro de costo general del gasto"/>}</Field>
        <Field label="Proveedor o beneficiario · sede">{id => <div id={id}><SupplierSiteSelect value={form.partySiteId??""}
          sourceKey="expense-supplier-sites" onChange={(partySiteId, selected) => {
            setParty(selected ?? null);
            const allowed = options.purchaseEvidenceTypes.filter(option => allowedPurchaseEvidenceTypes(selected?.supplierPurchaseEvidencePolicy ?? null).includes(option.code));
            // Add calendar days before resolving the selected day's zone offset.
            const due = new Date(`${form.issuedAt.slice(0, 10)}T00:00:00Z`); due.setUTCDate(due.getUTCDate() + (selected?.supplierDefaultPaymentDueDays ?? 0));
            change({ supplierId: selected?.supplierId ?? "", partySiteId: partySiteId || null,
              dueDate: Number.isNaN(due.getTime()) ? form.dueDate : issuedAt(due.toISOString().slice(0, 10)),
              purchaseEvidenceType: allowed.some(option => option.code === form.purchaseEvidenceType) ? form.purchaseEvidenceType : allowed[0]?.code ?? form.purchaseEvidenceType });
          }}/></div>}</Field>
        <Field label="Respaldo del gasto">{id => <Select value={form.purchaseEvidenceType} onValueChange={(value: PurchaseEvidenceType) => change({ purchaseEvidenceType: value })}><SelectTrigger id={id}><SelectValue/></SelectTrigger><SelectContent>{evidence.map(option => <SelectItem key={option.code} value={option.code}>{option.label}</SelectItem>)}</SelectContent></Select>}</Field>
        <Field label={supplierInvoice ? "Número de factura del proveedor" : "Referencia (opcional)"}>{id => <Input id={id} maxLength={80} required={supplierInvoice} value={form.supplierDocumentNumber ?? ""} onChange={event => change({ supplierDocumentNumber: event.target.value })}/>}</Field>
        <Field label="Descripción general (opcional)">{id => <Input id={id} maxLength={300} value={form.description} onChange={event => change({ description: event.target.value })}/>}</Field>
        <Field label="Fecha de emisión">{id => <DatePicker today={today()} id={id} value={form.issuedAt.slice(0, 10)} onChange={date => change({ issuedAt: issuedAt(date) })}/>}</Field>
        <Field label="Fecha de vencimiento">{id => <DatePicker today={today()} id={id} value={form.dueDate.slice(0, 10)} min={form.issuedAt.slice(0, 10)} onChange={date => change({ dueDate: issuedAt(date) })}/>}</Field>
        <p className="text-sm text-muted-foreground sm:col-span-2">{support ? "Este gasto generará un documento soporte electrónico. El proveedor debe tener su identificación y código postal de seis dígitos completos." : dispatchReport ? "Este respaldo registra el gasto pagado con efectivo del despacho, sin enviar un documento a la DIAN." : "Este respaldo registra el gasto y la cuenta por pagar sin enviar un documento a la DIAN."}</p>
      </section>
      <section className="space-y-3" aria-label="Líneas del gasto">
        <div className="flex flex-wrap items-center justify-between gap-3">
          <div><h3 className="font-semibold">Detalle del gasto</h3><p className="text-sm text-muted-foreground">Agrega cada gasto y edita sus datos desde la grilla.</p></div>
          <Button type="button" variant="outline" disabled={lines.length >= 100} onClick={() => setEditingLine({ ...newLine(options), costCenterId: form.costCenterId })}><Plus className="mr-2 h-4 w-4"/>Agregar gasto</Button>
        </div>
        <div className="overflow-x-auto rounded-xl border">
          <table className="block w-full text-sm md:table md:min-w-[760px]">
            <caption className="sr-only">Gastos agregados</caption>
            <thead className="hidden bg-muted/50 text-left md:table-header-group"><tr><th className="p-3">Concepto / descripción</th><th className="p-3">Centro de costo</th><th className="p-3 text-right">Base</th><th className="p-3">IVA</th><th className="p-3">Concepto tributario</th><th className="p-3 text-right">Acciones</th></tr></thead>
            <tbody className="block md:table-row-group">{lines.map((line, index) => {
              const tax = options.taxes?.find(item => item.taxProfileId === line.taxProfileId);
              const calculated = preview?.lines[index];
              return <tr key={line.key} className="grid min-w-0 grid-cols-2 gap-x-3 gap-y-2 border-t p-3 md:table-row md:p-0">
                <td className="col-span-2 min-w-0 break-words md:p-3"><span className="mb-1 block text-xs text-muted-foreground md:hidden">Concepto / descripción</span><b>{options.concepts.find(concept => concept.conceptId === line.conceptId)?.name}</b><p>{line.description}</p></td>
                <td className="col-span-2 min-w-0 md:p-3"><span className="mb-1 block text-xs text-muted-foreground md:hidden">Centro de costo</span>{centers.data?.get(line.costCenterId??"")?.name ?? "Sin seleccionar"}</td>
                <td className="min-w-0 font-medium md:whitespace-nowrap md:p-3 md:text-right"><span className="mb-1 block text-xs font-normal text-muted-foreground md:hidden">Base</span>{money.format(line.taxExclusiveAmount)}</td>
                <td className="min-w-0 md:p-3"><span className="mb-1 block text-xs text-muted-foreground md:hidden">IVA</span>{tax ? `${tax.name} · ${tax.rate}%` : "Sin IVA"}{tax && <small className="block text-muted-foreground">{options.taxTreatments?.find(item => item.code === line.taxTreatment)?.label}</small>}{calculated && <span className="block md:whitespace-nowrap">{money.format(calculated.vatAmount)}</span>}</td>
                <td className="col-span-2 min-w-0 md:p-3"><span className="mb-1 block text-xs text-muted-foreground md:hidden">Concepto tributario</span>{line.withholdingConceptCode ?? "Sin clasificación específica"}</td>
                <td className="col-span-2 min-w-0 md:p-3"><div className="flex justify-end gap-1"><Button type="button" size="icon" variant="ghost" aria-label={`Editar gasto ${index + 1}`} onClick={() => setEditingLine({ ...line })}><Pencil className="h-4 w-4"/></Button><Button type="button" size="icon" variant="ghost" aria-label={`Quitar gasto ${index + 1}`} onClick={() => removeLine(line.key)}><Trash2 className="h-4 w-4"/></Button></div></td>
              </tr>;
            })}</tbody>
          </table>
          {lines.length === 0 && <p className="p-8 text-center text-sm text-muted-foreground">Agrega el primer gasto para continuar.</p>}
        </div>
        <p className="text-right text-xs text-muted-foreground">{lines.length} de 100 líneas</p>
      </section>
      <p className="text-sm text-muted-foreground">Las retenciones se calculan con las reglas de la empresa y el perfil tributario del proveedor, incluida su jurisdicción. Las bases compatibles se acumulan antes de evaluar el mínimo.</p>
    </fieldset>
    {error && <p role="alert" className="rounded-xl border border-destructive/30 bg-destructive/5 p-3 text-sm text-destructive">{error}</p>}
    {lines.length > 0 && <section className="space-y-4 rounded-xl border p-4" aria-label="Cálculo del gasto">
      <WithholdingAdjustmentEditor businessId={businessId} occurredAt={form.issuedAt} calculation={preview?.withholding ?? null} allowDocumentReview
        adjustments={form.withholdingAdjustments ?? []} rules={withholdingRules.data ?? []}
        disabled={!!phase || !canAdjustWithholdings}
        onChange={withholdingAdjustments => change({withholdingAdjustments})}/>
      {phase === "calculate" && <p role="status" className="flex items-center gap-2 text-sm text-muted-foreground"><Loader2 className="h-4 w-4 animate-spin"/>Calculando retenciones…</p>}
      {preview ? <><ExpenseBreakdown withholding={preview.withholding} hideWithholdingLines/>{preview.diagnostics.map((message, index) => <p key={index} className={`rounded-lg p-3 text-sm ${preview.canConfirm ? "bg-muted text-muted-foreground" : "bg-destructive/5 text-destructive"}`}>{message}</p>)}</> :
        phase !== "calculate" && !error && <p className="text-sm text-muted-foreground">{!form.supplierId ? "Selecciona el proveedor para calcular las retenciones de estos gastos." : "Completa las fechas válidas para calcular las retenciones."}</p>}
    </section>}
    <DialogFooter className="sticky bottom-0 border-t bg-background py-3">
      <Button type="submit" disabled={!!phase || !valid || preview?.canConfirm === false}>{phase === "confirm" && <Loader2 className="mr-2 h-4 w-4 animate-spin"/>}{phase === "confirm" ? "Confirmando gasto…" : "Confirmar gasto"}</Button>
    </DialogFooter>
  </form>
    <Dialog open={!!editingLine} onOpenChange={open => { if (!open) setEditingLine(null); }}>
      <DialogContent className="max-h-[90dvh] w-[calc(100vw-1rem)] max-w-[calc(100vw-1rem)] overflow-visible p-4 sm:max-w-3xl sm:p-6">
        <DialogHeader><DialogTitle>{existingLine ? "Editar gasto" : "Agregar gasto"}</DialogTitle><DialogDescription>Selecciona el concepto y registra sus valores. La cuenta contable se obtiene automáticamente de su configuración.</DialogDescription></DialogHeader>
        {editingLine && <form onSubmit={saveLine} className="max-h-[calc(90dvh-8rem)] space-y-5 overflow-y-auto pr-1">
          <div className="rounded-xl border bg-muted/20 p-3">
            <Field label="Concepto de gasto">{id => <div className="relative"><Select value={editingLine.conceptId ?? "none"} onValueChange={value => {
              const concept = options.concepts.find(item => item.conceptId === value);
              if (concept) changeLine({ conceptId: concept.conceptId, expenseAccountId: null,
                description: concept.name, withholdingConceptCode: concept.withholdingConceptCode });
            }}><SelectTrigger id={id} className={editingLine.conceptId ? "pr-16" : undefined}><SelectValue/></SelectTrigger><SelectContent><SelectItem value="none">Seleccionar concepto</SelectItem>{options.concepts.filter(item => item.isActive).map(item => <SelectItem key={item.conceptId} value={item.conceptId}>{item.name}</SelectItem>)}</SelectContent></Select>{editingLine.conceptId && <button type="button" aria-label="Quitar selección de concepto" className="absolute right-9 top-1/2 -translate-y-1/2 rounded p-1 text-muted-foreground hover:bg-muted hover:text-foreground focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring" onClick={() => changeLine({ conceptId: null, expenseAccountId: null, description: "", withholdingConceptCode: null })}><X className="h-4 w-4"/></button>}</div>}</Field>
          </div>
          <div className="grid min-w-0 grid-cols-1 gap-4 sm:grid-cols-2 lg:grid-cols-2">
            <Field label="Centro de costo">{() => <CostCenterSelect value={editingLine.costCenterId} onChange={value=>changeLine({costCenterId:value})} selected={editingLine.costCenterId?centers.data?.get(editingLine.costCenterId):undefined} ariaLabel="Centro de costo del gasto"/>}</Field>
            <Field label="Descripción de la línea">{id => <Input id={id} required maxLength={300} value={editingLine.description} onChange={event => changeLine({ description: event.target.value })}/>}</Field>
            <Field label="Base antes de IVA">{id => <FormattedNumberInput id={id} kind="currency" value={editingLine.taxExclusiveAmount} onValueChange={value => changeLine({ taxExclusiveAmount: value ?? 0 })}/>}</Field>
            <Field label="Impuesto">{id => <Select value={editingLine.taxProfileId ?? "none"} onValueChange={value => changeLine({ taxProfileId: value === "none" ? null : value })}><SelectTrigger id={id}><SelectValue/></SelectTrigger><SelectContent><SelectItem value="none">Sin IVA</SelectItem>{options.taxes?.map(tax => <SelectItem key={tax.taxProfileId} value={tax.taxProfileId}>{tax.name} · {tax.rate}%</SelectItem>)}</SelectContent></Select>}</Field>
            <Field label="Tratamiento del IVA">{id => <Select value={editingLine.taxTreatment} onValueChange={taxTreatment => changeLine({ taxTreatment })}><SelectTrigger id={id}><SelectValue placeholder="Selecciona el tratamiento"/></SelectTrigger><SelectContent>{options.taxTreatments?.map(item => <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}</SelectContent></Select>}</Field>
            <Field label="Concepto tributario">{id => <><Select value={editingLine.withholdingConceptCode ?? "none"} onValueChange={value => changeLine({ withholdingConceptCode: value === "none" ? null : value })}><SelectTrigger id={id}><SelectValue/></SelectTrigger><SelectContent><SelectItem value="none">Sin clasificación específica</SelectItem>{options.withholdingConceptCodes?.map(code => <SelectItem key={code} value={code}>{code}</SelectItem>)}</SelectContent></Select><p className="text-xs text-muted-foreground">Clasifica la línea para aplicar reglas de retención. Se configura en Contabilidad → Retenciones; también puede venir del gasto frecuente.</p></>}</Field>
          </div>
          <DialogFooter><Button type="button" variant="outline" onClick={() => setEditingLine(null)}>Cancelar</Button><Button type="submit" disabled={!validLine(editingLine)}>{existingLine ? "Guardar cambios" : "Agregar a la grilla"}</Button></DialogFooter>
        </form>}
      </DialogContent>
    </Dialog>
  </>;
}

function Field({ label, children }: { label: string; children: (id: string) => React.ReactNode }) {
  const id = useId();
  return <div className="min-w-0 space-y-2"><Label htmlFor={id}>{label}</Label>{children(id)}</div>;
}
