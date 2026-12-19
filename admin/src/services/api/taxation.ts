import { apiClient, ApiClientError } from "./client";

export type WithholdingKind = "IncomeTax" | "Vat" | "IndustryCommerce";
export type WithholdingBaseKind = "TaxExclusiveAmount" | "VatAmount";

export interface WithholdingRule {
  ruleId: string; businessId: string; version: number; code: string; name: string;
  kind: WithholdingKind; baseKind: WithholdingBaseKind;
  jurisdictionCode: string | null; rate: number; minimumBase: number;
  isActive: boolean; purchaseAccountId: string | null; saleAccountId: string | null;
  purchaseAccountCode?: string | null; purchaseAccountName?: string | null;
  saleAccountCode?: string | null; saleAccountName?: string | null;
}

export type CounterpartyWithholding = {
  kind: WithholdingKind;
  mode: "Always" | "AboveBase" | "NotApplicable" | "SelfWithholding";
  ruleId: string | null;
};
export interface CounterpartyTaxProfile {
  businessId: string; counterpartyId: string; responsibilities: string[]; withholdings?: CounterpartyWithholding[];
  jurisdictionCode: string | null; updatedAt: string;
}

export interface AppliedWithholdingReport {
  from: string; to: string; page: number; pageSize: number; totalCount: number;
  incomeTaxTotal: number; vatTotal: number; industryCommerceTotal: number;
  items: Array<{ documentId: string; documentType: string; lineNumber: number;
    recognizedAt: string; documentNumber: string; supplierName: string;
    supplierIdentification: string | null; kind: WithholdingKind; name: string;
    ruleCode: string; jurisdictionCode: string | null; taxableBase: number;
    rate: number; amount: number; isManual: boolean;
    documentTypeLabel?: string | null; kindLabel?: string | null }>;
}

export interface SaveCounterpartyTaxProfile {
  businessId: string; counterpartyId: string; responsibilities: string[]; withholdings?: CounterpartyWithholding[];
  jurisdictionCode: string | null;
}
export type SaveWithholdingRule = Omit<WithholdingRule, "ruleId" | "version" | "baseKind"> & { version?: number };

export interface WithholdingCalculation {
  grossAmount: number; withholdingTotal: number; netAmount: number;
  reviewBasisHash?: string | null;
  lines: Array<{ ruleId: string; ruleVersion: number; ruleCode: string; name: string;
    kind: WithholdingKind; baseKind: WithholdingBaseKind; taxableBase: number;
    rate: number; amount: number; jurisdictionCode: string | null;
    accountId?: string | null; manualLineId?: string | null; }>;
  adjustments?: Array<{
    ruleId: string; ruleVersion: number; manualLineId?: string | null;
    taxableBase: number | null; amount: number | null; reason: string;
    hasExplicitBase?: boolean; hasExplicitAmount?: boolean;
  }> | null;
}

export type WithholdingAdjustment = {
  ruleId: string; ruleVersion: number; manualLineId: string;
  taxableBase: number | null; amount: number | null; reason: string;
};

export const taxationApi = {
  listApplied: (from: string, to: string, page: number, pageSize = 25, sales = false) =>
    apiClient.get<AppliedWithholdingReport>("/commerce/v1/taxation/withholdings/applied",
      { from, to, page, pageSize, sales }),
  listRules: (includeInactive = false) => apiClient.get<WithholdingRule[]>(
    "/commerce/v1/taxation/withholding-rules", { includeInactive }),
  createRule: (request: SaveWithholdingRule) => apiClient.post<WithholdingRule>(
    "/commerce/v1/taxation/withholding-rules", request),
  updateRule: (ruleId: string, request: SaveWithholdingRule) => apiClient.put<WithholdingRule>(
    `/commerce/v1/taxation/withholding-rules/${ruleId}`, request),
  getProfile: (counterpartyId: string) => apiClient.get<CounterpartyTaxProfile>(
    `/commerce/v1/taxation/counterparty-profiles/${counterpartyId}`).catch(error => {
      if (error instanceof ApiClientError && error.statusCode === 404) return null;
      throw error;
    }),
  saveProfile: (request: SaveCounterpartyTaxProfile) => apiClient.put<CounterpartyTaxProfile>(
    `/commerce/v1/taxation/counterparty-profiles/${request.counterpartyId}`, request),
};
