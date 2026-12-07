import { apiClient } from "./client";
import type { PosCashMovementDirection, PosCashMovementReason } from "@/services/pos/pos-edge-client";

export type CashMovementDirection = PosCashMovementDirection;

export interface CashMovementReasonDraft extends Pick<PosCashMovementReason,
  "reasonId" | "businessId" | "code" | "name" | "direction" | "counterpartAccountingCategory" |
  "defaultCostCenterId" | "requiresReference" | "isActive"> {
  counterpartAccountId: string | null;
}

export interface CashMovementReason extends PosCashMovementReason, CashMovementReasonDraft {
  effectiveAccountId: string | null;
  isAccountingRequired: boolean;
}

const path = "/commerce/v1/work-sessions/cash-reasons";

export const cashMovementReasonsApi = {
  list: (businessId: string) => apiClient.get<CashMovementReason[]>(path, { businessId }),
  save: (draft: CashMovementReasonDraft) => apiClient.put<CashMovementReason>(`${path}/${draft.reasonId}`, draft),
};
