"use client";

import { DocumentNumbers } from "@/components/documents/document-numbers";

import { useMemo, useState } from "react";
import type { ColumnDef, SortingState } from "@tanstack/react-table";
import { CalendarClock, Download, FileUp, FilePenLine, Files } from "lucide-react";
import { useReceivableDetail, useReceivables } from "@/hooks/use-receivables";
import { useAuthStore } from "@/stores/auth-store";
import { useBusinessContextStore } from "@/stores/business-context-store";
import { type ReceivableDetail, type ReceivableListItem, type ReceivableStatus } from "@/services/api/receivables";
import { DataTable } from "@/components/tables/data-table";
import { ServerSearchInput } from "@/components/tables/server-search-input";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { formatCurrency } from "@/lib/utils";
import { useBusinessDates } from "@/hooks/use-business-dates";
import { PortfolioTransactions } from "@/components/payments/portfolio-transactions";
import { PortfolioUnapplicationDialog, type PortfolioUnapplicationTarget } from "@/components/payments/portfolio-unapplication-dialog";
import { PortfolioPaymentWizard } from "@/components/payments/portfolio-payment-wizard";
import { useQueryClient } from "@tanstack/react-query";
import { PortfolioPaymentActions, PortfolioLedgerTabs, type PortfolioLedgerTab, type PartyRow } from "@/components/payments/portfolio-ledger-tabs";
import { PortfolioAdjustmentDialog } from "@/components/payments/portfolio-adjustment-dialog";
import { type PartyRoleSelection } from "@/components/parties/party-role-select";
import { DatePicker } from "@/components/ui/date-picker";
import { PagedEntitySelect, type PagedEntityOption } from "@/components/forms/paged-entity-select";
import { partiesApi, type PartySiteRoleOption } from "@/services/api/parties";
import { PreexistingReceivablesImport, downloadPreexistingReceivablesTemplate } from "@/components/payments/preexisting-receivables-import";
import { PortfolioReportDialog } from "@/components/payments/portfolio-report-dialog";

