"use client";

import { DocumentNumbers } from "@/components/documents/document-numbers";

import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useEffect, useMemo, useRef, useState } from "react";
import { ArrowRight, ArrowUpDown, Download, Loader2, PackageCheck, Pencil, Plus, RotateCcw, Truck, X, XCircle, SlidersHorizontal, ChevronDown } from "lucide-react";
import { toast } from "sonner";
import { ReportViewer } from "@/components/reports/report-viewer";
import { DispatchPrintButton } from "@/components/dispatching/dispatch-print-button";
import { DeliveryDialog, useDeliveryEditor, DispatchBlindCloseDialog, DispatchExpensesPanel, ExpenseDialog } from "@/components/dispatching/transport-dispatch-app";
import { deliveryPaymentForms } from "@/components/dispatching/dispatch-payment-groups";
import { DispatchDriverSelect } from "@/components/dispatching/dispatch-driver-select";
import { DataTablePagination } from "@/components/tables/data-table-pagination";
import { ServerSearchInput } from "@/components/tables/server-search-input";
import { buildDispatchReportRows, dispatchReportColumns, type DispatchReportGroup } from "@/lib/dispatch-report";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Collapsible, CollapsibleContent, CollapsibleTrigger } from "@/components/ui/collapsible";
import { DatePicker } from "@/components/ui/date-picker";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { PagedEntitySelect } from "@/components/forms/paged-entity-select";
import { PartyRoleSelect } from "@/components/parties/party-role-select";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { useCreateDispatch, useDispatchCandidates, useDispatchDetail, useDispatches, useDispatchKey, useDispatchTransition } from "@/hooks/use-dispatches";
import { dispatchesApi, type DispatchStatus, type DispatchCandidateFilters, type DispatchCandidateSelectionItem, type DeliveryDocument, type DispatchDetail, type DispatchExecution } from "@/services/api/dispatches";
import { useBusinessDates } from "@/hooks/use-business-dates";
import { useAuthStore } from "@/stores/auth-store";
import { useBusinessContextStore } from "@/stores/business-context-store";

const statusLabels:Record<DispatchStatus,string>={Draft:"Preparado",Prepared:"Preparado",InVerification:"Preparado",Verified:"Preparado",Released:"Listo para salir",InDelivery:"En ruta",PendingSettlement:"Por liquidar",SettlementProcessing:"Procesando liquidación",SettlementAttention:"Requiere atención",Closed:"Liquidado",Cancelled:"Cancelado"};
const money=new Intl.NumberFormat("es-CO",{style:"currency",currency:"COP",maximumFractionDigits:0});
const dispatchDraftMoney = new Intl.NumberFormat("es-CO", {
  style:"currency", currency:"COP", minimumFractionDigits:0, maximumFractionDigits:2,
});
const addedDocumentColumns = "md:grid-cols-[minmax(0,1fr)_minmax(0,1.3fr)_minmax(0,1.1fr)_minmax(0,0.9fr)_minmax(5rem,0.9fr)_2.25rem]";

