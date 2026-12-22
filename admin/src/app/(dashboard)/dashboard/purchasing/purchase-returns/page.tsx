"use client";

import { useMemo, useRef, useState } from "react";
import { useQuery } from "@tanstack/react-query";
import type { ColumnDef } from "@tanstack/react-table";
import { ArrowDownLeft, PackageCheck, RotateCcw, Trash2, WalletCards } from "lucide-react";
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
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { PurchaseReturnHistory } from "@/components/returns/purchase-return-history";
import { useConfirmPurchaseReturn, useReturnableReceipts } from "@/hooks/use-purchase-returns";
import { purchaseReturnsApi, type PurchaseReturnUnlinked, type ReturnableReceipt, type ReturnableReceiptListItem, type SupplierNoteDetail, type SupplierNoteSummary } from "@/services/api/purchase-returns";
import { useAuthStore } from "@/stores/auth-store";
import { useBusinessContextStore } from "@/stores/business-context-store";
import { useTenantContextStore } from "@/stores/tenant-context-store";
import { formatCurrency, formatDateTime } from "@/lib/utils";
import { CostCenterSelect, useSingleActiveCostCenter } from "@/components/accounting/cost-center-select";
import { SupplierSiteSelect } from "@/components/parties/supplier-site-select";
import { inventoryApi } from "@/services/api/inventory";
import { ProductPicker } from "@/components/products/product-picker";
import { PagedEntitySelect, type PagedEntityOption } from "@/components/forms/paged-entity-select";
import { payablesApi, type PayableListItem } from "@/services/api/payables";

type ReturnKind = "products" | "unlinked" | "discount";
type UnlinkedLine = PurchaseReturnUnlinked["lines"][number] & { name: string };

export default function PurchaseReturnsPage() {
  const tenantId = useTenantContextStore(state => state.selectedTenantId);
  const businessId = useBusinessContextStore(state => state.selectedBusinessId);
  return <PurchaseReturnsWorkspace key={`${tenantId}:${businessId}`} />;
}

