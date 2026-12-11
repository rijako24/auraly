import { apiClient, withPagedDefaults } from "./client";

export type PriceProposalStatus =
  | "PendingReview" | "Approved" | "Published" | "Rejected" | "Superseded";
export type PriceInputMode = "Margin" | "SalePrice";
export type PricingRoundingMode = "Nearest" | "Up" | "Down";

export interface PriceRevisionListItem {
  proposalId: string;
  productId: string;
  productCode: string;
  productName: string;
  sourceDocumentId: string;
  sourceLineNumber: number;
  supplierName: string;
  previousObservedUnitCost: number | null;
  observedUnitCost: number;
  currentSalePrice: number;
  currentPricePublishedAt: string | null;
  currentMarginPercent: number | null;
  salesTaxRate: number;
  targetMarginPercent: number | null;
  suggestedSalePrice: number;
  effectiveMarginAfterRounding: number | null;
  status: PriceProposalStatus;
  createdAt: string;
  concurrencyToken: string;
  origin: "GoodsReceipt" | "Product" | "Composition";
  averageUnitCost?: number | null;
  latestUnitCost?: number | null;
  latestLandedUnitCost?: number | null;
  costBasisType?: string | null;
}

export interface PriceRevisionPage {
  items: PriceRevisionListItem[];
  page: number;
  pageSize: number;
  totalCount: number;
  totalPages: number;
}

export interface PriceCalculationRequest {
  costBasisAmount: number;
  inputMode: PriceInputMode;
  targetMarginPercent: number | null;
  salePrice: number | null;
  roundingIncrement: number;
  roundingMode: PricingRoundingMode;
  salesTaxRate?: number;
}

export interface PriceCalculationResult extends PriceCalculationRequest {
  unroundedSalePrice: number;
  roundedSalePrice: number;
  effectiveMarginPercent: number | null;
}

export interface ReviewPriceProposalRequest {
  inputMode: PriceInputMode;
  targetMarginPercent: number | null;
  salePrice: number | null;
  roundingIncrement: number;
  roundingMode: PricingRoundingMode;
  concurrencyToken: string;
}

export interface ReviewedPricePreparation {
  proposalId: string;
  productId: string;
  preparedAmount: number;
  targetMarginPercent: number | null;
  effectiveMarginPercent: number | null;
  status: PriceProposalStatus;
  concurrencyToken: string;
}

export interface PricePublicationFilter {
  search?: string;
  supplierId?: string;
  sourceDocumentId?: string;
}

export type PublishPricesRequest =
  | { productIds: string[]; allMatching?: never }
  | { productIds?: never; allMatching: PricePublicationFilter };

export interface ProductPriceSnapshot { price:number; cost:number | null; marginPercent:number | null }
export interface ProductPricingContext {
  publicationComparison?: { published:ProductPriceSnapshot | null; pending:ProductPriceSnapshot } | null;
  productId: string;
  productName: string;
  preparedSalePrice: number;
  publicSalePrice: number;
  costBasisAmount: number | null;
  costBasisOrigin: string | null;
  currentMarginPercent: number | null;
  salesTaxRate: number;
  roundingIncrement: number;
  roundingMode: PricingRoundingMode;
  isCostLinked: boolean;
  costSourceProductId: string | null;
  costSourceProductName: string | null;
  costFactor: number | null;
  inputMode: PriceInputMode;
}

export interface PublishProductPriceRequest {
  inputMode: PriceInputMode;
  targetMarginPercent: number | null;
  salePrice: number | null;
  roundingIncrement: number;
  roundingMode: PricingRoundingMode;
  costBasisAmount: number | null;
}

export interface PreparedProductPrice {
  productPriceId: string;
  productId: string;
  preparedAmount: number;
  publicAmount: number;
  costBasisAmount: number | null;
  effectiveMarginPercent: number | null;
  savedAt: string;
}
export interface ProductPriceHistoryItem {
  activityId: string;
  productId: string;
  activityType: "Preparation" | "Publication";
  origin: "GoodsReceipt" | "ProposalReview" | "Product" | "LinkedProduct" | "Composition" | "Migration" | "ReceiptProposal" | "Manual";
  status: "Pending" | "Published" | "Superseded" | "Discarded";
  publicAmount: number;
  preparedAmount: number;
  costBasisAmount: number | null;
  costBasisType: string | null;
  targetMarginPercent: number | null;
  effectiveMarginPercent: number | null;
  inputMode: PriceInputMode | null;
  roundingIncrement: number | null;
  roundingMode: PricingRoundingMode | null;
  sourceDocumentId: string | null;
  sourceLineNumber: number | null;
  sourceProductId: string | null;
  userId: string | null;
  userName: string;
  occurredAt: string;
}
export interface ProductPriceHistoryPage {
  items: ProductPriceHistoryItem[];
  page: number;
  pageSize: number;
  totalCount: number;
  totalPages: number;
}
export interface PublishPricesResult {
  items: Array<{
    productPriceId: string;
    proposalId: string;
    productId: string;
    amount: number;
    effectiveMarginPercent: number | null;
    catalogCursor: number;
    publishedAt: string;
  }>;
  catalogCursor: number;
}

export const pricingApi = {
  list: (params: {
    page: number;
    pageSize: number;
    search?: string;
    status?: PriceProposalStatus | "Pending";
    supplierId?: string;
    sourceDocumentId?: string;
  }) => apiClient.get<PriceRevisionPage>(
    "/commerce/v1/pricing/proposals", withPagedDefaults(params)),
  calculate: (request: PriceCalculationRequest) =>
    apiClient.post<PriceCalculationResult>("/commerce/v1/pricing/calculate", request),
  review: (proposalId: string, request: ReviewPriceProposalRequest) =>
    apiClient.put<ReviewedPricePreparation>(`/commerce/v1/pricing/proposals/${proposalId}`, request),
  reject: (proposalId: string, concurrencyToken: string, reason?: string) =>
    apiClient.post<void>(`/commerce/v1/pricing/proposals/${proposalId}/reject`, {
      concurrencyToken, reason: reason || null,
    }),
  publish: (request: PublishPricesRequest) =>
    apiClient.post<PublishPricesResult>("/commerce/v1/pricing/publish", request),
  getProductContext: (productId: string) =>
    apiClient.get<ProductPricingContext>(`/commerce/v1/pricing/products/${productId}/context`),
  savePreparedProduct: (productId: string, request: PublishProductPriceRequest) =>
    apiClient.put<PreparedProductPrice>(`/commerce/v1/pricing/products/${productId}/prepared-price`, request),
  getProductHistory: (productId: string, page = 1, pageSize = 5, activityType?:"Preparation"|"Publication") =>
    apiClient.get<ProductPriceHistoryPage>(`/commerce/v1/pricing/products/${productId}/history`, {page, pageSize, activityType}),
};
