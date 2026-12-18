import { apiClient, withPagedDefaults } from "./client";
import type { WithholdingAdjustment, WithholdingCalculation } from "./taxation";

export type GoodsReceiptStatus = "Draft" | "Accepted" | "Processed";
export type PurchaseTaxTreatment = "DeductibleInputVat" | "CapitalizedCost" | "NotApplicable";
export type PurchaseEvidenceType =
  | "SupplierElectronicInvoice"
  | "BuyerElectronicSupportDocument"
  | "InternalReceiptVoucher"
  | "ForeignCommercialInvoice"
  | "ImportDeclaration";
export type PurchaseCostKind = "Freight" | "Insurance" | "CustomsDuty" |
  "CustomsBrokerage" | "Handling" | "OtherDirectCost" | "ImportVat";
export type PurchaseCostTreatment = "Capitalize" | "Expense";
export type PurchaseCostAllocationMethod = "Value" | "Quantity" | "Weight" |
  "Volume" | "Equal" | "Manual" | "None";

export interface GoodsReceiptVoucherCostLine {
  entryLineNumber: number; functionalAmount: number; allocationMethod: PurchaseCostAllocationMethod;
  manualAllocations?: Array<{ receiptLineNumber: number; functionalAmount: number }> | null;
}
export interface GoodsReceiptVoucherCost {
  associationId: string; entryId: string; mode: "Associate" | "Distribute";
  lines: GoodsReceiptVoucherCostLine[]; entryNumber?: string | null;
}
export interface GoodsReceiptFinancialDiscount {
  percent: number; expectedOn: string | null; anticipateInCost: boolean;
}
export interface GoodsReceiptFinancialDiscountSnapshot {
  percent: number; eligibleBase: number; amount: number; functionalAmount: number;
  expectedOn: string | null; anticipatedInCost: boolean;
  lines: Array<{ receiptLineNumber: number; amount: number; functionalAmount: number }>;
}
export interface GoodsReceiptVoucherCostSnapshot extends Omit<GoodsReceiptVoucherCost, "lines"> {
  sourceDocumentId: string; sourceDocumentType: string;
  costRevisionNumber?: number | null; costRevisionStatus?: "Accepted" | "Processed" | null;
  lines: Array<GoodsReceiptVoucherCostLine & {
    accountId: string; partyId: string | null; costCenterId: string | null;
    allocations: Array<{ receiptLineNumber: number; factor: number; functionalAmount: number }>;
  }>;
}
export interface GoodsReceiptCostVoucher {
  entryId: string; entryNumber: string; sourceDocumentId: string; sourceDocumentType: string;
  lines: Array<{ lineNumber: number; accountId: string; accountCode: string; accountName: string;
    partyId: string | null; partyName: string | null; description: string; debit: number; credit: number;
    eligibleFunctionalAmount: number; assignedFunctionalAmount: number }>;
}
export interface GoodsReceiptCostVoucherCandidate {
  entryId: string; entryNumber: string; documentNumber: string; occurredAt: string;
  partyName: string; description: string; accountCode: string; accountName: string;
  concept: string; eligibleLineCount: number; eligibleFunctionalAmount: number;
  assignedFunctionalAmount: number;
}
export interface GoodsReceiptCostVoucherCandidatePage {
  items: GoodsReceiptCostVoucherCandidate[]; page: number; pageSize: number;
  totalCount: number; totalPages: number;
}

