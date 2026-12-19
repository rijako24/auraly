"use client";

import { useCallback, useState } from "react";
import { Pencil, Plus, Trash2 } from "lucide-react";
import { Button } from "@/components/ui/button";
import { useQuery } from "@tanstack/react-query";
import { preferredWithholdings, selectedWithholdings, type WithholdingBases } from "@/lib/manual-withholdings";
import { taxationApi, type WithholdingAdjustment, type WithholdingRule } from "@/services/api/taxation";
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

export function WithholdingAdjustmentEditor({ bases, adjustments, rules, onChange, disabled }: {
  bases: WithholdingBases; adjustments: WithholdingAdjustment[]; rules: WithholdingRule[];
  onChange: (adjustments: WithholdingAdjustment[]) => void; disabled: boolean;
}) {
  const [editing, setEditing] = useState<WithholdingAdjustment | null>();
  const usable = rules.filter(rule => rule.isActive && rule.purchaseAccountId);
  const remaining = adjustments.filter(item => item.manualLineId !== editing?.manualLineId);
  return <div className="space-y-2">
    <Button type="button" variant="outline" disabled={disabled} onClick={() => setEditing(null)}>
      <Plus className="size-4" />Agregar retención
    </Button>
    {selectedWithholdings(usable, adjustments, bases).map(({ item, rule, values }) =>
      <div key={item.manualLineId} className="flex items-center gap-2 text-sm">
        <span className="flex-1">{rule?.name ?? "Retención desactualizada"}</span>
        <span className="tabular-nums">{values?.amount.toLocaleString("es-CO")}</span>
        <Button type="button" variant="ghost" size="icon" aria-label="Editar retención" disabled={disabled}
          onClick={() => setEditing(item)}><Pencil className="size-4"/></Button>
        <Button type="button" variant="ghost" size="icon" aria-label="Quitar retención" disabled={disabled}
          onClick={() => onChange(adjustments.filter(other => other !== item))}><Trash2 className="size-4"/></Button>
      </div>)}
    {editing !== undefined && <ManualWithholdingDialog bases={bases}
      rules={usable.filter(rule => !remaining.some(item => item.ruleId === rule.ruleId))}
      initial={editing ?? undefined} onClose={() => setEditing(undefined)}
      onApply={item => { onChange([...remaining, item]); setEditing(undefined); }}/>}
  </div>;
}
