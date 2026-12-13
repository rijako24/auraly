import { apiClient } from "./client";

export const workSessionsApi = {
  currentOrOpen: (businessId: string, costCenterId: string) =>
    apiClient.post<{ workSessionId: string }>("/commerce/v1/work-sessions/current", {
      businessId,
      costCenterId,
      warehouseId: null,
      deviceId: null,
    }),
};