export default function DispatchesPage(){
  const businessId=useBusinessContextStore(state=>state.selectedBusinessId);
  const permissionValues=useAuthStore(state=>state.user?.permissions);
  const permissions=useMemo(()=>new Set(permissionValues??[]),[permissionValues]);
  const {timeZone}=useBusinessDates(businessId);
  const [page,setPage]=useState(1),[pageSize,setPageSize]=useState(25),[search,setSearch]=useState(""),[status,setStatus]=useState("all");
  const [orderBy,setOrderBy]=useState("scheduled-desc");
  const [selectedId,setSelectedId]=useState<string>(),[createOpen,setCreateOpen]=useState(false);
  const query=useDispatches({page,pageSize,search:search||undefined,status:status==="all"?undefined:status,orderBy},!selectedId&&!createOpen);
  if(!businessId)return <p className="p-8 text-center text-muted-foreground">Selecciona una sede para administrar despachos.</p>;
  const openItem=(item:import("@/services/api/dispatches").DispatchListItem)=>setSelectedId(item.dispatchId);
  return <div className="space-y-4">
    <header className="flex flex-col gap-4 lg:flex-row lg:items-end lg:justify-between"><div><p className="text-sm font-medium text-emerald-600">Operación logística</p><h1 className="text-2xl font-semibold tracking-tight">Despachos</h1><p className="text-muted-foreground">Crea, libera y cierra los despachos.</p></div><div className="flex gap-2"><Button variant="outline" disabled={query.isFetching} onClick={()=>void query.refetch()} aria-label="Actualizar despachos"><RotateCcw className="mr-2 h-4 w-4"/>Actualizar</Button><Button className="shrink-0" disabled={!timeZone||!permissions.has("dispatches.create")} onClick={()=>setCreateOpen(true)}><Plus className="mr-2 h-4 w-4"/>Crear despacho</Button></div></header>
    <div className="grid gap-3 md:grid-cols-2"><Metric icon={Truck} label="Despachos encontrados" value={String(query.data?.totalCount??0)}/><Metric icon={PackageCheck} label="Documentos en esta página" value={String(query.data?.items.reduce((sum,item)=>sum+item.documentCount,0)??0)}/></div>
    <div className="grid gap-2 rounded-2xl border bg-card p-3 md:grid-cols-[1fr_14rem]"><ServerSearchInput value={search} onSearch={value=>{setSearch(value);setPage(1)}} isSearching={query.isFetching} placeholder="Buscar despacho, transportador o placa"/><Select value={status} onValueChange={value=>{setStatus(value);setPage(1)}}><SelectTrigger><SelectValue/></SelectTrigger><SelectContent><SelectItem value="all">Todos los estados</SelectItem>{Object.entries(statusLabels).filter(([value])=>!["Draft","InVerification","Verified"].includes(value)).map(([value,label])=><SelectItem key={value} value={value}>{label}</SelectItem>)}</SelectContent></Select></div>
    <div className="grid gap-3 md:hidden">{query.data?.items.map(item=><button type="button" key={item.dispatchId} onClick={()=>openItem(item)} className="rounded-2xl border bg-card p-4 text-left shadow-sm"><div className="flex items-start justify-between gap-3"><div className="min-w-0"><strong className="block truncate">{item.dispatchNumber}</strong><p className="mt-1 truncate text-sm text-muted-foreground">{item.driverName}{item.vehiclePlate?` · ${item.vehiclePlate}`:""}</p></div><Status value={item.status}/></div><div className="mt-3 flex items-center justify-between border-t pt-3 text-sm"><span>{item.documentCount} documentos</span><ArrowRight className="h-4 w-4 text-muted-foreground"/></div></button>)}</div>
    <div className="hidden overflow-x-auto rounded-2xl border bg-card md:block"><table className="w-full text-sm"><thead className="border-b bg-muted/50 text-xs uppercase tracking-wide text-muted-foreground"><tr>{[["Despacho","number"],["Programado","scheduled"],["Transportador","driver"],["Documentos","documents"],["Estado","status"]].map(([label,key])=><th key={key} scope="col" aria-sort={orderBy===`${key}-asc`?"ascending":orderBy===`${key}-desc`?"descending":"none"} className="px-4 py-3 text-left font-semibold"><button type="button" className="inline-flex items-center gap-1.5" onClick={()=>{setOrderBy(`${key}-${orderBy===`${key}-asc`?"desc":"asc"}`);setPage(1)}}>{label}<ArrowUpDown className="size-3.5" aria-hidden/></button></th>)}</tr></thead><tbody>{query.isLoading?<tr><td colSpan={5} className="p-10 text-center">Cargando…</td></tr>:query.data?.items.map(item=><tr key={item.dispatchId} onClick={()=>openItem(item)} className="cursor-pointer border-b hover:bg-muted/40"><td className="px-4 py-3 font-semibold">{item.dispatchNumber}</td><td className="px-4 py-3">{item.scheduledDate}</td><td className="px-4 py-3">{item.driverName}<small className="block text-muted-foreground">{item.vehiclePlate??"Sin placa"}</small></td><td className="px-4 py-3">{item.documentCount} · {item.lineCount} líneas</td><td className="px-4 py-3"><Status value={item.status}/></td></tr>)}</tbody></table></div>
    <DataTablePagination pageIndex={Math.max(0,(query.data?.page??page)-1)} pageSize={query.data?.pageSize??pageSize} pageCount={query.data?.totalPages??0} totalItems={query.data?.totalCount??0} onPageChange={index=>setPage(index+1)} onPageSizeChange={size=>{setPageSize(size);setPage(1)}}/>
    {createOpen&&timeZone&&<CreateDispatch key={businessId} businessId={businessId} onClose={()=>setCreateOpen(false)} onCreated={id=>{setCreateOpen(false);setSelectedId(id)}}/>}
    <DispatchWorkspace key={selectedId??"none"} id={selectedId} permissions={permissions} onClose={()=>setSelectedId(undefined)}/>
  </div>;
}

