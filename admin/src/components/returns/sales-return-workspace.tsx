"use client";

import { useTenantContextStore } from "@/stores/tenant-context-store";
import { CostCenterSelect, useSingleActiveCostCenter } from "@/components/accounting/cost-center-select";
import { useMemo, useRef, useState } from "react";
import { useQuery } from "@tanstack/react-query";
import type { ColumnDef } from "@tanstack/react-table";
import { AlertCircle, Landmark, Loader2, RotateCcw, Search } from "lucide-react";
import { toast } from "sonner";
import { SalesReturnHistory } from "./sales-return-history";
import { PartyRoleSelect } from "@/components/parties/party-role-select";
import { DataTable } from "@/components/tables/data-table";
import { DocumentNumbers } from "@/components/documents/document-numbers";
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
import { salesReturnsApi, type ReturnableSale, type ReturnableSaleListItem, type SalesReturnRefundMethod, type SalesReturnResolution } from "@/services/api/sales-returns";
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
type ReturnKind = "Products" | "Value";

export function SalesReturnWorkspace({ initialSearch = "", embedded = false, businessId, workSessionId, posClient, permissions: permissionOverride, onCashRefundConfirmed }: { initialSearch?: string; embedded?: boolean; businessId?: string; workSessionId?: string | null; posClient?: PosClient; permissions?: string[]; onCashRefundConfirmed?: () => void | Promise<void> }) {
  const storedPermissions = useAuthStore((state) => state.user?.permissions ?? []);
  const permissions = new Set(permissionOverride ?? storedPermissions);
  const canCreate = permissions.has("sales.returns.create");
  const canRead = permissions.has("sales.returns.read");
  const [editorOpen, setEditorOpen] = useState(false);
  const tenantId = useTenantContextStore(state => state.selectedTenantId);
  const selectedBusinessId = useBusinessContextStore(state => state.selectedBusinessId);
  const resolvedBusinessId = businessId || selectedBusinessId;
  const runtime = posClient && businessId
    ? { client: posClient, context: { businessId, workSessionId: workSessionId ?? null } satisfies PosSalesReturnContext } satisfies PosSalesReturnRuntime
    : undefined;

  return <div className={embedded ? "space-y-4" : "space-y-6"}>
    <header className="flex flex-wrap items-end justify-between gap-4">
      {!embedded && <h1 className="text-3xl font-semibold tracking-tight">Devoluciones de venta</h1>}
      {canCreate && <Button className={embedded ? "ml-auto" : undefined} disabled={!resolvedBusinessId} onClick={() => setEditorOpen(true)}>Nueva devolución</Button>}
    </header>
    {!canCreate && !canRead && <p role="alert">No tienes permiso para consultar devoluciones.</p>}
    {canRead && <section aria-label="Devoluciones realizadas">
      <SalesReturnHistory key={`${tenantId}:${resolvedBusinessId}`} businessId={resolvedBusinessId} runtime={runtime} />
    </section>}
    {editorOpen && canCreate && resolvedBusinessId && <NewSalesReturn
      key={`${tenantId}:${resolvedBusinessId}`} initialSearch={initialSearch} businessId={resolvedBusinessId}
      runtime={runtime} onCashRefundConfirmed={onCashRefundConfirmed} onClose={() => setEditorOpen(false)} />}
  </div>;
}

