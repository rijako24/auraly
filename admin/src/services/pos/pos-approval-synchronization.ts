import { readWorkspaceInvalidation } from "./pos-workspace-synchronization";

export function shouldMaintainApprovalRealtimeConnection(
  visibilityState: DocumentVisibilityState,
) {
  return visibilityState === "visible";
}

export function dashboardSynchronizationStream(raw: string, scope?: { tenantId: string; businessId: string }) {
  const notice = readWorkspaceInvalidation(raw);
  if (notice?.stream === "Approvals") return notice.stream;
  if ((notice?.stream === "GoodsReceipts" || notice?.stream === "ManualVouchers") && scope &&
      notice.tenantId === scope.tenantId && notice.businessId === scope.businessId) return notice.stream;
  return null;
}

// A push received during the status request may be newer than that response.
// Keep one follow-up read without issuing parallel requests or polling.
export function createApprovalRefresh(read: () => Promise<void>) {
  let active = true;
  let reading = false;
  let pending = false;

  return {
    async notify() {
      if (!active) return;
      pending = true;
      if (reading) return;
      reading = true;
      try {
        while (active && pending) {
          pending = false;
          await read();
        }
      } finally {
        reading = false;
      }
    },
    dispose() {
      active = false;
      pending = false;
    },
  };
}