function CreateDispatch({businessId,onClose,onCreated}:{businessId:string;onClose:()=>void;onCreated:(id:string)=>void}) {
  const {today,formatDate}=useBusinessDates(businessId);
  const create=useCreateDispatch();
  const [date,setDate]=useState(today);
  const [driverCarrierId,setDriverCarrierId]=useState("none"),[driver,setDriver]=useState("");
  const [plate,setPlate]=useState(""),[notes,setNotes]=useState("");
  const [added,setAdded]=useState<Map<string,DispatchCandidateSelectionItem>>(new Map());
  const dispatchTotal=useMemo(()=>Array.from(added.values()).reduce((total,item)=>total+item.documentTotal,0),[added]);
  const [pickerOpen,setPickerOpen]=useState(false);
  const pickerButton=useRef<HTMLButtonElement>(null);
  const remove=(documentId:string)=>setAdded(current=>{
    const next=new Map(current);
    next.delete(documentId);
    return next;
  });
  const submit=async()=>{
    if(added.size===0||driverCarrierId==="none"||!driver.trim()||!date){toast.error("Selecciona el transportador, la fecha del despacho y al menos un documento.");return;}
    try{
      const result=await create.mutateAsync({businessId,scheduledDate:date,
        driverName:driver,vehiclePlate:plate||null,driverCarrierId,
        notes:notes||null,sourceDocumentIds:[...added.keys()]});
      onCreated(result.dispatchId);
    }catch(error){toast.error(message(error,"No fue posible crear el despacho."));}
  };
  return <Dialog open onOpenChange={value=>!value&&!create.isPending&&onClose()}>
    <DialogContent className="flex h-[94dvh] max-h-[94dvh] w-[calc(100%-1rem)] max-w-6xl flex-col overflow-hidden">
      <DialogHeader className="shrink-0"><DialogTitle>Nuevo despacho de mercancía</DialogTitle><DialogDescription>Agrupa ventas procesadas y asigna el transportador responsable del despacho.</DialogDescription></DialogHeader>
      <div className="flex min-h-0 flex-1 flex-col gap-4 overflow-y-auto pr-1">
        <div className="grid shrink-0 gap-3 md:grid-cols-3">
          <Field label="Transportador"><DispatchDriverSelect value={driverCarrierId} name={driver} onChange={(value,name)=>{setDriverCarrierId(value);setDriver(name)}}/></Field>
          <div className="space-y-1"><Label htmlFor="dispatch-date">Fecha del despacho</Label><DatePicker id="dispatch-date" value={date} today={today()} onChange={setDate}/></div>
          <Field label="Placa" htmlFor="dispatch-plate"><Input id="dispatch-plate" value={plate} onChange={event=>setPlate(event.target.value.toUpperCase())}/></Field>
          <div className="md:col-span-3"><Field label="Notas" htmlFor="dispatch-notes"><Input id="dispatch-notes" value={notes} onChange={event=>setNotes(event.target.value)}/></Field></div>
        </div>
        <section aria-label="Documentos agregados" className="flex min-h-36 flex-1 flex-col overflow-hidden rounded-xl border">
          <div className="flex shrink-0 flex-wrap items-center justify-between gap-2 border-b px-3 py-2">
            <h3 className="text-sm font-medium">Documentos agregados <span className="text-muted-foreground">({added.size})</span></h3>
            <Button ref={pickerButton} type="button" variant="outline" size="sm" disabled={create.isPending} onClick={()=>setPickerOpen(true)}>
              <Plus className="mr-1.5 size-4"/>Agregar documentos
            </Button>
          </div>
          {added.size===0?<p className="px-3 py-4 text-sm text-muted-foreground">Aún no hay documentos agregados.</p>:
          <ul className="min-h-0 flex-1 divide-y overflow-y-auto">
            <li aria-hidden="true" className={`sticky top-0 z-10 hidden items-center gap-3 bg-card px-3 py-2 text-xs font-medium text-muted-foreground md:grid ${addedDocumentColumns}`}>
              <span>Documento</span><span>Cliente</span><span>Vendedor</span><span>Fecha de emisión</span><span className="text-right">Valor</span>
            </li>
            {[...added.values()].map(item=>{
              const issuedDate=formatDate(item.issuedAt);
              return <li key={item.documentId} className={`flex items-center gap-3 px-3 py-2 text-sm md:grid ${addedDocumentColumns}`}>
                <div className="min-w-0 flex-1 break-words">
                  <DocumentNumbers internalNumber={item.documentNumber} fiscalNumber={item.fiscalNumber}/>
                  <div className="text-muted-foreground md:hidden">
                    <p>{item.customerName}</p>
                    <p className="text-xs">{item.sellerName} · {issuedDate}</p>
                  </div>
                </div>
                <span className="hidden break-words md:block">{item.customerName}</span>
                <span className="hidden break-words text-muted-foreground md:block">{item.sellerName}</span>
                <time dateTime={item.issuedAt} className="hidden text-muted-foreground md:block">{issuedDate}</time>
                <span className="text-right font-medium tabular-nums">{dispatchDraftMoney.format(item.documentTotal)}</span>
                <Button type="button" variant="ghost" size="icon" className="shrink-0" disabled={create.isPending}
                  aria-label={`Quitar ${item.documentNumber} del despacho`} onClick={()=>remove(item.documentId)}><X className="size-4"/></Button>
              </li>;
            })}
          </ul>}
        </section>
      </div>
      <DialogFooter className="shrink-0 flex-col sm:items-center">
        <div role="status" aria-label="Total del despacho" className="flex items-baseline justify-between gap-3 sm:mr-auto">
          <span className="text-sm text-muted-foreground">Total del despacho</span>
          <strong className="text-lg tabular-nums">{dispatchDraftMoney.format(dispatchTotal)}</strong>
        </div>
        <span role="status" className="sr-only">{create.isPending?"Creando despacho…":""}</span>
        <Button variant="outline" disabled={create.isPending} onClick={onClose}>Cancelar</Button>
        <Button disabled={create.isPending||added.size===0||driverCarrierId==="none"||!date} onClick={submit}>
          {create.isPending&&<Loader2 aria-hidden="true" className="mr-2 size-4 motion-safe:animate-spin"/>}
          {create.isPending?"Creando despacho…":"Crear despacho"}
        </Button>
      </DialogFooter>
      {pickerOpen&&<DispatchDocumentPicker businessId={businessId} added={added} onClose={()=>setPickerOpen(false)} onRestoreFocus={()=>pickerButton.current?.focus()}
        onAdd={items=>{setAdded(new Map([...added,...items]));setPickerOpen(false)}}/>}
    </DialogContent>
  </Dialog>;
}

