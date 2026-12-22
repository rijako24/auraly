"use client";

import { useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { ClipboardPaste } from "lucide-react";
import { goodsReceiptsApi, type GoodsReceiptCostVoucherCandidate, type GoodsReceiptLine, type GoodsReceiptOptions, type GoodsReceiptVoucherCost, type GoodsReceiptVoucherCostLine } from "@/services/api/goods-receipts";
import { PartySelect } from "@/components/parties/party-role-select";
import { ServerSearchInput } from "@/components/tables/server-search-input";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { FormattedNumberInput } from "@/components/ui/formatted-number-input";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { formatCurrency } from "@/lib/utils";

function allocateVoucherAmount(amount: number, budgets: NonNullable<GoodsReceiptCostVoucherCandidate["budgetLines"]>): GoodsReceiptVoucherCostLine[] {
  const units = (value: number) => BigInt(Math.round(value * 10_000));
  const zero = BigInt(0);
  const total = budgets.reduce((sum, line) => sum + units(line.availableFunctionalAmount), zero);
  const requested = units(amount);
  if (requested <= zero || requested > total) return [];

  // Cumulative shares preserve the requested total at COP's four-decimal
  // accounting precision, without exceeding the available budget on any line.
  let cumulative = zero;
  let applied = zero;
  return budgets.flatMap(line => {
    cumulative += units(line.availableFunctionalAmount);
    const next = requested * cumulative / total;
    const share = next - applied;
    applied = next;
    return share > zero ? [{ entryLineNumber: line.entryLineNumber, functionalAmount: Number(share) / 10_000, allocationMethod: "Value" }] : [];
  });
}

export function GoodsReceiptVoucherDialog({ businessId, initialPartyId, existing,
  associations, receiptLines, options, onAdd, onUpdateReceiptLine, onClose }: {
  businessId: string; initialPartyId?: string;
  existing?: GoodsReceiptVoucherCost; associations: GoodsReceiptVoucherCost[];
  receiptLines: GoodsReceiptLine[]; options: GoodsReceiptOptions;
  onAdd: (values: GoodsReceiptVoucherCost[]) => void;
  onUpdateReceiptLine?: (lineNumber: number, values: Partial<GoodsReceiptLine>) => void;
  onClose: () => void;
}) {
  const [partyId, setPartyId] = useState(initialPartyId ?? "");
  const [search, setSearch] = useState("");
  const [page, setPage] = useState(1);
  const entryId = existing?.entryId ?? "";
  const [mode, setMode] = useState<GoodsReceiptVoucherCost["mode"]>(existing?.mode ?? "Distribute");
  const [selected, setSelected] = useState<GoodsReceiptVoucherCostLine[]>(existing?.lines ?? []);
  const [staged, setStaged] = useState<Map<string, { amount: number; document: GoodsReceiptVoucherCost }>>(() => new Map());
  const voucher = useQuery({ queryKey: ["goods-receipt-cost-voucher", businessId, entryId],
    queryFn: () => goodsReceiptsApi.costVoucher(entryId), enabled: Boolean(entryId), staleTime: 0 });
  const candidates = useQuery({ queryKey: ["goods-receipt-cost-vouchers", businessId, partyId, search, page],
    queryFn: () => goodsReceiptsApi.costVouchers(partyId, search, page), enabled: !existing && Boolean(partyId), staleTime: 60_000 });
  const associationModes = options.purchaseCostAssociationModes ?? [];
  const associatedIds = new Set(associations.map(item => item.entryId));
  const documents = [...staged.values()].map(item => item.document);
  const invalidAmount = documents.some(item => item.lines.length === 0);
  const overLimit = documents.length + associations.length > 100 ||
    [...associations, ...documents].reduce((count, item) => count + item.lines.length, 0) > 500;
  const methods = options.purchaseCostAllocationMethods.filter(item => item.code !== "None");
  const canCapture = receiptLines.length > 0 && methods.some(item => item.code === "Value") &&
    associationModes.some(item => item.code === "Distribute");
  const updateLine = (number: number, patch: Partial<GoodsReceiptVoucherCostLine>) => {
    setSelected(current => {
      const previous = current.find(line => line.entryLineNumber === number);
      const next: GoodsReceiptVoucherCostLine = { entryLineNumber: number, functionalAmount: 0,
        allocationMethod: methods.find(item => item.code === "Value")?.code ?? methods[0]?.code ?? "None",
        ...previous, ...patch };
      return [...current.filter(line => line.entryLineNumber !== number), next].sort((a, b) => a.entryLineNumber - b.entryLineNumber);
    });
  };
  const chosen = selected.filter(line => line.functionalAmount > 0);
  const validDistribution = receiptLines.length > 0 && chosen.length > 0 && chosen.every(line => {
    const original = voucher.data?.lines.find(item => item.lineNumber === line.entryLineNumber);
    return original && line.functionalAmount <= original.eligibleFunctionalAmount - original.assignedFunctionalAmount &&
      methods.some(method => method.code === line.allocationMethod) &&
      (line.allocationMethod !== "Weight" || receiptLines.every(product => (product.totalGrossWeightKg ?? 0) > 0)) &&
      (line.allocationMethod !== "Volume" || receiptLines.every(product => (product.totalVolumeM3 ?? 0) > 0)) &&
      (line.allocationMethod !== "Manual" || (line.manualAllocations?.length === receiptLines.length &&
        Math.abs(line.manualAllocations.reduce((sum, item) => sum + item.functionalAmount, 0) - line.functionalAmount) < .00005));
  });
  const captureAmount = (item: GoodsReceiptCostVoucherCandidate, value: number | null) => {
    const amount = value ?? 0;
    const lines = allocateVoucherAmount(amount, item.budgetLines ?? []);
    setStaged(current => {
      const next = new Map(current);
      if (amount <= 0) next.delete(item.entryId);
      else next.set(item.entryId, { amount, document: {
        associationId: current.get(item.entryId)?.document.associationId ?? crypto.randomUUID(),
        entryId: item.entryId, entryNumber: item.entryNumber,
        reference: item.documentNumber !== item.entryNumber ? item.documentNumber : null,
        observation: item.description, mode: "Distribute", lines,
      } });
      return next;
    });
  };
  const saveReview = () => {
    if (!existing || !voucher.data) return;
    onAdd([{ ...existing, entryNumber: voucher.data.entryNumber,
      reference: voucher.data.reference === undefined ? existing.reference : voucher.data.reference,
      observation: voucher.data.observation === undefined ? existing.observation : voucher.data.observation,
      mode, lines: mode === "Distribute" ? chosen : [] }]);
  };
  return <Dialog open onOpenChange={open => { if (!open) onClose(); }}>
    <DialogContent className="flex max-h-[92dvh] flex-col sm:max-w-6xl">
      <DialogHeader><DialogTitle>{existing ? "Revisar comprobante de la compra" : "Agregar comprobantes a la compra"}</DialogTitle>
        <DialogDescription>Indica cuánto quieres cargar a la compra de cada comprobante.</DialogDescription></DialogHeader>
      <div className="min-h-0 space-y-4 overflow-y-auto p-1">
        {!existing && <div className="grid gap-3 sm:grid-cols-2">
          <div className="space-y-2"><Label>Tercero</Label><PartySelect value={partyId} ariaLabel="Tercero de los comprobantes de compra"
            onChange={value => { setPartyId(value); setSearch(""); setPage(1); }} /></div>
          <div className="space-y-2"><Label>Buscar por documento, cuenta o concepto</Label>
            <ServerSearchInput value={search} onSearch={value => { setSearch(value); setPage(1); }}
              isSearching={candidates.isFetching} placeholder="Buscar comprobantes del tercero…" /></div>
        </div>}
        {!existing && partyId && <div className="space-y-2">
          {candidates.isPending && <p role="status" className="text-sm text-muted-foreground">Consultando comprobantes…</p>}
          {candidates.isError && <p role="alert" className="text-sm text-destructive">No se pudieron consultar los comprobantes. <Button variant="link" onClick={() => void candidates.refetch()}>Reintentar</Button></p>}
          {candidates.data && <><div className="overflow-x-auto rounded-xl border"><table className="w-full min-w-[960px] text-sm">
            <thead className="bg-muted"><tr><th className="p-2 text-left">Documento</th><th className="p-2 text-left">Tercero</th>
              <th className="p-2 text-left">Descripción / observación</th><th className="p-2 text-left">Cuenta y concepto de costo</th>
              <th className="p-2 text-right">Costo</th><th className="p-2 text-right">Disponible</th><th className="p-2 text-left">Cargar a la compra</th></tr></thead>
            <tbody>{candidates.data.items.map(item => {
              const queued = staged.get(item.entryId);
              const inReceipt = associatedIds.has(item.entryId);
              const available = item.budgetLines?.reduce((sum, line) => sum + line.availableFunctionalAmount, 0) ?? 0;
              const invalid = Boolean(queued && !queued.document.lines.length);
              const fillLabel = `Cargar todo el disponible de ${item.documentNumber}`;
              return <tr key={item.entryId} className={`border-t align-middle ${queued ? "bg-primary/5" : ""}`}>
              <td className="p-2"><strong>{item.documentNumber}</strong><p className="text-xs text-muted-foreground">
                {item.documentNumber !== item.entryNumber && `${item.entryNumber} · `}{item.occurredAt.slice(0, 10)}</p></td>
              <td className="p-2">{item.partyName}</td><td className="p-2 break-words">{item.description}</td>
              <td className="p-2"><strong>{item.accountCode} · {item.accountName}</strong><p>{item.concept}</p>
                {item.eligibleLineCount > 1 && <p className="text-xs text-muted-foreground">{item.eligibleLineCount} conceptos de costo</p>}</td>
              <td className="p-2 text-right">{formatCurrency(item.eligibleFunctionalAmount, "COP", 4)}</td>
              <td className="p-2 text-right tabular-nums">{formatCurrency(item.budgetLines ? available : Math.max(0, item.eligibleFunctionalAmount - item.assignedFunctionalAmount), "COP", 4)}</td>
              <td className="w-44 p-2">{inReceipt ? <span className="text-muted-foreground">Ya agregado</span> : <>
                <div className="relative">
                  <FormattedNumberInput kind="currency" ariaLabel={`Valor a cargar de ${item.documentNumber}`} placeholder="0"
                    value={queued?.amount ?? ""} disabled={!canCapture || available <= 0} invalid={invalid}
                    className="pr-9 text-right tabular-nums" onValueChange={value => captureAmount(item, value)} />
                  {canCapture && available > 0 && <Button type="button" variant="ghost" size="icon"
                    className="absolute right-0.5 top-1/2 h-8 w-8 -translate-y-1/2 text-muted-foreground"
                    title={fillLabel} aria-label={fillLabel} onClick={() => captureAmount(item, available)}><ClipboardPaste aria-hidden="true" /></Button>}
                </div>
                {invalid && <p role="alert" className="text-xs text-destructive">Supera el disponible.</p>}
              </>}</td>
            </tr>; })}</tbody></table></div>
            {candidates.data.items.length === 0 && <p className="text-sm text-muted-foreground">No hay comprobantes de costo contabilizados para este tercero.</p>}
            {candidates.data.totalPages > 1 && <div className="flex items-center justify-end gap-2 text-sm"><Button type="button" variant="outline" size="sm" disabled={page <= 1} onClick={() => setPage(value => value - 1)}>Anterior</Button>
              <span>Página {page} de {candidates.data.totalPages}</span><Button type="button" variant="outline" size="sm" disabled={page >= candidates.data.totalPages} onClick={() => setPage(value => value + 1)}>Siguiente</Button></div>}
          </>}
        </div>}
        {voucher.isFetching && <p role="status" className="text-sm text-muted-foreground">Consultando partidas y costos disponibles…</p>}
        {voucher.isError && <p role="alert" className="text-sm text-destructive">No se pudo consultar el comprobante. <Button variant="link" onClick={() => void voucher.refetch()}>Reintentar</Button></p>}
        {entryId && voucher.isSuccess && !voucher.data && <p role="alert" className="text-sm text-destructive">El comprobante no está disponible en esta sede.</p>}
        {voucher.data && <>
          {mode === "Associate" && <Button type="button" variant="outline" onClick={() => setMode("Distribute")}>Distribuir entre los productos</Button>}
          <div className="overflow-x-auto rounded-xl border"><table className="w-full text-sm"><thead className="bg-muted"><tr>
            <th className="p-2 text-left">Cuenta / tercero / concepto de costo</th><th className="p-2 text-right">Valor del costo</th>
            {mode === "Distribute" && <><th className="p-2 text-right">Disponible para repartir</th><th className="p-2">Aplicar en esta compra (COP)</th><th className="p-2">Reparto</th></>}
          </tr></thead><tbody>{voucher.data.lines.filter(line => line.eligibleFunctionalAmount > 0).map(line => {
            const capture = selected.find(item => item.entryLineNumber === line.lineNumber);
            const available = Math.max(0, line.eligibleFunctionalAmount - line.assignedFunctionalAmount);
            return <tr key={line.lineNumber} className="border-t align-top"><td className="p-2"><b>{line.accountCode} · {line.accountName}</b><p>{line.partyName}</p><p className="text-muted-foreground">{line.description}</p></td>
              <td className="p-2 text-right">{formatCurrency(line.eligibleFunctionalAmount, "COP", 4)}</td>
              {mode === "Distribute" && <><td className="p-2 text-right">{formatCurrency(available, "COP", 4)}<p className="text-xs text-muted-foreground">Repartido: {formatCurrency(line.assignedFunctionalAmount, "COP", 4)}</p></td>
                <td className="min-w-40 p-2"><FormattedNumberInput ariaLabel={`Importe a repartir de ${line.accountCode}`}
                  disabled={available <= 0} value={capture?.functionalAmount ?? 0}
                  onValueChange={value => updateLine(line.lineNumber, { functionalAmount: value ?? 0 })} />
                  {capture && capture.functionalAmount > available && <p role="alert" className="text-xs text-destructive">Supera el disponible.</p>}</td>
                <td className="min-w-40 p-2">{available > 0 && <><Select value={capture?.allocationMethod ?? ""} onValueChange={value => {
                  const method = methods.find(item => item.code === value);
                  if (method) updateLine(line.lineNumber, { allocationMethod: method.code, manualAllocations: null });
                }}><SelectTrigger aria-label={`Método de reparto de ${line.accountCode}`}><SelectValue placeholder={methods.find(item => item.code === "Value")?.label ?? "Seleccionar reparto"} /></SelectTrigger><SelectContent>
                  {methods.map(item => <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}
                </SelectContent></Select>{capture?.allocationMethod === "Manual" && <div className="mt-2 space-y-2">{receiptLines.map(product => <div key={product.lineNumber}>
                  <Label className="text-xs">{product.lineNumber}. {product.description}</Label><FormattedNumberInput
                    ariaLabel={`Reparto manual partida ${line.lineNumber} producto ${product.lineNumber}`}
                    value={capture.manualAllocations?.find(item => item.receiptLineNumber === product.lineNumber)?.functionalAmount ?? 0}
                    onValueChange={value => updateLine(line.lineNumber, { manualAllocations: receiptLines.map(item => ({
                      receiptLineNumber: item.lineNumber, functionalAmount: item.lineNumber === product.lineNumber ? value ?? 0 :
                        capture.manualAllocations?.find(previous => previous.receiptLineNumber === item.lineNumber)?.functionalAmount ?? 0,
                    })) })} /></div>)}</div>}</>}</td></>}
            </tr>;
          })}</tbody></table></div>
          {mode === "Distribute" && selected.some(line => line.allocationMethod === "Weight") &&
            <div className="space-y-2 rounded-xl border p-3"><p className="font-medium">Peso de los productos</p>
              {receiptLines.map(product => <div key={product.lineNumber} className="flex flex-wrap items-center justify-between gap-2 text-sm">
                <span>{product.lineNumber}. {product.description}</span>
                {product.unitGrossWeightKg && product.unitGrossWeightKg > 0
                  ? <strong>{product.totalGrossWeightKg ?? 0} kg</strong>
                  : <label className="flex items-center gap-2">Peso total (kg)
                    <Input type="number" min="0.000001" step="0.001" className="w-32"
                      aria-label={`Peso total de ${product.description}`} disabled={!onUpdateReceiptLine}
                      value={product.totalGrossWeightKg ?? ""} onChange={event => onUpdateReceiptLine?.(product.lineNumber,
                        { totalGrossWeightKg: event.target.value === "" ? null : Number(event.target.value) })} /></label>}
              </div>)}
              {receiptLines.some(product => (product.totalGrossWeightKg ?? 0) <= 0) &&
                <p role="alert" className="text-sm text-destructive">Para repartir por peso, cada producto necesita un peso positivo. El valor no se agregará hasta completarlo.</p>}
            </div>}
          {mode === "Distribute" && <p className="text-sm">Se repartirán <b>{formatCurrency(chosen.reduce((sum, line) => sum + line.functionalAmount, 0), "COP", 4)}</b> entre los productos. Se validará nuevamente el disponible al confirmar la entrada.</p>}
          {mode === "Distribute" && !voucher.data.lines.some(line => line.eligibleFunctionalAmount > line.assignedFunctionalAmount) &&
            <p role="alert" className="text-sm text-muted-foreground">Este comprobante no tiene costos disponibles para repartir.</p>}
        </>}
      </div>
      <DialogFooter className="items-center sm:justify-between">
        <span className="text-sm text-muted-foreground" aria-live="polite">{!existing && (overLimit
          ? "Puedes agregar hasta 100 comprobantes y 500 partidas de costo."
          : invalidAmount ? "Revisa los importes que superan el disponible."
            : `${documents.length} comprobantes · ${formatCurrency([...staged.values()].reduce((sum, item) => sum + item.amount, 0), "COP", 4)}`)}</span>
        <div className="flex flex-wrap justify-end gap-2">
          <Button type="button" variant="outline" onClick={onClose}>Cancelar</Button>
          {existing ? <Button type="button" onClick={saveReview} disabled={!voucher.data || voucher.isFetching || voucher.isError ||
            !associationModes.some(item => item.code === mode) || (mode === "Distribute" && !validDistribution)}>Actualizar comprobante</Button>
            : <Button type="button" disabled={documents.length === 0 || invalidAmount || overLimit || !canCapture}
              onClick={() => onAdd(documents)}>Aplicar comprobantes</Button>}
        </div>
      </DialogFooter>
    </DialogContent>
  </Dialog>;
}
