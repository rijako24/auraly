"use client";

import { Trash2 } from "lucide-react";
import { toast } from "sonner";
import { ProductPicker } from "@/components/products/product-picker";
import { Button } from "@/components/ui/button";
import { FormattedNumberInput } from "@/components/ui/formatted-number-input";
import { formatCurrency } from "@/lib/utils";
import type { InventoryProductItem } from "@/services/api/inventory";
import type { ProductCompositionCostPreview, ProductRecipeIngredient } from "@/services/api/product-recipes";

export function ProductRecipeFields({ businessId, lines, onChange, disabled = false, inputId, parentProductId,
  compositionKind = "Ingredients", preview, total, calculating = false }: {
  businessId: string; lines: ProductRecipeIngredient[];
  onChange: (lines: ProductRecipeIngredient[]) => void; disabled?: boolean; inputId: string; parentProductId?: string; compositionKind?: string;
  preview?: ProductCompositionCostPreview; total?: number | null; calculating?: boolean;
}) {
  const add = (item: InventoryProductItem, unitCostWithTax?: number | null) => {
    if (lines.some((line) => line.ingredientProductId === item.productId)) {
      toast.error("Este componente ya está en la lista.");
      return;
    }
    onChange([...lines, { ingredientProductId: item.productId, productCode: item.productCode,
      name: item.productName, baseUnitCode: item.unitCode, quantityPerUnit: 1, unitCostWithTax }]);
  };
  const costs = new Map(preview?.components?.map(line => [line.ingredientProductId, line]));
  const rows = lines.map(line => ({ ...line, ...costs.get(line.ingredientProductId) }));
  return <div className="space-y-4">
    <div className="max-w-xl rounded-xl border bg-muted/20 p-3"><ProductPicker businessId={businessId} ingredientOnly compositionKind={compositionKind}
      selectedProductIds={new Set(lines.map((line) => line.ingredientProductId))}
      excludedProductIds={new Set([...lines.map((line) => line.ingredientProductId), ...(parentProductId ? [parentProductId] : [])])}
      disabled={disabled} label={compositionKind === "Combo" ? "Agregar producto terminado" : "Agregar ingrediente"} inputId={inputId} onSelect={add} /></div>
    {rows.length ? <ProductRecipeCostTable lines={rows} total={preview?.costBasisAmount ?? total} calculating={calculating}
      disabled={disabled} onQuantityChange={(id, quantityPerUnit) => onChange(lines.map(line =>
        line.ingredientProductId === id ? { ...line, quantityPerUnit, componentCostWithTax: null } : line))}
      onRemove={id => onChange(lines.filter(line => line.ingredientProductId !== id))} />
      : <p className="rounded-xl border p-5 text-sm text-muted-foreground">Agrega los componentes que se consumen por una unidad del producto.</p>}
  </div>;
}

const recipeColumns = "sm:grid-cols-[minmax(0,1.6fr)_minmax(0,1.1fr)_minmax(0,1fr)_minmax(0,1fr)_2rem]";
const costLabel = (amount: number | null | undefined) => amount == null ? "No disponible" : formatCurrency(amount, "COP", 6);

export function ProductRecipeCostTable({ lines, total, calculating, disabled, onQuantityChange, onRemove }: {
  lines: ProductRecipeIngredient[]; total?: number | null; calculating?: boolean; disabled?: boolean;
  onQuantityChange?: (id: string, quantity: number) => void; onRemove?: (id: string) => void;
}) {
  return <div className="overflow-hidden rounded-xl border bg-background">
    <div role="table" aria-label="Costos de la composición" className="divide-y text-sm">
      <div role="row" className={`sr-only grid items-center gap-4 bg-muted/40 text-xs font-medium text-muted-foreground sm:not-sr-only sm:px-4 sm:py-3 ${recipeColumns}`}>
        <span role="columnheader">Componente</span>
        <span role="columnheader" className="text-right">Costo unitario con IVA</span>
        <span role="columnheader" className="text-right">Cantidad</span>
        <span role="columnheader" className="text-right">Costo de la cantidad</span>
        <span role="columnheader"><span className="sr-only">Acciones</span></span>
      </div>
      {lines.map(line => <div key={line.ingredientProductId} role="row" className={`grid grid-cols-2 items-start gap-x-3 gap-y-2 px-4 py-3 sm:items-center sm:gap-4 ${recipeColumns}`}>
        <div role="cell" className="col-span-2 col-start-1 row-start-1 min-w-0 pr-8 sm:col-span-1 sm:col-start-auto sm:row-start-auto sm:pr-0">
          <p className="break-words font-medium">{line.name}</p>
          {line.productCode && <p className="break-words text-xs text-muted-foreground">{line.productCode}</p>}
        </div>
        <div role="cell" className="col-start-1 row-start-2 tabular-nums sm:col-start-auto sm:row-start-auto sm:text-right">
          <p className="text-xs text-muted-foreground sm:hidden">Costo unitario con IVA</p>
          <p className="font-medium">{costLabel(line.unitCostWithTax)}{line.unitCostWithTax != null &&
            <span className="text-xs text-muted-foreground"> / {line.baseUnitCode}</span>}</p>
        </div>
        <div role="cell" className="row-start-2 col-start-2 tabular-nums sm:col-start-auto sm:row-start-auto sm:text-right">
          <p className="text-xs text-muted-foreground sm:hidden">Cantidad</p>
          <div className="flex items-center gap-2 sm:justify-end">
            {onQuantityChange ? <FormattedNumberInput maximumFractionDigits={6} ariaLabel={`Cantidad de ${line.name}`}
              className="h-9 w-full min-w-0 text-right" value={line.quantityPerUnit || ""} disabled={disabled}
              onValueChange={amount => onQuantityChange(line.ingredientProductId, amount ?? 0)} />
              : <span>{line.quantityPerUnit.toLocaleString("es-CO", { maximumFractionDigits: 6 })}</span>}
            <span className="text-xs text-muted-foreground">{line.baseUnitCode}</span>
          </div>
        </div>
        <div role="cell" className="col-span-2 col-start-1 row-start-3 tabular-nums sm:col-span-1 sm:col-start-auto sm:row-start-auto sm:text-right">
          <p className="text-xs text-muted-foreground sm:hidden">Costo de la cantidad</p>
          <p className="font-semibold">{calculating ? "Calculando…" : costLabel(line.componentCostWithTax)}</p>
        </div>
        <div role="cell" className="col-start-2 row-start-1 justify-self-end self-start sm:col-start-auto sm:row-start-auto sm:self-center">
          {onRemove && <Button type="button" variant="ghost" size="icon" className="h-8 w-8" aria-label={`Quitar ${line.name}`}
            disabled={disabled} onClick={() => onRemove(line.ingredientProductId)}><Trash2 className="h-4 w-4" /></Button>}
        </div>
      </div>)}
    </div>
    <div className="flex flex-wrap items-center justify-between gap-2 border-t bg-muted/40 px-4 py-3 sm:pr-16" role="status">
      <span className="text-sm font-medium">Costo total por unidad con IVA</span>
      <strong className="tabular-nums">{calculating ? "Calculando…" : costLabel(total)}</strong>
    </div>
  </div>;
}
