type WorkspaceSynchronizationData = {
  stream?: string;
  Stream?: string;
  orderClaimId?: string;
  OrderClaimId?: string;
};

type WorkspaceSynchronizationEnvelope = {
  type?: string;
  data?: WorkspaceSynchronizationData | string;
};

export function workspaceSynchronizationMessage(raw: string): { stream: string; orderClaimId: string | null } | null {
  try {
    const envelope = JSON.parse(raw) as WorkspaceSynchronizationEnvelope;
    const data = typeof envelope.data === "string"
      ? JSON.parse(envelope.data) as WorkspaceSynchronizationData
      : envelope.data;
    const stream = data?.stream ?? data?.Stream;
    return envelope.type === "message" && stream ? {
      stream, orderClaimId: data?.orderClaimId ?? data?.OrderClaimId ?? null,
    } : null;
  } catch {
    return null;
  }
}

export function workspaceSynchronizationStream(raw: string): string | null {
  return workspaceSynchronizationMessage(raw)?.stream ?? null;
}
export function shouldReconnectWorkspacePolicy(status?: number) {
  return status !== 401 && status !== 403;
}

export function isWorkspacePolicySynchronizationMessage(raw: string) {
  return workspaceSynchronizationStream(raw) === "Configuration";
}