function NewSalesReturn({ initialSearch, businessId, runtime, onCashRefundConfirmed, onClose }: {
  initialSearch: string; businessId: string; runtime?: PosSalesReturnRuntime;
  onCashRefundConfirmed?: () => void | Promise<void>; onClose: () => void;
}) {
  const [page, setPage] = useState(1);
  const [pageSize, setPageSize] = useState(20);
  const [search, setSearch] = useState(initialSearch);
  const [customer, setCustomer] = useState("");
  const [from, setFrom] = useState("");
  const [to, setTo] = useState("");
  const [onlyAvailable, setOnlyAvailable] = useState(true);
  const [selected, setSelected] = useState<ReturnableSale>();
  const [kind, setKind] = useState<ReturnKind>("Products");
  const [loadingSale, setLoadingSale] = useState(false);
  const [submitting, setSubmitting] = useState(false);
  const opening = useRef(false);
  const valueOnly = kind === "Value";
  const showSales = !valueOnly || !!(customer || search.trim());
  const list = useReturnableSales({
    page, pageSize, search: search.trim() || undefined,
    customerId: customer || undefined,
    from: from || undefined, to: to || undefined,
    withAvailableQuantity: kind === "Products" && onlyAvailable ? true : undefined,
  }, businessId, runtime, showSales && !selected && !loadingSale);

  const columns = useMemo<ColumnDef<ReturnableSaleListItem>[]>(() => [
    { accessorKey: "documentNumber", header: "Documento", cell: ({ row }) => <DocumentNumbers internalNumber={row.original.documentNumber} fiscalNumber={row.original.fiscalNumber} /> },
    { accessorKey: "customerName", header: "Cliente", cell: ({ row }) => <div><p>{row.original.customerName}</p><p className="text-xs text-muted-foreground">{row.original.customerIdentification}</p></div> },
    { accessorKey: "warehouseName", header: "Bodega" },
    { accessorKey: "totalAmount", header: "Venta / devuelto", cell: ({ row }) => <div><p className="font-medium">{formatCurrency(row.original.totalAmount)}</p><p className="text-xs text-muted-foreground">Devuelto {formatCurrency(row.original.returnedAmount)}</p></div> },
    { accessorKey: "issuedAt", header: "Fecha", cell: ({ row }) => formatDateTime(row.original.issuedAt) },
    ...(!valueOnly ? [{ accessorKey: "hasAvailableQuantity", header: "Productos", cell: ({ row }) => row.original.hasAvailableQuantity ? <Badge variant="secondary">Disponibles</Badge> : <Badge variant="outline">Sin cantidad disponible</Badge> } satisfies ColumnDef<ReturnableSaleListItem>] : []),
  ], [valueOnly]);

  const changeKind = (value: ReturnKind) => {
    setKind(value);
    setPage(1);
    setSearch("");
    setCustomer("");
    setFrom("");
    setTo("");
  };

  const openSale = async (item: ReturnableSaleListItem) => {
    if (opening.current) return;
    if (kind === "Products" && !item.hasAvailableQuantity) {
      toast.info("El documento ya no tiene cantidades disponibles para devolver.");
      return;
    }
    opening.current = true;
    setLoadingSale(true);
    try {
      setSelected(runtime
        ? await runtime.client.loadServerReturnableSale(runtime.context, item.documentId)
        : await salesReturnsApi.getSale(item.documentId, businessId));
    }
    catch { toast.error("No fue posible consultar el documento de venta."); }
    finally {
      opening.current = false;
      setLoadingSale(false);
    }
  };

  return <Dialog open onOpenChange={(value) => { if (!value && !submitting) onClose(); }}>
    <DialogContent showClose={!submitting} className="flex max-h-[94dvh] w-[96vw] max-w-6xl flex-col gap-0 overflow-hidden p-0">
      {selected ? <SalesReturnEditor key={selected.documentId} sale={selected} businessId={businessId}
        kind={kind} onKindChange={changeKind} runtime={runtime} onCashRefundConfirmed={onCashRefundConfirmed}
        submitting={submitting} onSubmittingChange={setSubmitting}
        onChangeDocument={() => setSelected(undefined)} onClose={onClose} /> : <>
        <DialogHeader className="shrink-0 border-b px-4 py-4 text-left sm:px-6">
          <DialogTitle className="flex items-center gap-2"><RotateCcw className="h-5 w-5 text-primary" /> Nueva devolución</DialogTitle>
          <DialogDescription>{valueOnly ? "Busca el documento de origen para ajustar su valor." :
            "Selecciona la factura o el comprobante de venta de origen."}</DialogDescription>
        </DialogHeader>
        {loadingSale ? <div role="status" className="flex min-h-40 items-center justify-center gap-2 px-4 py-8 text-sm text-muted-foreground">
          <Loader2 className="size-4 animate-spin text-primary motion-reduce:animate-none" aria-hidden="true" />
          Cargando documento de venta…
        </div> : <div className="min-h-0 flex-1 space-y-4 overflow-y-auto px-4 py-4 sm:px-6">
          <div className="grid gap-3 md:grid-cols-2 lg:grid-cols-3 md:items-end">
            <ReturnKindSelect kind={kind} onChange={changeKind} />
            <Field label="Cliente"><PartyRoleSelect role="Customer" value={customer} leadingOptions={valueOnly ? [] : [{value:"",label:"Todos los clientes"}]} placeholder={valueOnly ? "Busca un cliente" : "Seleccionar cliente"} sourceKey={`returnable-${runtime?.client.mode ?? "web"}-${businessId}`} loadPage={runtime ? (term, next, size) => runtime.client.searchServerReturnCustomers(runtime.context, term, next, size) : undefined} onChange={value => { setCustomer(value); setPage(1); }} /></Field>
            <ServerSearchInput key={kind} value={search} onSearch={(value) => { setSearch(value); setPage(1); }} isSearching={list.isFetching} placeholder={valueOnly ? "Factura, comprobante o CUFE" : "Factura, CUFE o producto"} className="self-end" />
            <Field label="Desde"><DatePicker value={from} onChange={(value) => { setFrom(value); setPage(1); }} /></Field>
            <Field label="Hasta"><DatePicker value={to} onChange={(value) => { setTo(value); setPage(1); }} /></Field>
            {kind === "Products" && <Button variant="outline" aria-pressed={onlyAvailable} className="w-fit" onClick={() => { setOnlyAvailable((value) => !value); setPage(1); }}>Solo con productos disponibles</Button>}
          </div>
          {showSales && list.isError && <section role="alert" className="flex flex-wrap items-center justify-between gap-3 rounded-xl border p-4">
            <p className="flex items-center gap-2 text-sm text-destructive"><AlertCircle className="h-4 w-4" /> No fue posible consultar los documentos de venta.</p>
            <Button variant="outline" onClick={() => void list.refetch()}>Reintentar</Button>
          </section>}
          {showSales ? <DataTable key={kind} columns={columns} data={list.isPlaceholderData && valueOnly ? [] : list.data?.items ?? []}
            isLoading={list.isLoading || (valueOnly && list.isPlaceholderData)} page={page} pageSize={pageSize}
            pageCount={list.data?.totalPages} totalItems={list.data?.totalCount} enableRowSelection={false}
            onPaginationChange={(next, size) => { setPage(next); setPageSize(size); }} onRowClick={list.isPlaceholderData ? undefined : openSale} /> :
            <p className="rounded-xl border bg-muted/40 p-4 text-sm text-muted-foreground">Busca una factura o elige un cliente para ver los documentos que puedes ajustar.</p>}
        </div>}
        <DialogFooter className="shrink-0 border-t bg-background px-6 py-4">
          <Button variant="outline" onClick={onClose}>Cancelar</Button>
        </DialogFooter>
      </>}
    </DialogContent>
  </Dialog>;
}

