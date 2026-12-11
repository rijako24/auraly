"use client";

import { useEffect, useRef, useState } from "react";
import { toast } from "sonner";
import { Button } from "@/components/ui/button";
import { FormattedNumberInput } from "@/components/ui/formatted-number-input";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { useAssociateGoodsReceiptProduct } from "@/hooks/use-goods-receipts";
import type { GoodsReceiptProduct } from "@/services/api/goods-receipts";

export function SupplierProductAssociation({ supplierId, product, onCancel, onAssociated }: {
  supplierId: string;
  product: GoodsReceiptProduct;
  onCancel: () => void;
  onAssociated: (product: GoodsReceiptProduct) => void;
}) {
  const [code, setCode] = useState(product.productCode);
  const [presentation, setPresentation] = useState(product.purchasePresentationName || "Unidad");
  const [units, setUnits] = useState(product.unitsPerPresentation || 1);
  const onAssociatedRef = useRef(onAssociated);
  useEffect(() => { onAssociatedRef.current = onAssociated; }, [onAssociated]);
  const mutation = useAssociateGoodsReceiptProduct();

  function associate() {
    mutation.mutate({ supplierId, productId: product.productId, supplierProductCode: code.trim() || null,
      isPrimary: false, purchasePresentationName: presentation.trim(), unitsPerPresentation: units }, {
      onSuccess: (associated) => {
        toast.success(`${associated.name} quedó asociado al proveedor.`);
        onAssociatedRef.current(associated);
      },
      onError: () => toast.error("No fue posible asociar el producto al proveedor."),
    });
  }

  return <section className="space-y-4 rounded-xl border border-primary/20 bg-primary/5 p-4">
    <div>
      <h3 className="font-semibold">Asociar producto al proveedor</h3>
      <p className="mt-1 text-sm text-muted-foreground">{product.name} aún no pertenece al catálogo de este proveedor.</p>
    </div>
    <label className="block space-y-1.5"><Label asChild><span>Código utilizado por el proveedor</span></Label>
      <Input value={code} onChange={(event) => setCode(event.target.value)} placeholder="Opcional" maxLength={80} autoFocus />
    </label>
    <div className="grid gap-4 sm:grid-cols-2">
      <label className="block space-y-1.5"><Label asChild><span>Presentación de compra</span></Label>
        <Input value={presentation} onChange={(event) => setPresentation(event.target.value)} placeholder="Caja, paquete, unidad..." maxLength={80} />
      </label>
      <label className="block space-y-1.5"><Label asChild><span>Unidades por presentación</span></Label>
        <FormattedNumberInput maximumFractionDigits={6} ariaLabel="Unidades por presentación" value={units || ""}
          onValueChange={(amount) => setUnits(amount ?? 0)} />
      </label>
    </div>
    <div className="flex flex-wrap justify-end gap-2">
      <Button type="button" variant="outline" disabled={mutation.isPending} onClick={onCancel}>Cancelar</Button>
      <Button type="button" disabled={mutation.isPending || !presentation.trim() || units <= 0} onClick={associate}>Asociar y agregar</Button>
    </div>
  </section>;
}
