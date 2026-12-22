"use client";

import { useState } from "react";
import { keepPreviousData, useQuery } from "@tanstack/react-query";
import type { ColumnDef, OnChangeFn, SortingState } from "@tanstack/react-table";
import { Eye, Pencil, Printer } from "lucide-react";
import { toast } from "sonner";
import { PartyRoleSelect } from "@/components/parties/party-role-select";
import { DataTable } from "@/components/tables/data-table";
import { ServerSearchInput } from "@/components/tables/server-search-input";
import { Button } from "@/components/ui/button";
import { DatePicker } from "@/components/ui/date-picker";
import { Dialog, DialogContent, DialogDescription, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Label } from "@/components/ui/label";
import { formatCurrency, formatDateTime } from "@/lib/utils";
import { fiscalStatusLabel } from "@/lib/accounting-labels";
import { purchaseReturnsApi, type ReturnableReceipt, type SupplierNoteDetail, type SupplierNoteSummary } from "@/services/api/purchase-returns";
import { tenantsApi } from "@/services/api/tenants";
import { printPosHtmlDocument } from "@/services/pos/pos-browser-print";
import { useBusinessContextStore } from "@/stores/business-context-store";
import { useTenantContextStore } from "@/stores/tenant-context-store";

type SupplierNote = SupplierNoteSummary & SupplierNoteDetail;
type NoteAction = "detail" | "print" | "edit";
const defaultSort: SortingState = [{ id: "returnedAt", desc: true }];
const defaultFilters = { page: 1, pageSize: 25, search: "", supplierId: "", from: "", to: "" };

