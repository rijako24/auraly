"use client";

import { DocumentNumbers } from "@/components/documents/document-numbers";

import { useQueryClient } from "@tanstack/react-query";
import { useMemo, useState } from "react";
import { ArrowRight, ArrowUpDown, ClipboardCheck, Download, PackageCheck, Pencil, Plus, RotateCcw, Truck, XCircle, SlidersHorizontal, ChevronDown } from "lucide-react";
import { toast } from "sonner";
import { ReportViewer } from "@/components/reports/report-viewer";
import { DispatchSettlementDialog } from "@/components/dispatching/dispatch-settlement-dialog";
import { DispatchPrintButton } from "@/components/dispatching/dispatch-print-button";
import { DeliveryDialog } from "@/components/dispatching/transport-dispatch-app";
import { CorrectionDialog, dispatchPaymentMethodName } from "@/components/dispatching/dispatch-payment-groups";
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { DispatchDriverSelect } from "@/components/dispatching/dispatch-driver-select";
import { DataTablePagination } from "@/components/tables/data-table-pagination";
import { ServerSearchInput } from "@/components/tables/server-search-input";
import { buildDispatchReportRows, dispatchReportColumns, type DispatchReportGroup } from "@/lib/dispatch-report";
import { shouldCloseDispatchAfterSettlement } from "@/lib/dispatch-settlement-navigation";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { Collapsible, CollapsibleContent, CollapsibleTrigger } from "@/components/ui/collapsible";
import { DatePicker } from "@/components/ui/date-picker";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { PagedEntitySelect } from "@/components/forms/paged-entity-select";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { useCreateDispatch, useDeclareDispatchShortage, useDispatchCandidates, useDispatchDetail, useDispatches, useDispatchKey, useDispatchTransition, useVerifyDispatch } from "@/hooks/use-dispatches";
import { dispatchesApi, type DispatchStatus, type DispatchCandidate, type DispatchDocument, type DeliveryDocument, type DeliveryPayment, type DispatchDetail } from "@/services/api/dispatches";
import { useBusinessDates } from "@/hooks/use-business-dates";
import { useAuthStore } from "@/stores/auth-store";
import { useBusinessContextStore } from "@/stores/business-context-store";

const statusLabels:Record<DispatchStatus,string>={Draft:"Borrador",Prepared:"Preparado",InVerification:"En verificación",Verified:"Verificado",Released:"Listo para salir",InDelivery:"En ruta",PendingSettlement:"Por liquidar",SettlementProcessing:"Procesando liquidación",SettlementAttention:"Requiere atención",Closed:"Liquidado",Cancelled:"Cancelado"};
const money=new Intl.NumberFormat("es-CO",{style:"currency",currency:"COP",maximumFractionDigits:0});
const quantity=new Intl.NumberFormat("es-CO",{maximumFractionDigits:6});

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
    <header className="flex flex-col gap-4 lg:flex-row lg:items-end lg:justify-between"><div><p className="text-sm font-medium text-emerald-600">Operación logística</p><h1 className="text-2xl font-semibold tracking-tight">Despachos</h1><p className="text-muted-foreground">Prepara, verifica, libera y liquida los despachos desde un solo flujo.</p></div><div className="flex gap-2"><Button variant="outline" disabled={query.isFetching} onClick={()=>void query.refetch()} aria-label="Actualizar despachos"><RotateCcw className="mr-2 h-4 w-4"/>Actualizar</Button><Button className="shrink-0" disabled={!timeZone||!permissions.has("dispatches.create")} onClick={()=>setCreateOpen(true)}><Plus className="mr-2 h-4 w-4"/>Crear despacho</Button></div></header>
    <div className="grid gap-3 md:grid-cols-3"><Metric icon={Truck} label="Despachos encontrados" value={String(query.data?.totalCount??0)}/><Metric icon={PackageCheck} label="Documentos en esta página" value={String(query.data?.items.reduce((sum,item)=>sum+item.documentCount,0)??0)}/><Metric icon={ClipboardCheck} label="Faltantes en esta página" value={quantity.format(query.data?.items.reduce((sum,item)=>sum+item.shortageQuantity,0)??0)}/></div>
    <div className="grid gap-2 rounded-2xl border bg-card p-3 md:grid-cols-[1fr_14rem]"><ServerSearchInput value={search} onSearch={value=>{setSearch(value);setPage(1)}} isSearching={query.isFetching} placeholder="Buscar despacho, transportador o placa"/><Select value={status} onValueChange={value=>{setStatus(value);setPage(1)}}><SelectTrigger><SelectValue/></SelectTrigger><SelectContent><SelectItem value="all">Todos los estados</SelectItem>{Object.entries(statusLabels).map(([value,label])=><SelectItem key={value} value={value}>{label}</SelectItem>)}</SelectContent></Select></div>
    <div className="grid gap-3 md:hidden">{query.data?.items.map(item=><button type="button" key={item.dispatchId} onClick={()=>openItem(item)} className="rounded-2xl border bg-card p-4 text-left shadow-sm"><div className="flex items-start justify-between gap-3"><div className="min-w-0"><strong className="block truncate">{item.dispatchNumber}</strong><p className="mt-1 truncate text-sm text-muted-foreground">{item.driverName}{item.vehiclePlate?` · ${item.vehiclePlate}`:""}</p></div><Status value={item.status}/></div><div className="mt-3 flex items-center justify-between border-t pt-3 text-sm"><span>{item.documentCount} documentos · {quantity.format(item.verifiedQuantity)}/{quantity.format(item.expectedQuantity)} verificado</span><ArrowRight className="h-4 w-4 text-muted-foreground"/></div></button>)}</div>
    <div className="hidden overflow-x-auto rounded-2xl border bg-card md:block"><table className="w-full text-sm"><thead className="border-b bg-muted/50 text-xs uppercase tracking-wide text-muted-foreground"><tr>{[["Despacho","number"],["Programado","scheduled"],["Transportador","driver"],["Documentos","documents"],["Verificación","verification"],["Estado","status"]].map(([label,key])=><th key={key} scope="col" aria-sort={orderBy===`${key}-asc`?"ascending":orderBy===`${key}-desc`?"descending":"none"} className="px-4 py-3 text-left font-semibold"><button type="button" className="inline-flex items-center gap-1.5" onClick={()=>{setOrderBy(`${key}-${orderBy===`${key}-asc`?"desc":"asc"}`);setPage(1)}}>{label}<ArrowUpDown className="size-3.5" aria-hidden/></button></th>)}</tr></thead><tbody>{query.isLoading?<tr><td colSpan={6} className="p-10 text-center">Cargando…</td></tr>:query.data?.items.map(item=><tr key={item.dispatchId} onClick={()=>openItem(item)} className="cursor-pointer border-b hover:bg-muted/40"><td className="px-4 py-3 font-semibold">{item.dispatchNumber}</td><td className="px-4 py-3">{item.scheduledDate}</td><td className="px-4 py-3">{item.driverName}<small className="block text-muted-foreground">{item.vehiclePlate??"Sin placa"}</small></td><td className="px-4 py-3">{item.documentCount} · {item.lineCount} líneas</td><td className="px-4 py-3">{quantity.format(item.verifiedQuantity)} / {quantity.format(item.expectedQuantity)}{item.shortageQuantity>0&&<small className="block text-red-700">{quantity.format(item.shortageQuantity)} faltante</small>}</td><td className="px-4 py-3"><Status value={item.status}/></td></tr>)}</tbody></table></div>
    <DataTablePagination pageIndex={Math.max(0,(query.data?.page??page)-1)} pageSize={query.data?.pageSize??pageSize} pageCount={query.data?.totalPages??0} totalItems={query.data?.totalCount??0} onPageChange={index=>setPage(index+1)} onPageSizeChange={size=>{setPageSize(size);setPage(1)}}/>
    {createOpen&&timeZone&&<CreateDispatch businessId={businessId} onClose={()=>setCreateOpen(false)} onCreated={id=>{setCreateOpen(false);setSelectedId(id)}}/>}
    <DispatchWorkspace key={selectedId??"none"} id={selectedId} permissions={permissions} onClose={()=>setSelectedId(undefined)}/>
  </div>;
}

