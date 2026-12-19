import { taxationApi, type WithholdingAdjustment } from "@/services/api/taxation";
import type { ManualRule } from "@/lib/manual-withholdings";
import type { OrderInvoicePaymentDetails } from "@/services/orders/commerce-orders-client";
import { paymentMethodsApi, type PaymentMethod, type PaymentMethodQuery } from "@/services/api/payment-methods";
import { createPosStateInvalidationNotifier } from "./pos-state-invalidation";
import type { AddInvoiceCharge, AppliedInvoiceCharge, InvoiceChargePage } from "@/services/api/invoice-charges";
import {
  invoiceCommerceOrders,
  loadCommerceOrder,
  loadCommerceOrderPrintBatch,
  loadCommerceOrders,
  recoverCommerceOrder,
  releaseCommerceOrderClaim,
  validateCommerceOrderCredit,
  type CommerceOrderFilters,
  type InvoiceOrdersResponse,
  type OrderInvoiceChargeSelection,
} from "@/services/orders/commerce-orders-client";
import type { SellerOrderResult } from "@/services/api/seller-orders";
import { savePosDraftAsOrder } from "@/services/orders/save-pos-order";

import {
  PosCaptureResult,
  PosCatalogProduct,
  PosCatalogSearchPage,
  PosProductWarehouseAvailability,
  PosClient,
  PosCompleteSaleResult,
  PosCustomer,
  PosCreateCustomerInput,
  PosCountry,
  PosAdministrativeDivision,
  PosCity,
  PosSaleDocumentType,
  PosCustomerSearchPage,
  PosCustomerSelection,
  PosDraft,
  PosDraftLine,
  PosDraftLineUpdate,
  PosEdgeError,
  PosEdgeClient,
  readEdgeUserSession,
  PosIssuedSaleFilters,
  type PosServerHistoryScope,
  type PosSalesReturnContext,
  type PosSalesReturnQuery,
  type PosSalesReturnBootstrap,
  PosNextNumbers,
  PosPaymentInput,
  PosCreditTerms,
  PosPrintableReceipt,
  type PosCashMovementAcceptance,
  type PosCashMovementDirection,
  type PosCashMovementInput,
  type PosCashMovementTicket,
  type PosCashMovementReason,
  type PosCloseWorkSessionInput,
  type PosWorkSessionClosure,
  type PosAuthorizedClosurePreview,
  PosSensitiveAuthorization,
  PosApprovalCreateInput,
  PosApprovalSummary,
  type PosPrinterConfiguration,
  type RestaurantCommandPrinterProfile,
  type PosPrintTemplateFormat,
  type PosSettlementConfiguration,
  loadBrowserPrinterConfiguration,
} from "./pos-edge-client";
import {
  buildServerIssuedSalesSearchRequest,
  mapServerIssuedSalesPage,
  type ServerIssuedSalePage,
} from "./pos-server-history-request";
import { inventoryApi } from "@/services/api/inventory";
import {
  salesReturnsApi,
  type ConfirmSalesReturnRequest,
} from "@/services/api/sales-returns";
import {
  invoiceOrdersInSequence,
  orderReceiptsFromEmission,
  orderReceiptsForPrinting,
  resolvePosOrderPrintRoute,
  type OrderInvoiceSequenceProgress,
} from "./pos-order-print-routing";
import { toPrintableOrder } from "./pos-order-print-document";
import { resolvePosReceiptPrintRoute } from "./pos-receipt-print-routing";
import { resolveReceiptCompanyName } from "./pos-receipt-brand";
import { resolveSalePrintEffect } from "./pos-print-routing";
import { readPosResponse } from "./pos-response";
import {
  posWorkspaceOptionsCacheKey,
  posWorkspaceStorageKey,
} from "./pos-operational-context";
import { fetchWithSessionRetry, getSelectedTenantId } from "@/services/api/client";
import { tenantsApi } from "@/services/api/tenants";
import { localPrintLogoSource } from "./pos-local-print-logo";
import { referenceOptionsApi } from "@/services/api/reference-options";
import {
  realtimeReconnectDelay,
  wasRealtimeConnectionStable,
} from "@/lib/realtime-reconnect-policy";
import { cashDenominationCountHtml, printCashDenominationCount, printWorkSessionClosure, workSessionCloseRequest, workSessionClosurePreviewRequest, workSessionClosureReceiptRequest } from "./pos-work-session-close";
import { cashMovementTicketHtml, printCashMovementTicket } from "./pos-cash-movement-print";
import type { PortfolioPaymentReceipt } from "./pos-portfolio-payment-print";
import {
  workspaceSynchronizationMessage,
  shouldReconnectWorkspacePolicy,
} from "./pos-workspace-synchronization";

export type SalesWorkspaceOption = {
  businessId: string;
  businessName: string;
  warehouseId: string;
  warehouseCode: string;
  warehouseName: string;
  warehouseAllowsNegativeStockSales: boolean;
  hasActiveEdgeEnrollment: boolean;
  fiscalReadyForOnlineSales?: boolean;
  fiscalReadyForEnrollment?: boolean;
  hasDianDocumentQuota?: boolean;
  fiscalWarningMessages?: string[];
  pointOfSaleMode?: "DirectSale" | "Store" | "RestaurantBar";
  restaurantRequireWaiterCredential?: boolean;
  timeZone?: string;
  costCenterId?: string | null;
  costCenterName?: string | null;
};

export type SalesWorkspaceContext = Omit<
  SalesWorkspaceOption,
  "hasActiveEdgeEnrollment" | "fiscalReadyForOnlineSales" |
  "fiscalReadyForEnrollment" | "hasDianDocumentQuota" |
  "fiscalWarningMessages"
> & {
  fiscalReadyForOnlineSales: boolean;
  fiscalReadyForEnrollment: boolean;
  hasDianDocumentQuota: boolean;
  fiscalWarningMessages: string[];
  workSessionId: string;
};

type ReceiptRenderContext = Pick<
  SalesWorkspaceContext,
  "businessId"
> & Partial<Pick<SalesWorkspaceContext, "warehouseId" | "businessName" | "warehouseName">> & {
  tenantName?: string | null;
  workSessionId?: string | null;
};

type OnlineDraftLine = {
  lineId: string;
  sourceOrderItemId?: string | null;
  productId: string;
  productCode: string;
  description: string;
  unitCode: string;
  taxCode: string;
  taxRate: number;
  quantity: number;
  baseUnitPrice: number;
  unitPrice: number;
  currencyCode: string;
  priceSource: string;
  discount: number;
  promotionDiscount?: number;
  documentUnitCost: number;
  allowsDocumentCostOverride: boolean;
  allowsFractionalSale: boolean;
  net: number;
  tax: number;
  total: number;
  publicUnitPrice: number;
};

type OnlineDraft = {
  draftId: string;
  businessId: string;
  warehouseId: string;
  workSessionId: string;
  userId: string;
  customerId: string | null;
  customerPartySiteId: string | null;
  sellerId: string | null;
  sellerName?: string | null;
  selectedPriceChannelId?: string | null;
  selectedPriceChannelName?: string | null;
  status: string;
  name: string | null;
  reference: string | null;
  observation: string | null;
  version: number;
  updatedAt: string;
  lines: OnlineDraftLine[];
  charges?: AppliedInvoiceCharge[];
  untaxedAmount: number;
  taxAmount: number;
  payableAmount: number;
  sourceOrderId: string | null;
  orderRecoveryClaimId?: string | null;
};

type OnlineProductPage = {
  items: Array<Omit<PosCatalogProduct, "productId"> & { productId: string }>;
  hasMore: boolean;
  nextOffset: number | null;
};

type OnlineCustomerPage = {
  items: Array<{
    customerId: string;
    identification: string;
    name: string;
    priceChannelId: string | null;
    requiresElectronicInvoice: boolean;
    isCreditEnabled: boolean;
    availableCredit: number | null;
    partySiteId: string | null;
    siteName: string | null;
    siteAddress: string | null;
  }>;
  hasMore: boolean;
  nextOffset: number | null;
};

type OnlineCustomerSelection = {
  draft: OnlineDraft;
  customer: OnlineCustomerPage["items"][number] | null;
};

export async function searchServerIssuedSales(
  context: PosServerHistoryScope,
  filters: PosIssuedSaleFilters,
  skip = 0,
  take = 20,
) {
  const page = await request<ServerIssuedSalePage>(
    "/api/commerce/v1/pos/drafts/sales/search",
    {
      method: "POST",
      body: JSON.stringify(buildServerIssuedSalesSearchRequest(
        context,
        filters,
        skip,
        take,
      )),
    },
  );
  return mapServerIssuedSalesPage(page);
}

export async function searchServerHistoryCustomers(
  context: PosServerHistoryScope,
  search: string,
  skip = 0,
  take = 10,
) {
  const page = await request<OnlineCustomerPage>(
    "/api/commerce/v1/pos/drafts/history/customers/search",
    { method: "POST", body: JSON.stringify({ context, search, skip, take }) },
  );
  return { ...page, items: page.items.map(mapCustomer) } satisfies PosCustomerSearchPage;
}

