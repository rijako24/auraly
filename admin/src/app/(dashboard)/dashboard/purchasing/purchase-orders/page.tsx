"use client";

import { useEffect,useMemo,useRef,useState } from "react";
import type { ColumnDef } from "@tanstack/react-table";
import { Plus,Trash2 } from "lucide-react";
import { toast } from "sonner";
import { DataTable } from "@/components/tables/data-table";
import { ServerSearchInput } from "@/components/tables/server-search-input";
import { PartyRoleSelect, type PartyRoleSelection } from "@/components/parties/party-role-select";
import { SupplierChangeConfirmationDialog } from "@/components/purchasing/supplier-change-confirmation-dialog";
import { PurchaseLineUnit } from "@/components/purchasing/purchase-line-unit";
import { SupplierProductPicker } from "@/components/products/supplier-product-picker";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Dialog,DialogContent,DialogDescription,DialogFooter,DialogHeader,DialogTitle } from "@/components/ui/dialog";
import { DateTimePicker } from "@/components/ui/date-time-picker";
import { FormattedNumberInput } from "@/components/ui/formatted-number-input";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Select,SelectContent,SelectItem,SelectTrigger,SelectValue } from "@/components/ui/select";
import { Textarea } from "@/components/ui/textarea";
import { useConfirmPurchaseOrder,useDeletePurchaseOrderDraft,usePurchaseOrders,useSavePurchaseOrder,useClosePurchaseOrder } from "@/hooks/use-purchase-orders";
import { useGoodsReceiptOptions, useSelectSupplierProduct } from "@/hooks/use-goods-receipts";
import { useBusiness } from "@/hooks/use-businesses";
import { purchaseOrdersApi,type PurchaseOrderDetail,type PurchaseOrderLineRequest,type PurchaseOrderListItem,type PurchaseOrderStatus,type PurchaseOrderSuggestion } from "@/services/api/purchase-orders";
import type { GoodsReceiptProduct } from "@/services/api/goods-receipts";
import { useBusinessContextStore } from "@/stores/business-context-store";
import { useAuthStore } from "@/stores/auth-store";
import { formatCurrency } from "@/lib/utils";
import { goodsReceiptUnitLabel } from "@/lib/goods-receipt-calculator";
import { useBusinessDates } from "@/hooks/use-business-dates";
import { addCalendarDays } from "@/lib/accounting-document-date";
import { createLocalDraftCoordinator } from "@/lib/local-draft-coordinator";
import {
  loadPurchaseOrderDraft, purchaseOrderDraftKey, removePurchaseOrderDraft, savePurchaseOrderDraft,
} from "@/lib/purchasing-draft-store";

import { CostCenterSelect, useCostCenterLabels, useSingleActiveCostCenter } from "@/components/accounting/cost-center-select";
import { useTenantContextStore } from "@/stores/tenant-context-store";
type DraftLine = PurchaseOrderLineRequest & { baseUnitCode?: string | null; preferredPresentationName?: string | null; preferredUnitsPerPresentation?: number | null };
type Draft={id:string;costCenterId?:string|null;warehouseId:string;supplierId:string;orderedAt:string;expectedAt:string;targetCoverageDays:number;restaurantWeekdayPlan?:boolean;planningStartDate?:string;notes:string;token:string|null;lines:DraftLine[];suggestionsInitialized?:boolean; confirmedNumber?:string; currencyCode?:string};
const labels:Record<PurchaseOrderStatus,string>={Draft:"Borrador",Open:"Abierta",PartiallyReceived:"Recibida parcialmente",Received:"Recibida",Closed:"Cerrada",Cancelled:"Cancelada"};

