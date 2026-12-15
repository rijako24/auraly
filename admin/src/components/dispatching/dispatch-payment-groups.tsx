"use client";

import { DocumentNumbers } from "@/components/documents/document-numbers";

import { useState, type ReactNode } from "react";
import { Pencil, Loader2, ChevronDown } from "lucide-react";
import { toast } from "sonner";
import { PaymentMethodSelect } from "@/components/payments/payment-method-select";
import { usePaymentEvidenceFocus } from "@/components/payments/use-payment-evidence-focus";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { useReferenceOptions } from "@/hooks/use-reference-options";
import { dispatchesApi, type DeliveryDocument, type DeliveryPayment, type DispatchExecution, type DispatchPaymentReviewResult } from "@/services/api/dispatches";
import type { PaymentMethod } from "@/services/api/payment-methods";
import { useTenantContextStore } from "@/stores/tenant-context-store";
import { useAuthStore } from "@/stores/auth-store";
import { useBusinessContextStore } from "@/stores/business-context-store";

const money = new Intl.NumberFormat("es-CO", { style: "currency", currency: "COP", maximumFractionDigits: 0 });
const groupOf = (code: string | null) => code === "Cash" ? "Cash" : code === "DebitCard" || code === "CreditCard" ? "Card" : "Transfer";
export const dispatchPaymentMethodName = (code: string | null) => code === "Cash" ? "Efectivo" : code === "DebitCard" ? "Tarjeta débito" : code === "CreditCard" ? "Tarjeta crédito" : "Transferencia";

export function currentDeliveryPayments(document: DeliveryDocument) {
  return document.payments.filter(payment => payment.applicationType === "InvoicePayment" ||
    (payment.applicationType === "CreditAdvance" && !document.creditPaidOutsideDispatch));
}

export function deliveryPaymentForms(document: DeliveryDocument) {
  const recorded = currentDeliveryPayments(document);
  return {
    hasRecordedPayment: recorded.length > 0,
    paymentForms: recorded.length
      ? [...new Set([...recorded.map(payment => payment.formName ?? dispatchPaymentMethodName(payment.paymentMethod)),
          ...(document.cashSessionPaymentForms ?? [])])].sort()
      : document.issuedPaymentForms,
  };
}