export interface GoodsReceiptCostDocument {
  costDocumentId: string; supplierId: string; partySiteId?: string|null; purchaseEvidenceType: PurchaseEvidenceType;
  documentNumber: string; issuedAt: string; createsPayable: boolean; dueDate: string | null;
  currencyCode: string; exchangeRate: number; exchangeRateDate: string | null;
  exchangeRateSource: string; withholdingConceptCode?: string | null;
  withholdingJurisdictionCode?: string | null;
  withholdingAdjustments?: WithholdingAdjustment[] | null;
  withholdingReviewHash?: string | null;
  lines: Array<{
    lineNumber: number; costKind: PurchaseCostKind; description: string; amount: number;
    taxableBaseAmount: number; taxCode: string; taxRate: number; taxAmount: number;
    taxTreatment: PurchaseTaxTreatment; costTreatment: PurchaseCostTreatment;
    allocationMethod: PurchaseCostAllocationMethod; eligibleReceiptLineNumbers?: number[] | null;
    manualAllocations?: Array<{ receiptLineNumber: number; functionalAmount: number }> | null;
    functionalAmount?: number; functionalTaxAmount?: number; functionalDocumentAmount?: number;
    allocations?: Array<{ receiptLineNumber: number; functionalAmount: number; allocationMethod: string }>;
  }>;
  netAmount?: number; taxAmount?: number; grandTotal?: number;
  functionalNetAmount?: number; functionalTaxAmount?: number; functionalGrandTotal?: number;
  withholding?: GoodsReceiptWithholdingCalculation;
}

export interface GoodsReceiptLine {
  lineNumber: number;
  productId: string;
  description: string;
  quantity: number;
  unitCost: number;
  discountAmount: number;
  commercialDiscountPercent?: number | null;
  supplierTaxAmount?: number | null;
  taxCode: string;
  taxRate: number;
  taxTreatment: PurchaseTaxTreatment;
  presentationName: string;
  baseUnitCode?: string;
  preferredPresentationName?: string;
  preferredUnitsPerPresentation?: number;
  presentationQuantity: number;
  unitsPerPresentation: number;
  latestUnitCost?: number | null;
  averageUnitCost?: number | null;
  purchaseOrderLineId?: string | null;
  overReceiptReason?: string | null;
  orderedQuantity?: number | null;
  remainingQuantity?: number | null;
  totalGrossWeightKg?: number | null;
  totalVolumeM3?: number | null;
  unitGrossWeightKg?: number | null;
}

export interface GoodsReceiptLineSnapshot extends GoodsReceiptLine {
  netAmount: number;
  taxAmount: number;
  lineTotal: number;
  functionalNetAmount?: number;
  functionalTaxAmount?: number;
  functionalLineTotal?: number;
  allocatedLandedCostAmount?: number;
  recognizedInventoryCostAmount?: number;
}

export interface GoodsReceiptDraft {
  purchaseOrderAmendment?: number | null;
  costEditOfReceiptId?: string | null;
  baseCostRevisionNumber?: number | null;
  financialDiscount?: GoodsReceiptFinancialDiscount | null;
  referencedCostDocuments?: GoodsReceiptVoucherCost[] | null;
  draftId: string;
  businessId: string;
  costCenterId?: string | null;
  warehouseId: string | null;
  supplierId: string | null;
  partySiteId?: string | null;
  supplierInvoiceNumber: string | null;
  supplierInvoiceDate: string | null;
  receivedAt: string;
  createsPayable: boolean;
  dueDate: string | null;
  currencyCode: string;
  notes: string | null;
  netAmount: number;
  taxAmount: number;
  grandTotal: number;
  lines: GoodsReceiptLineSnapshot[];
  updatedAt: string;
  concurrencyToken: string;
  purchaseEvidenceType: PurchaseEvidenceType | null;
  purchaseOrderId: string | null;
  exchangeRate: number; exchangeRateDate: string | null; exchangeRateSource: string;
  additionalCostDocuments: GoodsReceiptCostDocument[] | null;
  withholdingConceptCode?: string | null;
  withholdingAdjustments?: WithholdingAdjustment[] | null;
}