export default function PurchaseOrdersPage(){
  const businessId=useBusinessContextStore(s=>s.selectedBusinessId);const userId=useAuthStore(s=>s.user?.userId);const permissions=useAuthStore(s=>new Set(s.user?.permissions??[]));
  const { formatDateTime, nowInput } = useBusinessDates(businessId);
  const [page,setPage]=useState(1),[search,setSearch]=useState(""),[status,setStatus]=useState<PurchaseOrderStatus|"all">("all");
  const [draft,setDraft]=useState<Draft>(),[detail,setDetail]=useState<PurchaseOrderDetail>();
  const [draftOrigin,setDraftOrigin]=useState<"local"|"server">("local");
  const list=usePurchaseOrders({page,pageSize:25,search:search||undefined,status:status==="all"?undefined:status});
  const localDraftKey=businessId&&userId?purchaseOrderDraftKey(userId,businessId):null;
  const legacyDraftKey=businessId?`auraly.purchase-order.entry.${businessId}`:null;
  const localDrafts=useMemo(()=>createLocalDraftCoordinator<Draft>({
    load:key=>loadPurchaseOrderDraft<Draft>(key),
    save:savePurchaseOrderDraft,
    remove:removePurchaseOrderDraft,
  },()=>toast.error("No fue posible guardar la recuperación automática de esta orden.")),[]);
  useEffect(()=>()=>{void localDrafts.flushAll().catch(()=>toast.error("No fue posible guardar la recuperación local de esta orden."))},[localDrafts]);
  const columns=useMemo<ColumnDef<PurchaseOrderListItem>[]>(()=>[
    {accessorKey:"documentNumber",header:"Orden",cell:({row})=><div><b>{row.original.documentNumber??"Borrador sin numerar"}</b><p className="text-xs text-muted-foreground">{formatDateTime(row.original.orderedAt)}</p></div>},
    {accessorKey:"supplierName",header:"Proveedor",cell:({row})=>row.original.supplierName??"Por seleccionar"},
    {accessorKey:"warehouseName",header:"Bodega",cell:({row})=>row.original.warehouseName??"Por seleccionar"},
    {accessorKey:"grandTotal",header:"Total",cell:({row})=>formatCurrency(row.original.grandTotal)},
    {accessorKey:"fulfillmentPercent",header:"Cumplimiento",cell:({row})=>`${row.original.fulfillmentPercent.toFixed(1)} %`},
    {accessorKey:"status",header:"Estado",cell:({row})=><Badge variant="outline">{labels[row.original.status]}</Badge>},
  ],[formatDateTime]);
  const rememberDraft=(next:Draft)=>{
    setDraft(next);
    if(!localDraftKey||draftOrigin!=="local")return;
    if(next.token){
      void localDrafts.remove(localDraftKey).catch(()=>{
        // If the deletion failed, retain the authoritative server version for recovery.
        localDrafts.update(localDraftKey,next);
        toast.error("No fue posible limpiar la recuperación local de esta orden.");
      });
      setDraftOrigin("server");return;
    }
    localDrafts.update(localDraftKey,next);
  };
  const newOrder=async()=>{
    if(!localDraftKey)return;
    try{
      let stored=await localDrafts.load(localDraftKey);
      if(!stored&&legacyDraftKey){
        const legacy=localStorage.getItem(legacyDraftKey);
        if(legacy){
          stored=JSON.parse(legacy) as Draft;
          await savePurchaseOrderDraft(localDraftKey,stored);
          localStorage.removeItem(legacyDraftKey);
        }
      }
      if(stored){
        setDraftOrigin(stored.token?"server":"local");
        setDraft({...empty(nowInput()),...stored,targetCoverageDays:stored.targetCoverageDays??7});
        if(stored.token)void localDrafts.remove(localDraftKey).catch(()=>toast.error("No fue posible limpiar la recuperación local de esta orden."));
        return;
      }
      const next=empty(nowInput());setDraftOrigin("local");setDraft(next);localDrafts.update(localDraftKey,next);
    }catch{toast.error("No fue posible recuperar la orden guardada en este dispositivo.")}
  };
  const open=async(item:PurchaseOrderListItem)=>{try{const value=await purchaseOrdersApi.get(item.purchaseOrderId);if(value.status==="Draft"&&permissions.has("purchasing.purchase-orders.create")){setDraftOrigin("server");setDraft(fromDetail(value))}else setDetail(value);}catch{toast.error("No fue posible recuperar la orden.")}};
  const clearLocal=async()=>{
    if(localDraftKey&&(draftOrigin==="local"||(draft&&((await localDrafts.load(localDraftKey))?.id===draft.id))))
      await localDrafts.remove(localDraftKey);
    setDraft(undefined);
  };
  const confirmed=async()=>{try{await clearLocal()}catch{toast.error("No fue posible limpiar la recuperación local de esta orden.")}};
  const discard=async()=>{try{await clearLocal()}catch{toast.error("No fue posible descartar la captura local.")}};
  return <div className="space-y-6"><header className="flex flex-wrap items-end justify-between gap-4"><div><p className="text-sm font-medium text-primary">Compras</p><h1 className="text-3xl font-semibold">Órdenes de compra</h1><p className="text-muted-foreground">Planea el abastecimiento con inventario, pedidos en camino y rotación persistida por bodega.</p></div>{permissions.has("purchasing.purchase-orders.create")&&<Button onClick={()=>void newOrder()}><Plus className="mr-2 h-4 w-4"/>Nueva orden</Button>}</header>
    <section className="grid gap-3 rounded-2xl border bg-card p-4 md:grid-cols-[1fr_15rem]"><ServerSearchInput value={search} onSearch={value=>{setSearch(value);setPage(1)}} isSearching={list.isFetching} placeholder="Número o proveedor"/><Select value={status} onValueChange={v=>setStatus(v as PurchaseOrderStatus|"all")}><SelectTrigger><SelectValue/></SelectTrigger><SelectContent><SelectItem value="all">Todos los estados</SelectItem>{Object.entries(labels).map(([value,label])=><SelectItem key={value} value={value}>{label}</SelectItem>)}</SelectContent></Select></section>
    <DataTable columns={columns} data={list.data?.items??[]} isLoading={list.isLoading} page={list.data?.page} pageSize={25} pageCount={list.data?.totalPages} totalItems={list.data?.totalCount} onPaginationChange={setPage} onRowClick={open} enableRowSelection={false}/>
    {draft&&businessId&&<OrderEditor draft={draft} businessId={businessId} onChange={rememberDraft} onClose={()=>{if(localDraftKey)void localDrafts.flush(localDraftKey).catch(()=>toast.error("No fue posible guardar la recuperación local de esta orden."));setDraft(undefined)}} onDiscard={discard} onConfirmed={confirmed}/>} {detail&&<OrderDetail detail={detail} canClose={permissions.has("purchasing.purchase-orders.close")} canEdit={permissions.has("purchasing.purchase-orders.edit-confirmed")} onEdit={()=>{
      setDraftOrigin("server");
      setDraft({...fromDetail(detail),confirmedNumber:detail.documentNumber??undefined,suggestionsInitialized:true,currencyCode:detail.currencyCode});
      setDetail(undefined);
    }} onClose={()=>setDetail(undefined)} onRefresh={async()=>setDetail(await purchaseOrdersApi.get(detail.purchaseOrderId))}/>}</div>;
}

