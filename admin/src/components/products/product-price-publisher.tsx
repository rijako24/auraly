"use client";

import { forwardRef, useCallback, useEffect, useImperativeHandle, useId, useRef, useState } from "react";
import { ArrowRight, CheckCircle2, CircleDollarSign, Send } from "lucide-react";
import { toast } from "sonner";
import { FormattedNumberInput } from "@/components/ui/formatted-number-input";
import { Button } from "@/components/ui/button";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { useProductPricingContext, useSavePreparedProductPrice } from "@/hooks/use-pricing";
import { formatCurrency } from "@/lib/utils";
import {
  marginFromCostAndGrossSale,
  recalculateProductPricing,
  recalculateProductPricingForSalesTaxChange,
  type ProductPricingField,
} from "@/lib/product-pricing-calculator";
import type { PreparedProductPrice, PricingRoundingMode, ProductPricingContext, ProductPriceSnapshot } from "@/services/api/pricing";

export function ProductPriceComparison({comparison}:{comparison: NonNullable<ProductPricingContext["publicationComparison"]>}) {
  function row(label:string, snapshot:ProductPriceSnapshot | null) {
    return <tr className="border-t">
      <th scope="row" className="py-2 pr-2 text-left font-medium">{label}</th>
      {snapshot ? <>
        <td>{snapshot.cost == null ? "—" : formatCurrency(snapshot.cost,"COP",6)}</td>
        <td>{formatCurrency(snapshot.price,"COP",4)}</td>
        <td>{snapshot.marginPercent == null ? "—" : snapshot.marginPercent.toLocaleString("es-CO",{maximumFractionDigits:4})+" %"}</td>
      </> : <td colSpan={3} className="text-left text-muted-foreground">Sin precio publicado</td>}
    </tr>;
  }
  return <section aria-label="Precio pendiente de publicación" className="mt-3 rounded-xl border bg-muted/20 p-3">
    <span className="inline-flex rounded-full bg-amber-100 px-2 py-1 text-xs font-semibold text-amber-900">Pendiente de publicar</span>
    <div className="overflow-x-auto"><table className="mt-2 w-full text-right text-xs tabular-nums sm:text-sm [&_td]:whitespace-nowrap [&_td]:pl-2">
      <thead className="text-muted-foreground"><tr><th scope="col" className="text-left">Estado</th><th scope="col">Costo base</th><th scope="col">Precio de venta</th><th scope="col">Margen</th></tr></thead>
      <tbody>{row("Vigente",comparison.published)}{row("Preparado",comparison.pending)}</tbody>
    </table></div>
  </section>;
}

export interface ProductPricingEditorValue {
  publicAmount: number;
  amount: number;
  costBasisAmount: number;
  targetMarginPercent: number;
  inputMode: "Margin" | "SalePrice";
  roundingIncrement: number;
  roundingMode: PricingRoundingMode;
}
export interface ProductPricingEditorDraft { cost: string; salePrice: string; margin: string; increment: string; roundingMode: PricingRoundingMode; lastEdited: ProductPricingField; salesTaxRate?: number }
export interface ProductPricingEditorHandle { getValue: () => ProductPricingEditorValue; validate: () => void; save: () => Promise<void> }