export function PurchaseReturnHistory({ active, canEdit, onEdit }: {
  active: boolean;
  canEdit: boolean;
  onEdit: (note: SupplierNote, receipt?: ReturnableReceipt) => void;
}) {
  const tenant = useTenantContextStore((state) => state.selectedTenantId);
  const business = useBusinessContextStore((state) => state.selectedBusinessId);
  const timeZone = useBusinessContextStore((state) => state.businesses.find((entry) => entry.businessId === state.selectedBusinessId)?.timeZone);
  const [params, setParams] = useState(defaultFilters);
  const [sorting, setSorting] = useState(defaultSort);
  const [detail, setDetail] = useState<SupplierNote | null>(null);
  const [busy, setBusy] = useState(false);
  const order = sorting[0] ?? defaultSort[0];
  const notes = useQuery({
    queryKey: ["supplier-notes", tenant, business, params, order],
    queryFn: () => purchaseReturnsApi.listNotes({ ...params, search: params.search.trim() || undefined,
      supplierId: params.supplierId || undefined, from: params.from || undefined, to: params.to || undefined,
      sortBy: order.id, sortDirection: order.desc ? "desc" : "asc" }),
    enabled: active && !!tenant && !!business,
    placeholderData: keepPreviousData,
  });

  const changeFilter = (name: "search" | "supplierId" | "from" | "to", value: string) =>
    setParams((previous) => ({ ...previous, [name]: value, page: 1 }));
  const changeSort: OnChangeFn<SortingState> = (updater) => {
    setSorting((previous) => {
      const next = typeof updater === "function" ? updater(previous) : updater;
      return next.length ? next.slice(0, 1) : defaultSort;
    });
    setParams((previous) => ({ ...previous, page: 1 }));
  };

  async function open(item: SupplierNoteSummary, action: NoteAction) {
    if (busy || !tenant || !business) return;
    setBusy(true);
    try {
      const [noteDetail, receipt] = await Promise.all([
        detail?.returnId === item.returnId ? detail : purchaseReturnsApi.getNote(item.returnId),
        action === "edit" && item.originalGoodsReceiptId ? purchaseReturnsApi.getReceipt(item.originalGoodsReceiptId) : undefined,
      ]);
      if (useTenantContextStore.getState().selectedTenantId !== tenant ||
          useBusinessContextStore.getState().selectedBusinessId !== business) return;
      const note = { ...item, ...noteDetail };
      if (action === "detail") { setDetail(note); return; }
      if (action === "print") { await printNote(note, tenant, timeZone); return; }
      if (!receipt && !note.discount && !note.unlinked) throw new Error("Esta nota ya no está disponible para edición.");
      const prior = new Map(note.lines.map((line) => [line.originalLineNumber, line.quantity]));
      setDetail(null);
      onEdit(note, receipt && { ...receipt, lines: receipt.lines.map((line) => {
        const own = prior.get(line.originalLineNumber) ?? 0;
        return { ...line, availableQuantity: line.availableQuantity + own, returnedQuantity: line.returnedQuantity - own };
      }) });
    } catch (error) {
      toast.error(error instanceof Error ? error.message : "No fue posible consultar o imprimir la devolución.");
    } finally { setBusy(false); }
  }

  function actions(item: SupplierNoteSummary) {
    return <div className="flex gap-1">
      <Button type="button" variant="ghost" size="icon" disabled={busy} aria-label="Ver detalle" title="Ver detalle" onClick={() => void open(item, "detail")}><Eye /></Button>
      <Button type="button" variant="ghost" size="icon" disabled={busy} aria-label="Reimprimir" title="Reimprimir" onClick={() => void open(item, "print")}><Printer /></Button>
      {canEdit && item.posted && !item.isFiscal && <Button type="button" variant="ghost" size="icon" disabled={busy}
        aria-label="Editar nota" title="Editar nota" onClick={() => void open(item, "edit")}><Pencil /></Button>}
    </div>;
  }

  const columns: ColumnDef<SupplierNoteSummary>[] = [
    { accessorKey: "documentNumber", header: "Devolución", cell: ({ row }) => <div className="font-medium">
      {row.original.documentNumber}<p className="text-xs font-normal text-muted-foreground">{noteType(row.original)}</p>
    </div> },
    { id: "original", header: "Documento original", enableSorting: false, cell: ({ row }) => <div>
      {row.original.originalDocumentNumber ?? "—"}
      {row.original.supplierInvoiceNumber && <p className="text-xs text-muted-foreground">Factura {row.original.supplierInvoiceNumber}</p>}
    </div> },
    { accessorKey: "supplierName", header: "Proveedor", cell: ({ row }) => <span className="block max-w-60 whitespace-normal wrap-anywhere">{row.original.supplierName}</span> },
    { accessorKey: "returnedAt", header: "Fecha", cell: ({ row }) => formatDateTime(row.original.returnedAt, timeZone) },
    { accessorKey: "totalAmount", header: "Total", cell: ({ row }) => formatCurrency(row.original.totalAmount) },
    { id: "status", header: "Estado", enableSorting: false, cell: ({ row }) => <div>
      {noteStatus(row.original)}
      {row.original.isFiscal && <p className="text-xs text-muted-foreground">DIAN · {fiscalStatusLabel(row.original.fiscalStatus)}</p>}
    </div> },
    { id: "actions", header: "Acciones", enableSorting: false, cell: ({ row }) => actions(row.original) },
  ];

  if (!active) return null;
  return <div className="min-w-0 space-y-4">
    <section className="grid gap-3 rounded-2xl border bg-card p-4 sm:grid-cols-2 xl:grid-cols-4">
      <div className="min-w-0 space-y-2"><Label>Documento</Label><ServerSearchInput value={params.search}
        onSearch={(value) => changeFilter("search", value)} isSearching={notes.isFetching} placeholder="Devolución, entrada o factura" /></div>
      <div className="min-w-0 space-y-2"><Label>Proveedor</Label><PartyRoleSelect role="Supplier" ariaLabel="Proveedor" value={params.supplierId}
        leadingOptions={[{ value: "", label: "Todos los proveedores" }]} onChange={(value) => changeFilter("supplierId", value)} /></div>
      <div className="min-w-0 space-y-2"><Label htmlFor="purchase-returns-from">Devoluciones desde</Label><DatePicker id="purchase-returns-from" max={params.to} value={params.from} onChange={(value) => changeFilter("from", value)} /></div>
      <div className="min-w-0 space-y-2"><Label htmlFor="purchase-returns-to">Hasta</Label><DatePicker id="purchase-returns-to" min={params.from} value={params.to} onChange={(value) => changeFilter("to", value)} /></div>
      {(params.search || params.supplierId || params.from || params.to) && <div className="sm:col-span-2 xl:col-span-4">
        <Button variant="ghost" size="sm" onClick={() => setParams((previous) => ({ ...defaultFilters, pageSize: previous.pageSize }))}>Limpiar filtros</Button>
      </div>}
    </section>
    {notes.isError ? <div role="alert" className="flex flex-wrap items-center justify-between gap-3 rounded-xl border p-4">
      <p>{notes.error.message}</p><Button variant="outline" onClick={() => void notes.refetch()}>Reintentar</Button>
    </div> : <DataTable columns={columns} data={notes.data?.items ?? []} isLoading={notes.isLoading}
      page={params.page} pageSize={params.pageSize} totalItems={notes.data?.totalCount}
      pageCount={Math.ceil((notes.data?.totalCount ?? 0) / params.pageSize)} enableRowSelection={false}
      sorting={sorting} onSortingChange={changeSort}
      cardRenderer={(item) => <article className="space-y-3 rounded-xl border bg-card p-4">
        <div className="flex justify-between gap-3">
          <div className="min-w-0"><p className="font-semibold wrap-anywhere">{item.documentNumber}</p>
            <p className="text-sm wrap-anywhere">{item.supplierName}</p></div>
          <p className="shrink-0 text-sm font-semibold">{formatCurrency(item.totalAmount)}</p>
        </div>
        <div className="space-y-1 text-xs text-muted-foreground">
          <p>{noteType(item)} · {formatDateTime(item.returnedAt, timeZone)}</p>
          {item.originalDocumentNumber && <p>Entrada {item.originalDocumentNumber}</p>}
          {item.supplierInvoiceNumber && <p>Factura {item.supplierInvoiceNumber}</p>}
        </div>
        <div className="flex items-center justify-between gap-2 border-t pt-2"><div className="text-xs">
          <p>{noteStatus(item)}</p>{item.isFiscal && <p className="text-muted-foreground">DIAN · {fiscalStatusLabel(item.fiscalStatus)}</p>}
        </div>{actions(item)}</div>
      </article>}
      onPaginationChange={(page, pageSize) => setParams((previous) => ({ ...previous, page, pageSize }))} />}
    <Dialog open={!!detail} onOpenChange={(open) => { if (!open) setDetail(null); }}>
      <DialogContent className="max-h-[85dvh] overflow-y-auto sm:max-w-3xl">
        <DialogHeader><DialogTitle>Devolución {detail?.documentNumber}</DialogTitle>
          <DialogDescription>{detail?.supplierName}</DialogDescription></DialogHeader>
        {detail && <div className="space-y-4">
          <dl className="grid gap-3 text-sm sm:grid-cols-2">{noteFields(detail, timeZone).map(([label, value]) => <div key={label}>
            <dt className="text-muted-foreground">{label}</dt><dd className="wrap-anywhere font-medium">{value}</dd>
          </div>)}</dl>
          {detail.lines.length > 0 && <table className="w-full text-sm"><thead><tr className="border-b text-left">
            <th className="py-2">Producto</th><th className="px-2">Cantidad</th><th className="text-right">Total</th>
          </tr></thead><tbody>{detail.lines.map((line) => <tr key={line.originalLineNumber} className="border-b">
            <td className="py-2 wrap-anywhere">{line.description}</td><td className="px-2 tabular-nums">{line.quantity}</td>
            <td className="text-right tabular-nums">{formatCurrency(line.lineTotal)}</td>
          </tr>)}</tbody></table>}
          <dl className="space-y-1 text-sm">{noteAmounts(detail).map(([label, value]) => <div key={label} className="flex justify-between gap-3">
            <dt>{label}</dt><dd className="font-medium tabular-nums">{formatCurrency(value)}</dd>
          </div>)}</dl>
          {detail.notes && <p className="whitespace-pre-wrap wrap-anywhere text-sm">{detail.notes}</p>}
          <Button type="button" disabled={busy} onClick={() => void open(detail, "print")}><Printer className="mr-2 size-4" />Reimprimir</Button>
        </div>}
      </DialogContent>
    </Dialog>
  </div>;
}

