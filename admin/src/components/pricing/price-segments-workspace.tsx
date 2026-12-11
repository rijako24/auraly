"use client";

import { PriceSegmentsManager } from "@/components/pricing/price-segments-manager";

import { useBusinessContextStore } from "@/stores/business-context-store";

export function PriceSegmentsWorkspace() {
  const businessId = useBusinessContextStore(state => state.selectedBusinessId);
  return <PriceSegmentsManager key={businessId} />;
}