export async function searchServerHistoryProducts(
  context: PosServerHistoryScope,
  search: string,
  skip = 0,
  take = 10,
) {
  return request<OnlineProductPage>(
    "/api/commerce/v1/pos/drafts/history/products/search",
    { method: "POST", body: JSON.stringify({ context, search, skip, take }) },
  );
}

export async function loadServerIssuedSaleReceipt(
  context: PosServerHistoryScope,
  documentId: string,
) {
  return request<PosPrintableReceipt>(
    `/api/commerce/v1/pos/drafts/sales/${documentId}/receipt`,
    { method: "POST", body: JSON.stringify(context) },
  );
}

export async function recordServerIssuedSaleReprint(
  context: PosServerHistoryScope,
  documentId: string,
) {
  await request<void>(
    `/api/commerce/v1/pos/drafts/sales/${documentId}/reprint-audit`,
    { method: "POST", body: JSON.stringify({ businessId: context.businessId }) },
  );
}

export function loadDispatchSaleReceipts(context: PosServerHistoryScope, dispatchId: string, documentId?: string) {
  const suffix = documentId ? `?documentId=${encodeURIComponent(documentId)}` : "";
  return request<PosPrintableReceipt[]>(`/api/commerce/v1/pos/drafts/sales/dispatches/${dispatchId}/receipts${suffix}`,
    { method: "POST", body: JSON.stringify(context) });
}

export function recordDispatchSaleReprints(context: PosServerHistoryScope, dispatchId: string, documentIds: string[]) {
  return request<void>(`/api/commerce/v1/pos/drafts/sales/dispatches/${dispatchId}/reprint-audit`,
    { method: "POST", body: JSON.stringify({...context, documentIds}) });
}

type OnlineCheckoutResponse = {
  receipt: PosPrintableReceipt;
  nextDraft: OnlineDraft;
  isDuplicate: boolean;
};

const WORKSPACE_OFFLINE_STORE = "seller-workspaces";

function currentPosStorageScope(): { tenantId: string | null; userId: string | null } {
  let userId: string | null = null;
  try {
    const auth = JSON.parse(window.localStorage.getItem("auth-state") ?? "null") as
      | { state?: { user?: { userId?: string } } }
      | null;
    userId = auth?.state?.user?.userId ?? null;
  } catch {
    userId = null;
  }
  return {
    tenantId: getSelectedTenantId(),
    userId,
  };
}

export function rememberedSalesCostCenter(option: Pick<SalesWorkspaceOption, "businessId" | "warehouseId">): {costCenterId:string|null;costCenterName:string|null} {
  const scope=currentPosStorageScope();
  const key=posWorkspaceStorageKey(scope.tenantId,scope.userId);
  const value=key ? window.localStorage.getItem(`${key}:cost-center:${option.businessId}:${option.warehouseId}`) : null;
  if (!value) return {costCenterId:null,costCenterName:null};
  try {
    const saved = JSON.parse(value) as { costCenterId: string | null; costCenterName: string | null };
    if (!saved || (saved.costCenterId !== null && typeof saved.costCenterId !== "string") ||
        (saved.costCenterName !== null && typeof saved.costCenterName !== "string")) throw new Error();
    return { costCenterId: saved.costCenterId, costCenterName: saved.costCenterName };
  } catch {
    throw new Error("No fue posible leer el centro de costo recordado. Selecciona nuevamente el centro de esta caja.");
  }
}

export function rememberSalesCostCenter(option: Pick<SalesWorkspaceOption,"businessId"|"warehouseId"|"costCenterId"|"costCenterName">) {
  const scope=currentPosStorageScope();
  const key=posWorkspaceStorageKey(scope.tenantId,scope.userId);
  if(key) window.localStorage.setItem(`${key}:cost-center:${option.businessId}:${option.warehouseId}`,
    JSON.stringify({costCenterId:option.costCenterId??null,costCenterName:option.costCenterName??null}));
}

export async function loadSalesWorkspaceOptions(): Promise<SalesWorkspaceOption[]> {
  const scope = currentPosStorageScope();
  const cacheKey = posWorkspaceOptionsCacheKey(scope.tenantId, scope.userId);
  try {
    const values = await request<SalesWorkspaceOption[]>(
      "/api/commerce/v1/pos/workspace/options",
    );
    const { openSalesOfflineDatabase } = await import("@/lib/sales-offline-database");
    const database = await openSalesOfflineDatabase();
    try {
      await new Promise<void>((resolve, reject) => {
        if (!cacheKey) {
          resolve();
          return;
        }
        const operation = database.transaction(WORKSPACE_OFFLINE_STORE, "readwrite").objectStore(WORKSPACE_OFFLINE_STORE).put({ key: cacheKey, values, updatedAt: new Date().toISOString() });
        operation.onsuccess = () => resolve();
        operation.onerror = () => reject(operation.error);
      });
    } finally { database.close(); }
    return values;
  } catch (error) {
    if (!cacheKey) throw error;
    const { openSalesOfflineDatabase } = await import("@/lib/sales-offline-database");
    const database = await openSalesOfflineDatabase();
    try {
      const cached = await new Promise<{ values: SalesWorkspaceOption[] } | undefined>((resolve, reject) => {
        const operation = database.transaction(WORKSPACE_OFFLINE_STORE, "readonly").objectStore(WORKSPACE_OFFLINE_STORE).get(cacheKey);
        operation.onsuccess = () => resolve(operation.result);
        operation.onerror = () => reject(operation.error);
      });
      if (cached?.values.length) return cached.values;
    } finally { database.close(); }
    throw error;
  }
}

function openOnlineWorkSession(businessId: string, warehouseId: string, costCenterId: string | null | undefined) {
  return request<{ workSessionId: string }>("/api/commerce/v1/work-sessions/current", {
    method: "POST",
    headers: { "X-Business-Id": businessId },
    body: JSON.stringify({ businessId, warehouseId, costCenterId, deviceId: null }),
  });
}

export function selectSalesLocation(option: SalesWorkspaceOption, change = false) {
  return request<Omit<
    SalesWorkspaceContext,
    "workSessionId" | "fiscalReadyForOnlineSales" | "fiscalReadyForEnrollment" |
    "hasDianDocumentQuota" | "fiscalWarningMessages"
  >>(
    change ? "/api/commerce/v1/pos/workspace/change" : "/api/commerce/v1/pos/workspace/select",
    {
      method: "POST",
      headers: { "X-Business-Id": option.businessId },
      body: JSON.stringify({
        businessId: option.businessId,
        warehouseId: option.warehouseId,
        costCenterId: option.costCenterId === undefined ? rememberedSalesCostCenter(option).costCenterId : option.costCenterId,
      }),
    },
  );
}

export async function selectSalesWorkspace(
  option: SalesWorkspaceOption,
  change = false,
): Promise<SalesWorkspaceContext> {
  const selected = await selectSalesLocation(option, change);
  const session = await openOnlineWorkSession(selected.businessId, selected.warehouseId, selected.costCenterId);
  rememberSalesCostCenter(selected);
  const scope = currentPosStorageScope();
  const storageKey = posWorkspaceStorageKey(scope.tenantId, scope.userId);
  if (storageKey)
    window.localStorage.setItem(
      storageKey,
      salesWorkspaceKey(selected.businessId, selected.warehouseId),
    );
  return {
    ...selected,
    fiscalReadyForOnlineSales: option.fiscalReadyForOnlineSales === true,
    fiscalReadyForEnrollment: option.fiscalReadyForEnrollment === true,
    hasDianDocumentQuota: option.hasDianDocumentQuota === true,
    fiscalWarningMessages: option.fiscalWarningMessages ?? [],
    workSessionId: session.workSessionId,
  };
}
export function rememberSalesWorkspace(option: Pick<SalesWorkspaceOption,"businessId"|"warehouseId">): void {
  try {
    const scope = currentPosStorageScope();
    const storageKey = posWorkspaceStorageKey(scope.tenantId, scope.userId);
    if (storageKey)
      window.localStorage.setItem(
        storageKey,
        salesWorkspaceKey(option.businessId, option.warehouseId),
      );
  } catch { /* IndexedDB remains the durable offline source. */ }
}
export function rememberedSalesWorkspaceKey(): string | null {
  try {
    const scope = currentPosStorageScope();
    const storageKey = posWorkspaceStorageKey(scope.tenantId, scope.userId);
    return storageKey ? window.localStorage.getItem(storageKey) : null;
  } catch {
    return null;
  }
}

export function forgetSalesWorkspace(): void {
  try {
    const scope = currentPosStorageScope();
    const storageKey = posWorkspaceStorageKey(scope.tenantId, scope.userId);
    if (storageKey) window.localStorage.removeItem(storageKey);
  } catch {
    // Storage is only a convenience; the server remains authoritative.
  }
}

