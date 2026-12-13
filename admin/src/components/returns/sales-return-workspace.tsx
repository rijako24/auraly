"use client";

import { useTenantContextStore } from "@/stores/tenant-context-store";
import { CostCenterSelect, useSingleActiveCostCenter } from "@/components/accounting/cost-center-select";
import { useMemo, useRef, useState } from "react";
import { useQuery } from "@tanstack/react-query";
import type { ColumnDef } from "@tanstack/react-table";
import { AlertCircle, HandCoins, Landmark, PackageCheck, ReceiptText, RotateCcw, Search, ShieldCheck } from "lucide-react";
import { toast } from "sonner";
import { SalesReturnHistory } from "./sales-return-history";
import { PartyRoleSelect } from "@/components/parties/party-role-select";
import { Tabs, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { DataTable } from "@/components/tables/data-table";
import { ServerSearchInput } from "@/components/tables/server-search-input";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent } from "@/components/ui/card";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { FormattedNumberInput } from "@/components/ui/formatted-number-input";
import { DatePicker } from "@/components/ui/date-picker";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { Textarea } from "@/components/ui/textarea";
import { useConfirmSalesReturn, useReturnableSales, type PosSalesReturnRuntime } from "@/hooks/use-sales-returns";
import { calculateSalesReturnSelection, estimateSalesReturnTotal, salesReturnPurchasedUnitPrice } from "./sales-return-calculation";
import { salesReturnsApi, type ReturnableSale, type ReturnableSaleListItem, type SalesReturnRefundMethod, type SalesReturnResolution, type SalesReturnScope } from "@/services/api/sales-returns";
import { workSessionsApi } from "@/services/api/work-sessions";
import { useAuthStore } from "@/stores/auth-store";
import { useBusinessContextStore } from "@/stores/business-context-store";
import { formatCurrency, formatDateTime } from "@/lib/utils";
import { inventoryApi } from "@/services/api/inventory";
import { useReferenceOptions } from "@/hooks/use-reference-options";
import type { PosClient, PosSalesReturnContext } from "@/services/pos/pos-edge-client";

const DEFAULT_VISIBLE_PRODUCT_LINES = 10;
const PRODUCT_GRID_HEADER_HEIGHT_REM = 3;
const PRODUCT_GRID_LINE_HEIGHT_REM = 4.25;