export function DispatchPaymentGroups({ data, editable, cashContent, onChanged }: {
  data: DispatchExecution; editable: boolean; cashContent?: ReactNode;
  onChanged: (result: DispatchPaymentReviewResult) => void;
}) {
  const canCorrect=useAuthStore(state=>state.user?.permissions.includes("sales.payments.correct")??false);
  const [busy, setBusy] = useState<string | null>(null);
  const [correcting, setCorrecting] = useState<DeliveryPayment | null>(null);
  const [image, setImage] = useState<string | null>(null);
  const payments = data.documents.flatMap(document => document.payments
    .filter(payment => payment.applicationType === "InvoicePayment" || payment.applicationType === "CreditAdvance")
    .map(payment => ({ document, payment })));
  const verify = async (payment: DeliveryPayment, value: boolean) => {
    setBusy(payment.paymentId);
    try { onChanged(await dispatchesApi.verifyPayment(data.dispatchId, payment.paymentId, value, payment.correctedAt ?? null)); }
    catch (error) { toast.error(error instanceof Error ? error.message : "No fue posible chequear el pago."); }
    finally { setBusy(null); }
  };
  return <section className="space-y-3" aria-label="Recaudos por forma de pago">
    {data.documents.some(document=>document.payments.some(payment=>payment.applicationType==="KeepCurrent"))&&<div className="rounded-xl border bg-muted/30 p-4"><h4 className="font-semibold">Forma de pago conservada</h4><p className="mt-1 text-sm text-muted-foreground">Estos documentos conservan el pago registrado. No generan recaudo ni dinero en la sesión del transportador.</p><ul className="mt-2 space-y-1 text-sm">{data.documents.filter(document=>document.payments.some(payment=>payment.applicationType==="KeepCurrent")).map(document=><li key={document.dispatchSourceDocumentId}><DocumentNumbers internalNumber={document.documentNumber} fiscalNumber={document.fiscalNumber}/> · {document.customerName}</li>)}</ul></div>}
    {(["Cash", "Card", "Transfer"] as const).map(group => {
      const rows = payments.filter(row => groupOf(row.payment.paymentMethod) === group);
      const total = rows.reduce((sum, row) => sum + row.payment.amount, 0);
      const verified = rows.filter(row => row.payment.verifiedAt).length;
      const expected = group === "Cash" ? data.settlement?.expectedCash ?? total : total;
      const counted = group === "Cash" ? data.settlement?.declaredCash : group === "Card" ? data.settlement?.declaredCard : data.settlement?.declaredTransfer;
      return <details key={group} open={group === "Cash"||rows.length>0} className="group rounded-2xl border bg-card">
        <summary className="cursor-pointer list-none p-4 [&::-webkit-details-marker]:hidden">
          <div className="flex flex-wrap items-center justify-between gap-3"><span className="flex items-center gap-2"><ChevronDown aria-hidden className="h-5 w-5 shrink-0 transition-transform group-open:rotate-180"/><strong>{group === "Cash" ? "Efectivo" : group === "Card" ? "Tarjetas" : "Transferencias"} · {rows.length} {rows.length === 1 ? "factura" : "facturas"}</strong></span>{group!=="Cash"&&<span className="text-xs font-semibold text-teal-800">{verified} verificados · {rows.length-verified} pendientes</span>}</div>
          <dl className="mt-3 grid grid-cols-3 gap-2 text-xs sm:text-sm">
            <div><dt className="text-muted-foreground">Esperado</dt><dd className="mt-1 font-semibold tabular-nums">{money.format(expected)}</dd></div>
            <div><dt className="text-muted-foreground">Declarado</dt><dd className="mt-1 font-semibold tabular-nums">{counted == null ? "No declarado" : money.format(counted)}</dd></div>
            <div><dt className="text-muted-foreground">Diferencia declarada</dt><dd className={`mt-1 font-semibold tabular-nums ${counted != null && counted !== expected ? "text-amber-800" : "text-muted-foreground"}`}>{counted == null ? "Sin declaración" : money.format(counted - expected)}</dd></div>
          </dl>
        </summary>
        <div className="space-y-3 border-t p-3 sm:p-4">
          {group === "Cash" && cashContent}
          {!rows.length && <p className="text-sm text-muted-foreground">No hay recaudos en este grupo.</p>}
          {rows.map(({ document, payment }) => <article key={payment.paymentId} className="space-y-3 rounded-xl border p-3">
            <div className="flex items-start gap-3">
              <div className="min-w-0 flex-1 text-sm"><DocumentNumbers internalNumber={document.documentNumber} fiscalNumber={document.fiscalNumber}/><strong className="block">{document.customerName}</strong>
                <span className="block text-muted-foreground">{payment.formName ?? dispatchPaymentMethodName(payment.paymentMethod)}</span>
                {payment.reference && <small className="block">Referencia: {payment.reference}</small>}
                {payment.cardFranchiseCode && <small className="block">{payment.cardFranchiseCode} · Aprobación {payment.approvalNumber}</small>}
              </div>
              <strong className="text-sm tabular-nums">{money.format(payment.amount)}</strong>
              {busy === payment.paymentId && <Loader2 className="h-4 w-4 animate-spin"/>}
            </div>
            {group !== "Cash" && <div className="flex flex-wrap items-center gap-2">
              <Button size="sm" variant={payment.verifiedAt ? "default" : "outline"} disabled={!editable || busy !== null}
                aria-label={`Verificado ${document.documentNumber} ${payment.formName ?? dispatchPaymentMethodName(payment.paymentMethod)}`}
                onClick={() => void verify(payment, true)}>Verificado</Button>
              <Button size="sm" variant="outline" disabled={!editable || busy !== null}
                aria-label={`No encontrado ${document.documentNumber} ${payment.formName ?? dispatchPaymentMethodName(payment.paymentMethod)}`}
                onClick={() => void verify(payment, false)}>No encontrado</Button>
            </div>}
            {editable && canCorrect && <Button size="sm" variant="outline" aria-label={`Corregir forma de pago de ${document.documentNumber}`} disabled={busy !== null} onClick={() => setCorrecting(payment)}><Pencil className="mr-2 h-4 w-4"/>Corregir</Button>}
            {payment.correctedAt && <p className="rounded-lg bg-muted p-2 text-xs text-muted-foreground">
              Medio original · {payment.originalFormName ?? dispatchPaymentMethodName(payment.originalPaymentMethod ?? null)}
              {payment.correctionReason && <span className="block">{payment.correctionReason}</span>}
            </p>}
            {payment.evidenceUrl && <button type="button" className="flex items-center gap-3 rounded-xl border p-2 text-left text-sm" onClick={() => setImage(payment.evidenceReadUrl ?? payment.evidenceUrl)}>
              {/* The response signs the private references in one batch; rows do no metadata I/O. */}
              {/* eslint-disable-next-line @next/next/no-img-element */}
              <img src={payment.evidenceReadUrl ?? payment.evidenceUrl} alt={`Soporte de ${document.documentNumber}`} loading="lazy" decoding="async" className="h-16 w-20 rounded-lg object-cover"/>
              <span>Ampliar soporte</span>
            </button>}
          </article>)}
        </div>
      </details>;
    })}
    {correcting && <CorrectionDialog dispatchId={data.dispatchId} payment={correcting}
      onClose={() => setCorrecting(null)} onSaved={result => { onChanged(result); setCorrecting(null); }}/>}
    {image && <Dialog open onOpenChange={open => { if (!open) setImage(null); }}><DialogContent className="max-h-[94dvh] max-w-4xl overflow-y-auto"><DialogHeader><DialogTitle>Soporte del pago</DialogTitle><DialogDescription>Imagen adjunta al recaudo del despacho.</DialogDescription></DialogHeader>
      {/* eslint-disable-next-line @next/next/no-img-element */}
      <img src={image} alt="Soporte ampliado del pago" className="max-h-[75dvh] w-full object-contain"/>
    </DialogContent></Dialog>}
  </section>;
}

