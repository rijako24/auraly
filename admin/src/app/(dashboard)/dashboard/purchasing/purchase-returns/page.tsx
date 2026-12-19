"use client";

import { useMemo, useRef, useState } from "react";
import { useQuery } from "@tanstack/react-query";
import type { ColumnDef } from "@tanstack/react-table";
import { ArrowDownLeft, PackageCheck, RotateCcw, WalletCards } from "lucide-react";
import { toast } from "sonner";
import { DataTable } from "@/components/tables/data-table";
import { ServerSearchInput } from "@/components/tables/server-search-input";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent } from "@/components/ui/card";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { FormattedNumberInput } from "@/components/ui/formatted-number-input";
import { DatePicker } from "@/components/ui/date-picker";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { Textarea } from "@/components/ui/textarea";
import { useConfirmPurchaseReturn, useReturnableReceipts } from "@/hooks/use-purchase-returns";
import { purchaseReturnsApi, type ReturnableReceipt, type ReturnableReceiptListItem, type SupplierNoteDetail, type SupplierNoteSummary } from "@/services/api/purchase-returns";
import { useAuthStore } from "@/stores/auth-store";
import { useBusinessContextStore } from "@/stores/business-context-store";
import { useTenantContextStore } from "@/stores/tenant-context-store";
import { formatCurrency, formatDateTime } from "@/lib/utils";
import { AccountSelect } from "@/components/accounting/account-select";
import { CostCenterSelect, useSingleActiveCostCenter } from "@/components/accounting/cost-center-select";
import { SupplierSiteSelect } from "@/components/parties/supplier-site-select";
import { inventoryApi } from "@/services/api/inventory";

export default function PurchaseReturnsPage() {
  const tenantId = useTenantContextStore(state => state.selectedTenantId);
  const businessId = useBusinessContextStore(state => state.selectedBusinessId);
  return <PurchaseReturnsWorkspace key={`${tenantId}:${businessId}`} />;
}

