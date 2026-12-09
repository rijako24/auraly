import { fetchWithSessionRetry } from "@/services/api/client";
import { orderHttpError } from "@/services/orders/order-http-error";
import type { PosPrintableReceipt } from "@/services/pos/pos-edge-client";

export type CommerceOrderClaim = {
  claimId: string;
  workSessionId: string;
  deviceId: string | null;
  userId: string;
  expiresAt: string;
  isOwnedByCurrentActor: boolean;
  guardedCheckout?: boolean;
};

export type CommerceOrderListItem = {
  orderId: string;
  orderNumber: string;
  status: string;
  source: number;
  customerName: string | null;
  customerIdentification: string | null;
  customerPhone: string | null;
  currency: string;
  total: number;
  lineCount: number;
  createdAt: string;
  createdByUserId?: string | null;
  createdByName?: string | null;
  canInvoice: boolean;
  invoiceDocumentId: string | null;
  claim: CommerceOrderClaim | null;
  customerId: string | null;
  partySiteId: string | null;
  partySiteName: string | null;
  warehouseId?: string | null;
  acceptanceVersion?: string | null;
  restaurantOrderMode?: "Pickup" | "Delivery" | null;
  deliveryAddress?: string | null;
};

export type CommerceOrderPage = {
  items: CommerceOrderListItem[];
  page: number;
  pageSize: number;
  totalCount: number;
  hasMore: boolean;
};

export type CommerceOrderLine = {
  orderItemId: string;
  productId: string | null;
  productCode: string | null;
  sku: string | null;
  productName: string;
  unitCode: string;
  quantity: number;
  unitPrice: number;
  discountAmount: number;
  lineTotal: number;
  quantityOnHand: number;
  manageStock: boolean;
  priceSource: string;
  reservedQuantity: number;
  documentUnitCost: number;
  preparationNote?: string | null;
};

export type CommerceOrderDetail = CommerceOrderListItem & {
  quantityEditVersion?: string | null;
  businessId: string;
  customerEmail: string | null;
  deliveryAddress: string | null;
  notes: string | null;
  subtotal: number;
  discountTotal: number;
  paymentTransactionId: string | null;
  paymentStatus: string | null;
  lines: CommerceOrderLine[];
  warehouseId: string | null;
  sellerId?: string | null;
  sellerName?: string | null;
  stockReview?: RestaurantOrderStockIssue[] | null;
};

export type RestaurantOrderStockIssue = {
  orderItemId: string;
  pendingQuantity: number;
  availableQuantity: number;
  missingQuantity: number;
  productAvailable: boolean;
};

export type RestaurantOrderQuantity = { orderItemId: string; quantity: number };

export type RestaurantOrderAcceptance = {
  orderId: string;
  status: string;
  canInvoice: boolean;
  acceptanceVersion?: string | null;
  quantityEditVersion?: string | null;
  reservations: { orderItemId: string; reservedQuantity: number }[];
  stockReview?: RestaurantOrderStockIssue[] | null;
};

export type CommerceOrderPrintLine = {
  productCode: string | null;
  productName: string;
  quantity: number;
  unitPrice: number;
  discountAmount: number;
  lineTotal: number;
};

export type CommerceOrderPrintDocument = {
  orderId: string;
  businessId: string;
  orderNumber: string;
  createdAt: string;
  customerName: string | null;
  customerIdentification: string | null;
  customerPhone: string | null;
  deliveryAddress: string | null;
  currency: string;
  total: number;
  lines: CommerceOrderPrintLine[];
};

export type CommerceOrderFilters = {
  page?: number;
  pageSize?: number;
  orderNumber?: string;
  customer?: string;
  customerId?: string;
  product?: string;
  status?: string;
  statuses?: string;
  createdFrom?: string;
  createdTo?: string;
  hasPendingBalance?: boolean;
  source?: number;
  warehouseId?: string;
  routeId?: string;
  sellerId?: string;
  onlyMine?: boolean;
  createdByUserId?: string;
};

export type InvoiceOrderResult = {
  orderId: string;
  orderNumber: string;
  status: string;
  documentId: string | null;
  documentNumber: string | null;
  error: string | null;
  receipt?: PosPrintableReceipt | null;
};

export type OrderCreditValidationIssue = {
  customerId: string | null;
  customerName: string;
  customerIdentification: string | null;
  requestedAmount: number;
  availableCredit: number | null;
  reason: string;
  overdueInvoiceCount?: number | null;
  maximumOverdueInvoices?: number | null;
};

export type InvoiceOrdersResponse = {
  operationId: string;
  status: string;
  requestedCount: number;
  completedCount: number;
  failedCount: number;
  isReplay: boolean;
  results: InvoiceOrderResult[];
  printStatus?: "Sent" | "Failed" | "NotRequired" | null;
  printError?: string | null;
  creditValidationIssues?: OrderCreditValidationIssue[] | null;
};

export type OrderInvoiceChargeSelection = {
  chargeId: string;
  chargeVersion: number;
  supplierId: string;
  manualAmount: number | null;
};

export type RecoverOrderResult = {
  orderId: string;
  draftId: string;
  draftVersion: number;
  orderNumber: string;
  payableAmount: number;
};

export async function loadCommerceOrders(
  filters: CommerceOrderFilters,
): Promise<CommerceOrderPage> {
  const query = new URLSearchParams();
  Object.entries(filters).forEach(([key, value]) => {
    if (value !== undefined && value !== "") query.set(key, String(value));
  });
  return orderRequest<CommerceOrderPage>(
    `/api/commerce/v1/orders?${query.toString()}`,
  );
}

