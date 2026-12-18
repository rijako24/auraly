"use client";

import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { goodsReceiptUnitLabel } from "@/lib/goods-receipt-calculator";

export function PurchaseLineUnit({ baseUnitCode, packageName, packageUnits, selectedUnits, label, disabled, onChange }: {
  baseUnitCode?: string | null;
  packageName?: string | null;
  packageUnits?: number | null;
  selectedUnits: number;
  label: string;
  disabled?: boolean;
  onChange: (presentationName: string, unitsPerPresentation: number) => void;
}) {
  const baseLabel = goodsReceiptUnitLabel(baseUnitCode);
  if (!packageName || !packageUnits || packageUnits === 1) {
    return <span className="mt-1 flex h-8 items-center rounded-md bg-muted/40 px-2 text-xs text-muted-foreground">{baseLabel}</span>;
  }
  return <Select value={selectedUnits === 1 ? "base" : "package"} disabled={disabled}
    onValueChange={value => value === "base" ? onChange(baseLabel, 1) : onChange(packageName, packageUnits)}>
    <SelectTrigger aria-label={label} className="mt-1 h-8 w-full px-2 text-xs"><SelectValue /></SelectTrigger>
    <SelectContent>
      <SelectItem value="base">{baseLabel}</SelectItem>
      <SelectItem value="package">{packageName} · {packageUnits.toLocaleString("es-CO", { maximumFractionDigits: 6 })} {goodsReceiptUnitLabel(baseUnitCode, packageUnits)}</SelectItem>
    </SelectContent>
  </Select>;
}