export const ProductPricingEditor = forwardRef<ProductPricingEditorHandle, {
  embedded?: boolean;
  salesTaxRateOverride?: number;
  compositionCostOverride?: number;
  compositionLockedOverride?: boolean;
  productId: string;
  productName: string;
  onSaved?: (result: PreparedProductPrice) => void;
  initialDraft?: ProductPricingEditorDraft;
  onDraftChange?: (draft: ProductPricingEditorDraft) => void;
}>(function ProductPricingEditor({ productId, productName, onSaved, embedded = false, salesTaxRateOverride, compositionCostOverride, compositionLockedOverride, initialDraft, onDraftChange }, ref) {
  const context = useProductPricingContext(productId);
  const savePrepared = useSavePreparedProductPrice();
  const [cost, setCost] = useState("");
  const [salePrice, setSalePrice] = useState("");
  const [margin, setMargin] = useState("");
  const [increment, setIncrement] = useState("1");
  const [roundingMode, setRoundingMode] = useState<PricingRoundingMode>("Nearest");
  const [lastEdited, setLastEdited] = useState<ProductPricingField>("salePrice");
  const [dirty, setDirty] = useState(false);
  const [validationAttempted, setValidationAttempted] = useState(false);
  const previousSalesTaxRate = useRef<number | null>(null);

  useEffect(() => {
    if (!context.data || (initialDraft && !context.data.isCostLinked)) return;
    const loadedCost = context.data.costBasisAmount;
    const loadedMargin = context.data.currentMarginPercent
      ?? (loadedCost === null
        ? 0
        : marginFromCostAndGrossSale(
            loadedCost,
            context.data.preparedSalePrice,
            context.data.salesTaxRate,
          ));
    let loadedSalePrice = context.data.preparedSalePrice;
    let coherentMargin = loadedMargin;
    setValidationAttempted(false);
    if (loadedCost !== null) {
      try {
        const field = context.data.inputMode === "SalePrice" ? "salePrice" : "margin";
        const calculation = recalculateProductPricing(field, field === "salePrice" ? loadedSalePrice : loadedMargin,
          { cost: loadedCost, margin: loadedMargin, salePrice: loadedSalePrice, salesTaxRate: context.data.salesTaxRate });
        loadedSalePrice = calculation.salePrice;
        coherentMargin = calculation.margin;
      } catch {
        // Keep invalid historical values visible with the existing field errors.
        setValidationAttempted(true);
      }
    }
    setCost(loadedCost === null ? "" : editableNumber(loadedCost));
    setSalePrice(editableNumber(loadedSalePrice));
    setMargin(editableNumber(coherentMargin));
    setIncrement(editableNumber(context.data.roundingIncrement));
    setRoundingMode(context.data.roundingMode);
    setLastEdited(loadedCost === null || context.data.inputMode === "SalePrice" ? "salePrice" : "margin");
    previousSalesTaxRate.current = context.data.salesTaxRate;
    setDirty(false);
  }, [context.data, initialDraft]);
  useEffect(() => {
    if (!initialDraft || context.data?.isCostLinked) return;
    setCost(initialDraft.cost);setSalePrice(initialDraft.salePrice);setMargin(initialDraft.margin);setIncrement(initialDraft.increment);setRoundingMode(initialDraft.roundingMode);setLastEdited(initialDraft.lastEdited);setDirty(true);
    previousSalesTaxRate.current = initialDraft.salesTaxRate ?? 0;
  }, [context.data?.isCostLinked, initialDraft]);

  const effectiveSalesTaxRate = salesTaxRateOverride ?? context.data?.salesTaxRate ?? 0;
  const publicSalePrice = context.data?.publicSalePrice;
  const costLocked = (context.data?.isCostLinked === true && context.data.costBasisOrigin !== "Composition")
    || (compositionLockedOverride ?? context.data?.isCostLinked ?? false);
  const compositionInput = useRef({ margin, cost, salePrice, effectiveSalesTaxRate, loadedMargin: context.data?.currentMarginPercent });
  compositionInput.current = { margin, cost, salePrice, effectiveSalesTaxRate, loadedMargin: context.data?.currentMarginPercent };
  useEffect(() => {
    const { margin, cost, salePrice, effectiveSalesTaxRate, loadedMargin } = compositionInput.current;
    if (compositionCostOverride === undefined) return;
    const currentMargin = decimalOrNull(margin) ?? loadedMargin;
    if (currentMargin === null || currentMargin === undefined) return;
    const result = recalculateProductPricing("cost", compositionCostOverride,
      { cost: decimalOrNull(cost) ?? 0, margin: currentMargin, salePrice: decimalOrNull(salePrice) ?? 0, salesTaxRate: effectiveSalesTaxRate });
    setCost(editableNumber(result.cost));setSalePrice(editableNumber(result.salePrice));setDirty(true);
  }, [compositionCostOverride, context.isSuccess]);

  useEffect(() => { onDraftChange?.({ cost, salePrice, margin, increment, roundingMode, lastEdited, salesTaxRate: effectiveSalesTaxRate }); }, [cost, effectiveSalesTaxRate, increment, lastEdited, margin, onDraftChange, roundingMode, salePrice]);

  useEffect(() => {
    if (!context.data || previousSalesTaxRate.current === null) return;
    if (previousSalesTaxRate.current === effectiveSalesTaxRate) return;
    const priorSalesTaxRate = previousSalesTaxRate.current;
    previousSalesTaxRate.current = effectiveSalesTaxRate;
    const currentCost = decimalOrNull(cost);
    const currentMargin = decimalOrNull(margin);
    const currentSalePrice = decimalOrNull(salePrice);
    if (currentCost === null || currentMargin === null || currentSalePrice === null) return;
    try {
      const calculated = recalculateProductPricingForSalesTaxChange(
        effectiveSalesTaxRate,
        {
          cost: currentCost,
          margin: currentMargin,
          salePrice: currentSalePrice,
          salesTaxRate: priorSalesTaxRate,
        },
      );
      setSalePrice(editableNumber(calculated.salePrice));
      setLastEdited("margin");
      setDirty(true);
    } catch {
      // Existing field validation explains invalid legacy pricing to the user.
    }
  }, [context.data, cost, effectiveSalesTaxRate, margin, salePrice]);

  function change(field: ProductPricingField, raw: string) {
    if (field === "cost" && costLocked) return;
    setLastEdited(field);
    setDirty(true);
    if (field === "cost") setCost(raw);
    if (field === "margin") setMargin(raw);
    if (field === "salePrice") setSalePrice(raw);

    const value = decimalOrNull(raw);
    if (value === null) return;
    try {
      const calculated = recalculateProductPricing(field, value, {
        cost: decimalOrNull(cost) ?? 0,
        margin: decimalOrNull(margin) ?? 0,
        salePrice: decimalOrNull(salePrice) ?? 0,
        salesTaxRate: effectiveSalesTaxRate,
      });
      if (field !== "cost") setCost(editableNumber(calculated.cost));
      if (field !== "margin") setMargin(editableNumber(calculated.margin));
      if (field !== "salePrice") setSalePrice(editableNumber(calculated.salePrice));
    } catch {
      // The contextual validation remains visible while the user corrects the value.
    }
  }

  const resolvedCost = decimalOrNull(cost);
  const resolvedMargin = decimalOrNull(margin);
  const resolvedSale = decimalOrNull(salePrice);
  const resolvedIncrement = decimalOrNull(increment);
  const savesBySalePrice = lastEdited === "salePrice" || resolvedCost === null;
  const validMargin = resolvedMargin !== null && resolvedMargin >= 0 && resolvedMargin < 100;
  const valid = resolvedSale !== null && resolvedSale > 0
    && validMargin
    && resolvedCost !== null && resolvedCost > 0
    && resolvedIncrement !== null && resolvedIncrement > 0;
  const salesTaxRate = effectiveSalesTaxRate;
  const netSalePrice = resolvedSale === null ? 0 : resolvedSale / (1 + salesTaxRate / 100);
  const marginAmount = resolvedCost === null ? 0 : netSalePrice - resolvedCost;
  const taxAmount = resolvedSale === null ? 0 : resolvedSale - netSalePrice;

  const save = useCallback(async () => {
    if (!valid || resolvedSale === null || resolvedMargin === null || resolvedIncrement === null) return;
    try {
      const result = await savePrepared.mutateAsync({
        productId,
        request: {
          inputMode: savesBySalePrice ? "SalePrice" : "Margin",
          targetMarginPercent: savesBySalePrice ? null : resolvedMargin,
          salePrice: savesBySalePrice ? resolvedSale : null,
          roundingIncrement: resolvedIncrement,
          roundingMode,
          costBasisAmount: context.data?.isCostLinked ? null : resolvedCost,
        },
      });
      setDirty(false);
      toast.success(`Precio preparado: ${formatCurrency(result.preparedAmount)}. Aún no se ha publicado.`);
      onSaved?.(result);
      await context.refetch();
    } catch {
      toast.error("No fue posible guardar el precio. Revisa costo, margen, precio y redondeo.");
    }
  }, [context, onSaved, productId, resolvedCost, resolvedIncrement, resolvedMargin, resolvedSale, roundingMode, savePrepared, savesBySalePrice, valid]);

  useImperativeHandle(ref, () => ({
    getValue: () => {
      if (publicSalePrice === undefined)
        throw new Error("La configuración de precio todavía no ha terminado de cargar.");
      if (!valid || resolvedSale === null || resolvedCost === null || resolvedMargin === null || resolvedIncrement === null)
        throw new Error("El costo y el precio de venta deben ser mayores que cero; el margen puede ser 0 % y debe ser menor que 100 %.");
      // Loading or restoring an editor does not fire input change events. Build
      // one coherent draft here as well; the server applies authoritative rounding.
      const calculation = recalculateProductPricing(
        savesBySalePrice ? "salePrice" : "margin",
        savesBySalePrice ? resolvedSale : resolvedMargin,
        { cost: resolvedCost, margin: resolvedMargin, salePrice: resolvedSale, salesTaxRate },
      );
      return {
        publicAmount: publicSalePrice,
        amount: calculation.salePrice,
        costBasisAmount: calculation.cost,
        targetMarginPercent: calculation.margin,
        inputMode: savesBySalePrice ? "SalePrice" : "Margin",
        roundingIncrement: resolvedIncrement,
        roundingMode,
      };
    },
    validate: () => {
      if (!valid) {
        setValidationAttempted(true);
        throw new Error("El costo y el precio de venta deben ser mayores que cero; el margen puede ser 0 % y debe ser menor que 100 %.");
      }
      setValidationAttempted(false);
    },
    save: async () => {
      if (!valid) throw new Error("El costo y el precio de venta deben ser mayores que cero; el margen puede ser 0 % y debe ser menor que 100 %.");
      if (dirty) await save();
    },
  }), [dirty, publicSalePrice, resolvedCost, resolvedIncrement, resolvedMargin, resolvedSale, roundingMode, salesTaxRate, save, savesBySalePrice, valid]);
  const costOrigin = costLocked && context.data?.costBasisOrigin === "Composition"
    ? "Costo automático de los componentes, IVA incluido"
    : context.data?.costBasisOrigin === "Composition" ? "Último costo compuesto, IVA incluido"
    : context.data?.isCostLinked
    ? `Vinculado a ${context.data.costSourceProductName ?? "producto principal"} × ${context.data.costFactor?.toLocaleString("es-CO") ?? "factor"}`
    : context.data?.costBasisOrigin === "ObservedSupplierCost"
    ? "Último proveedor"
    : context.data?.costBasisOrigin === "Manual" ? "Costo manual" : context.data?.costBasisAmount == null ? "Sin costo registrado" : "Base de cálculo del producto";

  if (context.isLoading) return <PricingState label="Preparando costo, margen y precios…" />;
  if (context.isError || !context.data) return <PricingState error label="No fue posible cargar la información de precios." />;

  return <section className={embedded ? "" : "overflow-hidden rounded-2xl border bg-card"}>
    {!embedded && <div className="flex flex-col gap-4 border-b bg-gradient-to-r from-emerald-950 to-teal-900 p-5 text-white sm:flex-row sm:items-center sm:justify-between">
      <div>
        <p className="flex items-center gap-2 text-xs font-bold uppercase tracking-[.14em] text-emerald-200"><CircleDollarSign className="h-4 w-4" /> Precio y rentabilidad</p>
        <h3 className="mt-1 text-lg font-semibold">{productName}</h3>
        <p className="mt-1 text-xs text-emerald-100/80">Edita costo, margen o precio; los demás valores se recalculan al instante.</p>
      </div>
      <div className="grid grid-cols-[auto_auto_auto] items-center gap-2 rounded-xl bg-white/10 px-3 py-2 text-sm">
        <span><small className="block text-emerald-100/70">Público</small><b>{formatCurrency(context.data.publicSalePrice)}</b></span>
        <ArrowRight className="h-4 w-4 text-emerald-200" />
        <span><small className="block text-emerald-100/70">Preparado</small><b>{formatCurrency(context.data.preparedSalePrice)}</b></span>
      </div>
    </div>}

    <div className={`space-y-5 ${embedded ? "" : "p-5"}`}>
      <section>
        <div className="mb-3"><h4 className="font-semibold">Datos para calcular el precio</h4><p className="text-xs text-muted-foreground">Costo y margen determinan primero el precio antes de IVA.</p></div>
        {costLocked && <div className="mb-4 rounded-xl border border-amber-300 bg-amber-50 p-3 text-sm text-amber-950"><strong>Costo vinculado y bloqueado.</strong> Cambia automáticamente cuando cambia el costo de {context.data.costBasisOrigin === "Composition" ? "sus componentes" : context.data.costSourceProductName ?? "su producto principal"}; el margen y los precios de este producto se preparan y publican por separado.</div>}
        <div className="grid gap-4 lg:grid-cols-2">
          <PriceInput label="Costo base *" helper={costOrigin} kind="currency" value={cost} disabled={costLocked} onChange={(value) => change("cost", value)} />
          <PriceInput label="Margen sobre el precio antes de IVA *" helper="Puede ser 0 %" kind="percent" value={margin} onChange={(value) => change("margin", value)} />
        </div>
      </section>

      <PricingFormula
        cost={resolvedCost ?? 0}
        marginPercent={resolvedMargin ?? 0}
        marginAmount={marginAmount}
        netSalePrice={netSalePrice}
        salesTaxRate={salesTaxRate}
        taxAmount={taxAmount}

        salePrice={salePrice}
        onSalePriceChange={(value) => change("salePrice", value)}
      />
      <div className="flex flex-col gap-4 rounded-xl bg-muted/40 p-4 lg:flex-row lg:items-end">
        <div className="grid flex-1 gap-4 sm:grid-cols-2">
          <div className="space-y-2">
            <Label htmlFor={`rounding-${productId}`}>Redondear a múltiplos de</Label>
            <FormattedNumberInput id={`rounding-${productId}`} kind="currency" value={increment} onValueChange={(value) => { setIncrement(value?.toString() ?? ""); setDirty(true); }} />
          </div>
          <div className="space-y-2">
            <Label>Dirección del redondeo</Label>
            <Select value={roundingMode} onValueChange={(value) => { setRoundingMode(value as PricingRoundingMode); setDirty(true); }}>
              <SelectTrigger><SelectValue /></SelectTrigger>
              <SelectContent>
                <SelectItem value="Nearest">Al más cercano</SelectItem>
                <SelectItem value="Up">Hacia arriba</SelectItem>
                <SelectItem value="Down">Hacia abajo</SelectItem>
              </SelectContent>
            </Select>
          </div>
        </div>
        {!embedded && <Button type="button" className="min-w-48" onClick={save} disabled={!dirty || !valid || savePrepared.isPending}>
          {savePrepared.isPending ? "Guardando…" : <><Send className="mr-2 h-4 w-4" />Guardar precio preparado</>}
        </Button>}
      </div>

      {context.data.publicationComparison && <ProductPriceComparison comparison={context.data.publicationComparison}/>}
      {!valid && (dirty || validationAttempted) && <p className="text-sm text-destructive">El costo y el precio de venta deben ser mayores que cero; el margen puede ser 0 % y debe ser menor que 100 %.</p>}
      {resolvedMargin !== null && resolvedMargin < 0 && savesBySalePrice && <p className="rounded-lg border border-amber-300 bg-amber-50 px-3 py-2 text-sm text-amber-900">Este precio produce una pérdida de {editableNumber(Math.abs(resolvedMargin))} %. Revisa el costo y el precio antes de guardar.</p>}
      <p className="flex items-center gap-2 text-xs text-muted-foreground"><CheckCircle2 className="h-4 w-4 text-emerald-600" />Guardar prepara el precio. Solo la vista Rentabilidad y precios lo publica en POS, pedidos y bot.</p>
    </div>
  </section>;
});

