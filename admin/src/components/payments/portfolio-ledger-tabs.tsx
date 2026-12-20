"use client";

import { useQuery, useQueryClient } from "@tanstack/react-query";
import { useState, type ReactNode } from "react";
import { ArrowDown, ArrowUp, ArrowUpDown, FileText, RefreshCw, Wallet } from "lucide-react";
import { AccountingDocumentDialog } from "@/components/accounting/accounting-document-dialog";
import { PortfolioPaymentCorrectionDialog, type PaymentCorrectionTarget } from "@/components/payments/portfolio-payment-correction-dialog";
import { useRouter } from "next/navigation";
import { ReceiptAllocationEditor } from "@/components/payments/receipt-allocation-editor";
import { Button } from "@/components/ui/button";
import { Card, CardContent } from "@/components/ui/card";
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { payablesApi } from "@/services/api/payables";
import { receivablesApi } from "@/services/api/receivables";
import type { ReceivableStatus } from "@/services/api/receivables";
import type { PayableStatus } from "@/services/api/payables";
import { formatCurrency } from "@/lib/utils";
import { useBusinessDates } from "@/hooks/use-business-dates";
import { useBusinessContextStore } from "@/stores/business-context-store";
import { useAuthStore } from "@/stores/auth-store";
import { DocumentNumbers } from "@/components/documents/document-numbers";
import { usePosReferenceOptions } from "@/app/(pos)/pos/use-pos-reference-options";
import { referenceOptionsApi } from "@/services/api/reference-options";

const onlineCatalogClient = { mode: "online" as const, referenceOptions: referenceOptionsApi.list };

export type PortfolioLedgerTab = "parties" | "invoices" | "payments";
export type PartyRow={id:string;name:string;identification:string;partySiteId?:string|null;partySiteName?:string|null;invoiceCount:number;originalAmount:number;paidAmount:number;outstandingAmount:number;overdueAmount:number;supplierCreditAmount:number;currencyCode:string};
type PaymentRow={paymentId:string;sourceDocumentId?:string;sourceDocumentType?:string;paidAt:string;partyName:string|null;documentNumber:string;status:string;appliedDocumentCount:number;payments:Array<{methodCode:string}>;applications:Array<{invoiceId:string;documentNumber:string;amount:number;internalDocumentNumber?:string|null;fiscalNumber?:string|null}>;totalAmount:number;currencyCode:string;netAppliedAmount?:number|null;allocationCorrectionId?:string|null};
type Page<T>={items:T[];page:number;pageSize:number;totalCount:number;totalPages:number;totalOutstanding?:number;totalOverdue?:number;totalInvoiceCount?:number;totalSupplierCredit?:number;currencyTotals?:Array<{currencyCode:string;outstandingAmount:number;overdueAmount:number}>};
type LedgerSort = { by: string; direction: "asc" | "desc" };

