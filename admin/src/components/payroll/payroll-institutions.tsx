"use client";

import { useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { PartySelect } from "@/components/parties/party-role-select";
import { Button } from "@/components/ui/button";
import { Card, CardHeader, CardTitle } from "@/components/ui/card";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { useTenantContextStore } from "@/stores/tenant-context-store";
import { payrollApi, payrollInstitutionFields, type PayrollHistoryPage, type PayrollInstitution, type PayrollInstitutionKind } from "@/services/api/payroll";

export function PayrollInstitutions({ canConfigure }: {canConfigure:boolean}) {
  const [open, setOpen] = useState(false);
  const tenant = useTenantContextStore(state => state.selectedTenantId);
  return <Card className="rounded-3xl lg:col-span-2">
    <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-3">
      <CardTitle>Entidades de afiliación</CardTitle>
      <Button type="button" variant="outline" onClick={()=>setOpen(true)}>Abrir catálogo</Button>
    </CardHeader>
    {open && tenant && <InstitutionMaster key={tenant} tenant={tenant} canConfigure={canConfigure} onClose={()=>setOpen(false)}/>}
  </Card>;
}

function InstitutionMaster({ tenant, canConfigure, onClose }: {tenant:string;canConfigure:boolean;onClose:()=>void}) {
  const client = useQueryClient();
  const [kind, setKind] = useState<PayrollInstitutionKind>(payrollInstitutionFields[0].kind);
  const [page, setPage] = useState(1);
  const [draftSearch, setDraftSearch] = useState("");
  const [search, setSearch] = useState("");
  const [partyId, setPartyId] = useState("");
  const scope = ["payroll-institutions",tenant,kind];
  const key = [...scope,"master",page,search];
  const list = useQuery({
    queryKey:key,
    queryFn:()=>payrollApi.institutions(kind,{page,pageSize:20,search}),
    staleTime:Infinity, refetchOnWindowFocus:false, refetchOnReconnect:false,
  });
  const save = useMutation({
    mutationFn:({id,active,version}:{id:string;active:boolean;version:string|null})=>
      payrollApi.saveInstitution(kind,id,{isActive:active,rowVersion:version}),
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
      if(!submitted.version)setPartyId("");
    },
  });
  const busy = save.isPending;
  function selectKind(next:PayrollInstitutionKind){
    setKind(next); setPage(1); setDraftSearch(""); setSearch(""); setPartyId(""); save.reset();
  }
  return <Dialog open onOpenChange={value=>{if(!value&&!busy)onClose();}}>
    <DialogContent className="flex max-h-[90dvh] max-w-3xl flex-col gap-4 overflow-hidden" showClose={!busy}>
      <DialogHeader>
        <DialogTitle>Catálogo de entidades de afiliación</DialogTitle>
        <DialogDescription>Las entidades activas se ofrecen al crear o editar contratos de nómina.</DialogDescription>
      </DialogHeader>
      <div className="flex flex-wrap gap-2" role="group" aria-label="Tipo de afiliación">
        {payrollInstitutionFields.map(item=><Button key={item.kind} type="button" size="sm" disabled={busy}
          variant={kind===item.kind?"default":"outline"} aria-pressed={kind===item.kind} onClick={()=>selectKind(item.kind)}>{item.label}</Button>)}
      </div>
      {canConfigure && <div className="flex flex-wrap items-end gap-2">
        <div className="min-w-[min(100%,15rem)] flex-1">
          <PartySelect partyType="Organization" value={partyId} onChange={setPartyId} disabled={busy}
            ariaLabel="Entidad jurídica para incorporar" placeholder="Buscar entidad jurídica"/>
        </div>
        <Button type="button" disabled={busy||!partyId} onClick={()=>save.mutate({id:partyId,active:true,version:null})}>Agregar entidad</Button>
      </div>}
      <form className="flex gap-2" onSubmit={event=>{event.preventDefault();setSearch(draftSearch.trim());setPage(1);}}>
        <Input className="min-w-0" aria-label="Buscar en entidades de nómina" placeholder="Nombre o NIT" maxLength={160}
          value={draftSearch} disabled={busy} onChange={event=>setDraftSearch(event.target.value)}/>
        <Button variant="outline" type="submit" disabled={busy}>Buscar</Button>
      </form>
      {(save.isError||list.isError) && <div role="alert" className="text-sm text-destructive">{(save.error??list.error)?.message}
        <Button variant="ghost" type="button" onClick={()=>{save.reset();void list.refetch();}}>Actualizar catálogo</Button></div>}
      <div className="min-h-32 flex-1 space-y-2 overflow-y-auto">
        {list.isFetching && <p role="status" className="text-sm text-muted-foreground">Consultando entidades…</p>}
        {!list.isFetching && list.data?.items.length===0 && <p className="py-6 text-center text-sm text-muted-foreground">Todavía no hay entidades para esta búsqueda.</p>}
        {list.data?.items.map(row=><div key={row.partyId} className="flex flex-wrap items-center justify-between gap-2 rounded-lg border p-3">
          <div className="min-w-0 break-words text-sm"><b>{row.name}</b><p className="text-muted-foreground">{row.identification ? row.identification + " · " : ""}{row.isActive?"Activa":"Inactiva"}</p></div>
          {canConfigure && <Button type="button" size="sm" variant="outline" disabled={busy}
            onClick={()=>save.mutate({id:row.partyId,active:!row.isActive,version:row.rowVersion})}>{row.isActive?"Desactivar":"Activar"}</Button>}
        </div>)}
      </div>
      <DialogFooter className="flex-wrap sm:justify-between">
        <div className="flex items-center gap-2">
          <Button type="button" size="sm" variant="outline" disabled={page<=1||busy||list.isFetching} onClick={()=>setPage(page-1)}>Anterior</Button>
          <span className="text-sm">Página {page}</span>
          <Button type="button" size="sm" variant="outline" disabled={page>=(list.data?.totalPages??0)||busy||list.isFetching} onClick={()=>setPage(page+1)}>Siguiente</Button>
        </div>
        <Button type="button" variant="secondary" disabled={busy} onClick={onClose}>Cerrar</Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>;
}