function PurchaseReturnsWorkspace() {
  const permissions = useAuthStore((state) => state.user?.permissions);
  const canRead = permissions?.includes("purchasing.purchase-returns.read") ?? false;
  const canCreate = canRead && !!permissions?.includes("purchasing.purchase-returns.create");
  const canConfirm = canCreate && !!permissions?.includes("purchasing.purchase-returns.confirm");
  const [tab, setTab] = useState("new");
  const activeTab = canCreate ? tab : "history";
  const [page, setPage] = useState(1);
  const [pageSize, setPageSize] = useState(25);
  const [search, setSearch] = useState("");
  const [from, setFrom] = useState("");
  const [to, setTo] = useState("");
  const [onlyAvailable, setOnlyAvailable] = useState(true);
  const [editing, setEditing] = useState<SupplierNoteDetail & SupplierNoteSummary>();
  const [editorOpen, setEditorOpen] = useState(false);
  const [kind, setKind] = useState<ReturnKind>("products");
  const [selected, setSelected] = useState<ReturnableReceipt>();
  const [loadingReceipt, setLoadingReceipt] = useState(false);
  const list = useReturnableReceipts({ page, pageSize, search: search.trim() || undefined,
    from: from || undefined, to: to || undefined,
    withAvailableQuantity: onlyAvailable || undefined }, canCreate &&
    (editorOpen ? !editing && kind === "products" && !selected : activeTab === "new"));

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
    if (loadingReceipt) return;
    if (!item.hasAvailableQuantity) {
      toast.info("Esta entrada ya no tiene cantidades disponibles para devolver.");
      return;
    }
    setLoadingReceipt(true);
    try {
      setSelected(await purchaseReturnsApi.getReceipt(item.goodsReceiptId));
      setKind("products");
      setEditorOpen(true);
    }
    catch { toast.error("No fue posible consultar la entrada y sus cantidades disponibles."); }
    finally { setLoadingReceipt(false); }
  };

  const receiptPicker = <div className="min-w-0 space-y-4" aria-busy={loadingReceipt}>
    <section className="grid gap-3 rounded-2xl border bg-card p-4 sm:grid-cols-2 xl:grid-cols-[minmax(13rem,1fr)_11rem_11rem_auto] xl:items-end">
      <ServerSearchInput value={search} onSearch={(value) => { setSearch(value); setPage(1); }} isSearching={list.isFetching} placeholder="Entrada, factura, proveedor, bodega o producto" />
      <div className="space-y-2"><Label>Desde</Label><DatePicker value={from} onChange={(value) => { setFrom(value); setPage(1); }} /></div>
      <div className="space-y-2"><Label>Hasta</Label><DatePicker value={to} onChange={(value) => { setTo(value); setPage(1); }} /></div>
      <Button variant={onlyAvailable ? "secondary" : "outline"} onClick={() => { setOnlyAvailable((value) => !value); setPage(1); }}>Solo con saldo</Button>
    </section>
    <DataTable columns={columns} data={list.data?.items ?? []} isLoading={list.isLoading || loadingReceipt}
      page={list.data?.page} pageSize={list.data?.pageSize} pageCount={list.data?.totalPages}
      totalItems={list.data?.totalCount} enableRowSelection={false}
      onPaginationChange={(next, size) => { setPage(next); setPageSize(size); }}
      onRowClick={open} />
  </div>;

  return <div className="space-y-6">
    <header className="flex flex-col justify-between gap-4 lg:flex-row lg:items-end">
      <div>
        <p className="text-sm font-medium text-primary">Compras e inventario</p>
        <h1 className="text-3xl font-semibold tracking-tight">Devoluciones a proveedores</h1>
        <p className="mt-1 max-w-3xl text-muted-foreground">
          Registra devoluciones de compra y consulta las notas crédito de tus proveedores.
        </p>
      </div>
      {canCreate && <Button disabled={loadingReceipt} onClick={() => { setKind("products"); setEditorOpen(true); }}>Nueva devolución</Button>}
    </header>

    {!canRead && <p role="alert">No tienes permiso para consultar devoluciones a proveedores.</p>}
    {canRead && <Tabs value={activeTab} onValueChange={setTab} className="min-w-0 space-y-4">
      <TabsList aria-label="Devoluciones a proveedores">
        {canCreate && <TabsTrigger value="new">Nueva devolución</TabsTrigger>}
        <TabsTrigger value="history">Devoluciones realizadas</TabsTrigger>
      </TabsList>
      <TabsContent value="history" forceMount hidden={activeTab !== "history"}>
        <PurchaseReturnHistory active={activeTab === "history"} canEdit={canConfirm}
          onEdit={(note, receipt) => { setEditing(note); setSelected(receipt); setKind(receipt ? "products" : note.unlinked ? "unlinked" : "discount"); setEditorOpen(true); }} />
      </TabsContent>
      {canCreate && <TabsContent value="new" className="space-y-4">
    <section className="grid gap-3 md:grid-cols-3">
      <Summary icon={PackageCheck} label="Entradas encontradas" value={String(list.data?.totalCount ?? 0)} />
      <Summary icon={ArrowDownLeft} label="Efecto físico" value="Salida al costo original" />
      <Summary icon={WalletCards} label="Efecto financiero" value="CxP o saldo a favor" />
    </section>

    {!editorOpen && receiptPicker}

      </TabsContent>}
    </Tabs>}
    {canCreate && editorOpen && <ReturnEditor editing={editing} key={editing?.returnId ?? "new"} receipt={selected}
      kind={kind} onKindChange={(value) => { setKind(value); setSelected(undefined); }} receiptPicker={receiptPicker}
      loadingReceipt={loadingReceipt} canConfirm={canConfirm} canManageReasons={!!permissions?.includes("inventory.reasons.manage")}
      onClose={() => { setSelected(undefined); setEditorOpen(false); setEditing(undefined); }} />}
  </div>;
}