export interface GoodsReceiptDetail {
  partySiteId?: string | null;
  withholdingConceptCode?: string | null;
  financialDiscount?: GoodsReceiptFinancialDiscountSnapshot | null;
  payable?: { payableId: string; status: string; outstandingAmount: number; currencyCode: string;
    partySiteId: string | null; partySiteName: string | null; dueDate: string } | null;
  referencedCostDocuments?: GoodsReceiptVoucherCostSnapshot[] | null;
  documentId: string;
  documentNumber: string;
  status: Exclude<GoodsReceiptStatus, "Draft">;
  costCenterId?: string | null;
  warehouseId: string;
  warehouseName: string;
  supplierId: string;
  supplierName: string;
  supplierInvoiceNumber: string | null;
  supplierInvoiceDate: string | null;
  receivedAt: string;
  createsPayable: boolean;
  dueDate: string | null;
  currencyCode: string;
  notes: string | null;
  netAmount: number;
  taxAmount: number;
  grandTotal: number;
  acceptedAt: string;
  processedAt: string | null;
  lines: GoodsReceiptLineSnapshot[];
  purchaseEvidenceType: PurchaseEvidenceType;
  purchaseOrderId: string | null;
  withholding: {
    grossAmount: number;
    withholdingTotal: number;
    netAmount: number;
    lines: Array<{
      ruleId: string; ruleVersion: number; ruleCode: string; name: string;
      kind: string; baseKind: string; taxableBase: number; rate: number;
      amount: number; jurisdictionCode: string | null;
      accountId?: string | null; manualLineId?: string | null;
    }>;
    adjustments?: Array<{
      ruleId: string; action: WithholdingAdjustment["action"];
      taxableBase: number | null; amount: number | null; reason: string;
      manualLineId?: string | null; accountId?: string | null;
    }> | null;
  } | null;
  exchangeRate: number; exchangeRateDate: string | null; exchangeRateSource: string;
  functionalNetAmount: number; functionalTaxAmount: number; functionalGrandTotal: number;
  additionalCostDocuments: GoodsReceiptCostDocument[] | null;
  accountingStatuses: Array<{ sourceDocumentId: string; sourceDocumentType: string;
    status: string; errorCode: string | null; errorMessage: string | null }> | null;
}

export interface SaveGoodsReceiptDraftRequest {
  purchaseOrderAmendment?: number | null;
  costEditOfReceiptId?: string | null;
  baseCostRevisionNumber?: number | null;
  financialDiscount?: GoodsReceiptFinancialDiscount | null;
  referencedCostDocuments?: GoodsReceiptVoucherCost[] | null;
  draftId: string;
  businessId: string;
  costCenterId?: string | null;
  warehouseId: string | null;
  supplierId: string | null;
  partySiteId: string | null;
  supplierInvoiceNumber: string | null;
  supplierInvoiceDate: string | null;
  receivedAt: string;
  createsPayable: boolean;
  dueDate: string | null;
  currencyCode: string;
  notes: string | null;
  lines: GoodsReceiptLine[];
  concurrencyToken: string | null;
  purchaseEvidenceType: PurchaseEvidenceType | null;
  purchaseOrderId: string | null;
  exchangeRate: number; exchangeRateDate: string | null; exchangeRateSource: string;
  additionalCostDocuments: GoodsReceiptCostDocument[] | null;
  withholdingConceptCode?: string | null;
  withholdingAdjustments?: WithholdingAdjustment[] | null;
}

export interface GoodsReceiptListItem {
  fiscalNumber?:string|null;
  documentId: string;
  documentNumber: string | null;
  status: GoodsReceiptStatus;
  warehouseId: string | null;
  warehouseName: string | null;
  supplierId: string | null;
  supplierName: string | null;
  supplierInvoiceNumber: string | null;
  receivedAt: string;
  grandTotal: number;
  updatedAt: string;
  purchaseEvidenceType: PurchaseEvidenceType | null;
  payableId?: string | null;
  outstandingAmount?: number | null;
  currencyCode?: string | null;
  payableStatus?: string | null;
  accountingStatus?: string | null;
  accountingErrorMessage?: string | null;
  fiscalStatus?: string | null;
  fiscalErrorMessage?: string | null;
  accountingRetryQueued?: boolean;
  correctionPending?: boolean;
}