function PricingFormula({ cost, marginPercent, marginAmount, netSalePrice, salesTaxRate, taxAmount, salePrice, onSalePriceChange }: {
  cost: number;
  marginPercent: number;
  marginAmount: number;
  netSalePrice: number;
  salesTaxRate: number;
  taxAmount: number;
  salePrice: string;
  onSalePriceChange: (value: string) => void;
}) {
  const priceInputId = useId();
  return <section className="rounded-2xl border border-emerald-200 bg-emerald-50/60 p-4 text-emerald-950">
    <div className="mb-3"><h4 className="font-semibold">Así se forma el precio de venta</h4><p className="text-xs text-emerald-900/75">El margen se calcula sobre el precio antes de IVA; después se agrega el IVA de venta.</p></div>
    <div className="grid items-stretch gap-2 md:grid-cols-[1fr_auto_1fr_auto_1fr_auto_1fr]">
      <FormulaStep label="Costo base" value={formatCurrency(cost)} />
      <FormulaOperator value={`÷ (1 − ${editableNumber(marginPercent)}%)`} />
      <FormulaStep label="Precio antes de IVA" value={formatCurrency(netSalePrice)} detail={`Margen: ${formatCurrency(marginAmount)}`} />
      <FormulaOperator value="+" />
      <FormulaStep label={`IVA de venta (${editableNumber(salesTaxRate)}%)`} value={formatCurrency(taxAmount)} />
      <FormulaOperator value="=" />
      <div className="rounded-xl bg-emerald-600 p-3 text-white"><div className="mb-2 flex items-center justify-between gap-2"><Label htmlFor={priceInputId} className="text-xs text-white">Precio de venta preparado *</Label><span className="text-xs text-white/75">IVA incluido · editable</span></div><FormattedNumberInput id={priceInputId} className="h-11 border-white/30 bg-white text-lg font-bold text-emerald-950" kind="currency" value={salePrice} onValueChange={(next) => onSalePriceChange(next === null ? "" : next.toString())} /><p className="mt-2 text-xs text-white/75">Al cambiarlo se conserva el costo y se recalcula el margen.</p></div>
    </div>
    <p className="mt-3 rounded-lg bg-white/70 px-3 py-2 text-xs">Fórmula completa: precio antes de IVA = costo ÷ (1 − margen %). Precio de venta = precio antes de IVA + IVA.</p>
  </section>;
}