export class OnlinePosClient implements PosClient {
  readonly mode = "online" as const;
  private readonly versions = new Map<string, number>();
  private activeDraftId: string | null = null;

  constructor(
    private readonly context: SalesWorkspaceContext,
    private readonly userId: string,
    private readonly userDisplayName: string,
    private readonly edgeSessionToken: string | null = null,
    private readonly preparedPrintBranding = false,
    private readonly tenantName: string | null = null,
  ) {}

  async configureCostCenter(costCenterId: string | null) {
    const selected = await request<SalesWorkspaceContext>("/api/commerce/v1/pos/workspace/select", {
      method:"POST", headers:{"X-Business-Id":this.context.businessId},
      body:JSON.stringify({businessId:this.context.businessId,warehouseId:this.context.warehouseId,costCenterId}),
    });
    this.context.costCenterId=selected.costCenterId??null;
    this.context.costCenterName=selected.costCenterName??null;
    rememberSalesCostCenter(this.context);
    return {costCenterId:this.context.costCenterId,costCenterName:this.context.costCenterName};
  }

  async openWorkSession() {
    const session = await openOnlineWorkSession(this.context.businessId, this.context.warehouseId, this.context.costCenterId);
    this.context.workSessionId = session.workSessionId;
    return session;
  }

  watchWarehousePolicy(onChanged: (allowsNegativeStock: boolean, mode?: string) => void,
    onCatalogChanged?: () => void, onOrderClaimReleased?: (claimId: string) => void) {
    let stopped = false;
    let connecting = false;
    let socket: WebSocket | null = null;
    let reconnectTimer: number | null = null;
    let failedAttempts = 0;
    let openedAt: number | null = null;
    const scheduleReconnect = () => {
      if (reconnectTimer !== null) return;
      const delay = realtimeReconnectDelay(failedAttempts);
      failedAttempts += 1;
      if (stopped || delay === null) return;
      reconnectTimer = window.setTimeout(() => {
        reconnectTimer = null;
        void connect();
      }, delay);
    };
    const refresh = async () => {
      const options = await request<SalesWorkspaceOption[]>(
        "/api/commerce/v1/pos/workspace/options");
      const current = options.find((option) =>
        option.businessId === this.context.businessId &&
        option.warehouseId === this.context.warehouseId);
      if (!stopped && current) {
        this.context.pointOfSaleMode = current.pointOfSaleMode;
        onChanged(current.warehouseAllowsNegativeStockSales, current.pointOfSaleMode);
      }
    };
    const scheduleNotification = (notify: () => void) => {
      const timer = window.setTimeout(notify, 50);
      return () => window.clearTimeout(timer);
    };
    const catalogNotifier = createPosStateInvalidationNotifier(() => onCatalogChanged?.(), scheduleNotification);
    const policyNotifier = createPosStateInvalidationNotifier(() => { void refresh(); }, scheduleNotification);
    const connect = async () => {
      if (stopped || connecting || socket) return;
      connecting = true;
      try {
        const negotiation = await request<{ clientAccessUri: string }>(
          `/api/commerce/v1/pos/workspace/synchronization/negotiate?businessId=${encodeURIComponent(this.context.businessId)}`,
          { method: "POST" });
        if (stopped) return;
        const current = new WebSocket(
          negotiation.clientAccessUri, "json.webpubsub.azure.v1");
        socket = current;
        current.addEventListener("open", () => {
          if (!stopped && socket === current) openedAt = Date.now();
        });
        current.addEventListener("message", (event: MessageEvent<string>) => {
          const notice = workspaceSynchronizationMessage(event.data);
          if (notice?.stream === "Configuration") policyNotifier.notify();
          else if (notice?.stream === "Catalog") catalogNotifier.notify();
          else if (notice?.stream === "OrderClaims" && notice.orderClaimId)
            onOrderClaimReleased?.(notice.orderClaimId);
        });
        current.addEventListener("close", () => {
          if (stopped || socket !== current) return;
          socket = null;
          if (wasRealtimeConnectionStable(openedAt, Date.now())) failedAttempts = 0;
          openedAt = null;
          scheduleReconnect();
        });
      } catch (caught) {
        socket?.close();
        socket = null;
        const status = caught instanceof PosEdgeError ? caught.status : undefined;
        if (!stopped && shouldReconnectWorkspacePolicy(status))
          scheduleReconnect();
      } finally {
        connecting = false;
      }
    };
    const restartConnection = () => {
      if (document.visibilityState !== "visible" || socket) return;
      failedAttempts = 0;
      void connect();
    };
    window.addEventListener("online", restartConnection);
    document.addEventListener("visibilitychange", restartConnection);
    void connect();
    return () => {
      stopped = true;
      policyNotifier.dispose();
      catalogNotifier.dispose();
      window.removeEventListener("online", restartConnection);
      document.removeEventListener("visibilitychange", restartConnection);
      if (reconnectTimer !== null) window.clearTimeout(reconnectTimer);
      socket?.close();
    };
  }

  private localEdge() {
    if (!this.edgeSessionToken)
      throw new PosEdgeError("Esta operación requiere configurar este equipo como caja Auraly.", 409);
    return new PosEdgeClient(this.edgeSessionToken, readEdgeUserSession(), {
      tenantId: getSelectedTenantId(),
      businessId: this.context.businessId,
      workSessionId: this.context.workSessionId ?? null,
    });
  }

  private async printDirect(
    receipts: PosPrintableReceipt[],
    openDrawer = false,
    workflow: "pos" | "order-tickets" = "pos",
    browserPreview: Window | null = null,
    requestedFormat?: PosPrintTemplateFormat,
  ) {
    if (this.edgeSessionToken) {
      const edge = this.localEdge();
      const branding = this.preparedPrintBranding
        ? null : tenantsApi.readyLocalPrintBranding();
      for (const receipt of receipts) {
        await edge.printReceipt({
          ...receipt,
          businessName: this.context.businessName,
          warehouseName: this.context.warehouseName,
          companyName: resolveReceiptCompanyName(
            branding, receipt.companyName, this.tenantName, this.context.businessName),
          companyLogoSource: localPrintLogoSource(
            branding, this.preparedPrintBranding),
        }, branding ? { ...branding, logoUrl: null } : null, workflow, requestedFormat);
      }
      if (openDrawer) await edge.openCashDrawer();
      return;
    }
    const configuration = loadBrowserPrinterConfiguration();
    const format = requestedFormat ?? (workflow === "order-tickets"
      ? configuration.orderOutputFormat ?? "HalfLetter"
      : configuration.posOutputFormat ?? "Receipt");
    const acknowledgements = receipts.flatMap((receipt) =>
      receipt.creditAcknowledgement ? [receipt.creditAcknowledgement] : []);
    const invoicePrintCompleted = acknowledgements.length > 0
      ? waitForBrowserPrint(browserPreview)
      : null;
    if (format !== "Receipt")
      await renderReceiptsHalfLetter(browserPreview, receipts, this.printContext(), format);
    else
      await renderReceiptsReceipt(browserPreview, receipts, this.printContext(),
        workflow === "order-tickets"
          ? configuration.orderReceiptPaperWidthMillimeters ?? 80
          : configuration.receiptPaperWidthMillimeters);
    if (invoicePrintCompleted) await invoicePrintCompleted;
    if (acknowledgements.length > 0 && workflow === "pos") {
      const rendered = await request<{ htmlDocuments: string[] }>(
        "/api/commerce/v1/pos/drafts/sales/credit-acknowledgement/render",
        this.post({
          acknowledgements: acknowledgements.map((value) => ({
            ...value,
            companyName: value.companyName ?? receipts[0]?.companyName ?? null,
            companyLogoSource: value.companyLogoSource ?? receipts[0]?.companyLogoSource ?? null,
            businessName: value.businessName ?? this.context.businessName,
            warehouseName: value.warehouseName ?? this.context.warehouseName,
          })),
          format,
          receiptPaperWidthMillimeters: configuration.receiptPaperWidthMillimeters,
        }),
      );
      for (let index = 0; index < rendered.htmlDocuments.length; index += 1) {
        const preview = openHalfLetterPrintPreview();
        renderServerPrintDocument(preview, rendered.htmlDocuments[index]);
        const completed = index < rendered.htmlDocuments.length - 1
          ? waitForBrowserPrint(preview)
          : null;
        if (completed) await completed;
      }
    }
  }

  printRestaurantReceipt(
    receipt: PosPrintableReceipt,
    format: PosPrintTemplateFormat | "none" | null,
    browserPreview: Window | null,
  ): Promise<void> {
    if (format === "none") return Promise.resolve();
    return this.printDirect([receipt], false, "pos", browserPreview,
      format ?? undefined);
  }

