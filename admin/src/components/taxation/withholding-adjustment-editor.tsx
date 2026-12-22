"use client";

import { useCallback, useState } from "react";
import { Pencil, Plus, Trash2 } from "lucide-react";
import { Button } from "@/components/ui/button";
import { useQuery } from "@tanstack/react-query";
import { preferredWithholdings, selectedWithholdings, type WithholdingBases } from "@/lib/manual-withholdings";
import { formatCurrency } from "@/lib/utils";
import { taxationApi, type WithholdingAdjustment, type WithholdingCalculation, type WithholdingRule } from "@/services/api/taxation";
import { ManualWithholdingDialog } from "./manual-withholding-dialog";

export function useSupplierWithholdings(businessId: string | null, supplierId: string | undefined,
  enabled: boolean, catalog: { data?: WithholdingRule[]; isError: boolean; isLoading: boolean }) {
  const active = !!(enabled && supplierId && businessId);
  const profile = useQuery({ queryKey: ["withholding-profile", businessId, supplierId],
    queryFn: () => taxationApi.getProfile(supplierId!), enabled: active, retry: false, refetchOnWindowFocus: false });
  const { data, isError, isLoading } = catalog;
  return useCallback((bases: WithholdingBases) => {
    const choices = active ? profile.data?.withholdings ?? [] : [];
    if (active && (profile.isError || (isError && choices.some(choice => choice.ruleId))))
      return { error: "No se pudieron consultar las retenciones del proveedor.", items: [] };
    if (active && (profile.isLoading || (isLoading && choices.some(choice => choice.ruleId))))
      return { error: "Consultando retenciones del proveedor…", items: [] };
    return preferredWithholdings(choices, data ?? [], "purchase", bases);
  }, [active, profile.data, profile.isError, profile.isLoading, data, isError, isLoading]);
}

export function WithholdingAdjustmentEditor({ bases, adjustments, rules, onChange, disabled, panel }: {
  bases: WithholdingBases; adjustments: WithholdingAdjustment[]; rules: WithholdingRule[];
  onChange: (adjustments: WithholdingAdjustment[]) => void; disabled: boolean;
  panel?: { lines?: WithholdingCalculation["lines"] };
}) {
  const [editing, setEditing] = useState<WithholdingAdjustment | null>();
  const usable = rules.filter(rule => rule.isActive && rule.purchaseAccountId);
  const remaining = adjustments.filter(item => item.manualLineId !== editing?.manualLineId);
  const key = (ruleId: string, version: number) => `${ruleId}:${version}`;
  const calculated = new Map(panel?.lines?.map(line => [key(line.ruleId, line.ruleVersion), line]));
  const rows = selectedWithholdings(usable, adjustments, bases).map(({ item, rule, values }) => {
    const ruleKey = key(item.ruleId, item.ruleVersion);
    const preview = calculated.get(ruleKey);
    if (preview) calculated.delete(ruleKey);
    return { id: item.manualLineId, item, name: preview?.name ?? rule?.name ?? "Retención desactualizada",
      amount: preview?.amount ?? values?.amount ?? (panel ? item.amount : null) };
  });
  const visibleRows = [...rows, ...Array.from(calculated, ([id, line]) => ({ id, item: null, name: line.name, amount: line.amount }))];
  const grid = "grid grid-cols-[minmax(0,1fr)_max-content_4.5rem] items-center gap-2 px-3";
  return <div className={panel ? "min-w-0 space-y-3 rounded-xl border bg-card p-3" : "space-y-2"}>
    <div className={panel ? "flex flex-wrap items-center justify-between gap-2" : undefined}>
      {panel && <h3 className="text-sm font-semibold">Retenciones</h3>}
      <Button type="button" variant="outline" size={panel ? "sm" : "default"} disabled={disabled} onClick={() => setEditing(null)}>
        <Plus className="size-4" />Agregar retención
      </Button>
    </div>
    {panel && !visibleRows.length && <p className="text-sm text-muted-foreground">Sin retenciones aplicadas.</p>}
    {visibleRows.length > 0 && <div role={panel ? "table" : undefined} aria-label={panel ? "Retenciones aplicadas" : undefined}
      className={panel ? "divide-y overflow-hidden rounded-lg border" : "space-y-2"}>
      {panel && <div role="row" className={`${grid} bg-muted/60 py-2 text-xs font-medium text-muted-foreground`}>
        <span role="columnheader">Nombre</span><span role="columnheader" className="text-right">Valor</span>
        <span role="columnheader" className="sr-only">Acciones</span>
      </div>}
      {visibleRows.map(({ id, item, name, amount }) => <div key={id} role={panel ? "row" : undefined}
        className={panel ? `${grid} min-h-11 py-1 text-sm` : "flex items-center gap-2 text-sm"}>
        <span role={panel ? "cell" : undefined} className={panel ? "min-w-0 break-words" : "flex-1"}>{name}</span>
        <span role={panel ? "cell" : undefined} className={panel ? "whitespace-nowrap text-right font-medium tabular-nums" : "tabular-nums"}>
          {amount == null ? (panel ? "—" : "") : panel ? formatCurrency(amount, "COP", 4) : amount.toLocaleString("es-CO")}
        </span>
        <div role={panel ? "cell" : undefined} className={panel ? "flex justify-end" : "contents"}>
          {item && <>
            <Button type="button" variant="ghost" size="icon" aria-label="Editar retención" title={panel ? `Editar ${name}` : undefined}
              className={panel ? "size-8" : undefined} disabled={disabled}
              onClick={() => setEditing(item)}><Pencil className="size-4"/></Button>
            <Button type="button" variant="ghost" size="icon" aria-label="Quitar retención" title={panel ? `Quitar ${name}` : undefined}
              className={panel ? "size-8" : undefined} disabled={disabled}
              onClick={() => onChange(adjustments.filter(other => other !== item))}><Trash2 className="size-4"/></Button>
          </>}
        </div>
      </div>)}
    </div>}
    {editing !== undefined && <ManualWithholdingDialog bases={bases}
      rules={usable.filter(rule => !remaining.some(item => item.ruleId === rule.ruleId))}
      initial={editing ?? undefined} onClose={() => setEditing(undefined)}
      onApply={item => { onChange([...remaining, item]); setEditing(undefined); }}/>}
  </div>;
}