function FormulaStep({ label, value, detail, accent = false }: { label: string; value: string; detail?: string; accent?: boolean }) {
  return <div className={`p-3 ${accent ? "rounded-xl bg-emerald-600 text-white" : ""}`}><p className={`text-xs ${accent ? "text-white/75" : "text-emerald-900/70"}`}>{label}</p><p className="mt-1 text-lg font-bold">{value}</p>{detail && <p className={`mt-1 text-xs ${accent ? "text-white/75" : "text-emerald-900/70"}`}>{detail}</p>}</div>;
}

function FormulaOperator({ value }: { value: string }) {
  return <div className="flex min-w-12 items-center justify-center rounded-lg px-1 py-2 text-center text-xs font-bold text-emerald-800">{value}</div>;
}

function PriceInput({ label, helper, kind, value, onChange, emphasized = false, disabled = false }: { label: string; helper: string; kind: "currency" | "percent"; value: string; onChange: (value: string) => void; emphasized?: boolean; disabled?: boolean }) {
  const inputId = useId();
  return <div className={`rounded-xl border p-4 ${emphasized ? "border-primary/40 bg-background" : "bg-background"}`}><div className="mb-3 flex items-start justify-between gap-2"><Label htmlFor={inputId}>{label}</Label><span className="text-xs text-muted-foreground">{helper}</span></div><FormattedNumberInput id={inputId} className="h-12 text-lg font-semibold" kind={kind} value={value} disabled={disabled} onValueChange={(next) => onChange(next === null ? "" : next.toString())} /></div>;
}

function PricingState({ label, error = false }: { label: string; error?: boolean }) {
  return <div className={`rounded-2xl border p-8 text-center text-sm ${error ? "border-destructive/30 text-destructive" : "text-muted-foreground"}`}>{label}</div>;
}

function decimalOrNull(value: string) {
  const normalized = value.replace(/\s/g, "").replace(",", ".").trim();
  if (!normalized) return null;
  const parsed = Number(normalized);
  return Number.isFinite(parsed) ? parsed : null;
}

function editableNumber(value: number): string {
  return Number(value.toFixed(4)).toString();
}