  async health() {
    await request<{ status: string }>("/api/health");
    const local = await (
      this.edgeSessionToken
        ? this.localEdge().health().catch(() => null)
        : Promise.resolve(null)
    );
    return {
      status: "ok",
      sellerSelectionAvailable: true,
      orderHeaderAvailable: true,
      serverConnected: true,
      pushConnected: true,
      deviceSeriesCode: "00",
      costCenterId:this.context.costCenterId??null, costCenterName:this.context.costCenterName??null,
      businessId: this.context.businessId,
      warehouseId: this.context.warehouseId,
      pointOfSaleMode: this.context.pointOfSaleMode ?? "DirectSale",
      timeZone: this.context.timeZone,
      businessName: this.context.businessName,
      warehouseName: this.context.warehouseName,
      warehouseAllowsNegativeStockSales: this.context.warehouseAllowsNegativeStockSales,
      userDisplayName: this.userDisplayName,
      userId: this.userId,
      workSessionId: this.context.workSessionId,
      deviceId: local?.deviceId ?? null,
      fiscalReady: this.context.fiscalReadyForOnlineSales,
      fiscalWarnings: this.context.fiscalWarningMessages,
      dianQuotaAvailable: this.context.hasDianDocumentQuota,
      identityReady: true,
      catalogStatus: "Ready",
      synchronizationInProgress: false,
      lastSynchronizationAt: null,
      lastSynchronizationFailed: false,
      pendingSynchronizationCount: 0,
      oldestPendingSynchronizationAt: null,
      lastSynchronizationError: null,
      catalogUpdatedAt: null,
    };
  }
  async synchronizeNow() {
    // Online mode reads authoritative server data and has no local catalog to synchronize.
  }
  synchronizationEvents(take = 100) {
    void take;
    // Online sales use authoritative server data and do not run the local
    // synchronization pipeline. Edge events become available after entering
    // the enrolled/offline workspace with its locally authenticated user.
    return Promise.resolve([]);
  }
  referenceOptions(catalogCode: string) {
    return referenceOptionsApi.list(catalogCode);
  }
  settlementConfiguration() {
    return request<PosSettlementConfiguration>("/api/commerce/v1/pos/settlement-configuration");
  }

  paymentMethods(query: PaymentMethodQuery) { return paymentMethodsApi.list(query); }
  openCashDrawer() {
    return this.localEdge().openCashDrawer();
  }
  cashMovementReasons(direction: PosCashMovementDirection) {
    return request<PosCashMovementReason[]>(
      "/api/commerce/v1/work-sessions/cash-reasons?businessId=" +
      this.context.businessId + "&direction=" + direction,
    );
  }

  confirmCashMovement(input: PosCashMovementInput) {
    return request<PosCashMovementAcceptance>(
      "/api/commerce/v1/work-sessions/" +
      this.context.workSessionId + "/cash-movements",
      {
        method: "POST",
        headers: { "Idempotency-Key": input.documentId },
        body: JSON.stringify({
          ...input,
          businessId: this.context.businessId,
          workSessionId: this.context.workSessionId,
        }),
      },
    );
  }
  async printCashMovement(ticket: PosCashMovementTicket, format?: PosPrintTemplateFormat) {
    if (this.edgeSessionToken) return this.localEdge().printCashMovement(ticket, format);
    const branding = tenantsApi.readyPrintBranding();
    return printCashMovementTicket(cashMovementTicketHtml(
      ticket,
      resolveReceiptCompanyName(branding, null, this.tenantName, this.context.businessName),
      this.context.businessName,
      this.context.warehouseName,
      format ?? loadBrowserPrinterConfiguration().posOutputFormat,
    ));
  }

  async printPortfolioPayment(receipt: PortfolioPaymentReceipt, format?: PosPrintTemplateFormat) {
    const branding = this.preparedPrintBranding
      ? null : tenantsApi.readyLocalPrintBranding();
    return this.localEdge().printPortfolioPayment({
      ...receipt,
      companyLogoSource: localPrintLogoSource(
        branding, this.preparedPrintBranding),
    }, format);
  }
  async printCashDenominationCount(ticket: import("./pos-edge-client").PosCashDenominationCount) {
    if (this.edgeSessionToken) return this.localEdge().printCashDenominationCount(ticket);
    return printCashDenominationCount(cashDenominationCountHtml(ticket));
  }


  catalogCategories() {
    return request<import("./pos-edge-client").PosCatalogCategory[]>("/api/commerce/v1/pos/catalog/categories");
  }

  browseProducts(search: string, skip: number, customerId: string | null, categoryId: string | null, familyProductId: string | null, signal?: AbortSignal) {
    return request<PosCatalogSearchPage>("/api/commerce/v1/pos/catalog/products/search", {
      ...this.post({ context: this.scope(), search, skip, take: 50, customerId, categoryId, familyProductId }), signal,
    });
  }

  async searchProducts(search = "", skip = 0, take = 50, customerId: string | null = null, publicPriceOnly = false) {
    const page = await request<OnlineProductPage>(
      "/api/commerce/v1/pos/drafts/products/search",
      this.post({ context: this.scope(), search, skip, take, customerId, publicPriceOnly }),
    );
    return page satisfies PosCatalogSearchPage;
  }

  productWarehouseAvailability(productId: string, signal?: AbortSignal) {
    return request<PosProductWarehouseAvailability[]>(
      `/api/commerce/v1/pos/catalog/products/${productId}/warehouse-availability`,
      { signal },
    );
  }

  async searchCustomers(search = "", skip = 0, take = 50) {
    const page = await request<OnlineCustomerPage>(
      "/api/commerce/v1/pos/drafts/customers/search",
      this.post({ context: this.scope(), search, skip, take }),
    );
    return {
      ...page,
      items: page.items.map(mapCustomer),
    } satisfies PosCustomerSearchPage;
  }

  async customerCountries() {
    return request<PosCountry[]>("/api/commerce/v1/masters/geography/countries");
  }

  async customerDivisions(countryId: string) {
    return request<PosAdministrativeDivision[]>(`/api/commerce/v1/masters/geography/countries/${countryId}/divisions`);
  }

  async customerCities(divisionId: string) {
    return request<PosCity[]>(`/api/commerce/v1/masters/geography/divisions/${divisionId}/cities`);
  }

  async createCustomer(input: PosCreateCustomerInput) {
    const created = await request<{
      customerId: string; identification: string; displayName: string;
      priceChannelId: string | null; requiresElectronicInvoice: boolean; isActive: boolean;
      sites: Array<{ partySiteId: string; name: string; addressLine: string; isPrimary: boolean }>;
    }>("/api/commerce/v1/customers", this.post({
      operationId: crypto.randomUUID(),
      businessId: this.context.businessId,
      party: {
        partyType: input.partyType,
        identificationCountryId: input.identificationCountryId,
        identificationTypeCode: input.identificationTypeCode,
        identification: input.identification,
        verificationDigit: input.verificationDigit,
        displayName: input.displayName,
        legalName: input.legalName,
        firstName: input.firstName,
        lastName: input.lastName,
        email: input.email,
        phone: input.phone,
      },
      primarySite: input.primarySite,
      pricing: null,
    }));
    const primarySite = created.sites.find((site) => site.isPrimary);
    if (!primarySite) {
      throw new Error("El cliente fue creado sin una sede operativa.");
    }
    return {
      customerId: created.customerId,
      identification: created.identification,
      name: created.displayName,
      partySiteId: primarySite.partySiteId,
      siteName: primarySite.name,
      siteAddress: primarySite.addressLine,
      priceChannelId: created.priceChannelId,
      requiresElectronicInvoice: created.requiresElectronicInvoice,
      isActive: created.isActive,
    } satisfies PosCustomer;
  }
  async customer(customerId: string, partySiteId: string | null = null) {
    const customer = await request<OnlineCustomerPage["items"][number]>(
      "/api/commerce/v1/pos/drafts/customers/get",
      this.post({ context: this.scope(), customerId, partySiteId }),
    );
    return mapCustomer(customer);
  }

  createApproval(input: PosApprovalCreateInput): Promise<PosApprovalSummary> {
    return request<PosApprovalSummary>(
      "/api/commerce/v1/pos/approvals/",
      { method: "POST", body: JSON.stringify(input) },
    );
  }

  async activeDraft() {
    const draft = await request<OnlineDraft>(
      "/api/commerce/v1/pos/drafts/active",
      this.post({ context: this.scope() }),
    );
    return this.mapDraft(draft);
  }

  async nextNumbers(_documentType?: PosSaleDocumentType): Promise<PosNextNumbers | null> {
    void _documentType;
    return null;
  }

  async capture(value: string, _customerId: string | null, quantity?: number) {
    void _customerId;
    return this.addProduct(value, quantity);
  }

  async captureSelectedProduct(
    product: PosCatalogProduct,
    _customerId: string | null,
    quantity?: number,
  ) {
    void _customerId;
    return this.addProduct(product.productId, quantity);
  }

