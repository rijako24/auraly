import { apiClient, withPagedDefaults } from "./client";

export type SalesReturnResolution = "Refund" | "CustomerCredit" | "ReverseUncollected";
export type SalesReturnRefundMethod = "Cash" | "Transfer" | "DebitCard" | "CreditCard";
export type SalesReturnScope = "FullCancellation" | "Partial";

export interface ReturnableSaleListItem {
  documentId: string;
  documentNumber: string;
  fiscalNumber: string;
  cufe: string;
  issuedAt: string;
  customerId: string | null;
  customerName: string;
  customerIdentification: string;
  warehouseId: string;
  warehouseName: string;
  totalAmount: number;
  returnedAmount: number;
  hasAvailableQuantity: boolean;
  fiscalStatus: string;
}

export interface ReturnableSalePage {
  items: ReturnableSaleListItem[];
  page: number;
  pageSize: number;
  totalCount: number;
  totalPages: number;
}

export interface ReturnableSale {
  documentId: string;
  isRestaurant?: boolean;
  documentNumber: string;
  fiscalNumber: string;
  cufe: string;
  issuedAt: string;
  customerId: string | null;
  customerName: string;
  customerIdentification: string;
  warehouseId: string;
  warehouseName: string;
  totalAmount: number;
  returnedAmount: number;
  receivableOutstanding: number;
  refundAvailable?: number;
  hasWithholdings?: boolean;
  costCenterLabel?: string | null;
  activeCostCenterId?: string | null;
  originalUnrounded: number;
  originalRounding: number;
  unroundedOutstanding: number;
  remainingRounding: number;
  fiscalStatus: string;
  payments: Array<{
    paymentNumber: number;
    methodCode: string;
    originalAmount: number;
    refundedAmount: number;
    availableAmount: number;
    cardFranchiseCode: string | null;
    approvalNumber: string | null;
    originalDispatchPaymentId?: string | null;
  }>;
  lines: Array<{
    originalLineNumber: number;
    productId: string;
    productCode: string;
    reference: string | null;
    description: string;
    soldQuantity: number;
    returnedQuantity: number;
    availableQuantity: number;
    unitPrice: number;
    discountAmount: number;
    taxCode: string;
    taxRate: number;
    untaxedAmount: number;
    taxAmount: number;
    lineTotal: number;
    returnedLineTotal?: number;
    hasValueAdjustment?: boolean;
    barcodes: string;
  }>;
  charges: Array<{
    appliedChargeId: string;
    code: string;
    name: string;
    amount: number;
    invoicedAmount: number;
    expenseAmount: number;
    isReturned: boolean;
    expenseStatus: string;
  }>;
}

export interface ConfirmSalesReturnRequest {
  returnId: string;
  businessId: string;
  warehouseId: string;
  originalDocumentId: string;
  valueAdjustmentAmount?: number;
  expectedReceivableOutstanding?: number;
  returnedAt: string;
  returnScopeCode: SalesReturnScope;
  economicResolution: SalesReturnResolution;
  refundMethodCode: SalesReturnRefundMethod | null;
  localRefundAmount?: number;
  reasonDescription: string;
  lines: Array<{
    originalLineNumber: number;
    quantity: number;
    inventoryDisposition: "Sellable" | "NotReturned";
  }>;
  workSessionId: string | null;
  originalPaymentNumber: number | null;
  originalDispatchPaymentId?: string | null;
  bankAccountId: string | null;
  settlementReference: string | null;
  settlementNotes: string | null;
  reasonCode: string;
  notes: string | null;
  returnedChargeIds: string[];
}

export interface SalesSettlementConfiguration {
  isAccountingEnabled: boolean;
  bankAccounts: Array<{
    bankAccountId: string;
    displayName: string;
    bankName: string;
    accountNumber: string;
    isPrimary: boolean;
  }>;
}

export interface SalesReturnAcceptance {
  returnId: string;
  movementId: string;
  documentNumber: string;
  status: string;
  processingSequence: number;
  idempotentReplay: boolean;
}

export interface WorkSessionView {
  workSessionId: string;
  businessId: string;
  warehouseId: string;
  userId: string;
  status: string;
}

export interface SalesReturnHistoryQuery {
  page: number; pageSize: number; search?: string; customerId?: string; from?: string; to?: string;
  originalDocumentId?:string; status?:"Accepted"|"Processed";
}
export interface SalesReturnListItem {
  correctionCode?: string;
  originalFiscalNumber?:string|null;
  returnId: string; documentNumber: string; originalDocumentId: string; originalDocumentNumber: string;
  customerName: string; returnedAt: string; economicResolution: SalesReturnResolution;
  totalAmount: number; status: string; fiscalStatus: string | null; reasonCode: string;
}
export interface SalesReturnPage {
  items: SalesReturnListItem[]; page: number; pageSize: number; totalCount: number; totalPages: number;
}
export interface SalesReturnDetail extends SalesReturnListItem {
  customerIdentification: string; warehouseId: string; warehouseName: string; businessName: string;
  refundMethodCode: string | null; untaxedAmount: number; taxAmount: number; roundingAmount: number;
  reasonDescription: string; notes: string | null;
  receivableReversalAmount?: number | null;
  netSettlementAmount?: number;
  receipt: import("@/services/pos/pos-edge-client").PosPrintableReceipt;
}

export const salesReturnsApi = {
  listReturns: (params: SalesReturnHistoryQuery & { businessId: string }) =>
    apiClient.get<SalesReturnPage>("/commerce/v1/sales-returns", { ...params }),
  getReturn: (returnId: string, businessId: string) =>
    apiClient.get<SalesReturnDetail>(`/commerce/v1/sales-returns/${returnId}`, { businessId }),
  settlementConfiguration: () =>
    apiClient.get<SalesSettlementConfiguration>("/commerce/v1/pos/settlement-configuration"),
  listSales: (params: {
    businessId: string;
    page?: number;
    pageSize?: number;
    search?: string;
    customerId?: string;
    from?: string;
    to?: string;
    withAvailableQuantity?: boolean;
  }) => apiClient.get<ReturnableSalePage>(
    "/commerce/v1/sales-returns/sales",
    withPagedDefaults(params),
  ),
  getSale: (documentId: string, businessId: string) =>
    apiClient.get<ReturnableSale>(`/commerce/v1/sales-returns/sales/${documentId}`, { businessId }),
  confirm: (request: ConfirmSalesReturnRequest) =>
    apiClient.postIdempotent<SalesReturnAcceptance>(
      "/commerce/v1/sales-returns/confirm",
      request,
      `sales-return-${request.returnId}`,
    ),
};