export function PortfolioLedgerTabs({
  direction,
  value,
  onValueChange,
  search,
  partyId,
  partySiteId,
  status,
  overdue,
  from,
  to,
  onRefreshInvoices,
  onPartyClick,
  canPay, canVoucher,
  onInvoiceClick,
  invoiceSummary,
  invoiceLoading = false,
  filters,
  children,
}: {
  direction: "receivable" | "payable";
  value: PortfolioLedgerTab;
  onValueChange: (value: PortfolioLedgerTab) => void;
  search?: string;
  partyId?: string;
  partySiteId?: string;
  status?: ReceivableStatus | PayableStatus;
  overdue?: boolean;
  from?: string;
  to?: string;
  onRefreshInvoices: () => void;
  onPartyClick: (party: PartyRow, voucher?: boolean) => void;
  canPay: boolean; canVoucher: boolean;
  onInvoiceClick: (invoiceId: string) => void;
  invoiceSummary?: { totalCount: number; totalOutstanding: number; totalOverdue: number;
    currencyTotals?: Array<{ currencyCode: string; outstandingAmount: number; overdueAmount: number }> };
  invoiceLoading?: boolean;
  filters: ReactNode;
  children: ReactNode;
}) {
  const { formatDate, timeZone } = useBusinessDates();
  const router = useRouter();
  const queryClient=useQueryClient();
  const businessId=useBusinessContextStore(state=>state.selectedBusinessId);
  const canViewVoucher=useAuthStore(state=>state.user?.permissions.includes("accounting.read")??false);
  const canCorrect=useAuthStore(state=>{
    const permissions=state.user?.permissions??[];
    return permissions.includes("accounting.read")&&permissions.includes("accounting.manual.create")&&permissions.includes("accounting.manual.send")&&
      permissions.includes(direction==="receivable"?"receivables.payments.create":"payables.payments.create");
  });
  const canReallocate=useAuthStore(state=>{
    const permissions=state.user?.permissions??[];
    return direction==="receivable" && ["accounting.read","accounting.manual.correct-journal","accounting.manual.send",
      "receivables.payments.create"].every(permission=>permissions.includes(permission));
  });
  const paymentMethods=usePosReferenceOptions(onlineCatalogClient,"payment-method",value==="payments");
  const paymentLabels=new Map((paymentMethods.data??[]).map(method=>[method.code,method.label]));
  const [selectedPaymentId,setSelectedPaymentId]=useState<string>();
  const [correction,setCorrection]=useState<PaymentCorrectionTarget>();
  const [reallocation,setReallocation]=useState<PaymentRow>();
  const [partySort,setPartySort]=useState<LedgerSort>({by:"name",direction:"asc"});
  const [paymentSort,setPaymentSort]=useState<LedgerSort>({by:"paidAt",direction:"desc"});
  const toggleSort=(current:LedgerSort,setSort:(next:LedgerSort)=>void,by:string)=>
    setSort({by,direction:current.by===by&&current.direction==="asc"?"desc":"asc"});
  const pageKey=JSON.stringify([direction,search,partyId,partySiteId,status,overdue,from,to,value,partySort,paymentSort,timeZone]);
  const [pagination,setPagination]=useState({key:pageKey,page:1});
  const page=pagination.key===pageKey?pagination.page:1;
  const setPage=(next:number)=>setPagination({key:pageKey,page:next});
  const partiesKey = [direction === "receivable" ? "receivable-customers" : "payable-suppliers",businessId,timeZone];
  const loadParties = async (requestedPage: number) => {
      const filters = { page: requestedPage, pageSize: 20, search, status, overdue: overdue || undefined, from, to, sortBy:partySort.by, sortDirection:partySort.direction };
      if(direction === "receivable") { const result=await receivablesApi.customerPortfolio({...filters,customerId:partyId,partySiteId}); return {...result,items:result.items.map(item=>({id:item.customerId,name:item.customerName,identification:item.identification,partySiteId:item.partySiteId,partySiteName:item.partySiteName,invoiceCount:item.invoiceCount,originalAmount:item.originalAmount,paidAmount:item.paidAmount,outstandingAmount:item.outstandingAmount,overdueAmount:item.overdueAmount,supplierCreditAmount:0,currencyCode:"COP"}))}; }
      const result=await payablesApi.supplierPortfolio({...filters,supplierId:partyId,partySiteId}); return {...result,items:result.items.map(item=>({id:item.supplierId,name:item.supplierName,identification:item.identification,partySiteId:item.partySiteId,partySiteName:item.partySiteName,invoiceCount:item.invoiceCount,originalAmount:item.originalAmount,paidAmount:item.paidAmount,outstandingAmount:item.outstandingAmount,overdueAmount:item.overdueAmount,supplierCreditAmount:item.supplierCreditAmount,currencyCode:item.currencyCode}))};
  };
  const partyPage = value === "parties" ? page : 1;
  const parties = useQuery<Page<PartyRow>>({
    queryKey: [...partiesKey, partyPage, search, partyId, partySiteId, status, overdue, from, to, partySort],
    queryFn: () => loadParties(partyPage),
    enabled: !!businessId && value === "parties",
    staleTime: 5 * 60 * 1000,
  });
  const paymentsKey = [direction === "receivable" ? "receivable-payments" : "payable-payments",businessId,
    page, search, partyId, partySiteId, status, overdue, from, to, paymentSort, timeZone] as const;
  const payments = useQuery<Page<PaymentRow>>({
    queryKey: paymentsKey,
    queryFn: async () => {
      const filters = { page, pageSize: 20, search, status, overdue: overdue || undefined, from, to, sortBy:paymentSort.by, sortDirection:paymentSort.direction };
      if(direction === "receivable") {
        const result=await receivablesApi.payments({...filters,customerId:partyId,partySiteId});
        return {...result,items:result.items.map(item=>({...item,partyName:item.customerName,
          applications:item.applications.map(application=>({...application,invoiceId:application.receivableId}))}))};
      }
      const result=await payablesApi.payments({...filters,supplierId:partyId,partySiteId});
      return {...result,items:result.items.map(item=>({...item,partyName:item.supplierName,
        applications:item.applications.map(application=>({...application,invoiceId:application.payableId}))}))};
    },
    enabled: !!businessId && value === "payments",
    staleTime: 0,
    gcTime: 0,
  });

  const partyItems = parties.data?.items ?? [];
  // Invoice totals belong to its already filtered page response. A hidden
  // party directory must neither fetch nor reinterpret an invoice-number filter.
  const summary = value === "invoices"
    ? invoiceSummary && { ...invoiceSummary, totalInvoiceCount: invoiceSummary.totalCount, totalSupplierCredit: undefined }
    : parties.isError ? undefined : parties.data;
  const currencyTotals=direction==="payable"?summary?.currencyTotals:undefined;
  const paymentItems = payments.data?.items ?? [];
  const current = value === "parties" ? parties.data : payments.data;
  const loading = value === "parties" ? parties.isLoading : payments.isLoading;
  const failed = value === "parties" ? parties.isError : payments.isError;

  if (reallocation && businessId) return <ReceiptAllocationEditor businessId={businessId}
      paymentId={reallocation.paymentId} documentNumber={reallocation.documentNumber}
      onClose={()=>setReallocation(undefined)} onCorrected={documentId=>{
        queryClient.setQueryData<Page<PaymentRow>>(paymentsKey, current => current && {
          ...current,
          items: current.items.map(item => item.paymentId === reallocation.paymentId
            ? { ...item, allocationCorrectionId: documentId } : item),
        });

        for (const key of ["receivables", "receivable-customers", "receivable"]) {
          void queryClient.invalidateQueries({queryKey:[key,businessId],refetchType:"none"});
        }
      }}/>;

  return <Tabs value={value} onValueChange={next => onValueChange(next as PortfolioLedgerTab)} className="space-y-4">
    {value !== "payments" && <section className={`grid gap-3 ${direction === "payable" && value === "parties" ? "md:grid-cols-4" : "md:grid-cols-3"}`} aria-label="Resumen de cartera" aria-busy={value === "invoices" ? invoiceLoading : parties.isLoading}>
      <Card><CardContent className="p-5"><p className="text-xs font-medium uppercase text-muted-foreground">Saldo pendiente</p>{currencyTotals?.length?currencyTotals.map(item=><p key={item.currencyCode} className="mt-1 text-xl font-semibold">{item.currencyCode} {formatCurrency(item.outstandingAmount,item.currencyCode,4)}</p>):<p className="mt-1 text-2xl font-semibold">{summary?.totalOutstanding == null ? "—" : formatCurrency(summary.totalOutstanding,"COP",4)}</p>}</CardContent></Card>
      <Card><CardContent className="p-5"><p className="text-xs font-medium uppercase text-muted-foreground">Saldo vencido</p>{currencyTotals?.length?currencyTotals.map(item=><p key={item.currencyCode} className="mt-1 text-xl font-semibold text-destructive">{item.currencyCode} {formatCurrency(item.overdueAmount,item.currencyCode,4)}</p>):<p className="mt-1 text-2xl font-semibold text-destructive">{summary?.totalOverdue == null ? "—" : formatCurrency(summary.totalOverdue,"COP",4)}</p>}</CardContent></Card>
      <Card><CardContent className="p-5"><p className="text-xs font-medium uppercase text-muted-foreground">{value === "parties" ? "Facturas con saldo" : direction === "receivable" ? "Facturas encontradas" : "Obligaciones encontradas"}</p><p className="mt-1 text-2xl font-semibold">{summary?.totalInvoiceCount ?? "—"}</p></CardContent></Card>
      {direction === "payable" && value === "parties" && <Card><CardContent className="p-5"><p className="text-xs font-medium uppercase text-muted-foreground">Saldo a favor con proveedores</p><p className="mt-1 text-2xl font-semibold">{summary?.totalSupplierCredit == null ? "—" : formatCurrency(summary.totalSupplierCredit,"COP",4)}</p></CardContent></Card>}
    </section>}
    {filters}
    <TabsList className="grid h-auto w-full grid-cols-3">
      <TabsTrigger value="parties">{direction === "receivable" ? "Clientes" : "Proveedores"}</TabsTrigger>
      <TabsTrigger value="invoices">Facturas</TabsTrigger>
      <TabsTrigger value="payments">{direction === "receivable" ? "Recaudos" : "Pagos"}</TabsTrigger>
    </TabsList>
    <div className="flex justify-end"><Button type="button" variant="outline" size="sm" disabled={value === "parties" ? parties.isFetching : value === "payments" ? payments.isFetching : invoiceLoading} onClick={() => { if (value === "invoices") onRefreshInvoices(); else void (value === "parties" ? parties.refetch() : payments.refetch()); }}><RefreshCw className="mr-2 h-4 w-4"/>Actualizar</Button></div>
    <TabsContent value="invoices" className="mt-0">{children}</TabsContent>
    <TabsContent value="parties" className="mt-0">
      <LedgerTable loading={loading} failed={failed} isEmpty={partyItems.length === 0} empty="No hay terceros con cartera para estos filtros.">
        <thead className="bg-muted/40 text-left text-xs uppercase tracking-wide text-muted-foreground"><tr>
          {[["name",direction === "receivable" ? "Cliente" : "Proveedor"],["invoiceCount","Facturas con saldo"],["originalAmount","Valor original"],["paidAmount","Pagado"],["outstandingAmount","Saldo"],["overdueAmount","Vencido"],...(direction === "payable" ? [["supplierCreditAmount","A favor"]] : [])].map(([by,label])=><SortableLedgerHeader key={by} by={by} label={label} sort={partySort} onClick={()=>toggleSort(partySort,setPartySort,by)}/>)}{canPay && <th className="px-3 text-right">Acciones</th>}</tr></thead>
        <tbody>{partyItems.map(item => <tr key={`${item.id}-${item.partySiteId??"none"}-${item.currencyCode}`} className="cursor-pointer border-t hover:bg-muted/40" onClick={() => onPartyClick(item)}><td className="p-3"><b>{item.name}</b><p className="text-xs text-muted-foreground">{item.identification}{item.partySiteName?` · ${item.partySiteName}`:""}{direction==="payable"?` · ${item.currencyCode}`:""}</p></td><td>{item.invoiceCount}</td><td>{formatCurrency(item.originalAmount,item.currencyCode,4)}</td><td>{formatCurrency(item.paidAmount,item.currencyCode,4)}</td><td className="font-semibold">{formatCurrency(item.outstandingAmount,item.currencyCode,4)}</td><td className="pr-3 text-destructive">{formatCurrency(item.overdueAmount,item.currencyCode,4)}</td>{direction === "payable" && <td className="pr-3 font-semibold">{formatCurrency(item.supplierCreditAmount,"COP",4)}</td>}
          {canPay && <td className="p-2">{item.outstandingAmount > 0 && <PortfolioPaymentActions compact direction={direction}
            canVoucher={canVoucher} onOpen={voucher=>onPartyClick(item,voucher)} />}</td>}</tr>)}</tbody>
      </LedgerTable>
      <Pager page={current?.page ?? page} pages={current?.totalPages ?? 0} total={current?.totalCount ?? 0} onPage={setPage}/>
    </TabsContent>
    <TabsContent value="payments" className="mt-0">
      {paymentMethods.isError&&<div role="alert" className="mb-3 flex items-center justify-between gap-3 rounded-xl border border-destructive/30 p-3 text-sm text-destructive"><span>No fue posible cargar los nombres de los medios de pago. Se muestran sus códigos.</span><Button type="button" variant="outline" size="sm" disabled={paymentMethods.isFetching} onClick={()=>void paymentMethods.refetch()}>Reintentar medios</Button></div>}
      <LedgerTable loading={loading} failed={failed} isEmpty={paymentItems.length === 0} empty={`No hay ${direction === "receivable" ? "recaudos" : "pagos"} para estos filtros.`}>
        <thead className="bg-muted/40 text-left text-xs uppercase tracking-wide text-muted-foreground"><tr>
          {[["paidAt","Fecha"],["partyName",direction === "receivable" ? "Cliente" : "Proveedor"],["documentNumber","Comprobante"]].map(([by,label])=><SortableLedgerHeader key={by} by={by} label={label} sort={paymentSort} onClick={()=>toggleSort(paymentSort,setPaymentSort,by)}/>)}
          <th>Facturas</th><th>Medios</th><th>Estado del pago</th><SortableLedgerHeader by="totalAmount" label="Total" sort={paymentSort} onClick={()=>toggleSort(paymentSort,setPaymentSort,"totalAmount")}/>{(canCorrect||canReallocate)&&<th>Corrección</th>}</tr></thead>
        <tbody>{paymentItems.map(item => <tr key={item.paymentId} className="border-t"><td className="p-3">{formatDate(item.paidAt)}</td><td>{item.partyName ?? "—"}</td><td className="py-2"><span className="block font-mono text-xs">{item.documentNumber}</span>{canViewVoucher&&<Button type="button" variant="ghost" size="sm" className="mt-1 -ml-2" onClick={()=>setSelectedPaymentId(item.sourceDocumentId??item.paymentId)}><FileText className="mr-1 h-4 w-4"/>Ver e imprimir</Button>}</td><td><details><summary className="cursor-pointer">{item.appliedDocumentCount} factura{item.appliedDocumentCount===1?"":"s"}</summary><div className="mt-2 space-y-1">{item.applications.map(application=><div key={application.invoiceId} className="flex items-center justify-between gap-3"><button type="button" className="text-primary underline-offset-4 hover:underline" onClick={()=>onInvoiceClick(application.invoiceId)}><DocumentNumbers internalNumber={application.internalDocumentNumber??application.documentNumber} fiscalNumber={application.fiscalNumber}/>{application.internalDocumentNumber&&application.internalDocumentNumber!==application.documentNumber&&<span className="mt-1 block text-xs text-muted-foreground">Referencia: {application.documentNumber}</span>}</button><span>{formatCurrency(application.amount,item.currencyCode,4)}</span></div>)}</div></details></td><td>{item.payments.map(payment => paymentLabels.get(payment.methodCode)??payment.methodCode).join(" + ")}</td><td className="px-3 py-2">{item.status==="Processed"?paymentGrossApplied(item)>0&&item.netAppliedAmount===0?<span className="font-medium text-amber-800">Aplicación revertida</span>:item.netAppliedAmount!=null&&item.netAppliedAmount<paymentGrossApplied(item)?<span className="font-medium text-amber-800">Aplicación corregida parcialmente</span>:<span className="font-medium text-emerald-700">Aplicado</span>:item.status==="Accepted"?<span className="font-medium text-amber-800">Pendiente de aplicar · abono no aplicado</span>:<span>Estado sin confirmar</span>}</td><td className="pr-3 text-right font-semibold">{formatCurrency(item.totalAmount, item.currencyCode,4)}</td>{(canCorrect||canReallocate)&&<td className="min-w-40 p-2">
          {item.allocationCorrectionId ? <Button type="button" variant="ghost" size="sm"
            onClick={()=>setSelectedPaymentId(item.allocationCorrectionId ?? undefined)}>Ver corrección</Button> :
            item.status==="Processed"&&paymentGrossApplied(item)>0&&item.netAppliedAmount===paymentGrossApplied(item)&&
            <div className="flex flex-col items-start gap-1">
              {canReallocate&&<Button type="button" variant="outline" size="sm"
                onClick={() => {
                  if (item.sourceDocumentType === "ManualAccountingVoucher" && item.sourceDocumentId) {
                    router.push(`/dashboard/cash-receipts?document=${encodeURIComponent(item.sourceDocumentId)}&editReceipt=1`);
                  } else setReallocation(item);
                }}>Editar recibo</Button>}
              {canCorrect&&<Button type="button" variant="outline" size="sm"
                onClick={()=>setCorrection({paymentId:item.paymentId,documentNumber:item.documentNumber,direction})}>
                {direction==="receivable"?"Anular recaudo":"Anular pago"}
              </Button>}
            </div>}
        </td>}</tr>)}</tbody>
      </LedgerTable>
      <Pager page={current?.page ?? page} pages={current?.totalPages ?? 0} total={current?.totalCount ?? 0} onPage={setPage}/>
    </TabsContent>
    {selectedPaymentId&&<AccountingDocumentDialog documentId={selectedPaymentId} hasFiscalDocument={false}
      sourceLabel={direction==="receivable"?"Recaudo de cartera":"Pago a proveedor"}
      onClose={()=>setSelectedPaymentId(undefined)}/>}
    {correction&&businessId&&<PortfolioPaymentCorrectionDialog businessId={businessId} target={correction}
      onClose={()=>setCorrection(undefined)} onCorrected={()=>void payments.refetch()}/>}
  </Tabs>;
}

