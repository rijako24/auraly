"use client";

import { DocumentNumbers } from "@/components/documents/document-numbers";

import { useMemo, useState } from "react";
import { useRouter } from "next/navigation";
import type { ColumnDef, SortingState } from "@tanstack/react-table";
import { CalendarClock, FilePenLine, Files } from "lucide-react";
import { usePayableDetail, usePayables } from "@/hooks/use-payables";
import { useAuthStore } from "@/stores/auth-store";
import { useBusinessContextStore } from "@/stores/business-context-store";
import { type PayableDetail, type PayableListItem, type PayableStatus } from "@/services/api/payables";
import { payablesApi } from "@/services/api/payables";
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
import { partiesApi, type PartySiteRoleOption } from "@/services/api/parties";
import { DatePicker } from "@/components/ui/date-picker";
import { PagedEntitySelect, type PagedEntityOption } from "@/components/forms/paged-entity-select";
import { PortfolioReportDialog } from "@/components/payments/portfolio-report-dialog";

const statusLabels: Record<PayableStatus, string> = {
  Open: "Pendiente",
  PartiallyPaid: "Pago parcial",
  Paid: "Pagada",
  Cancelled: "Cancelada",
};
const allConceptOptions = [{ value: "all", label: "Todos los conceptos" }];
const conceptOption = (item: { conceptId: string; name: string }) => ({ value: item.conceptId, label: item.name });

