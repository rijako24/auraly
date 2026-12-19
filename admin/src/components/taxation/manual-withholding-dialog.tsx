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

export function ManualWithholdingDialog({ rules, initial, bases, onClose, onApply, onRemove,
  loading, error, documentPicker, manualBase = false, disabled = false }: {
  rules: ManualRule[];
  initial?: WithholdingAdjustment;
  bases: WithholdingBases;
  onClose: () => void;
  onApply: (value: WithholdingAdjustment, rule: ManualRule, basis: number, amount: number) => void;
  onRemove?: () => void;
  loading?: boolean; error?: string; documentPicker?: React.ReactNode; manualBase?: boolean; disabled?: boolean;
}) {
  const [draft, setDraft] = useState<WithholdingAdjustment>(() => initial ?? {
    ruleId: "", ruleVersion: 0, manualLineId: crypto.randomUUID(), taxableBase: null, amount: null, reason: "",
  });
  const rule = rules.find(item => item.ruleId === draft.ruleId && item.version === draft.ruleVersion);
  const effectiveBases = manualBase && rule
    ? { ...bases, [rule.kind === "Vat" ? "vat" : "subtotal"]: draft.taxableBase ?? 0 }
    : bases;
  const values = rule && withholdingValues(rule, draft, effectiveBases);
  const invalid = !values || values.basis <= 0 || (!manualBase && values.basis > values.available)
    || values.amount <= 0 || values.amount > values.basis || (values.needsReason && !draft.reason.trim());
  const selectRule = (id: string) => {
    const selected = rules.find(item => item.ruleId === id);
    if (selected) setDraft({ ...draft, ruleId: id, ruleVersion: selected.version, taxableBase: null, amount: null, reason: "" });
  };
  return <Dialog open onOpenChange={open => { if (!open) onClose(); }}>
    <DialogContent className="max-h-[92dvh] overflow-y-auto sm:max-w-lg">
      <DialogHeader>
        <DialogTitle>{initial ? "Editar retención" : "Agregar retención"}</DialogTitle>
        <DialogDescription>Selecciona la retención y revisa el valor en pesos.</DialogDescription>
      </DialogHeader>
      {documentPicker}
      {error ? <p role="alert" className="text-sm text-destructive">{error}</p>
        : loading ? <p role="status">Cargando retenciones…</p>
        : !rules.length ? <p className="text-sm text-muted-foreground">No hay más retenciones disponibles para esta operación.</p>
        : <div className="space-y-2"><Label>Retención</Label>
          <Select value={rule?.ruleId ?? ""} onValueChange={selectRule}>
            <SelectTrigger aria-label="Retención"><SelectValue placeholder="Selecciona una retención" /></SelectTrigger>
            <SelectContent>{rules.map(item => <SelectItem key={item.ruleId} value={item.ruleId}>
              {item.name} · {rateLabel(item)}{item.jurisdictionCode && " · " + item.jurisdictionCode}
            </SelectItem>)}</SelectContent>
          </Select>
        </div>}
      {rule && values && <>
        <div className="grid gap-3 sm:grid-cols-2">
          <div className="space-y-2"><Label>{rule.kind === "Vat" ? "Base de IVA" : "Base sin impuestos"}</Label>
            <FormattedNumberInput ariaLabel="Base de retención" kind="currency" value={values.basis || ""}
              onValueChange={v => setDraft({ ...draft, taxableBase: !manualBase && v === values.available ? null : v ?? 0, amount: null })}/>
          </div>
          <div className="space-y-2"><Label>Valor retenido</Label>
            <FormattedNumberInput ariaLabel="Valor retenido" kind="currency" value={values.amount || ""}
              onValueChange={v => setDraft({ ...draft, amount: v === values.expected ? null : v ?? 0 })}/>
          </div>
        </div>
        <div className="text-sm text-muted-foreground">Base mínima de la operación · {pesos.format(rule.minimumBase)}</div>
        {values.belowMinimum && <p role="alert" className="text-sm text-amber-700">El subtotal está por debajo de la base mínima.</p>}
        {!manualBase && values.basis > values.available && <p role="alert" className="text-sm text-destructive">La base supera {pesos.format(values.available)}.</p>}
        {values.amount > values.basis && <p role="alert" className="text-sm text-destructive">El valor supera la base.</p>}
        {values.needsReason && <div className="space-y-2"><Label htmlFor="withholding-reason">Motivo del ajuste</Label>
          <Textarea id="withholding-reason" required maxLength={500} value={draft.reason}
            onChange={event => setDraft({ ...draft, reason: event.target.value })}/></div>}
      </>}
      <DialogFooter className="gap-2">
        {onRemove && <Button type="button" variant="ghost" className="text-destructive sm:mr-auto" onClick={onRemove}>Quitar</Button>}
        <Button type="button" variant="outline" onClick={onClose}>Cancelar</Button>
        <Button type="button" disabled={disabled || invalid || !!error || loading}
          onClick={() => rule && values && onApply({ ...draft, reason: values.needsReason ? draft.reason.trim() : "" },
            rule, values.basis, values.amount)}>{initial ? "Guardar cambios" : "Agregar retención"}</Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>;
}
