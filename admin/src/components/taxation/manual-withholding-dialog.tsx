"use client";

import { useState } from "react";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { FormattedNumberInput } from "@/components/ui/formatted-number-input";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { Textarea } from "@/components/ui/textarea";
import { rateLabel, withholdingValues, type ManualRule, type WithholdingBases } from "@/lib/manual-withholdings";
import type { WithholdingAdjustment } from "@/services/api/taxation";

const pesos = new Intl.NumberFormat("es-CO", { style: "currency", currency: "COP" });

type ManualWithholdingFieldsProps = {
  rules: ManualRule[];
  initial?: WithholdingAdjustment;
  bases: WithholdingBases;
  onClose: () => void;
  onApply: (value: WithholdingAdjustment, rule: ManualRule, basis: number, amount: number) => void;
  onRemove?: () => void;
  loading?: boolean; error?: string; manualBase?: boolean; disabled?: boolean;
};

export function ManualWithholdingDialog(fields: ManualWithholdingFieldsProps) {
  return <Dialog open onOpenChange={open => { if (!open) fields.onClose(); }}>
    <DialogContent className="max-h-[92dvh] overflow-y-auto sm:max-w-lg">
      <DialogHeader>
        <DialogTitle>{fields.initial ? "Editar retención" : "Agregar retención"}</DialogTitle>
        <DialogDescription>Selecciona la retención y revisa el valor en pesos.</DialogDescription>
      </DialogHeader>
      <ManualWithholdingFields {...fields} />
    </DialogContent>
  </Dialog>;
}

export function ManualWithholdingFields({ rules, initial, bases, onClose, onApply, onRemove,
  loading, error, manualBase = false, disabled = false, inline = false, maximumAmount, recordedByCustomer = false }: ManualWithholdingFieldsProps & {
  inline?: boolean; maximumAmount?: number; recordedByCustomer?: boolean;
}) {
  const [draft, setDraft] = useState<WithholdingAdjustment>(() => initial ?? {
    ruleId: "", ruleVersion: 0, manualLineId: crypto.randomUUID(), taxableBase: null, amount: null, reason: "",
  });
  const rule = rules.find(item => item.ruleId === draft.ruleId && item.version === draft.ruleVersion);
  const effectiveBases = manualBase && rule
    ? { ...bases, [rule.kind === "Vat" ? "vat" : "subtotal"]: draft.taxableBase ?? 0 }
    : bases;
  const values = rule && withholdingValues(rule, draft, effectiveBases);
  const exceedsPosition = !!values && maximumAmount !== undefined && values.amount > maximumAmount;
  const showBaseMessages = rule && values && (!inline || rule.minimumBase > 0 || values.amount > values.basis || exceedsPosition);
  const invalid = !values || recordedByCustomer && draft.amount == null || values.basis <= 0 || (!manualBase && values.basis > values.available)
    || values.amount <= 0 || values.amount > values.basis || exceedsPosition || (values.needsReason && !draft.reason.trim());
  const selectRule = (id: string) => {
    const selected = rules.find(item => item.ruleId === id);
    if (selected) setDraft({ ...draft, ruleId: id, ruleVersion: selected.version, taxableBase: null, amount: null, reason: "" });
  };
  const Footer = inline ? "div" : DialogFooter;
  return <>
    <div className={inline ? "grid min-w-0 grid-cols-[minmax(0,1fr)] items-start gap-3 sm:grid-cols-[minmax(0,1.45fr)_minmax(0,1fr)_minmax(0,1fr)]" : "space-y-4"}>
      {error ? <p role="alert" className="text-sm text-destructive">{error}</p>
        : loading ? <p role="status">Cargando retenciones…</p>
        : !rules.length ? <p className="text-sm text-muted-foreground">No hay más retenciones disponibles para esta operación.</p>
        : <div className="min-w-0 space-y-2"><Label>Retención</Label>
          <Select value={rule?.ruleId ?? ""} onValueChange={selectRule}>
            <SelectTrigger aria-label="Retención" className={inline ? "w-full min-w-0 [&>span]:truncate" : undefined}><SelectValue placeholder="Selecciona una retención" /></SelectTrigger>
            <SelectContent className={inline ? "max-w-[calc(100vw-2rem)]" : undefined}>{rules.map(item => <SelectItem
              key={item.ruleId} value={item.ruleId} className={inline ? "whitespace-normal break-words" : undefined}>
              {item.name} · {rateLabel(item)}{item.jurisdictionCode && " · " + item.jurisdictionCode}
            </SelectItem>)}</SelectContent>
          </Select>
          {inline && rule && <p className="break-words text-xs text-muted-foreground">
            PUC {recordedByCustomer ? rule.saleAccountCode : rule.purchaseAccountCode} · {recordedByCustomer ? rule.saleAccountName : rule.purchaseAccountName}
          </p>}
        </div>}
      {rule && values && <>
        <div className={inline ? "grid gap-3 min-[380px]:grid-cols-2 sm:col-span-2" : "grid gap-3 sm:grid-cols-2"}>
          <div className="space-y-2"><Label>{rule.kind === "Vat" ? "Base de IVA" : "Base sin impuestos"}</Label>
            <FormattedNumberInput ariaLabel="Base de retención" kind="currency" value={values.basis || ""}
              onValueChange={v => setDraft({ ...draft, taxableBase: !manualBase && v === values.available ? null : v ?? 0, amount: null })}/>
          </div>
          <div className="space-y-2"><Label>Valor retenido</Label>
            <FormattedNumberInput ariaLabel="Valor retenido" kind="currency"
              value={recordedByCustomer ? draft.amount ?? "" : values.amount || ""}
              onValueChange={v => setDraft({ ...draft, amount: recordedByCustomer ? v : v === values.expected ? null : v ?? 0 })}/>
          </div>
        </div>
        {showBaseMessages && <div className="space-y-1 text-sm sm:col-span-full">
          {(!inline || rule.minimumBase > 0) && <p className="text-muted-foreground">Base mínima de la operación · {pesos.format(rule.minimumBase)}</p>}
          {values.belowMinimum && <p role="alert" className="text-amber-700">El subtotal está por debajo de la base mínima.</p>}
          {!manualBase && values.basis > values.available && <p role="alert" className="text-destructive">La base supera {pesos.format(values.available)}.</p>}
          {values.amount > values.basis && <p role="alert" className="text-destructive">El valor supera la base.</p>}
          {exceedsPosition && <p role="alert" className="text-destructive">La retención supera el valor disponible para aplicar a la factura.</p>}
        </div>}
        {values.needsReason && <div className="space-y-2 sm:col-span-full"><Label htmlFor={draft.manualLineId}>Motivo del ajuste</Label>
          <Textarea id={draft.manualLineId} required maxLength={500} value={draft.reason}
            onChange={event => setDraft({ ...draft, reason: event.target.value })}/></div>}
      </>}
    </div>
      <Footer className={inline ? "flex flex-wrap justify-end gap-2" : "gap-2"}>
        {onRemove && <Button type="button" variant="ghost" className="text-destructive sm:mr-auto" onClick={onRemove}>Quitar</Button>}
        <Button type="button" variant="outline" onClick={onClose}>Cancelar</Button>
        <Button type="button" disabled={disabled || invalid || !!error || loading}
          onClick={() => rule && values && onApply({ ...draft, reason: values.needsReason ? draft.reason.trim() : "" },
            rule, values.basis, values.amount)}>{initial ? "Guardar cambios" : recordedByCustomer ? "Registrar retención" : "Agregar retención"}</Button>
      </Footer>
  </>;
}