function SalesReturnEditor({ sale, businessId, kind, onKindChange, runtime, submitting, onSubmittingChange, onCashRefundConfirmed, onChangeDocument, onClose }: {
  sale: ReturnableSale; businessId: string; kind: ReturnKind; onKindChange: (value: ReturnKind) => void;
  runtime?: PosSalesReturnRuntime; submitting: boolean; onSubmittingChange: (value: boolean) => void;
  onCashRefundConfirmed?: () => void | Promise<void>; onChangeDocument: () => void; onClose: () => void;
}) {
  const tenantId = useTenantContextStore(state=>state.selectedTenantId);
  const needsSessionCenter = !runtime && !sale.activeCostCenterId;
  const { sole } = useSingleActiveCostCenter(tenantId, needsSessionCenter);
  const [selectedCenter, setSelectedCenter] = useState<{ id: string; label: string }>();
  const center = sale.activeCostCenterId ?? selectedCenter?.id ?? sole?.costCenterId;
  const confirm = useConfirmSalesReturn(businessId, runtime);
  const bootstrap = useQuery({queryKey:["pos-sales-return-bootstrap",runtime?.client.mode,runtime?.context.businessId,runtime?.context.workSessionId],queryFn:()=>runtime!.client.loadServerSalesReturnBootstrap(runtime!.context),enabled:!!runtime,staleTime:5*60*1000});
  const reasonsQuery = useQuery({queryKey:["business-reasons","SalesReturn"],queryFn:()=>inventoryApi.businessReasons("SalesReturn"),enabled:!runtime});
  const [reasonCode, setReasonCode] = useState("");
  const [notes, setNotes] = useState("");
  const resolutionMethods = useReferenceOptions("sales-return-resolution-method", !runtime);
  const settlementConfiguration = useQuery({queryKey:["sales-settlement-configuration"],queryFn:salesReturnsApi.settlementConfiguration,enabled:!runtime});
  const [lineSearch, setLineSearch] = useState("");
  const [resolutionMethod, setResolutionMethod] = useState<string>(sale.receivableOutstanding ? "CustomerCredit" : "Cash");
  const [originalPaymentNumber, setOriginalPaymentNumber] = useState("");
  const [bankAccountId, setBankAccountId] = useState("");
  const [settlementReference, setSettlementReference] = useState("");
  const [settlementNotes, setSettlementNotes] = useState("");
  const [transferDialogOpen, setTransferDialogOpen] = useState(false);
  const [quantities, setQuantities] = useState<Record<number, number>>({});
  const [returnCharges, setReturnCharges] = useState(false);
  const valueOnly = kind === "Value";
  const [valueAmount, setValueAmount] = useState(0);
  const retry = useRef<{ fingerprint: string; request: import("@/services/api/sales-returns").ConfirmSalesReturnRequest } | null>(null);
  const submittingRequest = useRef(false);
  const selection = calculateSalesReturnSelection(sale.lines, quantities);
  const selectedLineNumbers = new Set(selection.selectedLineNumbers);
  const chosen = sale.lines.filter((line) => selectedLineNumbers.has(line.originalLineNumber));
  const availableCharges = sale.charges.filter((charge) => !charge.isReturned &&
    (charge.expenseStatus === "Processed" || (charge.expenseStatus === "Cancelled" && charge.invoicedAmount > 0)));
  const returnedChargeAmount = !valueOnly && returnCharges
    ? availableCharges.reduce((sum, charge) => sum + charge.invoicedAmount, 0)
    : 0;
  const valueAvailable = Math.round(sale.lines.reduce((sum, line) =>
    sum + Math.max(0, line.lineTotal - (line.returnedLineTotal ?? 0)), 0) * 10_000) / 10_000;
  const hasValidSelection = valueOnly
    ? valueAmount > 0 && valueAmount <= valueAvailable
    : chosen.length > 0 && selection.isValid;
  const unroundedEstimate = valueOnly ? valueAmount : selection.estimatedTotal + returnedChargeAmount;
  const hasRoundingSnapshot = [sale.originalUnrounded, sale.originalRounding,
    sale.unroundedOutstanding, sale.remainingRounding].every(Number.isFinite);
  const estimated = hasRoundingSnapshot ? Math.round(estimateSalesReturnTotal(sale.originalUnrounded,
    sale.originalRounding, sale.unroundedOutstanding,
    sale.remainingRounding, unroundedEstimate) * 10_000) / 10_000 : 0;
  const economicResolution: SalesReturnResolution = resolutionMethod === "CustomerCredit" ? "CustomerCredit" : "Refund";
  const receivableEstimate = Math.min(estimated, Math.max(0, sale.receivableOutstanding));
  const refundEstimate = Math.max(0, Math.round((estimated - receivableEstimate) * 10_000) / 10_000);
  const refundUnavailable = economicResolution === "Refund" && hasValidSelection &&
    (refundEstimate <= 0 || (sale.refundAvailable !== undefined &&
      (sale.refundAvailable <= 0 || (!sale.hasWithholdings && refundEstimate > sale.refundAvailable))));
  const creditUnavailable = economicResolution === "CustomerCredit" &&
    (sale.receivableOutstanding <= 0 || (!sale.hasWithholdings && refundEstimate > 0));
  const reversibleCardMethods = new Set(sale.payments
    .filter(payment => ["DebitCard","CreditCard"].includes(payment.methodCode) && payment.availableAmount > 0)
    .map(payment => payment.methodCode));
  const configuredReasons = runtime ? bootstrap.data?.reasons : reasonsQuery.data;
  const visibleReasons = (configuredReasons ?? []).filter((reason) =>
    reason.code !== "RESTAURANT_PREPARED_CANCEL" || (!valueOnly && !runtime && sale.isRestaurant));
  const preparedCancellation = reasonCode === "RESTAURANT_PREPARED_CANCEL";
  const configuredResolutionMethods = runtime ? bootstrap.data?.resolutionMethods : resolutionMethods.data;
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

  const fillAvailableQuantities = () => setQuantities(Object.fromEntries(sale.lines
    .filter((line) => line.availableQuantity > 0)
    .map((line) => [line.originalLineNumber, line.availableQuantity])));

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
    if (submittingRequest.current) return;
    if (runtime && !runtime.context.workSessionId) { toast.error("Abre una sesión de caja antes de registrar la devolución."); return; }
    if (!reasonCode) { toast.error("Selecciona un motivo de devolución."); return; }
    if (!hasValidSelection) { toast.error(valueOnly ? "Revisa el valor disponible para la nota." : "Revisa las cantidades por devolver."); return; }
    if (refundUnavailable) { toast.error("El reembolso supera el valor efectivamente cobrado y disponible."); return; }
    if (economicResolution === "CustomerCredit" && (!sale.customerId || creditUnavailable)) { toast.error("El abono no puede superar el saldo pendiente de la cuenta por cobrar."); return; }
    const workSessionId: string | null = runtime?.context.workSessionId ?? null;
    if (cardRefund && !selectedCardPayment) { toast.error("Selecciona la transacción de tarjeta que se va a reversar."); return; }
    if (cardRefund && !sale.hasWithholdings && refundEstimate > (selectedCardPayment?.availableAmount ?? 0)) { toast.error("El valor supera el saldo de la transacción seleccionada."); return; }
    const selectedBankAccountId = bankAccountId || principalBankAccountId;
    if (transferRefund && !settlementReference.trim()) { toast.error("Registra la referencia de la transferencia."); setTransferDialogOpen(true); return; }
    if (transferRefund && accountingEnabled && !selectedBankAccountId) { toast.error("Configura o selecciona la cuenta bancaria de salida."); return; }
    if (!runtime && !center) { toast.error("Selecciona un centro de costo activo."); return; }
    submittingRequest.current = true;
    onSubmittingChange(true);
    try {
      const draft: import("@/services/api/sales-returns").ConfirmSalesReturnRequest = {
        returnId: "", businessId, warehouseId: sale.warehouseId,
        originalDocumentId: sale.documentId, returnedAt: "",
        returnScopeCode: "Partial" as const,
        economicResolution, refundMethodCode: economicResolution === "Refund" ? resolutionMethod as SalesReturnRefundMethod : null,
        valueAdjustmentAmount: valueOnly ? valueAmount : undefined,
        expectedReceivableOutstanding: sale.receivableOutstanding,
        localRefundAmount: runtime?.client.mode === "edge" && economicResolution === "Refund" ? refundEstimate : undefined,
        reasonDescription: configuredReasons?.find(reason => reason.code === reasonCode)?.name ?? reasonCode,
        reasonCode, notes: notes.trim() || null,
        workSessionId, originalPaymentNumber: cardRefund && !selectedCardPayment?.originalDispatchPaymentId ? selectedCardPayment?.paymentNumber ?? null : null,
        originalDispatchPaymentId: cardRefund ? selectedCardPayment?.originalDispatchPaymentId ?? null : null,
        bankAccountId: transferRefund && accountingEnabled ? selectedBankAccountId : null,
        settlementReference: transferRefund ? settlementReference.trim() : null,
        settlementNotes: transferRefund ? settlementNotes.trim() || null : null,
        returnedChargeIds: !valueOnly && returnCharges
          ? availableCharges.map((charge) => charge.appliedChargeId)
          : [],
        lines: valueOnly ? [] : chosen.map((line) => ({ originalLineNumber: line.originalLineNumber,
          quantity: quantities[line.originalLineNumber],
          inventoryDisposition: preparedCancellation ? "NotReturned" as const : "Sellable" as const })),
      };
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
      toast.success(`${valueOnly ? "Nota crédito" : "Devolución"} ${result.documentNumber} registrada.`);
      if (resolutionMethod === "Cash") await onCashRefundConfirmed?.();
      onClose();
    } catch (error) { toast.error(error instanceof Error ? error.message : "No fue posible confirmar la devolución."); }
    finally {
      submittingRequest.current = false;
      onSubmittingChange(false);
    }
  };

  return <>
      <DialogHeader className="shrink-0 border-b px-4 py-4 text-left sm:px-6">
        <DialogTitle className="flex items-center gap-2"><RotateCcw className="h-5 w-5 text-primary" /> {valueOnly ? "Nueva nota crédito por valor" : "Nueva devolución"}</DialogTitle>
        <DialogDescription>{sale.documentNumber}{sale.fiscalNumber ? ` · DIAN ${sale.fiscalNumber}` : ""} · {sale.customerName} · {sale.warehouseName}</DialogDescription>
        <div className="flex flex-wrap gap-x-5 gap-y-1 text-sm text-muted-foreground">
          <p>Tratamiento fiscal <strong className="text-foreground">{sale.fiscalNumber ? "Nota crédito electrónica" : valueOnly ? "Nota crédito interna" : "Devolución interna"}</strong></p>
        </div>
      </DialogHeader>
      <div className="min-h-0 flex-1 space-y-4 overflow-y-auto px-4 py-4 sm:px-6">
        <section className="grid items-start gap-4 sm:grid-cols-2 lg:grid-cols-3">
          <ReturnKindSelect kind={kind} disabled={submitting} valueUnavailable={valueAvailable <= 0} onChange={(value) => {
            onKindChange(value);
            if (preparedCancellation) setReasonCode("");
          }} />
          <Field label="Motivo"><Select value={reasonCode} onValueChange={setReasonCode}><SelectTrigger><SelectValue placeholder="Selecciona un motivo" /></SelectTrigger><SelectContent>{visibleReasons.map(item => <SelectItem key={item.inventoryReasonId} value={item.code}>{item.name}</SelectItem>)}</SelectContent></Select></Field>
          <Field label="Centro de costo">
            {needsSessionCenter ? <>
              <CostCenterSelect value={center ?? null} selected={selectedCenter ? undefined : sole}
                selectedName={selectedCenter?.label} disabled={submitting} ariaLabel="Centro de costo"
                onChange={(id, row) => setSelectedCenter(id && row ? { id, label: `${row.code} · ${row.name}` } : undefined)} />
              <p className="text-xs text-muted-foreground">
                {sale.costCenterLabel ? `Centro original: ${sale.costCenterLabel}. Elige un centro activo para la sesión.`
                  : "La venta no tiene centro registrado. Elige uno para la sesión de caja."}
              </p>
            </> : <Select disabled>
              <SelectTrigger aria-label="Centro de costo" className="w-full">
                <SelectValue placeholder={sale.costCenterLabel ?? "Sin centro registrado"} />
              </SelectTrigger>
            </Select>}
          </Field>
          <Field label="Cómo devolver el valor"><Select value={resolutionMethod} onValueChange={changeResolutionMethod}><SelectTrigger><SelectValue placeholder={resolutionMethodsLoading ? "Cargando opciones…" : "Selecciona"} /></SelectTrigger><SelectContent>{availableMethods.map(method => <SelectItem key={method.id} value={method.code} disabled={method.code === "CustomerCredit" && sale.receivableOutstanding <= 0}>{method.label}{method.code === "CustomerCredit" && sale.receivableOutstanding <= 0 ? " · sin saldo" : ""}</SelectItem>)}</SelectContent></Select></Field>
          {cardRefund && <Field label="Pago de tarjeta por reversar"><Select value={originalPaymentNumber} onValueChange={setOriginalPaymentNumber}><SelectTrigger><SelectValue placeholder="Selecciona la transacción original" /></SelectTrigger><SelectContent>{cardPayments.map(payment => <SelectItem key={payment.originalDispatchPaymentId??payment.paymentNumber} value={payment.originalDispatchPaymentId??String(payment.paymentNumber)}>{payment.cardFranchiseCode ?? payment.methodCode} · {payment.approvalNumber ?? `pago ${payment.paymentNumber}`} · disponible {formatCurrency(payment.availableAmount)}</SelectItem>)}</SelectContent></Select></Field>}
          {transferRefund && <Field label="Transferencia"><Button type="button" variant="outline" className="w-full justify-start" onClick={() => setTransferDialogOpen(true)}><Landmark className="mr-2 h-4 w-4"/>{settlementReference ? `${accountingEnabled ? `${bankAccounts.find(account => account.bankAccountId === (bankAccountId || principalBankAccountId))?.displayName ?? "Cuenta"} · ` : ""}${settlementReference}` : "Registrar cuenta y soporte"}</Button></Field>}
        </section>
        {valueOnly ? <div className="max-w-sm space-y-2">
          <Field label="Valor de la nota crédito"><FormattedNumberInput ariaLabel="Valor de la nota crédito" maximumFractionDigits={2} value={valueAmount || ""} onValueChange={(amount) => setValueAmount(amount ?? 0)} /></Field>
          <p className="text-sm text-muted-foreground">Disponible {formatCurrency(valueAvailable)}, con impuestos incluidos.</p>
          {valueAmount > valueAvailable && <p role="alert" className="text-sm text-destructive">El valor supera el importe disponible de la venta.</p>}
        </div> : <>
        {preparedCancellation && <p className="rounded-xl border border-amber-300 bg-amber-50 p-3 text-sm text-amber-950 dark:border-amber-800 dark:bg-amber-950/40 dark:text-amber-100">Los productos seleccionados ya se prepararon y se descartaron. La devolución corrige el cobro y reclasifica su costo como pérdida; no devuelve ingredientes ni producto terminado al inventario.</p>}
        <div className="flex flex-col gap-3 sm:flex-row sm:items-end">
          <div className="min-w-0 flex-1">
            <Field label="Buscar producto en la factura"><div className="relative"><Search className="pointer-events-none absolute left-3 top-2.5 h-4 w-4 text-muted-foreground" /><Input className="pl-9" value={lineSearch} onChange={(event) => setLineSearch(event.target.value)} placeholder="Nombre, código, referencia o código de barras" /></div></Field>
          </div>
          <Button type="button" variant="outline" onClick={fillAvailableQuantities}>Devolver todo lo disponible</Button>
        </div>
        <div className="overflow-auto rounded-2xl border" style={{ maxHeight: `${PRODUCT_GRID_HEADER_HEIGHT_REM + DEFAULT_VISIBLE_PRODUCT_LINES * PRODUCT_GRID_LINE_HEIGHT_REM}rem` }}>
          <div>
            <div className="sticky top-0 z-10 hidden grid-cols-[minmax(12rem,1fr)_4rem_5rem_7rem_7rem_7rem] gap-3 bg-muted px-4 py-3 text-xs font-semibold uppercase tracking-wide text-muted-foreground lg:grid">
              <span>Producto</span><span>Vendido</span><span>Disponible</span><span className="text-right">Precio comprado</span><span>Devolver</span><span className="text-right">Total</span>
            </div>
            {visibleLines.map((line) => <article key={line.originalLineNumber} aria-label={line.description} className="grid min-h-[4.25rem] grid-cols-2 items-center gap-3 border-b px-4 py-3 last:border-b-0 lg:grid-cols-[minmax(12rem,1fr)_4rem_5rem_7rem_7rem_7rem]">
              <div className="col-span-2 lg:col-span-1"><p className="font-medium">{line.description}</p><p className="text-xs text-muted-foreground">{line.productCode}{line.reference ? ` · ${line.reference}` : ""} · IVA {line.taxRate}%</p></div>
              <div><span className="block text-xs text-muted-foreground lg:sr-only">Vendido</span>{line.soldQuantity}</div>
              <div><span className="block text-xs text-muted-foreground lg:sr-only">Disponible</span><span className="font-semibold text-primary">{line.availableQuantity}</span></div>
              <div className="lg:text-right"><span className="block text-xs text-muted-foreground lg:sr-only">Precio comprado</span><span className="font-medium tabular-nums">{formatCurrency(salesReturnPurchasedUnitPrice(line))}</span></div>
              <div><span className="block text-xs text-muted-foreground lg:sr-only">Devolver</span><FormattedNumberInput ariaLabel={`Cantidad a devolver de ${line.description}`} maximumFractionDigits={6} disabled={line.availableQuantity <= 0} value={quantities[line.originalLineNumber] || ""} onValueChange={(amount) => setQuantities((current) => ({ ...current, [line.originalLineNumber]: amount ?? 0 }))} /></div>
              <div className="col-span-2 text-right lg:col-span-1"><span className="mr-2 text-xs text-muted-foreground lg:sr-only">Total</span><span className="font-semibold tabular-nums">{formatCurrency(selection.lineTotals[line.originalLineNumber] ?? 0)}</span></div>
            </article>)}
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
        </>}
        <Card className="ml-auto w-full border-primary/20 bg-primary/5 sm:max-w-sm"><CardContent className="space-y-2 p-4">
          <div className="flex items-center justify-between gap-6"><div><p className="text-xs uppercase tracking-wide text-muted-foreground">Valor estimado</p><p className="text-xs text-muted-foreground">{sale.hasWithholdings ? "El neto se calcula con las retenciones de la venta original." : hasRoundingSnapshot ? "El servidor conserva el redondeo original." : "Actualiza la aplicación para consultar el valor exacto."}</p></div><p className="shrink-0 text-right text-2xl font-semibold tabular-nums">{hasRoundingSnapshot ? formatCurrency(estimated) : "—"}</p></div>
          {economicResolution === "Refund" && sale.refundAvailable !== undefined && <p className="text-sm">Disponible para reembolsar <strong>{formatCurrency(sale.refundAvailable)}</strong></p>}
          {hasValidSelection && !sale.hasWithholdings && <>
            <div className="flex justify-between gap-3 text-sm"><span>A cartera</span><strong>{formatCurrency(receivableEstimate)}</strong></div>
            <div className="flex justify-between gap-3 text-sm"><span>A reembolsar</span><strong>{formatCurrency(refundEstimate)}</strong></div>
          </>}
          {refundUnavailable && <p role="alert" className="text-sm text-destructive">{refundEstimate <= 0 ? "Todo el importe aplica a cartera. Selecciona Abono a cartera." : "El reembolso supera lo cobrado y disponible."}</p>}
          {creditUnavailable && hasValidSelection && <p role="alert" className="text-sm text-destructive">Selecciona un medio para reembolsar la parte que excede el saldo de cartera.</p>}
        </CardContent></Card>
        <Field label="Notas internas (opcional)"><Textarea className="min-h-24" maxLength={1000} value={notes} onChange={(event) => setNotes(event.target.value)} /></Field>
      </div>
      <DialogFooter className="shrink-0 border-t bg-background px-6 py-4">
        <Button variant="ghost" disabled={submitting} className="sm:mr-auto" onClick={onChangeDocument}>Cambiar documento</Button>
        <Button variant="outline" disabled={submitting} onClick={onClose}>Cancelar</Button>
        <Button disabled={(!runtime && !center) || !hasRoundingSnapshot || !reasonCode || !hasValidSelection || refundUnavailable || creditUnavailable || submitting}
          onClick={submit}><RotateCcw className="mr-2 h-4 w-4" /> {confirm.isPending ? "Confirmando…" : submitting ? "Preparando sesión…" : valueOnly ? "Confirmar nota crédito" : "Confirmar devolución"}</Button>
      </DialogFooter>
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
  </>;
}

function Field({ label, children }: { label: string; children: React.ReactNode }) { return <div className="space-y-2"><Label>{label}</Label>{children}</div>; }

function ReturnKindSelect({ kind, onChange, disabled, valueUnavailable }: {
  kind: ReturnKind; onChange: (value: ReturnKind) => void; disabled?: boolean; valueUnavailable?: boolean;
}) {
  return <Field label="Tipo de devolución">
    <Select value={kind} disabled={disabled} onValueChange={onChange}>
      <SelectTrigger aria-label="Tipo de devolución" className="w-full"><SelectValue /></SelectTrigger>
      <SelectContent>
        <SelectItem value="Products">Devolución de productos</SelectItem>
        <SelectItem value="Value" disabled={valueUnavailable}>Nota crédito por valor</SelectItem>
      </SelectContent>
    </Select>
  </Field>;
}