function paymentGrossApplied(item: PaymentRow) {
  return Math.round(item.applications.reduce((total, application) => total + application.amount, 0) * 10_000) / 10_000;
}

function LedgerTable({loading,failed,isEmpty,empty,children}:{loading:boolean;failed:boolean;isEmpty:boolean;empty:string;children:ReactNode}) {
  if (loading) return <div className="rounded-xl border p-10 text-center text-sm text-muted-foreground">Cargando información…</div>;
  if (failed) return <div className="rounded-xl border border-destructive/30 p-6 text-sm text-destructive">No fue posible cargar la información.</div>;
  return <div className="overflow-x-auto rounded-xl border bg-card"><table className="w-full min-w-[760px] text-sm">{children}</table>{isEmpty && <p className="border-t p-8 text-center text-sm text-muted-foreground">{empty}</p>}</div>;
}

function Pager({page,pages,total,onPage}:{page:number;pages:number;total:number;onPage:(page:number)=>void}) {
  return <div className="mt-3 flex items-center justify-between text-sm text-muted-foreground"><span>{total} registro{total === 1 ? "" : "s"}</span><div className="flex items-center gap-2"><Button variant="outline" size="sm" disabled={page <= 1} onClick={() => onPage(page - 1)}>Anterior</Button><span>{pages ? `${page} de ${pages}` : "0 páginas"}</span><Button variant="outline" size="sm" disabled={page >= pages} onClick={() => onPage(page + 1)}>Siguiente</Button></div></div>;
}