  private async addProduct(selector: string, quantity = 1) {
    const draft = await this.ensureActive();
    try {
      const updated = await request<OnlineDraft>(
        `/api/commerce/v1/pos/drafts/${draft.draftId.value}/items`,
        this.mutation({
          selector,
          quantity,
          expectedVersion: this.version(draft.draftId.value),
        }),
      );
      return {
        status: "Added",
        draft: this.mapDraft(updated),
      } satisfies PosCaptureResult;
    } catch (error) {
      if (
        error instanceof PosEdgeError &&
        error.status === 400 &&
        error.message.toLocaleLowerCase("es").includes("no se encontr")
      )
        return { status: "NotFound", draft } satisfies PosCaptureResult;
      const available = error instanceof PosEdgeError && error.status === 400
        ? inventoryAvailableFromProblem(error.message)
        : null;
      if (available !== null)
        return {
          status: "InsufficientInventory",
          draft,
          availability: {
            requestedQuantity: quantity,
            availableQuantity: available,
            isAvailable: false,
          },
        } satisfies PosCaptureResult;
      throw error;
    }
  }

  async changeQuantity(draftId: string, lineId: string, quantity: number) {
    const current = await this.ensureActive();
    try {
      const updated = await request<OnlineDraft>(
        `/api/commerce/v1/pos/drafts/${draftId}/lines/${lineId}/quantity`,
        this.mutation(
          { quantity, expectedVersion: this.version(draftId) },
          "PUT",
        ),
      );
      return {
        status: "Added",
        draft: this.mapDraft(updated),
      } satisfies PosCaptureResult;
    } catch (error) {
      const available = error instanceof PosEdgeError && error.status === 400
        ? inventoryAvailableFromProblem(error.message)
        : null;
      if (available !== null)
        return {
          status: "InsufficientInventory",
          draft: current,
          availability: { requestedQuantity: quantity, availableQuantity: available, isAvailable: false },
        } satisfies PosCaptureResult;
      throw error;
    }
  }

  async setDiscount(draftId: string, lineId: string, discount: number, authorization?: PosSensitiveAuthorization) {
    return this.mapDraft(
      await request<OnlineDraft>(
        `/api/commerce/v1/pos/drafts/${draftId}/lines/${lineId}/discount`,
        this.mutation(
          { discount, expectedVersion: this.version(draftId) },
          "PUT",
          authorization?.operationId,
          authorization?.approvalRequestId,
        ),
      ),
    );
  }

  async searchSellers(search = "", skip = 0, take = 20) {
    const { partiesApi } = await import("@/services/api/parties");
    const page = await partiesApi.roleOptions({ role:"Seller", search, page:Math.floor(skip/take)+1, pageSize:take });
    return { items:page.items.map(row=>({ sellerId:row.roleId, partyId:row.partyId, code:"", name:row.displayName,
      identification:row.identification, isActive:true })), hasMore:page.page<page.totalPages,
      nextOffset:page.page<page.totalPages ? skip+take : null };
  }

  searchPriceChannels(draftId:string, search:string, skip:number, take:number) {
    const query = new URLSearchParams({ search, skip:String(skip), take:String(take) });
    return request<{priceChannelId:string;name:string}[]>(`/api/commerce/v1/pos/drafts/${draftId}/price-channels?${query}`);
  }

  async selectPriceChannel(draftId:string,priceChannelId:string|null) {
    return this.mapDraft(await request<OnlineDraft>(`/api/commerce/v1/pos/drafts/${draftId}/price-channel`,
      this.mutation({priceChannelId,expectedVersion:this.version(draftId)},"PUT")));
  }

  async setOrderObservation(draftId:string,observation:string|null) {
    return this.mapDraft(await request<OnlineDraft>(`/api/commerce/v1/pos/drafts/${draftId}/observation`,
      this.mutation({observation,expectedVersion:this.version(draftId)},"PUT")));
  }

  async selectSeller(draftId: string, sellerId: string | null) {
    return this.mapDraft(await request<OnlineDraft>(`/api/commerce/v1/pos/drafts/${draftId}/seller`,
      this.mutation({sellerId, expectedVersion:this.version(draftId)}, "PUT")));
  }

  async selectCustomer(draftId: string, customerId: string | null, partySiteId: string | null = null) {
    const selection = await request<OnlineCustomerSelection>(
      `/api/commerce/v1/pos/drafts/${draftId}/customer`,
      this.mutation(
        { customerId, partySiteId, expectedVersion: this.version(draftId) },
        "PUT",
      ),
    );
    return {
      draft: this.mapDraft(selection.draft),
      customer: selection.customer ? mapCustomer(selection.customer) : null,
    } satisfies PosCustomerSelection;
  }

  invoiceCharges(page = 1) {
    return request<InvoiceChargePage>(`/api/commerce/v1/pos/invoice-charges?page=${page}`);
  }

  async saveCharge(draftId: string, input: AddInvoiceCharge) {
    return this.mapDraft(await request<OnlineDraft>(
      `/api/commerce/v1/pos/drafts/${draftId}/charges/${input.appliedChargeId}`,
      this.mutation({ ...input, expectedVersion: this.version(draftId) }, "PUT")));
  }

  async removeCharge(draftId: string, appliedChargeId: string) {
    return this.mapDraft(await request<OnlineDraft>(
      `/api/commerce/v1/pos/drafts/${draftId}/charges/${appliedChargeId}/remove`,
      this.mutation({ expectedVersion: this.version(draftId) }, "POST")));
  }

  async removeLine(draftId: string, lineId: string, authorization?: PosSensitiveAuthorization) {
    return this.mapDraft(
      await request<OnlineDraft>(
        `/api/commerce/v1/pos/drafts/${draftId}/lines/${lineId}/remove`,
        this.mutation(
          { expectedVersion: this.version(draftId) },
          "POST",
          authorization?.operationId,
          authorization?.approvalRequestId,
        ),
      ),
    );
  }

  async discardUnpricedGenericLine(draftId: string, lineId: string) {
    return this.mapDraft(
      await request<OnlineDraft>(
        `/api/commerce/v1/pos/drafts/${draftId}/lines/${lineId}/discard-unpriced-generic`,
        this.mutation(
          { expectedVersion: this.version(draftId) },
          "POST",
        ),
      ),
    );
  }

  async cancelDraft(draftId: string, authorization?: PosSensitiveAuthorization) {
    return this.mapDraft(
      await request<OnlineDraft>(
        `/api/commerce/v1/pos/drafts/${draftId}/reset`,
        this.mutation(
          { expectedVersion: this.version(draftId) },
          "POST",
          authorization?.operationId,
          authorization?.approvalRequestId,
        ),
      ),
    );
  }

  async saveTemporary(
    draftId: string,
    name: string,
    reference: string,
    observation: string,
  ) {
    return this.mapDraft(
      await request<OnlineDraft>(
        `/api/commerce/v1/pos/drafts/${draftId}/pause`,
        this.mutation({
          name,
          reference: reference || null,
          observation: observation || null,
          expectedVersion: this.version(draftId),
        }),
      ),
    );
  }

  async temporaries(search = "") {
    const drafts = await request<OnlineDraft[]>(
      "/api/commerce/v1/pos/drafts/temporaries/search",
      this.post({ context: this.scope(), search, skip: 0, take: 100 }),
    );
    return drafts.map((draft) => this.mapDraft(draft));
  }

  async deleteTemporary(draftId: string, authorization?: PosSensitiveAuthorization) {
    const active = await this.ensureActive();
    await request<OnlineDraft>(
      `/api/commerce/v1/pos/drafts/temporaries/${draftId}/remove`,
      this.mutation(
        { expectedVersion: this.version(draftId) },
        "POST",
        authorization?.operationId,
        authorization?.approvalRequestId,
      ),
    );
    this.versions.delete(draftId);
    this.activeDraftId = active.draftId.value;
  }

  async recoverTemporary(draftId: string) {
    const active = await this.ensureActive();
    return this.mapDraft(
      await request<OnlineDraft>(
        `/api/commerce/v1/pos/drafts/temporaries/${draftId}/recover`,
        this.mutation({
          expectedTemporaryVersion: this.version(draftId),
          expectedActiveVersion: this.version(active.draftId.value),
        }),
      ),
    );
  }

