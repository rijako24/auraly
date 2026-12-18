"use client";

import { forwardRef, useEffect, useImperativeHandle, useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { PartyRoleSelect } from "@/components/parties/party-role-select";
import { productsApi } from "@/services/api/products";
import { useBusinessContextStore } from "@/stores/business-context-store";

export interface ProductSupplierEditorValue {
  supplierId: string;
  identification: string;
  name: string;
  supplierProductCode: string | null;
}
export interface ProductSupplierEditorDraft { supplierId: string; selectedSupplier: { name: string; identification: string } | null; supplierProductCode: string }
export interface ProductSupplierEditorHandle { getValue: () => ProductSupplierEditorValue; validate: () => void }

export const ProductSupplierEditor = forwardRef<ProductSupplierEditorHandle, {
  embedded?: boolean;
  productId: string;
  initialDraft?: ProductSupplierEditorDraft;
  onDraftChange?: (draft: ProductSupplierEditorDraft) => void;
}>(function ProductSupplierEditor({ productId, embedded = false, initialDraft, onDraftChange }, ref) {
  const businessId = useBusinessContextStore((state) => state.selectedBusinessId);
  const [supplierId, setSupplierId] = useState("");
  const [selectedSupplier, setSelectedSupplier] = useState<{ name: string; identification: string } | null>(null);
  const [supplierProductCode, setSupplierProductCode] = useState("");
  const [validationError, setValidationError] = useState<string>();

  const catalogProduct = useQuery({
    queryKey: ["catalog-product", businessId, productId],
    queryFn: () => productsApi.getCatalog(productId),
    enabled: !!businessId,
  });

  useEffect(() => {
    if (initialDraft) return;
    const primary = catalogProduct.data?.suppliers?.find((supplier) => supplier.isPrimary)
      ?? catalogProduct.data?.suppliers?.[0];
    if (!primary) return;
    setSupplierId(primary.supplierId);
    setSelectedSupplier({ name: primary.name, identification: primary.identification });
    setSupplierProductCode(primary.supplierProductCode ?? "");
  }, [catalogProduct.data, initialDraft]);
  useEffect(() => {
    if (!initialDraft) return;
    setSupplierId(initialDraft.supplierId);
    setSelectedSupplier(initialDraft.selectedSupplier);
    setSupplierProductCode(initialDraft.supplierProductCode);
  }, [initialDraft]);
  useEffect(() => { onDraftChange?.({ supplierId, selectedSupplier, supplierProductCode }); }, [onDraftChange, selectedSupplier, supplierId, supplierProductCode]);

  useEffect(() => {
    if (initialDraft || !supplierId || !catalogProduct.data) return;
    const current = catalogProduct.data.suppliers?.find((supplier) => supplier.supplierId === supplierId);
    setSupplierProductCode(current?.supplierProductCode ?? "");
  }, [catalogProduct.data, initialDraft, supplierId]);

  useImperativeHandle(ref, () => ({
    getValue: () => {
      if (!supplierId) throw new Error("Selecciona el proveedor principal del producto.");
      if (!selectedSupplier) throw new Error("El proveedor seleccionado ya no está disponible.");
      return {
        supplierId,
        identification: selectedSupplier.identification,
        name: selectedSupplier.name,
        supplierProductCode: supplierProductCode.trim() || null,
      };
    },
    validate: () => {
      if (!supplierId) {
        const message = "Selecciona el proveedor principal del producto.";
        setValidationError(message);
        throw new Error(message);
      }
      setValidationError(undefined);
    },
  }), [selectedSupplier, supplierId, supplierProductCode]);

  return <section className={`space-y-4 ${embedded ? "" : "rounded-xl border bg-muted/15 p-4"}`}>
    <div className="grid items-start gap-4 md:grid-cols-2">
      <div className="space-y-2">
        <Label>Proveedor <span className="text-destructive">*</span></Label>
        <PartyRoleSelect role="Supplier" value={supplierId} placeholder="Busca un proveedor"
          preload
          selectedOption={selectedSupplier ? { value: supplierId, label: selectedSupplier.name, description: selectedSupplier.identification } : null}
          onResolved={(party) => setSelectedSupplier({ name: party.displayName, identification: party.identification ?? "" })}
          onChange={(value, party) => { setSupplierId(value); if (party) setSelectedSupplier({ name: party.displayName, identification: party.identification ?? "" }); setValidationError(undefined); }}/>
        {validationError && !supplierId && <p className="text-sm text-destructive">{validationError}</p>}
        <p className="text-xs text-muted-foreground">Al guardar, este proveedor queda como el principal del producto.</p>
      </div>

      <div className="space-y-2">
        <Label>Código usado por el proveedor</Label>
        <Input value={supplierProductCode} maxLength={80} onChange={(event) => setSupplierProductCode(event.target.value)} placeholder="Opcional" />
      </div>
    </div>
  </section>;
});