export function CorrectionDialog({ dispatchId, payment, onClose, onSaved }: {
  dispatchId: string; payment: DeliveryPayment; onClose: () => void; onSaved: (result: DispatchPaymentReviewResult) => void;
}) {
  const tenant = useTenantContextStore(state => state.selectedTenantId);
  const business = useBusinessContextStore(state => state.selectedBusinessId);
  const [form, setForm] = useState<PaymentMethod | null>(null);
  const [reference, setReference] = useState("");
  const [franchise, setFranchise] = useState("");
  const [approval, setApproval] = useState("");
  const [saving, setSaving] = useState(false);
  const card = form?.methodCode === "DebitCard" || form?.methodCode === "CreditCard";
  const evidenceInput = usePaymentEvidenceFocus(card || form?.methodCode === "Transfer", form?.paymentMethodId);
  const franchises = useReferenceOptions("card-franchise", card);
  const valid = form && (!card || franchise && approval.trim()) && (form.methodCode !== "Transfer" || reference.trim());
  const save = async () => {
    if (!form || !valid) return;
    setSaving(true);
    try { onSaved(await dispatchesApi.correctPayment(dispatchId, payment.paymentId, {
      paymentMethodId: form.paymentMethodId, paymentMethodVersion: form.version, methodCode: form.methodCode,
      reference: form.methodCode === "Transfer" ? reference.trim() : null,
      cardFranchiseCode: card ? franchise : null, approvalNumber: card ? approval.trim() : null,
      expectedCorrectedAt: payment.correctedAt ?? null,
    })); } catch (error) { toast.error(error instanceof Error ? error.message : "No fue posible corregir la forma de pago."); }
    finally { setSaving(false); }
  };
  return <Dialog open onOpenChange={open => { if (!open && !saving) onClose(); }}>
    <DialogContent showClose={!saving} className="flex max-h-[calc(100dvh-1rem)] w-[calc(100%-1rem)] max-w-md flex-col gap-0 rounded-xl p-0">
    <DialogHeader className="shrink-0 px-5 pb-3 pt-5 pr-12 text-left">
      <DialogTitle>Corregir forma de pago</DialogTitle>
      <DialogDescription>Importe · {money.format(payment.amount)}</DialogDescription>
    </DialogHeader>
    <div className="min-h-0 space-y-3 overflow-y-auto px-5 py-2">
      <p className="text-sm text-muted-foreground">Medio actual <strong className="text-foreground">{payment.formName ?? dispatchPaymentMethodName(payment.paymentMethod)}</strong></p>
      <PaymentMethodSelect tenantId={tenant} businessId={business ?? ""} usage="Receipts" excludeMethodCode="Credit"
        value={form?.paymentMethodId ?? ""} name={form?.name} ariaLabel="Nueva forma de pago del despacho" disabled={saving}
        contentClassName="[&_[cmdk-list]]:max-h-[min(17rem,calc(var(--radix-popover-content-available-height)_-_3rem))]"
        onChange={value => { setForm(value); setReference(""); setFranchise(""); setApproval(""); }}/>
      {form && <p className="break-words text-sm text-muted-foreground">Cuenta · {form.accountCode} · {form.accountName}</p>}
      {form?.methodCode === "Transfer" && <div className="space-y-2"><Label htmlFor="dispatch-correction-reference">Referencia de transferencia</Label><Input ref={evidenceInput} data-payment-evidence id="dispatch-correction-reference" maxLength={120} value={reference} onChange={event => setReference(event.target.value)}/></div>}
      {card && <><div className="space-y-2"><Label>Franquicia</Label><Select value={franchise} onValueChange={setFranchise}><SelectTrigger aria-label="Franquicia de la corrección"><SelectValue placeholder="Selecciona la franquicia"/></SelectTrigger><SelectContent>{franchises.data?.map(option => <SelectItem key={option.code} value={option.code}>{option.label}</SelectItem>)}</SelectContent></Select></div><div className="space-y-2"><Label htmlFor="dispatch-correction-approval">Número de aprobación</Label><Input ref={evidenceInput} data-payment-evidence id="dispatch-correction-approval" maxLength={80} value={approval} onChange={event => setApproval(event.target.value)}/></div></>}
    </div>
    <DialogFooter className="shrink-0 px-5 pb-5 pt-3">
      <Button variant="outline" disabled={saving} onClick={onClose}>Mantener forma de pago actual</Button>
      <Button disabled={saving || !valid} onClick={() => void save()}>{saving ? "Guardando…" : "Guardar corrección"}</Button>
    </DialogFooter>
  </DialogContent></Dialog>;
}
