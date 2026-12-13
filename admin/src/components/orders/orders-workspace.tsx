"use client";

import {
  Check,
  CreditCard,
  ChevronDown,
  ChevronLeft,
  ChevronRight,
  ChevronUp,
  ClipboardList,
  Expand,
  FileText,
  Loader2,
  PackageSearch,
  Pencil,
  Printer,
  PrinterCheck,
  Receipt,
  ReceiptText,
  RotateCcw,
  Search,
  Settings,
  SlidersHorizontal,
  Trash2,
  UserRound,
  LockOpen,
  Minus,
  Plus,
  X,
} from "lucide-react";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { CardPaymentDetailsDialog, TransferPaymentDetailsDialog, type CardPaymentDetails, type TransferPaymentDetails } from "@/components/payments/payment-details-dialogs";
import { referenceOptionsApi, type ReferenceOption } from "@/services/api/reference-options";
import type { OrderInvoicePaymentDetails } from "@/services/orders/commerce-orders-client";

import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Checkbox } from "@/components/ui/checkbox";
import { DatePicker } from "@/components/ui/date-picker";
import { Dialog, DialogContent, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Popover, PopoverContent, PopoverTrigger } from "@/components/ui/popover";
import { Textarea } from "@/components/ui/textarea";
import { PartyRoleSelect } from "@/components/parties/party-role-select";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui/select";
import {
  type CommerceOrderDetail,
  type CommerceOrderFilters,
  type CommerceOrderListItem,
  type CommerceOrderPage,
  type OrderCreditValidationIssue,
  type OrderInvoiceChargeSelection,
  type RestaurantOrderAcceptance,
  type RestaurantOrderQuantity,
} from "@/services/orders/commerce-orders-client";
import type { InvoiceChargePage } from "@/services/api/invoice-charges";
import { OrderHttpError, orderOperationErrorMessage } from "@/services/orders/order-http-error";
import { orderInvoiceFailureDetails } from "@/services/orders/order-invoice-result";
import {
  limitInvoiceBatch,
  loadAllMatchingOrders,
  ORDER_INVOICE_BATCH_LIMIT,
} from "@/services/orders/order-batch-selection";
import { localOrderDateValue, orderDayRange } from "@/services/orders/order-date-filter";
import {
  type OrderInvoiceSequenceProgress,
} from "@/services/pos/pos-order-print-routing";
import { getOrderAvailability } from "./order-availability";
import { OrderReviewEditor, type ReviewOrderLineInput } from "./order-review-editor";
import { PagedEntitySelect } from "@/components/forms/paged-entity-select";
import { focusPaymentEvidence } from "@/components/payments/use-payment-evidence-focus";
import { paymentMethodsApi, type PaymentMethod, type PaymentMethodPage, type PaymentMethodQuery } from "@/services/api/payment-methods";
import { useTenantContextStore } from "@/stores/tenant-context-store";
import { useBusinessContextStore } from "@/stores/business-context-store";
import { formatDateTime } from "@/lib/utils";
import { OrderInvoiceChargeDialog } from "./order-invoice-charge-dialog";
import { OrderFulfillmentDetails, restaurantOrderModeLabels } from "./order-fulfillment-details";

const money = new Intl.NumberFormat("es-CO", {
  style: "currency",
  currency: "COP",
  maximumFractionDigits: 0,
});
const stockQuantity = new Intl.NumberFormat("es-CO", { maximumFractionDigits: 6 });
const toolbarTab = "min-h-7 rounded-lg px-2.5 text-xs font-semibold transition focus-visible:outline-2 focus-visible:outline-teal-700 disabled:opacity-60";
const toolbarTabActive = "bg-teal-50 text-teal-900 ring-1 ring-inset ring-teal-200";
const toolbarTabInactive = "text-slate-600 hover:bg-slate-50";
const restaurantOrderQuantityLimit = 2500;

function parseRestaurantOrderQuantity(input: string) {
  const value = input.trim();
  if (!/^\d+(?:[.,]\d{1,3})?$/.test(value)) return null;
  const quantity = Number(value.replace(",", "."));
  return quantity <= restaurantOrderQuantityLimit ? quantity : null;
}

type OrdersWorkspaceProps = {
  timeZone?: string;
  businessId?: string;
  loadPaymentMethods?: (query: PaymentMethodQuery) => Promise<PaymentMethodPage>;
  loadReferenceOptions?: (catalog: string) => Promise<ReferenceOption[]>;
  compact?: boolean;
  connected?: boolean;
  showHeader?: boolean;
  initialStatus?: string;
  initialOrderId?: string;
  loadPage: (filters: CommerceOrderFilters & {
    page: number;
    pageSize: number;
  }) => Promise<CommerceOrderPage>;
  loadDetail: (orderId: string) => Promise<CommerceOrderDetail>;
  onRecover?: (order: CommerceOrderListItem) => Promise<void>;
  onRetryEmission?: (orderId: string) => Promise<void>;
  onCancelOrder?: (order: CommerceOrderListItem) => Promise<void>;
  onAcceptRestaurantOrder?: (orderId: string, expectedVersion: string) => Promise<RestaurantOrderAcceptance>;
  onUpdateRestaurantQuantities?: (orderId: string, expectedVersion: string, lines: RestaurantOrderQuantity[]) => Promise<CommerceOrderDetail>;
  onReleaseOccupiedOrder?: (orderId: string, claimId: string, note: string) => Promise<{ orderId: string; claimId: string }>;
  onConfirmReview?: (order: CommerceOrderDetail, lines: ReviewOrderLineInput[]) => Promise<void>;
  onEditOrder?: (order: CommerceOrderDetail) => void;
  onPrintSelected?: (orders: CommerceOrderListItem[]) => Promise<{ printedCount: number }>;
  onInvoiceSelected?: (
    orders: CommerceOrderListItem[],
    documentType: "SalesInvoice" | "SalesReceipt",
    paymentMethodCode: string,
    printAfterInvoice: boolean,
    idempotencyKey: string,
    onProgress: (progress: OrderInvoiceSequenceProgress) => void,
    charges?: OrderInvoiceChargeSelection[] | null,
    paymentForm?: PaymentMethod,
    paymentDetails?: OrderInvoicePaymentDetails,
  ) => Promise<{
    completedCount: number;
    failedCount: number;
    printError?: string | null;
    creditValidationIssues?: OrderCreditValidationIssue[] | null;
    results?: Array<{
      orderId: string;
      orderNumber: string;
      status: string;
      error?: string | null;
    }>;
  }>;
  onExpand?: () => void;
  onConfigurePrinting?: () => void;
  onLoadInvoiceCharges?: (page: number) => Promise<InvoiceChargePage>;
  onCountChange?: (count: number) => void;
  routeOptions?: Array<{ routeId: string; name: string }>;
  source?: number;
  activeOrderId?: string | null;
  recoveryBlockedReason?: string | null;
};

type InvoiceProgress = {
  total: number;
  processed: number;
  completed: number;
  failed: number;
  current: string;
  events: Array<{ id: string; text: string; tone: "active" | "success" | "error" }>;
};

function isAvailableForThisSession(
  order: CommerceOrderListItem,
  activeOrderId?: string | null,
) {
  return getOrderAvailability(order, activeOrderId).canUseInCurrentSession;
}