function PurchaseReturnsWorkspace() {
  const permissions = useAuthStore((state) => new Set(state.user?.permissions ?? []));
  const canCreate = permissions.has("purchasing.purchase-returns.create");
  const [page, setPage] = useState(1);
  const [pageSize, setPageSize] = useState(25);
  const [search, setSearch] = useState("");
  const [from, setFrom] = useState("");
  const [to, setTo] = useState("");
  const [onlyAvailable, setOnlyAvailable] = useState(true);
  const [notesVisible, setNotesVisible] = useState(false);
  const [editing, setEditing] = useState<SupplierNoteDetail & SupplierNoteSummary>();
  const [discountOpen, setDiscountOpen] = useState(false);
  const [selected, setSelected] = useState<ReturnableReceipt>();
  const list = useReturnableReceipts({ page, pageSize, search: search.trim() || undefined,
    from: from || undefined, to: to || undefined,
    withAvailableQuantity: onlyAvailable || undefined }, !notesVisible);

  const columns = useMemo<ColumnDef<ReturnableReceiptListItem>[]>(() => [
    {
      accessorKey: "documentNumber", header: "Entrada",
      cell: ({ row }) => <div>
        <p className="font-semibold">{row.original.documentNumber}</p>
        <p className="text-xs text-muted-foreground">
          {row.original.supplierInvoiceNumber
            ? `Factura proveedor ${row.original.supplierInvoiceNumber}`
            : "Sin factura de proveedor"}
        </p>
      </div>,
    },
    { accessorKey: "supplierName", header: "Proveedor" },
    { accessorKey: "warehouseName", header: "Bodega" },
    {
      accessorKey: "grandTotal", header: "Recibido / devuelto",
      cell: ({ row }) => <div>
        <p className="font-medium">{formatCurrency(row.original.grandTotal)}</p>
        <p className="text-xs text-muted-foreground">
          Devuelto {formatCurrency(row.original.returnedTotal)}
        </p>
      </div>,
    },
    {
      accessorKey: "hasAvailableQuantity", header: "Disponibilidad",
      cell: ({ row }) => row.original.hasAvailableQuantity
        ? <Badge variant="secondary">Con saldo por devolver</Badge>
        : <Badge variant="outline">Devuelta completamente</Badge>,
    },
    {
      accessorKey: "receivedAt", header: "Recibida",
      cell: ({ row }) => formatDateTime(row.original.receivedAt),
    },
  ], []);

  const open = async (item: ReturnableReceiptListItem) => {
    if (!item.hasAvailableQuantity) {
      toast.info("Esta entrada ya no tiene cantidades disponibles para devolver.");
      return;
    }
    try { setSelected(await purchaseReturnsApi.getReceipt(item.goodsReceiptId)); }
    catch { toast.error("No fue posible consultar la entrada y sus cantidades disponibles."); }
  };

  return <div className="space-y-6">
    <header className="flex flex-col justify-between gap-4 lg:flex-row lg:items-end">
      <div>
        <p className="text-sm font-medium text-primary">Compras e inventario</p>
        <h1 className="text-3xl font-semibold tracking-tight">Devoluciones a proveedores</h1>
        <p className="mt-1 max-w-3xl text-muted-foreground">
          Selecciona una entrada procesada. Auraly conserva el costo original y compensa
          inventario, cuenta por pagar y contabilidad sin alterar el documento recibido.
        </p>
      </div>
      {canCreate && permissions.has("purchasing.purchase-returns.confirm") &&
        <Button onClick={() => setDiscountOpen(true)}>Nota crédito por valor</Button>}
    </header>

    <div className="flex flex-wrap gap-2">
      <Button variant={notesVisible ? "outline" : "secondary"} aria-pressed={!notesVisible} onClick={() => setNotesVisible(false)}>Compras</Button>
      <Button variant={notesVisible ? "secondary" : "outline"} aria-pressed={notesVisible} onClick={() => setNotesVisible(true)}>Notas crédito</Button>
    </div>
    {notesVisible ? <SupplierNotes canEdit={canCreate && permissions.has("purchasing.purchase-returns.confirm")}
      onEdit={(note, receipt) => { setEditing(note); setSelected(receipt); setDiscountOpen(!!note.discount); }} /> : <>
    <section className="grid gap-3 md:grid-cols-3">
      <Summary icon={PackageCheck} label="Entradas encontradas" value={String(list.data?.totalCount ?? 0)} />
      <Summary icon={ArrowDownLeft} label="Efecto físico" value="Salida al costo original" />
      <Summary icon={WalletCards} label="Efecto financiero" value="CxP o saldo a favor" />
    </section>

    <section className="grid gap-3 rounded-2xl border bg-card p-4 md:grid-cols-[minmax(16rem,1fr)_11rem_11rem_auto] md:items-end">
      <ServerSearchInput value={search} onSearch={(value) => { setSearch(value); setPage(1); }} isSearching={list.isFetching} placeholder="Entrada, factura, proveedor, bodega o producto" />
      <div className="space-y-2"><Label>Desde</Label><DatePicker value={from} onChange={(value) => { setFrom(value); setPage(1); }} /></div>
      <div className="space-y-2"><Label>Hasta</Label><DatePicker value={to} onChange={(value) => { setTo(value); setPage(1); }} /></div>
      <Button variant={onlyAvailable ? "secondary" : "outline"} onClick={() => { setOnlyAvailable((value) => !value); setPage(1); }}>Solo con saldo</Button>
    </section>

    <DataTable columns={columns} data={list.data?.items ?? []} isLoading={list.isLoading}
      page={list.data?.page} pageSize={list.data?.pageSize} pageCount={list.data?.totalPages}
      totalItems={list.data?.totalCount} enableRowSelection={false}
      onPaginationChange={(next, size) => { setPage(next); setPageSize(size); }}
      onRowClick={canCreate ? open : undefined} />

    </>}
    <ReturnEditor editing={editing} key={editing?.returnId ?? selected?.goodsReceiptId ?? String(discountOpen)} receipt={selected} open={!!selected || discountOpen} canConfirm={permissions.has("purchasing.purchase-returns.confirm")} canManageReasons={permissions.has("inventory.reasons.manage")}
      onClose={() => { setSelected(undefined); setDiscountOpen(false); setEditing(undefined); }} />
  </div>;
}

