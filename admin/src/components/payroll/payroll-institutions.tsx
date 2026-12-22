"use client";

import { useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Plus } from "lucide-react";
import { Badge } from "@/components/ui/badge";
import { Checkbox } from "@/components/ui/checkbox";
import { calculateTenantVerificationDigit } from "@/lib/tenant-legal-identity";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { useTenantContextStore } from "@/stores/tenant-context-store";
import { payrollApi, type PayrollHistoryPage, type PayrollInstitution, type PayrollInstitutionKind } from "@/services/api/payroll";

type InstitutionChange =
  | { id: string; active: boolean; version: string }
  | { registrationId: string; name: string; nit: string; isActive: boolean; rowVersion: string | null };

export function PayrollInstitutions({ kind, title, canConfigure }: {
  kind: PayrollInstitutionKind; title: string; canConfigure: boolean;
}) {
  const tenant = useTenantContextStore(state => state.selectedTenantId);
  const client = useQueryClient();
  const [page, setPage] = useState(1);
  const [draftSearch, setDraftSearch] = useState("");
  const [search, setSearch] = useState("");
  const [registrationId, setRegistrationId] = useState<string>();
  const [name, setName] = useState("");
  const [nit, setNit] = useState("");
  const [activeOverride, setActiveOverride] = useState<boolean>();
  const validNit = /^[1-9]\d{8}$/.test(nit.trim());
  const identity = useQuery({
    queryKey:["payroll-institution-identity",tenant,kind,nit.trim()],
    queryFn:()=>payrollApi.institutionIdentity(kind,nit.trim()),
    enabled:!!tenant && !!registrationId && validNit,
    retry:false, refetchOnWindowFocus:false, refetchOnReconnect:false,
  });
  const knownName = identity.data?.name;
  const legalName = knownName ?? name;
  const active = activeOverride ?? identity.data?.isActive ?? true;
  const scope = ["payroll-institutions",tenant,kind];
  const key = [...scope,"master",page,search];
  const list = useQuery({
    queryKey:key,
    queryFn:()=>payrollApi.institutions(kind,{page,pageSize:20,search}),
    staleTime:Infinity, refetchOnWindowFocus:false, refetchOnReconnect:false,
  });
  const save = useMutation({
    mutationFn: (change: InstitutionChange) => "id" in change
      ? payrollApi.saveInstitution(kind,change.id,{isActive:change.active,rowVersion:change.version})
      : payrollApi.registerInstitution(kind,change),
    onSuccess:(updated, submitted)=>{
      if(useTenantContextStore.getState().selectedTenantId!==tenant)return;
      const current = client.getQueryData<PayrollHistoryPage<PayrollInstitution>>(key);
      void client.invalidateQueries({queryKey:scope,refetchType:"none"});
      if(current?.items.some(row=>row.partyId===updated.partyId)){
        client.setQueryData(key,{...current,items:current.items.map(row=>row.partyId===updated.partyId?updated:row)});
      } else {
        // Membership can change the filtered page and its totals.
        void list.refetch();
      }
      if ("registrationId" in submitted) setRegistrationId(undefined);
    },
  });
  const busy = save.isPending;
  const canSubmit = validNit && identity.isSuccess && !identity.isFetching && legalName.trim().length > 0;
  const createLabel = kind === "Pension" || kind === "Severance" ? `Nuevo ${title.toLowerCase()}` : `Nueva ${title}`;
  return <Card role="region" aria-label={title} className="min-w-0 rounded-3xl">
    <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-3">
      <CardTitle>{title}</CardTitle>
      {canConfigure && <Button size="sm" disabled={busy} onClick={() => {
        save.reset();
        setName("");
        setNit("");
        setActiveOverride(undefined);
        setRegistrationId(crypto.randomUUID());
      }}>
        <Plus className="size-4" />{createLabel}
      </Button>}
    </CardHeader>
    {registrationId && <Dialog open onOpenChange={open => { if (!open && !busy) setRegistrationId(undefined); }}>
      <DialogContent className="max-h-[90dvh] overflow-y-auto sm:max-w-lg">
        <DialogHeader>
          <DialogTitle>{createLabel}</DialogTitle>
          <DialogDescription>La entidad se podrá seleccionar en los contratos.</DialogDescription>
        </DialogHeader>
        <form className="grid gap-4" onSubmit={event => {
          event.preventDefault();
          if (canSubmit && !busy) save.mutate({registrationId, name: legalName.trim(), nit: nit.trim(),
            isActive: active, rowVersion: identity.data?.rowVersion ?? null});
        }}>
          <div className="grid grid-cols-[minmax(0,1fr)_4rem] gap-3">
            <label className="grid gap-2 text-sm font-medium">NIT sin dígito de verificación
              <Input required inputMode="numeric" maxLength={9} value={nit} disabled={busy}
                onChange={event=>{
                  setNit(event.target.value);
                  setName("");
                  setActiveOverride(undefined);
                  save.reset();
                }} placeholder="9 dígitos" />
            </label>
            <label className="grid content-end gap-2 text-sm font-medium">DV
              <Input readOnly className="bg-muted text-center"
                value={validNit ? calculateTenantVerificationDigit("NIT",nit.trim()) ?? "" : ""} />
            </label>
          </div>
          {!!nit.trim() && !validNit && <p className="text-sm text-destructive">Escribe 9 dígitos sin puntos ni guiones.</p>}
          {validNit && identity.isFetching && <p role="status" className="text-sm text-muted-foreground">Consultando NIT…</p>}
          {validNit && identity.isError && <div role="alert" className="flex flex-wrap items-center gap-2 text-sm text-destructive">
            <span>{identity.error.message}</span>
            <Button type="button" variant="outline" size="sm" onClick={()=>void identity.refetch()}>Reintentar</Button>
          </div>}
          <label className="grid gap-2 text-sm font-medium">Razón social
            <Input required maxLength={200} value={legalName} readOnly={!!knownName} disabled={busy || !identity.isSuccess}
              onChange={event=>setName(event.target.value)} />
          </label>
          <label className="flex items-center gap-2 text-sm font-medium">
            <Checkbox checked={active} disabled={busy} onCheckedChange={value=>setActiveOverride(value===true)} />
            Entidad activa
          </label>
          {save.error && <p role="alert" className="text-sm text-destructive">{save.error.message}</p>}
          <DialogFooter>
            <Button type="button" variant="outline" disabled={busy} onClick={() => setRegistrationId(undefined)}>Cancelar</Button>
            <Button type="submit" disabled={!canSubmit || busy}>{busy ? "Guardando…" : "Guardar entidad"}</Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>}
    <CardContent className="space-y-4">
      <form className="flex gap-2" onSubmit={event=>{event.preventDefault();setSearch(draftSearch.trim());setPage(1);}}>
        <Input className="min-w-0" aria-label="Buscar en entidades de nómina" placeholder="Nombre o NIT" maxLength={160}
          value={draftSearch} disabled={busy} onChange={event=>setDraftSearch(event.target.value)}/>
        <Button variant="outline" type="submit" disabled={busy}>Buscar</Button>
      </form>
      {!registrationId && (save.isError||list.isError) && <div role="alert" className="text-sm text-destructive">{(save.error??list.error)?.message}
        <Button variant="ghost" type="button" onClick={()=>{save.reset();void list.refetch();}}>Actualizar catálogo</Button></div>}
      <div className="min-h-32 flex-1 space-y-2 overflow-y-auto">
        {list.isFetching && <p role="status" className="text-sm text-muted-foreground">Consultando entidades…</p>}
        {!list.isFetching && list.data?.items.length===0 && <p className="py-6 text-center text-sm text-muted-foreground">Todavía no hay entidades para esta búsqueda.</p>}
        {list.data?.items.map(row=><div key={row.partyId} className="flex flex-wrap items-center justify-between gap-2 rounded-lg border p-3">
          <div className="min-w-0 break-words text-sm">
            <b>{row.name}</b>
            {row.identification && <p className="text-muted-foreground">NIT {row.identification}</p>}
          </div>
          <Badge variant={row.isActive ? "secondary" : "outline"}>{row.isActive ? "Activa" : "Inactiva"}</Badge>
          {canConfigure && <Button type="button" size="sm" variant="outline" disabled={busy}
            onClick={()=>save.mutate({id:row.partyId,active:!row.isActive,version:row.rowVersion})}>{row.isActive?"Desactivar":"Activar"}</Button>}
        </div>)}
      </div>
      <div className="flex flex-wrap justify-between gap-2">
        <div className="flex items-center gap-2">
          <Button type="button" size="sm" variant="outline" disabled={page<=1||busy||list.isFetching} onClick={()=>setPage(page-1)}>Anterior</Button>
          <span className="text-sm">Página {page}</span>
          <Button type="button" size="sm" variant="outline" disabled={page>=(list.data?.totalPages??0)||busy||list.isFetching} onClick={()=>setPage(page+1)}>Siguiente</Button>
        </div>
      </div>
    </CardContent>
  </Card>;
}