function DispatchDocumentPicker({businessId,added,onClose,onAdd,onRestoreFocus}:{
  businessId:string;
  added:ReadonlyMap<string,DispatchCandidateSelectionItem>;
  onClose:()=>void;
  onRestoreFocus:()=>void;
  onAdd:(items:ReadonlyMap<string,DispatchCandidateSelectionItem>)=>void;
}){
  const {today,formatDateTime}=useBusinessDates(businessId);
  const tenantId=useAuthStore(state=>state.user?.tenantId);
  const [filtersOpen,setFiltersOpen]=useState(false);
  const [routeId,setRouteId]=useState("none"),[routeName,setRouteName]=useState("");
  const [sellerId,setSellerId]=useState(""),[customerId,setCustomerId]=useState("");
  const [search,setSearch]=useState(""),[type,setType]=useState("all"),[page,setPage]=useState(1),[pageSize,setPageSize]=useState(10);
  const [searchDraft,setSearchDraft]=useState("");
  const [from,setFrom]=useState(today),[to,setTo]=useState(today);
  const [selected,setSelected]=useState<Map<string,DispatchCandidateSelectionItem>>(new Map());
  const [selectingAll,setSelectingAll]=useState(false);
  const selectionRequest=useRef<AbortController | null>(null);
  useEffect(()=>()=>{
    selectionRequest.current?.abort();
    selectionRequest.current=null;
  },[]);
  const rangeValid=Boolean(from&&to&&from<=to);
  const filters:DispatchCandidateFilters={
    search:search||undefined,documentType:type==="all"?undefined:type,from,to,dateRangeVersion:2,
    routeId:routeId==="none"?undefined:routeId,sellerId:sellerId||undefined,customerId:customerId||undefined,
  };
  const candidates=useDispatchCandidates({page,pageSize,...filters},rangeValid);
  const candidatesPending=searchDraft.trim()!==search||candidates.isFetching;
  const filterCount=[type!=="all",from!==today()||to!==today(),routeId!=="none",Boolean(sellerId),Boolean(customerId)].filter(Boolean).length;
  const selectionLimit=candidates.data?.maximumDocuments;
  const resetPage=()=>{
    selectionRequest.current?.abort();
    setPage(1);
  };
  const changeRoute=(value:string,name:string)=>{
    setRouteId(value);
    setRouteName(name);
    resetPage();
  };
  const changeRange=(value:string,end:boolean)=>{
    if(end)setTo(value);else setFrom(value);
    resetPage();
  };
  const toggle=(item:DispatchCandidateSelectionItem)=>{
    if(added.has(item.documentId))return;
    if(!selected.has(item.documentId)&&selectionLimit!==undefined&&added.size+selected.size>=selectionLimit){
      toast.error(`Un despacho admite hasta ${selectionLimit} documentos.`);
      return;
    }
    setSelected(current=>{
      const next=new Map(current);
      if(next.has(item.documentId))next.delete(item.documentId);else next.set(item.documentId,item);
      return next;
    });
  };
  const selectAll=async()=>{
    if(selectionRequest.current||!rangeValid||candidatesPending)return;
    const controller=new AbortController();
    selectionRequest.current=controller;
    setSelectingAll(true);
    try{
      const matches=await dispatchesApi.candidateSelection(filters,controller.signal);
      if(controller.signal.aborted)return;
      const merged=new Map(selected);
      for(const item of matches)if(!added.has(item.documentId))merged.set(item.documentId,item);
      if(selectionLimit!==undefined&&added.size+merged.size>selectionLimit){
        toast.error(`La selección superaría el máximo de ${selectionLimit} documentos. Acota los filtros o quita documentos del despacho.`);
        return;
      }
      setSelected(merged);
      if(merged.size===selected.size)toast.info("Estos filtros no encontraron documentos nuevos para agregar.");
    }catch(error){
      if(!controller.signal.aborted)toast.error(message(error,"No fue posible seleccionar todos los documentos."));
    }finally{
      if(selectionRequest.current===controller){
        selectionRequest.current=null;
        setSelectingAll(false);
      }
    }
  };
  return <Dialog open onOpenChange={value=>!value&&onClose()}>
    <DialogContent className="z-[1003] flex h-[90dvh] max-h-[90dvh] w-[calc(100%-1rem)] max-w-5xl flex-col overflow-hidden" overlayClassName="z-[1002] bg-black/45"
      onCloseAutoFocus={event=>{event.preventDefault();onRestoreFocus()}}>
      <DialogHeader><DialogTitle>Agregar documentos</DialogTitle><DialogDescription>Selecciona las ventas que quieres agregar al despacho.</DialogDescription></DialogHeader>
      <div className="flex min-h-0 flex-1 flex-col gap-3 overflow-y-auto p-1">
      <Collapsible open={filtersOpen} onOpenChange={setFiltersOpen} className="shrink-0 space-y-3">
        <div className="flex items-center gap-2"><ServerSearchInput className="min-w-0 flex-1" value={search}
          onDraftChange={value=>{setSearchDraft(value);if(value.trim()!==search)selectionRequest.current?.abort()}}
          onSearch={value=>{setSearch(value);resetPage()}} isSearching={candidates.isFetching} placeholder="Buscar factura o cliente"/>
          <CollapsibleTrigger asChild><Button variant="outline"><SlidersHorizontal className="mr-2 h-4 w-4"/>Filtros{filterCount>0&&<Badge className="ml-2" variant="secondary">{filterCount}</Badge>}<ChevronDown className={`ml-2 h-4 w-4 ${filtersOpen?"rotate-180":""}`}/></Button></CollapsibleTrigger>
        </div>
        <CollapsibleContent aria-label="Filtros de documentos del despacho" className="space-y-2 rounded-xl border bg-muted/20 p-3">
          <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
            <Field label="Documentos desde" htmlFor="dispatch-documents-from"><DatePicker id="dispatch-documents-from" value={from} today={today()} onChange={value=>changeRange(value,false)}/></Field>
            <Field label="Documentos hasta" htmlFor="dispatch-documents-to"><DatePicker id="dispatch-documents-to" value={to} today={today()} onChange={value=>changeRange(value,true)}/></Field>
            <Field label="Tipo de documento"><Select value={type} onValueChange={value=>{setType(value);resetPage()}}><SelectTrigger aria-label="Tipo de documento del despacho"><SelectValue/></SelectTrigger><SelectContent><SelectItem value="all">Facturas y comprobantes</SelectItem><SelectItem value="SalesInvoice">Facturas electrónicas</SelectItem><SelectItem value="SalesReceipt">Comprobantes de venta</SelectItem></SelectContent></Select></Field>
            <Field label="Vendedor"><PartyRoleSelect role="Seller" value={sellerId} leadingOptions={[{value:"",label:"Todos los vendedores"}]}
              onChange={value=>{if(value!==sellerId){setSellerId(value);changeRoute("none","")}}}/></Field>
            <Field label="Ruta"><PagedEntitySelect queryKey={["sales-routes",tenantId,businessId,"dispatch-filter",sellerId]} value={routeId}
              selectedOption={routeId!=="none"?{value:routeId,label:routeName}:null} leadingOptions={[{value:"none",label:"Todas las rutas"}]}
              loadPage={(search,page,pageSize)=>dispatchesApi.routeOptions({page,pageSize,search:search||undefined,sellerId:sellerId||undefined})}
              getOption={item=>({value:item.routeId,label:item.name,description:item.code})}
              onChange={(value,option)=>changeRoute(value,option.label)} onClear={routeId!=="none"?()=>changeRoute("none",""):undefined}
              ariaLabel="Ruta de los clientes"/></Field>
            <Field label="Cliente"><PartyRoleSelect role="Customer" value={customerId} leadingOptions={[{value:"",label:"Todos los clientes"}]}
              onChange={value=>{setCustomerId(value);resetPage()}}/></Field>
          </div>
        </CollapsibleContent>
      </Collapsible>
      {!rangeValid&&<p role="alert" className="text-sm text-destructive">Selecciona un rango válido: la fecha desde no puede ser posterior a la fecha hasta.</p>}
      <div className="grid flex-1 grid-rows-[auto_minmax(min-content,1fr)] gap-3 lg:min-h-72 lg:grid-cols-[minmax(0,1fr)_17rem] lg:grid-rows-[minmax(0,1fr)]">
      <section className="flex min-h-72 min-w-0 flex-col rounded-xl border lg:min-h-0" aria-label="Documentos disponibles para despacho">
        <div className="flex shrink-0 flex-wrap items-center justify-between gap-2 border-b px-3 py-2">
          <span className="text-sm font-medium">Documentos disponibles</span>
          <Button type="button" variant="outline" size="sm" onClick={()=>void selectAll()}
            disabled={selectingAll||candidatesPending||!rangeValid||!candidates.data?.totalCount}
            aria-label="Seleccionar todos los documentos de los filtros">
            {selectingAll?"Seleccionando…":"Seleccionar todos"}
          </Button>
        </div>
        <div className="flex min-h-0 flex-1 flex-col lg:overflow-y-auto">
        {rangeValid&&candidates.isLoading&&<p role="status" className="m-auto p-6 text-center text-muted-foreground">Cargando documentos…</p>}
        {rangeValid&&candidates.isError&&<p role="alert" className="m-auto p-4 text-center text-sm text-destructive">No fue posible consultar los documentos. <button type="button" className="underline" onClick={()=>void candidates.refetch()}>Reintentar</button></p>}
        {candidates.data?.items.map(item=>{
          const alreadyAdded=added.has(item.documentId);
          return <label key={item.documentId} className="flex shrink-0 cursor-pointer gap-3 border-b p-3 last:border-b-0 hover:bg-muted/40">
            <Checkbox aria-label={`Seleccionar ${item.documentNumber}`} checked={alreadyAdded||selected.has(item.documentId)}
              disabled={selectingAll||candidatesPending||alreadyAdded} onCheckedChange={()=>toggle(item)}/>
            <span className="min-w-0 flex-1 break-words">
              <DocumentNumbers internalNumber={item.documentNumber} fiscalNumber={item.fiscalNumber}/>
              <strong className="block">{item.customerName}</strong>
              <small className="block text-muted-foreground">{item.documentType==="SalesInvoice"?"Factura electrónica":"Comprobante de venta"} · {formatDateTime(item.issuedAt)} · {item.warehouseName} · {item.sellerName} · {item.lineCount} líneas</small>
              {alreadyAdded&&<small className="text-muted-foreground">Ya agregado al despacho</small>}
            </span>
            <span className="shrink-0 font-semibold tabular-nums">{dispatchDraftMoney.format(item.documentTotal)}</span>
          </label>;
        })}
        {rangeValid&&!candidates.isLoading&&!candidates.isError&&!candidates.data?.items.length&&<p className="m-auto p-6 text-center text-muted-foreground">No hay ventas pendientes de asignar en este rango.</p>}
        </div>
        {Boolean(candidates.data?.totalCount)&&<DataTablePagination className="shrink-0 border-t px-3 py-2 sm:px-3 sm:py-2" pageIndex={page-1} pageSize={pageSize} pageCount={candidates.data?.totalPages??0} totalItems={candidates.data?.totalCount??0} onPageChange={index=>setPage(index+1)} onPageSizeChange={size=>{setPageSize(size);setPage(1)}}/>}
      </section>
      <details open className="order-first min-w-0 self-start rounded-xl border bg-muted/20 lg:order-none">
        <summary className="cursor-pointer px-3 py-2 text-sm font-medium">Documentos seleccionados</summary>
        {selected.size===0?<p className="px-3 pb-3 text-sm text-muted-foreground">Los documentos seleccionados se acumulan al cambiar los filtros.</p>:
          <ul aria-label="Documentos seleccionados" className="max-h-44 divide-y overflow-y-auto border-t lg:max-h-80">
            {[...selected.values()].map(item=><li key={item.documentId} className="flex items-center gap-2 px-3 py-2 text-sm">
              <div className="min-w-0 flex-1"><DocumentNumbers internalNumber={item.documentNumber} fiscalNumber={item.fiscalNumber}/><p className="break-words text-muted-foreground">{item.customerName}</p><span className="tabular-nums">{dispatchDraftMoney.format(item.documentTotal)}</span></div>
              <Button type="button" variant="ghost" size="icon" className="shrink-0" disabled={selectingAll}
                aria-label={`Quitar ${item.documentNumber} de la selección`} onClick={()=>toggle(item)}><X className="size-4"/></Button>
            </li>)}
          </ul>}
      </details>
      </div>
      </div>
      <DialogFooter className="shrink-0 flex-col gap-2 border-t pt-3 sm:flex-row"><span role="status" className="mr-auto self-center text-sm text-muted-foreground">{selected.size} {selected.size===1?"seleccionado":"seleccionados"} {selected.size>0&&<button type="button" disabled={selectingAll} className="ml-2 underline" onClick={()=>setSelected(new Map())}>Limpiar selección</button>}</span><Button variant="outline" onClick={onClose}>Cancelar</Button><Button disabled={selectingAll||selected.size===0} onClick={()=>onAdd(selected)}>Agregar seleccionados</Button></DialogFooter>
    </DialogContent>
  </Dialog>;
}