function noteType(note: SupplierNoteSummary) {
  if (note.isUnlinked) return "Productos sin compra";
  return note.originalGoodsReceiptId ? "Devolución de productos" : "Nota por valor";
}

function noteStatus(note: SupplierNoteSummary) {
  if (note.posted) return "Contabilizada";
  if (note.accountingStatus === "CommercialEffectsApplied") return "Aplicada";
  return note.status === "Processed" ? "Pendiente de contabilizar" : "Aceptada";
}

function noteFields(note: SupplierNote, timeZone?: string): Array<[string, string]> {
  const fields: Array<[string, string]> = [["Fecha", formatDateTime(note.returnedAt, timeZone)], ["Tipo", noteType(note)],
    ["Motivo", note.reasonName], ["Estado", noteStatus(note)]];
  if (note.isFiscal) fields.push(["Nota de ajuste DIAN", fiscalStatusLabel(note.fiscalStatus)]);
  if (note.originalDocumentNumber) fields.push(["Entrada original", note.originalDocumentNumber]);
  if (note.supplierInvoiceNumber) fields.push(["Factura del proveedor", note.supplierInvoiceNumber]);
  if (note.adjustedPayableNumber) fields.push(["Obligación ajustada", note.adjustedPayableNumber]);
  if (note.supplierCreditAccount && (note.supplierCreditAmount ?? 0) > 0)
    fields.push(["Auxiliar del saldo a favor", `${note.supplierCreditAccount.code} · ${note.supplierCreditAccount.name}`]);
  return fields;
}