export interface GoodsReceiptPage {
  items: GoodsReceiptListItem[];
  page: number;
  pageSize: number;
  totalCount: number;
  totalPages: number;
}

export interface GoodsReceiptOptions {
  purchaseCostAssociationModes?: Array<{ code: "Associate" | "Distribute"; label: string; description: string | null }>;
  warehouses: Array<{ warehouseId: string; code: string; name: string }>;
  suppliers: Array<{
    supplierId: string; identification: string; name: string;
    purchaseEvidencePolicy: PurchaseEvidenceType | null;
    allowedPurchaseEvidenceTypes: PurchaseEvidenceType[];
  }>;
  purchaseEvidenceTypes: Array<{ code: PurchaseEvidenceType; label: string; description: string | null }>;
  withholdingConcepts: Array<{ code: string; label: string }>;
  withholdingJurisdictions: Array<{ code: string; label: string }>;
  purchaseCostEvidenceTypes: Array<{ code: PurchaseEvidenceType; label: string; description: string | null }>;
  purchaseCostKinds: Array<{ code: PurchaseCostKind; label: string; description: string | null }>;
  purchaseCostTreatments: Array<{ code: PurchaseCostTreatment; label: string; description: string | null }>;
  purchaseCostAllocationMethods: Array<{ code: PurchaseCostAllocationMethod; label: string; description: string | null }>;
  purchaseTaxRates: Array<{ code: string; label: string; description: string | null }>;
  purchaseTaxProfiles?: Array<{ code: string; name: string; rate: number }>;
  purchaseTaxTreatments: Array<{ code: PurchaseTaxTreatment; label: string; description: string | null }>;
  purchaseCurrencies: Array<{ code: string; label: string; description: string | null }>;
  exchangeRateSources: Array<{ code: string; label: string; description: string | null }>;
}

export interface GoodsReceiptProduct {
  productId: string;
  productCode: string;
  reference: string | null;
  name: string;
  supplierProductCode: string | null;
  latestUnitCost: number | null;
  averageUnitCost: number | null;
  taxCode: string;
  taxRate: number;
  taxTreatment: PurchaseTaxTreatment;
  barcodes: string[];
  baseUnitCode: string;
  isAssociated: boolean;
  purchasePresentationName: string;
  unitsPerPresentation: number;
  isPrimary: boolean;
  unitGrossWeightKg: number | null;
}

export interface GoodsReceiptProductPage {
  items: GoodsReceiptProduct[];
  page: number;
  pageSize: number;
  totalCount: number;
  totalPages: number;
}

export interface GoodsReceiptAcceptance {
  documentId: string;
  movementId: string;
  documentNumber: string;
  status: string;
  processingSequence: number;
  idempotentReplay: boolean;
}

export interface GoodsReceiptCostEditState {
  goodsReceiptId: string;
  baseCostRevisionNumber: number;
  lastLineNumber?: number;
  draft: GoodsReceiptDraft | null;
}

export interface GoodsReceiptWithholdingCalculation extends WithholdingCalculation {
  reviewHash?: string | null;
}