export function loadCommerceOrder(orderId: string) {
  return orderRequest<CommerceOrderDetail>(
    `/api/commerce/v1/orders/${orderId}`,
  );
}

export function acceptCommerceRestaurantOrder(orderId: string, expectedVersion: string) {
  return orderRequest<RestaurantOrderAcceptance>(`/api/commerce/v1/orders/${orderId}/accept-restaurant`, {
    method: "POST",
    body: JSON.stringify({ expectedVersion }),
  });
}

export function updateCommerceRestaurantQuantities(orderId: string, expectedVersion: string, lines: RestaurantOrderQuantity[]) {
  return orderRequest<CommerceOrderDetail>(`/api/commerce/v1/orders/${orderId}/restaurant-quantities`, {
    method: "PUT",
    body: JSON.stringify({ expectedVersion, lines }),
  });
}

export function releaseOccupiedCommerceOrder(orderId: string, claimId: string, note: string) {
  return orderRequest<{ orderId: string; claimId: string }>(`/api/commerce/v1/orders/${orderId}/claim/revoke`, {
    method: "POST",
    body: JSON.stringify({ claimId, note }),
  });
}

export function recoverCommerceOrder(
  orderId: string,
  request: {
    workSessionId: string;
    userId: string;
    draftId: string;
    expectedDraftVersion: number;
  },
) {
  return orderRequest<RecoverOrderResult>(
    `/api/commerce/v1/orders/${orderId}/recover`,
    {
      method: "POST",
      headers: { "Idempotency-Key": crypto.randomUUID() },
      body: JSON.stringify(request),
    },
  );
}

export function loadCommerceOrderPrintBatch(orderIds: string[]) {
  return orderRequest<CommerceOrderPrintDocument[]>(
    "/api/commerce/v1/orders/print-batch",
    {
      method: "POST",
      body: JSON.stringify({ orderIds }),
    },
  );
}

export function releaseCommerceOrderClaim(
  orderId: string,
  workSessionId: string,
  userId: string,
) {
  return orderRequest<{ released: boolean }>(
    `/api/commerce/v1/orders/${orderId}/claim/release`,
    {
      method: "POST",
      keepalive: true,
      body: JSON.stringify({ workSessionId, userId }),
    },
  );
}

export function invoiceCommerceOrders(request: {
  workSessionId: string;
  warehouseId: string;
  userId: string;
  orderIds: string[];
  paymentMethodCode: string;
  paymentReference: string | null;
  paymentMethodId?: string;
  paymentMethodVersion?: number;
  paymentFormCode?: string;
  paymentFormName?: string;
  accountId?: string;
  bankAccountId?: string | null;
  paymentNotes?: string | null;
  cardFranchiseCode?: string | null;
  approvalNumber?: string | null;
  documentType?: "SalesInvoice" | "SalesReceipt";
  charge?: OrderInvoiceChargeSelection | null;
  charges?: OrderInvoiceChargeSelection[] | null;
}, idempotencyKey = crypto.randomUUID()) {
  return orderRequest<InvoiceOrdersResponse>(
    "/api/commerce/v1/orders/invoice",
    {
      method: "POST",
      headers: { "Idempotency-Key": idempotencyKey },
      body: JSON.stringify(request),
    },
  );
}

export function validateCommerceOrderCredit(request: {
  workSessionId: string;
  warehouseId: string;
  userId: string;
  orderIds: string[];
  paymentMethodCode: string;
  paymentReference: string | null;
  paymentMethodId?: string;
  paymentMethodVersion?: number;
  paymentFormCode?: string;
  paymentFormName?: string;
  accountId?: string;
  bankAccountId?: string | null;
  paymentNotes?: string | null;
  cardFranchiseCode?: string | null;
  approvalNumber?: string | null;
  documentType?: "SalesInvoice" | "SalesReceipt";
  charge?: OrderInvoiceChargeSelection | null;
  charges?: OrderInvoiceChargeSelection[] | null;
}) {
  return orderRequest<OrderCreditValidationIssue[]>(
    "/api/commerce/v1/orders/invoice/credit-validation",
    {
      method: "POST",
      body: JSON.stringify(request),
    },
  );
}

export function retryCommerceOrderEmission(orderId: string) {
  return orderRequest<{
    jobId: string;
    businessId: string;
    documentId: string;
    documentType: string;
  }>(`/api/commerce/v1/orders/${orderId}/emission/retry`, {
    method: "POST",
  });
}

export function cancelCommerceOrder(orderId: string) {
  return orderRequest<{
    orderId: string;
    orderNumber: string;
    status: "Cancelled";
    isReplay: boolean;
  }>(`/api/commerce/v1/orders/${orderId}/cancel`, {
    method: "POST",
    headers: { "Idempotency-Key": crypto.randomUUID() },
    body: JSON.stringify({ reason: "Eliminado desde la vista de pedidos." }),
  });
}

async function orderRequest<T>(
  path: string,
  init: RequestInit = {},
): Promise<T> {
  const tenantId =
    typeof window === "undefined"
      ? null
      : window.localStorage.getItem("selected_tenant_id");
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
    throw await orderHttpError(response);
  }
  return (await response.json()) as T;
}

export type OrderInvoicePaymentDetails = {
  paymentReference?: string | null;
  bankAccountId?: string | null;
  paymentNotes?: string | null;
  cardFranchiseCode?: string | null;
  approvalNumber?: string | null;
};
