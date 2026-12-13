type WorkspaceSynchronizationData = {
  stream?: string;
  Stream?: string;
  orderClaimId?: string;
  OrderClaimId?: string;
  tenantId?: string;
  TenantId?: string;
  businessId?: string;
  BusinessId?: string;
};

type WorkspaceSynchronizationEnvelope = {
  type?: string;
  data?: WorkspaceSynchronizationData | string;
};

export function readWorkspaceInvalidation(raw: string) {
  try {
    const envelope = JSON.parse(raw) as WorkspaceSynchronizationEnvelope;
    if (envelope.type !== "message") return null;
    const data = typeof envelope.data === "string"
      ? JSON.parse(envelope.data) as WorkspaceSynchronizationData
      : envelope.data;
    const stream = data?.stream ?? data?.Stream;
    return stream ? {
      stream, orderClaimId: data?.orderClaimId ?? data?.OrderClaimId ?? null,
      tenantId: data?.tenantId ?? data?.TenantId,
      businessId: data?.businessId ?? data?.BusinessId,
    } : null;
  } catch {
    return null;
  }
}

export function workspaceSynchronizationMessage(raw: string) {
  const notice = readWorkspaceInvalidation(raw);
  return notice && { stream: notice.stream, orderClaimId: notice.orderClaimId };
}

export function workspaceSynchronizationStream(raw: string): string | null {
  return readWorkspaceInvalidation(raw)?.stream ?? null;
}
export function shouldReconnectWorkspacePolicy(status?: number) {
  return status !== 401 && status !== 403;
}

export function isWorkspacePolicySynchronizationMessage(raw: string) {
  return workspaceSynchronizationStream(raw) === "Configuration";
}
