"use client";

import type { ReactNode } from "react";
import { Printer } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { formatCurrency } from "@/lib/utils";

type DetailField = readonly [label: string, value: ReactNode];
type DetailAmount = readonly [label: string, amount: number];

export function ReturnDetailsDialog({ title, party, fields, lines, showQuantity, notes, amounts, total, settlement,
  printing, onClose, onPrint }: {
  title: string;
  party: string;
  fields: readonly DetailField[];
  lines: readonly { id: string | number; description: string; quantity: number; total: number }[];
  showQuantity: boolean;
  notes?: string | null;
  amounts: readonly DetailAmount[];
  total: number;
  settlement?: readonly DetailAmount[];
  printing: boolean;
  onClose: () => void;
  onPrint: () => void;
}) {
  return <Dialog open onOpenChange={(open) => { if (!open) onClose(); }}>
    <DialogContent className="flex max-h-[92dvh] w-[calc(100%-1.5rem)] max-w-4xl flex-col gap-0 overflow-hidden rounded-xl p-0">
      <DialogHeader className="shrink-0 border-b px-4 py-4 pr-12 text-left sm:px-6">
        <DialogTitle className="text-xl leading-snug wrap-anywhere">{title}</DialogTitle>
        <DialogDescription className="wrap-anywhere">{party}</DialogDescription>
      </DialogHeader>
      <div className="min-h-0 space-y-5 overflow-y-auto px-4 py-5 sm:px-6">
        <dl className="grid gap-x-6 gap-y-3 text-sm sm:grid-cols-2 lg:grid-cols-3">
          {fields.map(([label, value]) => <div key={label} className="min-w-0 space-y-1">
            <dt className="text-muted-foreground">{label}</dt>
            <dd className="font-medium wrap-anywhere">{value}</dd>
          </div>)}
        </dl>

        {lines.length > 0 && <div className="overflow-hidden rounded-xl border">
          <Table aria-label={showQuantity ? "Productos y cargos" : "Conceptos de la nota"} className="min-w-0">
            <TableHeader><TableRow>
              <TableHead scope="col">{showQuantity ? "Producto / cargo" : "Concepto"}</TableHead>
              {showQuantity && <TableHead scope="col" className="w-24 text-right">Cantidad</TableHead>}
              <TableHead scope="col" className="w-32 text-right">Importe</TableHead>
            </TableRow></TableHeader>
            <TableBody>{lines.map((line) => <TableRow key={line.id}>
              <TableCell className="wrap-anywhere">{line.description}</TableCell>
              {showQuantity && <TableCell className="text-right tabular-nums">{line.quantity}</TableCell>}
              <TableCell className="text-right whitespace-nowrap tabular-nums">{formatCurrency(line.total)}</TableCell>
            </TableRow>)}</TableBody>
          </Table>
        </div>}

        <div className="grid items-start gap-4 sm:grid-cols-[minmax(0,1fr)_minmax(17rem,22rem)]">
          {notes && <div className="min-w-0 space-y-1 text-sm">
            <h3 className="font-medium">Observación</h3>
            <p className="whitespace-pre-wrap wrap-anywhere text-muted-foreground">{notes}</p>
          </div>}
          <div className="overflow-hidden rounded-xl border bg-card sm:col-start-2">
            <Table aria-label="Resumen de importes" className="min-w-0">
              <TableBody>
                {amounts.map(([label, amount]) => <AmountRow key={label} label={label} amount={amount} />)}
                <AmountRow label="Total devuelto" amount={total} total />
              </TableBody>
              {!!settlement?.length && <TableBody className="border-t">
                {settlement.map(([label, amount]) => <AmountRow key={label} label={label} amount={amount} />)}
              </TableBody>}
            </Table>
          </div>
        </div>
      </div>
      <DialogFooter className="shrink-0 border-t px-4 py-3 sm:px-6">
        <Button type="button" variant="outline" onClick={onClose}>Cerrar</Button>
        <Button type="button" disabled={printing} onClick={onPrint}>
          <Printer className="mr-2 size-4" />{printing ? "Preparando…" : "Reimprimir"}
        </Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>;
}

function AmountRow({ label, amount, total }: { label: string; amount: number; total?: boolean }) {
  return <TableRow className={total ? "bg-primary/10 font-semibold" : undefined}>
    <th scope="row" className="px-3 py-2 text-left font-medium">{label}</th>
    <TableCell className="px-3 py-2 text-right whitespace-nowrap tabular-nums">{formatCurrency(amount)}</TableCell>
  </TableRow>;
}