export function SalesReturnWorkspace({ initialSearch = "", embedded = false, businessId, workSessionId, posClient, permissions: permissionOverride, onCashRefundConfirmed }: { initialSearch?: string; embedded?: boolean; businessId?: string; workSessionId?: string | null; posClient?: PosClient; permissions?: string[]; onCashRefundConfirmed?: () => void | Promise<void> }) {
  const storedPermissions = useAuthStore((state) => state.user?.permissions ?? []);
  const permissions = new Set(permissionOverride ?? storedPermissions);
  const canCreate = permissions.has("sales.returns.create");
  const canConfirm = canCreate;
  const canRead = permissions.has("sales.returns.read");
  const [tab, setTab] = useState(canCreate ? "new" : "history");
  const activeTab = tab === "new" && !canCreate ? "history" : tab === "history" && !canRead ? "new" : tab;
  const selectedBusinessId = useBusinessContextStore(state => state.selectedBusinessId);
  const resolvedBusinessId = businessId || selectedBusinessId;
  const [page, setPage] = useState(1);
  const [pageSize, setPageSize] = useState(20);
  const [search, setSearch] = useState(initialSearch);
  const [customer, setCustomer] = useState("");
  const [from, setFrom] = useState("");
  const [to, setTo] = useState("");
  const [onlyAvailable, setOnlyAvailable] = useState(true);
  const [selected, setSelected] = useState<ReturnableSale>();
  const runtime = posClient && businessId
    ? { client: posClient, context: { businessId, workSessionId: workSessionId ?? null } satisfies PosSalesReturnContext } satisfies PosSalesReturnRuntime
    : undefined;
  const list = useReturnableSales({
    page, pageSize, search: search.trim() || undefined,
    customerId: customer || undefined,
    from: from || undefined, to: to || undefined,
    withAvailableQuantity: onlyAvailable || undefined,
  }, businessId, runtime, activeTab === "new" && canCreate);

  const columns = useMemo<ColumnDef<ReturnableSaleListItem>[]>(() => [
    { accessorKey: "documentNumber", header: "Factura", cell: ({ row }) => <div><p className="font-semibold">{row.original.documentNumber}</p><p className="text-xs text-muted-foreground">DIAN {row.original.fiscalNumber}</p></div> },
    { accessorKey: "customerName", header: "Cliente", cell: ({ row }) => <div><p>{row.original.customerName}</p><p className="text-xs text-muted-foreground">{row.original.customerIdentification}</p></div> },
    { accessorKey: "warehouseName", header: "Bodega" },
    { accessorKey: "totalAmount", header: "Venta / devuelto", cell: ({ row }) => <div><p className="font-medium">{formatCurrency(row.original.totalAmount)}</p><p className="text-xs text-muted-foreground">Devuelto {formatCurrency(row.original.returnedAmount)}</p></div> },
    { accessorKey: "issuedAt", header: "Fecha", cell: ({ row }) => formatDateTime(row.original.issuedAt) },
    { accessorKey: "hasAvailableQuantity", header: "Estado", cell: ({ row }) => row.original.hasAvailableQuantity ? <Badge variant="secondary">Disponible</Badge> : <Badge variant="outline">Sin saldo</Badge> },
  ], []);

  const open = async (item: ReturnableSaleListItem) => {
    if (!item.hasAvailableQuantity) { toast.info("La factura ya no tiene cantidades disponibles para devolver."); return; }
    try {
      const selectedBusinessId = businessId || useBusinessContextStore.getState().selectedBusinessId;
      if (!selectedBusinessId) throw new Error("La sede es obligatoria.");
      setSelected(runtime
        ? await runtime.client.loadServerReturnableSale(runtime.context, item.documentId)
        : await salesReturnsApi.getSale(item.documentId, selectedBusinessId));
    }
    catch { toast.error("No fue posible consultar el snapshot de la factura."); }
  };

  return <div className={embedded ? "space-y-4" : "space-y-6"}>
    {!embedded && <header className="flex flex-col justify-between gap-4 lg:flex-row lg:items-end"><div><p className="text-sm font-medium text-primary">Ventas</p><h1 className="text-3xl font-semibold tracking-tight">Devoluciones de venta</h1><p className="mt-1 max-w-3xl text-muted-foreground">Busca la factura original. Auraly conserva sus precios e impuestos y compensa el cobro sin modificar la venta; el motivo determina si hay reingreso a inventario.</p></div><Badge className="w-fit" variant="outline"><ShieldCheck className="mr-2 h-4 w-4" /> Documento compensatorio DVT</Badge></header>}
    <Tabs value={activeTab} onValueChange={setTab}><TabsList>
      {canCreate && <TabsTrigger value="new">Nueva devolución</TabsTrigger>}
      {canRead && <TabsTrigger value="history">Devoluciones realizadas</TabsTrigger>}
    </TabsList></Tabs>
    {!canCreate && !canRead && <p role="alert">No tienes permiso para consultar devoluciones.</p>}
    <SalesReturnHistory key={resolvedBusinessId} active={activeTab === "history" && canRead} businessId={resolvedBusinessId} runtime={runtime} />
    {activeTab === "new" && canCreate && <>
    {!embedded && <section className="grid gap-3 md:grid-cols-3"><Summary icon={ReceiptText} label="Facturas encontradas" value={String(list.data?.totalCount ?? 0)} /><Summary icon={PackageCheck} label="Inventario" value="Según el motivo" /><Summary icon={HandCoins} label="Cómo devolver" value="Efectivo, cartera, banco o tarjeta" /></section>}
    <section className="grid gap-3 rounded-2xl border bg-card p-4 md:grid-cols-2 xl:grid-cols-[minmax(15rem,1fr)_minmax(13rem,.8fr)_11rem_11rem_auto] md:items-end">
      <ServerSearchInput value={search} onSearch={(value) => { setSearch(value); setPage(1); }} isSearching={list.isFetching} placeholder="Factura, CUFE o producto" />
      <div className="space-y-2"><Label>Cliente</Label><PartyRoleSelect role="Customer" value={customer} leadingOptions={[{value:"",label:"Todos los clientes"}]} placeholder="Seleccionar cliente" sourceKey={`returnable-${runtime?.client.mode ?? "web"}-${resolvedBusinessId}`} loadPage={runtime ? (term, next, size) => runtime.client.searchServerReturnCustomers(runtime.context, term, next, size) : undefined} onChange={value => { setCustomer(value); setPage(1); }} /></div>
      <div className="space-y-2"><Label>Desde</Label><DatePicker value={from} onChange={(value) => { setFrom(value); setPage(1); }} /></div>
      <div className="space-y-2"><Label>Hasta</Label><DatePicker value={to} onChange={(value) => { setTo(value); setPage(1); }} /></div>
      <Button variant={onlyAvailable ? "secondary" : "outline"} onClick={() => { setOnlyAvailable((value) => !value); setPage(1); }}>Solo con saldo</Button>
    </section>
    {list.isError && <section role="alert" className="flex flex-col gap-3 rounded-2xl border border-red-200 bg-red-50 p-4 text-red-900 sm:flex-row sm:items-center sm:justify-between"><div className="flex items-start gap-3"><AlertCircle className="mt-0.5 h-5 w-5 shrink-0" /><div><p className="font-semibold">No fue posible consultar las facturas disponibles.</p><p className="text-sm">{list.error instanceof Error ? list.error.message : "Verifica la conexión y los permisos de devoluciones."}</p></div></div><Button type="button" variant="outline" className="shrink-0 border-red-300 bg-white" onClick={() => void list.refetch()}>Reintentar</Button></section>}
    <DataTable columns={columns} data={list.data?.items ?? []} isLoading={list.isLoading} page={list.data?.page} pageSize={list.data?.pageSize} pageCount={list.data?.totalPages} totalItems={list.data?.totalCount} enableRowSelection={false} onPaginationChange={(next, size) => { setPage(next); setPageSize(size); }} onRowClick={canCreate ? open : undefined} />
    </>}
    <SalesReturnEditor key={selected?.documentId ?? "none"} sale={selected} open={!!selected} businessId={businessId} runtime={runtime} canConfirm={canConfirm} onCashRefundConfirmed={onCashRefundConfirmed} onClose={() => setSelected(undefined)} />
  </div>;
}