function OrderEditor({draft,businessId,onChange,onClose,onDiscard,onConfirmed}:{draft:Draft;businessId:string;onChange:(v:Draft)=>void;onClose:()=>void;onDiscard:()=>Promise<void>;onConfirmed:()=>Promise<void>}){
  const centerTenant = useTenantContextStore(state => state.selectedTenantId);
  const { sole } = useSingleActiveCostCenter(centerTenant, !draft?.costCenterId);
  const centerId = draft?.costCenterId ?? sole?.costCenterId ?? null;
  const centerLabels = useCostCenterLabels([draft?.costCenterId]);
  const { today, dateTimeInput, dateTimeAt } = useBusinessDates(businessId);
  const canAssociateProducts = useAuthStore(state => state.user?.permissions?.includes("catalog.costs.manage") === true);
  const business=useBusiness(businessId);
  const options=useGoodsReceiptOptions(),save=useSavePurchaseOrder(),remove=useDeletePurchaseOrderDraft(),confirm=useConfirmPurchaseOrder();
  const [amendmentReason,setAmendmentReason]=useState("");
  const [includeUnassociated,setIncludeUnassociated]=useState(false);
  const { selectProduct, isAssociating } = useSelectSupplierProduct(draft.supplierId, canAssociateProducts);
  const [suggestedDaysInput,setSuggestedDaysInput]=useState(String(draft.targetCoverageDays));
  const targetCoverageDays=draft.targetCoverageDays;
  const [suggestions,setSuggestions]=useState<Record<string,PurchaseOrderSuggestion>>({});
  const [suggestionsLoading,setSuggestionsLoading]=useState(false);
  const [pendingSupplierChange,setPendingSupplierChange]=useState<{supplier?:PartyRoleSelection}>();
  const productSearchRef=useRef<HTMLInputElement>(null),quantityRefs=useRef(new Map<string,HTMLInputElement>());
  const draftRef=useRef(draft),onChangeRef=useRef(onChange),autoAppliedProducts=useRef(new Set<string>(draft.suggestionsInitialized?draft.lines.map(line=>line.productId):[]));
  draftRef.current=draft;onChangeRef.current=onChange;
  const productIdsKey=useMemo(()=>draft.lines.map(line=>line.productId).sort().join(","),[draft.lines]);
  useEffect(()=>{const parsed=Number(suggestedDaysInput);if(!Number.isInteger(parsed)||parsed<1||parsed>90||parsed===draftRef.current.targetCoverageDays)return;const timer=window.setTimeout(()=>onChangeRef.current({...draftRef.current,targetCoverageDays:parsed}),250);return()=>window.clearTimeout(timer)},[suggestedDaysInput]);
  useEffect(()=>{let active=true;if(!draft.warehouseId||!draft.supplierId||!productIdsKey){setSuggestions({});setSuggestionsLoading(false);return()=>{active=false}}setSuggestionsLoading(true);void purchaseOrdersApi.suggestions({businessId,warehouseId:draft.warehouseId,supplierId:draft.supplierId,productIds:productIdsKey.split(","),targetCoverageDays,restaurantWeekdayPlan:!!draft.restaurantWeekdayPlan,startDate:draft.restaurantWeekdayPlan?draft.planningStartDate:undefined}).then(values=>{if(!active)return;const byProduct=Object.fromEntries(values.map(value=>[value.productId,value]));setSuggestions(byProduct);const current=draftRef.current;let changed=false;const lines=current.lines.map(line=>{const suggestion=byProduct[line.productId];if(!suggestion||suggestion.isProduced||suggestion.restaurantWeekdayPlan&&!suggestion.comparableDays||autoAppliedProducts.current.has(line.productId))return line;autoAppliedProducts.current.add(line.productId);changed=true;return withSuggestedQuantity(line,suggestion)});if(changed)onChangeRef.current({...current,lines,suggestionsInitialized:true})}).catch(()=>{if(active){setSuggestions({});toast.error("No fue posible calcular las cantidades sugeridas.")}}).finally(()=>{if(active)setSuggestionsLoading(false)});return()=>{active=false}},[businessId,draft.supplierId,draft.warehouseId,productIdsKey,targetCoverageDays,draft.restaurantWeekdayPlan,draft.planningStartDate]);
  const total=draft.lines.reduce((sum,x)=>sum+(x.orderedQuantity*x.unitCost-x.discountAmount)*(1+x.taxRate/100),0);
  const patch=(v:Partial<Draft>)=>onChange({...draft,...v});
  const applySupplierChange=(supplier?:PartyRoleSelection)=>{autoAppliedProducts.current.clear();patch({supplierId:supplier?.supplierId??"",lines:[],suggestionsInitialized:false});setPendingSupplierChange(undefined)};
  const requestSupplierChange=(supplierId:string,supplier?:PartyRoleSelection)=>{if(supplierId===draft.supplierId||(supplierId&&!supplier))return;if(!draft.lines.length){applySupplierChange(supplier);return}setPendingSupplierChange({supplier})};
  const focusQuantity=(productId:string)=>requestAnimationFrame(()=>requestAnimationFrame(()=>{const input=quantityRefs.current.get(productId);input?.focus();input?.select();input?.scrollIntoView({block:"nearest"})}));
  const add = (product: GoodsReceiptProduct) => {
    const current = draftRef.current;
    if (current.id !== draft.id || current.supplierId !== draft.supplierId) return;
    if (current.lines.some(line => line.productId === product.productId)) { focusQuantity(product.productId); return; }
    const line: DraftLine = {
      lineId: crypto.randomUUID(), lineNumber: current.lines.length + 1, productId: product.productId,
      description: product.name, orderedQuantity: 1, unitCost: product.latestUnitCost ?? 0,
      discountAmount: 0, taxCode: product.taxCode, taxRate: product.taxRate, taxTreatment: product.taxTreatment,
      baseUnitCode: product.baseUnitCode, presentationName: goodsReceiptUnitLabel(product.baseUnitCode),
      presentationQuantity: 1, unitsPerPresentation: 1,
      preferredPresentationName: product.purchasePresentationName, preferredUnitsPerPresentation: product.unitsPerPresentation,
    };
    onChangeRef.current({ ...current, lines: [...current.lines, line] });
    focusQuantity(product.productId);
  };
  const moveQuantity=(productId:string,offset:number)=>{const index=draft.lines.findIndex(x=>x.productId===productId);if(index<0||!draft.lines.length)return;const next=Math.min(Math.max(index+offset,0),draft.lines.length-1);quantityRefs.current.get(draft.lines[next].productId)?.focus()};
  const applySuggestion=(line:PurchaseOrderLineRequest)=>{const suggestion=suggestions[line.productId];if(!suggestion||suggestion.isProduced||suggestion.restaurantWeekdayPlan&&!suggestion.comparableDays)return;patch({suggestionsInitialized:true,lines:draft.lines.map(value=>value.lineId===line.lineId?withSuggestedQuantity(value,suggestion):value)});focusQuantity(line.productId)};
  const applyAllSuggestions=()=>{patch({suggestionsInitialized:true,lines:draft.lines.map(line=>{const suggestion=suggestions[line.productId];return suggestion&&!suggestion.isProduced&&(!suggestion.restaurantWeekdayPlan||suggestion.comparableDays)?withSuggestedQuantity(line,suggestion):line})});toast.success("Cantidades sugeridas de compra aplicadas.")};
  const request=()=>({purchaseOrderId:draft.id,businessId,costCenterId:centerId,warehouseId:draft.warehouseId||null,supplierId:draft.supplierId||null,orderedAt:dateTimeAt(draft.orderedAt),expectedAt:draft.expectedAt?dateTimeAt(draft.expectedAt):null,currencyCode:draft.currencyCode??"COP",notes:draft.notes||null,lines:draft.lines,concurrencyToken:draft.token});
  const hasInvalidQuantity=draft.lines.some(line=>line.orderedQuantity<=0);
  const persist=async()=>{if(isAssociating)return null;if(!centerId){toast.error("Selecciona el centro de costo.");return null}if(hasInvalidQuantity){toast.error("Escribe una cantidad mayor que cero o retira el producto.");return null}try{const result=await save.mutateAsync(request());onChange(fromDetail(result));toast.success("Borrador guardado");return result}catch(error){toast.error("No se pudo guardar el borrador",{description:purchaseOrderError(error)});return null}};
  const discard=async()=>{if(!draft.token){await onDiscard();return}try{await remove.mutateAsync({id:draft.id,token:draft.token});toast.success("El borrador fue eliminado.");await onDiscard()}catch(error){toast.error("No se pudo eliminar el borrador",{description:purchaseOrderError(error)})}};
  const finish=async()=>{
    if(isAssociating||confirm.isPending)return;
    if(!centerId)return toast.error("Selecciona el centro de costo.");
    if(!draft.warehouseId||!draft.supplierId||!draft.lines.length)return toast.error("Selecciona proveedor, bodega y productos.");
    if(hasInvalidQuantity)return toast.error("Escribe una cantidad mayor que cero o retira el producto.");
    if(draft.confirmedNumber&&!amendmentReason.trim())return toast.error("Indica el motivo de la edición.");
    try{
      await confirm.mutateAsync({...request(),warehouseId:draft.warehouseId,supplierId:draft.supplierId,
        draftConcurrencyToken:draft.confirmedNumber?draft.token:null,
        amendmentReason:draft.confirmedNumber?amendmentReason.trim():undefined,
        amendmentId:draft.confirmedNumber?`${draft.id}-${draft.token}`:undefined});
      toast.success(draft.confirmedNumber?"Orden de compra actualizada":"Orden de compra confirmada");
      await onConfirmed();
    }catch(error){
      toast.error(draft.confirmedNumber?"No fue posible editar la orden":"No fue posible confirmar la orden",{description:purchaseOrderError(error)});
    }
  };
  return <><Dialog open onOpenChange={v=>!v&&onClose()}><DialogContent className="flex max-h-[94dvh] w-[96vw] max-w-[90rem] flex-col overflow-hidden p-0"><DialogHeader className="border-b px-6 py-5"><DialogTitle>{draft.confirmedNumber?`Editar orden ${draft.confirmedNumber}`:draft.token?"Editar borrador":"Nueva orden de compra"}</DialogTitle><DialogDescription>La orden se conserva como referencia para las recepciones de compra.</DialogDescription></DialogHeader><div className="space-y-5 overflow-y-auto p-6"><div className="grid gap-4 md:grid-cols-2 xl:grid-cols-5"><Field label="Proveedor"><PartyRoleSelect role="Supplier" value={draft.supplierId} onChange={requestSupplierChange} placeholder="Buscar proveedor"/></Field><Field label="Bodega"><Select value={draft.warehouseId} onValueChange={v=>patch({warehouseId:v})}><SelectTrigger><SelectValue placeholder="Seleccionar"/></SelectTrigger><SelectContent>{(options.data?.warehouses??[]).map(w=><SelectItem key={w.warehouseId} value={w.warehouseId}>{w.name}</SelectItem>)}</SelectContent></Select></Field><Field label="Centro de costo *"><CostCenterSelect ariaLabel="Centro de costo de la orden" value={centerId} selected={centerId ? centerLabels.data?.get(centerId) ?? sole : undefined} onChange={costCenterId=>patch({costCenterId})}/></Field><Field label="Fecha de orden"><DateTimePicker today={today()} value={dateTimeInput(draft.orderedAt)} onChange={orderedAt=>patch({orderedAt})}/></Field><Field label="Entrega esperada"><DateTimePicker today={today()} value={draft.expectedAt ? dateTimeInput(draft.expectedAt) : ""} onChange={expectedAt=>patch({expectedAt})}/></Field><Field label="Días sugeridos"><Input inputMode="numeric" value={suggestedDaysInput} onChange={event=>{const value=event.target.value;if(/^\d{0,2}$/.test(value))setSuggestedDaysInput(value)}} onBlur={()=>setSuggestedDaysInput(String(targetCoverageDays))}/><p className="text-xs text-muted-foreground">Entre 1 y 90. Por defecto: 7 días.</p></Field></div>
    <div className="grid gap-4 rounded-xl border bg-muted/20 p-4 md:grid-cols-[minmax(0,1fr)_12rem]"><Field label="Cálculo del sugerido"><Select value={draft.restaurantWeekdayPlan?"restaurant":"general"} onValueChange={value=>{autoAppliedProducts.current.clear();patch({restaurantWeekdayPlan:value==="restaurant",planningStartDate:draft.planningStartDate||today(),suggestionsInitialized:true})}}><SelectTrigger><SelectValue/></SelectTrigger><SelectContent><SelectItem value="general">Rotación general</SelectItem>{business.data?.pointOfSaleMode==="RestaurantBar"&&<SelectItem value="restaurant">Restaurante · día comparable</SelectItem>}</SelectContent></Select><p className="text-xs text-muted-foreground">Restaurante compara cada viernes con viernes, sábado con sábado y así sucesivamente. Descuenta existencias de preparaciones e ingredientes antes de sugerir compras.</p></Field>{draft.restaurantWeekdayPlan&&<Field label="Primer día a cubrir"><Input type="date" value={draft.planningStartDate||today()} onChange={event=>{autoAppliedProducts.current.clear();patch({planningStartDate:event.target.value,suggestionsInitialized:true})}}/></Field>}</div>
    <div className="space-y-3 rounded-xl border p-4">
      <SupplierProductPicker ref={productSearchRef} supplierId={draft.supplierId||undefined} disabled={isAssociating}
        includeUnassociated={includeUnassociated} onIncludeUnassociatedChange={setIncludeUnassociated}
        onSelect={product => selectProduct(product, add)} />
      {isAssociating && <p role="status" className="text-sm text-muted-foreground">Agregando producto…</p>}
    </div>
    <div data-testid="purchase-order-lines" className="overflow-hidden rounded-xl border"><div className="flex flex-wrap items-center justify-between gap-3 border-b bg-muted/30 px-4 py-3"><p className="text-sm text-muted-foreground">El sugerido cubre {targetCoverageDays} días. Las preparaciones se muestran como producción; solo las materias primas se montan en la compra.</p><Button type="button" size="sm" variant="outline" disabled={suggestionsLoading||!Object.keys(suggestions).length} onClick={applyAllSuggestions}>Aplicar todos los sugeridos</Button></div><div className="overflow-x-auto"><table className="w-full min-w-[960px] table-fixed text-sm"><thead className="bg-muted/50"><tr><th className="p-3 text-left">Producto</th><th className="w-[9%] px-2 text-right" title="70 % de la rotación diaria de 30 días + 30 % de la rotación diaria de 90 días">Demanda diaria</th><th className="w-[11%] px-2 text-right">Stock + en camino</th><th className="w-[17%] px-2 text-center">Sugerido · {targetCoverageDays} días</th><th className="w-[9%]">Cantidad</th><th className="w-[11%]">Costo</th><th className="w-[10%]">Descuento</th><th className="w-[10%]">Total</th><th className="w-10"><span className="sr-only">Acciones</span></th></tr></thead><tbody>{draft.lines.map(line=>{const suggestion=suggestions[line.productId];return <tr className="border-t align-top" key={line.lineId}><td className="break-words p-3">{line.description}</td><td className="px-2 pt-4 text-right tabular-nums">{suggestion?suggestion.forecastDailyDemand.toLocaleString("es-CO",{maximumFractionDigits:2}):suggestionsLoading?"…":"0"}</td><td className="px-2 pt-4 text-right tabular-nums">{suggestion?<>{suggestion.currentStock.toLocaleString("es-CO")} + {suggestion.incomingQuantity.toLocaleString("es-CO")}</>:suggestionsLoading?"…":"0 + 0"}</td><td className="px-2 py-3 text-center">{suggestion?<><Button type="button" size="sm" variant="outline" onClick={()=>applySuggestion(line)} title={suggestion.isProduced ? "Se produce en inventario; no se compra" : "Aplicar la cantidad sugerida"} disabled={!!suggestion.isProduced || !!suggestion.restaurantWeekdayPlan && !suggestion.comparableDays}><b>{suggestion.isProduced ? `Producir ${(suggestion.suggestedProductionQuantity ?? 0).toLocaleString("es-CO",{maximumFractionDigits:6})}` : suggestion.suggestedQuantity.toLocaleString("es-CO",{maximumFractionDigits:6})}</b><span className="ml-1 text-xs text-muted-foreground">{suggestion.baseUnitName}</span></Button><details className="mt-1 text-left text-xs text-muted-foreground"><summary className="cursor-pointer text-center text-primary">Ver sugerido</summary><p className="mt-1">{suggestion.restaurantWeekdayPlan ? `Comparación por día de semana con ${suggestion.comparableDays ?? 0} fechas históricas comparables. Se descuentan existencias y preparaciones; las compras se redondean a empaques. Si falta historial de algún día, ajusta la cantidad manualmente. ${suggestion.isProduced ? "Esta receta se debe producir, no comprar." : ""}` : `Demanda proyectada con rotación de 30 días (${suggestion.rotation30Days.toLocaleString("es-CO")}) y 90 días (${suggestion.rotation90Days.toLocaleString("es-CO")}): ${suggestion.forecastDailyDemand.toLocaleString("es-CO",{maximumFractionDigits:2})} por día × ${targetCoverageDays} días, menos ${suggestion.currentStock.toLocaleString("es-CO")} en stock y ${suggestion.incomingQuantity.toLocaleString("es-CO")} en camino. Se redondea a empaques de ${suggestion.unitsPerPresentation.toLocaleString("es-CO")}.`}</p></details></>:<span className="text-xs text-muted-foreground">{suggestionsLoading?"Calculando…":"Sin datos"}</span>}</td><td className="p-2"><FormattedNumberInput ariaLabel={`Cantidad de ${line.description}`} maximumFractionDigits={6} value={line.presentationQuantity || ""}
      ref={element=>{if(element)quantityRefs.current.set(line.productId,element);else quantityRefs.current.delete(line.productId)}}
      onValueChange={value=>{
        autoAppliedProducts.current.add(line.productId);
        const presentationQuantity=value??0;
        patch({lines:draft.lines.map(x=>x.lineId===line.lineId?{...x,presentationQuantity,orderedQuantity:presentationQuantity*x.unitsPerPresentation}:x)});
      }}
      onKeyDown={event=>{if(event.key==="ArrowDown"){event.preventDefault();moveQuantity(line.productId,1)}else if(event.key==="ArrowUp"){event.preventDefault();moveQuantity(line.productId,-1)}else if(event.key==="Enter"){event.preventDefault();productSearchRef.current?.focus();productSearchRef.current?.select()}}}/>
      <PurchaseLineUnit baseUnitCode={line.baseUnitCode ?? suggestion?.baseUnitName}
        label={`Presentación de ${line.description}`} packageName={line.preferredPresentationName ?? line.presentationName}
        packageUnits={line.preferredUnitsPerPresentation ?? line.unitsPerPresentation} selectedUnits={line.unitsPerPresentation}
        onChange={(presentationName, unitsPerPresentation) => {
          autoAppliedProducts.current.add(line.productId);
          patch({ lines: draft.lines.map(item => item.lineId === line.lineId ? {
            ...item, presentationName, unitsPerPresentation, orderedQuantity: item.presentationQuantity * unitsPerPresentation,
          } : item) });
        }} /></td><td className="p-2"><FormattedNumberInput kind="currency" ariaLabel={`Costo unitario de ${line.description}`} value={line.unitCost} onValueChange={value=>patch({lines:draft.lines.map(x=>x.lineId===line.lineId?{...x,unitCost:value??0}:x)})}/></td><td className="p-2"><FormattedNumberInput kind="currency" ariaLabel={`Descuento de ${line.description}`} value={line.discountAmount} onValueChange={value=>patch({lines:draft.lines.map(x=>x.lineId===line.lineId?{...x,discountAmount:value??0}:x)})}/></td><td className="break-words p-3 text-right text-xs font-medium">{formatCurrency((line.orderedQuantity*line.unitCost-line.discountAmount)*(1+line.taxRate/100))}</td><td className="px-1"><Button type="button" size="icon" variant="ghost" className="size-8" aria-label={`Quitar ${line.description}`} title="Quitar producto" onClick={()=>{autoAppliedProducts.current.delete(line.productId);patch({lines:draft.lines.filter(x=>x.lineId!==line.lineId).map((x,i)=>({...x,lineNumber:i+1}))})}}><Trash2 className="size-4" /></Button></td></tr>})}</tbody></table></div>{!draft.lines.length&&<p className="p-8 text-center text-muted-foreground">Selecciona productos para construir la orden.</p>}</div>
    <div className="grid gap-4 md:grid-cols-[1fr_18rem]"><div className="space-y-3"><Textarea value={draft.notes} onChange={e=>patch({notes:e.target.value})} placeholder="Observaciones"/>{draft.confirmedNumber&&<div className="space-y-2"><Label htmlFor="purchase-order-amendment">Motivo de la edición</Label><Textarea id="purchase-order-amendment" maxLength={500} value={amendmentReason} onChange={event=>setAmendmentReason(event.target.value)}/></div>}</div><div className="rounded-xl bg-slate-950 p-5 text-white"><p className="text-sm text-slate-300">Total estimado</p><p className="mt-2 text-2xl font-semibold">{formatCurrency(total)}</p></div></div></div><DialogFooter className="border-t p-4 sm:justify-between">{!draft.confirmedNumber&&<Button type="button" variant="ghost" className="text-destructive" disabled={remove.isPending} onClick={()=>void discard()}><Trash2 className="mr-2 h-4 w-4"/>{draft.token?"Eliminar borrador":"Descartar captura"}</Button>}<div className="grid w-full gap-2 sm:flex sm:w-auto sm:justify-end"><Button variant="outline" onClick={onClose}>Cerrar</Button>{!draft.confirmedNumber&&<Button variant="secondary" onClick={()=>void persist()} disabled={isAssociating||save.isPending}>Guardar borrador</Button>}<Button onClick={()=>void finish()} disabled={isAssociating||confirm.isPending||!!draft.confirmedNumber&&!amendmentReason.trim()}>{draft.confirmedNumber?"Guardar cambios":"Confirmar orden"}</Button></div></DialogFooter></DialogContent></Dialog><SupplierChangeConfirmationDialog open={!!pendingSupplierChange} supplierName={pendingSupplierChange?.supplier?.displayName} productCount={draft.lines.length} documentName="orden" onCancel={()=>setPendingSupplierChange(undefined)} onConfirm={()=>pendingSupplierChange&&applySupplierChange(pendingSupplierChange.supplier)}/></>;
}