function SortableLedgerHeader({by,label,sort,onClick}:{by:string;label:string;sort:LedgerSort;onClick:()=>void}) {
  const Icon=sort.by===by?(sort.direction==="asc"?ArrowUp:ArrowDown):ArrowUpDown;
  return <th className="p-3" aria-sort={sort.by===by?(sort.direction==="asc"?"ascending":"descending"):"none"}><button type="button" className="inline-flex items-center gap-1 whitespace-nowrap font-medium hover:text-foreground" onClick={onClick} aria-label={`Ordenar ${label}`}>{label}<Icon className="h-3.5 w-3.5"/></button></th>;
}


export function PortfolioPaymentActions({direction, compact = false, canVoucher, onOpen}: {
  direction: "receivable" | "payable"; compact?: boolean; canVoucher: boolean; onOpen: (voucher: boolean) => void;
}) {
  const receive = direction === "receivable";
  const direct = receive ? "Registrar abono" : "Registrar pago";
  const voucher = receive ? "Recibo de caja" : "Comprobante de egreso";
  return <div className={compact ? "flex w-max items-center gap-1 ml-auto" : "flex flex-wrap items-center justify-end gap-2"}>
    <Button type="button" variant={compact ? "outline" : "default"} size={compact ? "icon" : "default"}
      title={direct} aria-label={direct} onClick={event => {event.stopPropagation(); onOpen(false);}}>
      <Wallet className="h-4 w-4" />{!compact && direct}
    </Button>
    {canVoucher && <Button type="button" variant="outline" size={compact ? "icon" : "default"}
      title={voucher} aria-label={voucher} onClick={event => {event.stopPropagation(); onOpen(true);}}>
      <FileText className="h-4 w-4" />{!compact && voucher}
    </Button>}
  </div>;
}