  async completeSale(
    draftId: string,
    _customerIdentification: string | null,
    payments: PosPaymentInput[],
    documentType: PosSaleDocumentType,
    credit: PosCreditTerms | null = null,
    authorization?: PosSensitiveAuthorization,
    printChoice: PosPrintTemplateFormat | "none" | null = null,
    withholdingAdjustments?: WithholdingAdjustment[],
  ) {
    const printRoute = resolvePosReceiptPrintRoute(this.edgeSessionToken);
    const browserPreview = printChoice !== "none" && printRoute === "browser" ? openHalfLetterPrintPreview() : null;
    try {
      const mutation = this.mutation({
        expectedVersion: this.version(draftId),
        payments, credit, documentType, withholdingAdjustments, ...(this.context.costCenterId ? { costCenterId: this.context.costCenterId } : {}),
      }, "POST", `online-sale-${draftId}`, authorization?.approvalRequestId);
      mutation.headers = {
        ...mutation.headers,
        ...(authorization?.operationId
          ? { "X-Auraly-Operation-Id": authorization.operationId }
          : {}),
      };
      const result = await request<OnlineCheckoutResponse>(
        `/api/commerce/v1/pos/drafts/${draftId}/complete`,
        mutation,
      );
      const nextDraft = this.mapDraft(result.nextDraft);
      const printEffect = resolveSalePrintEffect(result.isDuplicate);
      if (!printEffect.dispatchCopy) closePrintPreview(browserPreview);
      const printCompletion = printChoice !== "none" && printEffect.dispatchCopy
        ? new Promise<void>((resolve, reject) => {
            window.setTimeout(() => {
              void this.printDirect(
                [result.receipt],
                printEffect.openCashDrawer,
                "pos",
                browserPreview,
                printChoice ?? undefined,
              ).then(resolve, reject);
            }, 0);
          })
        : undefined;
      return {
        issuedSale: {
          documentId: { value: result.receipt.documentId },
          documentNumber: result.receipt.documentNumber,
          fiscalNumber: result.receipt.fiscalNumber,
          cufe: result.receipt.cufe,
          qrPayload: result.receipt.qrPayload,
          total: result.receipt.payableAmount,
          outboxMessageId: "",
          wasAlreadyIssued: result.isDuplicate,
        },
        nextDraft,
        nextDocumentNumber: null,
        nextFiscalNumber: null,
        receipt: result.receipt,
        printPreviewOpened: printChoice !== "none" && printEffect.dispatchCopy && printRoute === "browser",
        printedDirectly: printChoice !== "none" && printEffect.dispatchCopy && printRoute === "installed-app",
        printCompletion,
      } satisfies PosCompleteSaleResult;
    } catch (error) {
      closePrintPreview(browserPreview);
      throw error;
    }
  }

  async searchIssuedSales(search = "", skip = 0, take = 50) {
    const page = await request<ServerIssuedSalePage>(
      "/api/commerce/v1/pos/drafts/sales/search",
      this.post({ context: this.scope(), search, skip, take }),
    );
    return mapServerIssuedSalesPage(page);
  }

  searchServerIssuedSales(
    context: PosServerHistoryScope,
    filters: PosIssuedSaleFilters,
    skip = 0,
    take = 20,
  ) {
    return searchServerIssuedSales(context, filters, skip, take);
  }

  async searchServerHistoryRoleOptions(_context:PosServerHistoryScope,role:"Seller"|"User",search:string,page:number,pageSize:number) {
    const {partiesApi}=await import("@/services/api/parties");
    return partiesApi.roleOptions({role,search,page,pageSize,includeInactive:true});
  }

  searchServerHistoryCustomers(
    context: PosServerHistoryScope,
    search: string,
    skip = 0,
    take = 10,
  ) {
    return searchServerHistoryCustomers(context, search, skip, take);
  }

  searchServerHistoryProducts(
    context: PosServerHistoryScope,
    search: string,
    skip = 0,
    take = 10,
  ) {
    return searchServerHistoryProducts(context, search, skip, take);
  }

  loadServerIssuedSaleReceipt(
    context: PosServerHistoryScope,
    documentId: string,
  ) {
    return loadServerIssuedSaleReceipt(context, documentId);
  }

  recordServerIssuedSaleReprint(
    context: PosServerHistoryScope,
    documentId: string,
  ) {
    return recordServerIssuedSaleReprint(context, documentId);
  }

  searchServerReturnableSales(
    context: PosSalesReturnContext,
    query: PosSalesReturnQuery,
  ) {
    return salesReturnsApi.listSales({ ...query, businessId: context.businessId });
  }

  loadServerReturnableSale(context: PosSalesReturnContext, documentId: string) {
    return salesReturnsApi.getSale(documentId, context.businessId);
  }

  searchServerSalesReturns(context: PosSalesReturnContext, query: import("@/services/api/sales-returns").SalesReturnHistoryQuery) {
    return salesReturnsApi.listReturns({ ...query, businessId: context.businessId });
  }
  loadServerSalesReturn(context: PosSalesReturnContext, returnId: string) {
    return salesReturnsApi.getReturn(returnId, context.businessId);
  }
  async searchServerReturnCustomers(context: PosSalesReturnContext, search: string, page: number, pageSize: number) {
    const { partiesApi } = await import("@/services/api/parties");
    return partiesApi.roleOptions({ role: "Customer", search, page, pageSize });
  }

  async loadServerSalesReturnBootstrap(): Promise<PosSalesReturnBootstrap> {
    const [reasons, resolutionMethods, scopes, settlementConfiguration] =
      await Promise.all([
        inventoryApi.businessReasons("SalesReturn"),
        referenceOptionsApi.list("sales-return-resolution-method"),
        referenceOptionsApi.list("sales-return-scope"),
        salesReturnsApi.settlementConfiguration(),
      ]);
    return { reasons, resolutionMethods, scopes, settlementConfiguration };
  }

  confirmServerSalesReturn(request: ConfirmSalesReturnRequest) {
    return salesReturnsApi.confirm(request);
  }

  async reprint(documentId: string) {
    const browserPreview = this.edgeSessionToken ? null : openHalfLetterPrintPreview();
    try {
      const receipt = await request<PosPrintableReceipt>(
        `/api/commerce/v1/pos/drafts/sales/${documentId}/receipt`,
        this.post(this.scope()),
      );
      await this.printDirect([receipt], false, "pos", browserPreview);
    } catch (error) {
      closePrintPreview(browserPreview);
      throw error;
    }
  }

  async printHistoricalReceipt(receipt: PosPrintableReceipt) {
    const browserPreview = this.edgeSessionToken ? null : openHalfLetterPrintPreview();
    try {
      await this.printDirect([receipt], false, "pos", browserPreview);
    } catch (error) {
      closePrintPreview(browserPreview);
      throw error;
    }
  }

  readScaleWeight() {
    return this.localEdge().readScaleWeight();
  }

  printerConfiguration() {
    return this.localEdge().printerConfiguration();
  }

  savePrinterConfiguration(configuration: PosPrinterConfiguration) {
    return this.localEdge().savePrinterConfiguration(configuration);
  }

  restaurantCommandPrinterProfiles() {
    return this.localEdge().restaurantCommandPrinterProfiles();
  }

  saveRestaurantCommandPrinterProfile(profile: RestaurantCommandPrinterProfile) {
    return this.localEdge().saveRestaurantCommandPrinterProfile(profile);
  }

  deleteRestaurantCommandPrinterProfile(key: string) {
    return this.localEdge().deleteRestaurantCommandPrinterProfile(key);
  }

  async previewWorkSessionClosure(
    draftId: string,
    authorization?: PosSensitiveAuthorization,
  ): Promise<PosAuthorizedClosurePreview> {
    const requestDefinition = workSessionClosurePreviewRequest(
      this.context.workSessionId,
      draftId,
      authorization?.approvalRequestId,
      authorization?.operationId,
    );
    const preview = await request<PosAuthorizedClosurePreview["preview"]>(
      requestDefinition.path,
      requestDefinition.init,
    );
    return {
      authorizationToken: authorization?.operationId ?? crypto.randomUUID(),
      preview,
    };
  }

  validateDraftInventory(draftId: string) {
    return request<import("./pos-edge-client").PosInventoryValidation>(
      `/api/commerce/v1/pos/drafts/${draftId}/inventory-validation`,
    );
  }

  async printerConfigurationForSale() {
    if (this.edgeSessionToken) {
      const view = await this.localEdge().printerConfiguration();
      return { configuration: view.configuration, direct: true };
    }
    return { configuration: loadBrowserPrinterConfiguration(), direct: false };
  }

  async customerWithholdings(customerId: string) {
    return (await taxationApi.getProfile(customerId))?.withholdings ?? [];
  }

  listSaleWithholdings() {
    return request<ManualRule[]>("/api/commerce/v1/taxation/withholding-rules?includeInactive=false");
  }

  previewSettlement(draftId: string) {
    return request<import("./pos-edge-client").PosSaleSettlement>(
      `/api/commerce/v1/pos/drafts/${draftId}/settlement`,
    );
  }

  async updateLines(draftId: string, lines: PosDraftLineUpdate[], includesProratedDiscount = false) {
    return this.mapDraft(
      await request<OnlineDraft>(
        `/api/commerce/v1/pos/drafts/${draftId}/lines`,
        this.mutation(
          { lines, expectedVersion: this.version(draftId), includesProratedDiscount },
          "PUT",
        ),
      ),
    );
  }

  approval(approvalRequestId: string): Promise<PosApprovalSummary> {
    return request<PosApprovalSummary>(
      `/api/commerce/v1/pos/approvals/${encodeURIComponent(approvalRequestId)}`,
    );
  }