function DispatchWorkspace({id,permissions,onClose}:{id?:string;permissions:Set<string>;onClose:()=>void}){
  const [closeOpen,setCloseOpen]=useState(false);
  const queryClient = useQueryClient();
  const scope = useDispatchKey();
  const [expenseOpen, setExpenseOpen] = useState(false);
  const [expensesExpanded, setExpensesExpanded] = useState(false);
  const {formatDate, formatDateTime, timeZone} = useBusinessDates();
  const [documentPage,setDocumentPage]=useState(1),[documentPageSize,setDocumentPageSize]=useState(10);
  const [documentSearch, setDocumentSearch] = useState("");
  const detail=useDispatchDetail(id,true,{documentPage,documentPageSize,documentSearch:documentSearch||undefined,includeLines:false}),transition=useDispatchTransition();
  const value=detail.data;
  const readyToRelease=Boolean(value&&["Draft","Prepared","InVerification","Verified"].includes(value.status));
  const [viewer,setViewer]=useState<{title:string;description:string;fileName:string;rows:ReturnType<typeof buildDispatchReportRows>;columns:ReturnType<typeof dispatchReportColumns>}|null>(null);
  const [reportOpen,setReportOpen]=useState(false);
  const act=async(action:string)=>{if(!id||!value)return false;try{await transition.mutateAsync({id,action,rowVersion:value.rowVersion});return true}catch(error){toast.error(message(error,"No fue posible cambiar el estado."));return false}};
  const report=async(group:DispatchReportGroup)=>{if(!id||!permissions.has("dispatches.reports.view"))return;try{const prices=permissions.has("dispatches.view-prices");const data=await dispatchesApi.report(id,prices);setReportOpen(false);setViewer({title:data.title,description:`${data.rows.length} líneas · ${group==="detail"?"Detalle agrupado por factura":group==="product"?"Consolidado por producto":group==="customer"?"Consolidado por cliente":"Consolidado por vendedor"}`,fileName:`${value?.dispatchNumber??"despacho"}-${group}`,rows:buildDispatchReportRows(data.rows,group),columns:dispatchReportColumns(prices)})}catch(error){toast.error(message(error,"No fue posible generar el reporte."))}};
  const canReprint = permissions.has("sales.reprint");
  const canReview = permissions.has("dispatches.settle");
  const canManagePayments = canReview && permissions.has("sales.payments.correct");
  const canRegister = Boolean(canManagePayments && value && !value.summary?.hasClosure &&
    ["Released", "InDelivery", "PendingSettlement"].includes(value.status));
  const executionKey = [...scope, "execution", id] as const;
  const expenses = useQuery({queryKey: executionKey, queryFn: () => dispatchesApi.reviewExecution(id!),
    enabled: Boolean(id && canReview && !readyToRelease && expensesExpanded),
    refetchOnWindowFocus: false, refetchOnReconnect: false, refetchOnMount: false});
  const applyExpenses=(execution:DispatchExecution)=>{
    queryClient.setQueryData(executionKey,execution);
    queryClient.setQueriesData<DispatchDetail>({queryKey:[...scope,"detail",id]},current=>current&&({...current,
      expenseTotal:execution.expenses.reduce((sum,expense)=>sum+expense.amount,0),
      pendingExpenseCount:execution.expenses.filter(expense=>expense.approvalStatus==="Pending").length,
    }));
  };
  const updatePaymentForms = (delivery: DeliveryDocument, status: DispatchStatus) => {
    const forms = deliveryPaymentForms(delivery);
    queryClient.setQueriesData<DispatchDetail>({queryKey: [...scope, "detail", id]}, current => current && ({
      ...current, status,
      documents: current.documents.map(document => document.dispatchSourceDocumentId === delivery.dispatchSourceDocumentId
        ? {...document, status: delivery.deliveryStatus, returnTotal: delivery.returnTotal ?? document.returnTotal,
            issuedPaymentForms: delivery.issuedPaymentForms, cashSessionPaymentForms: delivery.cashSessionPaymentForms, ...forms}
        : document),
    }));
  };
  const editor = useDeliveryEditor(id, updatePaymentForms);
  const canPrintClosure = permissions.has("dispatches.settle") && Boolean(value?.summary?.hasClosure);
  const busy=transition.isPending;
  const showExpenses=!!value&&canReview&&(["Released","InDelivery","PendingSettlement","SettlementProcessing","SettlementAttention","Closed"] as DispatchStatus[]).includes(value.status);
  return <>
    <Dialog open={!!id&&!reportOpen&&!viewer} onOpenChange={open=>!open&&!reportOpen&&!viewer&&onClose()}><DialogContent className="flex h-[95dvh] max-h-[95dvh] w-[calc(100%-1rem)] max-w-6xl flex-col overflow-clip rounded-3xl p-0 sm:p-6">
      <DialogHeader className="shrink-0 gap-4 space-y-0 border-b bg-background px-4 pb-4 pt-4 text-left sm:px-0 sm:pt-0">
        <div className="flex flex-wrap items-center justify-between gap-x-4 gap-y-3 pr-8">
          <div className="flex min-w-0 flex-wrap items-center gap-2">
            <DialogTitle className="break-words text-xl">{value?.dispatchNumber ?? "Despacho"}</DialogTitle>
            {value && <Status value={value.status}/>}
          </div>
          {value && <div className="flex basis-full flex-wrap items-center gap-2.5 sm:basis-auto">
            <Button size="sm" variant="ghost" disabled={detail.isFetching || expenses.isFetching || busy} onClick={() => {void detail.refetch(); if(expensesExpanded&&!readyToRelease)void expenses.refetch();}}
              aria-label="Actualizar despacho"><RotateCcw className="size-4"/></Button>
            {permissions.has("dispatches.reports.view") && <Button size="sm" variant="outline" onClick={() => setReportOpen(true)}>
              <Download className="mr-2 size-4"/>Informes
            </Button>}
            {(canPrintClosure || canReprint && Boolean(value.summary?.documentCount)) &&
              <DispatchPrintButton dispatchId={value.dispatchId} administrative
                closureAvailable={canPrintClosure} finalAvailable={canPrintClosure && value.status === "Closed"}
                salesAvailable={canReprint && Boolean(value.summary?.documentCount)}/>}
          </div>}
        </div>
        <DialogDescription className="sr-only">Datos y documentos del despacho.</DialogDescription>
        {value && <>
          <dl className="grid grid-cols-2 gap-x-5 gap-y-3 text-sm sm:grid-cols-[2fr_1fr_1fr_1fr]">
            <div><dt className="text-muted-foreground">Transportador</dt><dd className="break-words font-semibold">{value.driverName}</dd></div>
            <div><dt className="text-muted-foreground">Placa</dt><dd className="font-semibold">{value.vehiclePlate || "Sin placa"}</dd></div>
            <div><dt className="text-muted-foreground">Fecha del despacho</dt><dd className="font-semibold">{timeZone ? formatDate(value.scheduledDate) : value.scheduledDate}</dd></div>
            <div><dt className="text-muted-foreground">Documentos</dt><dd className="font-semibold tabular-nums">{value.summary?.documentCount ?? 0}</dd></div>
          </dl>
          {value.notes && <p className="line-clamp-2 break-words text-sm text-muted-foreground" title={value.notes}>{value.notes}</p>}
        </>}
      </DialogHeader>
      {detail.isLoading && <p role="status" className="flex items-center gap-2 px-4 py-3 text-sm text-muted-foreground">
        <Loader2 aria-hidden="true" className="size-4 motion-safe:animate-spin"/>Cargando documentos del despacho…
      </p>}
      {detail.isError && <p role="alert" className="px-4 text-sm text-destructive">No fue posible abrir el despacho. <Button variant="outline" onClick={() => void detail.refetch()}>Reintentar</Button></p>}
      {value && <>
      <div className="min-h-0 flex-1 space-y-3 overflow-y-auto px-4 pb-2 sm:px-0">
          <ServerSearchInput className="max-w-sm" value={documentSearch}
            onSearch={search => {setDocumentSearch(search);setDocumentPage(1);}}
            isSearching={detail.isFetching} placeholder="Buscar factura o cliente"/>
          <section aria-label="Documentos del despacho" className="rounded-xl border">
          <table className="block w-full text-sm md:table">
            <thead className="hidden border-b bg-muted/50 text-muted-foreground md:table-header-group">
              <tr>{["Documento", "Cliente", "Vendedor", "Medio de pago", "Total", ...(canRegister || canReprint ? ["Acciones"] : [])].map((label, index) =>
                <th key={label} scope="col" className={index >= 4 ? "px-3 py-2 text-right" : "px-3 py-2 text-left"}>{label}</th>)}</tr>
            </thead>
            <tbody className="block md:table-row-group">
              {value.documents.map(document => {
                const action = document.status === "Pending" ? "Registrar entrega" : "Editar entrega";
                return <tr key={document.dispatchSourceDocumentId}
                className="grid grid-cols-2 gap-x-3 gap-y-2 border-b p-3 last:border-b-0 md:table-row md:p-0">
                <td className="min-w-0 break-words md:p-3"><DocumentNumbers internalNumber={document.documentNumber}/>
                  {document.issuedAt && timeZone && <small className="block text-muted-foreground">{formatDateTime(document.issuedAt)}</small>}
                  {document.fiscalNumber && <small className="block text-muted-foreground">DIAN {document.fiscalNumber}</small>}
                </td>
                <td className="min-w-0 break-words font-semibold md:p-3">{document.customerName}</td>
                <td className="min-w-0 break-words md:p-3"><small className="block text-muted-foreground md:hidden">Vendedor</small>{document.sellerName || "—"}</td>
                <td className="min-w-0 break-words md:p-3"><small className="block text-muted-foreground md:hidden">Medio de pago</small>
                  <span>{document.paymentForms?.join(", ") || "Sin forma registrada"}</span></td>
                <td className="text-right font-semibold tabular-nums md:p-3">
                  {permissions.has("dispatches.view-prices") ? money.format(document.documentTotal) : "Valor restringido"}
                  {permissions.has("dispatches.view-prices") && (document.returnTotal ?? 0) > 0 &&
                    <div className="mt-1 space-y-0.5 text-xs">
                      <p className="font-normal text-muted-foreground">Devolución {money.format(document.returnTotal ?? 0)}</p>
                      <p>Neto {money.format(document.documentTotal - (document.returnTotal ?? 0))}</p>
                    </div>}
                </td>
                {(canRegister || canReprint) && <td className="col-span-2 md:p-3">
                  <div className="flex flex-wrap items-center justify-end gap-2">
                    {canReprint && <DispatchPrintButton dispatchId={value.dispatchId} closureAvailable={false}
                      sale={{id: document.sourceDocumentId, number: document.fiscalNumber || document.documentNumber}}/>}
                    {canRegister && <Button variant="outline" size="sm" disabled={editor.entry !== null}
                      aria-label={`${action} de ${document.documentNumber}`} onClick={() => void editor.open(document)}>
                      <Pencil aria-hidden="true" className="size-4"/>
                      {action}
                    </Button>}
                  </div>
                </td>}
              </tr>;
              })}
            </tbody>
          </table>
          {!value.documents.length && <p className="p-3 text-sm text-muted-foreground">No hay documentos para mostrar.</p>}
          <DataTablePagination pageIndex={documentPage-1} pageSize={documentPageSize} pageCount={Math.ceil((value.documentMatchCount??value.summary?.documentCount??0)/documentPageSize)} totalItems={value.documentMatchCount??value.summary?.documentCount??0} onPageChange={index=>setDocumentPage(index+1)} onPageSizeChange={size=>{setDocumentPageSize(size);setDocumentPage(1)}}/>
        </section>
          {showExpenses&&<Collapsible open={expensesExpanded} onOpenChange={setExpensesExpanded} className="rounded-xl border">
            <CollapsibleTrigger asChild><Button variant="ghost" className="flex h-auto min-h-11 w-full justify-between gap-3 px-4 py-3">
              <span className="flex flex-wrap items-center gap-x-3 gap-y-1 text-left">Gastos <strong>{money.format(value.expenseTotal??0)}</strong>
                {(value.pendingExpenseCount??0)>0&&<Badge variant="secondary">{value.pendingExpenseCount} pendientes</Badge>}</span>
              <ChevronDown className={expensesExpanded?"size-4 rotate-180":"size-4"}/>
            </Button></CollapsibleTrigger>
            <CollapsibleContent className="border-t p-3">
              {expenses.isError?<p role="alert">No fue posible cargar los gastos. <Button variant="link" onClick={()=>void expenses.refetch()}>Reintentar</Button></p>
                :expenses.data?<DispatchExpensesPanel data={expenses.data} compact
                  onExpense={["Released","InDelivery","PendingSettlement"].includes(expenses.data.status)&&
                    !value.summary?.hasClosure&&!expenses.data.settlement?()=>setExpenseOpen(true):undefined}/>
                :<p role="status" className="text-sm text-muted-foreground">Cargando gastos…</p>}
            </CollapsibleContent>
          </Collapsible>}
      </div>
      <div className="flex shrink-0 flex-wrap items-center justify-between gap-2 border-t bg-background px-4 py-3 sm:px-0 sm:pb-0">
        <Button variant="ghost" onClick={onClose}>Cerrar ventana</Button>
        <div className="flex flex-wrap justify-end gap-2">
          {readyToRelease&&<>
            <Button variant="outline" disabled={!permissions.has("dispatches.cancel")||busy} onClick={()=>act("cancel")}>
              <XCircle className="mr-2 h-4 w-4"/>Cancelar despacho
            </Button>
            <Button disabled={!permissions.has("dispatches.release")||busy} onClick={()=>act("release")}>Liberar despacho</Button>
          </>}
          {canReview&&!value.summary?.hasClosure&&value.status==="PendingSettlement"&&<Button variant="outline" onClick={()=>setCloseOpen(true)}>Registrar cierre</Button>}
          {value.summary?.hasClosure&&value.status==="PendingSettlement"&&<p className="text-sm text-muted-foreground">Cierre registrado. La liquidación se realiza en Cierres de caja.</p>}
        </div>
      </div></>}
    </DialogContent></Dialog>
    <Dialog open={reportOpen} onOpenChange={setReportOpen}><DialogContent className="max-w-2xl"><DialogHeader><DialogTitle>Reportes del despacho</DialogTitle><DialogDescription>Elige una presentación. Se abrirá en el visor con impresión y exportación.</DialogDescription></DialogHeader><div className="grid gap-3 sm:grid-cols-2"><ReportChoice title="Detalle por factura" description="Cada factura conserva sus productos y totales." onClick={()=>void report("detail")}/><ReportChoice title="Consolidado por producto" description="Agrupa cantidades del mismo producto." onClick={()=>void report("product")}/><ReportChoice title="Por cliente" description="Agrupa el despacho por cliente y factura." onClick={()=>void report("customer")}/><ReportChoice title="Por vendedor" description="Resume la operación de cada vendedor." onClick={()=>void report("seller")}/></div><DialogFooter><Button variant="outline" onClick={()=>setReportOpen(false)}>Cancelar</Button></DialogFooter></DialogContent></Dialog>
    <Dialog open={Boolean(viewer)} onOpenChange={open=>!open&&setViewer(null)}><DialogContent showClose={false} className="h-[96dvh] max-h-[96dvh] w-[98vw] max-w-[1500px] overflow-hidden p-2 sm:p-4">{viewer&&<ReportViewer onClose={()=>setViewer(null)} title={viewer.title} description={viewer.description} fileName={viewer.fileName} rows={viewer.rows} columns={viewer.columns}/>}</DialogContent></Dialog>
    {id && expenseOpen && <ExpenseDialog dispatchId={id} administrative onClose={() => setExpenseOpen(false)}
      onSaved={execution => { applyExpenses(execution); setExpenseOpen(false); }}/>}
    {id && editor.entry && <DeliveryDialog dispatchId={id} entry={editor.entry} administrative
      onClose={editor.close}
      onSaved={execution=>{
        const saved=execution.documents.find(document=>document.dispatchSourceDocumentId===editor.entry?.row.dispatchSourceDocumentId);
        if(saved) updatePaymentForms(saved, execution.status);
        queryClient.setQueryData(executionKey,execution);
        editor.close();
      }}/>}
    {closeOpen && id && <DispatchBlindCloseDialog dispatchId={id} onClose={()=>setCloseOpen(false)} onSaved={execution=>{
      queryClient.setQueryData(executionKey,execution);
      queryClient.setQueriesData<DispatchDetail>({queryKey:[...scope,"detail",id]},current=>current&&{
        ...current,status:execution.status,summary:{...current.summary,hasClosure:true,status:execution.status},
      });
      setCloseOpen(false);
    }}/>}
  </>;
}

