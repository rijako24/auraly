"use client";

import { FormattedNumberInput } from "@/components/ui/formatted-number-input";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { useReferenceOptions } from "@/hooks/use-reference-options";
import { goodsReceiptUnitLabel } from "@/lib/goods-receipt-calculator";
import type { ProductPurchasePackage } from "@/services/api/products";

export const noPurchasePackage: ProductPurchasePackage = { code: null, unitsPerPackage: null };
const none = "__none__";

export function ProductPurchasePackageFields({ value, baseUnitCode, onChange }: {
  value?: ProductPurchasePackage | null;
  baseUnitCode: string;
  onChange: (value: ProductPurchasePackage) => void;
}) {
  const options = useReferenceOptions("purchase-presentation");
  const selectedCode = value?.code ?? none;
  return <div className="mt-3 grid gap-3 sm:grid-cols-2">
    <div className="space-y-1.5">
      <Label>Empaque de compra</Label>
      <Select value={selectedCode} onValueChange={code => onChange(code === none
        ? noPurchasePackage : { code, unitsPerPackage: value?.unitsPerPackage ?? null })}>
        <SelectTrigger aria-label="Empaque de compra"><SelectValue /></SelectTrigger>
        <SelectContent>
          <SelectItem value={none}>Unidad de medida del producto</SelectItem>
          {value?.code && !options.data?.some(option => option.code === value.code) &&
            <SelectItem value={value.code}>{value.code}</SelectItem>}
          {(options.data ?? []).map(option => <SelectItem key={option.id} value={option.code}>{option.label}</SelectItem>)}
        </SelectContent>
      </Select>
    </div>
    {value?.code && <div className="space-y-1.5">
      <Label>Contenido por empaque</Label>
      <div className="flex items-center gap-2">
        <FormattedNumberInput ariaLabel="Contenido por empaque" value={value.unitsPerPackage ?? ""}
          maximumFractionDigits={6} onValueChange={unitsPerPackage => onChange({ ...value, unitsPerPackage })} />
        <span className="text-sm text-muted-foreground">{goodsReceiptUnitLabel(baseUnitCode, value.unitsPerPackage ?? 1)}</span>
      </div>
    </div>}
  </div>;
}
