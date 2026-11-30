"use client";

import { useRouter } from "next/navigation";

import { DailyRouteApp } from "@/components/orders/daily-route-app";
import { PageError } from "@/components/ui/page-error";
import { useBusinessContextStore } from "@/stores/business-context-store";

export default function MyRoutesPage() {
  const router = useRouter();
  const business = useBusinessContextStore((state) =>
    state.businesses.find(item => item.businessId === state.selectedBusinessId));

  if (!business)
    return <PageError message="Selecciona una sede para consultar tus rutas." />;

  return (
    <DailyRouteApp
      key={`${business.businessId}:${business.orderSalesWarehouse?.warehouseId ?? ""}`}
      businessId={business.businessId}
      businessName={business.name}
      workspace={business.orderSalesWarehouse ?? null}
      onAdministrative={() => router.push("/dashboard/orders")}
    />
  );
}