const statusLabels: Record<ReceivableStatus, string> = {
  Open: "Pendiente",
  PartiallyPaid: "Abono parcial",
  Paid: "Pagada",
  Cancelled: "Cancelada",
};
export default function ReceivablesPage() {
  const { formatDate, today } = useBusinessDates();
  const queryClient = useQueryClient();
  const businessId = useBusinessContextStore((state) => state.selectedBusinessId);
  const permissions = useAuthStore((state) => state.user?.permissions);
  const canReceive = permissions?.includes("receivables.payments.create") ?? false;
  const canImport = permissions?.includes("receivables.credit.manage") ?? false;
  const [page, setPage] = useState(1);
  const [pageSize, setPageSize] = useState(20);
  const [invoiceSorting, setInvoiceSorting] = useState<SortingState>([]);
  const [search, setSearch] = useState("");
  const [status, setStatus] = useState<ReceivableStatus | "all">("all");
  const [overdue, setOverdue] = useState(false);
  const [from, setFrom] = useState("");
  const [to, setTo] = useState("");
  const [activeTab, setActiveTab] = useState<PortfolioLedgerTab>("parties");
  const [customerId, setCustomerId] = useState<string>();
  const [partySiteId, setPartySiteId] = useState<string>();
  const [customerFilter, setCustomerFilter] = useState<PagedEntityOption | null>(null);
  const [paymentParty, setPaymentParty] = useState<PartyRoleSelection | null>(null);
  const [paymentPartySiteId, setPaymentPartySiteId] = useState<string>();
  const [selectedId, setSelectedId] = useState<string>();
  const [unapplicationTarget, setUnapplicationTarget] = useState<PortfolioUnapplicationTarget | null>(null);
  const [adjustmentOpen, setAdjustmentOpen] = useState(false);
  const [adjustmentObligationId, setAdjustmentObligationId] = useState<string | null>(null);
  const [importOpen, setImportOpen] = useState(false);
  const [voucherMode,setVoucherMode]=useState(false);
  const canVoucher = !!permissions?.includes("accounting.read") && permissions.includes("accounting.manual.create");
  const [portfolioPaymentOpen,setPortfolioPaymentOpen]=useState(false);
  const [reportOpen, setReportOpen] = useState(false);
  const [paymentTarget,setPaymentTarget]=useState<ReceivableDetail>();

  const query = useReceivables({
    page, pageSize, search: search.trim() || undefined,
    customerId,
    partySiteId,
    status: status === "all" ? undefined : status,
    overdue: overdue || undefined,
    from: from || undefined,
    to: to || undefined,
    sortBy: invoiceSorting[0]?.id,
    sortDirection: invoiceSorting[0] ? (invoiceSorting[0].desc ? "desc" : "asc") : undefined,
    enabled: activeTab === "invoices",
  });
  const detailQuery = useReceivableDetail(selectedId);
  const detail = detailQuery.data;

  const columns = useMemo<ColumnDef<ReceivableListItem>[]>(() => [
    { accessorKey: "documentNumber", header: "Documento", cell: ({ row }) => <div><DocumentNumbers internalNumber={row.original.documentNumber} fiscalNumber={row.original.fiscalNumber}/><p className="text-xs text-muted-foreground">{receivableCustomerLabel(row.original)}</p></div> },
    { accessorKey: "dueDate", header: "Vencimiento", cell: ({ row }) => <span className={row.original.isOverdue ? "font-semibold text-destructive" : ""}>{formatDate(row.original.dueDate)}</span> },
    { accessorKey: "originalAmount", header: "Valor original", cell: ({ row }) => formatCurrency(row.original.originalAmount, row.original.currencyCode,4) },
    { accessorKey: "outstandingAmount", header: "Saldo", cell: ({ row }) => <span className="font-semibold">{formatCurrency(row.original.outstandingAmount, row.original.currencyCode,4)}</span> },
    { accessorKey: "status", header: "Estado", cell: ({ row }) => <Badge variant={row.original.status === "Paid" ? "secondary" : row.original.isOverdue ? "destructive" : "outline"}>{row.original.isOverdue ? "Vencida" : statusLabels[row.original.status]}</Badge> },
  ], [formatDate]);

  const openPayment = (voucher: boolean) => {
    setVoucherMode(voucher);
    if (!detail?.customerId || detail.outstandingAmount <= 0) return;
    setPaymentTarget(detail); setPaymentPartySiteId(detail.partySiteId??undefined); setSelectedId(undefined); setPortfolioPaymentOpen(true);
  };
  const openPartyPayment = (item: PartyRow, voucher = false) => {
    setVoucherMode(voucher);
    if (!canReceive) return;
    setPaymentTarget(undefined);
    setPaymentParty({partyId:"",roleId:item.id,role:"Customer",displayName:item.name,identification:item.identification,supplierPurchaseEvidencePolicy:null,supplierDefaultPaymentDueDays:null,customerId:item.id,supplierId:null,sellerId:null,carrierId:null,employeeId:null,userId:null});
    setPaymentPartySiteId(item.partySiteId??undefined);
    setPortfolioPaymentOpen(true);
  };

  return <div className="space-y-6">
    <header className="flex flex-col justify-between gap-3 sm:flex-row sm:items-end"><div><h1 className="text-2xl font-semibold tracking-tight">Cuentas por cobrar</h1><p className="text-muted-foreground">Facturas financiadas, saldos de empleados, vencimientos y recaudos.</p></div><div className="ml-auto flex flex-wrap justify-end gap-2"><Button variant="outline" onClick={() => setReportOpen(true)}><Files className="mr-2 h-4 w-4"/>Reportes</Button><Button variant="outline" onClick={downloadPreexistingReceivablesTemplate}><Download className="mr-2 h-4 w-4"/>Descargar plantilla</Button>{canImport&&<Button variant="outline" onClick={()=>setImportOpen(true)}><FileUp className="mr-2 h-4 w-4"/>Importar cartera</Button>}{permissions?.includes("accounting.manual.create")&&<Button variant="outline" onClick={()=>{setAdjustmentObligationId(null);setAdjustmentOpen(true)}}><FilePenLine className="mr-2 h-4 w-4"/>Ajuste de cartera</Button>}{canReceive&&<PortfolioPaymentActions direction="receivable" canVoucher={canVoucher} onOpen={voucher=>{setVoucherMode(voucher);setPaymentTarget(undefined);setPaymentParty(null);setPaymentPartySiteId(undefined);setPortfolioPaymentOpen(true)}}/>}</div></header>
    <PortfolioLedgerTabs direction="receivable" value={activeTab} onValueChange={setActiveTab} search={search.trim()||undefined} partyId={customerId} partySiteId={partySiteId} status={status==="all"?undefined:status} overdue={overdue} from={from||undefined} to={to||undefined} onRefreshInvoices={()=>void query.refetch()} onPartyClick={openPartyPayment} canPay={canReceive} canVoucher={canVoucher} onInvoiceClick={setSelectedId} invoiceSummary={query.isError ? undefined : query.data} invoiceLoading={query.isFetching} filters={
    <details className="rounded-xl border bg-card p-4"><summary className="cursor-pointer font-medium">Filtros</summary><div className="mt-4 grid gap-3 md:grid-cols-2 lg:grid-cols-4">
      <PagedEntitySelect<PartySiteRoleOption> queryKey={["receivable-customer-site-options",businessId]} value={partySiteId??""} selectedOption={customerFilter} placeholder="Filtrar por cliente y sede" ariaLabel="Filtrar cliente y sede" loadPage={(term,page,pageSize)=>partiesApi.portfolioSiteOptions({role:"Customer",search:term||undefined,page,pageSize})} getOption={item=>({value:item.partySiteId,label:`${item.displayName} · ${item.siteName}`,description:item.identification})} onChange={(_,option,item)=>{if(!item)return;setCustomerId(item.roleId);setPartySiteId(item.partySiteId);setCustomerFilter(option);setPage(1)}} onClear={()=>{setCustomerId(undefined);setPartySiteId(undefined);setCustomerFilter(null);setPage(1)}}/>
      <ServerSearchInput value={search} onSearch={(value) => { setSearch(value); setPage(1); }} isSearching={query.isFetching} placeholder="Número de documento o identificación" />
      <Select value={status} onValueChange={(value) => { setStatus(value as ReceivableStatus | "all"); setPage(1); }}><SelectTrigger><SelectValue /></SelectTrigger><SelectContent><SelectItem value="all">Todos los estados</SelectItem><SelectItem value="Open">Pendientes</SelectItem><SelectItem value="PartiallyPaid">Abono parcial</SelectItem><SelectItem value="Paid">Pagadas</SelectItem><SelectItem value="Cancelled">Canceladas</SelectItem></SelectContent></Select>
      <Button variant={overdue ? "destructive" : "outline"} onClick={() => { setOverdue((value) => !value); setPage(1); }}><CalendarClock className="mr-2 h-4 w-4" /> Solo vencidas</Button>
      <label className="space-y-1 text-sm">Desde<DatePicker today={today()} value={from} max={to || undefined} onChange={value=>{setFrom(value);setPage(1)}} placeholder="Fecha inicial"/></label>
      <label className="space-y-1 text-sm">Hasta<DatePicker today={today()} value={to} min={from || undefined} onChange={value=>{setTo(value);setPage(1)}} placeholder="Fecha final"/></label>
      <div className="col-span-full flex justify-end"><Button variant="ghost" onClick={()=>{setSearch("");setStatus("all");setOverdue(false);setCustomerId(undefined);setPartySiteId(undefined);setCustomerFilter(null);setFrom("");setTo("");setPage(1)}}>Limpiar filtros</Button></div>
    </div></details>
    }>
      {query.isError ? <div className="rounded-xl border border-destructive/30 p-6 text-sm">No se pudo cargar la cartera. <Button variant="link" onClick={() => query.refetch()}>Reintentar</Button></div> : <><div className="mb-3 flex items-center justify-between">{customerId?<Badge variant="secondary">Cartera de la sede seleccionada</Badge>:<span/>}{customerId&&<Button size="sm" variant="ghost" onClick={()=>{setCustomerId(undefined);setPartySiteId(undefined);setCustomerFilter(null);setPage(1)}}>Ver todos</Button>}</div><DataTable columns={columns} data={query.data?.items ?? []} isLoading={query.isLoading} page={query.data?.page} pageSize={query.data?.pageSize} pageCount={query.data?.totalPages} totalItems={query.data?.totalCount} onPaginationChange={(nextPage, nextSize) => { setPage(nextPage); setPageSize(nextSize); }} onRowClick={(item) => setSelectedId(item.receivableId)} enableRowSelection={false} sorting={invoiceSorting} onSortingChange={updater => { setInvoiceSorting(current => (typeof updater === "function" ? updater(current) : updater).slice(0, 1)); setPage(1); }} /></>}
    </PortfolioLedgerTabs>

    <Dialog open={!!selectedId} onOpenChange={(open) => !open && setSelectedId(undefined)}><DialogContent className="max-h-[90dvh] overflow-y-auto sm:max-w-2xl"><DialogHeader><DialogTitle>{detail?<DocumentNumbers internalNumber={detail.documentNumber} fiscalNumber={detail.fiscalNumber}/>:"Detalle de cartera"}</DialogTitle><DialogDescription>{detail ? `${receivableCustomerLabel(detail)}${detail.customerIdentification ? ` · ${detail.customerIdentification}` : ""}` : "Cargando información..."}</DialogDescription></DialogHeader>{detailQuery.isLoading ? <p className="py-8 text-center text-muted-foreground">Cargando trazabilidad...</p> : detail ? <div className="space-y-5"><dl className="grid gap-3 rounded-xl border bg-muted/20 p-4 sm:grid-cols-3"><Metric label="Valor original" value={formatCurrency(detail.originalAmount, detail.currencyCode,4)} /><Metric label="Saldo actual" value={formatCurrency(detail.outstandingAmount, detail.currencyCode,4)} emphasized /><Metric label="Vence" value={formatDate(detail.dueDate)} /></dl>{detail.sourceNote && <p className="rounded-xl border bg-amber-50 p-3 text-sm"><strong>Observación del cierre:</strong> {detail.sourceNote}</p>}<PortfolioTransactions transactions={detail.transactions} currencyCode={detail.currencyCode} direction="receivable" onUnapply={canReceive && permissions?.includes("accounting.read") && permissions.includes("accounting.manual.create") ? transactionId => { setUnapplicationTarget({ subledgerKind: "Receivable", subledgerId: detail.receivableId, transactionId }); setSelectedId(undefined); } : undefined} /><DialogFooter><Button variant="outline" onClick={() => setSelectedId(undefined)}>Cerrar</Button>{permissions?.includes("accounting.manual.create") && <Button variant="outline" onClick={() => { setAdjustmentObligationId(detail.receivableId); setSelectedId(undefined); setAdjustmentOpen(true); }}>Ajuste de cartera</Button>}{detail.sourceDocumentType === "WorkSessionClosureReconciliation" && <p className="mr-auto text-xs text-muted-foreground">Cargo al empleado vinculado al cierre.</p>}{canReceive && !!detail.customerId && detail.outstandingAmount > 0 && <PortfolioPaymentActions direction="receivable" canVoucher={canVoucher} onOpen={openPayment}/>}</DialogFooter></div> : <p className="py-8 text-center text-destructive">No fue posible cargar la cuenta por cobrar.</p>}</DialogContent></Dialog>

    {businessId && <PortfolioAdjustmentDialog direction="Receivable" businessId={businessId} open={adjustmentOpen} obligationId={adjustmentObligationId} onClose={() => setAdjustmentOpen(false)} />}
    {businessId && unapplicationTarget && <PortfolioUnapplicationDialog businessId={businessId} target={unapplicationTarget} onClose={() => setUnapplicationTarget(null)} />}
    <PortfolioPaymentWizard voucherMode={voucherMode} direction="receivable" open={portfolioPaymentOpen} onOpenChange={open=>{setPortfolioPaymentOpen(open);if(!open){setPaymentTarget(undefined);setPaymentParty(null);setPaymentPartySiteId(undefined)}}} onCompleted={()=>{for(const key of ["receivables","receivable-customers","receivable-payments","receivable"]){void queryClient.invalidateQueries({queryKey:[key,businessId]});}}} initialInvoice={paymentTarget?{id:paymentTarget.receivableId,number:paymentTarget.documentNumber,dueDate:paymentTarget.dueDate,outstanding:paymentTarget.outstandingAmount,currency:paymentTarget.currencyCode,overdue:false}:null} initialPartySiteId={paymentPartySiteId} initialParty={paymentTarget?.customerId?{partyId:"",roleId:paymentTarget.customerId,role:"Customer",displayName:paymentTarget.customerName,identification:paymentTarget.customerIdentification,supplierPurchaseEvidencePolicy:null,supplierDefaultPaymentDueDays:null,customerId:paymentTarget.customerId,supplierId:null,sellerId:null,carrierId:null,employeeId:null,userId:null}:paymentParty}/>
    {businessId && <PreexistingReceivablesImport
      businessId={businessId}
      open={importOpen}
      onOpenChange={setImportOpen}
      onCompleted={() => setActiveTab("invoices")}
    />}
    {reportOpen && <PortfolioReportDialog direction="receivable" onClose={() => setReportOpen(false)}
      initialPartyId={customerId} initialPartySiteId={partySiteId} initialPartyLabel={customerFilter?.label}
      initialFrom={from} initialTo={to} initialStatus={status === "all" ? undefined : status}
      initialOverdue={overdue} initialSearch={search.trim()} />}
  </div>;
}

function Metric({ label, value, emphasized = false }: { label: string; value: string; emphasized?: boolean }) {
  return <div><dt className="text-xs text-muted-foreground">{label}</dt><dd className={emphasized ? "mt-1 text-lg font-semibold" : "mt-1 font-medium"}>{value}</dd></div>;
}
function receivableCustomerLabel(value: Pick<ReceivableListItem, "customerName" | "partySiteName">) {
  return value.partySiteName ? `${value.customerName} · ${value.partySiteName}` : value.customerName;
}
