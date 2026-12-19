import { apiClient, withPagedDefaults } from "./client";

export interface ReturnableReceiptLine {
  originalLineNumber: number;
  productId: string;
  description: string;
  receivedQuantity: number;
  returnedQuantity: number;
  availableQuantity: number;
  unitCost: number;
  netAmount: number;
  taxAmount: number;
  lineTotal: number;
}

export interface ReturnableReceipt {
  goodsReceiptId: string;
  documentNumber: string;
  warehouseId: string;
  warehouseName: string;
  supplierId: string;
  supplierName: string;
  supplierInvoiceNumber: string | null;
  receivedAt: string;
  currencyCode: string;
  grandTotal: number;
  lines: ReturnableReceiptLine[];
}

export interface ReturnableReceiptListItem {
  goodsReceiptId: string;
  documentNumber: string;
  supplierName: string;
  warehouseName: string;
  supplierInvoiceNumber: string | null;
  receivedAt: string;
  grandTotal: number;
  returnedTotal: number;
  hasAvailableQuantity: boolean;
}

export interface ReturnableReceiptPage {
  items: ReturnableReceiptListItem[];
  page: number;
  pageSize: number;
  totalCount: number;
  totalPages: number;
}

export interface PurchaseReturnAcceptance {
  returnId: string;
  movementId: string;
  documentNumber: string;
  status: string;
  processingSequence: number;
  idempotentReplay: boolean;
}

export interface SupplierNoteSummary {
  returnId: string;
  documentNumber: string;
  supplierName: string;
  returnedAt: string;
  totalAmount: number;
  originalGoodsReceiptId: string | null;
  posted: boolean;
  isFiscal: boolean;
}
export type SupplierNoteDetail = Pick<ConfirmPurchaseReturnRequest, "reasonCode" | "notes" | "lines" | "discount">;

export interface ConfirmPurchaseReturnRequest {
  replacesReturnId?: string;
  returnId: string;
  businessId: string;
  originalGoodsReceiptId: string | null;
  discount?: { supplierId: string; partySiteId: string; accountId: string; costCenterId: string; amount: number };
  returnedAt: string;
  reasonCode: string;
  notes: string | null;
  lines: Array<{ originalLineNumber: number; quantity: number }>;
}

export const purchaseReturnsApi = {
  listNotes: (params: { search?: string; page: number; pageSize: number }) =>
    apiClient.get<{ items: SupplierNoteSummary[]; totalCount: number; page: number; pageSize: number }>(
      "/commerce/v1/purchase-returns/notes", withPagedDefaults(params),
    ),
  getNote: (id: string) => apiClient.get<SupplierNoteDetail>(`/commerce/v1/purchase-returns/notes/${id}`),
  listReceipts: (params: { search?: string; from?: string; to?: string; withAvailableQuantity?: boolean; page: number; pageSize: number }) =>
    apiClient.get<ReturnableReceiptPage>(
      "/commerce/v1/purchase-returns/receipts", withPagedDefaults(params),
    ),
  getReceipt: (goodsReceiptId: string) =>
    apiClient.get<ReturnableReceipt>(
      `/commerce/v1/purchase-returns/receipts/${goodsReceiptId}`,
    ),
  confirm: (request: ConfirmPurchaseReturnRequest) =>
    apiClient.postIdempotent<PurchaseReturnAcceptance>(
      "/commerce/v1/purchase-returns/confirm", request,
      `purchase-return-${request.returnId}`,
    ),
};