function CreateDispatch({businessId,onClose,onCreated}:{businessId:string;onClose:()=>void;onCreated:(id:string)=>void}) {
  const {today,formatDateTime}=useBusinessDates(businessId);
  const [filtersOpen,setFiltersOpen]=useState(false);
  const create=useCreateDispatch();
  const [routeId,setRouteId]=useState("none"),[routeName,setRouteName]=useState("");
  const tenantId=useAuthStore(state=>state.user?.tenantId);
  const [date,setDate]=useState(today);
  const [driverCarrierId,setDriverCarrierId]=useState("none"),[driver,setDriver]=useState("");
  const [plate,setPlate]=useState(""),[notes,setNotes]=useState("");
  const [search,setSearch]=useState(""),[type,setType]=useState("all"),[page,setPage]=useState(1),[pageSize,setPageSize]=useState(10);
  const [from,setFrom]=useState(today),[to,setTo]=useState(today);
  const [selected,setSelected]=useState<Map<string,DispatchCandidate>>(new Map());
  const rangeValid=Boolean(from&&to&&from<=to);
  const candidates=useDispatchCandidates({page,pageSize,
    search:search||undefined,documentType:type==="all"?undefined:type,from,to,dateRangeVersion:2,routeId:routeId==="none"?undefined:routeId},rangeValid);
  const changeRange=(value:string,end:boolean)=>{
    if(end)setTo(value);else setFrom(value);
    setPage(1);setSelected(new Map());
  };
  const toggle=(item:DispatchCandidate)=>{
    setSelected(current=>{
      const next=new Map(current);
      if(next.has(item.documentId))next.delete(item.documentId);else next.set(item.documentId,item);
      return next;
    });
  };
  const submit=async()=>{
    if(selected.size===0||driverCarrierId==="none"||!driver.trim()||!rangeValid||!date){toast.error("Selecciona el transportador, las fechas y al menos un documento.");return;}
    try{
      const result=await create.mutateAsync({businessId,scheduledDate:date,
        driverName:driver,vehiclePlate:plate||null,driverCarrierId,
        notes:notes||null,sourceDocumentIds:[...selected.keys()]});
      onCreated(result.dispatchId);
    }catch(error){toast.error(message(error,"No fue posible crear el despacho."));}
  };
  return <Dialog open onOpenChange={value=>!value&&onClose()}>
    <DialogContent className="flex h-[94dvh] max-h-[94dvh] w-[calc(100%-1rem)] max-w-6xl flex-col overflow-hidden">
      <DialogHeader><DialogTitle>Nuevo despacho de mercancía</DialogTitle><DialogDescription>Agrupa ventas procesadas y asigna el transportador responsable del despacho.</DialogDescription></DialogHeader>
      <div className="min-h-0 flex-1 space-y-3 overflow-y-auto pr-1">
      <div className="grid gap-3 md:grid-cols-3">
        <Field label="Transportador"><DispatchDriverSelect value={driverCarrierId} name={driver} onChange={(value,name)=>{setDriverCarrierId(value);setDriver(name)}}/></Field>
        <div className="space-y-1"><Label htmlFor="dispatch-date">Fecha del despacho</Label><DatePicker id="dispatch-date" value={date} today={today()} onChange={setDate}/></div>
        <Field label="Placa" htmlFor="dispatch-plate"><Input id="dispatch-plate" value={plate} onChange={event=>setPlate(event.target.value.toUpperCase())}/></Field>
        <div className="md:col-span-3"><Field label="Notas" htmlFor="dispatch-notes"><Input id="dispatch-notes" value={notes} onChange={event=>setNotes(event.target.value)}/></Field></div>
      </div>
      <Collapsible open={filtersOpen} onOpenChange={setFiltersOpen} className="space-y-3">
        <div className="flex flex-col gap-2 sm:flex-row sm:items-end"><ServerSearchInput className="min-w-0 flex-1" value={search} onSearch={value=>{setSearch(value);setPage(1)}} isSearching={candidates.isFetching} placeholder="Buscar factura o cliente"/>
          <div className="min-w-0 sm:w-56"><Field label="Ruta"><PagedEntitySelect queryKey={["sales-routes",tenantId,businessId,"dispatch-filter"]} value={routeId}
              selectedOption={routeId!=="none"?{value:routeId,label:routeName}:null} leadingOptions={[{value:"none",label:"Todas las rutas"}]}
              loadPage={(search,page,pageSize)=>dispatchesApi.routeOptions({page,pageSize,search:search||undefined})}
              getOption={item=>({value:item.routeId,label:item.name,description:item.code})}
              onChange={(value,option)=>{setRouteId(value);setRouteName(option.label);setPage(1)}} ariaLabel="Ruta de los clientes"/></Field></div>
          <CollapsibleTrigger asChild><Button variant="outline"><SlidersHorizontal className="mr-2 h-4 w-4"/>Filtros{(type!=="all"||from!==today()||to!==today())&&<Badge className="ml-2" variant="secondary">{[type!=="all",from!==today()||to!==today()].filter(Boolean).length}</Badge>}<ChevronDown className={`ml-2 h-4 w-4 ${filtersOpen?"rotate-180":""}`}/></Button></CollapsibleTrigger>
        </div>
        <CollapsibleContent aria-label="Filtros de documentos del despacho" className="space-y-2 rounded-xl border bg-muted/20 p-3">
          <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
            <Field label="Documentos desde" htmlFor="dispatch-documents-from"><DatePicker id="dispatch-documents-from" value={from} today={today()} onChange={value=>changeRange(value,false)}/></Field>
            <Field label="Documentos hasta" htmlFor="dispatch-documents-to"><DatePicker id="dispatch-documents-to" value={to} today={today()} onChange={value=>changeRange(value,true)}/></Field>
            <Field label="Tipo de documento"><Select value={type} onValueChange={value=>{setType(value);setPage(1)}}><SelectTrigger aria-label="Tipo de documento del despacho"><SelectValue/></SelectTrigger><SelectContent><SelectItem value="all">Facturas y comprobantes</SelectItem><SelectItem value="SalesInvoice">Facturas</SelectItem><SelectItem value="SalesReceipt">Comprobantes de venta</SelectItem></SelectContent></Select></Field>
          </div>
        </CollapsibleContent>
      </Collapsible>
      {!rangeValid&&<p role="alert" className="text-sm text-destructive">Selecciona un rango válido: la fecha desde no puede ser posterior a la fecha hasta.</p>}
      <div className="rounded-xl border" aria-label="Documentos disponibles para despacho">
        {candidates.isLoading&&<p className="p-6 text-center text-muted-foreground">Cargando documentos…</p>}
        {candidates.isError&&<p role="alert" className="p-4 text-sm text-red-700">No fue posible consultar los documentos. <button type="button" className="underline" onClick={()=>void candidates.refetch()}>Reintentar</button></p>}
        {candidates.data?.items.map(item=><label key={item.documentId} className="flex cursor-pointer gap-3 border-b p-3 hover:bg-muted/40"><Checkbox checked={selected.has(item.documentId)} disabled={create.isPending} onCheckedChange={()=>toggle(item)}/><span className="min-w-0 flex-1"><DocumentNumbers internalNumber={item.documentNumber} fiscalNumber={item.fiscalNumber}/><strong className="block">{item.customerName}</strong><small className="block text-muted-foreground">{item.documentType==="SalesInvoice"?"Factura":"Comprobante de venta"} · {formatDateTime(item.issuedAt)} · {item.warehouseName} · {item.sellerName} · {item.lineCount} líneas</small></span><span className="font-semibold">{money.format(item.documentTotal)}</span></label>)}
        {rangeValid&&!candidates.isLoading&&!candidates.isError&&!candidates.data?.items.length&&<p className="p-8 text-center text-muted-foreground">No hay ventas pendientes de asignar en este rango.</p>}
      </div>
      <DataTablePagination pageIndex={page-1} pageSize={pageSize} pageCount={candidates.data?.totalPages??0} totalItems={candidates.data?.totalCount??0} onPageChange={index=>setPage(index+1)} onPageSizeChange={size=>{setPageSize(size);setPage(1)}}/>
      </div>
      <DialogFooter className="flex-col gap-2 sm:flex-row"><span className="mr-auto self-center text-sm text-muted-foreground">{selected.size} seleccionados {selected.size>0&&<button type="button" className="ml-2 underline" onClick={()=>{setSelected(new Map());setPage(1)}}>Limpiar selección</button>}</span><Button variant="outline" disabled={create.isPending} onClick={onClose}>Cancelar</Button><Button disabled={create.isPending||selected.size===0||driverCarrierId==="none"||!rangeValid} onClick={submit}>Crear despacho</Button></DialogFooter>
    </DialogContent>
  </Dialog>;
}

