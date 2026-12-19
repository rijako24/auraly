"use client";

import { useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { CirclePlus, Pencil } from "lucide-react";
import { selectedWithholdings, type ManualRule, type WithholdingBases } from "@/lib/manual-withholdings";
import type { WithholdingAdjustment } from "@/services/api/taxation";
import type { PosClient } from "@/services/pos/pos-edge-client";
import { ManualWithholdingDialog } from "./manual-withholding-dialog";

export function useSaleWithholdings(scope: string, client: PosClient | null, enabled: boolean,
  bases: WithholdingBases, gross: number) {
  const [state, setState] = useState<{ scope: string; rules: ManualRule[]; items: WithholdingAdjustment[] }>({
    scope, rules: [], items: [],
  });
  const [editing, setEditing] = useState<WithholdingAdjustment | null>();
  if (state.scope !== scope) {
    setState({ scope, rules: [], items: [] });
    setEditing(undefined);
  }
  const catalog = useQuery({
    queryKey: ["sale-withholdings", scope, client?.mode],
    queryFn: () => client!.listSaleWithholdings(),
    enabled: !!client && enabled && editing !== undefined,
    refetchOnWindowFocus: false, retry: false,
  });
  const items = enabled && state.scope === scope ? state.items : [];
  const lines = selectedWithholdings(state.rules, items, bases);
  const total = Number(lines.reduce((sum, line) => sum + (line.values?.amount ?? 0), 0).toFixed(2));
  const invalid = lines.some(({ values, item }) => !values || values.basis <= 0 || values.basis > values.available ||
    values.amount <= 0 || values.amount > values.basis || (values.needsReason && !item.reason));
  const error = invalid || (total > 0 && total >= gross) ? "Revisa la base y el valor de las retenciones." : "";
  const remaining = items.filter(item => item.manualLineId !== editing?.manualLineId);
  const rules = (catalog.data ?? []).filter(rule => rule.saleAccountId);
  const update = (next: WithholdingAdjustment[]) => {
    setState({ scope, items: next, rules: [...rules, ...state.rules.filter(old =>
      !rules.some(value => value.ruleId === old.ruleId && value.version === old.version))] });
    setEditing(undefined);
  };
  const button = enabled && <button type="button" title="Agregar retención" aria-label="Agregar retención"
    className="inline-flex size-7 items-center justify-center rounded-md align-middle hover:bg-current/10"
    onClick={() => setEditing(null)}><CirclePlus className="size-4"/></button>;
  const rows = <>
    {lines.map(({ rule, item, values }) => <button type="button" key={item.manualLineId}
      aria-label={`Editar retención ${rule?.name ?? ""}`} title={rule?.name}
      className="flex w-full items-center gap-1 py-1 text-left text-sm" onClick={() => setEditing(item)}>
      <Pencil className="size-3"/><span className="flex-1 truncate">{lines.length === 1 ? "Retenciones" : rule?.name ?? "Revisar retención"}</span>
      <span className="font-semibold tabular-nums">−$ {values?.amount.toLocaleString("es-CO")}</span>
    </button>)}
    {error && <p role="alert" className="text-sm">{error}</p>}
    {enabled && editing !== undefined && <ManualWithholdingDialog
      rules={rules.filter(rule => !remaining.some(item => item.ruleId === rule.ruleId))}
      bases={bases} initial={editing ?? undefined} loading={catalog.isFetching}
      error={catalog.isError ? "No se pudo cargar el catálogo. Vuelve a abrir la retención." : undefined}
      onClose={() => setEditing(undefined)} onRemove={editing ? () => update(remaining) : undefined}
      onApply={item => update([...remaining, item])}/>}
  </>;
  return { button, rows, total, error, adjustments: items.length ? items : undefined };
}
