"use client";

import { ClipboardPaste, Trash2 } from "lucide-react";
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

export function VoucherPaymentForms({ tenantId, businessId, lines, applied,
  disabled, readOnly, canAdd, addBlockReason, balanceDifference, onSelect, onChange, onEvidence, onRemove, outgoing = false }: {
  tenantId: string | null; businessId: string;
  lines: ReadonlyArray<{ line: VoucherDraftLineView; index: number }>;
  applied: ReadonlyMap<string, VoucherAppliedPaymentMethod>;
  disabled: boolean; readOnly: boolean; canAdd: boolean;
  addBlockReason?: string;
  balanceDifference: number;
  outgoing?: boolean;
  onSelect: (method: PaymentMethod, index: number, amount?: number) => boolean;
  onChange: (index: number, patch: Partial<VoucherDraftLine>) => void;
  onEvidence: (index: number, patch: Partial<VoucherPaymentEvidence>) => void;
  onRemove: (index: number) => void;
}) {
  const usage = outgoing ? "SupplierPayments" : "Receipts";
  const amountLabel = outgoing ? "Valor pagado" : "Valor recibido";
  const remainingBalance = outgoing ? balanceDifference : -balanceDifference;
  const label = "Forma de pago";
  const addLabel = "Agregar forma de pago";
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
      <h2 className="font-semibold">Formas de pago</h2>
      {!readOnly && <Button type="button" size="sm" variant="outline"
        disabled={disabled || !canAdd || !!addBlockReason || adding}
        onClick={() => setAdding(true)}>{addLabel}</Button>}
    </div>
    {lines.map(({ line, index }, ordinal) => {
      const evidence = line.value.paymentEvidence ?? {};
      const used = applied.get(line.value.lineId!);
      const card = evidence.paymentMethodTypeCode === "DebitCard" || evidence.paymentMethodTypeCode === "CreditCard";
      const transfer = evidence.paymentMethodTypeCode === "Transfer";
      return <fieldset key={line.value.lineId} disabled={disabled || readOnly}
        aria-label={`Forma de pago ${ordinal + 1}`} className={rowClass}>
        <div className="min-w-0 space-y-1"><Label>{label}</Label>
          <PaymentMethodSelect tenantId={tenantId} businessId={businessId} usage={usage} wrapLabels
            value={evidence.paymentMethodId ?? ""} name={used?.name ?? evidence.paymentMethodName ?? line.accountName ?? undefined}
            accountLabel={`${used?.accountCode ?? line.accountCode} · ${used?.accountName ?? line.accountName}`}
            placeholder={line.accountCode ? `${line.accountCode} · ${line.accountName ?? ""}` : undefined}
            ariaLabel={`${label} ${ordinal + 1}`} disabled={disabled || readOnly}
            onChange={method => onSelect(method, index)} />
        </div>
        <ReceivedAmount label={amountLabel} ariaLabel={`${amountLabel} por la forma ${ordinal + 1}`}
          value={outgoing ? line.value.credit : line.value.debit}
          remaining={(outgoing ? line.value.credit : line.value.debit) + remainingBalance} showFill={!readOnly}
          onChange={amount => onChange(index, outgoing ? { debit: 0, credit: amount ?? 0 } : { debit: amount ?? 0, credit: 0 })} />
        {!readOnly && <Button type="button" size="icon" variant="ghost" className="mt-6 text-destructive"
          aria-label={`Quitar ${label.toLowerCase()} ${ordinal + 1}`} onClick={() => onRemove(index)}><Trash2 className="size-4" /></Button>}
        {transfer && <div className="col-span-full space-y-1"><Label htmlFor={`transfer-${line.value.lineId}`}>Referencia de transferencia</Label>
          <Input id={`transfer-${line.value.lineId}`} required aria-invalid={!line.value.reference?.trim()} maxLength={100} value={line.value.reference ?? ""}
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
          ariaLabel="Seleccionar forma de pago"
          disabled={disabled || !canAdd || !!addBlockReason}
          onChange={method => {
            const repeated = lines.some(({line}) => line.value.paymentEvidence?.paymentMethodId === method.paymentMethodId);
            setDuplicate(repeated);
            if (!repeated && onSelect(method, -1, amount ?? 0)) closeCapture();
          }} /></div>
      <ReceivedAmount label={amountLabel} ariaLabel="Valor de la nueva forma de pago" value={amount}
        remaining={remainingBalance} showFill onChange={setAmount} />
      <Button type="button" size="icon" variant="ghost" className="mt-6 text-destructive"
        aria-label="Cancelar nueva forma" onClick={closeCapture}><Trash2 className="size-4" /></Button>
      {duplicate && <p role="alert" className="col-span-full text-sm text-destructive">
        La forma ya está en las partidas. Cambia su importe o selecciona otra.</p>}
    </fieldset>}
    {!readOnly && hasCard && franchises.isError && <p role="alert" className="text-sm text-destructive">No se pudieron cargar las franquicias.
      <Button type="button" variant="link" onClick={() => void franchises.refetch()}>Reintentar franquicias</Button></p>}
  </section>;
}

function ReceivedAmount({ label, ariaLabel, value, remaining, showFill, onChange }: {
  label: string; ariaLabel: string; value: number | null; remaining: number; showFill: boolean;
  onChange: (amount: number | null) => void;
}) {
  const suggested = Number(remaining.toFixed(4));
  return <div className="min-w-0 space-y-1">
    <Label>{label}</Label>
    <div className="flex min-w-0 items-center gap-1">
      <div className="min-w-0 flex-1">
        <FormattedNumberInput kind="currency" ariaLabel={ariaLabel} value={value ?? ""} onValueChange={onChange} />
      </div>
      {showFill && <Button type="button" variant="ghost" size="icon" className="size-8 shrink-0 text-muted-foreground"
        title="Cargar valor pendiente" aria-label={`Cargar valor pendiente en ${ariaLabel.toLowerCase()}`}
        disabled={suggested <= 0 || suggested === value} onClick={() => onChange(suggested)}>
        <ClipboardPaste aria-hidden="true" />
      </Button>}
    </div>
  </div>;
}
