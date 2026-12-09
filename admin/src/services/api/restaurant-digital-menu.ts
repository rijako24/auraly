import { apiClient } from "./client";

export type RestaurantDigitalMenuConfiguration = {
  publicCode: string;
  title: string;
  introduction: string | null;
  isPublished: boolean;
  rowVersion: string;
  acceptPickupOrders?: boolean;
  acceptDeliveryOrders?: boolean;
  coverMediaRef?: string | null;
  contentBusinessId?: string | null;
  siteBusinessIds?: string[] | null;
  optionProducts?: { productId: string; name: string }[] | null;
  products: RestaurantDigitalMenuSelectedProduct[];
};

export type RestaurantDigitalMenuSelectedProduct = {
  productId: string;
  productName: string;
  productCode: string;
  publicDescription: string | null;
  optionGroups?: RestaurantMenuOptionGroup[] | null;
};

export type RestaurantMenuOptionGroup = {
  groupId: string;
  name: string;
  minimum: number;
  maximum: number;
  productIds: string[];
};

type PublicRestaurantMenuOptionGroup = Omit<RestaurantMenuOptionGroup, "productIds"> & {
  options: { productId: string; name: string; referencePrice?: number; currencyCode?: string }[];
};

export type RestaurantDigitalMenuView = {
  title: string;
  introduction: string | null;
  categories: { categoryId: string; name: string; productCount: number }[];
  acceptPickupOrders?: boolean;
  acceptDeliveryOrders?: boolean;
  coverUrl?: string | null;
  logoUrl?: string | null;
  sites?: { publicCode: string; name: string; address: string | null }[] | null;
};

export type RestaurantDigitalMenuProduct = {
  productId: string;
  name: string;
  description: string | null;
  price: number;
  currencyCode: string;
  imageUrl: string | null;
  canOrder?: boolean;
  allowsFractionalSale?: boolean;
  optionGroups?: PublicRestaurantMenuOptionGroup[] | null;
};

export type RestaurantDigitalMenuProductPage = {
  items: RestaurantDigitalMenuProduct[];
  hasMore: boolean;
};

export const restaurantDigitalMenuApi = {
  configuration: async () => (await apiClient.get<RestaurantDigitalMenuConfiguration | null>(
    "/commerce/v1/restaurant/digital-menu", undefined,
    { cache: "no-store" })) ?? null,
  save: (request: { title: string; introduction: string | null;
    isPublished: boolean; rowVersion: string | null;
    acceptPickupOrders?: boolean; acceptDeliveryOrders?: boolean;
    coverMediaRef?: string; clearCover?: boolean;
    siteBusinessIds?: string[];
    products: Pick<RestaurantDigitalMenuSelectedProduct, "productId" | "publicDescription" | "optionGroups">[] }) =>
    apiClient.put<RestaurantDigitalMenuConfiguration>(
      "/commerce/v1/restaurant/digital-menu", request),
  preview: () => apiClient.get<RestaurantDigitalMenuView>(
    "/commerce/v1/restaurant/digital-menu/preview", undefined,
    { cache: "no-store" }),
  previewProducts: (categoryId: string | null, search: string, page: number, signal: AbortSignal) =>
    apiClient.get<RestaurantDigitalMenuProductPage>(
      "/commerce/v1/restaurant/digital-menu/preview/products",
      { categoryId: categoryId ?? undefined, search: search || undefined, page }, { cache: "no-store", signal }),
  uploadCover: (file: File) => {
    const form = new FormData();
    form.append("file", file);
    return apiClient.postForm<{ coverMediaRef: string }>("/commerce/v1/restaurant/digital-menu/cover", form);
  },
};

export const publicRestaurantOrderMode = { pickup: 1, delivery: 2 } as const;
export type PublicRestaurantOrderMode = typeof publicRestaurantOrderMode[keyof typeof publicRestaurantOrderMode];

export type PublicRestaurantOrderLine = {
  productId: string;
  quantity: number;
  note: string | null;
  options?: PublicRestaurantOptionSelection[];
};

export type PublicRestaurantOptionSelection = { groupId: string; productId: string; quantity?: number };

export type PublicRestaurantQuote = {
  version: string;
  currency: string;
  total: number;
  lines: (PublicRestaurantOrderLine & { name: string; unitPrice: number; lineTotal: number; parentLine?: number | null })[];
};

export type PublicRestaurantOrderRequest = {
  mode: PublicRestaurantOrderMode;
  lines: PublicRestaurantOrderLine[];
  idempotencyKey: string;
  quoteVersion: string;
  name: string;
  phone: string;
  address: string | null;
};

export type PublicRestaurantOrderReceipt = {
  orderId: string;
  tenantId: string;
  businessId: string;
  orderNumber: string;
  whatsAppNumber: string;
  currency: string;
  total: number;
};

export function postPublicRestaurantOrder(code: string, mode: PublicRestaurantOrderMode,
  lines: PublicRestaurantOrderLine[], order?: PublicRestaurantOrderRequest, signal?: AbortSignal) {
  const path = `/api/public/v1/restaurant-menus/${encodeURIComponent(code)}/orders`;
  return fetch(order ? path : `${path}/quote`, {
    method: "POST",
    cache: "no-store",
    signal,
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(order ?? { mode, lines }),
  });
}
