"use client";

import { useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { ReasonList } from "@/components/masters/reason-list";
import { toast } from "sonner";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Switch } from "@/components/ui/switch";
import { inventoryApi, type InventoryReasonItem } from "@/services/api/inventory";
const newReason = (operationType: string) => ({ operationType, name: "", isActive: true, displayOrder: 10, requiresReference: false });

export function InventoryReasonMaster({ canManage, operationType, tenantId, businessId, onSaving }: {
  canManage: boolean; operationType: string; tenantId: string; businessId: string; onSaving: (saving: boolean) => void;
}) {
  const queryClient = useQueryClient();
  const queryKey = ["inventory-reasons", businessId, operationType, "master", tenantId];
  const query = useQuery({ queryKey, queryFn: () => inventoryApi.reasons({ operationType, includeInactive: true }) });
  const [selected, setSelected] = useState<InventoryReasonItem | null>(null);
  const [form, setForm] = useState(() => newReason(operationType));
  const save = useMutation({
    mutationFn: () => inventoryApi.saveReason(selected?.inventoryReasonId ?? null, form),
    onMutate: () => onSaving(true),
    onSettled: () => onSaving(false),
    onSuccess: saved => {
      queryClient.setQueryData<InventoryReasonItem[]>(queryKey, current =>
        [...(current ?? []).filter(item => item.inventoryReasonId !== saved.inventoryReasonId), saved]
          .sort((a, b) => a.displayOrder - b.displayOrder || a.name.localeCompare(b.name, "es")));
      void queryClient.invalidateQueries({ queryKey: ["inventory-reasons", businessId, operationType], exact: true, refetchType: "none" });
      void queryClient.invalidateQueries({ predicate: ({ queryKey: key }) => key[0] === "business-reasons" && key.includes(operationType), refetchType: "none" });
      toast.success(selected ? "Motivo actualizado" : "Motivo creado");
      setSelected(null); setForm(newReason(operationType));
    },
    onError: (error) => toast.error(error instanceof Error ? error.message : "No fue posible guardar el motivo"),
  });
  const edit = (item: InventoryReasonItem) => { setSelected(item); setForm({ operationType: item.operationType, name: item.name, isActive: item.isActive, displayOrder: item.displayOrder, requiresReference: item.requiresReference }); };

  if (query.isPending) return <p role="status">Cargando motivos…</p>;
  if (query.isError) return <p role="alert">{query.error.message}</p>;
  return <div className="grid items-start gap-5 xl:grid-cols-[1.2fr_.8fr]">
    <ReasonList items={query.data} itemKey={item => item.inventoryReasonId} disabled={save.isPending}
      onSelect={edit} />
    <Card className="min-w-0"><CardHeader><CardTitle>{selected ? "Editar motivo" : "Nuevo motivo"}</CardTitle><CardDescription>El código interno lo genera Auraly y no se solicita al usuario.</CardDescription></CardHeader><CardContent className="space-y-4">
      <div className="space-y-2"><Label htmlFor="reason-name">Nombre visible</Label><Input id="reason-name" value={form.name} onChange={(event) => setForm({ ...form, name: event.target.value })} disabled={!canManage || save.isPending} /></div>
      <div className="space-y-2"><Label>Orden</Label><Input type="number" min={0} max={9999} value={form.displayOrder} onChange={(event) => setForm({ ...form, displayOrder: Number(event.target.value) })} disabled={!canManage || save.isPending} /></div>
      <label className="flex items-center justify-between rounded-xl border p-3"><span><b className="block text-sm">Exigir referencia o soporte</b><small className="text-muted-foreground">La operación no podrá confirmarse sin una nota de referencia.</small></span><Switch checked={form.requiresReference} onCheckedChange={(value) => setForm({ ...form, requiresReference: value })} disabled={!canManage || save.isPending} /></label>
      <label className="flex items-center justify-between rounded-xl border p-3"><span><b className="block text-sm">Motivo activo</b><small className="text-muted-foreground">Los documentos anteriores conservan su trazabilidad.</small></span><Switch checked={form.isActive} onCheckedChange={(value) => setForm({ ...form, isActive: value })} disabled={!canManage || save.isPending} /></label>
      <div className="flex gap-2"><Button className="flex-1" onClick={() => save.mutate()} disabled={!canManage || !form.name.trim() || save.isPending}>{selected ? "Guardar cambios" : "Crear motivo"}</Button>{selected && <Button variant="outline" disabled={save.isPending} onClick={() => { setSelected(null); setForm(newReason(operationType)); }}>Cancelar</Button>}</div>
    </CardContent></Card>
  </div>;
}
