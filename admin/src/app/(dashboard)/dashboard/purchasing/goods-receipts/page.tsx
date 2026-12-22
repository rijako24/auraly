"use client";

import { DocumentNumbers } from "@/components/documents/document-numbers";

import { useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent } from "react";
import { useRouter } from "next/navigation";
import type { ColumnDef } from "@tanstack/react-table";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import {
  ArchiveRestore, Barcode, ChevronDown, CircleAlert, CircleDollarSign, FileText, PackagePlus, Plus, Save,
  RefreshCw, Search, Trash2, Truck, Warehouse,
} from "lucide-react";
import { toast } from "sonner";
import { DataTable } from "@/components/tables/data-table";
import { ServerSearchInput } from "@/components/tables/server-search-input";
import { type PartyRoleSelection } from "@/components/parties/party-role-select";
import { SupplierSiteSelect, type SupplierSiteSelection } from "@/components/parties/supplier-site-select";
import { allowedPurchaseEvidenceTypes } from "@/lib/purchase-evidence-policy";
import { GoodsReceiptVoucherDialog } from "@/components/purchasing/goods-receipt-voucher-dialog";
import { SupplierChangeConfirmationDialog } from "@/components/purchasing/supplier-change-confirmation-dialog";
import { PurchaseLineUnit } from "@/components/purchasing/purchase-line-unit";
import { DianQuotaNotice } from "@/components/fiscal/dian-quota-notice";
import { AccountingDocumentDialog } from "@/components/accounting/accounting-document-dialog";
import { PortfolioPaymentWizard } from "@/components/payments/portfolio-payment-wizard";
import { DocumentProcessingActions } from "@/components/accounting/document-processing-actions";
import { PaymentActionMenu } from "@/components/payments/payment-action-menu";
import { ReportViewer } from "@/components/reports/report-viewer";
import { Badge } from "@/components/ui/badge";
import { Checkbox } from "@/components/ui/checkbox";
import { Button } from "@/components/ui/button";
import { Card, CardContent } from "@/components/ui/card";
import {
  Dialog, DialogContent, DialogDescription, DialogFooter,
  DialogHeader, DialogTitle,
} from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { FormattedNumberInput } from "@/components/ui/formatted-number-input";
import { DatePicker } from "@/components/ui/date-picker";
import { Label } from "@/components/ui/label";
import {
  Select, SelectContent, SelectItem, SelectTrigger, SelectValue,
} from "@/components/ui/select";
import { Textarea } from "@/components/ui/textarea";
import { Tooltip, TooltipContent, TooltipProvider, TooltipTrigger } from "@/components/ui/tooltip";
import {
  useConfirmGoodsReceipt, useDeleteGoodsReceiptDraft,
  useGoodsReceiptOptions, useGoodsReceiptProducts, useGoodsReceipts,
  useSaveGoodsReceiptDraft, useSelectSupplierProduct,
} from "@/hooks/use-goods-receipts";
import {
  goodsReceiptsApi, type GoodsReceiptDetail, type GoodsReceiptDraft, type GoodsReceiptLine,
  type GoodsReceiptListItem,
  type GoodsReceiptPage, type GoodsReceiptProduct, type GoodsReceiptStatus,
  type SaveGoodsReceiptDraftRequest, type PurchaseEvidenceType, type GoodsReceiptCostDocument,
  type PurchaseCostAllocationMethod, type PurchaseCostKind, type GoodsReceiptVoucherCost,
  type GoodsReceiptFinancialDiscount,
} from "@/services/api/goods-receipts";
import { useAuthStore } from "@/stores/auth-store";
import { taxationApi, type WithholdingAdjustment } from "@/services/api/taxation";
import { rateLabel } from "@/lib/manual-withholdings";
import { useSupplierWithholdings, WithholdingAdjustmentEditor } from "@/components/taxation/withholding-adjustment-editor";
import { useBusinessContextStore } from "@/stores/business-context-store";
import { CostCenterSelect, useCostCenterLabels, useSingleActiveCostCenter } from "@/components/accounting/cost-center-select";
import { useTenantContextStore } from "@/stores/tenant-context-store";
import { useReferenceOptions } from "@/hooks/use-reference-options";
import { formatCurrency } from "@/lib/utils";
import { useBusinessDates } from "@/hooks/use-business-dates";
import { accountingDateAtNoon, addCalendarDays, businessDateTimeAt, businessDateInput, proposedAccountingDate } from "@/lib/accounting-document-date";
import { accountingStatusLabel, businessStatusLabel } from "@/lib/accounting-labels";
import { partiesApi } from "@/services/api/parties";
import { useTenantCommercialSubscription } from "@/hooks/use-tenants";
import { fiscalDocumentsApi } from "@/services/api/fiscal-documents";
import { purchaseOrdersApi } from "@/services/api/purchase-orders";
import { useActiveProductOptionScroll } from "@/components/products/use-active-product-option-scroll";
import {
  calculateBaseQuantity, restoredSupplierTax, calculateGoodsReceiptDiscount, calculateGoodsReceiptLine, calculateGoodsReceiptTotals, goodsReceiptUnitLabel,
  nextGoodsReceiptEditorTarget, previewGoodsReceiptPurchaseCosts, shouldShowLandedUnitCost, summarizeGoodsReceipt,
  type GoodsReceiptEditorField,
} from "@/lib/goods-receipt-calculator";
import {
  goodsReceiptDraftKey, loadGoodsReceiptDraft, removeGoodsReceiptDraft, saveGoodsReceiptDraft,
} from "@/lib/purchasing-draft-store";
import { createLocalDraftCoordinator } from "@/lib/local-draft-coordinator";
import {
  discardGoodsReceiptDraft,
  goodsReceiptConfirmationReceivedAt,
} from "@/lib/goods-receipt-confirmation";

type PendingSupplierChange = { supplier?: SupplierSiteSelection };
type GoodsReceiptCostLine = GoodsReceiptCostDocument["lines"][number];

type EditorDraft = {
  costEditOfReceiptId?: string; baseCostRevisionNumber?: number; originalCostCenterId?: string | null;
  lastLineNumber?: number;
  originalPurchaseEvidenceType?: PurchaseEvidenceType;
  originalReceivedAt?: string;
  costEditRevisionId?: string;
  costEditSupplierName?: string;
  existingCostDocumentIds?: string[];
  originalVoucherCosts?: GoodsReceiptVoucherCost[];
  costCenterId?: string | null;
  draftId: string; warehouseId: string; supplierId: string; partySiteId: string;
  supplierInvoiceNumber: string; supplierInvoiceDate: string; receivedAt: string;
  purchaseEvidenceType: PurchaseEvidenceType | "";
  dueDate: string; notes: string;
  withholdingConceptCode: string; withholdingJurisdictionCode: string;
  withholdingAdjustments?: WithholdingAdjustment[];
  lines: GoodsReceiptLine[]; concurrencyToken: string | null;
  purchaseOrderId: string;
  purchaseOrderAmendment?: number | null;
  currencyCode: string; exchangeRate: number; exchangeRateDate: string; exchangeRateSource: string;
  additionalCostDocuments: GoodsReceiptCostDocument[];
  referencedCostDocuments: GoodsReceiptVoucherCost[];
  financialDiscount: GoodsReceiptFinancialDiscount | null;
  pendingCostDocument?: GoodsReceiptCostDocument | null;
};

const statusLabels: Record<GoodsReceiptStatus, string> = {
  Draft: "Borrador", Accepted: "En proceso", Processed: "Procesada",
};
const purchaseTaxTreatmentLabels: Record<string, string> = {
  DeductibleInputVat: "IVA descontable",
  CapitalizedCost: "Mayor valor del costo",
  NotApplicable: "No aplica",
};
const purchaseEvidenceLabels: Record<string, string> = {
  SupplierElectronicInvoice: "Factura electrónica del proveedor",
  BuyerElectronicSupportDocument: "Documento soporte electrónico",
  InternalReceiptVoucher: "Comprobante interno",
  ForeignCommercialInvoice: "Factura comercial del exterior",
  ImportDeclaration: "Declaración de importación",
};
const withDerivedWeight = (line: GoodsReceiptLine): GoodsReceiptLine =>
  line.unitGrossWeightKg && line.unitGrossWeightKg > 0
    ? { ...line, totalGrossWeightKg: Math.round(line.quantity * line.unitGrossWeightKg * 1_000_000) / 1_000_000 }
    : line;
export default function GoodsReceiptsPage() {
  const tenantId = useTenantContextStore(state => state.selectedTenantId);
  const businessId = useBusinessContextStore(state => state.selectedBusinessId);
  return <GoodsReceiptsWorkspace key={`${tenantId}:${businessId}`} tenantId={tenantId} businessId={businessId} />;
}

function GoodsReceiptsWorkspace({ tenantId, businessId }: { tenantId: string | null; businessId: string | null }) {
  const { timeZone, formatDateTime } = useBusinessDates(businessId);
  const router = useRouter();
  const userId = useAuthStore((state) => state.user?.userId);
  const permissions = useAuthStore((state) => new Set(state.user?.permissions ?? []));
  const canPayVoucher = permissions.has("accounting.read") && permissions.has("accounting.manual.create");
  const canPayDirect = permissions.has("payables.payments.create");
  const queryClient = useQueryClient();
  const canCreate = permissions.has("purchasing.goods-receipts.create");
  const canConfirm = permissions.has("purchasing.goods-receipts.confirm");
  const canAssociateProducts = permissions.has("catalog.costs.manage");
  const canAdjustWithholdings = permissions.has("commerce.taxation.withholdings.manage");
  const [page, setPage] = useState(1);
  const [pageSize, setPageSize] = useState(25);
  const [search, setSearch] = useState("");
  const [status, setStatus] = useState<GoodsReceiptStatus | "all">("all");
  const [editor, setEditor] = useState<EditorDraft>();
  const [detail, setDetail] = useState<GoodsReceiptDetail>();
  const [paymentTarget, setPaymentTarget] = useState<GoodsReceiptDetail>();
  const [paymentLoadingId, setPaymentLoadingId] = useState<string>();
  const paymentLoading = useRef(false);
  const loadDetail = useCallback((documentId: string) => queryClient.fetchQuery({
    queryKey: ["goods-receipt-detail", tenantId, businessId, documentId],
    queryFn: () => goodsReceiptsApi.getDetail(documentId),
    staleTime: 0,
    retry: false,
  }), [queryClient, tenantId, businessId]);
  const openDirectPayment = useCallback(async (documentId: string) => {
    if (paymentLoading.current) return;
    paymentLoading.current = true; setPaymentLoadingId(documentId);
    try {
      // The list does not carry the supplier site. Read the selected source once,
      // only after choosing direct payment, through its existing detail adapter.
      const receipt = await loadDetail(documentId);
      if (receipt.status !== "Processed" || !receipt.payable || receipt.payable.status === "Cancelled" ||
        receipt.payable.outstandingAmount <= 0 || receipt.payable.currencyCode !== "COP")
        throw new Error("La compra ya no tiene una obligación disponible para pagar en COP.");
      setPaymentTarget(receipt);
    } catch (error) { toast.error(error instanceof Error ? error.message : "No fue posible preparar el pago."); }
    finally { paymentLoading.current = false; setPaymentLoadingId(undefined); }
  }, [loadDetail]);
  useEffect(() => {
    if (!businessId) return;
    const receiptId = new URLSearchParams(window.location.search).get("receiptId");
    if (!receiptId) return;
    let active = true;
    void loadDetail(receiptId).then(value => {
      if (active) setDetail(value);
    }).catch(() => {
      if (active) toast.error("No fue posible consultar la recepción de compra.");
    });
    return () => { active = false; };
  }, [businessId, loadDetail]);
  const list = useGoodsReceipts({
    page, pageSize, search: search.trim() || undefined,
    status: status === "all" ? undefined : status,
  });
  const localDraftKey = businessId && userId ? goodsReceiptDraftKey(userId, businessId) : null;
  const legacyLocalDraftKey = businessId ? `auraly.goods-receipt.entry.${businessId}` : null;
  const localStorageFailureShown = useRef(false);
  const localDrafts = useMemo(() => createLocalDraftCoordinator<EditorDraft>({
    load: key => loadGoodsReceiptDraft<EditorDraft>(key),
    save: saveGoodsReceiptDraft,
    remove: removeGoodsReceiptDraft,
  }, () => {
    if (localStorageFailureShown.current) return;
    localStorageFailureShown.current = true;
    toast.error("No fue posible guardar la recuperación automática en este dispositivo.");
  }), []);
  useEffect(() => () => { void localDrafts.flushAll().catch(() => {
    toast.error("No fue posible guardar la recuperación local de esta recepción.");
  }); }, [localDrafts]);

  const rememberLocalDraft = (next: EditorDraft) => {
    setEditor(next);
    if (localDraftKey && !next.costEditOfReceiptId) localDrafts.update(localDraftKey, next);
  };
  const clearLocalDraft = async () => {
    if (editor?.costEditOfReceiptId) {
      setEditor(undefined);
      return;
    }
    if (!localDraftKey) {
      setEditor(undefined);
      return;
    }
    try {
      await localDrafts.remove(localDraftKey);
      setEditor(undefined);
    } catch (error) {
      toast.error("No fue posible limpiar la recuperación local de esta recepción.");
      throw error;
    }
  };

  const columns = useMemo<ColumnDef<GoodsReceiptListItem>[]>(() => {
    const definitions: ColumnDef<GoodsReceiptListItem>[] = [
    {
      accessorKey: "documentNumber", header: "Documento",
      cell: ({ row }) => <div>
        <DocumentNumbers internalNumber={row.original.documentNumber??"Borrador sin numerar"} fiscalNumber={row.original.fiscalNumber}/>
        <p className="text-xs text-muted-foreground">
          {row.original.supplierInvoiceNumber
            ? `Factura proveedor ${row.original.supplierInvoiceNumber}`
            : purchaseEvidenceLabels[row.original.purchaseEvidenceType ?? ""] ?? "Tipo por seleccionar"}
        </p>
      </div>,
    },
    {
      accessorKey: "supplierName", header: "Proveedor",
      cell: ({ row }) => row.original.supplierName ?? "Por seleccionar",
    },
    {
      accessorKey: "warehouseName", header: "Bodega",
      cell: ({ row }) => row.original.warehouseName ?? "Por seleccionar",
    },
    {
      accessorKey: "grandTotal", header: "Total",
      cell: ({ row }) => formatCurrency(row.original.grandTotal),
    },
    {
      accessorKey: "status", header: "Estado",
      cell: ({ row }) => <Badge variant={row.original.status === "Processed" && !row.original.correctionPending ? "secondary" : "outline"}>
        {row.original.correctionPending ? "Procesando cambios" : statusLabels[row.original.status]}
      </Badge>,
    },
    {
      accessorKey: "updatedAt", header: "Actualizada",
      cell: ({ row }) => formatDateTime(row.original.updatedAt),
    },
    ];
    definitions.push({id:"processing",header:"Contabilidad / DIAN",cell:({row})=><DocumentProcessingActions key={row.original.documentId}
      documentId={row.original.documentId} accountingStatus={row.original.accountingStatus} accountingErrorMessage={row.original.accountingErrorMessage}
      accountingRetryQueued={row.original.accountingRetryQueued}
      fiscalStatus={row.original.fiscalStatus} fiscalErrorMessage={row.original.fiscalErrorMessage}
      onRefreshAccounting={list.refetch}
      onChanged={value=>queryClient.setQueriesData<GoodsReceiptPage>({queryKey:["goods-receipts",businessId]},current=>current?{...current,items:current.items.map(item=>item.documentId===row.original.documentId?{...item,...value}:item)}:current)}/>});
    if (canPayDirect || canPayVoucher) definitions.push({
      id: "payment", header: "Pago",
      cell: ({ row }) => row.original.status === "Processed" && row.original.payableId &&
        row.original.payableStatus !== "Cancelled" && (row.original.outstandingAmount ?? 0) > 0 ?
        <PaymentActionMenu direction="payable" size="sm" variant="outline" disabled={row.original.currencyCode !== "COP" || !!paymentLoadingId}
          ariaLabel={`Pagar compra ${row.original.documentNumber}`}
          busy={paymentLoadingId === row.original.documentId}
          onDirect={canPayDirect ? () => void openDirectPayment(row.original.documentId) : undefined}
          onVoucher={canPayVoucher ? () => router.push(`/dashboard/financial-traceability?new=1&payable=${row.original.payableId}`) : undefined}/> : null,
    });
    return definitions;
  }, [formatDateTime, canPayVoucher, canPayDirect, paymentLoadingId, openDirectPayment, router, queryClient, businessId, list.refetch]);

  const newEntry = async () => {
    if (!businessId || !localDraftKey) return;
    try {
      let stored = await localDrafts.load(localDraftKey);
      if (!stored && legacyLocalDraftKey) {
        const legacy = localStorage.getItem(legacyLocalDraftKey);
        if (legacy) {
          stored = { ...emptyDraft(timeZone), ...JSON.parse(legacy) as Partial<EditorDraft> };
          await saveGoodsReceiptDraft(localDraftKey, stored);
          localStorage.removeItem(legacyLocalDraftKey);
        }
      }
      if (stored) {
        setEditor({ ...emptyDraft(timeZone), ...stored,
          referencedCostDocuments: stored.referencedCostDocuments ?? [],
          additionalCostDocuments: (stored.additionalCostDocuments ?? []).map(openDraftCostDocument),
          pendingCostDocument: stored.pendingCostDocument ? openDraftCostDocument(stored.pendingCostDocument) : null });
        return;
      }
    } catch {
      toast.error("No fue posible recuperar la captura guardada en este dispositivo.");
      return;
    }
    rememberLocalDraft(emptyDraft(timeZone));
  };

  const openEntry = async (item: GoodsReceiptListItem) => {
    try {
      if (item.status === "Draft") {
        rememberLocalDraft(fromDraft(await goodsReceiptsApi.getDraft(item.documentId), timeZone));
      } else {
        setDetail(await loadDetail(item.documentId));
      }
    } catch {
      toast.error(item.status === "Draft"
        ? "No fue posible recuperar el borrador."
        : "No fue posible consultar el detalle de la entrada.");
    }
  };

  const openCostEdit = async () => {
    if (!detail) return;
    try {
      const state = await goodsReceiptsApi.getCostEditState(detail.documentId);
      const draft = state.draft
        ? { ...fromDraft(state.draft, timeZone), costEditSupplierName: detail.supplierName,
            existingCostDocumentIds: (detail.additionalCostDocuments ?? []).map(document => document.costDocumentId) }
        : fromDetailForCostEdit(detail, state.baseCostRevisionNumber, timeZone);
      rememberLocalDraft({ ...draft, lastLineNumber: state.lastLineNumber,
        originalPurchaseEvidenceType: detail.purchaseEvidenceType, originalCostCenterId: detail.costCenterId,
        originalVoucherCosts: detail.referencedCostDocuments ?? undefined });
      setDetail(undefined);
    } catch (error) {
      toast.error(apiErrorMessage(error, "No fue posible abrir la edición de costos."));
    }
  };

  return <div className="space-y-6">
    <header className="flex flex-col justify-between gap-4 lg:flex-row lg:items-end">
      <div>
        <p className="text-sm font-medium text-primary">Compras e inventario</p>
        <h1 className="text-3xl font-semibold tracking-tight">Recepción de compra</h1>
        <p className="mt-1 max-w-3xl text-muted-foreground">
          Recibe productos por proveedor. Al confirmar, el motor actualiza inventario,
          costo promedio, cuenta por pagar y propuesta de precio en el orden del negocio.
        </p>
      </div>
      <div className="flex shrink-0 flex-wrap gap-2">
        <Button variant="outline" aria-label="Actualizar recepciones" disabled={!businessId || list.isFetching}
          onClick={() => void list.refetch({ cancelRefetch: false })}>
          <RefreshCw className={list.isFetching ? "size-4 motion-safe:animate-spin" : "size-4"} aria-hidden="true" />
          Actualizar
        </Button>
        {canCreate && <Button onClick={() => void newEntry()}><Plus className="mr-2 h-4 w-4" /> Nueva compra</Button>}
      </div>
    </header>

    <section className="grid gap-3 md:grid-cols-3">
      <Summary icon={PackagePlus} label="Documentos encontrados" value={String(list.data?.totalCount ?? 0)} />
      <Summary icon={Warehouse} label="Movimiento" value="Inventario y costo" />
      <Summary icon={CircleDollarSign} label="Resultado" value="Cuenta por pagar" />
    </section>

    <section className="grid gap-3 rounded-2xl border bg-card p-4 md:grid-cols-[minmax(0,1fr)_14rem]">
      <ServerSearchInput value={search} onSearch={(value) => { setSearch(value); setPage(1); }} isSearching={list.isFetching} placeholder="Documento, proveedor, factura o bodega" />
      <Select value={status} onValueChange={(value) => {
        setStatus(value as GoodsReceiptStatus | "all"); setPage(1);
      }}>
        <SelectTrigger><SelectValue /></SelectTrigger>
        <SelectContent>
          <SelectItem value="all">Todos los estados</SelectItem>
          <SelectItem value="Draft">Borradores</SelectItem>
          <SelectItem value="Accepted">En proceso</SelectItem>
          <SelectItem value="Processed">Procesadas</SelectItem>
        </SelectContent>
      </Select>
    </section>

    {list.isError && <p role="alert" className="text-sm text-destructive">
      No se pudieron consultar las recepciones. Pulsa Actualizar para intentarlo de nuevo.
    </p>}
    <DataTable columns={columns} data={list.data?.items ?? []} isLoading={list.isLoading}
      page={list.data?.page} pageSize={list.data?.pageSize}
      pageCount={list.data?.totalPages} totalItems={list.data?.totalCount}
      onPaginationChange={(next, size) => { setPage(next); setPageSize(size); }}
      onRowClick={openEntry} enableRowSelection={false} />

    <ReceiptEditor key={editor?.draftId ?? "closed"} open={!!editor} draft={editor} businessId={businessId}
      canConfirm={canConfirm} canAssociateProducts={canAssociateProducts}
      canUseCostVouchers={permissions.has("accounting.read")} canAdjustWithholdings={canAdjustWithholdings} onChange={rememberLocalDraft}
      onClose={() => {
        if (localDraftKey && !editor?.costEditOfReceiptId) void localDrafts.flush(localDraftKey).catch(() =>
          toast.error("No fue posible guardar la recuperación local de esta recepción."));
        setEditor(undefined);
      }} onClear={clearLocalDraft} />
    <ReceiptDetailDialog detail={detail} canPay={canPayDirect}
      onPayVoucher={canPayVoucher && detail?.payable ? () => router.push(`/dashboard/financial-traceability?new=1&payable=${detail.payable!.payableId}`) : undefined}
      canEditCosts={canCreate} onEditCosts={() => void openCostEdit()}
      onPay={() => { setPaymentTarget(detail); setDetail(undefined); }}
      onClose={() => {setDetail(undefined);if(new URLSearchParams(window.location.search).has("receiptId"))router.replace("/dashboard/purchasing/goods-receipts")}} />
    <PortfolioPaymentWizard direction="payable" open={!!paymentTarget} onOpenChange={open => { if (!open) setPaymentTarget(undefined); }}
      // Acceptance returns the payment, not this receipt page's payable state.
      // Reconcile its sole visible owner once; no receipt-detail refetch.
      onCompleted={() => void list.refetch()}
      initialInvoice={paymentTarget?.payable ? { id: paymentTarget.payable.payableId, number: paymentTarget.documentNumber,
        dueDate: paymentTarget.payable.dueDate, outstanding: paymentTarget.payable.outstandingAmount,
        currency: paymentTarget.payable.currencyCode, overdue: false } : null}
      initialPartySiteId={paymentTarget?.payable?.partySiteId ?? undefined}
      initialPartySiteName={paymentTarget?.payable?.partySiteName ?? undefined}
      initialParty={paymentTarget ? { partyId: "", roleId: paymentTarget.supplierId, role: "Supplier",
        displayName: paymentTarget.supplierName, identification: "", supplierPurchaseEvidencePolicy: null,
        supplierDefaultPaymentDueDays: null, customerId: null, supplierId: paymentTarget.supplierId,
        sellerId: null, carrierId: null, employeeId: null, userId: null } : null} />

  </div>;
}

