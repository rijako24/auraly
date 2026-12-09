export function isOrderRecoveryWorkspace(href: string): boolean {
  const params = new URL(href).searchParams;
  return params.get("workspace") === "orders" || Boolean(params.get("recoverOrder")?.trim());
}

export function consumeOrderRecoveryUrl(href: string): {
  orderId: string | null;
  nextUrl: string;
} {
  const url = new URL(href);
  const orderId = url.searchParams.get("recoverOrder")?.trim() || null;
  url.searchParams.delete("recoverOrder");
  return {
    orderId,
    nextUrl: `${url.pathname}${url.search}${url.hash}`,
  };
}
export function buildOrderRecoveryUrl(orderId: string): string {
  const params = new URLSearchParams({ recoverOrder: orderId });
  return `/pos?${params}`;
}