  async closeWorkSession(input: PosCloseWorkSessionInput): Promise<PosWorkSessionClosure> {
    const requestDefinition = workSessionCloseRequest(
      this.context.workSessionId, input.operationId, input.draftId,
      input.authorization?.approvalRequestId, input.countedCash,
      input.paymentCounts, input.note);
    const closure = await request<PosWorkSessionClosure>(requestDefinition.path, requestDefinition.init);
    const branding = this.preparedPrintBranding ? null : tenantsApi.readyPrintBranding();
    const printableClosure = {
      ...closure,
      companyName: resolveReceiptCompanyName(
        branding, null, this.tenantName, closure.businessName),
      logoUrl: this.edgeSessionToken ? null : branding?.logoUrl ?? null,
    };
    if (this.edgeSessionToken) {
      try {
        await this.localEdge().printWorkSessionClosure(printableClosure);
      } catch {
        const receiptRequest = workSessionClosureReceiptRequest(
          closure.workSessionId, printableClosure.companyName, printableClosure.logoUrl);
        const receipt = await request<{ html: string }>(receiptRequest.path, receiptRequest.init);
        await printWorkSessionClosure(receipt.html).catch(() => undefined);
      }
    } else {
      const receiptRequest = workSessionClosureReceiptRequest(
        closure.workSessionId, printableClosure.companyName, printableClosure.logoUrl);
      const receipt = await request<{ html: string }>(receiptRequest.path, receiptRequest.init);
      await printWorkSessionClosure(receipt.html).catch(() => undefined);
    }
    return closure;
  }


  orders(filters: CommerceOrderFilters) {
    return loadCommerceOrders(filters);
  }

  order(orderId: string) {
    return loadCommerceOrder(orderId);
  }

  async recoverOrder(orderId: string) {
    const draft = await this.ensureActive();
    await recoverCommerceOrder(orderId, {
      workSessionId: this.context.workSessionId,
      userId: this.userId,
      draftId: draft.draftId.value,
      expectedDraftVersion: this.version(draft.draftId.value),
    });
    return this.activeDraft();
  }

  releaseRecoveredOrder(orderId: string) {
    return releaseCommerceOrderClaim(
      orderId,
      this.context.workSessionId,
      this.userId,
    );
  }

  async saveOrder(
    draft: PosDraft,
    completeDraft?: (order: SellerOrderResult) => Promise<PosDraft>,
  ): Promise<{
    order: SellerOrderResult;
    nextDraft: PosDraft;
  }> {
    const idempotencyKey = completeDraft
      ? `pos-order-${draft.draftId.value}-online-commit`
      : `pos-order-${draft.draftId.value}-${this.version(draft.draftId.value)}`;
    const order = await savePosDraftAsOrder(this.context, draft, idempotencyKey);

    try {
      const nextDraft = completeDraft
        ? await completeDraft(order)
        : this.mapDraft(
            await request<OnlineDraft>(
              `/api/commerce/v1/pos/drafts/${draft.draftId.value}/complete-order`,
              this.mutation(
                { orderId: order.orderId, expectedVersion: this.version(draft.draftId.value) },
                "POST",
              ),
            ),
          );
      return { order, nextDraft };
    } catch (cleanupError) {
      if (draft.sourceOrderId)
        await this.releaseRecoveredOrder(draft.sourceOrderId).catch(() => undefined);
      throw new Error(
        `El pedido ${order.orderNumber} se guardó, pero no fue posible limpiar la venta activa: ${
          cleanupError instanceof Error ? cleanupError.message : "error desconocido"
        }`,
      );
    }
  }

  async invoiceOrders(
    orderIds: string[],
    paymentMethodCode: string,
    documentType: "SalesInvoice" | "SalesReceipt",
    paymentReference?: string | null,
    bankAccountId?: string | null,
    paymentNotes?: string | null,
    printAfterInvoice = true,
    idempotencyKey = crypto.randomUUID(),
    onProgress?: (progress: OrderInvoiceSequenceProgress) => void,
    includeCreditAcknowledgement = false,
    charges?: OrderInvoiceChargeSelection[] | null,
    paymentForm?: PaymentMethod,
    paymentDetails?: OrderInvoicePaymentDetails,
  ): Promise<InvoiceOrdersResponse> {
    const printRoute = printAfterInvoice
      ? resolvePosOrderPrintRoute(this.edgeSessionToken)
      : null;
    const browserPreview = printRoute === "browser"
      ? openHalfLetterPrintPreview()
      : null;
    const installedPrinter = printRoute === "installed-app"
      ? this.localEdge()
      : null;
    const invoiceRequest = (requestedOrderIds: string[]) => ({
      workSessionId: this.context.workSessionId,
      warehouseId: this.context.warehouseId,
      ...(this.context.costCenterId ? { costCenterId: this.context.costCenterId } : {}),
      userId: this.userId,
      orderIds: requestedOrderIds,
      paymentMethodCode,
      cardFranchiseCode: paymentDetails?.cardFranchiseCode, approvalNumber: paymentDetails?.approvalNumber,
      paymentMethodId: paymentForm?.paymentMethodId, paymentMethodVersion: paymentForm?.version,
      paymentFormCode: paymentForm?.code, paymentFormName: paymentForm?.name, accountId: paymentForm?.accountId,
      paymentReference: paymentReference ?? null,
      bankAccountId: bankAccountId ?? null,
      paymentNotes: paymentNotes ?? null,
      documentType,
      charges: charges ?? null,
    });
    if (paymentMethodCode === "Credit") {
      const creditValidationIssues = await validateCommerceOrderCredit(invoiceRequest(orderIds));
      if (creditValidationIssues.length > 0) {
        closePrintPreview(browserPreview);
        return {
          operationId: "00000000-0000-0000-0000-000000000000",
          status: "CreditRejected",
          requestedCount: orderIds.length,
          completedCount: 0,
          failedCount: 0,
          isReplay: false,
          results: [],
          printStatus: "NotRequired",
          printError: null,
          creditValidationIssues,
        };
      }
    }
    const branding = installedPrinter && !this.preparedPrintBranding
      ? tenantsApi.readyLocalPrintBranding()
      : null;
    const response = await invoiceOrdersInSequence(orderIds, idempotencyKey, {
      invoiceOne: (orderId, orderIdempotencyKey) => invoiceCommerceOrders(
        invoiceRequest([orderId]),
        orderIdempotencyKey,
      ),
      printOne: installedPrinter && printAfterInvoice
        ? async (receipts) => {
            for (const receipt of orderReceiptsForPrinting(
              receipts,
              includeCreditAcknowledgement,
            )) {
              await installedPrinter.printReceipt({
                ...receipt,
                businessName: this.context.businessName,
                warehouseName: this.context.warehouseName,
                companyName: resolveReceiptCompanyName(
                  branding, receipt.companyName, this.tenantName, this.context.businessName),
                companyLogoSource: localPrintLogoSource(
                  branding, this.preparedPrintBranding),
              }, branding ? { ...branding, logoUrl: null } : null, "pos");
            }
          }
        : undefined,
      onProgress,
    });
    if (response.creditValidationIssues?.length) {
      closePrintPreview(browserPreview);
      return response;
    }
    if (!printAfterInvoice) {
      response.printStatus = "NotRequired";
      return response;
    }
    const receipts = orderReceiptsForPrinting(
      orderReceiptsFromEmission(response.results),
      includeCreditAcknowledgement,
    );
    if (installedPrinter) {
      if (receipts.length > 0) {
        try {
          await installedPrinter.openCashDrawer();
        } catch (error) {
          const drawerError = error instanceof Error
            ? error.message
            : "No fue posible abrir el cajón.";
          response.printStatus = "Failed";
          response.printError = [response.printError, drawerError].filter(Boolean).join(" · ");
        }
      }
      return response;
    }
    response.printStatus = response.completedCount ? "Sent" : "NotRequired";
    const printing = new Promise<void>((resolve, reject) => {
      window.requestAnimationFrame(() => {
        window.requestAnimationFrame(() => {
          void this.printDirect(
            receipts, receipts.length > 0, "pos", browserPreview,
          ).then(resolve, reject);
        });
      });
    }).catch((error) => {
      closePrintPreview(browserPreview);
      console.error("Los pedidos se facturaron, pero no fue posible imprimir.", error);
    });
    void printing;
    return response;
  }

