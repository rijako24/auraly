"use client";

import { keepPreviousData, useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  pricingApi,
  type PriceCalculationRequest,
  type PriceProposalStatus,
  type PublishPricesRequest,
  type ReviewPriceProposalRequest,
} from "@/services/api/pricing";
import { useBusinessContextStore } from "@/stores/business-context-store";

export function usePriceProposals(params: {
  page: number;
  pageSize: number;
  search?: string;
  status?: PriceProposalStatus | "Pending";
  supplierId?: string;
  sourceDocumentId?: string;
}) {
  const businessId = useBusinessContextStore((state) => state.selectedBusinessId);
  return useQuery({
    queryKey: ["pricing-proposals", businessId, params],
    queryFn: () => pricingApi.list(params),
    enabled: !!businessId,
    placeholderData: keepPreviousData,
  });
}

function usePricingMutation<T, TResult>(mutationFn: (value: T) => Promise<TResult>,
  affectedProducts?: (result:TResult, input:T) => string[]) {
  const businessId = useBusinessContextStore((state) => state.selectedBusinessId);
  const client = useQueryClient();
  return useMutation({
    mutationFn,
    onSuccess: (result,input) => {
      if (affectedProducts) {
        const ids = new Set(affectedProducts(result,input));
        // The publication response omits the new tier versions and the two cost snapshots.
        // Drop only closed product panels so their next opening reads the committed versions.
        client.removeQueries({type:"inactive",predicate:({queryKey:[resource,,id]}) =>
          (resource === "product-pricing" || resource === "product-channel-tiers") && typeof id === "string" && ids.has(id)});
      }
      client.invalidateQueries({ queryKey: ["pricing-proposals", businessId] });
      client.invalidateQueries({ queryKey: ["products", businessId] });
    },
  });
}

export const useCalculatePrice = () =>
  useMutation({ mutationFn: (request: PriceCalculationRequest) => pricingApi.calculate(request) });

export const useReviewPrice = () =>
  useMutation({ mutationFn: ({ proposalId, request }: {
    proposalId: string;
    request: ReviewPriceProposalRequest;
  }) => pricingApi.review(proposalId, request) });

export const useRejectPrice = () =>
  usePricingMutation((value: { proposalId: string; productId: string; concurrencyToken: string; reason?: string }) =>
    pricingApi.reject(value.proposalId, value.concurrencyToken, value.reason), (_, value) => [value.productId]);

export const usePublishPrices = () =>
  usePricingMutation((request: PublishPricesRequest) => pricingApi.publish(request), result => result.items.map(item=>item.productId));
export function useProductPricingContext(productId?: string, enabled = true) {
  const businessId = useBusinessContextStore((state) => state.selectedBusinessId);
  return useQuery({
    queryKey: ["product-pricing", businessId, productId],
    queryFn: () => pricingApi.getProductContext(productId!),
    enabled: enabled && !!businessId && !!productId,
  });
}

export function useSavePreparedProductPrice() {
  return usePricingMutation(({ productId, request }: {
    productId: string;
    request: import("@/services/api/pricing").PublishProductPriceRequest;
  }) => pricingApi.savePreparedProduct(productId, request));
}

export function useProductPriceHistory(productId?: string, enabled = true, page = 1, pageSize = 5, activityType?:"Preparation"|"Publication") {
  const businessId = useBusinessContextStore((state) => state.selectedBusinessId);
  return useQuery({
    queryKey: ["product-price-history", businessId, productId, page, pageSize, activityType],
    queryFn: () => pricingApi.getProductHistory(productId!, page, pageSize, activityType),
    enabled: enabled && !!businessId && !!productId,
  });
}