function ReceiptDetailDialog({
  detail, onClose, canPay, onPay, onPayVoucher, canEditCosts, onEditCosts,
}: {
  detail?: GoodsReceiptDetail;
  onClose: () => void;
  canPay: boolean;
  onPay: () => void;
  onPayVoucher?: () => void;
  canEditCosts: boolean;
  onEditCosts: () => void;
}) {
  const { formatDateTime, formatDate } = useBusinessDates();
  const [accountingDocumentId,setAccountingDocumentId]=useState<string>();
  const [reportOpen,setReportOpen]=useState(false);
  const associationModes = useReferenceOptions("purchase-cost-association-mode", Boolean(detail?.referencedCostDocuments?.length));
  const fiscal=useQuery({
    queryKey:["goods-receipt-fiscal-document",detail?.documentId],
    queryFn:()=>fiscalDocumentsApi.get(detail!.documentId),
    enabled:Boolean(detail?.documentId&&detail.purchaseEvidenceType==="BuyerElectronicSupportDocument"),
    retry:false,
  });
  if (!detail) return null;
  const totals = summarizeGoodsReceipt(detail);
  const hasAdditionalCosts = Boolean(detail.additionalCostDocuments?.length);
  const hasExtendedSummary = detail.currencyCode !== "COP" || hasAdditionalCosts || Boolean(detail.referencedCostDocuments?.length);
  const expensedCosts = (detail.additionalCostDocuments ?? []).reduce((total, document) =>
    total + document.lines.filter(line => line.costTreatment === "Expense").reduce((sum, line) =>
      sum + (line.functionalAmount ?? line.amount * document.exchangeRate) +
        (line.taxTreatment === "CapitalizedCost"
          ? line.functionalTaxAmount ?? line.taxAmount * document.exchangeRate : 0), 0), 0);
  const deductibleVat = detail.lines.reduce((sum, line) => sum +
    (line.taxTreatment === "DeductibleInputVat" ? line.functionalTaxAmount ?? 0 : 0), 0) +
    (detail.additionalCostDocuments ?? []).reduce((total, document) => total +
      document.lines.reduce((sum, line) => sum + (line.taxTreatment === "DeductibleInputVat"
        ? line.functionalTaxAmount ?? line.taxAmount * document.exchangeRate : 0), 0), 0);
  const mainWithholdingRows = (detail.withholding?.lines ?? []).map(line => ({
    label: `${line.name}${hasExtendedSummary ? " mercancía" : ""} (${rateLabel(line)})`,
    value: -line.amount,
  }));
  const additionalWithheld = (detail.additionalCostDocuments ?? []).reduce((total, document) =>
    total + (document.withholding?.withholdingTotal ?? 0), 0);
  const financialDiscountRow = detail.financialDiscount ? {
    label: detail.financialDiscount.anticipatedInCost
      ? "Descuento financiero anticipado"
      : `Descuento financiero pactado (${formatCurrency(detail.financialDiscount.functionalAmount)} sin aplicar)`,
    value: detail.financialDiscount.anticipatedInCost
      ? -detail.financialDiscount.functionalAmount : 0,
  } : null;
  const summaryRows = hasExtendedSummary ? [
    { label: "Mercancía antes de IVA", value: detail.functionalNetAmount },
    { label: "Costos capitalizados", value: totals.landedCost },
    { label: "Costo total de los productos", value: totals.inventory },
    ...(expensedCosts > 0 ? [{ label: "Costos llevados al gasto", value: expensedCosts }] : []),
    { label: "IVA descontable separado", value: deductibleVat },
    { label: "Total bruto de documentos", value: totals.gross },
    ...mainWithholdingRows,
    ...(additionalWithheld > 0
      ? [{ label: "Retenciones otras facturas", value: -additionalWithheld }]
      : []),
    { label: "Total retenciones", value: totals.withholding === null ? null : totals.withholding === 0 ? 0 : -totals.withholding },
    ...(financialDiscountRow ? [financialDiscountRow] : []),
    { label: "Cuentas por pagar netas", value: totals.net },
  ] : [
    { label: "Subtotal antes de IVA", value: totals.principal === null ? null : detail.functionalNetAmount },
    { label: "IVA de compra", value: totals.principal === null ? null : detail.functionalTaxAmount },
    { label: "Total factura", value: totals.principal },
    ...mainWithholdingRows,
    { label: "Total retenciones", value: totals.withholding === null ? null : -totals.withholding },
    ...(financialDiscountRow ? [financialDiscountRow] : []),
    { label: "Neto de proveedor", value: totals.net },
  ];
  if(reportOpen)return <Dialog open onOpenChange={value=>!value&&setReportOpen(false)}><DialogContent showClose={false} className="h-[96dvh] max-h-[96dvh] w-[98vw] max-w-[1500px] overflow-hidden p-2 sm:p-4"><ReportViewer
    onClose={()=>setReportOpen(false)}
    title={detail.purchaseEvidenceType==="BuyerElectronicSupportDocument"?`Documento soporte ${fiscal.data?.dianNumber??detail.documentNumber}`:`Recepción de compra ${detail.documentNumber}`}
    description={`${detail.supplierName} · ${purchaseEvidenceLabels[detail.purchaseEvidenceType]} · ${formatDate(detail.receivedAt)}${fiscal.data?.uniqueCode?` · ${fiscal.data.uniqueCodeType} ${fiscal.data.uniqueCode}`:""}`}
    fileName={`${detail.purchaseEvidenceType==="BuyerElectronicSupportDocument"?"documento-soporte":"recepcion-compra"}-${fiscal.data?.dianNumber??detail.documentNumber}`}
    rows={[
      { id: "merchandise", __group: `Factura principal · ${detail.currencyCode}` },
      ...detail.lines.map(line=>({id:line.lineNumber,linea:line.lineNumber,producto:line.description,presentacion:line.presentationName,cantidad:line.quantity,costoUnitario:line.unitCost,descuento:line.discountAmount,base:line.netAmount,iva:line.taxAmount,total:line.lineTotal})),
      ...(hasExtendedSummary ? [
        { id: "receipt-summary", __group: "Resumen completo de la recepción · COP" },
        ...summaryRows.map((row, index) => ({ id: `summary-${index}`, producto: row.label,
          total: row.value === null ? "No disponible" : row.value })),
      ] : []),
    ]}
    columns={[{key:"linea",label:"Línea"},{key:"producto",label:"Producto"},{key:"presentacion",label:"Presentación"},{key:"cantidad",label:"Cantidad",align:"right"},{key:"costoUnitario",label:"Costo unitario",align:"right",format:value=>value==null?"":formatCurrency(Number(value))},{key:"descuento",label:"Descuento",align:"right",format:value=>value==null?"":formatCurrency(Number(value))},{key:"base",label:"Base",align:"right",format:value=>value==null?"":formatCurrency(Number(value))},{key:"iva",label:"IVA",align:"right",format:value=>value==null?"":formatCurrency(Number(value))},{key:"total",label:"Total",align:"right",format:value=>typeof value==="number"?formatCurrency(value):String(value??"")}]}
  /></DialogContent></Dialog>;
  return <><Dialog open={!accountingDocumentId} onOpenChange={(value) => !value && onClose()}>
    <DialogContent className="flex max-h-[92dvh] max-w-5xl flex-col overflow-hidden p-0">
      <DialogHeader className="border-b px-6 py-5">
        <DialogTitle className="flex items-center gap-2">
          <Truck className="h-5 w-5 text-primary" /> {detail.documentNumber}
        </DialogTitle>
        <DialogDescription>
          Recepción confirmada. La entrada y sus cantidades no cambian; los ajustes de costo conservan su historial.
        </DialogDescription>
      </DialogHeader>
      <div className="space-y-5 overflow-y-auto px-6 py-5">
        <div className="grid gap-3 sm:grid-cols-2 lg:grid-cols-4">
          <DetailValue label="Proveedor" value={detail.supplierName} />
          <DetailValue label="Bodega" value={detail.warehouseName} />
          <DetailValue label="Estado" value={statusLabels[detail.status]} />
          <DetailValue label="Recibida" value={formatDateTime(detail.receivedAt)} />
          <DetailValue label="Tipo de soporte" value={purchaseEvidenceLabels[detail.purchaseEvidenceType]} />
          <DetailValue label="Factura del proveedor" value={detail.supplierInvoiceNumber ?? "No aplica"} />
          <DetailValue label="Fecha de emisión" value={detail.supplierInvoiceDate ? formatDateTime(detail.supplierInvoiceDate) : "Sin fecha"} />
          <DetailValue label="Cuenta por pagar" value={detail.payable
            ? `${businessStatusLabel(detail.payable.status)} · Saldo ${formatCurrency(detail.payable.outstandingAmount, detail.payable.currencyCode, 4)}`
            : detail.createsPayable ? "Sin obligación disponible" : "Sin reconocimiento · revisar comprobante histórico"} />
          <DetailValue label="Vencimiento" value={detail.dueDate ? formatDateTime(detail.dueDate) : "No aplica"} />
        </div>
        <div className="overflow-hidden rounded-2xl border">
          <div className="overflow-x-auto">
            <table className="w-full min-w-[850px] text-sm">
              <thead className="bg-muted/60 text-xs uppercase text-muted-foreground">
                <tr>
                  <th className="px-4 py-3 text-left">Producto</th>
                  <th className="px-4 py-3 text-left">Presentación</th>
                  <th className="px-4 py-3 text-right">Cantidad</th>
                  <th className="px-4 py-3 text-right">Costo unitario</th>
                  <th className="px-4 py-3 text-right">Descuento</th>
                  <th className="px-4 py-3 text-right">IVA</th>
                  <th className="px-4 py-3 text-right">Total factura · {detail.currencyCode}</th>
                </tr>
              </thead>
              <tbody className="divide-y">
                {detail.lines.map((line) => <tr key={line.lineNumber}>
                  <td className="px-4 py-3">
                    <p>{line.description}</p>
                    <p className="text-xs text-muted-foreground">Línea {line.lineNumber}</p>
                  </td>
                  <td className="px-4 py-3">
                    <p>{line.presentationName}</p>
                    <p className="text-xs text-muted-foreground">
                      {line.presentationQuantity} × {line.unitsPerPresentation}
                    </p>
                  </td>
                  <td className="px-4 py-3 text-right tabular-nums">{line.quantity}</td>
                  <td className="px-4 py-3 text-right tabular-nums">
                    <p>{formatCurrency(line.unitCost)} {detail.currencyCode}</p>
                    {line.recognizedInventoryCostAmount != null && line.quantity > 0 &&
                      shouldShowLandedUnitCost(line.unitCost, detail.currencyCode,
                        detail.exchangeRate, line.recognizedInventoryCostAmount / line.quantity) && <>
                      {(line.allocatedLandedCostAmount ?? 0) > 0 && <p className="text-xs text-muted-foreground">
                        Incluye +{formatCurrency((line.allocatedLandedCostAmount ?? 0) / line.quantity)} COP prorrateado
                      </p>}
                      <p className="text-xs font-semibold">Costo total {formatCurrency(line.recognizedInventoryCostAmount / line.quantity)} COP</p>
                    </>}
                  </td>
                  <td className="px-4 py-3 text-right tabular-nums">
                    {formatCurrency(line.discountAmount)}
                    {line.commercialDiscountPercent != null && <p className="text-xs text-muted-foreground">
                      {line.commercialDiscountPercent} % comercial
                    </p>}
                  </td>
                  <td className="px-4 py-3 text-right">
                    <p className="font-medium tabular-nums">{formatCurrency(line.taxAmount, detail.currencyCode, 4)}</p>
                    <p className="text-xs text-muted-foreground">
                      {line.taxRate} % · {purchaseTaxTreatmentLabels[line.taxTreatment] ?? line.taxTreatment}
                    </p>
                  </td>
                  <td className="px-4 py-3 text-right font-medium tabular-nums">{formatCurrency(line.lineTotal)}</td>
                </tr>)}
              </tbody>
            </table>
          </div>
        </div>
        <div className="ml-auto grid w-full max-w-sm gap-2 rounded-2xl bg-slate-950 p-5 text-white">
          <p className="pb-1 text-xs font-semibold uppercase tracking-wide text-slate-300">{hasExtendedSummary ? "Resumen consolidado · COP" : "Resumen de la compra"}</p>
          {summaryRows.map((row, index) => <Amount key={row.label} label={row.label}
            value={row.value} strong={index === summaryRows.length - 1} />)}
          {detail.currencyCode !== "COP" && <p className="pt-2 text-xs text-slate-300">Documento original: {detail.grandTotal} {detail.currencyCode} · tasa {detail.exchangeRate} ({detail.exchangeRateSource})</p>}
        </div>
        <section className="rounded-2xl border p-4">
          <h3 className="font-semibold">Estado contable</h3>
          {(detail.accountingStatuses ?? []).length === 0
            ? <p className="mt-1 text-sm text-muted-foreground">La contabilidad no está activa o el movimiento aún está entrando al motor.</p>
            : <div className="mt-3 grid gap-2 md:grid-cols-2">{detail.accountingStatuses!.map((posting) => {
              const cost = detail.additionalCostDocuments?.find((document) => document.costDocumentId === posting.sourceDocumentId);
              return <button type="button" disabled={posting.errorCode === "DocumentProcessing"}
                onClick={()=>setAccountingDocumentId(posting.sourceDocumentId)} key={posting.sourceDocumentId} className="flex items-start justify-between gap-3 rounded-xl bg-muted/30 p-3 text-left transition hover:bg-muted">
                <div><p className="text-sm font-medium">{cost?.documentNumber ?? (posting.sourceDocumentType === "GoodsReceiptCostRevision" ? `Ajuste de costo · ${detail.documentNumber}` : detail.documentNumber)}</p>{posting.errorMessage && <p className="text-xs text-amber-700">{posting.errorMessage}</p>}</div>
                <Badge variant={posting.status === "Posted" ? "secondary" : "outline"}>{accountingStatusLabel(posting.status)}</Badge>
              </button>;
            })}</div>}
        </section>
        {(detail.additionalCostDocuments ?? []).length > 0 && <section className="space-y-3">
          <div><h3 className="font-semibold">Facturas y costos asociados</h3>
            <p className="text-sm text-muted-foreground">Cada documento conserva su proveedor, vencimiento, IVA y contabilización independiente.</p></div>
          <div className="grid gap-3 md:grid-cols-2">
            {detail.additionalCostDocuments!.map((document) => <div key={document.costDocumentId} className="rounded-2xl border p-4">
              <div className="flex items-start justify-between gap-3"><div><p className="font-semibold">{document.documentNumber}</p><p className="text-xs text-muted-foreground">{purchaseEvidenceLabels[document.purchaseEvidenceType]}</p></div><Badge variant="outline">{document.currencyCode}</Badge></div>
              <div className="mt-3 space-y-1 text-sm">{document.lines.map((line) => <div key={line.lineNumber} className="flex justify-between gap-3"><span>{line.description}</span><span>{formatCurrency(line.functionalAmount ?? line.amount)}</span></div>)}
                <div className="flex justify-between"><span>IVA del documento</span><span>{formatCurrency(document.functionalTaxAmount ?? 0)}</span></div>
                {(document.withholding?.lines ?? []).map(line => <div key={`${line.ruleId}-${line.ruleVersion}`} className="flex justify-between text-amber-700"><span>{line.name} ({rateLabel(line)})</span><span>-{formatCurrency(line.amount)}</span></div>)}
                <div className="flex justify-between"><span>Total bruto en COP</span><span>{formatCurrency(document.functionalGrandTotal ?? 0)}</span></div>
                <div className="flex justify-between border-t pt-2 font-semibold"><span>Neto por pagar</span><span>{formatCurrency(document.withholding?.netAmount ?? document.functionalGrandTotal ?? 0)}</span></div></div>
            </div>)}
          </div>
        </section>}
        {(detail.referencedCostDocuments ?? []).length > 0 && <section className="space-y-3">
          <h3 className="font-semibold">Comprobantes asociados</h3>
          <p className="text-sm text-muted-foreground">El valor aplicado al costo no crea otra cuenta por pagar.</p>
          {detail.referencedCostDocuments!.map(document => <div key={document.associationId} className="flex flex-wrap items-center gap-x-5 gap-y-2 rounded-xl border bg-card p-3 text-sm">
            <div className="min-w-0 flex-1 basis-56 break-words">
              <strong>{document.reference || document.entryNumber}</strong>
              {document.reference && <p className="text-xs text-muted-foreground">{document.entryNumber}</p>}
              {document.partyName && <p className="mt-1">{document.partyName}</p>}
              {document.observation && <p className="mt-1 text-muted-foreground">{document.observation}</p>}
              {document.costRevisionNumber != null && <p className="text-xs text-muted-foreground">Ajuste posterior {document.costRevisionNumber}{document.costRevisionStatus === "Accepted" ? " · procesando" : ""}</p>}
            </div>
            <p className="ml-auto text-right">{associationModes.data?.find(item => item.code === document.mode)?.label ?? document.mode}
              {document.mode === "Distribute" && <span className="block font-semibold tabular-nums">{formatCurrency(document.lines.reduce((sum, line) => sum + line.functionalAmount, 0))}</span>}</p>
            <Button variant="outline" onClick={() => setAccountingDocumentId(document.sourceDocumentId)}>Ver comprobante original</Button>
          </div>)}
        </section>}
        {detail.notes && <div className="rounded-2xl border bg-muted/30 p-4">
          <p className="text-xs font-medium uppercase text-muted-foreground">Notas</p>
          <p className="mt-1 text-sm">{detail.notes}</p>
        </div>}
      </div>
      <DialogFooter className="border-t px-6 py-4">
        {canEditCosts && detail.status === "Processed" &&
          detail.purchaseEvidenceType !== "BuyerElectronicSupportDocument" &&
          <Button type="button" variant="outline" onClick={onEditCosts}>Editar compra</Button>}
        {(canPay || onPayVoucher) && detail.status === "Processed" && detail.payable && detail.payable.status !== "Cancelled" && detail.payable.outstandingAmount > 0 &&
          <><PaymentActionMenu direction="payable" disabled={detail.payable.currencyCode !== "COP"} onDirect={canPay ? onPay : undefined} onVoucher={onPayVoucher}/>
            {detail.payable.currencyCode !== "COP" && <p className="text-sm text-muted-foreground">Los egresos en moneda extranjera aún no están disponibles.</p>}</>}
        <Button type="button" variant="outline" onClick={()=>setReportOpen(true)}><FileText className="mr-2 h-4 w-4"/>Abrir reporte</Button>
        <Button type="button" onClick={onClose}>Cerrar</Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>
    <AccountingDocumentDialog documentId={accountingDocumentId}
    sourceLabel={detail.referencedCostDocuments?.find(item => item.sourceDocumentId === accountingDocumentId)?.entryNumber ?? `Recepción ${detail.documentNumber}`}
    onClose={()=>setAccountingDocumentId(undefined)}/></>;
}

