"use client";

import { useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Pencil, Plus } from "lucide-react";
import { toast } from "sonner";
import { AccountSelect } from "@/components/accounting/account-select";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { Switch } from "@/components/ui/switch";
import { cashMovementReasonsApi, type CashMovementDirection, type CashMovementReasonDraft } from "@/services/api/cash-movement-reasons";

const directions = { In: "Entrada de dinero", Out: "Salida de dinero" } as const;

export function CashMovementReasonMaster({ tenantId, businessId }: { tenantId: string; businessId: string }) {
  const queryClient = useQueryClient();
  const queryKey = ["cash-reasons-master", tenantId, businessId];
  const query = useQuery({ queryKey, queryFn: () => cashMovementReasonsApi.list(businessId) });
  const [draft, setDraft] = useState<CashMovementReasonDraft | null>(null);
  const reasons = query.data ?? [];
  const existing = reasons.find(item => item.reasonId === draft?.reasonId);
  const inherited = draft?.counterpartAccountingCategory && existing?.effectiveAccountId && !existing.counterpartAccountId
    ? existing.effectiveAccountId : null;
  const selectedAccount = draft?.counterpartAccountId ?? inherited ?? "";
  const required = reasons.some(item => item.isAccountingRequired) && draft?.isActive;
  const selectedLabel = existing?.effectiveAccountId && existing.accountCode && existing.accountName
    ? [{ accountId: existing.effectiveAccountId, code: existing.accountCode, name: existing.accountName }]
    : [];
  const save = useMutation({
    mutationFn: cashMovementReasonsApi.save,
    onSuccess: saved => {
      queryClient.setQueryData<typeof reasons>(queryKey, current =>
        [...(current ?? []).filter(item => item.reasonId !== saved.reasonId), saved]
          .sort((a, b) => a.direction.localeCompare(b.direction) || a.name.localeCompare(b.name, "es")));
      setDraft(null);
      toast.success("Motivo guardado");
    },
  });

  function addReason() {
    const reasonId = crypto.randomUUID();
    save.reset();
    setDraft({
      reasonId, businessId, code: reasonId.replaceAll("-", "").toUpperCase(), name: "", direction: "In",
      counterpartAccountingCategory: null, counterpartAccountId: null, defaultCostCenterId: null,
      requiresReference: false, isActive: true,
    });
  }

  if (query.isPending) return <p role="status" className="p-4 text-sm text-muted-foreground">Cargando motivos de caja…</p>;
  if (query.isError) return <div role="alert" className="space-y-2 p-4 text-sm">
    <p>{query.error.message}</p><Button variant="outline" onClick={() => void query.refetch()}>Reintentar</Button>
  </div>;

  return <div className="grid items-start gap-5 xl:grid-cols-2">
    <Card>
      <CardHeader className="flex-row items-center justify-between gap-3">
        <CardTitle>Motivos de caja</CardTitle>
        <Button onClick={addReason} disabled={save.isPending}><Plus className="h-4 w-4" />Nuevo motivo</Button>
      </CardHeader>
      <CardContent className="space-y-2">
        {reasons.map(item => <button key={item.reasonId} type="button" disabled={save.isPending}
          onClick={() => { save.reset(); setDraft(item); }}
          className="flex w-full items-center gap-3 rounded-xl border p-3 text-left hover:bg-muted/40">
          <span className="min-w-0 flex-1">
            <strong className="block break-words">{item.name}</strong>
            <span className="block break-words text-sm text-muted-foreground">{directions[item.direction]}</span>
            <span className="block break-words text-sm text-muted-foreground">
              {item.isAccountingConfigured ? `${item.accountCode} · ${item.accountName}` : "Sin cuenta del PUC"}
            </span>
          </span>
          {!item.isActive && <Badge variant="secondary">Inactivo</Badge>}
          <Pencil className="h-4 w-4 shrink-0" aria-hidden="true" />
        </button>)}
        {!reasons.length && <p className="p-3 text-sm text-muted-foreground">Esta sede aún no tiene motivos de caja.</p>}
      </CardContent>
    </Card>
    {draft && <Card>
      <CardHeader>
        <CardTitle>{existing ? "Editar motivo" : "Nuevo motivo"}</CardTitle>
        <CardDescription>El personal de caja elige el motivo al registrar una entrada o salida.</CardDescription>
      </CardHeader>
      <CardContent>
        <form className="space-y-4" onSubmit={event => { event.preventDefault(); save.mutate(draft); }}>
          <div className="space-y-2"><Label htmlFor="cash-reason-name">Nombre</Label>
            <Input id="cash-reason-name" maxLength={120} required value={draft.name}
              onChange={event => setDraft({ ...draft, name: event.target.value })} disabled={save.isPending} /></div>
          <div className="space-y-2"><Label htmlFor="cash-reason-direction">Tipo de movimiento</Label>
            <Select value={draft.direction} onValueChange={(direction: CashMovementDirection) => setDraft({ ...draft, direction })} disabled={!!existing || save.isPending}>
              <SelectTrigger id="cash-reason-direction"><SelectValue /></SelectTrigger>
              <SelectContent>{Object.entries(directions).map(([value, label]) => <SelectItem key={value} value={value}>{label}</SelectItem>)}</SelectContent>
            </Select></div>
          <div className="space-y-2"><Label>Cuenta de contrapartida del PUC {required ? "*" : "(opcional)"}</Label>
            <AccountSelect value={selectedAccount} accounts={selectedLabel} cashReasonOnly resolveMissing={false}
              ariaLabel="Cuenta de contrapartida del PUC" disabled={save.isPending}
              onChange={accountId => setDraft({ ...draft, counterpartAccountId: accountId || null })} />
            {inherited && !draft.counterpartAccountId && <p className="text-xs text-muted-foreground">Cuenta vigente de la configuración contable de la sede.</p>}
            {!required && (draft.counterpartAccountId || draft.counterpartAccountingCategory) &&
              <Button type="button" variant="ghost" size="sm" disabled={save.isPending}
                onClick={() => setDraft({ ...draft, counterpartAccountId: null, counterpartAccountingCategory: null })}>Quitar cuenta</Button>}
          </div>
          <label className="flex items-center justify-between gap-3 rounded-xl border p-3 text-sm">
            Exigir referencia<Switch checked={draft.requiresReference} disabled={save.isPending}
              onCheckedChange={requiresReference => setDraft({ ...draft, requiresReference })} />
          </label>
          <label className="flex items-center justify-between gap-3 rounded-xl border p-3 text-sm">
            Motivo activo<Switch checked={draft.isActive} disabled={save.isPending}
              onCheckedChange={isActive => setDraft({ ...draft, isActive })} />
          </label>
          {save.isError && <p role="alert" className="text-sm text-destructive">{save.error.message}</p>}
          <div className="flex flex-wrap gap-2">
            <Button type="submit" disabled={save.isPending || !draft.name.trim() || (!!required && !selectedAccount)}>{save.isPending ? "Guardando…" : "Guardar motivo"}</Button>
            <Button type="button" variant="outline" disabled={save.isPending} onClick={() => setDraft(null)}>Cancelar</Button>
          </div>
        </form>
      </CardContent>
    </Card>}
  </div>;
}