function DispatchWorkspace({id,permissions,onClose}:{id?:string;permissions:Set<string>;onClose:()=>void}){
  const [settlementOpen,setSettlementOpen]=useState(false);
  const [tab, setTab] = useState("documents");
  const queryClient = useQueryClient();
  const scope = useDispatchKey();
  const [paymentDocument, setPaymentDocument] = useState<DispatchDocument | null>(null);
  const [payments, setPayments] = useState<DeliveryPayment[]>([]);
  const [paymentLoading, setPaymentLoading] = useState(false);
  const [correcting, setCorrecting] = useState<DeliveryPayment | null>(null);
  const [deliveryToRegister, setDeliveryToRegister] = useState<{document:DeliveryDocument;paymentOnly:boolean;currentPaymentName?:string} | null>(null);
  const {formatDate, formatDateTime, timeZone} = useBusinessDates();
  const [verificationQuantities,setVerificationQuantities]=useState<Record<string,string>>({});
  const [documentPage,setDocumentPage]=useState(1),[documentPageSize,setDocumentPageSize]=useState(10);
  const [documentSearch, setDocumentSearch] = useState("");
  const [linePage,setLinePage]=useState(1),[linePageSize,setLinePageSize]=useState(10);
  const detail=useDispatchDetail(id,!settlementOpen,{documentPage,documentPageSize,linePage,linePageSize,documentSearch:documentSearch||undefined}),transition=useDispatchTransition(),verify=useVerifyDispatch(),shortage=useDeclareDispatchShortage();
  const value=detail.data;
  const [viewer,setViewer]=useState<{title:string;description:string;fileName:string;rows:ReturnType<typeof buildDispatchReportRows>;columns:ReturnType<typeof dispatchReportColumns>}|null>(null);
  const [reportOpen,setReportOpen]=useState(false);
  const act=async(action:string)=>{if(!id||!value)return false;try{await transition.mutateAsync({id,action,rowVersion:value.rowVersion});return true}catch(error){toast.error(message(error,"No fue posible cambiar el estado."));return false}};
  const closeAndRelease=async()=>{if(!id||!value)return;try{const verified=await transition.mutateAsync({id,action:"complete-verification",rowVersion:value.rowVersion});await transition.mutateAsync({id,action:"release",rowVersion:verified.rowVersion});toast.success("Despacho verificado y liberado para el transportador")}catch(error){await detail.refetch();toast.error(message(error,"No fue posible cerrar y liberar el despacho."))}};
  const report=async(group:DispatchReportGroup)=>{if(!id||!permissions.has("dispatches.reports.view"))return;try{const prices=permissions.has("dispatches.view-prices");const data=await dispatchesApi.report(id,prices);setReportOpen(false);setViewer({title:data.title,description:`${data.rows.length} líneas · ${group==="detail"?"Detalle agrupado por factura":group==="product"?"Consolidado por producto":group==="customer"?"Consolidado por cliente":"Consolidado por vendedor"}`,fileName:`${value?.dispatchNumber??"despacho"}-${group}`,rows:buildDispatchReportRows(data.rows,group),columns:dispatchReportColumns(prices)})}catch(error){toast.error(message(error,"No fue posible generar el reporte."))}};
  const allAccountedFor=value?.summary?.pendingLineCount===0;
  const canReprint = permissions.has("sales.reprint");
  const canManagePayments = permissions.has("dispatches.settle") && permissions.has("sales.payments.correct");
  const canCorrect = Boolean(canManagePayments && value && ["InDelivery", "PendingSettlement"].includes(value.status));
  const canRegister = Boolean(canManagePayments && value &&
    ["Released", "InDelivery", "PendingSettlement"].includes(value.status));
  const canEditDelivery = canRegister && !value?.summary?.hasClosure;
  const executionKey = [...scope, "execution", id] as const;
  const updatePaymentForms = (sourceId: string, recorded: DeliveryPayment[], status?: DispatchStatus, delivery?: DeliveryDocument) => {
    const forms = [...new Set(recorded.map(payment => payment.formName ?? dispatchPaymentMethodName(payment.paymentMethod)))].sort();
    queryClient.setQueriesData<DispatchDetail>({queryKey: [...scope, "detail", id]}, current => current && ({
      ...current, status: status ?? current.status,
      documents: current.documents.map(document => document.dispatchSourceDocumentId === sourceId
        ? {...document, status: delivery?.deliveryStatus ?? document.status,
            returnTotal: delivery?.returnTotal ?? document.returnTotal, hasRecordedPayment: forms.length > 0,
            paymentForms: forms.length ? [...new Set([...forms, ...(document.cashSessionPaymentForms ?? [])])].sort() : document.issuedPaymentForms ?? document.paymentForms}
        : document),
    }));
    if (!delivery) void queryClient.invalidateQueries({queryKey: executionKey, refetchType: "none"});
  };
  const openPayments = async (document: DispatchDocument, editDelivery = false) => {
    if (!id || paymentLoading) return;
    setPaymentLoading(true);
    try {
      if (editDelivery || !document.hasRecordedPayment) {
        const execution = await queryClient.fetchQuery({queryKey:executionKey,queryFn:()=>dispatchesApi.reviewExecution(id)});
        const delivery = execution.documents.find(item=>item.dispatchSourceDocumentId===document.dispatchSourceDocumentId);
        const declared = execution.settlement?.status === "PendingReview";
        if (!delivery || (execution.settlement && !declared) || !["Released","InDelivery","PendingSettlement"].includes(execution.status))
          throw new Error("El despacho ya no permite registrar el medio de esta entrega.");
        const currentPaymentName = document.paymentForms?.join(", ");
        if (editDelivery || (!execution.settlement && delivery.deliveryStatus === "Pending")) {
          if (execution.settlement) throw new Error("La declaración ya fue guardada. Revisa los recaudos desde la liquidación.");
          setDeliveryToRegister({document:delivery,paymentOnly:false,currentPaymentName});
          return;
        }
        const recorded = delivery.payments.filter(payment=>payment.applicationType==="InvoicePayment"||payment.applicationType==="CreditAdvance");
        if (!recorded.length) {
          if (delivery.deliveryStatus !== "Delivered" && delivery.deliveryStatus !== "PartiallyDelivered")
            throw new Error("Registra el resultado de la entrega antes de confirmar su recaudo.");
          setDeliveryToRegister({document:delivery,paymentOnly:true,currentPaymentName});
          return;
        }
        updatePaymentForms(delivery.dispatchSourceDocumentId, recorded, execution.status, delivery);
      }
      const options = await dispatchesApi.paymentCorrections(id, document.sourceDocumentId);
      if (!options.length) {
        toast.error("Este documento todavía no tiene un recaudo registrado para corregir.");
        return;
      }
      setPaymentDocument(document);
      setPayments(options);
      if (options.length === 1) setCorrecting(options[0]);
    } catch (error) {
      toast.error(message(error, "No fue posible cargar los recaudos del documento."));
    } finally {
      setPaymentLoading(false);
    }
  };
  const canPrintClosure = permissions.has("dispatches.settle") && Boolean(value?.summary?.hasClosure);
  const busy=transition.isPending;
  const canSettle=!!value&&permissions.has("dispatches.settle")&&(["Released","InDelivery","PendingSettlement","SettlementProcessing","SettlementAttention","Closed"] as DispatchStatus[]).includes(value.status);
  return <>
    <Dialog open={!!id&&!settlementOpen&&!reportOpen&&!viewer} onOpenChange={open=>!open&&!settlementOpen&&!reportOpen&&!viewer&&onClose()}><DialogContent className="flex h-[95dvh] max-h-[95dvh] w-[calc(100%-1rem)] max-w-6xl flex-col overflow-clip rounded-3xl p-0 sm:p-6">
      <DialogHeader className="shrink-0 gap-4 space-y-0 border-b bg-background px-4 pb-4 pt-4 text-left sm:px-0 sm:pt-0">
        <div className="flex flex-wrap items-center justify-between gap-x-4 gap-y-3 pr-8">
          <div className="flex min-w-0 flex-wrap items-center gap-2">
            <DialogTitle className="break-words text-xl">{value?.dispatchNumber ?? "Despacho"}</DialogTitle>
            {value && <Status value={value.status}/>}
          </div>
          {value && <div className="flex basis-full flex-wrap items-center gap-2.5 sm:basis-auto">
            <Button size="sm" variant="ghost" disabled={detail.isFetching || busy} onClick={() => void detail.refetch()}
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
        <DialogDescription className="sr-only">Datos, documentos y verificación del despacho.</DialogDescription>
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
      {detail.isError && <p role="alert" className="px-4 text-sm text-destructive">No fue posible abrir el despacho. <Button variant="outline" onClick={() => void detail.refetch()}>Reintentar</Button></p>}
      {value && <>
      <Tabs value={tab} onValueChange={setTab} className="flex min-h-0 flex-1 flex-col gap-2 px-4 pb-2 sm:px-0">
        <TabsList aria-label="Secciones del despacho" className="h-auto w-full shrink-0 justify-start sm:w-fit">
          <TabsTrigger value="documents">Documentos</TabsTrigger>
          <TabsTrigger value="verification">Verificación <span className="ml-2 tabular-nums">{quantity.format(value.summary?.verifiedQuantity ?? 0)}/{quantity.format(value.summary?.expectedQuantity ?? 0)}</span></TabsTrigger>
        </TabsList>
        <TabsContent value="documents" className="min-h-0 flex-1 space-y-2 overflow-y-auto">
          <ServerSearchInput className="max-w-sm" value={documentSearch}
            onSearch={search => {setDocumentSearch(search);setDocumentPage(1);}}
            isSearching={detail.isFetching} placeholder="Buscar factura o cliente"/>
          <section aria-label="Documentos del despacho" className="rounded-xl border">
          <table className="block w-full text-sm md:table">
            <thead className="hidden border-b bg-muted/50 text-muted-foreground md:table-header-group">
              <tr>{["Documento", "Cliente", "Vendedor", "Medio de pago", "Total"].map((label, index) =>
                <th key={label} scope="col" className={index === 4 ? "px-3 py-2 text-right" : "px-3 py-2 text-left"}>{label}</th>)}</tr>
            </thead>
            <tbody className="block md:table-row-group">
              {value.documents.map(document => <tr key={document.dispatchSourceDocumentId}
                className="grid grid-cols-2 gap-x-3 gap-y-2 border-b p-3 last:border-b-0 md:table-row md:p-0">
                <td className="min-w-0 break-words md:p-3"><DocumentNumbers internalNumber={document.documentNumber}/>
                  {document.issuedAt && timeZone && <small className="block text-muted-foreground">{formatDateTime(document.issuedAt)}</small>}
                  {document.fiscalNumber && <small className="block text-muted-foreground">DIAN {document.fiscalNumber}</small>}
                  {canEditDelivery && <Button variant="link" className="h-auto p-0" disabled={paymentLoading}
                    aria-label={`${["Delivered","PartiallyDelivered","NotDelivered"].includes(document.status) ? "Editar" : "Registrar"} entrega de ${document.documentNumber}`}
                    onClick={() => void openPayments(document,true)}>
                    {["Delivered","PartiallyDelivered","NotDelivered"].includes(document.status) ? "Editar entrega" : "Registrar entrega"}
                  </Button>}
                </td>
                <td className="min-w-0 break-words font-semibold md:p-3">{document.customerName}</td>
                <td className="min-w-0 break-words md:p-3"><small className="block text-muted-foreground md:hidden">Vendedor</small>{document.sellerName || "—"}</td>
                <td className="min-w-0 break-words md:p-3"><small className="block text-muted-foreground md:hidden">Medio de pago</small><div className="flex items-center gap-1">
                  <span>{document.paymentForms?.join(", ") || "Sin forma registrada"}</span>
                  {(document.hasRecordedPayment ? canCorrect : canRegister && document.status !== "NotDelivered") &&
                    <Button size="icon" variant="ghost" disabled={paymentLoading}
                      aria-label={`${document.hasRecordedPayment ? "Corregir forma de pago de" : "Registrar medio de pago de"} ${document.documentNumber}`}
                      onClick={() => void openPayments(document)}><Pencil className="size-4"/></Button>}
                </div></td>
                <td className="col-span-2 text-right font-semibold tabular-nums md:p-3">
                  <div className="flex items-center justify-end gap-1">
                    {permissions.has("dispatches.view-prices") ? money.format(document.documentTotal) : "Valor restringido"}
                    {canReprint && <DispatchPrintButton dispatchId={value.dispatchId} closureAvailable={false}
                      sale={{id: document.sourceDocumentId, number: document.fiscalNumber || document.documentNumber}}/>}
                  </div>
                  {permissions.has("dispatches.view-prices") && (document.returnTotal ?? 0) > 0 &&
                    <div className="mt-1 space-y-0.5 text-xs">
                      <p className="font-normal text-muted-foreground">Devolución {money.format(document.returnTotal ?? 0)}</p>
                      <p>Neto {money.format(document.documentTotal - (document.returnTotal ?? 0))}</p>
                    </div>}
                </td>
              </tr>)}
            </tbody>
          </table>
          {!value.documents.length && <p className="p-3 text-sm text-muted-foreground">No hay documentos para mostrar.</p>}
          <DataTablePagination pageIndex={documentPage-1} pageSize={documentPageSize} pageCount={Math.ceil((value.documentMatchCount??value.summary?.documentCount??0)/documentPageSize)} totalItems={value.documentMatchCount??value.summary?.documentCount??0} onPageChange={index=>setDocumentPage(index+1)} onPageSizeChange={size=>{setDocumentPageSize(size);setDocumentPage(1)}}/>
        </section>
        </TabsContent>
        <TabsContent value="verification" className="min-h-0 flex-1 overflow-y-auto">
        <section aria-label="Verificación de mercancía" className="rounded-xl border">
          <h3 className="border-b bg-muted/40 px-4 py-3 font-semibold">Verificación de mercancía</h3>
          <table className="block w-full text-sm lg:table"><thead className="hidden bg-muted/50 text-xs text-muted-foreground lg:table-header-group"><tr>{["Producto","Asignado","Verificado","Faltante","Acciones"].map(text=><th key={text} className="px-4 py-3 text-left font-semibold">{text}</th>)}</tr></thead>
            <tbody className="block lg:table-row-group">{value.lines.map(line=>{
              const remaining=Number((line.assignedQuantity-line.verifiedQuantity-line.shortageQuantity).toFixed(6));
              const saving=verify.isPending&&verify.variables?.lineId===line.dispatchLineId||shortage.isPending&&shortage.variables?.dispatchLineId===line.dispatchLineId;
              const amount=Number(verificationQuantities[line.dispatchLineId]??remaining);
              const invalidAmount=!Number.isFinite(amount)||amount<=0||amount>remaining||Number(amount.toFixed(6))!==amount;
              const disabled=value.status!=="InVerification"||remaining<=0||verify.isPending||shortage.isPending||!permissions.has("dispatches.verify");
              return <tr key={line.dispatchLineId} className="grid grid-cols-3 gap-3 border-t p-4 lg:table-row lg:p-0">
                <td className="col-span-3 lg:px-4 lg:py-4"><strong>{line.productCode}</strong><small className="mt-1 block text-muted-foreground">{line.description}</small></td>
                <td className="lg:px-4 lg:py-4"><small className="block text-muted-foreground lg:hidden">Asignado</small>{quantity.format(line.assignedQuantity)}</td>
                <td className="lg:px-4 lg:py-4"><small className="block text-muted-foreground lg:hidden">Verificado</small>{quantity.format(line.verifiedQuantity)}</td>
                <td className="lg:px-4 lg:py-4"><small className="block text-muted-foreground lg:hidden">Faltante</small>{quantity.format(line.shortageQuantity)}</td>
                <td className="col-span-3 lg:px-4 lg:py-4"><div className="flex flex-wrap items-center gap-2">
                  <Input type="number" inputMode="decimal" min="0" max={remaining} step="0.000001" className="h-9 w-28" aria-label={`Cantidad de ${line.productCode}`} aria-invalid={!disabled&&invalidAmount} disabled={disabled} value={verificationQuantities[line.dispatchLineId]??String(Math.max(0,remaining))} onChange={event=>setVerificationQuantities(current=>({...current,[line.dispatchLineId]:event.target.value}))}/>

                  <Button size="sm" disabled={disabled||invalidAmount} onClick={async()=>{try{await verify.mutateAsync({id:value.dispatchId,lineId:line.dispatchLineId,quantity:amount});setVerificationQuantities(current=>{const next={...current};delete next[line.dispatchLineId];return next;})}catch(error){toast.error(message(error,"No fue posible verificar la mercancía."))}}}>{saving?"Guardando…":remaining>0?`Verificar ${quantity.format(Number.isFinite(amount)?amount:0)}`:"Verificado"}</Button>
                  <Button size="sm" variant="outline" disabled={disabled||invalidAmount} onClick={async()=>{try{await shortage.mutateAsync({id:value.dispatchId,dispatchLineId:line.dispatchLineId,quantity:amount,reason:"Sin existencia física",notes:null,rowVersion:value.rowVersion});setVerificationQuantities(current=>{const next={...current};delete next[line.dispatchLineId];return next;})}catch(error){toast.error(message(error,"No fue posible registrar el faltante."))}}}><XCircle className="mr-1 h-4 w-4"/>Marcar faltante</Button>
                </div></td>
              </tr>;
            })}</tbody>
          </table>
          <DataTablePagination pageIndex={linePage-1} pageSize={linePageSize} pageCount={Math.ceil((value.summary?.lineCount??0)/linePageSize)} totalItems={value.summary?.lineCount??0} onPageChange={index=>setLinePage(index+1)} onPageSizeChange={size=>{setLinePageSize(size);setLinePage(1)}}/>
        </section>
        </TabsContent>
      </Tabs>
      <div className="shrink-0 border-t bg-background px-4 py-3 sm:px-0 sm:pb-0"><div className="grid gap-2 sm:grid-cols-[auto_1fr_auto]">{(value.status==="Draft"||value.status==="Prepared")&&<Button className="order-2 sm:order-1" variant="outline" disabled={!permissions.has("dispatches.cancel")||busy} onClick={()=>act("cancel")}><XCircle className="mr-2 h-4 w-4"/>Cancelar despacho</Button>}<Button className="order-3 sm:order-2" variant="ghost" onClick={onClose}>Cerrar ventana</Button><div className="order-1 flex flex-wrap justify-end gap-2 sm:order-3">{canSettle&&<Button onClick={()=>setSettlementOpen(true)}>{value.status==="Closed"?"Consultar liquidación":"Revisar y liquidar"}</Button>}{value.status==="Draft"&&<Button className="w-full" disabled={!permissions.has("dispatches.prepare")||busy} onClick={()=>act("prepare")}>Preparar despacho</Button>}{value.status==="Prepared"&&<><Button variant="outline" disabled={!permissions.has("dispatches.verify")||busy} onClick={async()=>{if(await act("start-verification"))setTab("verification")}}>Verificar mercancía</Button><Button disabled={!permissions.has("dispatches.release")||busy} onClick={()=>act("release")}>Liberar sin verificar</Button></>}{value.status==="InVerification"&&<Button className="w-full" disabled={!permissions.has("dispatches.verify")||!permissions.has("dispatches.release")||!allAccountedFor||busy} onClick={closeAndRelease}>{busy?"Liberando…":"Cerrar verificación y liberar"}</Button>}{value.status==="Verified"&&<Button className="w-full" disabled={!permissions.has("dispatches.release")||busy} onClick={()=>act("release")}>Liberar despacho</Button>}{value.status==="Cancelled"&&<Button className="w-full" disabled={!permissions.has("dispatches.reopen")||busy} onClick={()=>act("reopen")}>Reabrir verificación</Button>}</div></div>{value.status==="InVerification"&&!allAccountedFor&&<p className="mt-2 text-center text-xs text-amber-700">Verifica o registra como faltante toda la mercancía antes de liberar.</p>}</div></>}
    </DialogContent></Dialog>
    <Dialog open={reportOpen} onOpenChange={setReportOpen}><DialogContent className="max-w-2xl"><DialogHeader><DialogTitle>Reportes del despacho</DialogTitle><DialogDescription>Elige una presentación. Se abrirá en el visor con impresión y exportación.</DialogDescription></DialogHeader><div className="grid gap-3 sm:grid-cols-2"><ReportChoice title="Detalle por factura" description="Cada factura conserva sus productos y totales." onClick={()=>void report("detail")}/><ReportChoice title="Consolidado por producto" description="Agrupa cantidades del mismo producto." onClick={()=>void report("product")}/><ReportChoice title="Por cliente" description="Agrupa el despacho por cliente y factura." onClick={()=>void report("customer")}/><ReportChoice title="Por vendedor" description="Resume la operación de cada vendedor." onClick={()=>void report("seller")}/></div><DialogFooter><Button variant="outline" onClick={()=>setReportOpen(false)}>Cancelar</Button></DialogFooter></DialogContent></Dialog>
    <Dialog open={Boolean(viewer)} onOpenChange={open=>!open&&setViewer(null)}><DialogContent showClose={false} className="h-[96dvh] max-h-[96dvh] w-[98vw] max-w-[1500px] overflow-hidden p-2 sm:p-4">{viewer&&<ReportViewer onClose={()=>setViewer(null)} title={viewer.title} description={viewer.description} fileName={viewer.fileName} rows={viewer.rows} columns={viewer.columns}/>}</DialogContent></Dialog>
    {paymentDocument && !correcting && <Dialog open onOpenChange={open => !open && setPaymentDocument(null)}>
      <DialogContent className="w-[calc(100%-1rem)] max-w-md">
        <DialogHeader><DialogTitle>Pagos de {paymentDocument.documentNumber}</DialogTitle>
          <DialogDescription>Selecciona el recaudo que vas a corregir.</DialogDescription>
        </DialogHeader>
        <div className="max-h-[60dvh] space-y-2 overflow-auto">
          {payments.map(payment => <Button key={payment.paymentId} variant="outline"
            className="flex h-auto min-h-10 w-full justify-between gap-3 whitespace-normal" onClick={() => setCorrecting(payment)}>
            <span>{payment.formName ?? dispatchPaymentMethodName(payment.paymentMethod)}</span>
            <strong>{money.format(payment.amount)}</strong>
          </Button>)}
        </div>
      </DialogContent>
    </Dialog>}
    {id && correcting && <CorrectionDialog dispatchId={id} payment={correcting}
      onClose={() => { setCorrecting(null); if (payments.length === 1) setPaymentDocument(null); }}
      onSaved={result => {
        const updated = payments.map(payment => payment.paymentId === result.payment.paymentId ? result.payment : payment);
        setPayments(updated);
        setCorrecting(null);
        if (updated.length === 1) setPaymentDocument(null);
        updatePaymentForms(result.dispatchSourceDocumentId, updated);
      }}/>}
    {id && deliveryToRegister && <DeliveryDialog dispatchId={id} document={deliveryToRegister.document} administrative paymentOnly={deliveryToRegister.paymentOnly}
      currentPaymentName={deliveryToRegister.currentPaymentName}
      onClose={()=>setDeliveryToRegister(null)}
      onSaved={execution=>{
        const saved=execution.documents.find(document=>document.dispatchSourceDocumentId===deliveryToRegister.document.dispatchSourceDocumentId);
        if(saved) updatePaymentForms(saved.dispatchSourceDocumentId,saved.payments.filter(payment=>
          payment.applicationType==="InvoicePayment"||payment.applicationType==="CreditAdvance"),execution.status,saved);
        queryClient.setQueryData(executionKey,execution);
        setDeliveryToRegister(null);
      }}/>}
    {settlementOpen&&id&&<DispatchSettlementDialog id={id} onClose={()=>setSettlementOpen(false)} onChanged={updated=>{if(shouldCloseDispatchAfterSettlement(updated.status)){setSettlementOpen(false);onClose()}}}/>}
  </>;
}

function Field({label,children,htmlFor}:{label:string;children:React.ReactNode;htmlFor?:string}){return <div className="space-y-2"><Label htmlFor={htmlFor}>{label}</Label>{children}</div>}
function ReportChoice({title,description,onClick}:{title:string;description:string;onClick:()=>void}){return <button type="button" onClick={onClick} className="rounded-2xl border bg-card p-5 text-left transition hover:border-primary hover:bg-primary/5"><strong className="block">{title}</strong><span className="mt-1 block text-sm text-muted-foreground">{description}</span></button>}
function Metric({icon:Icon,label,value}:{icon:typeof Truck;label:string;value:string}){return <div className="flex items-center gap-3 rounded-2xl border bg-card p-5"><span className="rounded-xl bg-emerald-50 p-3 text-emerald-700"><Icon className="h-5 w-5"/></span><span><p className="text-sm text-muted-foreground">{label}</p><p className="text-2xl font-bold">{value}</p></span></div>}
function Status({value}:{value:DispatchStatus}){return <Badge variant={value==="Closed"||value==="Released"?"default":value==="Cancelled"||value==="SettlementAttention"?"destructive":"secondary"}>{statusLabels[value]}</Badge>}
function message(error:unknown,fallback:string){return error&&typeof error==="object"&&"message" in error&&typeof error.message==="string"?error.message:fallback}
