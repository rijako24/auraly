"use client";

import { keepPreviousData, useInfiniteQuery, useMutation, useQuery, useQueryClient, type QueryClient } from "@tanstack/react-query";
import { useEffect, useState } from "react";
import {
  goodsReceiptsApi, type GoodsReceiptPage, type GoodsReceiptStatus, type SaveGoodsReceiptDraftRequest,
} from "@/services/api/goods-receipts";
import { useBusinessContextStore } from "@/stores/business-context-store";

export function useGoodsReceiptOptions(enabled = true) {
  const businessId = useBusinessContextStore((state) => state.selectedBusinessId);
  return useQuery({
    queryKey: ["goods-receipt-options", businessId],
    queryFn: goodsReceiptsApi.options,
    enabled: enabled && !!businessId,
  });
}

function hasPendingReceipts(page?: GoodsReceiptPage) {
  return page?.items.some(item => item.status === "Accepted" || item.correctionPending) ?? false;
}

export function useGoodsReceipts(params: {
  page: number; pageSize: number; search?: string; status?: GoodsReceiptStatus;
}) {
  const businessId = useBusinessContextStore((state) => state.selectedBusinessId);
  return useQuery({
    queryKey: ["goods-receipts", businessId, params],
    queryFn: () => goodsReceiptsApi.list(params),
    enabled: !!businessId,
    // A completion notice may have arrived while this page was unmounted.
    refetchOnMount: query => hasPendingReceipts(query.state.data) ? "always" : true,
    placeholderData: keepPreviousData,
  });
}

export async function refreshPendingGoodsReceipts(client: QueryClient, businessId: string) {
  const list = client.getQueryCache().find<GoodsReceiptPage>({
    queryKey: ["goods-receipts", businessId], type: "active", exact: false,
  });
  if (!list) return;
  // Acceptance and push can race. Let the current read settle before deciding
  // whether the visible page still has any pending receipts.
  if (list.state.fetchStatus === "fetching" && list.promise)
    await Promise.allSettled([list.promise]);
  if (list.isActive() && list.state.status === "success" && hasPendingReceipts(list.state.data))
    await client.refetchQueries({ queryKey: list.queryKey, exact: true, type: "active" }, { cancelRefetch: false });
}

export function useGoodsReceiptProducts(
  supplierId?: string, search?: string, includeUnassociated = false,
) {
  const businessId = useBusinessContextStore((state) => state.selectedBusinessId);
  const requestedSearch = search?.trim() ?? "";
  const [normalizedSearch, setNormalizedSearch] = useState("");
  useEffect(() => {
    const timeout = window.setTimeout(() => setNormalizedSearch(requestedSearch), 250);
    return () => window.clearTimeout(timeout);
  }, [requestedSearch]);
  return useInfiniteQuery({
    queryKey: ["goods-receipt-products", businessId, supplierId, normalizedSearch, includeUnassociated],
    queryFn: ({ pageParam }) => goodsReceiptsApi.products(
      supplierId!, normalizedSearch, includeUnassociated, pageParam, 10,
    ),
    initialPageParam: 1,
    getNextPageParam: (lastPage) =>
      lastPage.page < lastPage.totalPages ? lastPage.page + 1 : undefined,
    enabled: !!businessId && !!supplierId && normalizedSearch.length > 0,
  });
}

export function useAssociateGoodsReceiptProduct() {
  const client = useQueryClient();
  const businessId = useBusinessContextStore((state) => state.selectedBusinessId);
  return useMutation({
    mutationFn: goodsReceiptsApi.associateProduct,
    onSuccess: () => client.invalidateQueries({
      queryKey: ["goods-receipt-products", businessId],
    }),
  });
}

export function useSaveGoodsReceiptDraft() {
  const client = useQueryClient();
  const businessId = useBusinessContextStore((state) => state.selectedBusinessId);
  return useMutation({
    mutationFn: (request: SaveGoodsReceiptDraftRequest) => goodsReceiptsApi.saveDraft(request),
    onSuccess: (draft) => {
      client.setQueryData(["goods-receipt-draft", businessId, draft.draftId], draft);
      client.invalidateQueries({ queryKey: ["goods-receipts", businessId] });
    },
  });
}

export function useDeleteGoodsReceiptDraft() {
  const client = useQueryClient();
  const businessId = useBusinessContextStore((state) => state.selectedBusinessId);
  return useMutation({
    mutationFn: ({ draftId, concurrencyToken }: { draftId: string; concurrencyToken: string }) =>
      goodsReceiptsApi.deleteDraft(draftId, concurrencyToken),
    onSuccess: () => client.invalidateQueries({ queryKey: ["goods-receipts", businessId] }),
  });
}

export function useConfirmGoodsReceipt() {
  const client = useQueryClient();
  const businessId = useBusinessContextStore((state) => state.selectedBusinessId);
  return useMutation({
    mutationFn: goodsReceiptsApi.confirm,
    onSuccess: () => {
      client.invalidateQueries({ queryKey: ["goods-receipts", businessId] });
      client.invalidateQueries({ queryKey: ["payables", businessId] });
      client.invalidateQueries({ queryKey: ["pricing", businessId] });
    },
  });
}