function Field({label,children,htmlFor}:{label:string;children:React.ReactNode;htmlFor?:string}){return <div className="space-y-2"><Label htmlFor={htmlFor}>{label}</Label>{children}</div>}
function ReportChoice({title,description,onClick}:{title:string;description:string;onClick:()=>void}){return <button type="button" onClick={onClick} className="rounded-2xl border bg-card p-5 text-left transition hover:border-primary hover:bg-primary/5"><strong className="block">{title}</strong><span className="mt-1 block text-sm text-muted-foreground">{description}</span></button>}
function Metric({icon:Icon,label,value}:{icon:typeof Truck;label:string;value:string}){return <div className="flex items-center gap-3 rounded-2xl border bg-card p-5"><span className="rounded-xl bg-emerald-50 p-3 text-emerald-700"><Icon className="h-5 w-5"/></span><span><p className="text-sm text-muted-foreground">{label}</p><p className="text-2xl font-bold">{value}</p></span></div>}
function Status({value}:{value:DispatchStatus}){return <Badge variant={value==="Closed"||value==="Released"?"default":value==="Cancelled"||value==="SettlementAttention"?"destructive":"secondary"}>{statusLabels[value]}</Badge>}
function message(error:unknown,fallback:string){return error&&typeof error==="object"&&"message" in error&&typeof error.message==="string"?error.message:fallback}
