"use client";

import { useEffect, useRef, useState } from "react";
import { useQuery } from "@tanstack/react-query";
import { Trash2 } from "lucide-react";
import { CostCenterSelect, useSingleActiveCostCenter } from "@/components/accounting/cost-center-select";
import { PagedEntitySelect } from "@/components/forms/paged-entity-select";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { FormattedNumberInput } from "@/components/ui/formatted-number-input";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { useBusinessDates } from "@/hooks/use-business-dates";
import { formatCurrency } from "@/lib/utils";
import { accountingApi, type AccountingCostCenter, type AccountingOpenPosition } from "@/services/api/accounting";
import { useTenantContextStore } from "@/stores/tenant-context-store";

type Allocation = { lineId: string; position: AccountingOpenPosition; amount: number | null };

export function ReceiptAllocationEditor({ businessId, paymentId, documentNumber, inline = false, onClose, onCorrected, onBusyChange }: {
  businessId: string; paymentId: string; documentNumber: string; inline?: boolean;
  onClose: () => void; onCorrected: (documentId: string) => void; onBusyChange?: (busy: boolean) => void;
}) {
  const tenantId = useTenantContextStore(state => state.selectedTenantId);
  const dates = useBusinessDates(businessId);
  const [id] = useState(() => crypto.randomUUID());
  const [date] = useState(() => dates.today());
  const [reason, setReason] = useState("");
  const [selectedCenter, setSelectedCenter] = useState<AccountingCostCenter>();
  const [rows, setRows] = useState<Allocation[]>([]);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string>();
  const [result, setResult] = useState<string>();
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => { heading.current?.focus(); }, []);
  const capture = useQuery({
    queryKey: ["receipt-allocation-correction", tenantId, businessId, paymentId],
    queryFn: () => accountingApi.receiptAllocationCapture(paymentId),
    retry: false,
    refetchOnWindowFocus: false,
    refetchOnReconnect: false,
  });
  const center = useSingleActiveCostCenter(tenantId, capture.isSuccess);
  const actualCenter = selectedCenter ?? center.sole;
  const receipt = capture.data;
  const used = new Set([...(receipt?.applications.map(row => row.receivableId) ?? []),
    ...rows.map(row => row.position.subledgerId)]);
  const applied = Math.round(rows.reduce((sum, row) => sum + (row.amount ?? 0), 0) * 10_000) / 10_000;
  const valid = rows.every(({ amount, position }) => amount != null && amount > 0 && amount <= position.availableAmount);
  const displayError = error ?? (capture.error instanceof Error ? capture.error.message : undefined);
  const locked = busy || !!result;

  async function submit() {
    if (locked || !receipt || !actualCenter || !reason.trim() || !rows.length || !valid || applied !== receipt.amount) return;
    setBusy(true);
    onBusyChange?.(true);
    setError(undefined);
    try {
      const accepted = await accountingApi.correctReceiptAllocation(paymentId, {
        correctionId: id, occurredAt: dates.dateTimeAt(`${date}T12:00`), reason: reason.trim(),
        costCenterId: actualCenter.costCenterId,
        allocations: rows.map(({ lineId, position, amount }) => ({
          lineId, receivableId: position.subledgerId, accountId: position.accountId!, amount: amount!,
        })),
      });
      setResult(accepted.status === "Posted" ? "Corrección contabilizada." : "Corrección registrada. Consulta el estado en el historial.");
      onCorrected(accepted.documentId);
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : "No se pudo corregir el recibo.");
    } finally {
      setBusy(false);
      onBusyChange?.(false);
    }
  }

  const fields = <>
    {capture.isPending && <p role="status">Cargando aplicaciones del recibo…</p>}
    {displayError && <p role="alert" className="text-sm text-destructive">{displayError}</p>}
    {receipt && !result && <div className="space-y-4">
      <div className="rounded-lg border p-3 text-sm">
        <p className="font-medium">Importe del recibo {formatCurrency(receipt.amount, "COP", 4)}</p>
        <p className="mt-2 text-muted-foreground">Facturas aplicadas originalmente</p>
        <ul className="mt-2 space-y-1 text-muted-foreground">
          {receipt.applications.map(row => <li key={row.receivableId} className="flex justify-between gap-2">
            <span>{row.documentNumber}</span><span>{formatCurrency(row.amount, "COP", 4)}</span>
          </li>)}
        </ul>
      </div>
      <div className="space-y-2">
        <Label>Centro de costo</Label>
        <CostCenterSelect ariaLabel="Centro de costo" value={actualCenter?.costCenterId ?? null}
          selected={actualCenter} onChange={(_, row) => setSelectedCenter(row)} disabled={locked} />
      </div>
      <div className="space-y-2">
        <Label htmlFor="receipt-allocation-reason">Motivo de la corrección</Label>
        <Input id="receipt-allocation-reason" value={reason} maxLength={500} disabled={locked}
          onChange={event => setReason(event.target.value)} />
      </div>
      <PagedEntitySelect<AccountingOpenPosition>
        queryKey={["receipt-allocation-destinations", tenantId, businessId, receipt.partyId, date]}
        value="" ariaLabel="Agregar factura" placeholder="Agregar factura" disabled={locked || rows.length >= 100}
        searchPlaceholder="Buscar por número de factura…"
        loadPage={async (search, page, pageSize) => {
          const response = await accountingApi.openPositions({
            subledgerKind: "Receivable", partyId: receipt.partyId, effectiveOn: date, search, page, pageSize,
          });
          return { ...response, totalPages: Math.ceil(response.totalCount / response.pageSize) };
        }}
        getOption={position => !used.has(position.subledgerId) && position.accountId && position.accountIsActive &&
          !position.openingLinkIssue && position.availableAmount > 0 && position.currencyCode === "COP"
          ? { value: position.subledgerId, label: position.fiscalNumber ?? position.documentNumber,
              description: formatCurrency(position.availableAmount, "COP", 4) } : null}
        onChange={(_, __, position) => {
          if (position && !used.has(position.subledgerId)) {
            setRows([...rows, { lineId: crypto.randomUUID(), position, amount: null }]);
          }
        }} />
      <ul className="space-y-2">
        {rows.map(({ lineId, position, amount }) => <li key={lineId}
          className="grid grid-cols-[minmax(0,1fr)_minmax(6rem,10rem)_auto] items-center gap-2 rounded-lg border p-2">
          <div className="min-w-0 break-words text-sm">
            <p>{position.fiscalNumber ?? position.documentNumber}</p>
            <p className="text-xs text-muted-foreground">Saldo {formatCurrency(position.availableAmount, "COP", 4)}</p>
          </div>
          <FormattedNumberInput kind="currency" ariaLabel={`Valor para ${position.documentNumber}`}
            placeholder="0" value={amount ?? ""} disabled={locked}
            invalid={amount != null && (amount <= 0 || amount > position.availableAmount)}
            onValueChange={value => setRows(current => current.map(row => row.lineId === lineId ? { ...row, amount: value } : row))} />
          <Button size="icon" variant="ghost" type="button" aria-label={`Quitar ${position.documentNumber}`}
            disabled={locked} onClick={() => setRows(current => current.filter(row => row.lineId !== lineId))}><Trash2 /></Button>
        </li>)}
      </ul>
      <p className="text-sm font-medium">A aplicar {formatCurrency(applied, "COP", 4)} de {formatCurrency(receipt.amount, "COP", 4)}</p>
    </div>}
    {result && <p role="status">{result}</p>}
    <DialogFooter className={inline ? "mt-3" : undefined}>
      <Button variant="outline" disabled={busy} onClick={onClose}>{result ? "Cerrar" : "Cancelar"}</Button>
      {!result && <Button disabled={busy || !receipt || !actualCenter || !reason.trim() || !rows.length || !valid || applied !== receipt.amount}
        onClick={() => void submit()}>{busy ? "Guardando…" : "Guardar cambios"}</Button>}
    </DialogFooter>
  </>;
  const reference = receipt ? `${documentNumber} · ${receipt.partyName}` : documentNumber;

  if (inline) return <section aria-label="Editar aplicaciones del recibo" className="space-y-3 rounded-xl border bg-card p-4">
    <h2 ref={heading} tabIndex={-1} className="font-semibold focus:outline-none">Editar aplicaciones del recibo</h2>
    {fields}
  </section>;

  return <Dialog open onOpenChange={open => { if (!open && !busy) onClose(); }}>
    <DialogContent showClose={!busy} onInteractOutside={event => event.preventDefault()}
      className="max-h-[94dvh] w-[calc(100%-2rem)] max-w-2xl overflow-y-auto">
      <DialogHeader>
        <DialogTitle>Editar recibo de caja</DialogTitle>
        <DialogDescription>{reference}</DialogDescription>
      </DialogHeader>
      {fields}
    </DialogContent>
  </Dialog>;
}