export default function PayablesPage() {
  const { formatDate, today } = useBusinessDates();
  const router = useRouter();
  const queryClient = useQueryClient();
  const businessId = useBusinessContextStore(state=>state.selectedBusinessId);
  const permissions = useAuthStore((state) => state.user?.permissions);
  const canPay = permissions?.includes("payables.payments.create") ?? false;
  const [page, setPage] = useState(1);
  const [pageSize, setPageSize] = useState(20);
  const [invoiceSorting, setInvoiceSorting] = useState<SortingState>([]);
  const [search, setSearch] = useState("");
  const [status, setStatus] = useState<PayableStatus | "all">("all");
  const [conceptId, setConceptId] = useState("all");
  const [selectedConcept, setSelectedConcept] = useState<PagedEntityOption | null>(null);
  const [overdue, setOverdue] = useState(false);
  const [from, setFrom] = useState("");
  const [to, setTo] = useState("");
  const [activeTab, setActiveTab] = useState<PortfolioLedgerTab>("parties");
  const [supplierId, setSupplierId] = useState<string>();
  const [partySiteId, setPartySiteId] = useState<string>();
  const [supplierFilter, setSupplierFilter] = useState<PagedEntityOption | null>(null);
  const [paymentParty, setPaymentParty] = useState<PartyRoleSelection | null>(null);
  const [paymentPartySiteId, setPaymentPartySiteId] = useState<string>();
  const [paymentPartySiteName, setPaymentPartySiteName] = useState<string>();
  const [selectedId, setSelectedId] = useState<string>();
  const [unapplicationTarget, setUnapplicationTarget] = useState<PortfolioUnapplicationTarget | null>(null);
  const [adjustmentOpen, setAdjustmentOpen] = useState(false);
  const [adjustmentObligationId, setAdjustmentObligationId] = useState<string | null>(null);
  const [voucherMode,setVoucherMode]=useState(false);
  const canVoucher = !!permissions?.includes("accounting.read") && permissions.includes("accounting.manual.create");
  const [portfolioPaymentOpen,setPortfolioPaymentOpen]=useState(false);
  const [reportOpen, setReportOpen] = useState(false);
  const [paymentTarget,setPaymentTarget]=useState<PayableDetail>();

  const query = usePayables({
    page, pageSize,
    search: search.trim() || undefined,
    supplierId,
    partySiteId,
    conceptId: conceptId === "all" ? undefined : conceptId,
    status: status === "all" ? undefined : status,
    overdue: overdue || undefined,
    from: from || undefined,
    to: to || undefined,
    sortBy: invoiceSorting[0]?.id,
    sortDirection: invoiceSorting[0] ? (invoiceSorting[0].desc ? "desc" : "asc") : undefined,
    enabled: activeTab === "invoices",
  });
  const detailQuery = usePayableDetail(selectedId);
  const detail = detailQuery.data;

  const columns = useMemo<ColumnDef<PayableListItem>[]>(() => [
    {
      accessorKey: "documentNumber",
      header: "Documento",
      cell: ({ row }) => (
        <div>
          <DocumentNumbers internalNumber={row.original.internalDocumentNumber??row.original.documentNumber} fiscalNumber={row.original.fiscalNumber}/>{row.original.internalDocumentNumber&&row.original.internalDocumentNumber!==row.original.documentNumber&&<p className="text-xs text-muted-foreground">Factura del proveedor: {row.original.documentNumber}</p>}
          <p className="text-xs text-muted-foreground">{row.original.supplierName}{row.original.partySiteName ? ` · ${row.original.partySiteName}` : ""}</p>
          {row.original.expenseConceptName && <p className="text-xs text-muted-foreground">{row.original.expenseConceptName}</p>}
        </div>
      ),
    },
    {
      accessorKey: "dueDate",
      header: "Vencimiento",
      cell: ({ row }) => (
        <span className={row.original.isOverdue ? "font-semibold text-destructive" : ""}>
          {formatDate(row.original.dueDate)}
        </span>
      ),
    },
    {
      accessorKey: "originalAmount",
      header: "Valor original",
      cell: ({ row }) => formatCurrency(row.original.originalAmount, row.original.currencyCode,4),
    },
    {
      accessorKey: "outstandingAmount",
      header: "Saldo",
      cell: ({ row }) => (
        <span className="font-semibold">
          {formatCurrency(row.original.outstandingAmount, row.original.currencyCode,4)}
        </span>
      ),
    },
    {
      accessorKey: "status",
      header: "Estado",
      cell: ({ row }) => (
        <Badge variant={row.original.status === "Paid" ? "secondary" : row.original.isOverdue ? "destructive" : "outline"}>
          {row.original.isOverdue ? "Vencida" : statusLabels[row.original.status]}
        </Badge>
      ),
    },
  ], [formatDate]);

  const openPayment = (voucher: boolean) => {
    setVoucherMode(voucher);
    if (!detail || detail.outstandingAmount <= 0) return;
    setPaymentTarget(detail); setPaymentPartySiteId(detail.partySiteId??undefined); setPaymentPartySiteName(detail.partySiteName??undefined); setSelectedId(undefined); setPortfolioPaymentOpen(true);
  };
  const openPartyPayment = (item: PartyRow, voucher = false) => {
    setVoucherMode(voucher);
    if (!canPay) return;
    setPaymentTarget(undefined);
    setPaymentPartySiteId(item.partySiteId??undefined);
    setPaymentPartySiteName(item.partySiteName??undefined);
    setPaymentParty({partyId:"",roleId:item.id,role:"Supplier",displayName:item.name,identification:item.identification,supplierPurchaseEvidencePolicy:null,supplierDefaultPaymentDueDays:null,customerId:null,supplierId:item.id,sellerId:null,carrierId:null,employeeId:null,userId:null});
    setPortfolioPaymentOpen(true);
  };

  return (
    <div className="space-y-6">
      <header className="flex flex-col justify-between gap-3 sm:flex-row sm:items-end">
        <div><h1 className="text-2xl font-semibold tracking-tight">Cuentas por pagar</h1>
        <p className="text-muted-foreground">Obligaciones de compras y gastos, con sus pagos aplicados.</p></div>
        <div className="ml-auto flex flex-wrap justify-end gap-2"><Button variant="outline" onClick={() => setReportOpen(true)}><Files className="mr-2 h-4 w-4"/>Reportes</Button>{permissions?.includes("accounting.manual.create")&&<Button variant="outline" onClick={()=>{setAdjustmentObligationId(null);setAdjustmentOpen(true)}}><FilePenLine className="mr-2 h-4 w-4"/>Ajuste de cartera</Button>}{canPay&&<PortfolioPaymentActions direction="payable" canVoucher={canVoucher} onOpen={voucher=>{setVoucherMode(voucher);setPaymentTarget(undefined);setPaymentParty(null);setPaymentPartySiteId(undefined);setPaymentPartySiteName(undefined);setPortfolioPaymentOpen(true)}}/>}</div>
      </header>

    <PortfolioLedgerTabs direction="payable" value={activeTab} onValueChange={setActiveTab} search={search.trim()||undefined} partyId={supplierId} partySiteId={partySiteId} status={status==="all"?undefined:status} overdue={overdue} from={from||undefined} to={to||undefined} onRefreshInvoices={()=>void query.refetch()} onPartyClick={openPartyPayment} canPay={canPay} canVoucher={canVoucher} onInvoiceClick={setSelectedId} invoiceSummary={query.isError ? undefined : query.data} invoiceLoading={query.isFetching} filters={
      <details className="rounded-xl border bg-card p-4"><summary className="cursor-pointer font-medium">Filtros</summary><div className="mt-4 grid gap-3 md:grid-cols-2 lg:grid-cols-4">
        <PagedEntitySelect<PartySiteRoleOption> queryKey={["payable-supplier-site-options",businessId]} value={partySiteId??""} selectedOption={supplierFilter} placeholder="Filtrar por proveedor y sede" ariaLabel="Filtrar proveedor y sede" loadPage={(term,page,pageSize)=>partiesApi.portfolioSiteOptions({role:"Supplier",search:term||undefined,page,pageSize})} getOption={item=>({value:item.partySiteId,label:`${item.displayName} · ${item.siteName}`,description:item.identification})} onChange={(_,option,item)=>{if(!item)return;setSupplierId(item.roleId);setPartySiteId(item.partySiteId);setSupplierFilter(option);setPage(1)}} onClear={()=>{setSupplierId(undefined);setPartySiteId(undefined);setSupplierFilter(null);setPage(1)}}/>
        <ServerSearchInput value={search} onSearch={(value) => { setSearch(value); setPage(1); }} isSearching={query.isFetching} placeholder="Número de documento o identificación" />
        <Select value={status} onValueChange={(value) => { setStatus(value as PayableStatus | "all"); setPage(1); }}>
          <SelectTrigger><SelectValue placeholder="Todos los estados" /></SelectTrigger>
          <SelectContent>
            <SelectItem value="all">Todos los estados</SelectItem>
            <SelectItem value="Open">Pendientes</SelectItem>
            <SelectItem value="PartiallyPaid">Pago parcial</SelectItem>
            <SelectItem value="Paid">Pagadas</SelectItem>
            <SelectItem value="Cancelled">Canceladas</SelectItem>
          </SelectContent>
        </Select>
        {activeTab === "invoices" && <PagedEntitySelect queryKey={["payable-expense-concepts", businessId]}
          value={conceptId} onChange={(value, option) => { setConceptId(value); setSelectedConcept(option); setPage(1); }}
          loadPage={payablesApi.expenseConcepts} getOption={conceptOption}
          selectedOption={selectedConcept} leadingOptions={allConceptOptions}
          disabled={!businessId}
          onClear={conceptId !== "all" ? () => { setConceptId("all"); setSelectedConcept(null); setPage(1); } : undefined}
          ariaLabel="Concepto de gasto" searchPlaceholder="Buscar concepto…" placeholder="Todos los conceptos" />}
        <Button variant={overdue ? "destructive" : "outline"} onClick={() => { setOverdue((value) => !value); setPage(1); }}>
          <CalendarClock className="mr-2 h-4 w-4" /> Solo vencidas
        </Button>
        <label className="space-y-1 text-sm">Desde<DatePicker today={today()} value={from} max={to || undefined} onChange={value=>{setFrom(value);setPage(1)}} placeholder="Fecha inicial"/></label>
        <label className="space-y-1 text-sm">Hasta<DatePicker today={today()} value={to} min={from || undefined} onChange={value=>{setTo(value);setPage(1)}} placeholder="Fecha final"/></label>
        <div className="col-span-full flex justify-end"><Button variant="ghost" onClick={()=>{setSearch("");setStatus("all");setConceptId("all");setSelectedConcept(null);setOverdue(false);setSupplierId(undefined);setPartySiteId(undefined);setSupplierFilter(null);setFrom("");setTo("");setPage(1)}}>Limpiar filtros</Button></div>
      </div></details>
    }>
      {query.isError ? (
        <div className="rounded-xl border border-destructive/30 p-6 text-sm">No se pudieron cargar las obligaciones. <Button variant="link" onClick={() => query.refetch()}>Reintentar</Button></div>
      ) : (
        <><div className="mb-3 flex items-center justify-between">{supplierId?<Badge variant="secondary">Cartera de la sede seleccionada</Badge>:<span/>}{supplierId&&<Button size="sm" variant="ghost" onClick={()=>{setSupplierId(undefined);setPartySiteId(undefined);setSupplierFilter(null);setPage(1)}}>Ver todos</Button>}</div><DataTable columns={columns} data={query.data?.items ?? []} isLoading={query.isLoading}
          page={query.data?.page} pageSize={query.data?.pageSize} pageCount={query.data?.totalPages}
          totalItems={query.data?.totalCount} onPaginationChange={(nextPage, nextSize) => { setPage(nextPage); setPageSize(nextSize); }}
          onRowClick={(item) => setSelectedId(item.payableId)} enableRowSelection={false} sorting={invoiceSorting} onSortingChange={updater => { setInvoiceSorting(current => (typeof updater === "function" ? updater(current) : updater).slice(0, 1)); setPage(1); }} /></>
      )}
      </PortfolioLedgerTabs>

      <Dialog open={!!selectedId} onOpenChange={(open) => !open && setSelectedId(undefined)}>
        <DialogContent className="max-h-[90dvh] overflow-y-auto sm:max-w-2xl">
          <DialogHeader>
            <DialogTitle>{detail?<DocumentNumbers internalNumber={detail.internalDocumentNumber??detail.documentNumber} fiscalNumber={detail.fiscalNumber}/>:"Detalle de obligación"}</DialogTitle>
            <DialogDescription>{detail ? `${detail.supplierName}${detail.partySiteName ? ` · ${detail.partySiteName}` : ""} · ${detail.supplierIdentification}` : "Cargando información..."}</DialogDescription>
          </DialogHeader>
          {detailQuery.isLoading ? <p className="py-8 text-center text-muted-foreground">Cargando trazabilidad...</p> : detail ? (
            <div className="space-y-5">
              <dl className="grid gap-3 rounded-xl border bg-muted/20 p-4 sm:grid-cols-3">
                <Metric label="Valor original" value={formatCurrency(detail.originalAmount, detail.currencyCode,4)} />
                <Metric label="Saldo actual" value={formatCurrency(detail.outstandingAmount, detail.currencyCode,4)} emphasized />
                <Metric label="Vence" value={formatDate(detail.dueDate)} />
              </dl>
              {detail.sourceDocumentType === "Expense" && <section className="rounded-xl border p-4 text-sm">
                <h3 className="mb-2 font-semibold">Origen: gasto {detail.documentNumber}</h3>
                <p><span className="text-muted-foreground">Concepto:</span> {detail.expenseConceptName ?? "Sin concepto"}</p>
                <p><span className="text-muted-foreground">Descripción:</span> {detail.expenseDescription || "Sin descripción"}</p>
                {detail.sourceInvoiceNumber && <p><span className="text-muted-foreground">Factura de venta:</span> <DocumentNumbers internalNumber={detail.sourceInvoiceNumber} fiscalNumber={detail.sourceInvoiceFiscalNumber}/></p>}
              </section>}
              {detail.goodsReceiptId && <section className="flex items-center justify-between gap-3 rounded-xl border p-4 text-sm">
                <span>{detail.sourceDocumentType === "GoodsReceiptCostDocument" ? "Factura adicional de recepción" : "Recepción de compra"}</span>
                {permissions?.includes("purchasing.goods-receipts.read") && <Button variant="outline" onClick={() => router.push(`/dashboard/purchasing/goods-receipts?receiptId=${detail.goodsReceiptId}`)}>Ver recepción</Button>}
              </section>}
              <PortfolioTransactions transactions={detail.transactions} currencyCode={detail.currencyCode} direction="payable"
                onUnapply={canPay && permissions?.includes("accounting.read") && permissions.includes("accounting.manual.create") ? transactionId => {
                  setUnapplicationTarget({ subledgerKind: "Payable", subledgerId: detail.payableId, transactionId }); setSelectedId(undefined);
                } : undefined} />
              <DialogFooter>
                <Button variant="outline" onClick={() => setSelectedId(undefined)}>Cerrar</Button>{permissions?.includes("accounting.manual.create") && <Button variant="outline" onClick={() => { setAdjustmentObligationId(detail.payableId); setSelectedId(undefined); setAdjustmentOpen(true); }}>Ajuste de cartera</Button>}
                {canPay && detail.outstandingAmount > 0 && <PortfolioPaymentActions direction="payable" canVoucher={canVoucher} onOpen={openPayment}/>}
              </DialogFooter>
            </div>
          ) : <p className="py-8 text-center text-destructive">No fue posible cargar la obligación.</p>}
        </DialogContent>
      </Dialog>

      {businessId && <PortfolioAdjustmentDialog direction="Payable" businessId={businessId} open={adjustmentOpen} obligationId={adjustmentObligationId} onClose={() => setAdjustmentOpen(false)} />}
      {businessId && unapplicationTarget && <PortfolioUnapplicationDialog businessId={businessId} target={unapplicationTarget} onClose={() => setUnapplicationTarget(null)} />}
      <PortfolioPaymentWizard voucherMode={voucherMode} direction="payable" open={portfolioPaymentOpen} onOpenChange={open=>{setPortfolioPaymentOpen(open);if(!open){setPaymentTarget(undefined);setPaymentParty(null);setPaymentPartySiteId(undefined);setPaymentPartySiteName(undefined)}}} onCompleted={()=>{for(const key of ["payables","payable-suppliers","payable-payments","payable"]){void queryClient.invalidateQueries({queryKey:[key,businessId]});}}} initialInvoice={paymentTarget?{id:paymentTarget.payableId,number:paymentTarget.documentNumber,dueDate:paymentTarget.dueDate,outstanding:paymentTarget.outstandingAmount,currency:paymentTarget.currencyCode,overdue:false}:null} initialPartySiteId={paymentPartySiteId} initialPartySiteName={paymentPartySiteName} initialParty={paymentTarget?{partyId:"",roleId:paymentTarget.supplierId,role:"Supplier",displayName:paymentTarget.supplierName,identification:paymentTarget.supplierIdentification,supplierPurchaseEvidencePolicy:null,supplierDefaultPaymentDueDays:null,customerId:null,supplierId:paymentTarget.supplierId,sellerId:null,carrierId:null,employeeId:null,userId:null}:paymentParty}/>
      {reportOpen && <PortfolioReportDialog direction="payable" onClose={() => setReportOpen(false)}
        initialPartyId={supplierId} initialPartySiteId={partySiteId} initialPartyLabel={supplierFilter?.label}
        initialFrom={from} initialTo={to} initialStatus={status === "all" ? undefined : status}
        initialOverdue={overdue} initialSearch={search.trim()}
        initialConceptId={conceptId === "all" ? undefined : conceptId} initialConceptLabel={selectedConcept?.label} />}
    </div>
  );
}

function Metric({ label, value, emphasized = false }: { label: string; value: string; emphasized?: boolean }) {
  return <div><dt className="text-xs text-muted-foreground">{label}</dt><dd className={emphasized ? "mt-1 text-lg font-semibold" : "mt-1 font-medium"}>{value}</dd></div>;
}
