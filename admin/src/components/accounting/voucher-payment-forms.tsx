"use client";

import { Trash2 } from "lucide-react";
import { useState } from "react";
import { useReferenceOptions } from "@/hooks/use-reference-options";
import { PaymentMethodSelect } from "@/components/payments/payment-method-select";
import { Button } from "@/components/ui/button";
import { FormattedNumberInput } from "@/components/ui/formatted-number-input";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import type { VoucherAppliedPaymentMethod, VoucherDraftLine, VoucherDraftLineView, VoucherPaymentEvidence } from "@/services/api/accounting";
import type { PaymentMethod } from "@/services/api/payment-methods";

export function VoucherPaymentForms({ tenantId, businessId, lines, applied, direction = "incoming",
  disabled, readOnly, canAdd, addBlockReason, onSelect, onChange, onEvidence, onRemove }: {
  tenantId: string | null; businessId: string; direction?: "incoming" | "outgoing";
  lines: ReadonlyArray<{ line: VoucherDraftLineView; index: number }>;
  applied: ReadonlyMap<string, VoucherAppliedPaymentMethod>;
  disabled: boolean; readOnly: boolean; canAdd: boolean;
  addBlockReason?: string;
  onSelect: (method: PaymentMethod, index: number, amount?: number) => boolean;
  onChange: (index: number, patch: Partial<VoucherDraftLine>) => void;
  onEvidence: (index: number, patch: Partial<VoucherPaymentEvidence>) => void;
  onRemove: (index: number) => void;
}) {
  const outgoing=direction === "outgoing";
  const usage = outgoing ? "DisbursementAccounts" : "Receipts";
  const label = outgoing ? "Cuenta de salida" : "Forma de pago";
  const addLabel = outgoing ? "Agregar cuenta" : "Agregar forma de pago";
  const [amount, setAmount] = useState<number | null>(null);
  const [adding, setAdding] = useState(false);
  const [duplicate, setDuplicate] = useState(false);
  const rowClass = "grid min-w-0 grid-cols-[minmax(0,1.35fr)_minmax(0,1fr)_auto] items-start gap-2 py-3";
  function closeCapture() {
    setAmount(null);
    setAdding(false);
    setDuplicate(false);
  }
  const hasCard = lines.some(({ line }) => line.value.paymentEvidence?.paymentMethodTypeCode === "DebitCard" || line.value.paymentEvidence?.paymentMethodTypeCode === "CreditCard");
  const franchises = useReferenceOptions("card-franchise", !readOnly && hasCard);
  return <section aria-label="Formas de pago del comprobante" className="divide-y rounded-xl border bg-card px-4">
    <div className="flex flex-wrap items-center justify-between gap-2 py-3">
      <h2 className="font-semibold">{outgoing ? "Pagos" : "Formas de pago"}</h2>
      {!readOnly && <Button type="button" size="sm" variant="outline"
        disabled={disabled || !canAdd || !!addBlockReason || adding}
        onClick={() => setAdding(true)}>{addLabel}</Button>}
    </div>
    {lines.map(({ line, index }, ordinal) => {
      const evidence = line.value.paymentEvidence!;
      const used = applied.get(line.value.lineId!);
      const card = evidence.paymentMethodTypeCode === "DebitCard" || evidence.paymentMethodTypeCode === "CreditCard";
      const transfer = evidence.paymentMethodTypeCode === "Transfer";
      return <fieldset key={line.value.lineId} disabled={disabled || readOnly}
        aria-label={`Forma de pago ${ordinal + 1}`} className={rowClass}>
        <div className="min-w-0 space-y-1"><Label>{label}</Label>
          <PaymentMethodSelect tenantId={tenantId} businessId={businessId} usage={usage} wrapLabels
            value={evidence.paymentMethodId ?? ""} name={used?.name ?? evidence.paymentMethodName}
            accountLabel={`${used?.accountCode ?? line.accountCode} · ${used?.accountName ?? line.accountName}`}
            ariaLabel={`${label} ${ordinal + 1}`} disabled={disabled || readOnly}
            onChange={method => onSelect(method, index)} />
        </div>
        <div className="min-w-0 space-y-1"><Label>{outgoing?"Valor pagado":"Valor recibido"}</Label>
          <FormattedNumberInput kind="currency" ariaLabel={`${outgoing?"Valor pagado":"Valor recibido"} por la forma ${ordinal + 1}`}
            value={outgoing?line.value.credit:line.value.debit}
            onValueChange={amount => onChange(index, outgoing?{debit:0,credit:amount??0}:{debit:amount??0,credit:0})} />
        </div>
        {!readOnly && <Button type="button" size="icon" variant="ghost" className="mt-6 text-destructive"
          aria-label={`Quitar ${label.toLowerCase()} ${ordinal + 1}`} onClick={() => onRemove(index)}><Trash2 className="size-4" /></Button>}
        {transfer && (!outgoing || line.value.reference) && <div className="col-span-full space-y-1"><Label htmlFor={`transfer-${line.value.lineId}`}>Referencia de transferencia</Label>
          <Input id={`transfer-${line.value.lineId}`} required={!outgoing} aria-invalid={!outgoing && !line.value.reference?.trim()} maxLength={100} value={line.value.reference ?? ""}
            onChange={event => onChange(index, { reference: event.target.value || null })} />
          </div>}
        {card && <><div className="space-y-1"><Label htmlFor={`approval-${line.value.lineId}`}>Número de aprobación</Label>
          <Input id={`approval-${line.value.lineId}`} maxLength={100} value={evidence.approvalNumber ?? ""}
            onChange={event => onEvidence(index, { approvalNumber: event.target.value || null })} /></div>
          <div className="space-y-1"><Label>Franquicia de tarjeta</Label>{readOnly ? <p>{evidence.cardFranchiseCode ?? "—"}</p> : <Select value={evidence.cardFranchiseCode ?? "none"}
            disabled={disabled || readOnly} onValueChange={value => onEvidence(index, { cardFranchiseCode: value === "none" ? null : value })}>
            <SelectTrigger aria-label={`Franquicia de la forma ${ordinal + 1}`}><SelectValue /></SelectTrigger>
            <SelectContent><SelectItem value="none">Selecciona una franquicia</SelectItem>
              {franchises.data?.map(item => <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}</SelectContent>
          </Select>}</div></>}
        {!evidence.paymentMethodTypeCode && <div className="space-y-1 text-sm sm:col-span-2">
          {line.value.reference && <p>Referencia capturada: {line.value.reference}</p>}
          {evidence.approvalNumber && <p>Aprobación capturada: {evidence.approvalNumber}</p>}
          {evidence.cardFranchiseCode && <p>Franquicia capturada: {evidence.cardFranchiseCode}</p>}
        </div>}
      </fieldset>;
    })}
    {!readOnly && addBlockReason && <p role="status" className="text-sm text-muted-foreground">{addBlockReason}</p>}
    {!readOnly && adding && <fieldset disabled={disabled} aria-label={addLabel} className={rowClass}>
      <div className="min-w-0 space-y-1"><Label>{label}</Label>
        <PaymentMethodSelect tenantId={tenantId} businessId={businessId} usage={usage} wrapLabels value=""
          ariaLabel={outgoing ? "Seleccionar cuenta de salida" : "Seleccionar forma de pago"}
          disabled={disabled || !canAdd || !!addBlockReason}
          onChange={method => {
            const repeated = lines.some(({line}) => line.value.paymentEvidence?.paymentMethodId === method.paymentMethodId ||
              (outgoing && line.value.accountId === method.accountId));
            setDuplicate(repeated);
            if (!repeated && onSelect(method, -1, amount ?? 0)) closeCapture();
          }} /></div>
      <div className="min-w-0 space-y-1"><Label>{outgoing ? "Valor pagado" : "Valor recibido"}</Label>
        <FormattedNumberInput kind="currency" ariaLabel="Valor de la nueva forma de pago" value={amount ?? ""}
          onValueChange={setAmount} /></div>
      <Button type="button" size="icon" variant="ghost" className="mt-6 text-destructive"
        aria-label={outgoing ? "Cancelar nueva cuenta" : "Cancelar nueva forma"} onClick={closeCapture}><Trash2 className="size-4" /></Button>
      {duplicate && <p role="alert" className="col-span-full text-sm text-destructive">
        {outgoing ? "La cuenta ya está en las partidas." : "La forma ya está en las partidas."} Cambia su importe o selecciona otra.</p>}
    </fieldset>}
    {!readOnly && hasCard && franchises.isError && <p role="alert" className="text-sm text-destructive">No se pudieron cargar las franquicias.
      <Button type="button" variant="link" onClick={() => void franchises.refetch()}>Reintentar franquicias</Button></p>}
  </section>;
}