export function OrdersWorkspace({
  timeZone: workspaceTimeZone,
  businessId: workspaceBusinessId,
  loadPaymentMethods = paymentMethodsApi.list,
  loadReferenceOptions = referenceOptionsApi.list,
  compact = false,
  connected = true,
  showHeader = true,
  initialStatus = "Available",
  initialOrderId,
  loadPage,
  loadDetail,
  onRecover,
  onRetryEmission,
  onCancelOrder,
  onAcceptRestaurantOrder,
  onUpdateRestaurantQuantities,
  onReleaseOccupiedOrder,
  onConfirmReview,
  onEditOrder,
  onPrintSelected,
  onInvoiceSelected,
  onExpand,
  onConfigurePrinting,
  onLoadInvoiceCharges,
  onCountChange,
  routeOptions = [],
  source,
  activeOrderId,
  recoveryBlockedReason,
}: OrdersWorkspaceProps) {
  const contextTimeZone = useBusinessContextStore((state) => state.businesses.find(
    (item) => item.businessId === state.selectedBusinessId)?.timeZone);
  const timeZone = workspaceTimeZone ?? contextTimeZone;
  const today = timeZone ? localOrderDateValue(timeZone) : "";
  const [page, setPage] = useState(1);
  const [data, setData] = useState<CommerceOrderPage | null>(null);
  const [query, setQuery] = useState("");
  const [printAfterInvoice, setPrintAfterInvoice] = useState(true);
  const [customerId, setCustomerId] = useState("all");
  const [product, setProduct] = useState("");
  const [status, setStatus] = useState(initialStatus);
  const [fromSelection, setCreatedFrom] = useState<string>();
  const [toSelection, setCreatedTo] = useState<string>();
  const createdFrom = fromSelection ?? today;
  const createdTo = toSelection ?? today;
  const [routeId, setRouteId] = useState("All");
  const [sellerId, setSellerId] = useState("all");
  const [createdByUserId, setCreatedByUserId] = useState("all");
  const [filtersExpanded, setFiltersExpanded] = useState(false);
  const [selected, setSelected] = useState<Map<string, CommerceOrderListItem>>(new Map());
  const [allMatchingSelected, setAllMatchingSelected] = useState(false);
  const [selectingAll, setSelectingAll] = useState(false);
  const [detail, setDetail] = useState<CommerceOrderDetail | null>(null);
  const [acceptanceError, setAcceptanceError] = useState("");
  const [quantityEdits, setQuantityEdits] = useState<Record<string, string> | null>(null);
  const [releaseNote, setReleaseNote] = useState<string | null>(null);
  const openedLink = useRef<string | null>(null);
  const [reviewing, setReviewing] = useState<CommerceOrderDetail | null>(null);
  const [cancelling, setCancelling] = useState<CommerceOrderListItem | null>(null);
  const [loading, setLoading] = useState(false);
  const [working, setWorking] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [documentType, setDocumentType] = useState<"SalesInvoice" | "SalesReceipt">(
    "SalesInvoice",
  );
  const [paymentMethodCode, setPaymentMethodCode] = useState<"Cash" | "Credit">("Cash");
  const tenantId = useTenantContextStore((state) => state.selectedTenantId);
  const selectedBusinessId = useBusinessContextStore((state) => state.selectedBusinessId);
  const businessId = workspaceBusinessId ?? selectedBusinessId;
  const [paymentSelection, setPaymentSelection] = useState<{ tenantId: string | null; businessId: string | null | undefined; form: PaymentMethod; details?: OrderInvoicePaymentDetails }>();
  const paymentForm = paymentSelection && paymentSelection.tenantId === tenantId && paymentSelection.businessId === businessId &&
    (paymentSelection.form.methodCode === "Credit") === (paymentMethodCode === "Credit") ? paymentSelection.form : undefined;
  const paymentDetails = paymentForm ? paymentSelection?.details : undefined;
  const [paymentCapture, setPaymentCapture] = useState<{
    tenantId: string | null; formId: string; card?: CardPaymentDetails; transfer?: TransferPaymentDetails;
  } | null>(null);
  const activeCapture = paymentMethodCode === "Cash" && paymentCapture?.tenantId === tenantId &&
    paymentCapture?.formId === paymentForm?.paymentMethodId ? paymentCapture : null;
  const cardFranchises = useQuery({
    queryKey: ["orders-payment-franchises", tenantId, businessId],
    queryFn: () => loadReferenceOptions("card-franchise"),
    enabled: Boolean(activeCapture?.card), staleTime: 5 * 60 * 1000,
  });

  function openPaymentDetails(form: PaymentMethod, details?: OrderInvoicePaymentDetails) {
    if (form.methodCode === "DebitCard" || form.methodCode === "CreditCard") {
      setPaymentCapture({ tenantId, formId: form.paymentMethodId, card: {
        franchiseCode: details?.cardFranchiseCode ?? "", approvalNumber: details?.approvalNumber ?? "",
      } });
    } else if (form.methodCode === "Transfer") {
      setPaymentCapture({ tenantId, formId: form.paymentMethodId, transfer: {
        reference: details?.paymentReference ?? "", notes: details?.paymentNotes ?? "",
      } });
    } else setPaymentCapture(null);
  }

  function selectPaymentForm(form: PaymentMethod | undefined) {
    if (form && (form.methodCode === "Credit") !== (paymentMethodCode === "Credit")) {
      setError("Selecciona una forma que corresponda a la condición de pago del lote.");
      return;
    }
    const details = form?.paymentMethodId === paymentForm?.paymentMethodId ? paymentDetails : undefined;
    setPaymentSelection(form ? { tenantId, businessId, form, details } : undefined);
    if (form) openPaymentDetails(form, details);
    else setPaymentCapture(null);
  }

  function savePaymentDetails() {
    if (!activeCapture || !paymentForm) return;
    let details: OrderInvoicePaymentDetails;
    if (activeCapture.card) {
      const { franchiseCode, approvalNumber } = activeCapture.card;
      if (!cardFranchises.data?.some(value => value.code === franchiseCode) || !approvalNumber.trim()) return;
      details = { cardFranchiseCode: franchiseCode, approvalNumber: approvalNumber.trim() };
    } else if (activeCapture.transfer) {
      if (!activeCapture.transfer.reference.trim() || !paymentForm.bankAccountId) return;
      details = { paymentReference: activeCapture.transfer.reference.trim(), bankAccountId: paymentForm.bankAccountId,
        paymentNotes: activeCapture.transfer.notes.trim() || null };
    } else return;
    setPaymentSelection({ tenantId, businessId, form: paymentForm, details });
    setPaymentCapture(null);
    setError(null);
  }
  const invoiceAttemptRef = useRef<{ fingerprint: string; key: string } | null>(null);
  const [creditValidationIssues, setCreditValidationIssues] = useState<OrderCreditValidationIssue[]>([]);
  const [invoiceProgress, setInvoiceProgress] = useState<InvoiceProgress | null>(null);
  const [chargeDialogOpen, setChargeDialogOpen] = useState(false);
  const pageSize = compact ? 8 : 20;

  const orderFilters = useMemo<Omit<CommerceOrderFilters, "page" | "pageSize">>(() => ({
    orderNumber: query || undefined,
    customerId: customerId !== "all" ? customerId : undefined,
    product: product || undefined,
    status: compact && status !== "All" ? status : undefined,
    statuses: !compact && status !== "All" ? status : undefined,
    createdFrom: createdFrom && timeZone
      ? orderDayRange(createdFrom, timeZone).createdFrom
      : undefined,
    createdTo: createdTo && timeZone
      ? orderDayRange(createdTo, timeZone).createdTo
      : undefined,
    routeId: routeId === "All" ? undefined : routeId,
    sellerId: sellerId !== "all" ? sellerId : undefined,
    createdByUserId: createdByUserId !== "all" ? createdByUserId : undefined,
    source,
  }), [compact, createdByUserId, createdFrom, createdTo, customerId, product, query, routeId, sellerId, source, status, timeZone]);

  const refresh = useCallback(async (silent = false) => {
    if (!connected || !timeZone) {
      setData(null);
      onCountChange?.(0);
      return;
    }
    if (!silent) {
      setLoading(true);
      setError(null);
    }
    try {
      const next = await loadPage({ ...orderFilters, page, pageSize });
      setData(next);
      onCountChange?.(next.totalCount);
      setSelected((current) => {
        const updated = new Map(current);
        for (const item of next.items) {
          if (!updated.has(item.orderId)) continue;
          if (isAvailableForThisSession(item, activeOrderId))
            updated.set(item.orderId, item);
          else
            updated.delete(item.orderId);
        }
        return updated;
      });
    } catch (caught) {
      setError(orderOperationErrorMessage(caught, "No fue posible consultar los pedidos."));
    } finally {
      if (!silent) setLoading(false);
    }
  }, [
    connected,
    timeZone,
    activeOrderId,
    loadPage,
    orderFilters,
    page,
    pageSize,
    onCountChange,
  ]);

  useEffect(() => {
    const timer = window.setTimeout(() => void refresh(), query || product ? 250 : 0);
    return () => window.clearTimeout(timer);
  }, [product, query, refresh]);

  useEffect(() => {
    if (!connected || !timeZone) return;
    const refreshSilently = () => void refresh(true);
    const onVisibilityChange = () => {
      if (document.visibilityState === "visible") refreshSilently();
    };
    window.addEventListener("focus", refreshSilently);
    document.addEventListener("visibilitychange", onVisibilityChange);
    return () => {
      window.removeEventListener("focus", refreshSilently);
      document.removeEventListener("visibilitychange", onVisibilityChange);
    };
  }, [connected, refresh, timeZone]);

  const selectedOrders = useMemo(() => [...selected.values()], [selected]);
  const activeFilterCount = [
    customerId !== "all" ? customerId : "",
    product,
    status !== "All" ? status : "",
    routeId !== "All" ? routeId : "",
    sellerId !== "all" ? sellerId : "",
    createdByUserId !== "all" ? createdByUserId : "",
    createdFrom,
    createdTo,
  ].filter(Boolean).length;

  useEffect(() => {
    setSelected(new Map());
    setAllMatchingSelected(false);
    setPage(1);
  }, [orderFilters]);

  async function toggleSelectAllMatching() {
    if (allMatchingSelected) {
      setSelected(new Map());
      setAllMatchingSelected(false);
      return;
    }
    setSelectingAll(true);
    setError(null);
    try {
      const matches = await loadAllMatchingOrders(loadPage, orderFilters);
      const available = matches.filter((order) =>
        isAvailableForThisSession(order, activeOrderId));
      const selectedBatch = limitInvoiceBatch(available);
      setSelected(new Map(selectedBatch.map((order) => [order.orderId, order])));
      setAllMatchingSelected(available.length <= ORDER_INVOICE_BATCH_LIMIT);
      setNotice(
        available.length > ORDER_INVOICE_BATCH_LIMIT
          ? `Se seleccionaron los primeros ${ORDER_INVOICE_BATCH_LIMIT} pedidos disponibles, el máximo seguro por lote.`
          : `${available.length} pedidos disponibles seleccionados en todas las páginas.`,
      );
    } catch (caught) {
      setError(orderOperationErrorMessage(caught, "No fue posible seleccionar todos los pedidos."));
    } finally {
      setSelectingAll(false);
    }
  }

  const showDetail = useCallback(async (orderId: string) => {
    setWorking(true);
    setError(null);
    setAcceptanceError("");
    try {
      setDetail(await loadDetail(orderId));
      setQuantityEdits(null);
      setReleaseNote(null);
    } catch (caught) {
      setError(orderOperationErrorMessage(caught, "No fue posible abrir el pedido."));
    } finally {
      setWorking(false);
    }
  }, [loadDetail]);

  useEffect(() => {
    if (!initialOrderId || openedLink.current === initialOrderId) return;
    openedLink.current = initialOrderId;
    void showDetail(initialOrderId);
  }, [initialOrderId, showDetail]);

  async function acceptRestaurantOrder(order: CommerceOrderListItem, fromDetail = false) {
    if (!onAcceptRestaurantOrder || !order.acceptanceVersion || working) return;
    setWorking(true);
    setAcceptanceError("");
    setError(null);
    try {
      const accepted = await onAcceptRestaurantOrder(order.orderId, order.acceptanceVersion);
      const reservations = new Map(accepted.reservations.map(line => [line.orderItemId, line.reservedQuantity]));
      const updateRow = (row: CommerceOrderListItem) => ({
        ...row, status: accepted.status, canInvoice: accepted.canInvoice,
        acceptanceVersion: accepted.acceptanceVersion ?? null,
      });
      setDetail(current => current?.orderId === accepted.orderId ? {
        ...current,
        ...updateRow(current),
        quantityEditVersion: accepted.quantityEditVersion,
        stockReview: accepted.stockReview,
        lines: current.lines.map(line => ({
          ...line, reservedQuantity: reservations.get(line.orderItemId) ?? line.reservedQuantity,
        })),
      } : current);
      setData(current => {
        if (!current?.items.some(item => item.orderId === accepted.orderId)) return current;
        if (status === "All" || status.split(",").includes(accepted.status))
          return { ...current, items: current.items.map(item => item.orderId === accepted.orderId ? updateRow(item) : item) };
        const totalCount = Math.max(0, current.totalCount - 1);
        return { ...current, totalCount, hasMore: current.page * current.pageSize < totalCount,
          items: current.items.filter(item => item.orderId !== accepted.orderId) };
      });
      setNotice(accepted.status === "InReview" ? "Pedido aceptado. Hay existencias pendientes de revisión." : "Pedido aceptado.");
    } catch (caught) {
      const message = orderOperationErrorMessage(caught, "No fue posible aceptar el pedido.");
      if (fromDetail) setAcceptanceError(message);
      else setError(message);
    } finally { setWorking(false); }
  }

  function changeRestaurantQuantity(orderItemId: string, value: string | null) {
    setQuantityEdits(current => {
      if (!current) return current;
      const next = { ...current };
      if (value === null) delete next[orderItemId];
      else next[orderItemId] = value;
      return next;
    });
  }

  async function saveRestaurantQuantities(order: CommerceOrderDetail) {
    const version = order.quantityEditVersion ?? order.acceptanceVersion;
    if (!quantityEdits || !version || !onUpdateRestaurantQuantities || working) return;
    const lines: RestaurantOrderQuantity[] = [];
    for (const [orderItemId, value] of Object.entries(quantityEdits)) {
      const quantity = parseRestaurantOrderQuantity(value);
      if (quantity === null) {
        setAcceptanceError("Escribe cantidades entre 0 y 2.500 con hasta tres decimales.");
        return;
      }
      lines.push({ orderItemId, quantity });
    }
    setWorking(true);
    setAcceptanceError("");
    try {
      const updated = await onUpdateRestaurantQuantities(order.orderId, version, lines);
      setDetail(updated);
      setQuantityEdits(null);
      setData(current => current ? {
        ...current,
        items: current.items.map(item => item.orderId === updated.orderId ? {
          ...item, total: updated.total, lineCount: updated.lines.length, acceptanceVersion: updated.acceptanceVersion,
        } : item),
      } : current);
      setNotice("Cantidades guardadas.");
    } catch (caught) {
      setAcceptanceError(orderOperationErrorMessage(caught, "No fue posible guardar las cantidades."));
    } finally {
      setWorking(false);
    }
  }

  const stockReviewByLine = useMemo(() =>
    new Map(detail?.stockReview?.map(issue => [issue.orderItemId, issue])), [detail?.stockReview]);

  async function releaseOccupiedOrder(order: CommerceOrderDetail) {
    if (!order.claim || releaseNote === null || !onReleaseOccupiedOrder || working) return;
    setWorking(true);
    setAcceptanceError("");
    try {
      const result = await onReleaseOccupiedOrder(order.orderId, order.claim.claimId, releaseNote);
      const release = <T extends CommerceOrderListItem>(item: T): T =>
        item.orderId === result.orderId && item.claim?.claimId === result.claimId ? { ...item, claim: null } : item;
      setDetail(current => current && release(current));
      setData(current => current && { ...current, items: current.items.map(release) });
      setReleaseNote(null);
      setNotice(`Se liberó la recuperación de ${order.orderNumber}.`);
    } catch (caught) {
      setAcceptanceError(orderOperationErrorMessage(caught, "No fue posible liberar el pedido."));
    } finally {
      setWorking(false);
    }
  }

  async function recover(order: CommerceOrderListItem) {
    if (!onRecover || recoveryBlockedReason) return;
    setWorking(true);
    setError(null);
    setNotice(null);
    try {
      await onRecover(order);
      setNotice(`Pedido ${order.orderNumber} llevado a la venta.`);
    } catch (caught) {
      setError(orderOperationErrorMessage(caught, "No fue posible recuperar el pedido."));
    } finally {
      setWorking(false);
    }
  }

  async function invoiceSelected(requestedPaymentMethodCode: "Cash" | "Credit", charges?: OrderInvoiceChargeSelection[] | null) {
    if (!onInvoiceSelected || selectedOrders.length === 0) return;
    const selectedForm = paymentForm;
    if (!selectedForm) {
      setError("Selecciona la forma de pago del lote.");
      return;
    }
    const selectedDetails = selectedForm ? paymentDetails : undefined;
    if (selectedForm && ((selectedForm.methodCode === "DebitCard" || selectedForm.methodCode === "CreditCard") &&
      (!selectedDetails?.cardFranchiseCode || !selectedDetails.approvalNumber?.trim()) ||
      selectedForm.methodCode === "Transfer" && (!selectedDetails?.paymentReference?.trim() || !selectedForm.bankAccountId))) {
      openPaymentDetails(selectedForm, selectedDetails);
      setError("Completa los datos de la forma de pago antes de facturar.");
      return;
    }
    if (selectedOrders.length > ORDER_INVOICE_BATCH_LIMIT) {
      setError(`Puedes facturar máximo ${ORDER_INVOICE_BATCH_LIMIT} pedidos por lote.`);
      return;
    }
    const available = selectedOrders.filter((order) =>
      isAvailableForThisSession(order, activeOrderId));
    if (available.length !== selectedOrders.length) {
      setSelected(new Map(available.map((order) => [order.orderId, order])));
      setAllMatchingSelected(false);
      setError("La selección cambió: uno o más pedidos ya no están disponibles para esta sesión.");
      await refresh();
      return;
    }
    const fingerprint = JSON.stringify({
      orderIds: available.map((order) => order.orderId).sort(),
      documentType,
      paymentMethodCode: requestedPaymentMethodCode,
      printAfterInvoice,
      paymentForm: selectedForm?.paymentMethodId,
      paymentFormVersion: selectedForm?.version,
      paymentDetails: selectedDetails,
      charges: charges ?? null,
    });
    if (invoiceAttemptRef.current?.fingerprint !== fingerprint) {
      invoiceAttemptRef.current = { fingerprint, key: crypto.randomUUID() };
    }
    const idempotencyKey = invoiceAttemptRef.current.key;
    if (charges?.length) setChargeDialogOpen(false);
    setWorking(true);
    setError(null);
    setNotice(null);
    setInvoiceProgress({
      total: available.length,
      processed: 0,
      completed: 0,
      failed: 0,
      current: requestedPaymentMethodCode === "Credit"
        ? "Preparando lote a crédito"
        : "Preparando lote de contado",
      events: [],
    });
    try {
      const updateProgress = (next: OrderInvoiceSequenceProgress) => {
        setInvoiceProgress((current) => {
          if (!current) return current;
          const label = next.currentOrderNumber || next.currentOrderId;
          const currentText = next.phase === "invoicing"
            ? `Facturando ${label}`
            : next.phase === "printing"
              ? `Imprimiendo ${label}`
              : next.printError
                ? `${label} facturado con novedad de impresión`
                : next.failed > current.failed
                  ? `${label} requiere revisión`
                  : `${label} facturado${next.printed ? " e impreso" : ""}`;
          const event = next.phase === "completed"
            ? [{
                id: `${next.currentOrderId}-${next.processed}`,
                text: next.printError
                  ? `${label}: ${next.printError}`
                  : next.failed > current.failed
                    ? `${label} no pudo facturarse`
                    : `${label} completado`,
                tone: next.printError || next.failed > current.failed
                  ? "error" as const
                  : "success" as const,
              }]
            : [];
          return {
            ...current,
            processed: next.processed,
            completed: next.completed,
            failed: next.failed,
            current: currentText,
            events: [...current.events, ...event].slice(-5),
          };
        });
      };
      const result = await onInvoiceSelected(
        available,
        documentType,
        selectedForm?.methodCode ?? requestedPaymentMethodCode,
        printAfterInvoice,
        idempotencyKey,
        updateProgress,
        charges,
        selectedForm,
        selectedDetails,
      );
      invoiceAttemptRef.current = null;
      if (result.creditValidationIssues?.length) {
        setCreditValidationIssues(result.creditValidationIssues);
        setInvoiceProgress(null);
        return;
      }
      const completed = result.completedCount;
      const failed = result.failedCount;
      const printError = result.printError ?? null;
      const failedDetails = orderInvoiceFailureDetails(result.results);
      if (failedDetails.length > 0)
        setError(failedDetails.join("\n"));
      setInvoiceProgress((current) => current && ({
        ...current,
        processed: completed + failed,
        completed,
        failed,
        current: failed ? "El lote requiere revisión" : "Lote emitido",
        events: [{
          id: "batch-result",
          text: failedDetails[0]
            ?? (failed ? `${failed} pedidos requieren revisión` : `${completed} pedidos emitidos`),
          tone: failed ? "error" : "success",
        }],
      }));
      setNotice(
        printError
          ? `${completed} emitidos. ${printError}`
          : failed === 0
          ? `${completed} ${completed === 1 ? "pedido emitido" : "pedidos emitidos"} correctamente.`
          : `${completed} emitidos y ${failed} pendientes de revisar.`,
      );
      if (failed === 0) {
        const invoicedIds = new Set(available.map((order) => order.orderId));
        setData((current) => current && ({
          ...current,
          items: current.items.filter((order) => !invoicedIds.has(order.orderId)),
          totalCount: Math.max(0, current.totalCount - invoicedIds.size),
        }));
        if (data) onCountChange?.(Math.max(0, data.totalCount - invoicedIds.size));
      }
      setSelected(new Map());
      setAllMatchingSelected(false);
      setChargeDialogOpen(false);
      void refresh(true);
    } catch (caught) {
      const message = orderOperationErrorMessage(caught, "No fue posible facturar los pedidos.");
      if (caught instanceof OrderHttpError && caught.status === 402) {
        invoiceAttemptRef.current = null;
        setInvoiceProgress(null);
        setNotice(message);
      } else {
        setError(message);
      }
    } finally {
      setWorking(false);
      window.setTimeout(() => setInvoiceProgress(null), 2200);
    }
  }

  useEffect(() => {
    if (!creditValidationIssues.length) return;
    const closeOnEscape = (event: KeyboardEvent) => {
      if (event.key !== "Escape") return;
      event.preventDefault();
      setCreditValidationIssues([]);
    };
    window.addEventListener("keydown", closeOnEscape);
    return () => window.removeEventListener("keydown", closeOnEscape);
  }, [creditValidationIssues.length]);

  async function cancelOrder() {
    if (!onCancelOrder || !cancelling) return;
    setWorking(true);
    setError(null);
    setNotice(null);
    try {
      await onCancelOrder(cancelling);
      setNotice(`Pedido ${cancelling.orderNumber} eliminado; su inventario fue devuelto a ventas.`);
      setCancelling(null);
      await refresh();
    } catch (caught) {
      setError(orderOperationErrorMessage(caught, "No fue posible eliminar el pedido."));
    } finally {
      setWorking(false);
    }
  }

  async function printSelected() {
    if (!onPrintSelected || selectedOrders.length === 0) return;
    setWorking(true);
    setError(null);
    setNotice(null);
    try {
      const result = await onPrintSelected(selectedOrders);
      setNotice(`${result.printedCount} ${result.printedCount === 1 ? "pedido enviado" : "pedidos enviados"} a impresión.`);
    } catch (caught) {
      setError(orderOperationErrorMessage(caught, "No fue posible imprimir los pedidos."));
    } finally {
      setWorking(false);
    }
  }

  if (connected && !timeZone) return <p role="alert" className="p-5 text-amber-900">Vuelve a cargar el contexto de trabajo para consultar la zona horaria de la sede.</p>;

  if (!connected) {
    return (
      <div className="grid min-h-44 place-items-center rounded-xl border border-dashed border-slate-300 p-5 text-center">
        <div>
          <span className="mx-auto grid h-10 w-10 place-items-center rounded-xl bg-amber-50 text-amber-700">
            <ClipboardList className="h-5 w-5" />
          </span>
          <p className="mt-3 font-semibold text-slate-900">Pedidos disponibles en línea</p>
          <p className="mt-1 max-w-sm text-sm text-slate-500">
            No hay conexión con Auraly. Conéctate al servidor para consultar, recuperar o facturar pedidos.
          </p>
        </div>
      </div>
    );
  }

  return (
    <div data-payment-capture-workspace className={`flex min-h-0 flex-col ${compact ? "gap-2" : "gap-4"}`}>
      {showHeader && <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <div className="flex items-center gap-2">
            <span className="grid h-9 w-9 place-items-center rounded-xl bg-teal-50 text-teal-700">
              <ClipboardList className="h-5 w-5" />
            </span>
            <div>
              <h2 className={`${compact ? "text-base" : "text-xl"} font-bold text-slate-950`}>
                Pedidos
              </h2>
              <p className="text-xs text-slate-500">
                {data?.totalCount ?? 0} encontrados · sin información tributaria
              </p>
            </div>
          </div>
        </div>
        {onExpand && (
          <Button type="button" variant="outline" size="sm" onClick={onExpand}>
            <Expand className="mr-2 h-4 w-4" />
            Expandir
          </Button>
        )}
      </div>}

      <div className={`grid gap-2 ${compact ? "grid-cols-1" : "sm:grid-cols-[minmax(0,1fr)_auto]"}`}>
        <label className="relative">
          <Search className="pointer-events-none absolute left-3 top-1/2 h-4 w-4 -translate-y-1/2 text-slate-400" />
          <Input
            value={query}
            onChange={(event) => {
              setQuery(event.target.value);
              setPage(1);
            }}
            className="pl-9"
            placeholder="Número de pedido"
          />
        </label>
        <div className="flex items-center gap-2">
          {compact ? <OrderStatusSelect value={status} onChange={(value) => { setStatus(value); setPage(1); }} /> : (
            <Button type="button" variant="outline" onClick={() => setFiltersExpanded((value) => !value)} aria-expanded={filtersExpanded}>
              <SlidersHorizontal className="mr-2 h-4 w-4" />Filtros
              {activeFilterCount > 0 && <span className="ml-2 rounded-full bg-teal-100 px-2 py-0.5 text-xs font-bold text-teal-800">{activeFilterCount}</span>}
              {filtersExpanded ? <ChevronUp className="ml-2 h-4 w-4" /> : <ChevronDown className="ml-2 h-4 w-4" />}
            </Button>
          )}
          <Button type="button" variant="outline" disabled={loading || working || selectingAll}
            onClick={() => void refresh()} aria-label="Actualizar pedidos" title="Actualizar pedidos">
            <RotateCcw className={`${compact ? "" : "mr-2 "}h-4 w-4 ${loading ? "animate-spin" : ""}`} />
            <span className={compact ? "sr-only" : undefined}>Actualizar</span>
          </Button>
        </div>
      </div>
      {onRecover && recoveryBlockedReason && <p role="status" className="rounded-xl bg-amber-50 px-3 py-2 text-sm text-amber-900">{recoveryBlockedReason}</p>}

      {!compact && filtersExpanded && (
        <section className="rounded-2xl border border-slate-200 bg-white p-4 shadow-sm">
          <div className="flex items-start justify-between gap-3 border-b border-slate-100 pb-3">
            <div><h3 className="font-semibold text-slate-950">Filtrar pedidos</h3><p className="text-sm text-slate-500">Combina cliente, vendedor, usuario creador, producto, estado y rango de fechas.</p></div>
            <Button type="button" variant="ghost" size="sm" disabled={working} onClick={() => {
              setCustomerId("all"); setProduct(""); setStatus(initialStatus); setRouteId("All"); setSellerId("all"); setCreatedByUserId("all");
              setCreatedFrom(undefined); setCreatedTo(undefined); setPage(1);
            }}>Restablecer</Button>
          </div>
          <div className="mt-4 grid gap-4 md:grid-cols-2 xl:grid-cols-3">
            <FilterField label="Cliente"><PartyRoleSelect role="Customer" value={customerId} leadingOptions={[{ value: "all", label: "Todos los clientes" }]} placeholder="Buscar cliente" onChange={(value) => { setCustomerId(value); setPage(1); }} /></FilterField>
            <FilterField label="Vendedor"><PartyRoleSelect role="Seller" value={sellerId} leadingOptions={[{ value: "all", label: "Todos los vendedores" }]} placeholder="Buscar vendedor" onChange={(value) => { setSellerId(value); setPage(1); }} /></FilterField>
            <FilterField label="Creado por"><PartyRoleSelect role="User" value={createdByUserId} leadingOptions={[{ value: "all", label: "Todos los usuarios" }]} placeholder="Buscar usuario creador" onChange={(value) => { setCreatedByUserId(value); setPage(1); }} /></FilterField>
            <FilterField label="Producto"><Input value={product} onChange={(event) => { setProduct(event.target.value); setPage(1); }} placeholder="Nombre, código o referencia" /></FilterField>
            <FilterField label="Estado"><OrderStatusMultiSelect value={status} disabled={working} onChange={(value) => { setStatus(value); setPage(1); }} /></FilterField>
            {routeOptions.length > 0 && <FilterField label="Ruta"><Select value={routeId} onValueChange={(next) => { setRouteId(next); setPage(1); }}><SelectTrigger><SelectValue placeholder="Todas las rutas" /></SelectTrigger><SelectContent><SelectItem value="All">Todas las rutas</SelectItem>{routeOptions.map((route) => <SelectItem key={route.routeId} value={route.routeId}>{route.name}</SelectItem>)}</SelectContent></Select></FilterField>}
            <FilterField label="Desde"><DatePicker today={today} value={createdFrom} max={createdTo || undefined} onChange={(value) => { setCreatedFrom(value); setPage(1); }} placeholder="Fecha inicial" /></FilterField>
            <FilterField label="Hasta"><DatePicker today={today} value={createdTo} min={createdFrom || undefined} onChange={(value) => { setCreatedTo(value); setPage(1); }} placeholder="Fecha final" /></FilterField>
          </div>
        </section>
      )}

      {(error || notice) && (
        <div
          role="status"
          className={`rounded-xl border px-3 py-2 text-sm ${
            error
              ? "border-red-200 bg-red-50 text-red-800"
              : "border-emerald-200 bg-emerald-50 text-emerald-800"
          }`}
        >
          {error ?? notice}
        </div>
      )}

      {invoiceProgress && (
        <div className="overflow-hidden rounded-2xl border border-teal-200 bg-gradient-to-r from-slate-950 via-teal-950 to-emerald-900 p-4 text-white shadow-xl" role="status" aria-live="polite">
          <div className="flex items-center gap-4">
            <div
              className="grid h-20 w-20 shrink-0 place-items-center rounded-full p-2 shadow-[0_0_30px_rgba(45,212,191,0.25)] transition-all duration-500"
              style={{ background: `conic-gradient(rgb(45 212 191) ${invoiceProgress.total ? (invoiceProgress.processed / invoiceProgress.total) * 360 : 0}deg, rgb(255 255 255 / 0.12) 0deg)` }}
            >
              <div className="grid h-full w-full place-items-center rounded-full bg-slate-950 text-center">
                <span className="text-lg font-black tabular-nums">{invoiceProgress.processed}/{invoiceProgress.total}</span>
              </div>
            </div>
            <div className="min-w-0 flex-1">
              <p className="text-xs font-bold uppercase tracking-[0.18em] text-teal-200">Facturación en progreso</p>
              <p className="mt-1 truncate text-lg font-black">{invoiceProgress.current}</p>
              <div className="mt-2 flex gap-2 text-xs font-semibold">
                <span className="rounded-full bg-emerald-400/15 px-2.5 py-1 text-emerald-200">{invoiceProgress.completed} emitidos</span>
                <span className="rounded-full bg-red-400/15 px-2.5 py-1 text-red-200">{invoiceProgress.failed} fallidos</span>
                <span className="rounded-full bg-white/10 px-2.5 py-1 text-slate-200">{invoiceProgress.total - invoiceProgress.processed} faltan</span>
              </div>
            </div>
            {working && <Loader2 className="h-7 w-7 shrink-0 animate-spin text-teal-300" />}
          </div>
          <div className="mt-3 space-y-1 border-t border-white/10 pt-2">
            {invoiceProgress.events.map((event, index) => (
              <p key={event.id} className={`text-xs transition-all duration-700 ${index < invoiceProgress.events.length - 2 ? "opacity-35" : "opacity-90"} ${event.tone === "error" ? "text-red-200" : event.tone === "success" ? "text-emerald-200" : "text-teal-100 animate-pulse"}`}>
                {event.tone === "success" ? "✓" : event.tone === "error" ? "!" : "•"} {event.text}
              </p>
            ))}
          </div>
        </div>
      )}

      <div className="flex min-h-0 flex-col overflow-hidden rounded-xl border border-slate-200 bg-white">
        {!compact && (
          <div role="toolbar" aria-label="Acciones de pedidos" className="flex flex-wrap items-center gap-2 border-b border-slate-200 bg-slate-50/80 px-3 py-2 md:px-4 min-[1340px]:flex-nowrap">
            <div role="group" aria-label="Selección e impresión" className="flex shrink-0 items-center gap-2">
              <label className="flex shrink-0 items-center gap-1.5 whitespace-nowrap text-xs font-semibold text-slate-700">
                <Checkbox
                  checked={allMatchingSelected ? true : selected.size > 0 ? "indeterminate" : false}
                  disabled={selectingAll}
                  onCheckedChange={() => void toggleSelectAllMatching()}
                  className="h-5 w-5 rounded-full"
                />
                <span>Seleccionar</span>
              </label>
              <Button
                type="button"
                variant="outline"
                size="sm"
                disabled={!selectedOrders.length || working || selectingAll || !onPrintSelected}
                onClick={() => void printSelected()}
                aria-label={`Imprimir (${selectedOrders.length})`}
                title={`Imprimir pedidos seleccionados (${selectedOrders.length})`}
                className="h-8 gap-1.5 border-sky-200 bg-sky-50 px-2.5 text-sky-800 hover:bg-sky-100"
              >
                <Printer className="h-4 w-4" aria-hidden="true" />
                <span>Imprimir</span>
                {selectedOrders.length > 0 && <span className="tabular-nums">{selectedOrders.length}</span>}
              </Button>
              {onConfigurePrinting && (
                <Button type="button" variant="outline" size="icon"
                  title="Configurar plantillas e impresoras"
                  aria-label="Configurar plantillas e impresoras"
                  className="h-8 w-8 shrink-0 text-slate-600"
                  onClick={onConfigurePrinting}>
                  <Settings className="h-4 w-4" aria-hidden="true" />
                </Button>
              )}
            </div>
            <div role="group" aria-label="Facturación de pedidos"
              className="ml-auto flex w-full min-w-0 max-w-full flex-wrap items-center justify-end gap-2 sm:w-auto min-[1340px]:flex-nowrap">
            <div className="flex min-h-9 w-full max-w-full shrink-0 items-stretch rounded-xl border border-slate-200 bg-white p-1 sm:w-auto"
              role="group" aria-label="Tipo de documento para los pedidos seleccionados">
                  <button
                    type="button"
                    aria-label="Factura electrónica"
                    title="Factura electrónica"
                    aria-pressed={documentType === "SalesInvoice"}
                    onClick={() => setDocumentType("SalesInvoice")}
                    className={`${toolbarTab} flex-1 sm:whitespace-nowrap ${documentType === "SalesInvoice" ? toolbarTabActive : toolbarTabInactive}`}
                  >
                    Factura electrónica
                  </button>
                  <button
                    type="button"
                    aria-label="Comprobante de venta"
                    title="Comprobante de venta"
                    aria-pressed={documentType === "SalesReceipt"}
                    onClick={() => setDocumentType("SalesReceipt")}
                    className={`${toolbarTab} flex-1 sm:whitespace-nowrap ${documentType === "SalesReceipt" ? toolbarTabActive : toolbarTabInactive}`}
                  >
                    Comprobante de venta
                  </button>
            </div>
                <div className="flex max-w-full min-w-0 flex-wrap items-center justify-end gap-2 min-[1340px]:flex-nowrap">
                <div className="flex h-9 shrink-0 rounded-xl border border-slate-200 bg-white p-1" role="group" aria-label="Condición de pago">
                  <button type="button" aria-pressed={paymentMethodCode === "Cash"}
                    disabled={working || selectingAll}
                    onClick={() => setPaymentMethodCode("Cash")}
                    className={`${toolbarTab} whitespace-nowrap ${paymentMethodCode === "Cash" ? toolbarTabActive : toolbarTabInactive}`}>
                    De contado
                  </button>
                  <button type="button" aria-pressed={paymentMethodCode === "Credit"}
                    disabled={working || selectingAll}
                    onClick={() => setPaymentMethodCode("Credit")}
                    className={`${toolbarTab} whitespace-nowrap ${paymentMethodCode === "Credit" ? toolbarTabActive : toolbarTabInactive}`}>
                    Crédito
                  </button>
                </div>
                {onInvoiceSelected && <div className="w-36 max-w-full shrink-0 md:w-40 xl:w-44 min-[1340px]:min-w-20 min-[1340px]:shrink" title={paymentForm?.name}><PagedEntitySelect<PaymentMethod>
                  queryKey={["payment-method-choices", tenantId, businessId, "OrderReceipts", paymentMethodCode]}
                  preload={paymentMethodCode === "Credit"} autoSelectSingle={paymentMethodCode === "Credit"}
                  value={paymentForm?.paymentMethodId ?? ""}
                  selectedOption={paymentForm ? { value: paymentForm.paymentMethodId, label: paymentForm.name } : null}
                  onChange={(_value, _option, item) => selectPaymentForm(item)}
                  onSelectionComplete={trigger => focusPaymentEvidence(trigger.closest("[data-payment-capture-workspace]"))}
                  loadPage={async (search, page, pageSize) => {
                    const result = await loadPaymentMethods({ page, pageSize, search, usage: "OrderReceipts",
                      ...(paymentMethodCode === "Credit" ? { methodCode: "Credit" } : { excludeMethodCode: "Credit" }) });
                    return { ...result, totalPages: Math.ceil(result.totalCount / pageSize) };
                  }}
                  getOption={(item) => ({ value: item.paymentMethodId, label: item.name, description: item.code })}
                  ariaLabel="Forma de pago del lote" placeholder="Forma de pago"
                  className="h-9 w-full [&>span:first-child]:truncate [&>span:first-child]:whitespace-nowrap" wrapLabels
                  contentClassName="w-[min(28rem,calc(100vw-2rem))]"
                  searchPlaceholder="Buscar forma de pago…" disabled={working || selectingAll || !connected}
                /></div>}
                {paymentMethodCode === "Cash" && paymentForm && ["DebitCard","CreditCard","Transfer"].includes(paymentForm.methodCode) &&
                  <Button type="button" variant="outline" size="icon" disabled={working || selectingAll || !connected}
                    className="h-8 w-8 shrink-0" title="Datos del pago" aria-label="Datos del pago"
                    onClick={() => openPaymentDetails(paymentForm, paymentDetails)}><CreditCard className="h-4 w-4" /></Button>}

                <div className="flex max-w-full shrink-0 items-center gap-2">
                <Button type="button" variant="outline" size="icon" disabled={working}
                  aria-label="Imprimir al facturar" title="Imprimir al facturar" aria-pressed={printAfterInvoice}
                  onClick={() => setPrintAfterInvoice(value => !value)}
                  className={`h-8 w-8 shrink-0 rounded-lg ${printAfterInvoice ? "border-teal-600 bg-teal-700 text-white hover:bg-teal-800 hover:text-white" : "border-slate-200 bg-white text-slate-700 hover:border-teal-300 hover:bg-teal-50"}`}>
                  <PrinterCheck className="h-4 w-4" aria-hidden="true" />
                </Button>
                <Button
                  type="button"
                  disabled={!selectedOrders.length || working || selectingAll || !onInvoiceSelected}
                  onClick={() => void invoiceSelected(paymentMethodCode)}
                  size="sm"
                  className="h-8 shrink-0 gap-1.5 whitespace-nowrap bg-teal-700 px-2.5 text-xs text-white hover:bg-teal-800"
                  aria-label={`${documentType === "SalesInvoice" ? "Facturar" : "Emitir"} ${paymentMethodCode === "Credit" ? "a crédito" : "de contado"} (${selectedOrders.length})`}
                >
                  {working ? (
                    <Loader2 className="h-4 w-4 animate-spin" />
                  ) : (
                    <Receipt className="h-4 w-4" />
                  )}
                  {documentType === "SalesInvoice" ? "Facturar" : "Emitir"} ({selectedOrders.length})
                </Button>
                <Button
                  type="button"
                  variant="outline"
                  size="icon"
                  disabled={!selectedOrders.length || working || selectingAll || !onInvoiceSelected || !onLoadInvoiceCharges}
                  onClick={() => setChargeDialogOpen(true)}
                  className="h-8 w-8 shrink-0 border-teal-300 text-teal-800 hover:bg-teal-50"
                  title={`Facturar ${selectedOrders.length} ${selectedOrders.length === 1 ? "pedido" : "pedidos"} con cargo`}
                  aria-label={`Facturar ${selectedOrders.length} ${selectedOrders.length === 1 ? "pedido" : "pedidos"} con cargo`}
                >
                  <ReceiptText className="h-4 w-4" />
                </Button>
              </div>
            </div>
            </div>
          </div>
        )}

        <div className={`${compact ? "max-h-80" : "min-h-[360px]"} overflow-auto`}>
          {loading ? (
            <div className="grid min-h-40 place-items-center text-sm text-slate-500">
              <Loader2 className="mb-2 h-6 w-6 animate-spin text-teal-700" />
              Actualizando pedidos…
            </div>
          ) : data?.items.length ? (
            <div className="divide-y divide-slate-100">
              {data.items.map((order) => {
                const checked = selected.has(order.orderId);
                const availability = getOrderAvailability(order, activeOrderId);
                return (
                  <article
                    key={order.orderId}
                    className={`group grid gap-3 px-3 py-3 transition hover:bg-teal-50/40 ${
                      compact
                        ? "grid-cols-[1fr_auto]"
                        : "grid-cols-[auto_minmax(0,1fr)_auto] xl:grid-cols-[auto_minmax(190px,1.2fr)_minmax(170px,1fr)_110px_130px_auto] xl:items-center"
                    }`}
                  >
                    {!compact && (
                      <Checkbox
                        checked={checked}
                        disabled={!availability.canUseInCurrentSession}
                        onCheckedChange={() => {
                          setSelected((current) => {
                            const next = new Map(current);
                            if (next.has(order.orderId)) next.delete(order.orderId);
                            else next.set(order.orderId, order);
                            return next;
                          });
                          setAllMatchingSelected(false);
                        }}
                        className="h-5 w-5 rounded-full"
                        aria-label={`Seleccionar ${order.orderNumber}`}
                      />
                    )}
                    <button
                      type="button"
                      onClick={() => void showDetail(order.orderId)}
                      className="min-w-0 overflow-hidden text-left"
                    >
                      <div className="flex min-w-0 items-center gap-2">
                        <span className="truncate font-mono text-sm font-bold text-teal-800" title={order.orderNumber}>
                          {order.orderNumber}
                        </span>
                        <OrderStatus availability={availability} />
                      </div>
                      <p className="mt-1 truncate text-xs text-slate-500">
                        {order.lineCount} {order.lineCount === 1 ? "producto" : "productos"} ·{" "}
                        {order.restaurantOrderMode ? restaurantOrderModeLabels[order.restaurantOrderMode] : sourceLabel(order.source)}
                      </p>
                      <p className="mt-1 truncate text-xs text-slate-600" title={`Creado por: ${order.createdByName || "Usuario no registrado"}`}>
                        Creado por: {order.createdByName || "Usuario no registrado"}
                      </p>
                      <p className="mt-0.5 text-xs text-slate-500">{formatDateTime(order.createdAt, timeZone)}</p>
                    </button>
                    {!compact && (
                      <div className="col-start-2 min-w-0 xl:col-auto">
                        <p className="truncate text-sm font-semibold text-slate-900" title={order.customerName || "Consumidor final"}>
                          {order.customerName || "Consumidor final"}
                        </p>
                        <p className="truncate text-xs text-slate-500">
                          {[order.partySiteName, order.restaurantOrderMode ? order.customerPhone : order.customerIdentification || order.customerPhone]
                            .filter(Boolean).join(" · ") || "Sin identificación"}
                        </p>
                        {order.restaurantOrderMode && order.deliveryAddress && (
                          <p className="mt-0.5 break-words text-xs text-slate-600">{order.deliveryAddress}</p>
                        )}
                      </div>
                    )}
                    {!compact && (
                      <p className="col-start-2 truncate text-sm font-bold tabular-nums text-slate-950 xl:col-auto">
                        {money.format(order.total)}
                      </p>
                    )}
                    {!compact && (
                      <button
                        type="button"
                        onClick={() => void showDetail(order.orderId)}
                        className="hidden h-9 items-center justify-center gap-2 rounded-lg border border-slate-200 px-3 text-sm font-semibold text-slate-700 hover:bg-slate-50 xl:flex"
                      >
                        <FileText className="h-4 w-4" />
                        Detalle
                      </button>
                    )}
                    <div className={`${compact ? "" : "col-start-3 row-start-1 self-start xl:col-auto xl:row-auto xl:self-auto"} flex shrink-0 items-center justify-end gap-1.5`}>
                      {order.status === "PendingRestaurantAcceptance" && order.acceptanceVersion && onAcceptRestaurantOrder ? (
                        <Button type="button" size="sm" disabled={working} aria-label={`Aceptar ${order.orderNumber}`}
                          onClick={() => void acceptRestaurantOrder(order)}
                          className="h-9 gap-1.5 bg-teal-700 px-2.5 text-white hover:bg-teal-800">
                          <Check className="h-4 w-4" aria-hidden="true" />Aceptar
                        </Button>
                      ) : onRecover ? <button
                        type="button"
                        disabled={!availability.canRecover || working || Boolean(recoveryBlockedReason)}
                        onClick={() => void recover(order)}
                        className="flex h-9 min-w-9 items-center justify-center gap-2 rounded-lg bg-teal-50 px-2 text-sm font-bold text-teal-800 transition hover:bg-teal-100 disabled:cursor-not-allowed disabled:opacity-40 sm:px-3"
                        title={recoveryBlockedReason ?? `${availability.actionLabel} ${order.orderNumber}`}
                        aria-label={`${availability.actionLabel} ${order.orderNumber}`}
                      >
                        <RotateCcw className="h-4 w-4" />
                        <span className="hidden sm:inline">{availability.actionLabel}</span>
                      </button> : null}
                      {onCancelOrder && ["Available", "InReview", "PendingRestaurantAcceptance", "RestaurantPreparing", "RestaurantReadyForDelivery"].includes(order.status) && (
                        <button
                          type="button"
                          disabled={working}
                          onClick={() => setCancelling(order)}
                          className="grid h-9 w-9 place-items-center rounded-lg border border-red-200 bg-red-50 text-red-700 transition hover:bg-red-100 disabled:opacity-40"
                          title={`Eliminar ${order.orderNumber}`}
                          aria-label={`Eliminar ${order.orderNumber}`}
                        >
                          <Trash2 className="h-4 w-4" />
                        </button>
                      )}
                    </div>
                    {compact && (
                      <p className="col-span-2 -mt-2 text-right text-sm font-bold tabular-nums">
                        {money.format(order.total)}
                      </p>
                    )}
                  </article>
                );
              })}
            </div>
          ) : (
            <div className="grid min-h-44 place-items-center p-5 text-center">
              <div>
                <PackageSearch className="mx-auto h-9 w-9 text-teal-700" />
                <p className="mt-3 font-semibold text-slate-900">No hay pedidos con estos filtros</p>
                <p className="mt-1 text-sm text-slate-500">
                  Los pedidos nuevos del bot aparecerán aquí automáticamente.
                </p>
              </div>
            </div>
          )}
        </div>

        <div className="flex items-center justify-between border-t border-slate-200 px-3 py-2 text-xs text-slate-500">
          <span>
            Página {data?.page ?? page} · {data?.totalCount ?? 0} pedidos
          </span>
          <div className="flex gap-1">
            <Button
              type="button"
              variant="outline"
              size="icon"
              className="h-8 w-8"
              disabled={page <= 1 || loading}
              onClick={() => setPage((value) => Math.max(1, value - 1))}
              aria-label="Página anterior"
            >
              <ChevronLeft className="h-4 w-4" />
            </Button>
            <Button
              type="button"
              variant="outline"
              size="icon"
              className="h-8 w-8"
              disabled={!data?.hasMore || loading}
              onClick={() => setPage((value) => value + 1)}
              aria-label="Página siguiente"
            >
              <ChevronRight className="h-4 w-4" />
            </Button>
          </div>
        </div>
      </div>
      {chargeDialogOpen && onLoadInvoiceCharges && <OrderInvoiceChargeDialog
        orderCount={selectedOrders.length}
        total={selectedOrders.reduce((sum, order) => sum + order.total, 0)}
        busy={working}
        loadPage={onLoadInvoiceCharges}
        onInvoice={(charges) => invoiceSelected(paymentMethodCode, charges)}
        onClose={() => { if (!working) setChargeDialogOpen(false); }}
      />}

      {detail && (
        <Dialog open onOpenChange={(open) => { if (!open && !working) setDetail(null); }}>
          <DialogContent
            aria-label={`Pedido ${detail.orderNumber}`}
            aria-describedby={undefined}
            showClose={false}
            overlayClassName="bg-slate-950/55 backdrop-blur-sm"
            className="max-h-[88dvh] w-[calc(100%_-_2rem)] max-w-3xl gap-0 overflow-y-auto rounded-2xl bg-white p-0 shadow-2xl sm:rounded-2xl"
          >
            <header className="relative shrink-0 border-b border-slate-200 px-4 py-4 sm:px-5">
              <div className="pr-10">
                <p className="text-xs font-bold uppercase tracking-[0.16em] text-teal-700">
                  {detail.restaurantOrderMode ? restaurantOrderModeLabels[detail.restaurantOrderMode] : "Pedido comercial"}
                </p>
                <DialogTitle className="mt-1 font-mono text-xl font-black text-slate-950">
                  <span className="sr-only">Pedido </span>{detail.orderNumber}
                </DialogTitle>
                {detail.restaurantOrderMode && <p className="mt-1 text-sm font-semibold text-teal-800">
                  {getOrderAvailability({ ...detail, claim: null }).label}
                </p>}
                <p className="mt-1 text-sm text-slate-500">
                  <time dateTime={detail.createdAt}>{formatDateTime(detail.createdAt, timeZone)}</time>
                </p>
                <p className="mt-1 text-sm text-slate-500">
                  El IVA se determinará únicamente al facturar.
                </p>
              </div>
              <Button type="button" variant="ghost" size="icon" className="absolute right-3 top-3" aria-label="Cerrar detalle" disabled={working} onClick={() => setDetail(null)}>
                <X className="h-5 w-5" />
              </Button>
              {detail.restaurantOrderMode && (
                <div className="mt-3">
                  <OrderFulfillmentDetails name={detail.customerName} phone={detail.customerPhone} address={detail.deliveryAddress} />
                </div>
              )}
            </header>
            <div className="grid gap-4 p-5 md:grid-cols-[minmax(0,1fr)_280px]">
              <div className="space-y-2">
                {detail.notes?.trim() && <div className="rounded-lg bg-muted px-3 py-2 text-sm">
                  <strong>Observación del pedido</strong>
                  <p className="whitespace-pre-wrap [overflow-wrap:anywhere]">{detail.notes}</p>
                </div>}
                {quantityEdits && <p className="text-sm text-slate-600">Al quitar un producto también se retiran sus adicionales. El total se actualiza al guardar.</p>}
                {detail.lines.map((line) => {
                  const issue = stockReviewByLine.get(line.orderItemId);
                  const draftQuantity = quantityEdits?.[line.orderItemId] ?? String(line.quantity);
                  const quantity = parseRestaurantOrderQuantity(draftQuantity);
                  const removing = quantityEdits !== null && quantity === 0;
                  return (
                  <article key={line.orderItemId} className="rounded-xl border border-slate-200 p-3">
                    <div className="flex items-start justify-between gap-4">
                      <div>
                        <p className="font-semibold text-slate-950">{line.productName}</p>
                        <p className="text-xs text-slate-500">
                          {line.productCode || line.sku || "Sin código"} · {line.unitCode}
                        </p>
                      </div>
                      <p className="font-bold tabular-nums">{money.format(line.lineTotal)}</p>
                    </div>
                    <p className="mt-2 text-sm text-slate-600">
                      {line.quantity} × {money.format(line.unitPrice)}
                      {line.discountAmount > 0 && ` · Descuento ${money.format(line.discountAmount)}`}
                    </p>
                    {line.preparationNote && <p className="mt-2 text-sm text-slate-700">{line.preparationNote}</p>}
                    {issue && <div className="mt-3 rounded-lg bg-amber-50 px-3 py-2 text-amber-950">
                      <p className="text-xs font-semibold">{!issue.productAvailable ? "Producto fuera de catálogo o inactivo"
                        : issue.missingQuantity > 0 ? "Existencias insuficientes" : "Pendiente de validar reserva"}</p>
                      <dl className="mt-1.5 grid grid-cols-2 gap-x-2 gap-y-1 text-xs sm:grid-cols-4">
                        {[
                          ["Pedidas", line.quantity], ["Reservadas", line.reservedQuantity],
                          ["Disponibles", issue.availableQuantity], ["Faltan", issue.missingQuantity],
                        ].map(([label, quantity]) => <div key={label}>
                          <dt>{label}</dt><dd className="font-bold tabular-nums">{stockQuantity.format(Number(quantity))}</dd>
                        </div>)}
                      </dl>
                    </div>}
                    {quantityEdits && <div className="mt-3 flex flex-wrap items-center gap-x-3 gap-y-2">
                      <Label htmlFor={`order-quantity-${line.orderItemId}`}>Cantidad</Label>
                      <div className="flex shrink-0 items-center rounded-lg border bg-background">
                        <Button type="button" variant="ghost" size="icon" className="size-10 rounded-r-none"
                          aria-label={`Disminuir ${line.productName}`} disabled={working || quantity === null || quantity <= 1}
                          onClick={() => quantity !== null && changeRestaurantQuantity(line.orderItemId, String(Number((quantity - 1).toFixed(3))))}>
                          <Minus size={16} aria-hidden />
                        </Button>
                        <Input id={`order-quantity-${line.orderItemId}`} aria-label={`Cantidad de ${line.productName}`}
                          className="h-10 w-20 rounded-none border-y-0 px-1 text-center text-base tabular-nums shadow-none"
                          inputMode="decimal" disabled={working} value={draftQuantity}
                          onChange={event => changeRestaurantQuantity(line.orderItemId, event.target.value)} />
                        <Button type="button" variant="ghost" size="icon" className="size-10 rounded-l-none"
                          aria-label={`Aumentar ${line.productName}`}
                          disabled={working || quantity === null || removing || quantity + 1 > restaurantOrderQuantityLimit}
                          onClick={() => quantity !== null && changeRestaurantQuantity(line.orderItemId, String(Number((quantity + 1).toFixed(3))))}>
                          <Plus size={16} aria-hidden />
                        </Button>
                      </div>
                      <Button type="button" variant="outline" size="icon" disabled={working}
                        className={`size-10 shrink-0 ${removing ? "" : "text-destructive hover:bg-destructive/10 hover:text-destructive"}`}
                        title={removing ? "Restaurar cantidad original" : "Quitar al guardar"}
                        aria-label={`${removing ? "Restaurar" : "Quitar"} ${line.productName}`}
                        onClick={() => changeRestaurantQuantity(line.orderItemId, removing ? null : "0")}>
                        {removing ? <RotateCcw size={16} aria-hidden /> : <Trash2 size={16} aria-hidden />}
                      </Button>
                      {removing && <span role="status" className="text-xs font-medium text-destructive">Se quitará al guardar</span>}
                    </div>}
                  </article>
                  );
                })}
              </div>
              <aside className="space-y-4">
                {!detail.restaurantOrderMode && <div className="rounded-xl bg-slate-50 p-4">
                  <div className="flex items-center gap-2 text-sm font-semibold text-slate-950">
                    <UserRound className="h-4 w-4 text-teal-700" />
                    {detail.customerName || "Consumidor final"}
                  </div>
                  <p className="mt-2 text-xs text-slate-500">
                    {detail.customerIdentification || "Sin identificación"}
                  </p>
                  {detail.partySiteName && <p className="text-xs font-medium text-teal-700">{detail.partySiteName}</p>}
                  <p className="text-xs text-slate-500">{detail.customerPhone || "Sin teléfono"}</p>
                  {detail.deliveryAddress && <p className="mt-2 break-words text-sm text-slate-700">{detail.deliveryAddress}</p>}
                </div>}
                <dl className="space-y-2 rounded-xl border border-slate-200 p-4 text-sm">
                  <div className="flex justify-between">
                    <dt className="text-slate-500">Subtotal comercial</dt>
                    <dd>{money.format(detail.subtotal)}</dd>
                  </div>
                  <div className="flex justify-between">
                    <dt className="text-slate-500">Descuentos</dt>
                    <dd>-{money.format(detail.discountTotal)}</dd>
                  </div>
                  <div className="flex justify-between border-t border-slate-200 pt-3 text-base font-black">
                    <dt>Total pedido</dt>
                    <dd>{money.format(detail.total)}</dd>
                  </div>
                </dl>
                <div className="rounded-xl border border-teal-200 bg-teal-50 p-3 text-xs leading-5 text-teal-900">
                  <Check className="mb-1 h-4 w-4" />
                  Al facturar se aplicarán los impuestos vigentes y se generará una factura independiente.
                </div>
                {acceptanceError && <p role="alert" className="text-sm text-red-700">{acceptanceError}</p>}
                {onReleaseOccupiedOrder && detail.claim && (!detail.claim.deviceId || detail.claim.guardedCheckout) && (
                  releaseNote === null
                    ? <Button type="button" variant="outline" className="w-full" disabled={working}
                        onClick={() => { setAcceptanceError(""); setReleaseNote(""); }}>
                        <LockOpen className="h-4 w-4" />Liberar pedido
                      </Button>
                    : <div className="space-y-2 rounded-xl border border-slate-200 p-3">
                        <p className="text-sm font-semibold">{getOrderAvailability({ ...detail, claim: null }).label} al liberar</p>
                        <Label htmlFor="release-order-note">Observación opcional</Label>
                        <Textarea id="release-order-note" value={releaseNote} maxLength={500} disabled={working}
                          onChange={event => setReleaseNote(event.target.value)} />
                        <div className="flex flex-wrap justify-end gap-2">
                          <Button type="button" variant="ghost" size="sm" disabled={working}
                            onClick={() => { setReleaseNote(null); setAcceptanceError(""); }}>Cancelar</Button>
                          <Button type="button" size="sm" disabled={working}
                            onClick={() => void releaseOccupiedOrder(detail)}>{working ? "Liberando…" : "Confirmar liberación"}</Button>
                        </div>
                      </div>
                )}
                {quantityEdits ? <div className="grid gap-2">
                  <Button type="button" disabled={working || !Object.keys(quantityEdits).length}
                    onClick={() => void saveRestaurantQuantities(detail)}>{working ? "Guardando…" : "Guardar cambios"}</Button>
                  <Button type="button" variant="outline" disabled={working}
                    onClick={() => { setQuantityEdits(null); setAcceptanceError(""); }}>Cancelar edición</Button>
                </div> : onUpdateRestaurantQuantities && (detail.quantityEditVersion || detail.acceptanceVersion) &&
                  <Button type="button" variant="outline" className="w-full" disabled={working}
                    onClick={() => { setQuantityEdits({}); setAcceptanceError(""); }}>
                    <Pencil className="mr-2 h-4 w-4" />Editar cantidades
                  </Button>}
                {onAcceptRestaurantOrder && detail.acceptanceVersion && !quantityEdits && (
                  <Button type="button" className="w-full" disabled={working} onClick={() => void acceptRestaurantOrder(detail, true)}>
                    {working ? "Validando pedido…" : detail.status === "InReview" ? "Volver a validar existencias" : "Aceptar pedido"}
                  </Button>
                )}
                {onEditOrder && !detail.restaurantOrderMode && ["InReview","Pending","Available","Confirmed"].includes(detail.status) ? (
                  <Button type="button" className="w-full bg-teal-700 hover:bg-teal-800" onClick={() => { onEditOrder(detail); setDetail(null); }}>
                    <Pencil className="mr-2 h-4 w-4" />Editar pedido completo
                  </Button>
                ) : detail.status === "InReview" && !detail.restaurantOrderMode && onConfirmReview && (
                  <Button type="button" className="w-full bg-amber-500 text-amber-950 hover:bg-amber-400" onClick={() => { setReviewing(detail); setDetail(null); }}>
                    <Pencil className="mr-2 h-4 w-4" />Revisar y ajustar existencias
                  </Button>
                )}
                {(detail.status === "EmissionFailed" || detail.status === "ProcessingEmission") && onRetryEmission && (
                  <Button
                    type="button"
                    className="w-full"
                    disabled={working}
                    onClick={async () => {
                      setWorking(true);
                      setError(null);
                      try {
                        await onRetryEmission(detail.orderId);
                        setDetail((current) => current ? { ...current, status: "ProcessingEmission" } : current);
                        setNotice("La emisión existente se reanudó sin crear otro comprobante.");
                        await refresh(true);
                      } catch (retryError) {
                        setError(retryError instanceof Error ? retryError.message : "No fue posible reanudar la emisión.");
                      } finally {
                        setWorking(false);
                      }
                    }}
                  >
                    {working ? <Loader2 className="mr-2 h-4 w-4 animate-spin" /> : <RotateCcw className="mr-2 h-4 w-4" />}
                    {detail.status === "ProcessingEmission" ? "Verificar y reanudar emisión" : "Reanudar emisión"}
                  </Button>
                )}
              </aside>
            </div>
          </DialogContent>
        </Dialog>
      )}

      {cancelling && (
        <div className="fixed inset-0 z-[95] grid place-items-center bg-slate-950/55 p-4 backdrop-blur-sm">
          <section
            role="alertdialog"
            aria-modal="true"
            aria-label={`Eliminar ${cancelling.orderNumber}`}
            className="w-full max-w-md rounded-2xl bg-white p-5 shadow-2xl"
          >
            <h3 className="text-lg font-black text-slate-950">¿Eliminar este pedido?</h3>
            <p className="mt-2 text-sm leading-6 text-slate-600">
              {cancelling.orderNumber} quedará cancelado de forma lógica y toda su reserva de inventario volverá a la bodega de ventas.
            </p>
            <div className="mt-5 flex justify-end gap-2">
              <Button type="button" variant="outline" disabled={working} onClick={() => setCancelling(null)}>
                Volver
              </Button>
              <Button type="button" disabled={working} onClick={() => void cancelOrder()} className="bg-red-700 text-white hover:bg-red-800">
                {working ? <Loader2 className="mr-2 h-4 w-4 animate-spin" /> : <Trash2 className="mr-2 h-4 w-4" />}
                Sí, eliminar
              </Button>
            </div>
          </section>
        </div>
      )}

      {reviewing && onConfirmReview && <OrderReviewEditor
        order={reviewing}
        onClose={() => setReviewing(null)}
        onConfirm={async (lines) => {
          await onConfirmReview(reviewing, lines);
          setReviewing(null);
          setNotice(`${reviewing.orderNumber} quedó confirmado y con inventario reservado.`);
          await refresh(true);
        }}
      />}

      {activeCapture?.card && <CardPaymentDetailsDialog
        value={activeCapture.card} franchises={cardFranchises.data ?? []} catalogFailed={cardFranchises.isError}
        onChange={card => setPaymentCapture(current => current ? { ...current, card } : null)}
        onSave={savePaymentDetails} onClose={() => setPaymentCapture(null)}
        returnHint="Estos datos se aplicarán a los pedidos seleccionados al facturar."
      />}
      {activeCapture?.transfer && paymentForm && <TransferPaymentDetailsDialog
        value={activeCapture.transfer} accountLabel={`${paymentForm.accountCode} · ${paymentForm.accountName}`}
        canSave={Boolean(paymentForm.bankAccountId)}
        onChange={transfer => setPaymentCapture(current => current ? { ...current, transfer } : null)}
        onSave={savePaymentDetails} onClose={() => setPaymentCapture(null)}
      />}
      {creditValidationIssues.length > 0 && (
        <div className="fixed inset-0 z-[110] grid place-items-center bg-slate-950/60 p-4 backdrop-blur-sm">
          <section role="alertdialog" aria-modal="true" aria-label="Clientes sin crédito disponible"
            className="w-full max-w-2xl overflow-hidden rounded-3xl border border-amber-200 bg-white shadow-2xl">
            <header className="flex items-start justify-between gap-4 border-b border-amber-100 bg-amber-50 p-5">
              <div className="flex gap-3">
                <span className="grid h-11 w-11 shrink-0 place-items-center rounded-2xl bg-amber-500 text-amber-950"><CreditCard className="h-5 w-5" /></span>
                <div><p className="text-xs font-black uppercase tracking-[0.16em] text-amber-800">Validación de crédito</p><h3 className="mt-1 text-xl font-black text-slate-950">No se puede facturar esta selección a crédito</h3><p className="mt-1 text-sm text-slate-600">Ningún pedido fue modificado. Revisa estos clientes o factura la selección de contado.</p></div>
              </div>
              <Button type="button" variant="ghost" size="icon" aria-label="Cerrar" onClick={() => setCreditValidationIssues([])}><X className="h-5 w-5" /></Button>
            </header>
            <div className="max-h-[48vh] space-y-2 overflow-auto p-5">
              {creditValidationIssues.map((issue, index) => (
                <article key={`${issue.customerId ?? "missing"}-${index}`} className="rounded-2xl border border-slate-200 p-4">
                  <div className="flex flex-col justify-between gap-2 sm:flex-row sm:items-start">
                    <div><p className="font-bold text-slate-950">{issue.customerName}</p><p className="text-xs text-slate-500">{issue.customerIdentification || "Sin identificación"}</p></div>
                    <div className="text-left sm:text-right"><p className="text-xs text-slate-500">Crédito solicitado</p><p className="font-black tabular-nums text-slate-950">{money.format(issue.requestedAmount)}</p></div>
                  </div>
                  <p className="mt-3 rounded-xl bg-red-50 px-3 py-2 text-sm font-medium text-red-800">{issue.reason}</p>
                  {issue.availableCredit !== null && <p className="mt-2 text-xs text-slate-600">Cupo disponible: <strong>{money.format(issue.availableCredit)}</strong></p>}
                </article>
              ))}
            </div>
            <footer className="flex justify-end border-t border-slate-100 p-4"><Button type="button" onClick={() => setCreditValidationIssues([])}>Entendido</Button></footer>
          </section>
        </div>
      )}

    </div>
  );
}