  async printOrders(orderIds: string[]): Promise<{ printedCount: number }> {
    const preview = this.edgeSessionToken ? null : openHalfLetterPrintPreview();
    try {
      if (this.edgeSessionToken) {
        const documents = await loadCommerceOrderPrintBatch(orderIds);
        const receipts = documents.map((order) => toPrintableOrder(order, this.context));
        await this.printDirect(receipts, false, "order-tickets");
        return { printedCount: receipts.length };
      }
      const configuration = loadBrowserPrinterConfiguration();
      const branding = tenantsApi.readyPrintBranding();
      const rendered = await request<{ html: string; printedCount: number }>(
        "/api/commerce/v1/orders/print-batch/render",
        this.post({
          orderIds,
          format: configuration.orderOutputFormat ?? "HalfLetter",
          paperWidthMillimeters: configuration.orderReceiptPaperWidthMillimeters ?? 80,
          companyName: resolveReceiptCompanyName(
            branding, null, this.tenantName, this.context.businessName),
          companyLogoSource: branding?.logoUrl ?? null,
          businessName: this.context.businessName,
        }),
      );
      renderServerPrintDocument(preview, rendered.html);
      return { printedCount: rendered.printedCount };
    } catch (error) {
      closePrintPreview(preview);
      throw error;
    }
  }
  private scope() {
    return {
      businessId: this.context.businessId,
      warehouseId: this.context.warehouseId,
      workSessionId: this.context.workSessionId,
    };
  }

  private printContext(): ReceiptRenderContext {
    return {
      ...this.scope(),
      businessName: this.context.businessName,
      warehouseName: this.context.warehouseName,
      tenantName: this.tenantName,
    };
  }

  private post(body: unknown): RequestInit {
    return { method: "POST", body: JSON.stringify(body) };
  }

  private mutation(
    body: unknown,
    method = "POST",
    idempotencyKey = crypto.randomUUID(),
    approvalRequestId?: string,
  ): RequestInit {
    return {
      method,
      body: JSON.stringify(body),
      headers: {
        "Idempotency-Key": idempotencyKey,
        ...(approvalRequestId
          ? { "X-Auraly-Approval-Id": approvalRequestId }
          : {}),
      },
    };
  }

  private async ensureActive() {
    if (!this.activeDraftId) return this.activeDraft();
    return {
      draftId: { value: this.activeDraftId },
    } as PosDraft;
  }

  private version(draftId: string) {
    const version = this.versions.get(draftId);
    if (version === undefined)
      throw new PosEdgeError(
        "La versión de la venta no está disponible. Recarga el módulo de facturación.",
        409,
      );
    return version;
  }

  private mapDraft(draft: OnlineDraft): PosDraft {
    this.versions.set(draft.draftId, draft.version);
    if (draft.status === "Active")
      this.activeDraftId = draft.draftId;
    return {
      draftId: { value: draft.draftId },
      customerId: draft.customerId,
      customerPartySiteId: draft.customerPartySiteId,
      sellerId: draft.sellerId,
      sellerName: draft.sellerName,
      selectedPriceChannelId: draft.selectedPriceChannelId,
      selectedPriceChannelName: draft.selectedPriceChannelName,
      status: draft.status,
      name: draft.name,
      reference: draft.reference,
      observation: draft.observation,
      lines: draft.lines.map(mapLine),
      charges: draft.charges ?? [],
      untaxedAmount: draft.untaxedAmount,
      taxAmount: draft.taxAmount,
      payableAmount: draft.payableAmount,
      sourceOrderId: draft.sourceOrderId,
      orderRecoveryClaimId: draft.orderRecoveryClaimId,
    };
  }

  private qrImageUrl(documentId: string) {
    const query = new URLSearchParams(this.scope());
    return `/api/commerce/v1/pos/drafts/sales/${documentId}/qr?${query}`;
  }
}

function mapLine(line: OnlineDraftLine): PosDraftLine {
  return {
    ...line,
    productId: { value: line.productId },
  };
}

function mapCustomer(
  customer: OnlineCustomerPage["items"][number],
): PosCustomer {
  return { ...customer, isActive: true };
}

export function salesWorkspaceKey(businessId: string, warehouseId: string) {
  return businessId + ":" + warehouseId;
}

async function request<T>(
  path: string,
  init: RequestInit = {},
): Promise<T> {
  const tenantId = getSelectedTenantId();
  const businessId =
    typeof window === "undefined"
      ? null
      : window.localStorage.getItem("selected_business_id");
  const response = await fetchWithSessionRetry(path, {
    ...init,
    cache: "no-store",
    credentials: "include",
    headers: {
      "Content-Type": "application/json",
      ...(tenantId ? { "X-Tenant-Id": tenantId } : {}),
      ...(businessId ? { "X-Business-Id": businessId } : {}),
      ...init.headers,
    },
  });
  if (!response.ok) {
    const raw = await response.text();
    let detail = raw || response.statusText;
    try {
      const problem = JSON.parse(raw) as {
        detail?: string;
        message?: string;
        title?: string;
        code?: string;
      };
      detail =
        problem.detail || problem.message || problem.title || detail;
      throw new PosEdgeError(detail, response.status, problem.code || problem.title);
    } catch (parsed) {
      if (parsed instanceof PosEdgeError) throw parsed;
      // Preserve the server text when the response is not JSON.
    }
    throw new PosEdgeError(detail, response.status);
  }
  return readPosResponse<T>(response);
}

const browserPrintFrames = new WeakMap<Window, HTMLIFrameElement>();

export function openHalfLetterPrintPreview(): Window | null {
  const frame = document.createElement("iframe");
  frame.setAttribute("aria-hidden", "true");
  frame.style.position = "fixed";
  frame.style.left = "-10000px";
  frame.style.top = "0";
  frame.style.width = "1px";
  frame.style.height = "1px";
  frame.style.border = "0";
  frame.style.opacity = "0";
  document.body.appendChild(frame);
  const target = frame.contentWindow;
  if (!target) {
    frame.remove();
    return null;
  }
  browserPrintFrames.set(target, frame);
  return target;
}

export function closePrintPreview(preview: Window | null): void {
  if (!preview) return;
  const frame = browserPrintFrames.get(preview);
  if (frame) {
    browserPrintFrames.delete(preview);
    frame.remove();
    return;
  }
  preview.close();
}

function waitForBrowserPrint(preview: Window | null): Promise<void> {
  if (!preview)
    return Promise.reject(new Error("El navegador bloqueó la vista previa de impresión."));
  return new Promise((resolve) =>
    preview.addEventListener("afterprint", () => resolve(), { once: true }));
}

function openBrowserPrintDocument(preview: Window): void {
  // document.open() clears window listeners; bind completion to the new document.
  preview.document.open();
  preview.addEventListener("afterprint", () => closePrintPreview(preview), { once: true });
}

export function renderServerPrintDocument(preview: Window | null, html: string): void {
  if (!preview)
    throw new Error("El navegador bloqueó la vista previa de impresión.");
  openBrowserPrintDocument(preview);
  preview.document.write(html.replace(
    "</body>",
    "<script>addEventListener('load',()=>setTimeout(()=>window.print(),150));</script></body>",
  ));
  preview.document.close();
}

export async function renderReceiptsReceipt(
  preview: Window | null,
  receipts: PosPrintableReceipt[],
  context: ReceiptRenderContext,
  paperWidthMillimeters = 80,
  autoPrint = true,
) {
  await renderSharedSalesDocument(preview, receipts, context, "Receipt", paperWidthMillimeters, autoPrint);
}

export async function renderReceiptsHalfLetter(
  preview: Window | null,
  receipts: PosPrintableReceipt[],
  context: ReceiptRenderContext,
  format: Exclude<PosPrintTemplateFormat, "Receipt"> = "HalfLetter",
  autoPrint = true,
) {
  await renderSharedSalesDocument(preview, receipts, context, format, 80, autoPrint);
}

async function renderSharedSalesDocument(
  preview: Window | null,
  receipts: PosPrintableReceipt[],
  context: ReceiptRenderContext,
  format: PosPrintTemplateFormat,
  paperWidthMillimeters: number,
  autoPrint: boolean,
) {
  if (!receipts.length) { closePrintPreview(preview); return; }
  if (!preview) throw new Error("El navegador bloqueó la vista previa de impresión.");
  const branding = tenantsApi.readyPrintBranding();
  // Reuse the authoritative checkout/history response; rendering never reloads a sale or QR.
  const rendered = await request<{ html: string }>(
    "/api/commerce/v1/pos/drafts/sales/receipts/render",
    { method: "POST", body: JSON.stringify({
      receipts: receipts.map(receipt => ({ ...receipt,
        companyName: resolveReceiptCompanyName(
          branding, receipt.companyName, context.tenantName, context.businessName),
        companyLogoSource: branding?.logoUrl ?? null,
      })),
      format, paperWidthMillimeters, businessName: context.businessName, autoPrint,
    }) },
  );
  openBrowserPrintDocument(preview);
  preview.document.write(rendered.html);
  preview.document.close();
}

function inventoryAvailableFromProblem(message: string) {
  if (!message.toLocaleLowerCase("es-CO").includes("inventario insuficiente")) return null;
  const match = message.match(/Disponible:\s*(-?\d+(?:\.\d+)?)/i);
  if (!match) return null;
  const value = Number(match[1]);
  return Number.isFinite(value) ? value : null;
}