export const goodsReceiptsApi = {
  costVouchers: (partyId: string, search: string, page: number, pageSize = 10) =>
    apiClient.get<GoodsReceiptCostVoucherCandidatePage>("/commerce/v1/goods-receipts/cost-vouchers",
      { partyId, search: search || undefined, page, pageSize }),
  costVoucher: (entryId: string) => apiClient.get<GoodsReceiptCostVoucher | null>(`/commerce/v1/goods-receipts/cost-vouchers/${entryId}`),
  options: () => apiClient.get<GoodsReceiptOptions>("/commerce/v1/goods-receipts/options"),
  products: (supplierId: string, search?: string, includeUnassociated = false, page = 1, pageSize = 10) =>
    apiClient.get<GoodsReceiptProductPage>("/commerce/v1/goods-receipts/products", {
      supplierId, search, includeUnassociated, page, pageSize,
    }),
  associateProduct: ({ supplierId, productId }: {
    supplierId: string; productId: string; businessId: string;
  }) => apiClient.post<GoodsReceiptProduct>(
    "/commerce/v1/goods-receipts/supplier-products", { supplierId, productId },
  ),
  list: (params: { search?: string; status?: GoodsReceiptStatus; page: number; pageSize: number }) =>
    apiClient.get<GoodsReceiptPage>("/commerce/v1/goods-receipts", withPagedDefaults(params)),
  getDraft: (draftId: string) =>
    apiClient.get<GoodsReceiptDraft>(`/commerce/v1/goods-receipts/drafts/${draftId}`),
  getDetail: (documentId: string) =>
    apiClient.get<GoodsReceiptDetail>(`/commerce/v1/goods-receipts/${documentId}`),
  getCostEditState: (documentId: string) =>
    apiClient.get<GoodsReceiptCostEditState>(`/commerce/v1/goods-receipts/${documentId}/cost-edit`),
  saveDraft: (request: SaveGoodsReceiptDraftRequest) =>
    apiClient.put<GoodsReceiptDraft>(`/commerce/v1/goods-receipts/drafts/${request.draftId}`, request),
  deleteDraft: (draftId: string, concurrencyToken: string) =>
    apiClient.delete<{ deleted: boolean }>(
      `/commerce/v1/goods-receipts/drafts/${draftId}?concurrencyToken=${encodeURIComponent(concurrencyToken)}`,
    ),
  previewWithholding: (request: {
    businessId: string; supplierId: string; supplierInvoiceDate: string;
    lines: GoodsReceiptLine[]; withholdingConceptCode: string | null;
    withholdingJurisdictionCode: string | null; purchaseEvidenceType: PurchaseEvidenceType;
    exchangeRate: number;
    withholdingAdjustments?: WithholdingAdjustment[] | null;
  }) => apiClient.post<GoodsReceiptWithholdingCalculation>(
    "/commerce/v1/goods-receipts/withholding-preview", request,
  ),
  previewCostWithholdings: (request: {
    businessId: string; documents: GoodsReceiptCostDocument[];
  }) => apiClient.post<{ costDocumentId: string; calculation: GoodsReceiptWithholdingCalculation }[]>(
    "/commerce/v1/goods-receipts/cost-withholdings-preview", request,
  ),
  confirm: (request: {
    purchaseOrderAmendment?: number | null;
    financialDiscount?: GoodsReceiptFinancialDiscount | null;
    referencedCostDocuments?: GoodsReceiptVoucherCost[] | null;
  costCenterId?: string | null;
    documentId: string; businessId: string; warehouseId: string; supplierId: string; partySiteId: string|null;
    supplierInvoiceNumber: string | null; supplierInvoiceDate: string | null;
    receivedAt: string; createsPayable: boolean; dueDate: string | null;
    currencyCode: string; notes: string | null; lines: GoodsReceiptLine[];
    draftConcurrencyToken: string | null;
    withholdingConceptCode: string | null; withholdingJurisdictionCode: string | null;
    purchaseEvidenceType: PurchaseEvidenceType;
    purchaseOrderId: string | null;
    exchangeRate: number; exchangeRateDate: string | null; exchangeRateSource: string;
    additionalCostDocuments: GoodsReceiptCostDocument[] | null;
    withholdingAdjustments?: WithholdingAdjustment[] | null;
    withholdingReviewHash?: string | null;
    costEditOfReceiptId?: string | null;
    costEditDraftId?: string | null;
    baseCostRevisionNumber?: number | null;
  }) => apiClient.postIdempotent<GoodsReceiptAcceptance>(
    "/commerce/v1/goods-receipts/confirm", request, `goods-receipt-${request.documentId}`,
  ),
};