function OrderStatus({ availability }: { availability: ReturnType<typeof getOrderAvailability> }) {
  const styles = availability.tone === "available"
    ? "border-emerald-200 bg-emerald-50 text-emerald-800"
    : availability.tone === "owned"
      ? "border-teal-200 bg-teal-50 text-teal-800"
      : availability.tone === "claimed"
        ? "border-amber-200 bg-amber-50 text-amber-800"
        : availability.tone === "invoiced"
          ? "border-sky-200 bg-sky-50 text-sky-800"
          : "border-slate-200 bg-slate-50 text-slate-700";
  return (
    <Badge variant="outline" className={styles}>
      {availability.label}
    </Badge>
  );
}

function sourceLabel(source: number) {
  if (source === 0) return "Bot";
  if (source === 1) return "Administración";
  if (source === 2) return "Integración";
  if (source === 3) return "Menú digital";
  return "Otro origen";
}

function FilterField({ label, children }: { label: string; children: React.ReactNode }) {
  return <div className="space-y-1.5"><Label>{label}</Label>{children}</div>;
}

const orderStatusOptions = [
  ["Available", "Disponibles"],
  ["PendingRestaurantAcceptance", "Por aceptar"],
  ["InReview", "Requieren revisión"],
  ["RestaurantPreparing", "En preparación"],
  ["RestaurantReadyForDelivery", "Listo para entregar"],
  ["Invoiced", "Facturados"],
  ["ProcessingEmission", "Procesando emisión"],
  ["EmissionFailed", "Con error de emisión"],
  ["Cancelled", "Cancelados"],
] as const;