function SalesReturnEditor({ sale, open, businessId: businessIdOverride, runtime, canConfirm, onCashRefundConfirmed, onClose }: { sale?: ReturnableSale; open: boolean; businessId?: string; runtime?: PosSalesReturnRuntime; canConfirm: boolean; onCashRefundConfirmed?: () => void | Promise<void>; onClose: () => void }) {
  const selectedBusinessId = useBusinessContextStore((state) => state.selectedBusinessId);
  const businessId = businessIdOverride || selectedBusinessId;
  const tenantId = useTenantContextStore(state=>state.selectedTenantId);
  const {sole} = useSingleActiveCostCenter(tenantId, open && !runtime);
  const [selectedCenter,setSelectedCenter] = useState<string|null>(null);
  const center = selectedCenter ?? sole?.costCenterId;
  const confirm = useConfirmSalesReturn(businessId, runtime);
  const bootstrap = useQuery({queryKey:["pos-sales-return-bootstrap",runtime?.client.mode,runtime?.context.businessId,runtime?.context.workSessionId],queryFn:()=>runtime!.client.loadServerSalesReturnBootstrap(runtime!.context),enabled:open&&!!runtime,staleTime:5*60*1000});
  const reasonsQuery = useQuery({queryKey:["business-reasons","SalesReturn"],queryFn:()=>inventoryApi.businessReasons("SalesReturn"),enabled:open&&!runtime});
  const [reasonCode, setReasonCode] = useState("");
  const [notes, setNotes] = useState("");
  const resolutionMethods = useReferenceOptions("sales-return-resolution-method", open&&!runtime);
  const settlementConfiguration = useQuery({queryKey:["sales-settlement-configuration"],queryFn:salesReturnsApi.settlementConfiguration,enabled:open&&!runtime});
  const returnScopes = useReferenceOptions("sales-return-scope", open&&!runtime);
  const [returnScopeCode, setReturnScopeCode] = useState<SalesReturnScope>("Partial");
  const [lineSearch, setLineSearch] = useState("");
  const [resolutionMethod, setResolutionMethod] = useState<string>(sale?.receivableOutstanding ? "CustomerCredit" : "Cash");
  const [originalPaymentNumber, setOriginalPaymentNumber] = useState("");
  const [bankAccountId, setBankAccountId] = useState("");
  const [settlementReference, setSettlementReference] = useState("");
  const [settlementNotes, setSettlementNotes] = useState("");
  const [transferDialogOpen, setTransferDialogOpen] = useState(false);
  const [quantities, setQuantities] = useState<Record<number, number>>({});
  const [returnCharges, setReturnCharges] = useState(false);
  const retry = useRef<{ fingerprint: string; request: import("@/services/api/sales-returns").ConfirmSalesReturnRequest } | null>(null);
  if (!sale || !businessId) return null;
  const selection = calculateSalesReturnSelection(sale.lines, quantities);
  const selectedLineNumbers = new Set(selection.selectedLineNumbers);
  const chosen = sale.lines.filter((line) => selectedLineNumbers.has(line.originalLineNumber));
  const availableCharges = sale.charges.filter((charge) => !charge.isReturned &&
    (charge.expenseStatus === "Processed" || (charge.expenseStatus === "Cancelled" && charge.invoicedAmount > 0)));
  const returnedChargeAmount = returnCharges
    ? availableCharges.reduce((sum, charge) => sum + charge.invoicedAmount, 0)
    : 0;
  const unroundedEstimate = selection.estimatedTotal + returnedChargeAmount;
  const hasRoundingSnapshot = [sale.originalUnrounded, sale.originalRounding,
    sale.unroundedOutstanding, sale.remainingRounding].every(Number.isFinite);
  const estimated = hasRoundingSnapshot ? estimateSalesReturnTotal(sale.originalUnrounded,
    sale.originalRounding, sale.unroundedOutstanding,
    sale.remainingRounding, unroundedEstimate) : 0;
  const economicResolution: SalesReturnResolution = resolutionMethod === "CustomerCredit" ? "CustomerCredit" : "Refund";
  const reversibleCardMethods = new Set(sale.payments
    .filter(payment => ["DebitCard","CreditCard"].includes(payment.methodCode) && payment.availableAmount > 0)
    .map(payment => payment.methodCode));
  const configuredReasons = runtime ? bootstrap.data?.reasons : reasonsQuery.data;
  const visibleReasons = (configuredReasons ?? []).filter((reason) =>
    reason.code !== "RESTAURANT_PREPARED_CANCEL" || (!runtime && sale.isRestaurant));
  const preparedCancellation = reasonCode === "RESTAURANT_PREPARED_CANCEL";
  const configuredResolutionMethods = runtime ? bootstrap.data?.resolutionMethods : resolutionMethods.data;
  const configuredScopes = runtime ? bootstrap.data?.scopes : returnScopes.data;
  const configuredSettlement = runtime ? bootstrap.data?.settlementConfiguration : settlementConfiguration.data;
  const resolutionMethodsLoading = runtime ? bootstrap.isLoading : resolutionMethods.isLoading;
  const availableMethods = (configuredResolutionMethods ?? []).filter((method) =>
    ["Cash", "CustomerCredit", "Transfer"].includes(method.code) || reversibleCardMethods.has(method.code));
  const cardRefund = resolutionMethod === "DebitCard" || resolutionMethod === "CreditCard";
  const transferRefund = resolutionMethod === "Transfer";
  const accountingEnabled = configuredSettlement?.isAccountingEnabled ?? false;
  const bankAccounts = configuredSettlement?.bankAccounts ?? [];
  const principalBankAccountId = bankAccounts.find(account => account.isPrimary)?.bankAccountId ?? "";
  const cardPayments = sale.payments.filter(payment =>
    payment.methodCode === resolutionMethod && payment.availableAmount > 0);
  const selectedCardPayment=cardPayments.find(payment=>(payment.originalDispatchPaymentId??String(payment.paymentNumber))===originalPaymentNumber);
  const normalizedLineSearch = lineSearch.trim().toLocaleLowerCase("es-CO");
  const visibleLines = normalizedLineSearch
    ? sale.lines.filter((line) => [line.description, line.productCode, line.reference ?? "", line.barcodes]
        .some((value) => value.toLocaleLowerCase("es-CO").includes(normalizedLineSearch)))
    : sale.lines;

  const changeReturnScope = (value: string) => {
    const scope = value as SalesReturnScope;
    setReturnScopeCode(scope);
    if (scope === "FullCancellation") {
      setQuantities(Object.fromEntries(sale.lines
        .filter((line) => line.availableQuantity > 0)
        .map((line) => [line.originalLineNumber, line.availableQuantity])));
    } else {
      setQuantities({});
    }
  };

  const changeResolutionMethod = (value: string) => {
    setOriginalPaymentNumber("");
    setBankAccountId("");
    setSettlementReference("");
    setSettlementNotes("");
    if (value === "Transfer") {
      if ((runtime ? bootstrap.isError : settlementConfiguration.isError) || !configuredSettlement) {
        toast.error("No fue posible consultar la configuración de transferencias.");
        return;
      }
      if (configuredSettlement.isAccountingEnabled && bankAccounts.length === 0) {
        toast.error("Configura una cuenta bancaria activa en Contabilidad antes de devolver por transferencia.");
        return;
      }
      setBankAccountId(principalBankAccountId);
      setTransferDialogOpen(true);
    }
    setResolutionMethod(value);
  };

  const submit = async () => {
    if (runtime && !runtime.context.workSessionId) { toast.error("Abre una sesión de caja antes de registrar la devolución."); return; }
    if (!reasonCode) { toast.error("Selecciona un motivo de devolución."); return; }
    if (chosen.length === 0) { toast.error("Indica al menos una cantidad por devolver."); return; }
    if (!selection.isValid) { toast.error("Una cantidad supera el saldo disponible."); return; }
    if (economicResolution === "CustomerCredit" && (!sale.customerId || sale.receivableOutstanding <= 0 || estimated > sale.receivableOutstanding)) { toast.error("El abono no puede superar el saldo pendiente de la cuenta por cobrar."); return; }
    const workSessionId: string | null = runtime?.context.workSessionId ?? null;
    if (cardRefund && !selectedCardPayment) { toast.error("Selecciona la transacción de tarjeta que se va a reversar."); return; }
    if (cardRefund && estimated > (selectedCardPayment?.availableAmount ?? 0)) { toast.error("El valor supera el saldo de la transacción seleccionada."); return; }
    const selectedBankAccountId = bankAccountId || principalBankAccountId;
    if (transferRefund && !settlementReference.trim()) { toast.error("Registra la referencia de la transferencia."); setTransferDialogOpen(true); return; }
    if (transferRefund && accountingEnabled && !selectedBankAccountId) { toast.error("Configura o selecciona la cuenta bancaria de salida."); return; }
    try {
      const draft: import("@/services/api/sales-returns").ConfirmSalesReturnRequest = {
        returnId: "", businessId, warehouseId: sale.warehouseId,
        originalDocumentId: sale.documentId, returnedAt: "",
        returnScopeCode,
        economicResolution, refundMethodCode: economicResolution === "Refund" ? resolutionMethod as SalesReturnRefundMethod : null,
        localRefundAmount: runtime?.client.mode === "edge" ? estimated : undefined,
        reasonDescription: configuredReasons?.find(reason => reason.code === reasonCode)?.name ?? reasonCode,
        reasonCode, notes: notes.trim() || null,
        workSessionId, originalPaymentNumber: cardRefund && !selectedCardPayment?.originalDispatchPaymentId ? selectedCardPayment?.paymentNumber ?? null : null,
        originalDispatchPaymentId: cardRefund ? selectedCardPayment?.originalDispatchPaymentId ?? null : null,
        bankAccountId: transferRefund && accountingEnabled ? selectedBankAccountId : null,
        settlementReference: transferRefund ? settlementReference.trim() : null,
        settlementNotes: transferRefund ? settlementNotes.trim() || null : null,
        returnedChargeIds: returnCharges
          ? availableCharges.map((charge) => charge.appliedChargeId)
          : [],
        lines: chosen.map((line) => ({ originalLineNumber: line.originalLineNumber,
          quantity: quantities[line.originalLineNumber],
          inventoryDisposition: preparedCancellation ? "NotReturned" as const : "Sellable" as const })),
      };
      if (!runtime && !center) throw new Error("Selecciona el centro de costo de la sesión.");
      const fingerprint = JSON.stringify(draft);
      const request = retry.current?.fingerprint === fingerprint
        ? retry.current.request
        : {
            ...draft,
            returnId: crypto.randomUUID(),
            returnedAt: new Date().toISOString(),
            workSessionId: runtime
              ? workSessionId
              : (await workSessionsApi.currentOrOpen(businessId,center!)).workSessionId,
          };
      retry.current = { fingerprint, request };
      const result = await confirm.mutateAsync(request);
      retry.current = null;
      toast.success(`Devolución ${result.documentNumber} aceptada por el motor documental.`);
      if (resolutionMethod === "Cash") await onCashRefundConfirmed?.();
      onClose();
    } catch (error) { toast.error(error instanceof Error ? error.message : "No fue posible confirmar la devolución."); }
  };

  return <Dialog open={open} onOpenChange={(value) => { if (!value) onClose(); }}>
    <DialogContent className="flex max-h-[94dvh] w-[96vw] max-w-6xl flex-col overflow-hidden p-0">
      <DialogHeader className="shrink-0 border-b px-6 py-5">
        <DialogTitle className="flex items-center gap-2"><RotateCcw className="h-5 w-5 text-primary" /> Nueva devolución</DialogTitle>
        <DialogDescription>{sale.documentNumber} · DIAN {sale.fiscalNumber} · {sale.customerName} · {sale.warehouseName}</DialogDescription>
      </DialogHeader>
      <div className="min-h-0 flex-1 space-y-5 overflow-y-auto px-6 py-5">
        <section className="grid gap-4 rounded-2xl border bg-muted/20 p-4 md:grid-cols-2 xl:grid-cols-3">
          <Field label="Motivo"><Select value={reasonCode} onValueChange={setReasonCode}><SelectTrigger><SelectValue placeholder="Selecciona un motivo" /></SelectTrigger><SelectContent>{visibleReasons.map(item => <SelectItem key={item.inventoryReasonId} value={item.code}>{item.name}</SelectItem>)}</SelectContent></Select></Field>
          <Field label="Cómo devolver el valor"><Select value={resolutionMethod} onValueChange={changeResolutionMethod}><SelectTrigger><SelectValue placeholder={resolutionMethodsLoading ? "Cargando opciones…" : "Selecciona"} /></SelectTrigger><SelectContent>{availableMethods.map(method => <SelectItem key={method.id} value={method.code} disabled={method.code === "CustomerCredit" && sale.receivableOutstanding <= 0}>{method.label}{method.code === "CustomerCredit" && sale.receivableOutstanding <= 0 ? " · sin saldo" : ""}</SelectItem>)}</SelectContent></Select>{resolutionMethod === "CustomerCredit" && <p className="text-xs text-muted-foreground">Máximo disponible para abonar: {formatCurrency(sale.receivableOutstanding)}. Si la devolución es mayor, registra operaciones separadas.</p>}</Field>
          {cardRefund && <Field label="Pago de tarjeta por reversar"><Select value={originalPaymentNumber} onValueChange={setOriginalPaymentNumber}><SelectTrigger><SelectValue placeholder="Selecciona la transacción original" /></SelectTrigger><SelectContent>{cardPayments.map(payment => <SelectItem key={payment.originalDispatchPaymentId??payment.paymentNumber} value={payment.originalDispatchPaymentId??String(payment.paymentNumber)}>{payment.cardFranchiseCode ?? payment.methodCode} · {payment.approvalNumber ?? `pago ${payment.paymentNumber}`} · disponible {formatCurrency(payment.availableAmount)}</SelectItem>)}</SelectContent></Select></Field>}
          {transferRefund && <Field label="Transferencia"><Button type="button" variant="outline" className="w-full justify-start" onClick={() => setTransferDialogOpen(true)}><Landmark className="mr-2 h-4 w-4"/>{settlementReference ? `${accountingEnabled ? `${bankAccounts.find(account => account.bankAccountId === (bankAccountId || principalBankAccountId))?.displayName ?? "Cuenta"} · ` : ""}${settlementReference}` : "Registrar cuenta y soporte"}</Button></Field>}
          <Field label="Alcance"><Select value={returnScopeCode} onValueChange={changeReturnScope}><SelectTrigger><SelectValue /></SelectTrigger><SelectContent>{(configuredScopes ?? []).map((scope) => <SelectItem key={scope.id} value={scope.code}>{scope.label}</SelectItem>)}</SelectContent></Select></Field>
        </section>
        {preparedCancellation && <p className="rounded-xl border border-amber-300 bg-amber-50 p-3 text-sm text-amber-950 dark:border-amber-800 dark:bg-amber-950/40 dark:text-amber-100">Los productos seleccionados ya se prepararon y se descartaron. La devolución corrige el cobro y reclasifica su costo como pérdida; no devuelve ingredientes ni producto terminado al inventario.</p>}
        <Field label="Buscar producto en la factura"><div className="relative"><Search className="pointer-events-none absolute left-3 top-2.5 h-4 w-4 text-muted-foreground" /><Input className="pl-9" value={lineSearch} onChange={(event) => setLineSearch(event.target.value)} placeholder="Nombre, código, referencia o código de barras" /></div></Field>
        <div className="overflow-auto rounded-2xl border" style={{ maxHeight: `${PRODUCT_GRID_HEADER_HEIGHT_REM + DEFAULT_VISIBLE_PRODUCT_LINES * PRODUCT_GRID_LINE_HEIGHT_REM}rem` }}>
          <div className="min-w-[980px]">
            <div className="sticky top-0 z-10 grid grid-cols-[minmax(18rem,1fr)_6rem_7rem_9rem_8rem_10rem] gap-3 bg-muted px-4 py-3 text-xs font-semibold uppercase tracking-wide text-muted-foreground"><span>Producto</span><span>Vendido</span><span>Disponible</span><span className="text-right">Precio comprado</span><span>Devolver</span><span className="text-right">Total</span></div>
            {visibleLines.map((line) => <div key={line.originalLineNumber} className="grid min-h-[4.25rem] grid-cols-[minmax(18rem,1fr)_6rem_7rem_9rem_8rem_10rem] items-center gap-3 border-t px-4 py-3"><div><p className="font-medium">{line.description}</p><p className="text-xs text-muted-foreground">{line.productCode}{line.reference ? ` · ${line.reference}` : ""} · IVA {line.taxRate}%</p></div><span>{line.soldQuantity}</span><span className="font-semibold text-primary">{line.availableQuantity}</span><span className="text-right font-medium tabular-nums">{formatCurrency(salesReturnPurchasedUnitPrice(line))}</span><FormattedNumberInput ariaLabel={`Cantidad a devolver de ${line.description}`} maximumFractionDigits={6} disabled={returnScopeCode === "FullCancellation" || line.availableQuantity <= 0} value={quantities[line.originalLineNumber] || ""} onValueChange={(amount) => setQuantities((current) => ({ ...current, [line.originalLineNumber]: amount ?? 0 }))} /><span className="text-right font-semibold tabular-nums">{formatCurrency(selection.lineTotals[line.originalLineNumber] ?? 0)}</span></div>)}
            {visibleLines.length === 0 && <p className="border-t p-8 text-center text-sm text-muted-foreground">No hay productos de esta factura que coincidan con la búsqueda.</p>}
          </div>
        </div>
        {sale.charges.length > 0 && <section className="space-y-3 rounded-2xl border p-4">
          <div className="flex flex-col gap-3 sm:flex-row sm:items-end sm:justify-between">
            <div><h3 className="font-semibold">Cargos aplicados a la factura</h3><p className="text-sm text-muted-foreground">Puedes conservarlos o devolver todos los cargos que aún estén disponibles.</p></div>
            <Field label="Tratamiento de cargos"><Select value={returnCharges ? "Return" : "Keep"} onValueChange={(value) => setReturnCharges(value === "Return")}><SelectTrigger className="w-full sm:w-56"><SelectValue /></SelectTrigger><SelectContent><SelectItem value="Keep">Conservar cargos</SelectItem><SelectItem value="Return" disabled={availableCharges.length === 0}>Devolver cargos</SelectItem></SelectContent></Select></Field>
          </div>
          <div className="overflow-x-auto rounded-xl border">
            <div className="grid min-w-[36rem] grid-cols-[1fr_8rem_13rem] gap-3 bg-muted px-3 py-2 text-xs font-semibold uppercase text-muted-foreground"><span>Cargo</span><span className="text-right">Cobrado</span><span className="text-right">Estado</span></div>
            {sale.charges.map((charge) => <div key={charge.appliedChargeId} className="grid min-w-[36rem] grid-cols-[1fr_8rem_13rem] gap-3 border-t px-3 py-2 text-sm"><span><b>{charge.name}</b><small className="block text-muted-foreground">{charge.code} · costo proveedor {formatCurrency(charge.amount)}</small></span><span className="text-right tabular-nums">{formatCurrency(charge.invoicedAmount)}</span><span className="text-right">{charge.isReturned ? "Devuelto" : charge.expenseStatus === "Cancelled" ? charge.invoicedAmount > 0 ? "Gasto anulado; cobro disponible" : "Gasto anulado" : charge.expenseStatus === "CancellationPending" ? "Anulación en curso" : charge.expenseStatus === "Processed" ? "Disponible" : "Gasto en proceso"}</span></div>)}
          </div>
        </section>}
        <Card className="ml-auto w-full border-primary/20 bg-primary/5 sm:max-w-sm"><CardContent className="flex items-center justify-between gap-6 p-4"><div><p className="text-xs uppercase tracking-wide text-muted-foreground">Valor estimado</p><p className="text-xs text-muted-foreground">{hasRoundingSnapshot ? "El servidor conserva el redondeo original." : "Actualiza la aplicación para consultar el valor exacto."}</p></div><p className="shrink-0 text-right text-2xl font-semibold tabular-nums">{hasRoundingSnapshot ? formatCurrency(estimated) : "—"}</p></CardContent></Card>
        {!runtime && <Field label="Centro de costo de la sesión de caja"><CostCenterSelect value={center??null} onChange={setSelectedCenter} selected={selectedCenter?undefined:sole} ariaLabel="Centro de costo de la sesión de caja"/></Field>}
        <Field label="Notas internas (opcional)"><Textarea className="min-h-24" maxLength={1000} value={notes} onChange={(event) => setNotes(event.target.value)} /></Field>
      </div>
      <DialogFooter className="shrink-0 border-t bg-background px-6 py-4"><Button variant="outline" onClick={onClose}>Cancelar</Button><Button disabled={(!runtime && !center) || !hasRoundingSnapshot || !canConfirm || !reasonCode || chosen.length === 0 || confirm.isPending} onClick={submit}><RotateCcw className="mr-2 h-4 w-4" /> {confirm.isPending ? "Confirmando..." : "Confirmar devolución"}</Button></DialogFooter>
    </DialogContent>
    <Dialog open={transferDialogOpen} onOpenChange={setTransferDialogOpen}>
      <DialogContent className="max-w-md">
        <DialogHeader><DialogTitle>Datos de la transferencia</DialogTitle><DialogDescription>La cuenta principal es solo el valor inicial; puedes cambiarla para esta devolución.</DialogDescription></DialogHeader>
        <div className="space-y-4">
          {accountingEnabled && <Field label="Cuenta bancaria de salida"><Select value={bankAccountId || principalBankAccountId} onValueChange={setBankAccountId}><SelectTrigger><SelectValue placeholder="Selecciona una cuenta" /></SelectTrigger><SelectContent>{bankAccounts.map(account => <SelectItem key={account.bankAccountId} value={account.bankAccountId}>{account.displayName} · {account.bankName} · {account.accountNumber}</SelectItem>)}</SelectContent></Select></Field>}
          <Field label="Referencia"><Input autoFocus value={settlementReference} maxLength={160} onChange={event => setSettlementReference(event.target.value)} placeholder="Número o referencia del comprobante" /></Field>
          <Field label="Nota (opcional)"><Textarea value={settlementNotes} maxLength={500} onChange={event => setSettlementNotes(event.target.value)} placeholder="Detalle útil para identificar la transferencia" /></Field>
        </div>
        <DialogFooter><Button type="button" disabled={!settlementReference.trim() || (accountingEnabled && !(bankAccountId || principalBankAccountId))} onClick={() => { if (!bankAccountId && principalBankAccountId) setBankAccountId(principalBankAccountId); setTransferDialogOpen(false); }}>Guardar transferencia</Button></DialogFooter>
      </DialogContent>
    </Dialog>
  </Dialog>;
}

function Field({ label, children }: { label: string; children: React.ReactNode }) { return <div className="space-y-2"><Label>{label}</Label>{children}</div>; }

function Summary({ icon: Icon, label, value }: { icon: typeof ReceiptText; label: string; value: string }) { return <Card><CardContent className="flex items-center gap-3 p-4"><span className="rounded-xl bg-primary/10 p-2 text-primary"><Icon className="h-5 w-5" /></span><div><p className="text-xs text-muted-foreground">{label}</p><p className="font-semibold">{value}</p></div></CardContent></Card>; }