function SupplierNotes({ canEdit, onEdit }: {
  canEdit: boolean;
  onEdit: (note: SupplierNoteDetail & SupplierNoteSummary, receipt?: ReturnableReceipt) => void;
}) {
  const tenant = useTenantContextStore(state => state.selectedTenantId);
  const business = useBusinessContextStore(state => state.selectedBusinessId);
  const [params, setParams] = useState({ page: 1, pageSize: 25, search: "" });
  const [loading, setLoading] = useState<string>();
  const notes = useQuery({
    queryKey: ["supplier-notes", tenant, business, params],
    queryFn: () => purchaseReturnsApi.listNotes(params),
    enabled: !!tenant && !!business,
  });
  const edit = async (row: SupplierNoteSummary) => {
    setLoading(row.returnId);
    try {
      const [detail, receipt] = await Promise.all([
        purchaseReturnsApi.getNote(row.returnId),
        row.originalGoodsReceiptId ? purchaseReturnsApi.getReceipt(row.originalGoodsReceiptId) : undefined,
      ]);
      if (!detail || (!receipt && !detail.discount)) {
        toast.error("Esta nota ya no está disponible para edición."); return;
      }
      const prior = new Map(detail.lines.map(line => [line.originalLineNumber, line.quantity]));
      onEdit({ ...row, ...detail }, receipt && { ...receipt, lines: receipt.lines.map(line => {
        const own = prior.get(line.originalLineNumber) ?? 0;
        return { ...line, availableQuantity: line.availableQuantity + own, returnedQuantity: line.returnedQuantity - own };
      }) });
    } catch (error) {
      toast.error(error instanceof Error ? error.message : "No se pudo abrir la nota.");
    } finally { setLoading(undefined); }
  };
  const columns: ColumnDef<SupplierNoteSummary>[] = [
    { accessorKey: "documentNumber", header: "Nota crédito", cell: ({ row }) => <>
      <p className="font-medium">{row.original.documentNumber}</p>
      <span className="text-xs text-muted-foreground">{formatDateTime(row.original.returnedAt)}</span></> },
    { accessorKey: "supplierName", header: "Proveedor" },
    { id: "type", header: "Tipo", cell: ({ row }) => row.original.originalGoodsReceiptId ? "Devolución" : "Por valor" },
    { accessorKey: "totalAmount", header: "Total", cell: ({ row }) => formatCurrency(row.original.totalAmount) },
    { id: "actions", header: "Estado", cell: ({ row }) => row.original.isFiscal ? "Nota de ajuste DIAN" :
      !row.original.posted ? "Sin contabilizar" : !canEdit ? "Contabilizada" :
        <Button variant="outline" size="sm" disabled={!!loading} onClick={() => edit(row.original)}>
          {loading === row.original.returnId ? "Abriendo…" : "Editar nota"}</Button> },
  ];
  return <>
    <ServerSearchInput value={params.search} isSearching={notes.isFetching} placeholder="Nota o proveedor"
      onSearch={search => setParams(prev => ({ ...prev, search, page: 1 }))} />
    {notes.isError ? <p role="alert">No se pudieron consultar las notas crédito.</p> :
      <DataTable columns={columns} data={notes.data?.items ?? []} isLoading={notes.isLoading}
        page={params.page} pageSize={params.pageSize} totalItems={notes.data?.totalCount}
        pageCount={Math.ceil((notes.data?.totalCount ?? 0) / params.pageSize)} enableRowSelection={false}
        onPaginationChange={(page, pageSize) => setParams(prev => ({ ...prev, page, pageSize }))} />}
  </>;
}

