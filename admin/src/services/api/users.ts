import { ApiClientError, apiClient, withPagedDefaults } from "./client";
import { PagedResponse, PagedRequest } from "@/types/api";
import { AppUser } from "@/types/entities";

export interface CreateUserInput {
  username: string;
  email: string;
  password: string;
  firstName: string;
  lastName: string;
  phoneNumber: string | null;
  partyId?: string | null;
  roles?: Array<{ roleId: string; businessId?: string | null }>;
}

export type UserAccessRoleOption = {
  roleId: string;
  name: string;
  description?: string | null;
  isActive: boolean;
  isPlatform: boolean;
  createAt: string[];
  assignAt: string[];
  removeAt: string[];
  canRemoveTenantWide: boolean;
};

async function saveUserAccess<T>(request: Promise<T>): Promise<T> {
  try {
    return await request;
  } catch (error) {
    if (error instanceof ApiClientError && [400, 403, 409].includes(error.statusCode)) {
      const title = error.problemTitle?.trim();
      if (error.message === "No fue posible completar la solicitud." && title &&
          !["Forbidden", "Bad Request", "Conflict", "One or more validation errors occurred."].includes(title))
        throw new ApiClientError(title, error.statusCode, error.errors, error.code, error.problemTitle);
      if (error.statusCode === 403 && error.message === "No fue posible completar la solicitud.")
        throw new ApiClientError("Tu cuenta no tiene permiso para guardar este acceso.", error.statusCode, error.errors, error.code);
    }
    throw error;
  }
}

export const usersApi = {
  list: (params?: Partial<PagedRequest> & { tenantId?: string }) =>
    apiClient.get<PagedResponse<AppUser>>("/users", withPagedDefaults(params)),
  getById: (id: string) => apiClient.get<AppUser>(`/users/${id}`),
  accessRoleOptions: (userId?: string, signal?: AbortSignal) =>
    apiClient.get<UserAccessRoleOption[]>("/users/access-role-options", { userId }, { cache: "no-store", signal }),
  create: (data: CreateUserInput) => saveUserAccess(apiClient.post<AppUser>("/users", data)),
  update: (id: string, data: Partial<AppUser>) => apiClient.put<AppUser>(`/users/${id}`, data),
  resetPassword: (id: string, password: string) => apiClient.post(`/users/${id}/reset-password`, { password }),
  deactivate: (id: string) => apiClient.post(`/users/${id}/deactivate`, {}),
  activate: (id: string) => apiClient.post(`/users/${id}/activate`, {}),
  updateRoleAssignments: (userId: string, changes: {
    add: Array<{ roleId: string; businessId: string | null }>;
    remove: Array<{ roleId: string; businessId: string | null }>;
  }) => saveUserAccess(apiClient.put<AppUser>(`/users/${userId}/roles`, changes)),
};