function ReturnEditor({ receipt, editing, kind, onKindChange, receiptPicker, loadingReceipt, canConfirm, canManageReasons, onClose }: {
  editing?: SupplierNoteDetail & SupplierNoteSummary;
  canManageReasons: boolean;
  receipt?: ReturnableReceipt; canConfirm: boolean; onClose: () => void;
  kind: ReturnKind; onKindChange: (kind: ReturnKind) => void; receiptPicker: React.ReactNode; loadingReceipt: boolean;
}) {
  const businessId = useBusinessContextStore((state) => state.selectedBusinessId);
  const tenantId = useTenantContextStore((state) => state.selectedTenantId);
  const confirm = useConfirmPurchaseReturn();
  const [returnId] = useState(() => crypto.randomUUID());
  const returnedAt = useRef<string | null>(null);
  const reasonsQuery = useQuery({queryKey:["business-reasons",tenantId,businessId,"PurchaseReturn"],queryFn:()=>inventoryApi.businessReasons("PurchaseReturn"),enabled:!!tenantId&&!!businessId});
  const options = useQuery({ queryKey: ["purchase-return-options", tenantId, businessId],
    queryFn: purchaseReturnsApi.options, enabled: (kind !== "products" || !!receipt) && !!tenantId && !!businessId,
    refetchOnWindowFocus: false });
  const [reason, setReason] = useState(editing?.reasonCode ?? "");
  const [notes, setNotes] = useState(editing?.notes ?? "");
  const [quantities, setQuantities] = useState<Record<number, number>>(() => Object.fromEntries(editing?.lines.map(line => [line.originalLineNumber, line.quantity]) ?? []));
  const { sole } = useSingleActiveCostCenter(tenantId, kind !== "products");
  const [discount, setDiscount] = useState(editing?.discount ?? { supplierId: editing?.unlinked?.supplierId ?? "",
    partySiteId: editing?.unlinked?.partySiteId ?? "", costCenterId: editing?.unlinked?.costCenterId ?? "", amount: 0, payableId: null });
  const [payableOption, setPayableOption] = useState<(PagedEntityOption & { outstanding?: number }) | null>(() =>
    editing?.discount?.payableId && editing.adjustedPayableNumber
      ? { value: editing.discount.payableId, label: editing.adjustedPayableNumber } : null);
  const [warehouseId, setWarehouseId] = useState(editing?.unlinked?.warehouseId ?? "");
  const [unlinkedLines, setUnlinkedLines] = useState<UnlinkedLine[]>(() => editing?.unlinked?.lines.map((line, index) =>
    ({ ...line, name: editing.lines[index]?.description ?? line.productId })) ?? []);
  const centerId = discount.costCenterId || sole?.costCenterId || "";
  if (!businessId) return null;
  const chosen = (receipt?.lines ?? []).filter((line) => (quantities[line.originalLineNumber] ?? 0) > 0);
  const estimatedTotal = kind === "discount" ? discount.amount : kind === "unlinked"
    ? unlinkedLines.reduce((total, line) => total + line.quantity * line.unitValue, 0)
    : chosen.reduce((total, line) => total + line.lineTotal * (quantities[line.originalLineNumber] ?? 0) / line.receivedQuantity, 0);
  // An edit first reverses the previous application. Do not quote the current
  // balance as the restored balance, or gross as net for discounted receipts.
  const availablePayable = editing ? null : kind === "discount" ? payableOption?.outstanding
    : kind === "products" && !receipt?.hasSettlementAdjustments ? receipt?.availablePayable : null;
  const estimatedPayableCredit = availablePayable != null && availablePayable >= 0
    ? Math.min(estimatedTotal, availablePayable) : null;
  const showsSupplierCredit = estimatedPayableCredit != null ? estimatedTotal > estimatedPayableCredit
    : kind === "unlinked" || (kind === "discount" && !discount.payableId);

  const supplierReady = !!(discount.supplierId && discount.partySiteId && centerId);
  const complete = kind === "products" ? chosen.length > 0 : supplierReady && (kind === "unlinked"
    ? !!warehouseId && unlinkedLines.length > 0 && unlinkedLines.length <= 200 && unlinkedLines.every(line => line.quantity > 0 && line.unitValue > 0)
    : discount.amount > 0);
  const updateUnlinkedLine = (productId: string, change: Partial<Pick<UnlinkedLine, "quantity" | "unitValue">>) =>
    setUnlinkedLines(current => current.map(line => line.productId === productId ? { ...line, ...change } : line));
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
        discount: kind === "discount" ? {
          supplierId: discount.supplierId, partySiteId: discount.partySiteId, costCenterId: centerId,
          amount: discount.amount, payableId: discount.payableId,
        } : undefined,
        unlinked: kind === "unlinked" ? { supplierId: discount.supplierId, partySiteId: discount.partySiteId,
          warehouseId, costCenterId: centerId, lines: unlinkedLines.map(({ productId, quantity, unitValue }) => ({ productId, quantity, unitValue })) } : undefined,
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

  const locked = confirm.isPending || loadingReceipt;
  return <Dialog open onOpenChange={(value) => { if (!value && !locked) onClose(); }}>
    <DialogContent showClose={!locked} className="flex max-h-[94dvh] w-[96vw] max-w-5xl flex-col gap-0 overflow-hidden p-0">
      <DialogHeader className="shrink-0 border-b px-4 py-4 sm:px-6">
        <DialogTitle className="flex items-center gap-2"><RotateCcw className="h-5 w-5 text-primary" /> {editing ? `Editar nota ${editing.documentNumber}` : "Nueva devolución"}</DialogTitle>
        <DialogDescription>
          {receipt ? `${receipt.documentNumber} · ${receipt.supplierName} · ${receipt.warehouseName}`
            : "Registra una devolución o una nota crédito del proveedor."}
        </DialogDescription>
      </DialogHeader>
      <div className="min-h-0 space-y-5 overflow-y-auto px-4 py-4 sm:px-6">
        <section className="grid items-start gap-4 sm:grid-cols-2 lg:grid-cols-3">
          <div className="min-w-0 space-y-2"><Label className="flex min-h-5 items-center" htmlFor="purchase-return-kind">Tipo de devolución</Label>
            <Select value={kind} disabled={locked || !!editing} onValueChange={(value: ReturnKind) => {
              setQuantities({});
              onKindChange(value);
            }}>
              <SelectTrigger id="purchase-return-kind" className="w-full"><SelectValue /></SelectTrigger>
              <SelectContent>
                <SelectItem value="products">Productos de una compra</SelectItem>
                <SelectItem value="unlinked">Productos sin compra asociada</SelectItem>
                <SelectItem value="discount">Nota crédito por valor</SelectItem>
              </SelectContent>
            </Select>
          </div>
          <div className="min-w-0 space-y-2"><div className="flex min-h-5 items-center justify-between gap-2"><Label htmlFor="purchase-return-reason">Motivo</Label>
            {canManageReasons && <a className="text-xs text-primary underline" href="/dashboard/settings/masters?reasonOperation=PurchaseReturn"
              target="_blank" rel="noopener noreferrer">Administrar motivos</a>}</div><Select value={reason} onValueChange={setReason} disabled={locked}>
            <SelectTrigger id="purchase-return-reason" className="w-full"><SelectValue placeholder="Selecciona un motivo" /></SelectTrigger><SelectContent>
              {(reasonsQuery.data ?? []).map(item => <SelectItem key={item.inventoryReasonId} value={item.code}>{item.name}</SelectItem>)}
            </SelectContent></Select>
          </div>
          <div className="min-w-0 space-y-2">
            <Label className="flex min-h-5 items-center">Centro de costo</Label>
            <CostCenterSelect
              ariaLabel={kind === "products" ? "Centro de costo de la compra" :
                kind === "discount" ? "Centro de costo del descuento" : "Centro de costo de la devolución"}
              value={kind === "products" ? receipt?.costCenterId ?? null : centerId || null}
              selected={kind !== "products" && sole?.costCenterId === centerId ? sole : undefined}
              selectedName={kind === "products" ? receipt?.costCenterLabel : undefined}
              emptyLabel={kind === "products" && !receipt?.costCenterId
                ? receipt ? "Sin centro registrado" : "Selecciona la compra" : undefined}
              disabled={locked || kind === "products"}
              onChange={costCenterId => setDiscount({ ...discount, costCenterId: costCenterId ?? "" })}
            />
          </div>
        </section>

      {kind === "products" ? receipt ? <>
      <div className="grid gap-3 border-y py-3 sm:grid-cols-2 lg:grid-cols-4">
        <Info label="Factura del proveedor" value={receipt.supplierInvoiceNumber ?? "Sin referencia"} />
        <Info label="Fecha de entrada" value={formatDateTime(receipt.receivedAt)} />
        <Info label="Total recibido" value={formatCurrency(receipt.grandTotal)} />
        {receipt.purchaseEvidenceType && <Info label="Tratamiento fiscal" value={
          receipt.purchaseEvidenceType === "BuyerElectronicSupportDocument" ? "Nota de ajuste electrónica" :
            receipt.purchaseEvidenceType === "SupplierElectronicInvoice" ? "Nota crédito emitida por el proveedor" :
              "Devolución interna"
        } />}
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

      </> : <section className="space-y-3" aria-label="Seleccionar compra"><h3 className="font-semibold">Selecciona la entrada de compra</h3>{receiptPicker}</section> :
      <fieldset disabled={confirm.isPending} className="grid gap-4 md:grid-cols-2">
        <div className="space-y-2"><Label>Proveedor y sede</Label>
          <SupplierSiteSelect disabled={!!editing} sourceKey="purchase-return-supplier-sites" value={discount.partySiteId}
            onChange={(partySiteId, item) => {
              setDiscount({ ...discount, partySiteId, supplierId: item?.supplierId ?? "", payableId: null });
              setPayableOption(null);
            }}/></div>
        {kind === "discount" ? <><div className="space-y-2"><Label>Valor del descuento (COP)</Label>
          <FormattedNumberInput maximumFractionDigits={4} ariaLabel="Valor del descuento" value={discount.amount || ""}
            onValueChange={amount => setDiscount({ ...discount, amount: amount ?? 0 })}/></div>
        <div className="space-y-2 md:col-span-2">
          <p className="text-sm font-medium">Obligación a descontar</p>
          <PagedEntitySelect<PayableListItem>
            value={discount.payableId ?? ""} selectedOption={payableOption}
            disabled={locked || !!editing || !discount.supplierId || !discount.partySiteId}
            queryKey={["purchase-return-payables", tenantId, businessId, discount.supplierId, discount.partySiteId]}
            ariaLabel="Obligación a descontar" placeholder="Seleccionar obligación (opcional)" searchPlaceholder="Buscar documento"
            loadPage={(search, page, pageSize) => payablesApi.list({ page, pageSize, search,
              supplierId: discount.supplierId, partySiteId: discount.partySiteId, outstandingOnly: true })}
            getOption={item => ({ value: item.payableId, label: item.documentNumber,
              description: `Pendiente ${formatCurrency(item.outstandingAmount, item.currencyCode)}` })}
            onChange={(payableId, option, item) => {
              setDiscount({ ...discount, payableId });
              setPayableOption({ ...option, outstanding: item?.outstandingAmount });
            }}
            onClear={discount.payableId && !editing ? () => { setDiscount({ ...discount, payableId: null }); setPayableOption(null); } : undefined}
          />
          <p className="text-xs text-muted-foreground">Se descuenta del saldo pendiente. El excedente queda a favor con el proveedor.</p>
        </div></> :
          <div className="space-y-2"><Label htmlFor="purchase-return-warehouse">Bodega</Label>
            <Select value={warehouseId} onValueChange={setWarehouseId} disabled={locked || !!editing}>
              <SelectTrigger id="purchase-return-warehouse" className="w-full"><SelectValue placeholder="Selecciona una bodega" /></SelectTrigger>
              <SelectContent>{options.data?.warehouses.map(warehouse => <SelectItem key={warehouse.warehouseId}
                value={warehouse.warehouseId}>{warehouse.code} · {warehouse.name}</SelectItem>)}</SelectContent>
            </Select>
          </div>}
      </fieldset>}
      {kind === "unlinked" && <section className="space-y-3" aria-label="Productos a devolver">
        <ProductPicker businessId={businessId} warehouseId={warehouseId || undefined} selectedProductIds={new Set(unlinkedLines.map(line => line.productId))} forPurchaseReturn
          disabled={!warehouseId || locked || unlinkedLines.length >= 200} onSelect={(product) => {
            setUnlinkedLines(current => current.some(line => line.productId === product.productId) ? current : [
              ...current, { productId: product.productId, name: product.productName, quantity: 1, unitValue: 0 },
            ]);
          }} />
        {unlinkedLines.length > 0 && <div className="divide-y rounded-xl border">{unlinkedLines.map(line =>
          <div key={line.productId} className="grid grid-cols-[minmax(0,1fr)_minmax(0,1fr)_auto] items-end gap-3 p-3 md:grid-cols-[minmax(0,1fr)_8rem_11rem_auto]">
            <p className="col-span-full font-medium wrap-anywhere md:col-span-1 md:self-center">{line.name}</p>
            <div className="space-y-1"><span className="text-xs text-muted-foreground">Cantidad</span>
              <FormattedNumberInput ariaLabel={`Cantidad de ${line.name}`} maximumFractionDigits={6} value={line.quantity || ""}
                disabled={locked} onValueChange={value => updateUnlinkedLine(line.productId, { quantity: value ?? 0 })} /></div>
            <div className="space-y-1"><span className="text-xs text-muted-foreground">Valor unitario</span>
              <FormattedNumberInput ariaLabel={`Valor unitario de ${line.name}`} maximumFractionDigits={6} value={line.unitValue || ""}
                disabled={locked} onValueChange={value => updateUnlinkedLine(line.productId, { unitValue: value ?? 0 })} /></div>
            <Button type="button" size="icon" variant="ghost" aria-label={`Quitar ${line.name}`} disabled={locked}
              onClick={() => setUnlinkedLines(current => current.filter(item => item.productId !== line.productId))}><Trash2 /></Button>
          </div>)}</div>}
      </section>}
      {(receipt || kind !== "products") && <div className="grid items-start gap-4 md:grid-cols-[minmax(0,1fr)_minmax(17rem,35%)]">
        <div className="space-y-2"><Label htmlFor="purchase-return-notes">Observación</Label><Textarea id="purchase-return-notes" value={notes} disabled={confirm.isPending}
          maxLength={1000} onChange={(event) => setNotes(event.target.value)} placeholder="Evidencia o acuerdo con el proveedor" /></div>
        <Card className="border-primary/20 bg-primary/5"><CardContent className="p-4">
          <p className="text-xs uppercase tracking-wide text-muted-foreground">{receipt || kind === "discount" && discount.payableId ? "Total estimado" : "Saldo a favor"}</p>
          <p className="text-2xl font-semibold">{formatCurrency(estimatedTotal)}</p>
          {estimatedPayableCredit !== null && <dl className="mt-2 space-y-1 text-sm">
            <div className="flex justify-between gap-2"><dt>A la obligación</dt><dd>{formatCurrency(estimatedPayableCredit)}</dd></div>
            <div className="flex justify-between gap-2"><dt>Saldo a favor</dt><dd>{formatCurrency(estimatedTotal - estimatedPayableCredit)}</dd></div>
          </dl>}
          {showsSupplierCredit && options.data?.account && <p className="mt-2 break-words text-xs text-muted-foreground">
            Auxiliar de saldo a favor · {options.data.account.code} · {options.data.account.name}
          </p>}
          <p className="mt-2 text-xs text-muted-foreground">{receipt?.hasSettlementAdjustments
            ? "Valor bruto. La liquidación conserva las retenciones y descuentos de la compra."
            : receipt ? "Se conserva el redondeo original." : kind === "discount" ? "Sin movimiento de inventario." : "Valor reconocido por el proveedor."}</p>
        </CardContent></Card>
      </div>}
      </div>

      <DialogFooter className="shrink-0 border-t bg-background px-4 py-3 sm:px-6">
        <Button variant="outline" disabled={locked} onClick={onClose}>Cancelar</Button>
        <Button disabled={!canConfirm || !reason || !complete || locked} onClick={submit}>
          <RotateCcw className="mr-2 h-4 w-4" /> {editing ? "Guardar corrección" : kind === "discount" ? "Confirmar nota crédito" : "Confirmar devolución"}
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