function ReturnEditor({ receipt, editing, open, canConfirm, canManageReasons, onClose }: {
  editing?: SupplierNoteDetail & SupplierNoteSummary;
  canManageReasons: boolean;
  receipt?: ReturnableReceipt; open: boolean; canConfirm: boolean; onClose: () => void;
}) {
  const businessId = useBusinessContextStore((state) => state.selectedBusinessId);
  const tenantId = useTenantContextStore((state) => state.selectedTenantId);
  const confirm = useConfirmPurchaseReturn();
  const [returnId] = useState(() => crypto.randomUUID());
  const returnedAt = useRef<string | null>(null);
  const reasonsQuery = useQuery({queryKey:["business-reasons",tenantId,businessId,"PurchaseReturn"],queryFn:()=>inventoryApi.businessReasons("PurchaseReturn"),enabled:open&&!!tenantId&&!!businessId});
  const [reason, setReason] = useState(editing?.reasonCode ?? "");
  const [notes, setNotes] = useState(editing?.notes ?? "");
  const [quantities, setQuantities] = useState<Record<number, number>>(() => Object.fromEntries(editing?.lines.map(line => [line.originalLineNumber, line.quantity]) ?? []));
  const { sole } = useSingleActiveCostCenter(tenantId, open && !receipt);
  const [discount, setDiscount] = useState(editing?.discount ?? { supplierId: "", partySiteId: "", accountId: "", costCenterId: "", amount: 0 });
  const centerId = discount.costCenterId || sole?.costCenterId || "";
  if (!open || !businessId) return null;
  const chosen = (receipt?.lines ?? []).filter((line) => (quantities[line.originalLineNumber] ?? 0) > 0);
  const estimatedTotal = !receipt ? discount.amount : chosen.reduce((total, line) => total +
    line.lineTotal * (quantities[line.originalLineNumber] ?? 0) / line.receivedQuantity, 0);

  const complete = receipt ? chosen.length > 0 : !!(discount.supplierId && discount.partySiteId && discount.accountId && centerId && discount.amount > 0);
  const submit = async () => {
    if (!reason) { toast.error("Selecciona un motivo de devolución."); return; }
    if (!complete) return;
    if (chosen.some((line) => (quantities[line.originalLineNumber] ?? 0) > line.availableQuantity)) {
      return;
    }
    try {
      const result = await confirm.mutateAsync({
        returnId, businessId, replacesReturnId: editing?.returnId,
        originalGoodsReceiptId: receipt?.goodsReceiptId ?? null,
        discount: receipt ? undefined : { ...discount, costCenterId: centerId },
        returnedAt: returnedAt.current ??= new Date().toISOString(), reasonCode: reason,
        notes: notes.trim() || null,
        lines: chosen.map((line) => ({
          originalLineNumber: line.originalLineNumber,
          quantity: quantities[line.originalLineNumber],
        })),
      });
      toast.success(`Nota crédito ${result.documentNumber} aceptada.`);
      onClose();
    } catch (error) { toast.error(error instanceof Error ? error.message : "No fue posible confirmar la devolución."); }
  };

  return <Dialog open={open} onOpenChange={(value) => { if (!value && !confirm.isPending) onClose(); }}>
    <DialogContent showClose={!confirm.isPending} className="max-h-[92vh] max-w-5xl overflow-y-auto">
      <DialogHeader>
        <DialogTitle className="flex items-center gap-2"><RotateCcw className="h-5 w-5 text-primary" /> {editing ? `Editar nota ${editing.documentNumber}` : receipt ? "Nueva devolución" : "Nota crédito por valor"}</DialogTitle>
        <DialogDescription>
          {receipt ? `${receipt.documentNumber} · ${receipt.supplierName} · ${receipt.warehouseName}`
            : "Descuento general sin compra asociada. Genera saldo a favor de la empresa con este proveedor."}
        </DialogDescription>
      </DialogHeader>

      {receipt ? <>
      <div className="grid gap-4 rounded-2xl border bg-muted/30 p-4 md:grid-cols-3">
        <Info label="Factura del proveedor" value={receipt.supplierInvoiceNumber ?? "Sin referencia"} />
        <Info label="Fecha de entrada" value={formatDateTime(receipt.receivedAt)} />
        <Info label="Total recibido" value={formatCurrency(receipt.grandTotal)} />
      </div>

      <div className="flex justify-end">
        <Button type="button" variant="outline" size="sm" disabled={confirm.isPending} onClick={() =>
          setQuantities(Object.fromEntries(receipt.lines
            .filter((line) => line.availableQuantity > 0)
            .map((line) => [line.originalLineNumber, line.availableQuantity])))}>
          Devolver todo lo disponible
        </Button>
      </div>

      <div className="overflow-hidden rounded-2xl border">
        <div className="hidden md:grid md:grid-cols-[minmax(0,1fr)_7rem_8rem_9rem] gap-3 bg-muted/60 px-4 py-3 text-xs font-semibold uppercase tracking-wide text-muted-foreground">
          <span>Producto</span><span>Recibido</span><span>Disponible</span><span>Devolver</span>
        </div>
        {receipt.lines.map((line) => <div key={line.originalLineNumber}
          className="grid grid-cols-2 items-center gap-3 border-t px-4 py-3 first-of-type:border-t-0 md:grid-cols-[minmax(0,1fr)_7rem_8rem_9rem]">
          <div className="col-span-2 min-w-0 wrap-anywhere md:col-span-1"><p className="font-medium">{line.description}</p><p className="text-xs text-muted-foreground">Costo {formatCurrency(line.unitCost)} · Devuelto {line.returnedQuantity}</p></div>
          <div className="min-w-0 wrap-anywhere tabular-nums"><span className="block text-xs text-muted-foreground md:hidden">Recibido</span>{line.receivedQuantity}</div>
          <div className="min-w-0 wrap-anywhere font-semibold tabular-nums text-primary"><span className="block text-xs font-normal text-muted-foreground md:hidden">Disponible</span>{line.availableQuantity}</div>
          <div className="col-span-2 min-w-0 space-y-1 md:col-span-1">
            <span className="block text-xs text-muted-foreground md:hidden">Devolver</span>
            <FormattedNumberInput maximumFractionDigits={6} ariaLabel={`Cantidad a devolver de ${line.description}`}
            disabled={confirm.isPending || line.availableQuantity <= 0} value={quantities[line.originalLineNumber] || ""}
            onValueChange={(amount) => setQuantities((current) => ({ ...current,
              [line.originalLineNumber]: amount ?? 0 }))} />
            {(quantities[line.originalLineNumber] ?? 0) > line.availableQuantity &&
              <p role="alert" className="text-xs text-destructive">La cantidad supera el saldo disponible.</p>}
          </div>
        </div>)}
      </div>

      </> : <fieldset disabled={confirm.isPending} className="grid gap-4 md:grid-cols-2">
        <div className="space-y-2"><Label>Proveedor y sede</Label>
          <SupplierSiteSelect disabled={!!editing} sourceKey="purchase-return-supplier-sites" value={discount.partySiteId}
            onChange={(partySiteId, item) => setDiscount({ ...discount, partySiteId, supplierId: item?.supplierId ?? "" })}/></div>
        <div className="space-y-2"><Label>Centro de costo</Label><CostCenterSelect value={centerId || null} selected={sole?.costCenterId === centerId ? sole : undefined}
          onChange={costCenterId => setDiscount({ ...discount, costCenterId: costCenterId ?? "" })} ariaLabel="Centro de costo del descuento"/></div>
        <div className="space-y-2"><Label>Cuenta del descuento</Label>
          <AccountSelect ariaLabel="Cuenta del descuento" value={discount.accountId} onChange={(accountId, account) => {
            if (account && !["Expense", "Revenue", "Cost"].includes(account.accountType)) {
              toast.error("Selecciona un auxiliar de ingreso, gasto o costo."); return;
            }
            setDiscount({ ...discount, accountId });
          }}/></div>
        <div className="space-y-2"><Label>Valor del descuento (COP)</Label>
          <FormattedNumberInput maximumFractionDigits={4} ariaLabel="Valor del descuento" value={discount.amount || ""}
            onValueChange={amount => setDiscount({ ...discount, amount: amount ?? 0 })}/></div>
      </fieldset>}
      <div className="grid gap-4 lg:grid-cols-[18rem_minmax(0,1fr)_14rem] lg:items-end">
        <div className="space-y-2"><div className="flex items-center justify-between gap-2"><Label>Motivo</Label>
          {canManageReasons && <a className="text-xs text-primary underline" href="/dashboard/settings/masters?reasonOperation=PurchaseReturn"
            target="_blank" rel="noopener noreferrer">Administrar motivos</a>}</div><Select value={reason} onValueChange={setReason} disabled={confirm.isPending}>
          <SelectTrigger><SelectValue /></SelectTrigger><SelectContent>
            {(reasonsQuery.data??[]).map(item => <SelectItem key={item.inventoryReasonId} value={item.code}>{item.name}</SelectItem>)}
          </SelectContent></Select></div>
        <div className="space-y-2"><Label>Observación</Label><Textarea value={notes} disabled={confirm.isPending}
          onChange={(event) => setNotes(event.target.value)} placeholder="Evidencia o acuerdo con el proveedor" /></div>
        <Card className="border-primary/20 bg-primary/5"><CardContent className="p-4">
          <p className="text-xs uppercase tracking-wide text-muted-foreground">{receipt ? "Total estimado" : "Saldo a favor"}</p>
          <p className="text-2xl font-semibold">{formatCurrency(estimatedTotal)}</p>
          <p className="text-xs text-muted-foreground">{receipt ? "Se conserva el redondeo original." : "Sin movimiento de inventario."}</p>
        </CardContent></Card>
      </div>

      <DialogFooter>
        <Button variant="outline" disabled={confirm.isPending} onClick={onClose}>Cancelar</Button>
        <Button disabled={!canConfirm || !reason || !complete || confirm.isPending} onClick={submit}>
          <RotateCcw className="mr-2 h-4 w-4" /> {editing ? "Guardar corrección" : receipt ? "Confirmar devolución" : "Confirmar nota crédito"}
        </Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>;
}

function Summary({ icon: Icon, label, value }: { icon: typeof PackageCheck; label: string; value: string }) {
  return <Card><CardContent className="flex items-center gap-3 p-4"><span className="rounded-xl bg-primary/10 p-2 text-primary"><Icon className="h-5 w-5" /></span><div><p className="text-xs text-muted-foreground">{label}</p><p className="font-semibold">{value}</p></div></CardContent></Card>;
}
function Info({ label, value }: { label: string; value: string }) {
  return <div><p className="text-xs text-muted-foreground">{label}</p><p className="font-medium">{value}</p></div>;
}