function DetailValue({ label, value }: { label: string; value: string }) {
  return <div className="rounded-2xl border bg-muted/20 p-4">
    <p className="text-xs font-medium uppercase text-muted-foreground">{label}</p>
    <p className="mt-1 text-sm">{value}</p>
  </div>;
}

function ReceiptEditor({
  open, draft: input, businessId, canConfirm, canAssociateProducts, canAdjustWithholdings, canUseCostVouchers, onChange, onClose, onClear,
}: {
  open: boolean; draft?: EditorDraft; businessId: string | null; canConfirm: boolean;
  canAssociateProducts: boolean; canAdjustWithholdings: boolean; canUseCostVouchers: boolean;
  onChange: (draft: EditorDraft) => void; onClose: () => void; onClear: () => Promise<void>;
}) {
  const { timeZone, today: todayInput, dateInput } = useBusinessDates(businessId);
  const withholdingRules = useQuery({queryKey:["withholding-rules",businessId,"purchase-adjustments"],
    queryFn:() => taxationApi.listRules(false), enabled:open && canAdjustWithholdings && !!businessId});
  const totals = calculateGoodsReceiptTotals(input?.lines ?? []);
  const mainRate = !input || input.currencyCode === "COP" ? 1 : input.exchangeRate;
  const proposeMain = useSupplierWithholdings(businessId, input?.supplierId,
    open && canAdjustWithholdings && !input?.costEditOfReceiptId && input?.withholdingAdjustments == null, withholdingRules);
  const mainPreference = useMemo(() => proposeMain({ subtotal: totals.net * mainRate, vat: totals.tax * mainRate }),
    [proposeMain, totals.net, totals.tax, mainRate]);
  const draft = useMemo(() => input && mainPreference.items.length
    ? { ...input, withholdingAdjustments: mainPreference.items } : input, [input, mainPreference.items]);
  const localToday = open && draft ? todayInput() : undefined;
  const plusDaysFrom = useCallback((value: string, days: number) => value ? addCalendarDays(dateInput(value), days) : "", [dateInput]);
  const options = useGoodsReceiptOptions(open);
  const [voucherEditor, setVoucherEditor] = useState<GoodsReceiptVoucherCost | "new">();
  const availableOrders = useQuery({
    queryKey: ["purchase-orders-receivable", businessId],
    queryFn: async () => {
      const [openOrders, partialOrders] = await Promise.all([
        purchaseOrdersApi.list({ page: 1, pageSize: 100, status: "Open" }),
        purchaseOrdersApi.list({ page: 1, pageSize: 100, status: "PartiallyReceived" }),
      ]);
      return [...openOrders.items, ...partialOrders.items];
    },
    enabled: open && !!businessId && !draft?.costEditOfReceiptId,
  });
  const centerTenant = useTenantContextStore(state => state.selectedTenantId);
  const savedCenterId = draft?.originalCostCenterId ?? draft?.costCenterId;
  const { sole } = useSingleActiveCostCenter(centerTenant, !savedCenterId && open && !!draft);
  const centerId = savedCenterId ?? sole?.costCenterId ?? null;
  const centerLabels = useCostCenterLabels([savedCenterId]);
  const centerFieldRef = useRef<HTMLDivElement>(null);
  const subscription = useTenantCommercialSubscription(open && !draft?.costEditOfReceiptId);
  const [quotaNoticeOpen, setQuotaNoticeOpen] = useState(false);
  const quotaUnavailable = !!subscription.data && (subscription.data.hasDianDocumentQuota === false
    || subscription.data.dianDocumentsUsed >= subscription.data.dianDocumentMonthlyLimit);
  const allowEvidence = (value: PurchaseEvidenceType) => {
    if (value !== "BuyerElectronicSupportDocument" || !quotaUnavailable) return true;
    setQuotaNoticeOpen(true);
    return false;
  };
  const [productSearch, setProductSearch] = useState("");
  const [includeUnassociated, setIncludeUnassociated] = useState(false);
  const [productMenuOpen, setProductMenuOpen] = useState(false);
  const { selectProduct: selectSupplierProduct, isAssociating } = useSelectSupplierProduct(draft?.supplierId, canAssociateProducts);
  const [costsExpanded, setCostsExpanded] = useState(false);
  const [financialDiscountExpanded, setFinancialDiscountExpanded] = useState(Boolean(draft?.financialDiscount));
  const [costInput, setEditingCostDocument] = useState<GoodsReceiptCostDocument | undefined>(
    () => draft?.pendingCostDocument ?? undefined,
  );
  const costRate = !costInput || costInput.currencyCode === "COP" ? 1 : costInput.exchangeRate;
  const costPreference = useSupplierWithholdings(businessId, costInput?.supplierId,
    open && canAdjustWithholdings && costInput?.withholdingAdjustments == null, withholdingRules)({
      subtotal: (costInput?.lines.reduce((sum, line) => sum + line.amount, 0) ?? 0) * costRate,
      vat: (costInput?.lines.reduce((sum, line) => sum + line.taxAmount, 0) ?? 0) * costRate,
    });
  const editingCostDocument = costInput && costPreference.items.length
    ? { ...costInput, withholdingAdjustments: costPreference.items } : costInput;
  const [costSupplierNames, setCostSupplierNames] = useState<Record<string, string>>({});
  const [costSupplierPolicies, setCostSupplierPolicies] = useState<Record<string, SupplierSiteSelection["supplierPurchaseEvidencePolicy"]>>({});
  const [pendingSupplierChange, setPendingSupplierChange] = useState<PendingSupplierChange>();
  const [selectedSupplier, setSelectedSupplier] = useState<PartyRoleSelection | null>(null);
  const orderSupplierId = draft?.purchaseOrderId ? draft.supplierId : undefined;
  const linkedSupplier = useQuery({
    queryKey: ["receipt-order-supplier", businessId, orderSupplierId],
    queryFn: async () => {
      const result = await partiesApi.portfolioSiteOptions({ role: "Supplier", roleId: orderSupplierId, page: 1, pageSize: 1 });
      const supplier = result.items[0];
      return { supplier: supplier ?? null, defaultSiteId: supplier && (supplier.isPrimary || result.totalCount === 1) ? supplier.partySiteId : "" };
    },
    enabled: open && !!businessId && !!orderSupplierId && !draft?.costEditOfReceiptId,
    staleTime: 5 * 60 * 1000,
  });
  const receiptSupplier = orderSupplierId ? linkedSupplier.data?.supplier : selectedSupplier;
  const [loadingOrder, setLoadingOrder] = useState(false);
  const [validationAction, setValidationAction] = useState<"draft" | "confirm" | null>(null);
  const orderRequest = useRef<AbortController | null>(null);
  const draftRef = useRef(draft);
  useEffect(() => { draftRef.current = draft; }, [draft]);
  useEffect(() => () => orderRequest.current?.abort(), []);
  useEffect(() => {
    const supplier = linkedSupplier.data?.supplier;
    const defaultSiteId = linkedSupplier.data?.defaultSiteId;
    if (!draft?.purchaseOrderId || draft.costEditOfReceiptId || draft.partySiteId || !defaultSiteId || supplier?.roleId !== draft.supplierId) return;
    const issueDate = draft.supplierInvoiceDate || todayInput();
    const evidence = draft.purchaseEvidenceType || supplier.supplierPurchaseEvidencePolicy || "";
    onChange({ ...draft, partySiteId: defaultSiteId, supplierInvoiceDate: issueDate,
      purchaseEvidenceType: evidence,
      dueDate: draft.dueDate || plusDaysFrom(issueDate, supplier.supplierDefaultPaymentDueDays ?? 30) });
  }, [draft, linkedSupplier.data, onChange, todayInput, plusDaysFrom]);
  const products = useGoodsReceiptProducts(
    draft?.purchaseOrderId && !draft.costEditOfReceiptId ? undefined : draft?.supplierId || undefined,
    productSearch, !draft?.costEditOfReceiptId && includeUnassociated,
  );
  const save = useSaveGoodsReceiptDraft();
  const remove = useDeleteGoodsReceiptDraft();
  const confirm = useConfirmGoodsReceipt();
  const router = useRouter();
  const scanRef = useRef<HTMLInputElement>(null);
  const persistInFlight = useRef<Promise<GoodsReceiptDraft | null> | null>(null);
  const productListRef = useRef<HTMLDivElement>(null);
  const productPickerRef = useRef<HTMLDivElement>(null);
  const [activeProductIndex, setActiveProductIndex] = useState(0);
  const editorCellRefs = useRef(new Map<string, HTMLInputElement>());
  const productItems = useMemo(
    () => products.data?.pages.flatMap((page) => page.items) ?? [], [products.data],
  );
  useEffect(() => {
    if (!productMenuOpen) return;
    const closeOnOutsidePointer = (event: PointerEvent) => {
      if (!productPickerRef.current?.contains(event.target as Node)) setProductMenuOpen(false);
    };
    document.addEventListener("pointerdown", closeOnOutsidePointer, true);
    return () => document.removeEventListener("pointerdown", closeOnOutsidePointer, true);
  }, [productMenuOpen]);

  useEffect(() => setActiveProductIndex(0), [productSearch, includeUnassociated, draft?.supplierId]);
  useActiveProductOptionScroll(productListRef, activeProductIndex, productMenuOpen, productItems.length);

  const withholdingPreviewReady = Boolean(
    open && businessId && draft?.supplierId && draft.supplierInvoiceDate &&
    draft.purchaseEvidenceType && draft.exchangeRate > 0 && draft.lines.length > 0 &&
    draft.lines.every((line) => line.quantity > 0 && line.presentationQuantity > 0 &&
      line.unitsPerPresentation > 0 && line.unitCost >= 0 && line.discountAmount >= 0 &&
      (line.commercialDiscountPercent == null || (line.commercialDiscountPercent >= 0 && line.commercialDiscountPercent <= 100)) &&
      Math.abs(line.presentationQuantity * line.unitsPerPresentation - line.quantity) < 0.000001),
  );
  const withholdingPreview = useQuery({
    queryKey: [
      "goods-receipt-withholding-preview", businessId, draft?.supplierId,
      draft?.supplierInvoiceDate, draft?.purchaseEvidenceType,
      draft?.withholdingConceptCode, draft?.withholdingAdjustments, draft?.exchangeRate, draft?.lines, timeZone,
    ],
    queryFn: () => {
      if (!businessId || !draft) throw new Error("La recepción no está lista para calcular retenciones.");
      return goodsReceiptsApi.previewWithholding({
        businessId, supplierId: draft.supplierId,
        supplierInvoiceDate: toIsoOrNull(draft.supplierInvoiceDate, timeZone)!,
        lines: draft.lines.map(withDerivedWeight),
        withholdingConceptCode: draft.withholdingConceptCode.trim() || null,
        withholdingJurisdictionCode: null,
        withholdingAdjustments: draft.withholdingAdjustments ?? null,
        purchaseEvidenceType: draft.purchaseEvidenceType as PurchaseEvidenceType,
        exchangeRate: draft.currencyCode === "COP" ? 1 : draft.exchangeRate,
      });
    },
    enabled: withholdingPreviewReady && !!draft?.withholdingAdjustments?.length,
    staleTime: 10_000,
  });
  const previewCostDocuments = editingCostDocument
    ? (draft?.additionalCostDocuments ?? []).some(document => document.costDocumentId === editingCostDocument.costDocumentId)
      ? (draft?.additionalCostDocuments ?? []).map(document => document.costDocumentId === editingCostDocument.costDocumentId
        ? editingCostDocument : document)
      : [...(draft?.additionalCostDocuments ?? []), editingCostDocument]
    : (draft?.additionalCostDocuments ?? []);
  const readyCostDocuments = previewCostDocuments.filter(document =>
    document.withholdingAdjustments?.length && document.supplierId && document.issuedAt && document.exchangeRate > 0 && document.lines.length > 0);
  const costWithholdingBatch = useQuery({
    queryKey: ["goods-receipt-cost-withholdings-preview", businessId, readyCostDocuments.map(costWithholdingInputKey), timeZone],
    queryFn: () => goodsReceiptsApi.previewCostWithholdings({
      businessId: businessId!, documents: serializeCostDocuments(readyCostDocuments, timeZone),
    }),
    enabled: Boolean(open && businessId && readyCostDocuments.length),
    staleTime: 10_000,
    retry: false,
  });
  const costWithholdingById = new Map(costWithholdingBatch.data?.map(item => [item.costDocumentId, item.calculation]));
  const editingCostWithholdingPreview = {
    data: editingCostDocument ? costWithholdingById.get(editingCostDocument.costDocumentId) : undefined,
    isFetching: costWithholdingBatch.isFetching,
    isError: costWithholdingBatch.isError,
  };
  const costSupplierIds = [...new Set((draft?.additionalCostDocuments ?? [])
    .map((document) => document.supplierId).filter(Boolean))];
  const costSupplierLookupIds = costSupplierIds.filter(id =>
    !Object.hasOwn(costSupplierNames, id) || !Object.hasOwn(costSupplierPolicies, id));
  const costSupplierQuery = useQuery({
    queryKey: ["goods-receipt-cost-suppliers", businessId, [...costSupplierIds].sort()],
    queryFn: () => partiesApi.resolveRoleOptions("Supplier", costSupplierIds),
    enabled: Boolean(open && businessId && costSupplierLookupIds.length && (costsExpanded || editingCostDocument)),
    staleTime: 5 * 60 * 1000,
    retry: false,
  });
  const costSupplierById = new Map(costSupplierQuery.data?.items.map(item => [item.roleId, item]));
  const costSupplierPolicy = (id: string) => Object.hasOwn(costSupplierPolicies, id)
    ? costSupplierPolicies[id] ?? null
    : costSupplierById.get(id)?.supplierPurchaseEvidencePolicy ?? null;
  if (!draft || !businessId) return null;
  const costEdit = Boolean(draft.costEditOfReceiptId);
  const purchaseCostPreview = previewGoodsReceiptPurchaseCosts(
    draft.lines, draft.currencyCode, draft.exchangeRate, previewCostDocuments, draft.referencedCostDocuments,
    draft.financialDiscount,
  );
  const purchaseCostByLine = new Map(purchaseCostPreview.map(line => [line.lineNumber, line]));
  const additionalSummary = previewCostDocuments.reduce((summary, document) => {
    const rate = document.currencyCode === "COP" ? 1 : document.exchangeRate;
    const preview = costWithholdingById.get(document.costDocumentId);
    for (const line of document.lines) {
      const base = line.amount * rate;
      const capitalizedTax = line.taxTreatment === "CapitalizedCost" ? line.taxAmount * rate : 0;
      if (line.costTreatment === "Capitalize") summary.capitalized += base + capitalizedTax;
      else summary.expensed += base + capitalizedTax;
      if (line.taxTreatment === "DeductibleInputVat") summary.deductibleVat += line.taxAmount * rate;
    }
    const gross = document.lines.reduce((sum, line) => sum + line.amount + line.taxAmount, 0) * rate;
    summary.gross += gross;
    summary.withheld += preview?.withholdingTotal ?? 0;
    summary.payable += preview?.netAmount ?? gross;
    return summary;
  }, { capitalized: 0, expensed: 0, deductibleVat: 0, gross: 0, withheld: 0, payable: 0 });
  const mainDeductibleVat = draft.lines.reduce((sum, line) => {
    const calculated = calculateGoodsReceiptLine(line);
    return sum + (line.taxTreatment === "DeductibleInputVat" ? calculated.tax * mainRate : 0);
  }, 0);
  const totalWithheld = (withholdingPreview.data?.withholdingTotal ?? 0) + additionalSummary.withheld;
  const agreedFinancialDiscount = draft.financialDiscount
    ? Math.round(totals.net * draft.financialDiscount.percent * 100) / 10000 * mainRate : 0;
  const anticipatedFinancialDiscount = draft.financialDiscount?.anticipateInCost
    ? agreedFinancialDiscount : 0;
  const totalPayable = (withholdingPreview.data?.netAmount ?? totals.total * mainRate) +
    additionalSummary.payable - anticipatedFinancialDiscount;
  const referencedCostTotal = draft.referencedCostDocuments.reduce((total, document) => total +
    document.lines.reduce((sum, line) => sum + line.functionalAmount, 0), 0);
  const missingReferencedCostWeight = draft.referencedCostDocuments.some(document => document.mode === "Distribute" &&
    document.lines.some(line => line.allocationMethod === "Weight")) &&
    draft.lines.some(line => (line.totalGrossWeightKg ?? 0) <= 0);
  const hasExtendedSummary = draft.currencyCode !== "COP" || previewCostDocuments.length > 0 || referencedCostTotal > 0;
  const resolvedCostSupplierNames = Object.fromEntries(costSupplierIds.map(supplierId => [
    supplierId,
    costSupplierNames[supplierId] ?? costSupplierById.get(supplierId)?.displayName ?? (costSupplierQuery.isPending ? "Cargando proveedor…" : "Proveedor no disponible"),
  ]));
  const allowedEvidenceTypes = allowedPurchaseEvidenceTypes(receiptSupplier?.supplierPurchaseEvidencePolicy ?? null);
  const originalEvidence = draft.originalPurchaseEvidenceType ?? draft.purchaseEvidenceType;
  const canLinkSupplierInvoice = costEdit && originalEvidence === "InternalReceiptVoucher";
  const hasSupplierInvoiceNumber = ["SupplierElectronicInvoice", "ForeignCommercialInvoice"]
    .includes(draft.purchaseEvidenceType);
  const visibleEvidenceTypes = options.data?.purchaseEvidenceTypes.filter((item) => costEdit
    ? item.code === originalEvidence || (canLinkSupplierInvoice && item.code === "SupplierElectronicInvoice")
    : allowedEvidenceTypes.includes(item.code)) ?? [];

  const change = (values: Partial<EditorDraft>) => onChange({ ...input!, ...values });
  const editCostDocument = (document: GoodsReceiptCostDocument) => {
    setEditingCostDocument(document);
    change({ pendingCostDocument: document });
  };
  const closeCostDocument = () => {
    setEditingCostDocument(undefined);
    change({ pendingCostDocument: null });
  };

  const addCostDocument = () => {
    const evidence: PurchaseEvidenceType = "SupplierElectronicInvoice";
    editCostDocument({
      costDocumentId: crypto.randomUUID(), supplierId: "", partySiteId: null, purchaseEvidenceType: evidence,
      documentNumber: "", issuedAt: todayInput(), createsPayable: true,
      dueDate: plusDaysFrom(todayInput(), 30), currencyCode: "COP", exchangeRate: 1,
      exchangeRateDate: todayInput(), exchangeRateSource: "FunctionalCurrency",
      lines: [newCostLine(1, "Freight", "Flete de compra", "Capitalize", "Value")],
    });
  };
  const updateCostDocument = (values: Partial<GoodsReceiptCostDocument>) => {
    if (!editingCostDocument) return;
    editCostDocument({ ...costInput!, ...values, ...(values.supplierId !== undefined &&
      values.supplierId !== costInput?.supplierId ? { withholdingAdjustments: undefined } : {}) });
  };
  const updateCostLine = (document: GoodsReceiptCostDocument, lineNumber: number,
    values: Partial<GoodsReceiptCostLine>) =>
    updateCostDocument({
      lines: document.lines.map((line) => line.lineNumber === lineNumber ? { ...line, ...values } : line),
    });
  const addCostLine = (document: GoodsReceiptCostDocument) => {
    const next = Math.max(0, ...document.lines.map((line) => line.lineNumber)) + 1;
    updateCostDocument({
      lines: [...document.lines, newCostLine(next, "OtherDirectCost", "Otro costo directo", "Capitalize", "Value")],
    });
  };
  const removeCostLine = (document: GoodsReceiptCostDocument, lineNumber: number) =>
    updateCostDocument({
      lines: document.lines.filter((line) => line.lineNumber !== lineNumber)
        .map((line, index) => ({ ...line, lineNumber: index + 1 })),
    });
  const updateManualAllocation = (
    document: GoodsReceiptCostDocument, line: GoodsReceiptCostLine,
    receiptLineNumber: number, functionalAmount: number,
  ) => updateCostLine(document, line.lineNumber, {
    eligibleReceiptLineNumbers: draft.lines.map((item) => item.lineNumber),
    manualAllocations: draft.lines.map((item) => ({
      receiptLineNumber: item.lineNumber,
      functionalAmount: item.lineNumber === receiptLineNumber ? functionalAmount :
        line.manualAllocations?.find((allocation) =>
          allocation.receiptLineNumber === item.lineNumber)?.functionalAmount ?? 0,
    })),
  });
  const saveCostDocument = () => {
    if (costPreference.error) { toast.error(costPreference.error); return; }
    if (!editingCostDocument) return;
    if (costEdit && draft.existingCostDocumentIds?.includes(editingCostDocument.costDocumentId)) {
      toast.error("Esta factura ya está contabilizada. Puedes quitar su asociación con el costo y agregar otra factura.");
      return;
    }
    if (costEdit && !(["SupplierElectronicInvoice", "InternalReceiptVoucher"] as string[])
      .includes(editingCostDocument.purchaseEvidenceType)) {
      toast.error("En una entrada confirmada agrega una factura electrónica del proveedor o un comprobante interno en COP.");
      return;
    }
    const supplierPolicy = costSupplierPolicy(editingCostDocument.supplierId);
    if (editingCostDocument.purchaseEvidenceType !== "ImportDeclaration" &&
        !allowedPurchaseEvidenceTypes(supplierPolicy).includes(editingCostDocument.purchaseEvidenceType)) {
      toast.error("El tipo de soporte no está permitido para este proveedor. Selecciona uno de los soportes disponibles.");
      return;
    }
    if (!editingCostDocument.supplierId || !editingCostDocument.partySiteId ||
        (editingCostDocument.purchaseEvidenceType !== "BuyerElectronicSupportDocument" &&
         !editingCostDocument.documentNumber.trim()) ||
        !editingCostDocument.issuedAt || editingCostDocument.lines.length === 0) {
      toast.error("Completa proveedor, sede, fecha, conceptos y número cuando corresponda.");
      return;
    }
    const exists = draft.additionalCostDocuments.some((document) =>
      document.costDocumentId === editingCostDocument.costDocumentId);
    change({ additionalCostDocuments: exists
      ? draft.additionalCostDocuments.map((document) => document.costDocumentId === editingCostDocument.costDocumentId
        ? editingCostDocument : document)
      : [...draft.additionalCostDocuments, editingCostDocument], pendingCostDocument: null });
    setEditingCostDocument(undefined);
    setCostsExpanded(true);
  };

  const applySupplierChange = (supplier?: SupplierSiteSelection) => {
    const supplierId = supplier?.supplierId ?? "";
    setSelectedSupplier(supplier ?? null);
    const evidenceType = supplier?.supplierPurchaseEvidencePolicy ?? "";
    const issueDate = draft.supplierInvoiceDate || todayInput();
    change({ supplierId, withholdingAdjustments: undefined, partySiteId: supplier?.partySiteId ?? "", lines: [], purchaseOrderId: "", purchaseEvidenceType: evidenceType,
      financialDiscount: null,
      supplierInvoiceNumber: "", supplierInvoiceDate: issueDate,
      dueDate: supplier
        ? plusDaysFrom(issueDate, supplier.supplierDefaultPaymentDueDays ?? 30) : "" });
    setPendingSupplierChange(undefined);
    setIncludeUnassociated(false);
    setProductSearch("");
  };

  const requestSupplierChange = (partySiteId: string, supplier?: SupplierSiteSelection) => {
    if (partySiteId === draft.partySiteId) return;
    if (partySiteId && !supplier) return;
    if (supplier?.supplierId === draft.supplierId) {
      setSelectedSupplier(supplier);
      change({ partySiteId });
      return;
    }
    if (draft.lines.length === 0) {
      applySupplierChange(supplier);
      return;
    }
    setPendingSupplierChange({ supplier });
  };
  const request = (snapshot = draft, selectedCenter = centerId): SaveGoodsReceiptDraftRequest => ({
    draftId: snapshot.draftId, businessId,
    costEditOfReceiptId: snapshot.costEditOfReceiptId ?? null,
    baseCostRevisionNumber: snapshot.baseCostRevisionNumber ?? null,
    costCenterId: selectedCenter,
    warehouseId: snapshot.warehouseId || null, supplierId: snapshot.supplierId || null,
    partySiteId: snapshot.partySiteId || null,
    supplierInvoiceNumber: ["SupplierElectronicInvoice", "ForeignCommercialInvoice"].includes(snapshot.purchaseEvidenceType)
      ? snapshot.supplierInvoiceNumber.trim() || null : null,
    supplierInvoiceDate: toIsoOrNull(snapshot.supplierInvoiceDate, timeZone),
    receivedAt: snapshot.originalReceivedAt ?? goodsReceiptConfirmationReceivedAt(businessDateTimeAt(snapshot.receivedAt, timeZone)), createsPayable: true,
    dueDate: toIsoOrNull(snapshot.dueDate, timeZone),
    currencyCode: snapshot.currencyCode, notes: snapshot.notes.trim() || null,
    lines: snapshot.lines.map(withDerivedWeight), concurrencyToken: snapshot.concurrencyToken,
    purchaseEvidenceType: snapshot.purchaseEvidenceType || null,
    purchaseOrderId: snapshot.purchaseOrderId || null,
    purchaseOrderAmendment: snapshot.purchaseOrderAmendment ?? null,
    exchangeRate: snapshot.exchangeRate, exchangeRateDate: snapshot.exchangeRateDate || null,
    exchangeRateSource: snapshot.exchangeRateSource,
    withholdingConceptCode: snapshot.withholdingConceptCode || null,
    withholdingAdjustments: snapshot.withholdingAdjustments ?? null,
    additionalCostDocuments: serializeCostDocuments(snapshot.additionalCostDocuments, timeZone),
    referencedCostDocuments: snapshot.referencedCostDocuments.length ? snapshot.referencedCostDocuments : null,
    financialDiscount: snapshot.financialDiscount,
  });

  const focusCostCenter = () => {
    centerFieldRef.current?.scrollIntoView({ block: "nearest" });
    centerFieldRef.current?.querySelector<HTMLButtonElement>('[role="combobox"]')?.focus({ preventScroll: true });
  };

  const persistOnce = async (notify: boolean) => {
    if (isAssociating) return null;
    if (!centerId) {
      setValidationAction("draft");
      focusCostCenter();
      return null;
    }
    try {
      const saved = await save.mutateAsync(request());
      change({ concurrencyToken: saved.concurrencyToken });
      if (notify) {
        await onClear();
        toast.success("Borrador guardado y disponible para recuperar.");
      }
      return saved;
    } catch (error) {
      toast.error(apiStatusCode(error) === 409
        ? "El borrador cambió en otra sesión. Ábrelo desde la lista para revisar la versión actual antes de guardar."
        : apiErrorMessage(error, "No fue posible guardar el borrador."));
      return null;
    }
  };

  const persist = (notify = true) => {
    if (persistInFlight.current) return persistInFlight.current;
    const operation = persistOnce(notify).finally(() => {
      if (persistInFlight.current === operation) persistInFlight.current = null;
    });
    persistInFlight.current = operation;
    return operation;
  };

  const addProduct = (product: GoodsReceiptProduct) => {
    const current = draftRef.current;
    if (!current || current.draftId !== draft.draftId || current.supplierId !== draft.supplierId ||
        current.purchaseOrderId !== draft.purchaseOrderId) return;
    const existing = current.lines.find((line) => line.productId === product.productId);
    const lineIndex = existing ? current.lines.findIndex((line) => line.productId === product.productId) : current.lines.length;
    const lines = existing
      ? current.lines.map((line) => line.lineNumber === existing.lineNumber
        ? withDerivedWeight({
          ...line,
          presentationQuantity: line.presentationQuantity + 1,
          quantity: line.quantity + line.unitsPerPresentation,
        }) : line)
      : [...current.lines, {
        lineNumber: Math.max(current.lastLineNumber ?? 0, ...current.lines.map(line => line.lineNumber)) + 1,
        productId: product.productId,
        description: product.name, quantity: 1,
        unitCost: product.latestUnitCost ?? 0,
        discountAmount: 0, taxCode: product.taxCode, taxRate: product.taxRate, taxTreatment: product.taxTreatment,
        presentationName: goodsReceiptUnitLabel(product.baseUnitCode),
        presentationQuantity: 1, unitsPerPresentation: 1,
        baseUnitCode: product.baseUnitCode,
        preferredPresentationName: product.purchasePresentationName,
        preferredUnitsPerPresentation: product.unitsPerPresentation,
        latestUnitCost: product.latestUnitCost,
        averageUnitCost: product.averageUnitCost,
        unitGrossWeightKg: product.unitGrossWeightKg,
        totalGrossWeightKg: product.unitGrossWeightKg ?? null,
      } satisfies GoodsReceiptLine];
    onChange({ ...current, lines, lastLineNumber: Math.max(current.lastLineNumber ?? 0, ...lines.map(line => line.lineNumber)) });
    setProductSearch("");
    requestAnimationFrame(() => requestAnimationFrame(() => {
      const quantity = editorCellRefs.current.get(editorCellKey(lines[lineIndex].productId, "quantity"));
      quantity?.focus();
      quantity?.select();
      quantity?.scrollIntoView({ block: "nearest" });
    }));
  };

  const selectProduct = (product: GoodsReceiptProduct) => {
    setProductMenuOpen(false);
    selectSupplierProduct(product, addProduct);
  };

  const moveEditorFocus = (
    event: KeyboardEvent<HTMLInputElement>,
    productId: string,
    field: GoodsReceiptEditorField,
  ) => {
    const rowIndex = draft.lines.findIndex(line => line.productId === productId);
    const target = nextGoodsReceiptEditorTarget(rowIndex, field, event.key, draft.lines.length);
    if (!target) return;
    event.preventDefault();
    if (target.kind === "product-search") {
      scanRef.current?.focus();
      scanRef.current?.select();
      return;
    }
    const nextLine = draft.lines[target.rowIndex];
    const input = editorCellRefs.current.get(editorCellKey(nextLine.productId, target.field));
    input?.focus();
    input?.select();
    input?.scrollIntoView({ block: "nearest" });
  };

  const capture = (event: KeyboardEvent<HTMLInputElement>) => {
    if (event.key === "Escape") {
      event.preventDefault();
      event.stopPropagation();
      setProductMenuOpen(false);
      return;
    }
    if (event.key === "ArrowDown" && productItems.length > 0) {
      event.preventDefault();
      setProductMenuOpen(true);
      setActiveProductIndex((current) => Math.min(current + 1, productItems.length - 1));
      return;
    }
    if (event.key === "ArrowUp" && productItems.length > 0) {
      event.preventDefault();
      setProductMenuOpen(true);
      setActiveProductIndex((current) => Math.max(current - 1, 0));
      return;
    }
    if (event.key !== "Enter") return;
    event.preventDefault();
    const selectedProduct = productItems[activeProductIndex] ?? productItems[0];
    if (selectedProduct) selectProduct(selectedProduct);
  };

  const updateReceiptLine = (lineNumber: number, values: Partial<GoodsReceiptLine>) =>
    change({ lines: draft.lines.map((line) =>
      line.lineNumber === lineNumber ? withDerivedWeight({ ...line, ...values }) : line) });

  const deleteDraft = async () => {
    try {
      await discardGoodsReceiptDraft(
        draft.concurrencyToken,
        (concurrencyToken) => remove.mutateAsync({ draftId: draft.draftId, concurrencyToken }),
        onClear,
      );
      toast.success("El borrador fue eliminado.");
    } catch { toast.error("No fue posible eliminar el borrador."); }
  };

  const confirmIssues: string[] = [];
  if (mainPreference.error) confirmIssues.push(mainPreference.error);
  const centerIssue = centerId ? null : "Selecciona el centro de costo.";
  if (!draft.supplierId) confirmIssues.push("Selecciona el proveedor.");
  else if (!costEdit && !draft.partySiteId) confirmIssues.push(draft.purchaseOrderId
    ? "La recepción necesita una sede comercial activa del proveedor de la orden."
    : "Selecciona la sede del proveedor.");
  if (centerIssue) confirmIssues.push(centerIssue);
  if (!draft.warehouseId) confirmIssues.push("Selecciona la bodega.");
  if (!draft.purchaseEvidenceType) confirmIssues.push("Selecciona el tipo de soporte.");
  if (!draft.lines.length) confirmIssues.push("Agrega al menos un producto.");
  if (!draft.supplierInvoiceDate) confirmIssues.push("Indica la fecha de emisión del documento de compra.");
  if (draft.supplierId && draft.supplierInvoiceDate && (!draft.dueDate || dateInput(draft.dueDate) < dateInput(draft.supplierInvoiceDate)))
    confirmIssues.push("Indica un vencimiento igual o posterior a la fecha de emisión.");
  if (["SupplierElectronicInvoice", "ForeignCommercialInvoice"].includes(draft.purchaseEvidenceType) && !draft.supplierInvoiceNumber.trim())
    confirmIssues.push("Indica el número de la factura del proveedor.");
  const validationIssues = validationAction === "confirm" ? confirmIssues
    : validationAction === "draft" && centerIssue ? [centerIssue] : [];

  const confirmEntry = async () => {
    const purchaseEvidenceType = draft.purchaseEvidenceType;
    if (!purchaseEvidenceType || confirmIssues.length) {
      setValidationAction("confirm");
      if (!centerId) focusCostCenter();
      return;
    }
    setValidationAction(null);
    if (!costEdit && (!allowEvidence(purchaseEvidenceType)
      || draft.additionalCostDocuments.some(document => !allowEvidence(document.purchaseEvidenceType)))) return;
    try {
      const savedEdit = costEdit ? await persist(false) : null;
      if (costEdit && !savedEdit) return;
      if (draft.withholdingAdjustments?.length &&
          (!withholdingPreview.data || withholdingPreview.isFetching || withholdingPreview.isError)) {
        toast.error("Espera el cálculo actualizado de las retenciones antes de confirmar.");
        return;
      }
      if (draft.additionalCostDocuments.some(document => document.withholdingAdjustments?.length &&
          (!costWithholdingById.has(document.costDocumentId) || costWithholdingBatch.isFetching || costWithholdingBatch.isError))) {
        toast.error("Revisa las retenciones de las facturas adicionales antes de confirmar.");
        return;
      }
      const accepted = await confirm.mutateAsync({
        documentId: costEdit ? draft.costEditRevisionId! : draft.draftId,
        costCenterId: centerId,
        businessId, warehouseId: draft.warehouseId,
        costEditOfReceiptId: draft.costEditOfReceiptId ?? null,
        costEditDraftId: costEdit ? draft.draftId : null,
        baseCostRevisionNumber: draft.baseCostRevisionNumber ?? null,
        supplierId: draft.supplierId, partySiteId: draft.partySiteId || null,
        supplierInvoiceNumber: ["SupplierElectronicInvoice", "ForeignCommercialInvoice"].includes(purchaseEvidenceType)
          ? draft.supplierInvoiceNumber.trim() || null : null,
        supplierInvoiceDate: toIsoOrNull(draft.supplierInvoiceDate, timeZone),
        receivedAt: draft.originalReceivedAt ?? goodsReceiptConfirmationReceivedAt(businessDateTimeAt(draft.receivedAt, timeZone)), createsPayable: true,
        dueDate: toIsoOrNull(draft.dueDate, timeZone),
        currencyCode: draft.currencyCode, notes: draft.notes.trim() || null, lines: draft.lines.map(withDerivedWeight),
        draftConcurrencyToken: savedEdit?.concurrencyToken ?? null,
        withholdingConceptCode: draft.withholdingConceptCode.trim() || null,
        withholdingJurisdictionCode: null,
        withholdingAdjustments: draft.withholdingAdjustments ?? null,
        withholdingReviewHash: withholdingPreview.data?.reviewHash ?? null,
        purchaseEvidenceType,
        purchaseOrderId: draft.purchaseOrderId || null,
        purchaseOrderAmendment: draft.purchaseOrderAmendment ?? null,
        exchangeRate: draft.exchangeRate, exchangeRateDate: draft.exchangeRateDate || null,
        exchangeRateSource: draft.exchangeRateSource,
        referencedCostDocuments: draft.referencedCostDocuments.length ? draft.referencedCostDocuments : null,
        financialDiscount: draft.financialDiscount,
        additionalCostDocuments: serializeCostDocuments(draft.additionalCostDocuments, timeZone).map(document => ({
          ...document, withholdingReviewHash: costWithholdingById.get(document.costDocumentId)?.reviewHash ?? null,
        })),
      });
      try {
        await onClear();
      } catch {
        return;
      }
      toast.success(costEdit
        ? `El ajuste de costos de ${accepted.documentNumber} fue enviado al motor.`
        : `${accepted.documentNumber} fue confirmada y enviada al motor.`, {
        duration: 12000,
        action: {
          label: "Revisar precios",
          onClick: () => router.push(`/dashboard/products/pricing?sourceDocumentId=${accepted.documentId}`),
        },
      });
    } catch (error) {
      if (apiStatusCode(error) === 409) {
        try {
          await goodsReceiptsApi.getDetail(draft.draftId);
          try {
            await onClear();
          } catch {
            return;
          }
          toast.error("Esta entrada ya había sido confirmada. Se eliminó la recuperación local que había quedado abierta.");
          return;
        } catch (lookupError) {
          if (apiStatusCode(lookupError) !== 404) {
            toast.error(apiErrorMessage(lookupError, "No fue posible verificar la entrada ya confirmada."));
            return;
          }
        }
      }
      const message = error && typeof error === "object" && "message" in error
        ? String(error.message)
        : "No fue posible confirmar. Revisa factura duplicada, permisos y datos.";
      toast.error(message);
    }
  };

  return <Dialog open={open} onOpenChange={(value) => !value && !loadingOrder && onClose()}>
    <DialogContent onEscapeKeyDown={(event) => { if (productMenuOpen) { event.preventDefault(); setProductMenuOpen(false); } }} className="flex max-h-[94dvh] w-[94vw] max-w-6xl flex-col overflow-hidden p-0">
      <DialogHeader className="shrink-0 border-b px-6 py-5">
        <DialogTitle className="flex items-center gap-2">
          <Truck className="h-5 w-5 text-primary" /> {costEdit ? "Editar compra" : "Recepción de compra"}
        </DialogTitle>
        <DialogDescription>
          {costEdit
            ? "Puedes guardar un borrador y retomarlo después. Al guardar cambios se ajustan las diferencias de la compra."
            : draft.concurrencyToken
            ? "Borrador guardado. Puedes continuarlo, confirmarlo o eliminarlo."
            : "Captura local sin guardar. Cerrar conserva lo digitado en este dispositivo."}
        </DialogDescription>
      </DialogHeader>

      {loadingOrder && <p role="status" className="px-6 py-2 text-sm text-muted-foreground">Guardando vínculo con la orden…</p>}
      <div inert={loadingOrder} className="min-h-0 flex-1 space-y-5 overflow-y-auto px-6 py-5">
        {options.isError && <div role="alert" className="flex flex-wrap items-center justify-between gap-3 rounded-xl border border-amber-300 bg-amber-50 p-3 text-sm text-amber-900">
          <span className="flex min-w-0 items-start gap-2"><CircleAlert className="mt-0.5 h-4 w-4 shrink-0" />
            <span>No fue posible cargar los catálogos de recepción. Los campos dependientes y el guardado quedan bloqueados hasta recuperarlos.</span>
          </span>
          <Button type="button" size="sm" variant="outline" disabled={options.isFetching} onClick={() => void options.refetch()}>
            {options.isFetching ? "Reintentando…" : "Reintentar"}
          </Button>
        </div>}
        {!costEdit && <section className="rounded-2xl border border-primary/20 bg-primary/5 p-4">
          <Field label="Orden de compra (opcional)">
            <Select value={draft.purchaseOrderId || "__none"} disabled={loadingOrder || save.isPending || confirm.isPending} onValueChange={async (value) => {
              const controller = new AbortController();
              orderRequest.current = controller;
              setLoadingOrder(true);
              try {
                const order = value === "__none" ? null : await purchaseOrdersApi.receiptSource(value, controller.signal);
                const current = draftRef.current;
                if (controller.signal.aborted || !current) return;
                const sameSupplier = order?.supplierId === current.supplierId;
                const next: EditorDraft = order ? {
                  ...current,
                  purchaseOrderId: order.purchaseOrderId,
                  purchaseOrderAmendment: order.amendmentNumber ?? null,
                  costCenterId: order.costCenterId,
                  warehouseId: order.warehouseId,
                  supplierId: order.supplierId,
                  withholdingAdjustments: sameSupplier ? input?.withholdingAdjustments : undefined,
                  partySiteId: "",
                  purchaseEvidenceType: sameSupplier ? current.purchaseEvidenceType : "",
                  supplierInvoiceNumber: sameSupplier ? current.supplierInvoiceNumber : "",
                  dueDate: sameSupplier ? current.dueDate : "",
                  notes: order.notes ?? "",
                  lines: order.lines.map((line, index) => ({
                    lineNumber: index + 1,
                    productId: line.productId,
                    description: line.description,
                    quantity: line.remainingQuantity,
                    unitCost: line.unitCost,
                    discountAmount: 0,
                    commercialDiscountPercent: line.discountAmount > 0 && line.unitCost > 0
                      ? Math.min(100, 100 * line.discountAmount / (line.orderedQuantity * line.unitCost))
                      : null,
                    taxCode: line.taxCode, taxRate: line.taxRate,
                    taxTreatment: line.taxTreatment as GoodsReceiptLine["taxTreatment"],
                    baseUnitCode: line.baseUnitCode ?? undefined,
                    preferredPresentationName: (line.unitsPerPresentation !== 1 ? line.presentationName : line.preferredPresentationName) ?? undefined,
                    preferredUnitsPerPresentation: (line.unitsPerPresentation !== 1 ? line.unitsPerPresentation : line.preferredUnitsPerPresentation) ?? undefined,
                    presentationName: line.presentationName,
                    presentationQuantity: line.remainingQuantity / line.unitsPerPresentation,
                    unitsPerPresentation: line.unitsPerPresentation,
                    purchaseOrderLineId: line.lineId,
                    overReceiptReason: null,
                    orderedQuantity: line.orderedQuantity,
                    remainingQuantity: line.remainingQuantity,
                    unitGrossWeightKg: line.unitGrossWeightKg,
                    totalGrossWeightKg: line.unitGrossWeightKg
                      ? Math.round(line.remainingQuantity * line.unitGrossWeightKg * 1_000_000) / 1_000_000
                      : null,
                  })),
                } : {...current, purchaseOrderId: "", purchaseOrderAmendment: null, lines: []};
                if (order || current.concurrencyToken) {
                  const input = request(next, next.costCenterId ?? centerId);
                  const saved = await save.mutateAsync({...input, createsPayable: input.dueDate !== null});
                  next.concurrencyToken = saved.concurrencyToken;
                }
                setSelectedSupplier(null);
                onChange(next);
                if (order) toast.success(`${order.documentNumber} fue recuperada. Puedes ajustar las cantidades realmente recibidas.`);
              } catch (error) {
                if (!controller.signal.aborted) toast.error(apiErrorMessage(error, "No fue posible cambiar la orden de compra."));
              } finally {
                if (!controller.signal.aborted) {
                  orderRequest.current = null;
                  setLoadingOrder(false);
                }
              }
            }}>
              <SelectTrigger><SelectValue placeholder="Sin orden de compra" /></SelectTrigger>
              <SelectContent>
                <SelectItem value="__none">Sin orden de compra</SelectItem>
                {(availableOrders.data ?? []).map((order) =>
                  <SelectItem key={order.purchaseOrderId} value={order.purchaseOrderId}>
                    {order.documentNumber} · {order.supplierName} · pendiente {Math.max(0, 100 - order.fulfillmentPercent).toFixed(1)} %
                  </SelectItem>)}
              </SelectContent>
            </Select>
          </Field>
          <p className="mt-2 text-xs text-muted-foreground">{draft.purchaseOrderId
            ? "Puedes ajustar las cantidades de la orden. Para recibir otros productos, registra una recepción sin orden."
            : "Puedes recibir directamente sin orden. Si eliges una, se carga su saldo pendiente."}</p>
        </section>}
        <section className="space-y-4 rounded-2xl border bg-muted/20 p-4">
          <div className="grid items-start gap-4 md:grid-cols-2 xl:grid-cols-4">
            <Field label={draft.purchaseOrderId || costEdit ? "Proveedor" : "Proveedor · sede"}>
              {costEdit ? <Input value={draft.costEditSupplierName ?? "Proveedor de la recepción"} readOnly aria-label="Proveedor de la recepción" /> :
              draft.purchaseOrderId ? <>
                <Input readOnly aria-label="Proveedor de la orden" value={linkedSupplier.data?.supplier?.displayName ??
                  availableOrders.data?.find((order) => order.purchaseOrderId === draft.purchaseOrderId)?.supplierName ?? ""} />
                {linkedSupplier.isError && <div role="alert" className="flex flex-wrap items-center gap-2 text-xs text-destructive">
                  No fue posible cargar los datos del proveedor.
                  <Button type="button" size="sm" variant="outline" onClick={() => void linkedSupplier.refetch()}>Reintentar</Button>
                </div>}
                {linkedSupplier.isSuccess && !draft.partySiteId && !linkedSupplier.data.defaultSiteId &&
                  <p role="alert" className="text-xs text-destructive">Configura una sede principal activa en la ficha del proveedor.</p>}
              </> : <SupplierSiteSelect value={draft.partySiteId} placeholder="Buscar proveedor y sede"
                onResolved={(supplier)=>{
                  if(supplier?.supplierId===draft.supplierId){
                    setSelectedSupplier(supplier);
                    const issueDate=draft.supplierInvoiceDate||todayInput();
                    const dueDate=draft.dueDate||plusDaysFrom(issueDate,supplier.supplierDefaultPaymentDueDays??30);
                    if(issueDate!==draft.supplierInvoiceDate||dueDate!==draft.dueDate)change({supplierInvoiceDate:issueDate,dueDate});
                  }
                }}
                onChange={requestSupplierChange}/>}
            </Field>
            <Field label="Bodega">
              <Select value={draft.warehouseId} disabled={costEdit || !!draft.purchaseOrderId} onValueChange={(value) => change({ warehouseId: value })}>
                <SelectTrigger><SelectValue placeholder="Seleccionar bodega" /></SelectTrigger>
                <SelectContent>{options.data?.warehouses.map((item) =>
                  <SelectItem key={item.warehouseId} value={item.warehouseId}>
                    {item.name} · {item.code}
                  </SelectItem>)}</SelectContent>
              </Select>
            </Field>
            <Field label="Centro de costo *">
              <div ref={centerFieldRef}>
                <CostCenterSelect value={centerId} disabled={!!draft.originalCostCenterId} ariaLabel="Centro de costo de compra"
                  selected={centerId ? centerLabels.data?.get(centerId) ?? sole : undefined}
                  className={validationAction && centerIssue ? "border-destructive" : undefined}
                  onChange={costCenterId => change({ costCenterId })} />
              </div>
            </Field>
            <Field label="Moneda">
              <Select value={draft.currencyCode} disabled={costEdit} onValueChange={(currencyCode) => change({
                currencyCode, exchangeRate: currencyCode === "COP" ? 1 : draft.exchangeRate,
                exchangeRateDate: currencyCode === "COP" ? dateInput(draft.supplierInvoiceDate) : (draft.exchangeRateDate || dateInput(draft.supplierInvoiceDate)),
                exchangeRateSource: currencyCode === "COP" ? "FunctionalCurrency" :
                  (draft.exchangeRateSource === "FunctionalCurrency"
                    ? options.data?.exchangeRateSources[0]?.code ?? "" : draft.exchangeRateSource),
              })}><SelectTrigger disabled={options.isLoading || !(options.data?.purchaseCurrencies.length)}><SelectValue placeholder="Cargando monedas…" /></SelectTrigger><SelectContent>
                {(options.data?.purchaseCurrencies ?? []).map((item) => <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}
              </SelectContent></Select>
            </Field>
          </div>
          <div className={`grid items-start gap-4 md:grid-cols-2 ${hasSupplierInvoiceNumber ? "xl:grid-cols-4" : "xl:grid-cols-3"}`}>
            <Field label={<span className="flex items-center gap-2">Tipo de soporte
              {draft.purchaseEvidenceType === "InternalReceiptVoucher" &&
                <TooltipProvider delayDuration={100}>
                  <Tooltip>
                    <TooltipTrigger asChild>
                      <button type="button" aria-label="Información sobre el comprobante interno"
                        className="rounded-full text-amber-600 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring">
                        <CircleAlert className="h-4 w-4" />
                      </button>
                    </TooltipTrigger>
                    <TooltipContent className="max-w-xs">
                      Sólo registra inventario, cuenta por pagar y contabilidad. No genera documento fiscal ni IVA descontable.
                    </TooltipContent>
                  </Tooltip>
                </TooltipProvider>}
            </span>}>
              <Select value={draft.purchaseEvidenceType} disabled={(costEdit && !canLinkSupplierInvoice) || !draft.supplierId}
                onValueChange={(value: PurchaseEvidenceType) => {
                  if (!allowEvidence(value)) return;
                  change({ purchaseEvidenceType: value,
                  supplierInvoiceNumber: value === "SupplierElectronicInvoice" ? draft.supplierInvoiceNumber : "",
                  });
                }}>
                <SelectTrigger aria-label="Tipo de soporte"><SelectValue placeholder="Seleccionar soporte" /></SelectTrigger>
                <SelectContent>{visibleEvidenceTypes.map((item) =>
                  <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}</SelectContent>
              </Select>
            </Field>
            {hasSupplierInvoiceNumber &&
            <Field label="Factura del proveedor">
              <Input value={draft.supplierInvoiceNumber}
                onChange={(event) => change({ supplierInvoiceNumber: event.target.value })}
                placeholder="Número de factura" maxLength={80} />
            </Field>
            }
            <Field label="Fecha de emisión">
              <DatePicker today={localToday} value={dateInput(draft.supplierInvoiceDate)} onChange={(value) => change({
                supplierInvoiceDate:value,
                dueDate:costEdit ? draft.dueDate : plusDaysFrom(value,receiptSupplier?.supplierDefaultPaymentDueDays??30),
              })} />
            </Field>
            <Field label="Fecha de vencimiento">
              <DatePicker today={localToday} min={dateInput(draft.supplierInvoiceDate)||undefined}
                value={dateInput(draft.dueDate)} onChange={(dueDate)=>change({dueDate})} />
            </Field>
          </div>
          {draft.currencyCode !== "COP" && <div className="grid items-start gap-4 md:grid-cols-3">
            <Field label="Tasa pactada/registrada a COP"><FormattedNumberInput kind="currency" value={draft.exchangeRate}
              disabled={costEdit}
              onValueChange={(value) => change({ exchangeRate: value ?? 0 })} /></Field>
            <Field label="Fecha de la tasa"><DatePicker today={localToday} value={draft.exchangeRateDate} disabled={costEdit} onChange={(exchangeRateDate) => change({ exchangeRateDate })} /></Field>
            <Field label="Fuente de la tasa"><Select value={draft.exchangeRateSource} disabled={costEdit} onValueChange={(exchangeRateSource) => change({ exchangeRateSource })}>
              <SelectTrigger disabled={costEdit || options.isLoading || !(options.data?.exchangeRateSources.length)}><SelectValue placeholder="Selecciona la fuente" /></SelectTrigger>
              <SelectContent>{(options.data?.exchangeRateSources ?? []).map((item) => <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}</SelectContent>
            </Select></Field>
          </div>}
          {draft.purchaseEvidenceType === "BuyerElectronicSupportDocument" &&
            <p className="rounded-lg bg-primary/5 p-3 text-sm text-muted-foreground">
              Auraly asignará numeración, generará el CUDS y enviará el documento soporte a la DIAN.
            </p>}
        </section>
        <section className="space-y-3 rounded-2xl border p-4">
          <button type="button" className="flex w-full items-center justify-between text-left text-sm font-medium"
            aria-expanded={financialDiscountExpanded} onClick={() => setFinancialDiscountExpanded(value => !value)}>
            Descuento financiero acordado con el proveedor
            <ChevronDown className={`h-4 w-4 transition-transform ${financialDiscountExpanded ? "rotate-180" : ""}`} />
          </button>
          {financialDiscountExpanded && <div className="grid gap-3 md:grid-cols-3">
            <Field label="Descuento financiero (%)">
              <FormattedNumberInput kind="percent" ariaLabel="Descuento financiero (%)"
                value={draft.financialDiscount?.percent ?? ""}
                onValueChange={(percent) => change({ financialDiscount: percent && percent > 0
                  ? { percent, expectedOn: draft.financialDiscount?.expectedOn ?? null,
                    anticipateInCost: draft.financialDiscount?.anticipateInCost ?? false }
                  : null })} />
            </Field>
            {draft.financialDiscount && <><Field label="Fecha pactada (informativa)">
              <DatePicker today={localToday} value={draft.financialDiscount.expectedOn ?? ""}
                onChange={(expectedOn) => change({ financialDiscount: {
                  ...draft.financialDiscount!, expectedOn: expectedOn || null,
                } })} />
            </Field>
            <label className="flex items-center gap-2 self-end pb-2 text-sm">
              <Checkbox checked={draft.financialDiscount.anticipateInCost}
                onCheckedChange={(checked) => change({ financialDiscount: {
                  ...draft.financialDiscount!, anticipateInCost: checked === true,
                } })} />
              Aplicarlo al costo al confirmar la compra
            </label></>}
            <p className="text-xs text-muted-foreground md:col-span-3">
              Escribe el porcentaje para registrar el acuerdo; déjalo vacío si no hay descuento. Al pagar se confirma cuánto se obtuvo realmente. La fecha no lo aplica ni lo rechaza automáticamente.
            </p>
          </div>}
        </section>
        <section className="rounded-2xl border">
          {(costEdit || !draft.purchaseOrderId) && <div ref={productPickerRef} className="relative" onBlur={(event) => { if (!event.currentTarget.contains(event.relatedTarget as Node | null)) setProductMenuOpen(false); }}>
          <div className={`grid gap-3 border-b p-4 ${costEdit ? "lg:grid-cols-[minmax(0,1fr)_auto]" : "lg:grid-cols-[minmax(0,1fr)_auto_auto]"}`}>
            <div className="relative">
              <Barcode className="pointer-events-none absolute left-3 top-2.5 h-4 w-4 text-primary" />
              <Input ref={scanRef} className="pl-9" value={productSearch}
                disabled={!draft.supplierId || isAssociating}
                onFocus={() => setProductMenuOpen(true)}
                onClick={() => setProductMenuOpen(true)}
                onChange={(event) => { setProductSearch(event.target.value); setProductMenuOpen(true); }}
                onKeyDown={capture}
                placeholder={draft.supplierId
                  ? "Escanea o busca por código, referencia, nombre o código del proveedor"
                  : "Selecciona primero el proveedor"} />
            </div>
            {!costEdit && <Button type="button" variant={includeUnassociated ? "secondary" : "outline"}
              disabled={!draft.supplierId || isAssociating}
              onClick={() => {
                setIncludeUnassociated((current) => !current);
                setProductMenuOpen(true);
                requestAnimationFrame(() => scanRef.current?.focus());
              }}>
              <Search className="mr-2 h-4 w-4" />
              {includeUnassociated ? "Ver productos del proveedor" : "Buscar en todo el catálogo"}
            </Button>}
            <Button type="button" variant="outline"
              disabled={isAssociating || !productItems[activeProductIndex]}
              onClick={() => productItems[activeProductIndex] && selectProduct(productItems[activeProductIndex])}>
              <Plus className="mr-2 h-4 w-4" /> {isAssociating ? "Agregando…" : "Agregar"}
            </Button>
          </div>
          {productMenuOpen && productItems.length > 0 &&
            <div ref={productListRef} role="listbox" className="absolute inset-x-0 top-full z-20 max-h-56 overflow-y-auto rounded-b-xl border bg-background p-2 shadow-lg [&_strong]:font-normal"
              onScroll={(event) => {
                const target = event.currentTarget;
                if (target.scrollHeight - target.scrollTop - target.clientHeight < 80 && products.hasNextPage && !products.isFetchingNextPage) {
                  void products.fetchNextPage();
                }
              }}>
              {productItems.map((product, index) =>
                <button key={product.productId} type="button" role="option" data-product-option-index={index} aria-selected={index === activeProductIndex}
                  className={`flex w-full items-center justify-between rounded-lg px-3 py-2 text-left ${index === activeProductIndex ? "bg-emerald-50" : "hover:bg-muted"}`}
                  onMouseEnter={() => setActiveProductIndex(index)}
                  onClick={() => selectProduct(product)}
                  onMouseDown={(event) => event.preventDefault()}>
                  <span>
                    <span className="flex items-center gap-2">
                      <strong>{product.name}</strong>
                      {!product.isAssociated && <Badge variant="outline">Nuevo para este proveedor</Badge>}
                    </span>
                    <span className="text-xs text-muted-foreground">
                      {product.productCode}
                      {product.supplierProductCode ? ` · Prov. ${product.supplierProductCode}` : ""}
                    </span>
                  </span>
                  <span className="text-right text-xs">
                    <span className="block font-medium">Último {product.latestUnitCost == null ? "—" : formatCurrency(product.latestUnitCost)}</span>
                    <span className="block text-muted-foreground">Promedio {product.averageUnitCost == null ? "—" : formatCurrency(product.averageUnitCost)}</span>
                  </span>
                </button>)}
              {products.isFetchingNextPage && <p className="px-3 py-2 text-center text-xs text-muted-foreground">Cargando 10 más…</p>}
            </div>}
          {productMenuOpen && draft.supplierId && productSearch.trim().length === 0 && <div role="listbox" className="absolute inset-x-0 top-full z-20 rounded-b-xl border bg-background px-4 py-3 text-sm text-muted-foreground shadow-lg">Escribe al menos una letra, código o referencia para buscar.</div>}
          {productMenuOpen && draft.supplierId && productSearch.trim().length > 0 && !products.isLoading && productItems.length === 0 && <div role="listbox" className="absolute inset-x-0 top-full z-20 rounded-b-xl border bg-background px-4 py-3 text-sm text-muted-foreground shadow-lg">Sin resultados para esta búsqueda.</div>}
          </div>}
          <div className="overflow-x-auto">
            <table className="w-full min-w-[860px] table-fixed text-sm">
              <thead className="bg-muted/50 text-left text-xs font-semibold uppercase tracking-wide text-muted-foreground">
                <tr><th className="w-[25%] px-4 py-3">Producto</th><th className="w-[16%] px-3 py-3">Cantidad recibida</th>
                  <th className="w-[17%] px-3 py-3">Costo unitario</th><th className="w-[10%] px-3 py-3">Descuento</th>
                  <th className="w-[13%] px-3 py-3 text-right">IVA</th>
                  <th className="w-[14%] px-3 py-3 text-right">Total factura · {draft.currencyCode}</th>
                  <th className="w-[5%]" /></tr>
              </thead>
              <tbody>{draft.lines.map((line) => {
                const calculatedLine = calculateGoodsReceiptLine(line);
                const costPreview = purchaseCostByLine.get(line.lineNumber);
                const taxProfiles = options.data?.purchaseTaxProfiles;
                const currentTaxProfile = taxProfiles?.find(profile => profile.code === line.taxCode && profile.rate === line.taxRate);
                const canEditTax = !costEdit && line.taxTreatment !== "NotApplicable" && !!taxProfiles?.length;
                return <tr key={line.lineNumber} className="border-t align-top">
                  <td className="break-words px-4 py-3"><p className="font-semibold">{line.description}</p>
                    <p className="text-xs text-muted-foreground">Costo promedio {line.averageUnitCost == null ? "—" : formatCurrency(line.averageUnitCost)} · Último costo {line.latestUnitCost == null ? "—" : formatCurrency(line.latestUnitCost)}</p>
                    {line.unitsPerPresentation !== 1 && <p className="text-xs text-muted-foreground">{line.presentationQuantity} {line.presentationName.toLowerCase()} × {line.unitsPerPresentation} = {line.quantity} {goodsReceiptUnitLabel(line.baseUnitCode, line.quantity)}</p>}</td>
                  <td className="px-3 py-2"><FormattedNumberInput maximumFractionDigits={6}
                    ref={(element) => {
                      const key = editorCellKey(line.productId, "quantity");
                      if (element) editorCellRefs.current.set(key, element);
                      else editorCellRefs.current.delete(key);
                    }}
                    value={line.presentationQuantity || ""}
                    ariaLabel={`Cantidad en ${line.presentationName}`}
                    onValueChange={(amount) => {
                      const presentationQuantity = amount ?? 0;
                      updateReceiptLine(line.lineNumber, { presentationQuantity, quantity: calculateBaseQuantity(presentationQuantity, line.unitsPerPresentation) });
                    }}
                    onKeyDown={(event) => moveEditorFocus(event, line.productId, "quantity")} />
                    <PurchaseLineUnit
                      baseUnitCode={line.baseUnitCode ?? (line.unitsPerPresentation === 1 ? line.presentationName : undefined)}
                      label={`Presentación de ${line.description}`}
                      packageName={line.preferredPresentationName ?? line.presentationName}
                      packageUnits={line.preferredUnitsPerPresentation ?? line.unitsPerPresentation}
                      selectedUnits={line.unitsPerPresentation} disabled={costEdit}
                      onChange={(presentationName, unitsPerPresentation) => updateReceiptLine(line.lineNumber, {
                        presentationName, unitsPerPresentation, quantity: calculateBaseQuantity(line.presentationQuantity, unitsPerPresentation),
                      })} />
                    {line.remainingQuantity != null && <span className="mt-1 block text-xs text-muted-foreground">Pendiente en orden: {line.remainingQuantity}</span>}
                    {line.remainingQuantity != null && line.quantity > line.remainingQuantity && <Input className="mt-2" readOnly={costEdit} value={line.overReceiptReason ?? ""}
                      onChange={(event) => updateReceiptLine(line.lineNumber, { overReceiptReason: event.target.value })}
                      placeholder="Motivo obligatorio del excedente" maxLength={500} />}
                  </td>
                  <td className="space-y-1 px-3 py-2">
                    <FormattedNumberInput kind="currency"
                    ref={(element) => {
                      const key = editorCellKey(line.productId, "unitCost");
                      if (element) editorCellRefs.current.set(key, element);
                      else editorCellRefs.current.delete(key);
                    }}
                    ariaLabel={`Costo unitario de ${line.description}`}
                    value={line.unitCost} onValueChange={(value) =>
                      updateReceiptLine(line.lineNumber, { unitCost: value ?? 0 })}
                    onKeyDown={(event) => moveEditorFocus(event, line.productId, "unitCost")} />
                    {line.quantity > 0 && shouldShowLandedUnitCost(line.unitCost,
                      draft.currencyCode, draft.exchangeRate, costPreview?.purchaseUnitCost) &&
                      <div className="mt-1 text-right text-xs tabular-nums">
                      {(costPreview?.allocatedAdditionalCost ?? 0) > 0 && <p className="text-muted-foreground">Incluye +{formatCurrency(costPreview!.allocatedAdditionalCost / line.quantity)} COP prorrateado</p>}
                      {(costPreview?.anticipatedFinancialDiscountAmount ?? 0) > 0 && <p className="text-muted-foreground">Descuento financiero -{formatCurrency((costPreview?.anticipatedFinancialDiscountAmount ?? 0) / line.quantity)} COP</p>}
                      <p className="font-semibold">Costo total {costPreview?.purchaseUnitCost == null ? "—" : formatCurrency(costPreview.purchaseUnitCost)} COP</p>
                    </div>}
                  </td>
                  <td className="space-y-1 px-3 py-2">
                    <FormattedNumberInput kind="percent"
                      ariaLabel={`Descuento comercial (%) de ${line.description}`}
                      placeholder="Porcentaje"
                      value={line.commercialDiscountPercent ?? ""}
                      onValueChange={(value) => updateReceiptLine(line.lineNumber,
                        { commercialDiscountPercent: value, discountAmount: 0 })} />
                    <FormattedNumberInput kind="currency"
                    ref={(element) => {
                      const key = editorCellKey(line.productId, "discount");
                      if (element) editorCellRefs.current.set(key, element);
                      else editorCellRefs.current.delete(key);
                    }}
                    ariaLabel={`Descuento de ${line.description}`}
                    value={calculateGoodsReceiptDiscount(line)} onValueChange={(value) =>
                      updateReceiptLine(line.lineNumber, { discountAmount: value ?? 0, commercialDiscountPercent: null })}
                    onKeyDown={(event) => moveEditorFocus(event, line.productId, "discount")} /></td>
                  <td className="space-y-1 px-3 py-2 text-right">
                    {canEditTax ? <Select value={currentTaxProfile?.code ?? ""} onValueChange={(code) => {
                      const profile = taxProfiles.find(item => item.code === code);
                      if (profile) updateReceiptLine(line.lineNumber, { supplierTaxAmount: null, taxCode: profile.code,
                        taxRate: profile.rate, taxTreatment: profile.rate === 0 ? "NotApplicable" : line.taxTreatment });
                    }}>
                      <SelectTrigger aria-label={"IVA de compra de " + line.description} className="h-8 w-full px-2 text-xs">
                        <SelectValue placeholder={line.taxRate + " %"}>{line.taxRate} %</SelectValue>
                      </SelectTrigger>
                      <SelectContent>{taxProfiles.filter(profile => draft.purchaseEvidenceType === "ForeignCommercialInvoice" ? profile.rate === 0 : profile.rate > 0).map(profile =>
                        <SelectItem key={profile.code} value={profile.code}>{profile.name} · {profile.rate} %</SelectItem>)}</SelectContent>
                    </Select> : <p className="text-sm tabular-nums">{line.taxRate} %</p>}
                    {line.taxRate > 0 ? <FormattedNumberInput kind="currency" ariaLabel={`Valor de IVA de ${line.description}`}
                      className="h-8 text-right tabular-nums" value={calculatedLine.tax} onValueChange={supplierTaxAmount => updateReceiptLine(line.lineNumber, { supplierTaxAmount })} />
                      : <p className="font-medium tabular-nums">{formatCurrency(calculatedLine.tax, draft.currencyCode, 4)}</p>}
                    {line.supplierTaxAmount != null && <Button type="button" size="sm" variant="link" onClick={() => updateReceiptLine(line.lineNumber, { supplierTaxAmount: null })}>Usar IVA calculado</Button>}
                    <p className="text-xs text-muted-foreground">{purchaseTaxTreatmentLabels[line.taxTreatment]}</p>
                  </td>
                  <td className="px-3 py-4 text-right font-semibold tabular-nums">
                    {formatCurrency(calculatedLine.total)} {draft.currencyCode}
                  </td>
                  <td className="pr-3"><Button type="button" size="icon" variant="ghost"
                    aria-label={`Eliminar ${line.description}`}
                    onClick={() => change({ lines: draft.lines
                      .filter((item) => item.lineNumber !== line.lineNumber) })}>
                    <Trash2 className="h-4 w-4" /></Button></td>
                </tr>;
              })}</tbody>
            </table>
            {draft.lines.length === 0 && <div className="py-14 text-center text-muted-foreground">
              Selecciona el proveedor y escanea el primer producto.
            </div>}
          </div>
        </section>

        <section className="space-y-4 rounded-2xl border p-4">
          <button type="button" onClick={() => setCostsExpanded((current) => !current)}
            className="flex w-full items-center justify-between gap-4 text-left"
            aria-expanded={costsExpanded}>
            <span><strong className="block">Facturas y otros costos</strong>
              <small className="text-muted-foreground">Opcional · flete, seguro, gastos directos y costos de importación</small></span>
            <span className="flex items-center gap-2">
              {draft.additionalCostDocuments.length > 0 && <Badge variant="secondary">{draft.additionalCostDocuments.length}</Badge>}
              <ChevronDown className={`h-5 w-5 transition-transform ${costsExpanded ? "rotate-180" : ""}`} />
            </span>
          </button>
          {costsExpanded && <div className="space-y-5 border-t pt-4">
            <div className="flex flex-wrap items-start justify-between gap-3">
              <p className="max-w-3xl text-sm text-muted-foreground">Cada documento conserva su proveedor, vencimiento, IVA, retención y cuenta por pagar. Solo el valor marcado como capitalizable se distribuye al inventario.</p>
              <div className="flex flex-wrap gap-2">

                <Button type="button" variant="outline" onClick={addCostDocument}><Plus className="mr-2 h-4 w-4" />Agregar factura</Button>
                {canUseCostVouchers && <Button type="button" variant="outline" disabled={!options.data} onClick={() => setVoucherEditor("new")}><Plus className="mr-2 h-4 w-4" />Agregar comprobante</Button>}
              </div>
            </div>
            {draft.referencedCostDocuments.map(document => <div key={document.associationId} className="flex flex-wrap items-center gap-x-5 gap-y-2 rounded-xl border bg-card p-3 text-sm">
              <div className="min-w-0 flex-1 basis-56 break-words">
                <strong>{document.reference || document.entryNumber || "Comprobante contabilizado"}</strong>
                {document.reference && document.entryNumber && <p className="text-xs text-muted-foreground">{document.entryNumber}</p>}
                {document.partyName && <p className="mt-1">{document.partyName}</p>}
                {document.observation && <p className="mt-1 text-muted-foreground">{document.observation}</p>}
              </div>
              <p className="ml-auto text-right">{options.data?.purchaseCostAssociationModes?.find(item => item.code === document.mode)?.label}
                {document.mode === "Distribute" && <span className="block font-semibold tabular-nums">{formatCurrency(document.lines.reduce((sum, line) => sum + line.functionalAmount, 0))}</span>}</p>
              <div className="flex shrink-0 gap-2"><Button type="button" variant="outline" aria-label={`Revisar comprobante ${document.entryNumber ?? "asociado"}`} onClick={() => setVoucherEditor(document)}>Revisar comprobante</Button>
                <Button type="button" variant="ghost" aria-label={`Quitar comprobante ${document.entryNumber ?? "asociado"}`} onClick={() => change({ referencedCostDocuments: draft.referencedCostDocuments.filter(item => item.associationId !== document.associationId) })}><Trash2 className="h-4 w-4" /></Button></div>
            </div>)}
            {missingReferencedCostWeight && <p role="alert" className="text-sm text-destructive">{costEdit
              ? "Esta recepción no conserva pesos para todos los productos. Usa reparto por valor o manual; los pesos de la entrada confirmada no cambian."
              : "Hay un comprobante repartido por peso sin peso positivo en todos los productos. Revisa el comprobante y completa los pesos; ese importe todavía no se refleja en el costo por producto."}</p>}
            {costSupplierQuery.isError && <div role="alert" className="rounded-lg border border-destructive p-3 text-sm">
              No fue posible consultar los proveedores de las facturas adicionales.
              <Button type="button" variant="link" onClick={() => void costSupplierQuery.refetch()}>Reintentar</Button>
            </div>}
            {costWithholdingBatch.isError && <div role="alert" className="rounded-lg border border-destructive p-3 text-sm">
              No fue posible calcular las retenciones de las facturas adicionales. Revisa los documentos antes de confirmar.
              <Button type="button" variant="link" onClick={() => void costWithholdingBatch.refetch()}>Reintentar</Button>
            </div>}
            <CostDocumentGrid title="Facturas agregadas"
              documents={draft.additionalCostDocuments}
              supplierNames={resolvedCostSupplierNames}
              onOpen={(document) => editCostDocument(structuredClone(document))}
              onRemove={(id) => change({ additionalCostDocuments: draft.additionalCostDocuments.filter((document) => document.costDocumentId !== id) })} />
          </div>}
          {editingCostDocument && [editingCostDocument].map((document) => {
            const committedIndex = draft.additionalCostDocuments.findIndex((item) => item.costDocumentId === document.costDocumentId);
            const withholding = editingCostWithholdingPreview;
            const rate = document.currencyCode === "COP" ? 1 : document.exchangeRate;
            const documentNet = document.lines.reduce((sum, line) => sum + line.amount, 0);
            const documentTax = document.lines.reduce((sum, line) => sum + line.taxAmount, 0);
            const functionalGross = (documentNet + documentTax) * rate;
            const evidenceLabel = options.data?.purchaseCostEvidenceTypes.find((item) =>
              item.code === document.purchaseEvidenceType)?.label ?? document.purchaseEvidenceType;
            const supplierPolicy = costSupplierPolicy(document.supplierId);
            const allowedCostEvidenceTypes = allowedPurchaseEvidenceTypes(supplierPolicy);
            return <Dialog key={document.costDocumentId} open onOpenChange={(value) => !value && closeCostDocument()}>
              <DialogContent className="flex max-h-[92dvh] max-w-6xl flex-col overflow-hidden p-0">
              <DialogHeader className="border-b px-6 py-5">
                <DialogTitle>{committedIndex >= 0 ? "Editar" : "Agregar"} documento adicional</DialogTitle>
                <DialogDescription>{evidenceLabel}. Captura sus conceptos, impuestos, distribución y vencimiento independiente.{document.purchaseEvidenceType === "BuyerElectronicSupportDocument" ? " Auraly asignará el número y lo enviará a la DIAN al confirmar." : ""}</DialogDescription>
              </DialogHeader>
              <div className="space-y-4 overflow-y-auto px-6 py-5">
              <div className="grid gap-3 md:grid-cols-2 xl:grid-cols-4">
                <Field label="Proveedor · sede"><SupplierSiteSelect value={document.partySiteId??""} placeholder="Buscar proveedor y sede"
                  onResolved={(supplier) => {
                    setCostSupplierNames((names) => ({ ...names, [supplier.supplierId]: supplier.displayName }));
                    setCostSupplierPolicies((policies) => ({ ...policies, [supplier.supplierId]: supplier.supplierPurchaseEvidencePolicy ?? null }));
                  }}
                  onChange={(partySiteId, supplier) => {
                    if (supplier) {
                      setCostSupplierNames((names) => ({ ...names, [supplier.supplierId]: supplier.displayName }));
                      setCostSupplierPolicies((policies) => ({ ...policies, [supplier.supplierId]: supplier.supplierPurchaseEvidencePolicy ?? null }));
                    }
                    const policy = supplier?.supplierPurchaseEvidencePolicy ?? null;
                    const nextEvidence = supplier && document.purchaseEvidenceType !== "ImportDeclaration" &&
                      !allowedPurchaseEvidenceTypes(policy).includes(document.purchaseEvidenceType)
                      ? (policy ?? "InternalReceiptVoucher") : document.purchaseEvidenceType;
                    updateCostDocument({ supplierId: supplier?.supplierId ?? "", partySiteId: partySiteId || null,
                      purchaseEvidenceType: nextEvidence, documentNumber: nextEvidence === "BuyerElectronicSupportDocument" ? "" : document.documentNumber });
                  }} /></Field>
                <Field label="Soporte"><Select value={document.purchaseEvidenceType} onValueChange={(purchaseEvidenceType: PurchaseEvidenceType) => { if (allowEvidence(purchaseEvidenceType)) updateCostDocument({ purchaseEvidenceType, documentNumber: purchaseEvidenceType === "BuyerElectronicSupportDocument" ? "" : document.documentNumber }); }}><SelectTrigger disabled={options.isLoading || !(options.data?.purchaseCostEvidenceTypes.length)}><SelectValue placeholder="Cargando soportes…" /></SelectTrigger><SelectContent>{(options.data?.purchaseCostEvidenceTypes ?? []).filter((item) => (item.code === "ImportDeclaration" || allowedCostEvidenceTypes.includes(item.code)) && (!costEdit || item.code === "SupplierElectronicInvoice" || item.code === "InternalReceiptVoucher")).map((item) => <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}</SelectContent></Select></Field>
                <Field label="Número">{document.purchaseEvidenceType === "BuyerElectronicSupportDocument" ? <Input readOnly value="Se asignará al confirmar" /> : <Input value={document.documentNumber} maxLength={80} onChange={(event) => updateCostDocument({ documentNumber: event.target.value })} />}</Field>
                <Field label="Fecha de emisión"><DatePicker today={localToday} value={dateInput(document.issuedAt)} onChange={(issuedAt) => updateCostDocument({ issuedAt })} /></Field>
                <Field label="Moneda"><Select value={document.currencyCode} onValueChange={(currencyCode) => updateCostDocument({ currencyCode, exchangeRate: currencyCode === "COP" ? 1 : document.exchangeRate, exchangeRateSource: currencyCode === "COP" ? "FunctionalCurrency" : (document.exchangeRateSource === "FunctionalCurrency" ? options.data?.exchangeRateSources[0]?.code ?? "" : document.exchangeRateSource) })}><SelectTrigger disabled={options.isLoading || !(options.data?.purchaseCurrencies.length)}><SelectValue placeholder="Cargando monedas…" /></SelectTrigger><SelectContent>{(options.data?.purchaseCurrencies ?? []).map((item) => <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}</SelectContent></Select></Field>
                {document.currencyCode !== "COP" && <><Field label="Tasa pactada/registrada a COP"><FormattedNumberInput kind="currency" value={document.exchangeRate} onValueChange={(value) => updateCostDocument({ exchangeRate: value ?? 0 })} /></Field><Field label="Fecha de la tasa"><DatePicker today={localToday} value={document.exchangeRateDate?.slice(0, 10) ?? document.issuedAt.slice(0, 10)} onChange={(exchangeRateDate) => updateCostDocument({ exchangeRateDate })} /></Field><Field label="Fuente de la tasa"><Select value={document.exchangeRateSource} onValueChange={(exchangeRateSource) => updateCostDocument({ exchangeRateSource })}><SelectTrigger disabled={options.isLoading || !(options.data?.exchangeRateSources.length)}><SelectValue placeholder="Selecciona la fuente" /></SelectTrigger><SelectContent>{(options.data?.exchangeRateSources ?? []).map((item) => <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}</SelectContent></Select></Field></>}
                <Field label="Condición"><Input readOnly value="Crédito · cuenta por pagar independiente" /></Field>
                {document.createsPayable && <Field label="Vencimiento"><DatePicker today={localToday} min={dateInput(document.issuedAt)} value={dateInput(document.dueDate ?? "")} onChange={(dueDate) => updateCostDocument({ dueDate })} /></Field>}

              </div>
              <div className="space-y-3">
                {document.lines.map((line) => {
                  const allocationLabel = options.data?.purchaseCostAllocationMethods.find((item) => item.code === line.allocationMethod)?.label ?? line.allocationMethod;
                  const capitalizedTax = line.taxTreatment === "CapitalizedCost" ? line.taxAmount : 0;
                  const manualTarget = (line.amount + capitalizedTax) * rate;
                  const manualAssigned = line.manualAllocations?.reduce((sum, allocation) => sum + allocation.functionalAmount, 0) ?? 0;
                  return <div key={line.lineNumber} className="space-y-3 rounded-xl border bg-background p-3">
                    <div className="flex justify-end">
                      {document.lines.length > 1 && <Button type="button" size="icon" variant="ghost" aria-label={`Eliminar concepto ${line.lineNumber}`} onClick={() => removeCostLine(document, line.lineNumber)}><Trash2 className="h-4 w-4" /></Button>}</div>
                    <div className="grid gap-3 md:grid-cols-2 xl:grid-cols-4">
                      <Field label="Concepto"><Select value={line.costKind} onValueChange={(costKind: PurchaseCostKind) => updateCostLine(document, line.lineNumber, { costKind, description: options.data?.purchaseCostKinds.find((item) => item.code === costKind)?.label ?? costKind, ...(costKind === "ImportVat" ? { amount: 0, taxCode: "01", taxRate: 19, taxTreatment: "DeductibleInputVat" as const, costTreatment: "Expense" as const, allocationMethod: "None" as const } : {}) })}><SelectTrigger disabled={options.isLoading || !(options.data?.purchaseCostKinds.length)}><SelectValue placeholder="Cargando conceptos…" /></SelectTrigger><SelectContent>{(options.data?.purchaseCostKinds ?? []).map((item) => <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}</SelectContent></Select></Field>
                      <Field label="Valor antes de IVA"><FormattedNumberInput kind="currency" value={line.amount} onValueChange={(value) => updateCostLine(document, line.lineNumber, { amount: value ?? 0, taxableBaseAmount: document.purchaseEvidenceType === "ImportDeclaration" ? line.taxableBaseAmount : value ?? 0, taxAmount: Math.round((document.purchaseEvidenceType === "ImportDeclaration" ? line.taxableBaseAmount : value ?? 0) * line.taxRate) / 100 })} /></Field>
                      <Field label="IVA del documento"><Select value={String(line.taxRate)} onValueChange={(value) => { const taxRate = Number(value); updateCostLine(document, line.lineNumber, { taxRate, taxAmount: Math.round(line.taxableBaseAmount * taxRate) / 100, taxTreatment: taxRate ? (line.taxTreatment === "CapitalizedCost" ? "CapitalizedCost" : "DeductibleInputVat") : "NotApplicable" }); }}><SelectTrigger disabled={options.isLoading || !(options.data?.purchaseTaxRates.length)}><SelectValue placeholder="Cargando tarifas…" /></SelectTrigger><SelectContent>{(options.data?.purchaseTaxRates ?? []).map((item) => <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}</SelectContent></Select></Field>
                      {document.purchaseEvidenceType === "ImportDeclaration" && <Field label="Base aduanera del IVA"><FormattedNumberInput kind="currency" value={line.taxableBaseAmount} onValueChange={(value) => updateCostLine(document, line.lineNumber, { taxableBaseAmount: value ?? 0, taxAmount: Math.round((value ?? 0) * line.taxRate) / 100 })} /></Field>}
                      {line.taxRate > 0 && <Field label="Tratamiento del IVA"><Select value={line.taxTreatment} onValueChange={(taxTreatment: "DeductibleInputVat" | "CapitalizedCost") => updateCostLine(document, line.lineNumber, { taxTreatment })}><SelectTrigger disabled={options.isLoading || !(options.data?.purchaseTaxTreatments.length)}><SelectValue placeholder="Cargando tratamientos…" /></SelectTrigger><SelectContent>{(options.data?.purchaseTaxTreatments ?? []).filter((item) => item.code !== "NotApplicable").map((item) => <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}</SelectContent></Select></Field>}
                      <Field label="Tratamiento del costo"><Select value={line.costTreatment} onValueChange={(costTreatment: "Capitalize" | "Expense") => updateCostLine(document, line.lineNumber, { costTreatment, allocationMethod: costTreatment === "Expense" ? "None" : (line.allocationMethod === "None" ? "Value" : line.allocationMethod), eligibleReceiptLineNumbers: null, manualAllocations: null })}><SelectTrigger disabled={options.isLoading || !(options.data?.purchaseCostTreatments.length)}><SelectValue placeholder="Cargando tratamientos…" /></SelectTrigger><SelectContent>{(options.data?.purchaseCostTreatments ?? []).map((item) => <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}</SelectContent></Select></Field>
                      {line.costTreatment === "Capitalize" && <Field label="Cómo prorratear"><Select value={line.allocationMethod} onValueChange={(allocationMethod: PurchaseCostAllocationMethod) => updateCostLine(document, line.lineNumber, { allocationMethod, eligibleReceiptLineNumbers: allocationMethod === "Manual" ? draft.lines.map((item) => item.lineNumber) : null, manualAllocations: allocationMethod === "Manual" ? draft.lines.map((item) => ({ receiptLineNumber: item.lineNumber, functionalAmount: 0 })) : null })}><SelectTrigger disabled={options.isLoading || !(options.data?.purchaseCostAllocationMethods.length)}><SelectValue placeholder="Cargando métodos…" /></SelectTrigger><SelectContent>{(options.data?.purchaseCostAllocationMethods ?? []).map((item) => <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}</SelectContent></Select></Field>}
                    </div>
                    {(line.allocationMethod === "Weight" || line.allocationMethod === "Volume") && <div className="grid gap-2 rounded-xl bg-muted/25 p-3 md:grid-cols-2"><p className="text-sm text-muted-foreground md:col-span-2">{costEdit ? "Se conserva la proporción registrada en la entrada confirmada." : line.allocationMethod === "Weight" ? "El peso total se calcula con la cantidad recibida y el peso en kg registrado en cada producto. Solo debes completar productos antiguos que aún no tengan peso." : "Indica el volumen total de cada producto; el motor usará esa proporción."}</p>{draft.lines.map((product) => <Field key={product.productId} label={product.description}>{line.allocationMethod === "Weight" && product.unitGrossWeightKg ? <div className="rounded-lg border bg-background px-3 py-2 text-sm"><strong>{new Intl.NumberFormat("es-CO", { maximumFractionDigits: 6 }).format(product.totalGrossWeightKg ?? 0)} kg</strong><p className="text-xs text-muted-foreground">{new Intl.NumberFormat("es-CO", { maximumFractionDigits: 6 }).format(product.unitGrossWeightKg)} kg por unidad × {new Intl.NumberFormat("es-CO", { maximumFractionDigits: 6 }).format(product.quantity)}</p></div> : <Input aria-label={`${line.allocationMethod === "Weight" ? "Peso" : "Volumen"} de ${product.description}`} type="number" min="0.000001" step="0.001" readOnly={costEdit} value={(line.allocationMethod === "Weight" ? product.totalGrossWeightKg : product.totalVolumeM3) ?? ""} onChange={(event) => updateReceiptLine(product.lineNumber, line.allocationMethod === "Weight" ? { totalGrossWeightKg: event.target.value === "" ? null : Number(event.target.value) } : { totalVolumeM3: event.target.value === "" ? null : Number(event.target.value) })} />}</Field>)}</div>}
                    {line.allocationMethod === "Manual" && <div className="grid gap-2 rounded-xl bg-muted/25 p-3 md:grid-cols-2"><p className="text-sm text-muted-foreground md:col-span-2">Distribuye exactamente {formatCurrency(manualTarget)} COP. La diferencia debe quedar en cero.</p>{draft.lines.map((product) => <Field key={product.productId} label={product.description}><FormattedNumberInput kind="currency" value={line.manualAllocations?.find((allocation) => allocation.receiptLineNumber === product.lineNumber)?.functionalAmount ?? 0} onValueChange={(value) => updateManualAllocation(document, line, product.lineNumber, value ?? 0)} /></Field>)}<p className={`text-sm font-medium md:col-span-2 ${Math.abs(manualTarget - manualAssigned) < 0.0001 ? "text-emerald-700" : "text-amber-700"}`}>Diferencia pendiente: {formatCurrency(manualTarget - manualAssigned)} COP</p></div>}
                    <div className="grid gap-3 text-sm md:grid-cols-3"><DocumentTotal label="Base" value={line.amount} suffix={document.currencyCode} /><DocumentTotal label="IVA" value={line.taxAmount} suffix={document.currencyCode} /><DocumentTotal label={line.costTreatment === "Capitalize" ? `Al inventario · ${allocationLabel}` : "Al gasto"} value={(line.amount + capitalizedTax) * rate} suffix="COP" /></div>
                  </div>;
                })}
                <Button type="button" variant="outline" size="sm" onClick={() => addCostLine(document)}><Plus className="mr-2 h-4 w-4" />Agregar concepto</Button>
              </div>
              <div className="rounded-xl border bg-emerald-50/40 p-3">
                <p className="text-sm font-semibold">Prorrateo en productos · vista previa</p>
                <div className="mt-2 grid gap-2 md:grid-cols-2">
                  {draft.lines.map(product => {
                    const preview = purchaseCostByLine.get(product.lineNumber);
                    return <div key={product.productId} className="flex items-start justify-between gap-3 rounded-lg bg-background px-3 py-2 text-sm">
                      <span className="min-w-0"><strong className="block truncate">{product.description}</strong>
                        <small className="text-muted-foreground">Costo total / unidad · COP</small></span>
                      <span className="shrink-0 text-right"><strong className="block">{preview?.purchaseUnitCost == null ? "—" : formatCurrency(preview.purchaseUnitCost)}</strong>
                        <small className="text-muted-foreground">Compra {formatCurrency(preview && product.quantity > 0 ? (preview.recognizedInventoryCost - preview.allocatedAdditionalCost) / product.quantity : 0)} + prorrateo {formatCurrency(preview && product.quantity > 0 ? preview.allocatedAdditionalCost / product.quantity : 0)}</small></span>
                    </div>;
                  })}
                </div>
              </div>
              <div className="grid gap-3 rounded-xl border bg-background p-3 text-sm md:grid-cols-2 xl:grid-cols-5">
                <DocumentTotal label="Subtotal" value={documentNet} suffix={document.currencyCode} />
                <DocumentTotal label="IVA del documento" value={documentTax} suffix={document.currencyCode} />
                <DocumentTotal label="Total bruto" value={documentNet + documentTax} suffix={document.currencyCode} />
                {document.currencyCode !== "COP" && <DocumentTotal label="Reconocido en COP" value={functionalGross} suffix="COP" />}
                <DocumentTotal label="Retenciones" value={withholding?.data?.withholdingTotal ? -withholding.data.withholdingTotal : 0} suffix="COP" />
                <DocumentTotal label="Neto por pagar" value={withholding?.data?.netAmount ?? functionalGross} suffix="COP" strong />
                <p className="text-xs text-muted-foreground md:col-span-2 xl:col-span-5">El IVA descontable se reconoce separado; únicamente las bases y los impuestos marcados como mayor valor se llevan al costo o gasto.</p>
                {withholding?.isFetching && <p className="text-xs text-muted-foreground md:col-span-2 xl:col-span-5">Calculando retenciones con el motor tributario…</p>}
                {withholding?.isError && <p role="alert" className="text-xs text-amber-700 md:col-span-2 xl:col-span-5">No fue posible calcular las retenciones.
                  <Button type="button" variant="link" disabled={withholding.isFetching} onClick={() => void costWithholdingBatch.refetch()}>Reintentar</Button></p>}
              </div>

              {costPreference.error && <p role="status">{costPreference.error}</p>}
              <WithholdingAdjustmentEditor bases={{ subtotal: documentNet * rate, vat: documentTax * rate }}
                adjustments={document.withholdingAdjustments ?? []} rules={withholdingRules.data ?? []}
                panel={{ lines: withholding?.data?.lines }}
                disabled={!canAdjustWithholdings || !document.supplierId || withholding.isFetching}
                onChange={withholdingAdjustments => updateCostDocument({withholdingAdjustments})}/>

              </div>
              <DialogFooter className="border-t px-6 py-4">
                <Button type="button" variant="outline" onClick={closeCostDocument}>Cancelar</Button>
                <Button type="button" onClick={saveCostDocument}>{committedIndex >= 0 ? "Guardar cambios" : "Agregar documento"}</Button>
              </DialogFooter>
              </DialogContent>
            </Dialog>;
          })}
        </section>

        <section className="grid items-start gap-4 xl:grid-cols-[minmax(0,2fr)_minmax(18rem,1fr)] xl:items-stretch">
          <div className="flex min-w-0 flex-col gap-2">
            <WithholdingAdjustmentEditor bases={{ subtotal: totals.net * mainRate, vat: totals.tax * mainRate }}
              adjustments={draft.withholdingAdjustments ?? []} rules={withholdingRules.data ?? []}
              panel={{ lines: withholdingPreview.data?.lines }}
              disabled={!canAdjustWithholdings || !withholdingPreviewReady || withholdingPreview.isFetching}
              onChange={withholdingAdjustments => change({withholdingAdjustments})} />
            {mainPreference.error && <p role="status" className="text-xs text-muted-foreground">{mainPreference.error}</p>}
            {!withholdingPreviewReady &&
              <p className="text-xs text-muted-foreground">Agrega un producto y completa la fecha, el soporte y los valores para habilitar la retención.</p>}
            <label className="flex min-w-0 flex-col gap-2 xl:flex-1">
              <span className="text-sm font-semibold">Observaciones</span>
              <Textarea value={draft.notes} onChange={(event) => change({ notes: event.target.value })}
                className="w-full resize-none xl:flex-1" rows={3} placeholder="Observaciones de recepción" maxLength={1000} />
            </label>
          </div>
          <dl className="min-w-0 space-y-2 rounded-2xl bg-slate-950 p-4 text-white sm:p-5">
            <p className="pb-1 text-xs font-semibold uppercase tracking-wide text-slate-300">{hasExtendedSummary ? "Resumen consolidado · COP" : "Resumen de la compra"}</p>
            {!hasExtendedSummary ? <>
              <Amount label="Subtotal antes de IVA" value={totals.net} />
              <Amount label="IVA de compra" value={totals.tax} />
              <Amount label="Total factura" value={totals.total} />
              <Amount label="Total retenciones" value={withholdingPreview.data?.withholdingTotal ? -withholdingPreview.data.withholdingTotal : 0} />
              {draft.financialDiscount?.anticipateInCost && <Amount label="Descuento financiero anticipado"
                value={-anticipatedFinancialDiscount} />}
              <Amount label="Neto por pagar"
                value={(withholdingPreview.data?.netAmount ?? totals.total) - anticipatedFinancialDiscount} strong />
            </> : <>
              <Amount label="Mercancía antes de IVA" value={totals.net * mainRate} />
              <Amount label="Costos capitalizados" value={additionalSummary.capitalized} />
              {!draft.lines.length && additionalSummary.capitalized > 0 && <p className="text-xs text-amber-300">Los cargos se conservan en el borrador. Agrega productos para repartirlos antes de confirmar.</p>}
              {referencedCostTotal > 0 && <Amount label="Costos de comprobantes existentes" value={referencedCostTotal} />}
              <Amount label="Costo total de los productos" value={purchaseCostPreview.reduce((sum, line) => sum + line.recognizedInventoryCost, 0)} />
              {additionalSummary.expensed > 0 && <Amount label="Costos llevados al gasto" value={additionalSummary.expensed} />}
              <Amount label="IVA descontable separado" value={mainDeductibleVat + additionalSummary.deductibleVat} />
              <Amount label="Total bruto de documentos" value={totals.total * mainRate + additionalSummary.gross} />
              {additionalSummary.withheld > 0 && <Amount label="Retenciones otras facturas" value={-additionalSummary.withheld} />}
              <Amount label="Total retenciones" value={totalWithheld ? -totalWithheld : 0} />
              {draft.financialDiscount?.anticipateInCost && <Amount label="Descuento financiero anticipado"
                value={-anticipatedFinancialDiscount} />}
              <Amount label="Cuentas por pagar netas" value={totalPayable} strong />
            </>}
            {draft.financialDiscount && !draft.financialDiscount.anticipateInCost &&
              <p className="text-xs text-slate-300">Descuento financiero pactado: {formatCurrency(agreedFinancialDiscount)}. Se confirmará al pagar; aún no reduce la obligación.</p>}
            <p className="pt-2 text-xs text-slate-300">Las retenciones reducen lo adeudado; no reducen el costo ni el IVA reconocido.</p>
            {!editingCostDocument && costWithholdingBatch.isFetching && <p role="status" className="text-right text-xs text-slate-300">Calculando retenciones de las facturas adicionales…</p>}
            {!editingCostDocument && costWithholdingBatch.isError && <p role="alert" className="text-xs text-amber-300">Actualiza las retenciones de las facturas adicionales antes de confirmar.</p>}
            {withholdingPreview.isFetching && <p className="text-right text-xs text-slate-300">Calculando retenciones…</p>}
            {withholdingPreview.isError && <p className="text-right text-xs text-amber-300">
              No fue posible calcular la retención: {withholdingPreview.error instanceof Error
                ? withholdingPreview.error.message
                : "revisa los datos de la compra"}.
              <Button type="button" variant="link" className="text-inherit" disabled={withholdingPreview.isFetching} onClick={() => void withholdingPreview.refetch()}>Reintentar</Button>
            </p>}
            {!withholdingPreviewReady && draft.lines.length > 0 && <p className="text-right text-xs text-slate-300">
              Completa cantidades, costo, fecha, soporte y tasa de cambio para calcular la retención.
            </p>}
          </dl>
        </section>

      </div>

      <SupplierChangeConfirmationDialog
        open={!!pendingSupplierChange}
        supplierName={pendingSupplierChange?.supplier?.displayName}
        productCount={draft.lines.length}
        documentName="recepción"
        onCancel={() => setPendingSupplierChange(undefined)}
        onConfirm={() => pendingSupplierChange && applySupplierChange(pendingSupplierChange.supplier)}
      />
      <DianQuotaNotice open={quotaNoticeOpen} onClose={() => setQuotaNoticeOpen(false)}/>

      {open && voucherEditor && businessId && options.data && <GoodsReceiptVoucherDialog businessId={businessId}
        initialPartyId={receiptSupplier?.partyId}
        existing={voucherEditor === "new" ? undefined : voucherEditor} receiptLines={draft.lines} options={options.data}
        associations={draft.referencedCostDocuments} reservedAssociations={draft.originalVoucherCosts}
        onUpdateReceiptLine={costEdit ? undefined : updateReceiptLine}
        onClose={() => setVoucherEditor(undefined)} onAdd={(values, removedEntryIds = []) => {
          const documents = new Map(draft.referencedCostDocuments.map(item => [item.entryId, item]));
          for (const entryId of removedEntryIds) documents.delete(entryId);
          for (const value of values) {
            const previous = documents.get(value.entryId);
            const changed = costEdit && previous && JSON.stringify({ mode: previous.mode, lines: previous.lines }) !==
              JSON.stringify({ mode: value.mode, lines: value.lines });
            documents.set(value.entryId, { ...value,
              associationId: changed ? crypto.randomUUID() : previous?.associationId ?? value.associationId });
          }
          change({ referencedCostDocuments: [...documents.values()] });
          setVoucherEditor(undefined);
        }} />}
      {validationIssues.length > 0 && <div role="alert"
        className="max-h-28 shrink-0 overflow-y-auto border-t border-destructive/20 bg-destructive/5 px-6 py-2 text-sm text-destructive">
        {validationIssues.length === 1 ? <p>{validationIssues[0]}</p> :
          <ul className="list-disc space-y-0.5 pl-5">{validationIssues.map(issue => <li key={issue}>{issue}</li>)}</ul>}
      </div>}
      <DialogFooter className="shrink-0 border-t bg-background px-6 py-4 sm:justify-between">
        {draft.concurrencyToken
          ? <Button type="button" variant="ghost" className="text-destructive" disabled={loadingOrder || remove.isPending} onClick={deleteDraft}>
              <Trash2 className="mr-2 h-4 w-4" /> Descartar borrador
            </Button>
          : <Button type="button" variant="ghost" className="text-destructive" disabled={loadingOrder} onClick={onClear}>
              <Trash2 className="mr-2 h-4 w-4" /> Descartar borrador
            </Button>}
        <div className="grid w-full gap-2 sm:flex sm:w-auto sm:justify-end">
          <Button type="button" variant="secondary" disabled={isAssociating || loadingOrder || save.isPending || !options.data} onClick={() => persist()}>
            <Save className="mr-2 h-4 w-4" /> Guardar borrador
          </Button>
          {canConfirm && <Button type="button" disabled={isAssociating || loadingOrder || confirm.isPending || !options.data ||
            (!!draft.purchaseOrderId && !costEdit && (!draft.partySiteId || !linkedSupplier.isSuccess))} onClick={confirmEntry}>
              <ArchiveRestore className="mr-2 h-4 w-4" /> {costEdit ? "Guardar cambios" : "Confirmar entrada"}
            </Button>}
        </div>
      </DialogFooter>
    </DialogContent>
  </Dialog>;
}

function emptyDraft(timeZone: string | undefined): EditorDraft {
  const day = proposedAccountingDate(timeZone).slice(0, 10);
  return {
    draftId: crypto.randomUUID(), warehouseId: "", supplierId: "", partySiteId: "",
    supplierInvoiceNumber: "", supplierInvoiceDate: day, purchaseEvidenceType: "",
    receivedAt: new Date().toISOString(), dueDate: addCalendarDays(day,30),
    notes: "", lines: [], concurrencyToken: null,
    withholdingConceptCode: "", withholdingJurisdictionCode: "", purchaseOrderId: "",
    currencyCode: "COP", exchangeRate: 1, exchangeRateDate: day,
    exchangeRateSource: "FunctionalCurrency", additionalCostDocuments: [], referencedCostDocuments: [],
    financialDiscount: null,
  };
}

function fromDetailForCostEdit(detail: GoodsReceiptDetail, baseCostRevisionNumber: number, timeZone: string | undefined): EditorDraft {
  return {
    ...emptyDraft(timeZone),
    costEditOfReceiptId: detail.documentId,
    costEditRevisionId: crypto.randomUUID(),
    costEditSupplierName: detail.supplierName,
    existingCostDocumentIds: (detail.additionalCostDocuments ?? []).map(document => document.costDocumentId),
    baseCostRevisionNumber,
    originalReceivedAt: detail.receivedAt,
    costCenterId: detail.costCenterId,
    warehouseId: detail.warehouseId,
    supplierId: detail.supplierId,
    partySiteId: detail.partySiteId ?? "",
    supplierInvoiceNumber: detail.supplierInvoiceNumber ?? "",
    supplierInvoiceDate: detail.supplierInvoiceDate ?? "",
    purchaseEvidenceType: detail.purchaseEvidenceType,
    receivedAt: detail.receivedAt,
    dueDate: detail.dueDate ?? "",
    notes: detail.notes ?? "",
    withholdingConceptCode: detail.withholdingConceptCode ?? "",
    withholdingAdjustments: restoreSelections(detail.withholding),

    lines: detail.lines.map(line => ({ ...line, supplierTaxAmount: restoredSupplierTax(line),
      discountAmount: line.commercialDiscountPercent == null ? line.discountAmount : 0,
    })),
    purchaseOrderId: detail.purchaseOrderId ?? "",
    currencyCode: detail.currencyCode,
    exchangeRate: detail.exchangeRate,
    exchangeRateDate: detail.exchangeRateDate ?? businessDateInput(detail.supplierInvoiceDate ?? "", timeZone),
    exchangeRateSource: detail.exchangeRateSource,
    additionalCostDocuments: (detail.additionalCostDocuments ?? []).map(openDraftCostDocument),
    referencedCostDocuments: (detail.referencedCostDocuments ?? []).map(document => ({
      associationId: document.associationId,
      entryId: document.entryId,
      entryNumber: document.entryNumber,
      reference: document.reference,
      observation: document.observation,
      partyName: document.partyName,
      partyId: document.partyId,
      mode: document.mode,
      lines: document.lines.map(line => ({
        entryLineNumber: line.entryLineNumber,
        functionalAmount: line.functionalAmount,
        allocationMethod: line.allocationMethod,
        manualAllocations: line.allocationMethod === "Manual"
          ? line.allocations.map(allocation => ({
              receiptLineNumber: allocation.receiptLineNumber,
              functionalAmount: allocation.functionalAmount,
            })) : null,
      })),
    })),
    financialDiscount: detail.financialDiscount ? {
      percent: detail.financialDiscount.percent,
      expectedOn: detail.financialDiscount.expectedOn,
      anticipateInCost: detail.financialDiscount.anticipatedInCost,
    } : null,
  };
}

function fromDraft(draft: GoodsReceiptDraft, timeZone: string | undefined): EditorDraft {
  return {
    costEditOfReceiptId: draft.costEditOfReceiptId ?? undefined,
    costEditRevisionId: draft.costEditOfReceiptId ? crypto.randomUUID() : undefined,
    baseCostRevisionNumber: draft.baseCostRevisionNumber ?? undefined,
    originalReceivedAt: draft.costEditOfReceiptId ? draft.receivedAt : undefined,
    costCenterId: draft.costCenterId,
    draftId: draft.draftId, warehouseId: draft.warehouseId ?? "",
    supplierId: draft.supplierId ?? "", partySiteId: draft.partySiteId ?? "", supplierInvoiceNumber: draft.supplierInvoiceNumber ?? "",
    supplierInvoiceDate: draft.supplierInvoiceDate ?? "",
    purchaseEvidenceType: draft.purchaseEvidenceType ?? "",
    receivedAt: draft.receivedAt,
    dueDate: draft.dueDate ?? "", notes: draft.notes ?? "",
    lines: draft.lines.map((line) => ({
      lineNumber: line.lineNumber, productId: line.productId, description: line.description,
      quantity: line.quantity, unitCost: line.unitCost,
      discountAmount: line.commercialDiscountPercent == null ? line.discountAmount : 0,
      commercialDiscountPercent: line.commercialDiscountPercent, supplierTaxAmount: restoredSupplierTax(line),
      taxCode: line.taxCode, taxRate: line.taxRate, taxTreatment: line.taxTreatment,
      presentationName: line.presentationName, baseUnitCode: line.baseUnitCode,
      preferredPresentationName: line.unitsPerPresentation !== 1 ? line.presentationName : line.preferredPresentationName,
      preferredUnitsPerPresentation: line.unitsPerPresentation !== 1 ? line.unitsPerPresentation : line.preferredUnitsPerPresentation,
      presentationQuantity: line.presentationQuantity, unitsPerPresentation: line.unitsPerPresentation,
      purchaseOrderLineId: line.purchaseOrderLineId,
      overReceiptReason: line.overReceiptReason,
      totalGrossWeightKg: line.totalGrossWeightKg, totalVolumeM3: line.totalVolumeM3,
      unitGrossWeightKg: line.unitGrossWeightKg,
    })),
    withholdingConceptCode: draft.withholdingConceptCode ?? "", withholdingJurisdictionCode: "",
    withholdingAdjustments: draft.withholdingAdjustments ?? [],
    purchaseOrderId: draft.purchaseOrderId ?? "",
    purchaseOrderAmendment: draft.purchaseOrderAmendment ?? null,
    concurrencyToken: draft.concurrencyToken,
    currencyCode: draft.currencyCode, exchangeRate: draft.exchangeRate ?? 1,
    exchangeRateDate: draft.exchangeRateDate ?? (draft.supplierInvoiceDate ? businessDateInput(draft.supplierInvoiceDate, timeZone) : proposedAccountingDate(timeZone).slice(0,10)),
    exchangeRateSource: draft.exchangeRateSource ?? "FunctionalCurrency",
    referencedCostDocuments: draft.referencedCostDocuments ?? [],
    financialDiscount: draft.financialDiscount ?? null,
    additionalCostDocuments: (draft.additionalCostDocuments ?? []).map(openDraftCostDocument),
  };
}

function restoreSelections(snapshot: GoodsReceiptDetail["withholding"] | undefined): WithholdingAdjustment[] {
  return (snapshot?.adjustments ?? []).flatMap(adjustment =>
      adjustment.manualLineId && adjustment.ruleVersion > 0 ? [{
        ruleId: adjustment.ruleId, ruleVersion: adjustment.ruleVersion, manualLineId: adjustment.manualLineId,
        taxableBase: adjustment.hasExplicitBase ? adjustment.taxableBase : null,
        amount: adjustment.hasExplicitAmount ? adjustment.amount : null, reason: adjustment.reason,
      }] : []);
}

function openDraftCostDocument(document: GoodsReceiptCostDocument): GoodsReceiptCostDocument {
  if (!document.withholdingAdjustments && document.withholding?.adjustments?.length) {
    document = { ...document, withholdingAdjustments: restoreSelections(document.withholding) };
  }
  // A historical cash draft becomes a new obligation due on its issue date.
  // Only editable capture changes here; accepted receipt details stay immutable.
  return document.createsPayable ? document : {
    ...document, createsPayable: true, dueDate: document.dueDate || document.issuedAt,
  };
}

function toIsoOrNull(value: string, timeZone: string | undefined) {
  if (!value) return null;
  return /^\d{4}-\d{2}-\d{2}$/.test(value) ? accountingDateAtNoon(value, timeZone) : businessDateTimeAt(value, timeZone);
}
// The preview contract consumes tax inputs. Document text, due dates and
// allocation choices do not cause a second calculation of unchanged taxes.
function costWithholdingInputKey(document: GoodsReceiptCostDocument) {
  return { costDocumentId: document.costDocumentId, supplierId: document.supplierId,
    issuedAt: document.issuedAt, purchaseEvidenceType: document.purchaseEvidenceType,
    exchangeRate: document.exchangeRate, withholdingConceptCode: document.withholdingConceptCode,
    withholdingJurisdictionCode: document.withholdingJurisdictionCode,
    withholdingAdjustments: document.withholdingAdjustments,
    lines: document.lines.map(line => ({ amount: line.amount, taxAmount: line.taxAmount,
      taxableBaseAmount: line.taxableBaseAmount, taxRate: line.taxRate })) };
}
function serializeCostDocuments(documents: GoodsReceiptCostDocument[], timeZone: string | undefined) {
  return documents.map((document) => ({ ...document,
    issuedAt: toIsoOrNull(document.issuedAt, timeZone)!,
    dueDate: document.createsPayable && document.dueDate ? toIsoOrNull(document.dueDate, timeZone) : null,
  }));
}

function newCostLine(
  lineNumber: number,
  costKind: PurchaseCostKind,
  description: string,
  costTreatment: "Capitalize" | "Expense",
  allocationMethod: PurchaseCostAllocationMethod,
): GoodsReceiptCostLine {
  return {
    lineNumber, costKind, description, amount: 0, taxableBaseAmount: 0,
    taxCode: "00", taxRate: 0, taxAmount: 0, taxTreatment: "NotApplicable",
    costTreatment, allocationMethod,
  };
}

function apiStatusCode(error: unknown) {
  if (!error || typeof error !== "object" || !("statusCode" in error)) return null;
  return typeof error.statusCode === "number" ? error.statusCode : null;
}

function apiErrorMessage(error: unknown, fallback: string) {
  return error instanceof Error && error.message.trim() ? error.message : fallback;
}

function CostDocumentGrid({ title, documents, supplierNames, onOpen, onRemove }: {
  title: string; documents: GoodsReceiptCostDocument[]; supplierNames: Record<string, string>;
  onOpen: (document: GoodsReceiptCostDocument) => void; onRemove: (id: string) => void;
}) {
  const { dateInput } = useBusinessDates();
  return <section className="overflow-hidden rounded-xl border">
    <div className="flex items-center justify-between bg-muted/40 px-4 py-3">
      <h4 className="text-sm font-semibold">{title}</h4>
      <span className="text-xs text-muted-foreground">{documents.length} documento{documents.length === 1 ? "" : "s"}</span>
    </div>
    {documents.length === 0
      ? <p className="px-4 py-5 text-sm text-muted-foreground">No hay documentos agregados.</p>
      : <div className="overflow-x-auto"><table className="w-full min-w-[760px] text-sm">
          <thead className="border-t bg-muted/20 text-left text-xs text-muted-foreground">
            <tr><th className="px-4 py-2">Proveedor</th><th>Número</th><th>Vencimiento</th>
              <th className="text-right">Antes de IVA</th><th className="text-right">IVA</th>
              <th className="text-right">Total</th><th className="w-28" /></tr>
          </thead>
          <tbody>{documents.map((document) => {
            const subtotal = document.lines.reduce((sum, line) => sum + line.amount, 0);
            const tax = document.lines.reduce((sum, line) => sum + line.taxAmount, 0);
            return <tr key={document.costDocumentId} className="border-t">
              <td className="px-4 py-3 font-medium">{supplierNames[document.supplierId] ?? "Proveedor seleccionado"}</td>
              <td>{document.documentNumber || "Sin número"}</td><td>{dateInput(document.dueDate ?? "") || "Contado"}</td>
              <td className="text-right">{formatCurrency(subtotal)} {document.currencyCode}</td>
              <td className="text-right">{formatCurrency(tax)} {document.currencyCode}</td>
              <td className="text-right font-semibold">{formatCurrency(subtotal + tax)} {document.currencyCode}</td>
              <td className="px-2 text-right">
                <div className="inline-flex items-center gap-1 align-middle">
                  <Button type="button" size="sm" variant="ghost" onClick={() => onOpen(document)}>Ver</Button>
                  <Button type="button" size="icon" variant="ghost" aria-label={`Eliminar ${document.documentNumber || "documento"}`} onClick={() => onRemove(document.costDocumentId)}><Trash2 className="h-4 w-4" /></Button>
                </div>
              </td>
            </tr>;
          })}</tbody>
        </table></div>}
  </section>;
}

function editorCellKey(productId: string, field: GoodsReceiptEditorField) {
  return `${productId}:${field}`;
}

function Field({ label, children }: { label: React.ReactNode; children: React.ReactNode }) {
  return <div className="space-y-2"><Label className="flex min-h-5 items-center">{label}</Label>{children}</div>;
}
function Amount({ label, value, strong = false }: { label: string; value: number | null; strong?: boolean }) {
  return <div className={`flex justify-between gap-3 ${strong ? "border-t border-white/20 pt-3 text-lg" : "text-sm"}`}>
    <dt className="min-w-0 text-slate-300">{label}</dt><dd className="shrink-0 text-right font-semibold tabular-nums">{value === null ? "No disponible" : formatCurrency(value)}</dd>
  </div>;
}
function DocumentTotal({ label, value, suffix, strong = false }: {
  label: string; value: number; suffix: string; strong?: boolean;
}) {
  return <div><p className="text-xs text-muted-foreground">{label}</p>
    <p className={strong ? "font-bold" : "font-semibold"}>{formatCurrency(value)} {suffix}</p></div>;
}
function Summary({ icon: Icon, label, value }: {
  icon: typeof PackagePlus; label: string; value: string;
}) {
  return <Card><CardContent className="flex items-center gap-4 p-5">
    <div className="rounded-xl bg-primary/10 p-3 text-primary"><Icon className="h-5 w-5" /></div>
    <div><p className="text-xs uppercase tracking-wide text-muted-foreground">{label}</p>
      <p className="mt-1 font-semibold">{value}</p></div>
  </CardContent></Card>;
}