function OrderDetail({detail,canClose,canEdit,onEdit,onClose,onRefresh}:{detail:PurchaseOrderDetail;canClose:boolean;canEdit:boolean;onEdit:()=>void;onClose:()=>void;onRefresh:()=>Promise<void>}){const { formatDateTime } = useBusinessDates();const close=useClosePurchaseOrder();const [reason,setReason]=useState("");const closable=detail.status==="Open"||detail.status==="PartiallyReceived";return <Dialog open onOpenChange={v=>!v&&onClose()}><DialogContent className="max-w-6xl"><DialogHeader><DialogTitle>{detail.documentNumber??"Orden de compra"}</DialogTitle><DialogDescription>{detail.supplierName} · {detail.warehouseName} · {labels[detail.status]}</DialogDescription></DialogHeader><div className="overflow-x-auto"><table className="w-full min-w-[1000px] text-sm"><thead><tr><th className="text-left">Producto</th><th>Ordenado</th><th>Recibido</th><th>Pendiente</th><th>Rotación 30 d</th><th>Rotación 90 d</th><th>Stock</th><th>En camino</th></tr></thead><tbody>{detail.lines.map(l=><tr className="border-t" key={l.lineId}><td className="py-3">{l.description}<p className="text-xs text-muted-foreground">Actualizada {l.rotationCalculatedAt?formatDateTime(l.rotationCalculatedAt):"sin ventas proyectadas"}</p></td><td className="text-center">{l.orderedQuantity}</td><td className="text-center">{l.receivedQuantity}</td><td className="text-center font-semibold">{l.remainingQuantity}</td><td className="text-center">{l.rotation30Days}</td><td className="text-center">{l.rotation90Days}</td><td className="text-center">{l.currentStock}</td><td className="text-center">{l.incomingQuantity}</td></tr>)}</tbody></table></div>{canClose&&closable&&<div className="space-y-2"><Label>Motivo para cerrar el saldo pendiente</Label><Input value={reason} onChange={e=>setReason(e.target.value)} placeholder="Ej. el proveedor no despachará el faltante"/><Button variant="destructive" disabled={!reason.trim()||close.isPending} onClick={async()=>{try{await close.mutateAsync({id:detail.purchaseOrderId,reason,token:detail.concurrencyToken!});toast.success("Saldo pendiente cerrado");await onRefresh()}catch{toast.error("No se pudo cerrar la orden")}}}>Cerrar saldo pendiente</Button></div>}{canEdit&&detail.editBlockReason&&<p className="text-sm text-muted-foreground">{detail.editBlockReason}</p>}<DialogFooter><Button variant="outline" onClick={onClose}>Cerrar</Button>{canEdit&&detail.status==="Open"&&!detail.editBlockReason&&<Button onClick={onEdit}>Editar orden</Button>}</DialogFooter></DialogContent></Dialog>}
function Field({label,children}:{label:string;children:React.ReactNode}){return <div className="space-y-2"><Label>{label}</Label>{children}</div>}
function empty(localNow: string):Draft{return{id:crypto.randomUUID(),warehouseId:"",supplierId:"",orderedAt:localNow,expectedAt:`${addCalendarDays(localNow.slice(0,10),7)}${localNow.slice(10)}`,targetCoverageDays:7,notes:"",token:null,lines:[],suggestionsInitialized:false}}
function fromDetail(v:PurchaseOrderDetail):Draft{return{id:v.purchaseOrderId,costCenterId:v.costCenterId,warehouseId:v.warehouseId??"",supplierId:v.supplierId??"",orderedAt:v.orderedAt,expectedAt:v.expectedAt??"",targetCoverageDays:7,notes:v.notes??"",token:v.concurrencyToken,lines:v.lines.map(l=>({lineId:l.lineId,lineNumber:l.lineNumber,productId:l.productId,description:l.description,orderedQuantity:l.orderedQuantity,unitCost:l.unitCost,discountAmount:l.discountAmount,taxCode:l.taxCode,taxRate:l.taxRate,taxTreatment:l.taxTreatment,presentationName:l.presentationName,presentationQuantity:l.presentationQuantity,unitsPerPresentation:l.unitsPerPresentation,
  baseUnitCode:l.baseUnitCode,preferredPresentationName:l.unitsPerPresentation!==1?l.presentationName:l.preferredPresentationName,
  preferredUnitsPerPresentation:l.unitsPerPresentation!==1?l.unitsPerPresentation:l.preferredUnitsPerPresentation})),suggestionsInitialized:true}}
function withSuggestedQuantity(line: DraftLine, suggestion: PurchaseOrderSuggestion): DraftLine {
  const presentationQuantity = line.unitsPerPresentation === 1 ? suggestion.suggestedQuantity
    : line.unitsPerPresentation === suggestion.unitsPerPresentation ? suggestion.suggestedPresentationQuantity
    : Math.ceil(suggestion.suggestedQuantity / line.unitsPerPresentation);
  return { ...line, presentationQuantity, orderedQuantity: presentationQuantity * line.unitsPerPresentation };
}

function purchaseOrderError(error:unknown){return error instanceof Error?error.message:"Revisa proveedor, bodega, cantidades y numeración de órdenes."}