function noteAmounts(note: SupplierNote): Array<[string, number]> {
  const amounts: Array<[string, number]> = [["Base", note.netAmount], ["Impuestos", note.taxAmount], ["Total", note.totalAmount]];
  if (note.withholdingAmount > 0) amounts.push(["Retenciones reversadas", note.withholdingAmount]);
  if (note.payableCreditAmount != null) amounts.push(["Aplicado a cuentas por pagar", note.payableCreditAmount]);
  if (note.supplierCreditAmount != null) amounts.push(["Saldo a favor generado", note.supplierCreditAmount]);
  return amounts;
}

function printNote(note: SupplierNote, tenantId: string, timeZone?: string) {
  const branding = tenantsApi.readyPrintBranding();
  const company = branding?.displayName ?? useTenantContextStore.getState().tenants.find((entry) => entry.tenantId === tenantId)?.name;
  const lines = note.lines.map((line) => `<tr><td>${html(line.description)}</td><td>${line.quantity}</td><td>${formatCurrency(line.lineTotal)}</td></tr>`).join("");
  const fields = noteFields(note, timeZone).map(([label, value]) => `<p><strong>${label}</strong> ${html(value)}</p>`).join("");
  const amounts = noteAmounts(note).map(([label, value]) => `<tr><td>${label}</td><td>${formatCurrency(value)}</td></tr>`).join("");
  return printPosHtmlDocument(`<!doctype html><html lang="es"><head><meta charset="utf-8"><title>${html(note.documentNumber)}</title>
    <style>body{margin:12mm;font:14px system-ui;color:#151515}h1{font-size:22px}img{width:auto;max-width:120px;max-height:60px}p{white-space:pre-wrap;overflow-wrap:anywhere}table{width:100%;border-collapse:collapse;margin:1em 0}th,td{text-align:left;border-bottom:1px solid #bbb;padding:6px}th:last-child,td:last-child{text-align:right}</style></head>
    <body>${branding?.logoUrl ? `<img src="${html(branding.logoUrl)}" alt="">` : ""}${company ? `<p>${html(company)}</p>` : ""}<h1>Devolución ${html(note.documentNumber)}</h1><p>${html(note.supplierName)}</p>${fields}
    ${lines ? `<table><thead><tr><th>Producto</th><th>Cantidad</th><th>Total</th></tr></thead><tbody>${lines}</tbody></table>` : ""}
    <table><tbody>${amounts}</tbody></table>${note.notes ? `<p>${html(note.notes)}</p>` : ""}</body></html>`, "No fue posible abrir la impresión de la devolución.");
}

function html(value: string) {
  return value.replaceAll("&", "&amp;").replaceAll("<", "&lt;").replaceAll(">", "&gt;").replaceAll('"', "&quot;");
}
