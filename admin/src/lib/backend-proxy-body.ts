type BinaryRequest = Pick<Request, "arrayBuffer"> & Partial<Pick<Request, "body">>;

export class BackendProxyBodyLimitError extends Error {}

export async function readBackendProxyBody(
  request: BinaryRequest,
  method: string,
  byteLimit?: number,
): Promise<ArrayBuffer | undefined> {
  if (method === "GET" || method === "HEAD") return undefined;

  if (byteLimit !== undefined && request.body) {
    const data = new Uint8Array(byteLimit);
    let length = 0;
    const reader = request.body.getReader();
    try {
      for (;;) {
        const { value, done } = await reader.read();
        if (done) return length === 0 ? undefined : data.buffer.slice(0, length);
        if (length + value.byteLength > byteLimit) {
          void reader.cancel().catch(() => undefined);
          throw new BackendProxyBodyLimitError("El cuerpo de la solicitud supera el límite permitido.");
        }
        data.set(value, length);
        length += value.byteLength;
      }
    } finally {
      reader.releaseLock();
    }
  }

  const body = await request.arrayBuffer();
  return body.byteLength === 0 ? undefined : body;
}
