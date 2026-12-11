import { apiClient, withPagedDefaults } from "./client";
import type { PagedRequest, PagedResponse } from "@/types/api";
import type { Business, BusinessAvailabilityBlock, BusinessAvailabilityBlockPayload, BusinessOrderWarehouse, WorkingHour } from "@/types/entities";

export type CreateBusinessRequest = Pick<
  Business,
  "name" | "description" | "address" | "phone" | "email" | "website" | "timeZone" | "sharesProductPrices" | "pointOfSaleMode" | "restaurantRequireWaiterCredential" | "restaurantRestrictTableToWaiter" | "restaurantSuggestedTipPercent" | "restaurantOrdersWhatsAppNumber"
> & {
  priceSourceBusinessId: string;
};

export interface BusinessPriceChannelImpact {
  confirmation: string | null;
  channels: { id: string; name: string; appliesAfter: boolean; losesLastSite: boolean }[];
}

export const businessesApi = {
  priceChannelImpact: (id: string, shared: boolean, active: boolean) =>
    apiClient.get<BusinessPriceChannelImpact>(`/businesses/${id}/price-channel-impact`, {shared, active}),
  list: (params?: Partial<PagedRequest>) =>
    apiClient.get<PagedResponse<Business>>(
      "/businesses",
      withPagedDefaults({ pageSize: 500, ...(params ?? {}) })
    ),
  getById: (id: string) => apiClient.get<Business>(`/businesses/${id}`),
  orderSalesWarehouses: (id: string, page: number, search: string) =>
    apiClient.get<PagedResponse<BusinessOrderWarehouse>>(
      `/businesses/${id}/order-sales-warehouses`, { page, search }),
  create: (data: CreateBusinessRequest) =>
    apiClient.post<Business>("/businesses", data),
  update: (id: string, data: Partial<Business> & { clearOrderSalesWarehouse?: boolean; priceChannelConfirmation?: string }) =>
    apiClient.put<Business>(`/businesses/${id}`, data),
  delete: (id: string) => apiClient.delete(`/businesses/${id}`),
  getWorkingHours: (id: string) =>
    apiClient.get<WorkingHour[]>(`/businesses/${id}/working-hours`),
  updateWorkingHours: (id: string, workingHours: WorkingHour[]) =>
    apiClient.put<WorkingHour[]>(`/businesses/${id}/working-hours`, {
      workingHours,
    }),
  listAvailabilityBlocks: (id: string, params?: { startDate?: string; endDate?: string }) =>
    apiClient.get<BusinessAvailabilityBlock[]>(`/businesses/${id}/availability-blocks`, params),
  createAvailabilityBlock: (id: string, data: BusinessAvailabilityBlockPayload) =>
    apiClient.post<BusinessAvailabilityBlock>(`/businesses/${id}/availability-blocks`, data),
  updateAvailabilityBlock: (id: string, blockId: string, data: BusinessAvailabilityBlockPayload) =>
    apiClient.put<BusinessAvailabilityBlock>(`/businesses/${id}/availability-blocks/${blockId}`, data),
  deleteAvailabilityBlock: (id: string, blockId: string) =>
    apiClient.delete(`/businesses/${id}/availability-blocks/${blockId}`),
};
