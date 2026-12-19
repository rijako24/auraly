"use client";

import { useSearchParams } from "next/navigation";
import { Suspense, useState } from "react";
import { BookOpen, Globe2, Settings2, Warehouse } from "lucide-react";
import { GeographyMaster } from "@/components/masters/geography-master";
import { WarehouseMaster } from "@/components/inventory/warehouse-master";
import { InventoryReasonMaster } from "@/components/inventory/inventory-reason-master";
import { VatMaster } from "@/components/products/vat-master";
import { ProductCategoriesMaster } from "@/components/products/product-categories-master";
import { PaymentMethodsMaster } from "@/components/masters/payment-methods-master";
import { useReferenceOptions } from "@/hooks/use-reference-options";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { useAuthStore } from "@/stores/auth-store";
import { useBusinessContextStore } from "@/stores/business-context-store";
import { useTenantContextStore } from "@/stores/tenant-context-store";

type Section = "geography" | "products" | "warehouses" | "reasons" | "taxes" | "payments";
const sections = [
  { id: "geography", label: "Ubicación", detail: "Países, departamentos y ciudades", icon: Globe2 },
  { id: "products", label: "Productos", detail: "Áreas, líneas, grupos y subgrupos", icon: BookOpen },
  { id: "warehouses", label: "Bodegas", detail: "Existencias, negativos y costos", icon: Warehouse },
  { id: "reasons", label: "Motivos", detail: "Inventario, entregas y devoluciones", icon: Settings2 },
  { id: "taxes", label: "IVA", detail: "Tarifas de compra y venta", icon: Settings2 },
  { id: "payments", label: "Formas de pago", detail: "Tipos, usos y cuentas", icon: Settings2 },
] as const;

export default function MastersPage() {
  return <Suspense fallback={<p>Cargando maestros…</p>}><MastersWorkspace /></Suspense>;
}

function MastersWorkspace() {
  const reasonOperation = useSearchParams().get("reasonOperation") ?? "";
  const permissions = useAuthStore((state) => new Set(state.user?.permissions ?? []));
  const [section, setSection] = useState<Section>(reasonOperation ? "reasons" : "geography");

  const tenantId = useTenantContextStore(state => state.selectedTenantId);
  const businessId = useBusinessContextStore(state => state.selectedBusinessId);

  return <div className="mx-auto max-w-7xl space-y-6">
    <header className="rounded-3xl bg-gradient-to-r from-slate-950 to-teal-950 p-7 text-white"><p className="text-sm font-bold uppercase tracking-[.15em] text-teal-300">Configuración central</p><h1 className="mt-2 text-3xl font-black">Maestros de Auraly</h1><p className="mt-2 max-w-3xl text-sm text-slate-300">Configura catálogos compartidos. La facturación electrónica tiene su propio módulo por su vigencia y asignación a equipos.</p></header>
    <nav className="grid gap-3 sm:grid-cols-2 xl:grid-cols-5">{sections.map((item) => <button key={item.id} onClick={() => setSection(item.id)} className={`flex items-center gap-3 rounded-2xl border p-4 text-left transition ${section === item.id ? "border-primary bg-primary/5 shadow-sm" : "bg-card hover:bg-muted/40"}`}><span className="rounded-xl bg-primary/10 p-2 text-primary"><item.icon className="h-5 w-5" /></span><span><b className="block">{item.label}</b><small className="text-muted-foreground">{item.detail}</small></span></button>)}</nav>
    {section === "payments" && <PaymentMethodsMaster canManage={permissions.has("catalog.update")} />}
    {section === "geography" && <GeographyMaster canManage={permissions.has("masters.geography.manage")} />}
    {section === "products" && <ProductCategoriesMaster canManage={permissions.has("products.update")} />}
    {section === "warehouses" && <WarehouseMaster canManage={permissions.has("inventory.warehouses.manage")} />}
    {section === "reasons" && tenantId && businessId &&
      <Reasons initialOperation={reasonOperation} key={tenantId + "/" + businessId} tenantId={tenantId} businessId={businessId}
        canManageInventory={permissions.has("inventory.reasons.manage")} />}
    {section === "taxes" && <VatMaster canManage={permissions.has("catalog.update") || permissions.has("products.update")} />}
  </div>;
}

function Reasons({ tenantId, businessId, canManageInventory, initialOperation }: {
  initialOperation: string;
  tenantId: string; businessId: string; canManageInventory: boolean;
}) {
  const inventory = useReferenceOptions("inventory-operation-type");
  const other = useReferenceOptions("business-reason-operation");
  const [operation, setOperation] = useState(initialOperation);
  const [saving, setSaving] = useState(false);
  if (inventory.isError || other.isError) return <p role="alert">No se pudieron cargar las operaciones de los motivos.</p>;
  if (inventory.isPending || other.isPending) return <p role="status">Cargando operaciones…</p>;
  const options = [
    ...inventory.data.filter(item => item.code !== "GoodsReceipt"),
    ...other.data.filter(item => item.code !== "CashIn" && item.code !== "CashOut"),
  ];
  const selected = options.find(item => item.code === operation) ?? options[0];
  if (!selected) return <p role="status">No hay operaciones disponibles.</p>;
  return <div className="space-y-4">
    <div className="max-w-md space-y-1">
      <label htmlFor="reason-operation" className="text-sm font-medium">Operación</label>
      <Select value={selected.code} onValueChange={setOperation} disabled={saving}>
        <SelectTrigger id="reason-operation" className="w-full"><SelectValue /></SelectTrigger>
        <SelectContent>{options.map(item => <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}</SelectContent>
      </Select>
    </div>
    <InventoryReasonMaster key={selected.code} businessId={businessId} tenantId={tenantId} operationType={selected.code} canManage={canManageInventory} onSaving={setSaving} />
  </div>;
}
