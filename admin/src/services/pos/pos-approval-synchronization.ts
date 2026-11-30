type WebPubSubEnvelope = {
  type?: string;
  data?: { stream?: string; Stream?: string } | string;
};

export function shouldMaintainApprovalRealtimeConnection(
  visibilityState: DocumentVisibilityState,
) {
  return visibilityState === "visible";
}

export function isApprovalSynchronizationMessage(raw: string) {
  try {
    const envelope = JSON.parse(raw) as WebPubSubEnvelope;
    const data = typeof envelope.data === "string"
      ? JSON.parse(envelope.data) as { stream?: string; Stream?: string }
      : envelope.data;
    return envelope.type === "message" && (data?.stream ?? data?.Stream) === "Approvals";
  } catch {
    return false;
  }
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
