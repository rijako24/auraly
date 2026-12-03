const menuCodePattern = /^[a-f0-9]{32}$/i;
const guidPattern = /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/i;
const orderNumberPattern = /^PED(?:0[1-9]|[1-9][0-9]{1,7})-[0-9]{8}$/;
const scopeKeys = ["orderId", "tenantId", "businessId"] as const;
type OrderScope = Record<(typeof scopeKeys)[number], string>;

export function isPublicRestaurantPath(pathname: string): boolean {
  return pathname.startsWith("/m/") || pathname.startsWith("/p/");
}

function encodeHex(hex: string): string {
  const bytes = hex.match(/../g)!.map(pair => Number.parseInt(pair, 16));
  return btoa(String.fromCharCode(...bytes)).replaceAll("+", "-").replaceAll("/", "_").replace(/=+$/, "");
}

function decodeHex(value: string, byteCount: number): string | null {
  if (value.length !== Math.ceil(byteCount * 8 / 6) || !/^[a-z0-9_-]+$/i.test(value)) return null;
  const bytes = atob(value.replaceAll("-", "+").replaceAll("_", "/"));
  const hex = Array.from(bytes, byte => byte.charCodeAt(0).toString(16).padStart(2, "0")).join("");
  return encodeHex(hex) === value ? hex : null;
}

export function compactRestaurantMenuCode(code: string): string | null {
  return menuCodePattern.test(code) ? encodeHex(code) : null;
}

export function readRestaurantMenuCode(code: string): string | null {
  return decodeHex(code, 16);
}

export function buildRestaurantStaffOrderPath(orderNumber: string, scope: OrderScope): string | null {
  const ids = scopeKeys.map(key => scope[key]);
  if (!isRestaurantOrderNumber(orderNumber) || !ids.every(id => guidPattern.test(id))) return null;
  return `/p/${encodeURIComponent(orderNumber)}/${encodeHex(ids.join("").replaceAll("-", ""))}`;
}

export function isRestaurantOrderNumber(orderNumber: string): boolean {
  return orderNumberPattern.test(orderNumber);
}

export function readRestaurantOrderScope(value: string): URLSearchParams | null {
  const hex = decodeHex(value, 48);
  if (!hex) return null;
  const detail = new URLSearchParams();
  scopeKeys.forEach((key, index) => {
    const id = hex.slice(index * 32, (index + 1) * 32);
    detail.set(key, `${id.slice(0, 8)}-${id.slice(8, 12)}-${id.slice(12, 16)}-${id.slice(16, 20)}-${id.slice(20)}`);
  });
  return detail;
}