function OrderStatusSelect({ value, onChange }: { value: string; onChange: (value: string) => void }) {
  return <Select value={value} onValueChange={onChange}>
    <SelectTrigger><SelectValue /></SelectTrigger>
    <SelectContent>
      {orderStatusOptions.map(([code, label]) => <SelectItem key={code} value={code}>{label}</SelectItem>)}
      <SelectItem value="All">Todos</SelectItem>
    </SelectContent>
  </Select>;
}

function OrderStatusMultiSelect({ value, disabled, onChange }: {
  value: string; disabled: boolean; onChange: (value: string) => void;
}) {
  const selected = value === "All" ? [] : value.split(",");
  const [open, setOpen] = useState(false);
  const [draft, setDraft] = useState<string[]>([]);
  const summary = selected.length > 1 ? `${selected.length} estados`
    : orderStatusOptions.find(([code]) => code === selected[0])?.[1] ?? "Todos los estados";

  return <Popover open={open} onOpenChange={(nextOpen) => {
    if (nextOpen) setDraft(selected);
    setOpen(nextOpen);
  }}>
    <PopoverTrigger asChild>
      <Button type="button" variant="outline" aria-label={`Estado · ${summary}`} disabled={disabled} className="w-full justify-between font-normal">
        {summary}<ChevronDown className="h-4 w-4 opacity-50" />
      </Button>
    </PopoverTrigger>
    <PopoverContent align="start" collisionPadding={8} aria-label="Estados del pedido"
      className="flex max-h-[var(--radix-popover-content-available-height)] w-[max(15rem,var(--radix-popover-trigger-width))] max-w-[calc(100vw-1.5rem)] flex-col overflow-hidden rounded-xl p-0 shadow-lg">
      <div role="group" aria-label="Filtrar por estado" className="min-h-0 space-y-0.5 overflow-y-auto overscroll-contain p-2">
        <label className="mb-1 flex min-h-11 cursor-pointer touch-manipulation items-center gap-3 rounded-lg bg-muted/50 px-3 py-1.5 text-sm font-medium hover:bg-muted">
          <Checkbox checked={!draft.length} onCheckedChange={() => setDraft([])} className="rounded-full" />
          Todos los estados
        </label>
        {orderStatusOptions.map(([code, label]) => (
          <label key={code} className="flex min-h-11 cursor-pointer touch-manipulation items-center gap-3 rounded-lg px-3 py-1.5 text-sm hover:bg-accent has-[[data-state=checked]]:bg-primary/5">
            <Checkbox checked={draft.includes(code)} className="rounded-full"
              onCheckedChange={(checked) => setDraft((previous) => checked === true
                ? [...previous, code] : previous.filter((item) => item !== code))} />
            {label}
          </label>
        ))}
      </div>
      <div className="shrink-0 border-t p-2">
        <Button type="button" size="sm" className="w-full" onClick={() => {
          const next = orderStatusOptions.map(([code]) => code).filter((code) => draft.includes(code)).join(",") || "All";
          if (next !== value) onChange(next);
          setOpen(false);
        }}>
          Aplicar estados
        </Button>
      </div>
    </PopoverContent>
  </Popover>;
}
