"use client";

import { useQuery } from "@tanstack/react-query";
import { rolesApi, usersApi } from "@/services/api";
import { useBusinessContextStore } from "@/stores/business-context-store";
import { useTenantContextStore } from "@/stores/tenant-context-store";
import { useAuthStore } from "@/stores/auth-store";
import type { PagedRequest } from "@/types/api";

export const roleKeys = {
  all: ["roles"] as const,
  lists: () => [...roleKeys.all, "list"] as const,
  list: (params?: Partial<PagedRequest>) => [...roleKeys.lists(), params] as const,
  details: () => [...roleKeys.all, "detail"] as const,
  detail: (id: string) => [...roleKeys.details(), id] as const,
};

export function useRoles(params?: Partial<PagedRequest>, enabled = true) {
  return useQuery({
    queryKey: roleKeys.list(params),
    queryFn: () => rolesApi.list(params),
    enabled,
  });
}

export function useRole(id: string) {
  return useQuery({
    queryKey: roleKeys.detail(id),
    queryFn: () => rolesApi.getById(id),
    enabled: !!id,
  });
}

export function useUserAccessRoleOptions(userId: string | undefined, enabled = true) {
  const tenantId = useTenantContextStore(state => state.selectedTenantId);
  const businessId = useBusinessContextStore(state => state.selectedBusinessId);
  const actorId = useAuthStore(state => state.user?.userId);
  return useQuery({
    queryKey: [...roleKeys.all, "user-access", tenantId, businessId, actorId, userId],
    queryFn: ({ signal }) => usersApi.accessRoleOptions(userId, signal),
    enabled,
  });
}
