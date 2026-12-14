"use client";

import { CostCenterSelect, useSingleActiveCostCenter, useCostCenterLabels } from "@/components/accounting/cost-center-select";
import { useTenantContextStore } from "@/stores/tenant-context-store";
import {
  useEffect,
  useLayoutEffect,
  useDeferredValue,
  useMemo,
  useRef,
  useState,
  type KeyboardEvent,
} from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  AlertTriangle,
  CheckCircle2,
  ClipboardCheck,
  FileText,
  Loader2,
  RefreshCw,
  Save,
  Search,
  Trash2,
} from "lucide-react";
import { toast } from "sonner";

import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { Checkbox } from "@/components/ui/checkbox";
import { DatePicker } from "@/components/ui/date-picker";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { Textarea } from "@/components/ui/textarea";
import { ProductPicker } from "@/components/products/product-picker";
import { DataTablePagination } from "@/components/tables/data-table-pagination";
import {
  inventoryApi,
  type InventoryPhysicalCountDetail,
  type InventoryPhysicalCountDraft,
  type InventoryPhysicalCountDraftSummary,
  type InventoryProductItem,
  type InventoryReconciliationDetail,
  type InventoryReconciliationProduct,
} from "@/services/api/inventory";
import { formatCurrency } from "@/lib/utils";
import { useBusinessDates } from "@/hooks/use-business-dates";
import {
  inventoryDraftKey,
  type DurableInventoryOperationDraft,
} from "@/lib/operation-draft-store";
import type { LocalDraftCoordinator } from "@/lib/local-draft-coordinator";

type Warehouse = { id: string; name: string };
type ReconciliationSection = "Counted" | "Uncounted";
type CountCaptureStage = "Count" | "Recount";
type CountCaptureLine = {
  productId: string;
  productCode: string;
  productName: string;
  unitCode: string;
  systemQuantity: number;
  count: string;
  recount: string;
};

const draftStatusLabels: Record<string, string> = {
  InProgress: "En progreso",
  Ready: "Listo para conciliar",
};
const fmt = (value: number) => new Intl.NumberFormat("es-CO", { maximumFractionDigits: 6 }).format(value);
const pickerId = "physical-count-product-search";
export type PhysicalCountDraftSelection = { count: InventoryPhysicalCountDetail; draftId: string };

export function InventoryPhysicalCountWorkspace({
  businessId,
  warehouses,
  permissions,
  onEditDraft,
  onReconciled,
}: {
  businessId: string;
  warehouses: Warehouse[];
  permissions: Set<string>;
  onEditDraft: (value: PhysicalCountDraftSelection) => void;
  onReconciled: (value: InventoryReconciliationDetail) => void;
}) {
  const client = useQueryClient();
  const { timeZone, today: todayInput, dayBoundary, formatDateTime } = useBusinessDates(businessId);
  const today = todayInput();
  const [search, setSearch] = useState("");
  const [warehouseId, setWarehouseId] = useState("all");
  const [fromDate, setFromDate] = useState(today);
  const [toDate, setToDate] = useState(today);
  const [status, setStatus] = useState("all");
  const deferredSearch = useDeferredValue(search.trim());
  const [page, setPage] = useState(1);
  const [pageSize, setPageSize] = useState(20);
  const [selectedDrafts, setSelectedDrafts] = useState<Map<string, InventoryPhysicalCountDraftSummary>>(new Map());
  const selectedCountId = selectedDrafts.values().next().value?.inventoryPhysicalCountId ?? "";
  const query = useQuery({
    queryKey: ["inventory-physical-count-drafts", businessId, deferredSearch, warehouseId, fromDate, toDate, status, page, pageSize, timeZone],
    queryFn: () => inventoryApi.physicalCountDrafts({
      warehouseId: warehouseId === "all" ? undefined : warehouseId,
      search: deferredSearch || undefined,
      from: dayBoundary(fromDate),
      to: dayBoundary(toDate || today, true),
      status: status === "all" ? undefined : status as "Ready" | "InProgress",
      page,
      pageSize,
    }),
  });
  const prepare = useMutation({
    mutationFn: () => inventoryApi.prepareReconciliation(selectedCountId, {
      businessId,
      drafts: [...selectedDrafts.values()].map(draft => ({ draftId: draft.draftId, version: draft.version })),
    }),
    onSuccess: value => {
      toast.success("Borradores conciliados por producto.");
      setSelectedDrafts(new Map());
      void client.invalidateQueries({ queryKey: ["inventory-physical-count-drafts", businessId] });
      onReconciled(value);
    },
    onError: (error: Error) => {
      setSelectedDrafts(new Map());
      void client.invalidateQueries({ queryKey: ["inventory-physical-count-drafts", businessId] });
      toast.error(error.message || "No fue posible conciliar los borradores.");
    },
  });

  function changeFilter(setter: (value: string) => void, value: string) {
    setter(value);
    setSelectedDrafts(new Map());
    setPage(1);
  }

  function selectDraft(draft: InventoryPhysicalCountDraftSummary, checked: boolean) {
    setSelectedDrafts(current => {
      const next = new Map(current);
      if (!checked) next.delete(draft.draftId);
      else {
        if (!draft.canReconcile) return current;
        const selectedWarehouseId = next.values().next().value?.warehouseId;
        if (selectedWarehouseId && selectedWarehouseId !== draft.warehouseId) return current;
        next.set(draft.draftId, draft);
      }
      return next;
    });
  }

  async function resume(countId: string, draftId: string) {
    try {
      const count = await client.fetchQuery({
        queryKey: ["inventory-physical-count", businessId, countId],
        queryFn: () => inventoryApi.physicalCount(countId),
      });
      onEditDraft({ count, draftId });
    } catch {
      toast.error("No fue posible recuperar el borrador.");
    }
  }

  return <div className="space-y-4">
    <div className="flex flex-wrap items-start justify-between gap-3">
      <div>
        <h2 className="text-xl font-semibold">Borradores de inventario</h2>
        <p className="text-sm text-muted-foreground">Edita un conteo guardado en la misma ventana de operación o selecciónalo para conciliar.</p>
      </div>
      <Button variant="outline" size="sm" onClick={() => void query.refetch()}><RefreshCw className="mr-2 h-4 w-4" />Actualizar</Button>
    </div>
    <Card><CardContent className="space-y-4 pt-6">
      <div className="grid gap-3 md:grid-cols-2 xl:grid-cols-5">
        <Field label="Buscar"><div className="relative"><Search className="absolute left-3 top-3 h-4 w-4 text-muted-foreground" /><Input className="pl-9" value={search} onChange={event => changeFilter(setSearch, event.target.value)} placeholder="Nombre, producto o código" /></div></Field>
        <Field label="Bodega"><Select value={warehouseId} onValueChange={value => changeFilter(setWarehouseId, value)}><SelectTrigger><SelectValue /></SelectTrigger><SelectContent><SelectItem value="all">Todas las bodegas</SelectItem>{warehouses.map(item => <SelectItem key={item.id} value={item.id}>{item.name}</SelectItem>)}</SelectContent></Select></Field>
        <Field label="Estado"><Select value={status} onValueChange={value => changeFilter(setStatus, value)}><SelectTrigger><SelectValue /></SelectTrigger><SelectContent><SelectItem value="all">Todos los estados</SelectItem><SelectItem value="Ready">Listo para conciliar</SelectItem><SelectItem value="InProgress">En progreso</SelectItem></SelectContent></Select></Field>
        <Field label="Actualizado desde"><DatePicker today={today} value={fromDate} max={toDate || today} onChange={value => changeFilter(setFromDate, value)} /></Field>
        <Field label="Actualizado hasta"><DatePicker today={today} value={toDate} min={fromDate || undefined} onChange={value => changeFilter(setToDate, value)} /><p className="text-xs text-muted-foreground">Si se deja vacío, se consulta hasta hoy.</p></Field>
      </div>
      <p className="border-t pt-4 text-sm text-muted-foreground">Los filtros se aplican automáticamente y únicamente a los borradores.</p>
    </CardContent></Card>
    {permissions.has("inventory.physical-counts.manage") && <Card className="overflow-hidden border-emerald-200 bg-gradient-to-r from-emerald-50 via-background to-background"><CardContent className="flex flex-col gap-4 p-5 sm:flex-row sm:items-center sm:justify-between"><div className="flex items-start gap-3"><span className="rounded-xl bg-emerald-100 p-2 text-emerald-700"><ClipboardCheck className="h-5 w-5" /></span><div><p className="font-semibold">Conciliar inventario</p><p className="text-sm text-muted-foreground">Marca borradores listos de la misma bodega, aunque provengan de conteos distintos. El resultado abrirá directamente en Contados y No contados.</p><p className="mt-1 text-xs text-muted-foreground">{selectedDrafts.size} {selectedDrafts.size === 1 ? "seleccionado" : "seleccionados"}</p></div></div><Button className="shrink-0" disabled={!selectedCountId || selectedDrafts.size === 0 || prepare.isPending} onClick={() => prepare.mutate()}>{prepare.isPending ? <Loader2 className="mr-2 h-4 w-4 animate-spin" /> : <ClipboardCheck className="mr-2 h-4 w-4" />}Conciliar seleccionados</Button></CardContent></Card>}
    <Card>
      <CardContent className="overflow-x-auto p-0">
        <table className="w-full min-w-[980px] text-sm">
          <thead className="border-b bg-muted/50 text-xs uppercase text-muted-foreground">
            <tr><th className="w-14 px-4 py-3"><span className="sr-only">Seleccionar</span></th>{["Borrador", "Bodega", "Avance", "Propietario", "Actualizado", "Estado", ""].map(label => <th key={label} className="px-4 py-3 text-left">{label}</th>)}</tr>
          </thead>
          <tbody>
            {query.isLoading
              ? <EmptyRow columns={8} text="Cargando borradores…" />
              : (query.data?.items ?? []).length === 0
                ? <EmptyRow columns={8} text="No hay borradores para estos filtros." />
                : query.data?.items.map(draft => { const selectedWarehouseId = selectedDrafts.values().next().value?.warehouseId; const unavailable = !draft.canReconcile || Boolean(selectedWarehouseId && selectedWarehouseId !== draft.warehouseId); return <tr key={draft.draftId} className={`border-b last:border-0 ${unavailable ? "opacity-60" : "hover:bg-emerald-50/40"}`}>
                  <td className="px-4 py-3 text-center"><Checkbox aria-label={`Seleccionar ${draft.name}`} disabled={unavailable || !permissions.has("inventory.physical-counts.manage")} checked={selectedDrafts.has(draft.draftId)} onCheckedChange={checked => selectDraft(draft, checked === true)} /></td>
                  <td className="px-4 py-3 font-medium">{draft.name}</td>
                  <td className="px-4 py-3">{draft.warehouseName}</td>
                  <td className="px-4 py-3">{draft.countedProductCount}/{draft.productCount}</td>
                  <td className="px-4 py-3 font-mono text-xs">{draft.ownerUserId.slice(0, 8)}</td>
                  <td className="px-4 py-3">{formatDateTime(draft.updatedAt)}</td>
                  <td className="px-4 py-3">{draft.status === "Ready" && !draft.canReconcile ? <Badge variant="secondary">No disponible</Badge> : <StatusBadge status={draft.status} />}</td>
                  <td className="px-4 py-3 text-right">
                    <Button size="sm" variant="outline" disabled={!permissions.has("inventory.physical-counts.capture")} onClick={() => void resume(draft.inventoryPhysicalCountId, draft.draftId)}>Editar</Button>
                  </td>
                </tr>; })}
          </tbody>
        </table>
      </CardContent>
    </Card>
    <DataTablePagination
      pageIndex={Math.max(0, page - 1)}
      pageSize={pageSize}
      pageCount={query.data?.totalPages ?? 0}
      totalItems={query.data?.totalCount ?? 0}
      onPageChange={index => setPage(index + 1)}
      onPageSizeChange={size => { setPageSize(size); setPage(1); }}
    />
  </div>;
}

export function PhysicalCountCreationForm({
  businessId,
  warehouses,
  permissions,
  localDrafts,
  onCancel,
  onCompleted,
}: {
  businessId: string;
  warehouses: Warehouse[];
  permissions: Set<string>;
  localDrafts: LocalDraftCoordinator<DurableInventoryOperationDraft>;
  onCancel: () => void;
  onCompleted: (destination: "documents" | "drafts") => void;
}) {
  const [warehouse, setWarehouse] = useState(warehouses.length === 1 ? warehouses[0].id : "");
  const [reason, setReason] = useState("");
  const [notes, setNotes] = useState("");
  const [lines, setLines] = useState<CountCaptureLine[]>([]);
  const [draftDialogOpen, setDraftDialogOpen] = useState(false);
  const [draftName, setDraftName] = useState("");
  const [captureStage, setCaptureStage] = useState<CountCaptureStage>("Count");
  const [hydratedKey, setHydratedKey] = useState<string | null>(null);
  const documentId = useRef(crypto.randomUUID());
  const countRefs = useRef(new Map<string, HTMLInputElement>());
  const recountRefs = useRef(new Map<string, HTMLInputElement>());
  const reasons = useQuery({
    queryKey: ["inventory-reasons", businessId, "StockCount"],
    queryFn: () => inventoryApi.reasons({ operationType: "StockCount" }),
  });
  const hasCountedProduct = lines.some(line => validNumber(line.count));
  const countsComplete = lines.length > 0 && lines.every(line => validNumber(line.count));
  const recountsComplete = lines.length > 0 && lines.every(line => validNumber(line.recount));
  const canOpenDraftDialog = Boolean(warehouse && reason && hasCountedProduct);
  const tenant = useTenantContextStore(state => state.selectedTenantId);
  const [chosenCenter, setChosenCenter] = useState<string | null>(null);
  const { sole } = useSingleActiveCostCenter(tenant, !chosenCenter);
  const costCenterId = chosenCenter ?? sole?.costCenterId ?? null;
  const labels = useCostCenterLabels([chosenCenter]);
  const applyValid = !!costCenterId && Boolean(warehouse && reason && countsComplete && (captureStage === "Count" || recountsComplete));
  const canSave = permissions.has("inventory.physical-counts.capture") && permissions.has("inventory.physical-counts.manage");
  const canApply = permissions.has("inventory.counts.confirm") && permissions.has("inventory.physical-counts.manage");
  const initialWarehouseId = warehouses.length === 1 ? warehouses[0].id : "";
  const warehouseIdsKey = warehouses.map(item => item.id).join("|");
  const localDraftKey = inventoryDraftKey(businessId, "physical-count-capture");

  useEffect(() => {
    let active = true;
    setHydratedKey(null);
    void localDrafts.load(localDraftKey)
      .then(draft => {
        if (!active) return;
        const storedWarehouse = warehouseIdsKey.split("|").includes(draft?.warehouseId ?? "")
          ? draft?.warehouseId ?? ""
          : initialWarehouseId;
        if (draft?.kind === "count") {
          documentId.current = draft.documentId;
          setWarehouse(storedWarehouse);
          setReason(draft.reason);
          setNotes(draft.notes);
          setCaptureStage(draft.countCaptureStage ?? "Count");
          setLines(draft.lines.map(line => ({
            productId: line.productId,
            productCode: line.productCode,
            productName: line.productName,
            unitCode: line.unitCode,
            systemQuantity: line.systemQuantity ?? line.stock,
            count: line.count ?? line.quantity,
            recount: line.recount ?? line.preCount ?? "",
          })));
        } else {
          documentId.current = crypto.randomUUID();
          setWarehouse(storedWarehouse);
          setReason("");
          setNotes("");
          setCaptureStage("Count");
          setLines([]);
        }
        setHydratedKey(localDraftKey);
      })
      .catch(() => {
        if (!active) return;
        setHydratedKey(localDraftKey);
        toast.error("No fue posible recuperar el avance local del conteo.");
      });
    return () => { active = false; };
  }, [initialWarehouseId, localDraftKey, warehouseIdsKey, localDrafts]);

  const localSnapshot = useMemo<DurableInventoryOperationDraft | undefined>(() => {
    if (!warehouse && !reason && lines.length === 0 && notes.trim() === "")
      return undefined;
    return {
      key: localDraftKey,
      businessId,
      kind: "count",
      documentId: documentId.current,
      warehouseId: warehouse,
      destinationId: "",
      reason,
      notes,
      countDocumentId: null,
      conversionType: "SPLIT",
      countCaptureStage: captureStage,
      lines: lines.map(line => ({
        productId: line.productId,
        productCode: line.productCode,
        productName: line.productName,
        unitCode: line.unitCode,
        stock: line.systemQuantity,
        quantity: line.count,
        count: line.count,
        recount: line.recount,
        preCount: line.recount,
        cost: "",
        direction: "INPUT",
        systemQuantity: line.systemQuantity,
      })),
      updatedAt: new Date().toISOString(),
    };
  }, [businessId, captureStage, lines, localDraftKey, notes, reason, warehouse]);

  useLayoutEffect(() => {
    if (hydratedKey !== localDraftKey) return;
    localDrafts.update(localDraftKey, localSnapshot);
  }, [hydratedKey, localDraftKey, localDrafts, localSnapshot]);

  async function discardLocalCapture() {
    try {
      await localDrafts.remove(localDraftKey);
      onCancel();
    } catch {
      toast.error("No fue posible descartar el borrador local del conteo.");
    }
  }

  const saveDraft = useMutation({
    mutationFn: async () => {
      const created = await inventoryApi.createPhysicalCount({
        inventoryPhysicalCountId: crypto.randomUUID(),
        businessId,
        warehouseId: warehouse,
        scopeType: "General",
        reasonCode: reason,
        notes: notes.trim() || null,
        initialDraftName: draftName.trim(),
        productIds: [],
      });
      const draft = created.drafts[0];
      if (!draft) throw new Error("El inventario no creó el borrador inicial.");
      return inventoryApi.savePhysicalCountDraft(created.inventoryPhysicalCountId, draft.draftId, {
        businessId,
        version: draft.version,
        name: draftName.trim(),
        readyForReconciliation: hasCountedProduct && (captureStage === "Count" || recountsComplete),
        captureStage,
        lines: mergeDraftLines(draft, lines),
      });
    },
    onSuccess: async () => {
      try {
        await localDrafts.remove(localDraftKey);
      } catch {
        toast.error("El conteo se guardó, pero no fue posible limpiar su captura local.");
      }
      toast.success(captureStage === "Recount" && !recountsComplete ? "Borrador guardado para continuar el reconteo." : "Borrador guardado y listo para conciliar.");
      setDraftDialogOpen(false);
      onCompleted("drafts");
    },
    onError: (error: Error) => toast.error(error.message || "No fue posible guardar el borrador."),
  });

  const apply = useMutation({
    mutationFn: () => inventoryApi.applyCount({
      costCenterId,
      documentId: documentId.current,
      businessId,
      warehouseId: warehouse,
      occurredAt: new Date().toISOString(),
      reasonCode: reason,
      notes: notes.trim() || null,
      lines: lines.map(line => ({
        productId: line.productId,
        initialQuantity: numeric(line.count),
        countedQuantity: numeric(captureStage === "Recount" ? line.recount : line.count),
      })),
    }),
    onSuccess: async value => {
      try {
        await localDrafts.remove(localDraftKey);
      } catch {
        toast.error("El conteo se aplicó, pero no fue posible limpiar su captura local.");
      }
      toast.success(`${value.documentNumber} fue enviado para aplicar.`);
      onCompleted("documents");
    },
    onError: (error: Error) => toast.error(error.message || "No fue posible aplicar el conteo."),
  });

  return <div className="space-y-5">
    <div className="rounded-2xl border border-emerald-200 bg-gradient-to-r from-emerald-50 to-white p-5">
      <h3 className="text-lg font-semibold text-emerald-950">Conteo físico</h3>
      <p className="mt-1 text-sm text-emerald-900">Busca cada producto, registra su conteo y aplica el inventario o guárdalo como borrador.</p>
    </div>
    <div className="grid gap-4 md:grid-cols-2">
      <Field label="Bodega">
        <Select value={warehouse} onValueChange={value => { setWarehouse(value); setLines([]); setCaptureStage("Count"); }}>
          <SelectTrigger><SelectValue placeholder="Selecciona una bodega" /></SelectTrigger>
          <SelectContent>{warehouses.map(item => <SelectItem key={item.id} value={item.id}>{item.name}</SelectItem>)}</SelectContent>
        </Select>
      </Field>
      <Field label="Centro de costo"><CostCenterSelect ariaLabel="Centro de costo del conteo" value={costCenterId} selected={chosenCenter ? labels.data?.get(chosenCenter) : sole} onChange={setChosenCenter} /></Field>
      <Field label="Motivo">
        <Select value={reason} onValueChange={setReason}>
          <SelectTrigger><SelectValue placeholder="Selecciona un motivo" /></SelectTrigger>
          <SelectContent>{reasons.data?.map(item => <SelectItem key={item.inventoryReasonId} value={item.code}>{item.name}</SelectItem>)}</SelectContent>
        </Select>
      </Field>
    </div>
    <Card className="overflow-visible">
      <CardHeader className="border-b bg-muted/20">
        <div className="flex flex-wrap items-center justify-between gap-2"><CardTitle className="text-base">Productos contados</CardTitle><Badge variant="outline">{captureStage === "Count" ? "Etapa: contar" : "Etapa: recontar"}</Badge></div>
        <p className="text-sm text-muted-foreground">{captureStage === "Count" ? "Solo Contar está activo. Al agregar un producto, el foco pasa a su cantidad." : "Solo Recontar está activo. Completa la segunda lectura antes de aplicar."}</p>
      </CardHeader>
      <CardContent className="space-y-4 pt-5">
        <CountCaptureProducts
          businessId={businessId}
          warehouseId={warehouse}
          lines={lines}
          disabled={!warehouse || apply.isPending || saveDraft.isPending}
          captureStage={captureStage}
          countRefs={countRefs}
          recountRefs={recountRefs}
          onChange={setLines}
        />
      </CardContent>
    </Card>
    <Field label="Observaciones">
      <Textarea value={notes} onChange={event => setNotes(event.target.value)} maxLength={1000} placeholder="Opcional" />
    </Field>
    <div className="flex flex-wrap items-center justify-between gap-3 border-t pt-4">
      <div className="flex flex-wrap items-center gap-3">
        <Button variant="ghost" className="text-destructive" onClick={() => void discardLocalCapture()}><Trash2 className="mr-2 h-4 w-4" />Descartar borrador</Button>
        <div><p className="text-sm text-muted-foreground">{lines.length} {lines.length === 1 ? "producto" : "productos"} en el conteo</p>{lines.length > 0 && !reason && <p className="mt-1 text-sm text-amber-700">Selecciona el motivo para guardar o aplicar este conteo.</p>}</div>
      </div>
      <div className="flex flex-wrap gap-2">
        <Button variant="outline" disabled={!canOpenDraftDialog || !canSave || saveDraft.isPending || apply.isPending} onClick={() => setDraftDialogOpen(true)}>
          <Save className="mr-2 h-4 w-4" />Guardar borrador
        </Button>
        {captureStage === "Count" && <Button variant="outline" disabled={!countsComplete || apply.isPending || saveDraft.isPending} onClick={() => { setCaptureStage("Recount"); window.requestAnimationFrame(() => window.requestAnimationFrame(() => { const input = recountRefs.current.get(lines.find(line => !validNumber(line.recount))?.productId ?? lines[0]?.productId); input?.focus(); input?.select(); })); }}><RefreshCw className="mr-2 h-4 w-4" />Recontar</Button>}
        <Button disabled={!applyValid || !canApply || apply.isPending || saveDraft.isPending} onClick={() => apply.mutate()}>
          {apply.isPending ? <Loader2 className="mr-2 h-4 w-4 animate-spin" /> : <CheckCircle2 className="mr-2 h-4 w-4" />}
          Aplicar inventario
        </Button>
      </div>
    </div>
    <SaveDraftNameDialog
      open={draftDialogOpen}
      name={draftName}
      pending={saveDraft.isPending}
      onNameChange={setDraftName}
      onClose={() => setDraftDialogOpen(false)}
      onSave={() => saveDraft.mutate()}
    />
  </div>;
}

export function InventoryReconciliationDialog({
  open,
  businessId,
  value,
  onClose,
}: {
  open: boolean;
  businessId: string;
  value?: InventoryReconciliationDetail;
  onClose: () => void;
}) {
  const client = useQueryClient();
  const [result, setResult] = useState<InventoryReconciliationDetail | undefined>(value);
  const [section, setSection] = useState<ReconciliationSection>("Counted");
  const [valuation, setValuation] = useState<"cost" | "average">("cost");
  const [draftDialogOpen, setDraftDialogOpen] = useState(false);
  const [draftName, setDraftName] = useState("");
  const [confirmZero, setConfirmZero] = useState(false);
  const countId = result?.inventoryPhysicalCountId ?? "";

  useEffect(() => {
    if (open && value) {
      setResult(value);
      setSection("Counted");
    } else if (!open) {
      setResult(undefined);
      setDraftName("");
      setConfirmZero(false);
    }
  }, [open, value]);
  const save = useMutation({
    mutationFn: () => inventoryApi.saveReconciliationDraft(countId, result!.reconciliationId, {
      businessId,
      section,
      draftId: crypto.randomUUID(),
      name: draftName.trim(),
    }),
    onSuccess: async () => {
      toast.success(section === "Counted" ? "Consolidado guardado como borrador." : "No contados guardados para continuar.");
      setDraftDialogOpen(false);
      setDraftName("");
      await Promise.all([
        client.invalidateQueries({ queryKey: ["inventory-physical-count"] }),
        client.invalidateQueries({ queryKey: ["inventory-physical-count-drafts"] }),
      ]);
    },
    onError: (error: Error) => toast.error(error.message),
  });
  const tenant = useTenantContextStore(state => state.selectedTenantId);
  const [chosenCenter, setChosenCenter] = useState<string | null>(null);
  const { sole } = useSingleActiveCostCenter(tenant, !chosenCenter);
  const costCenterId = chosenCenter ?? sole?.costCenterId ?? null;
  const labels = useCostCenterLabels([chosenCenter]);
  const apply = useMutation({
    mutationFn: () => inventoryApi.applyReconciliation(countId, result!.reconciliationId, { businessId, costCenterId, section }),
    onSuccess: async () => {
      toast.success(section === "Counted" ? "Conteo conciliado enviado para aplicar." : "Productos no contados enviados para aplicar en cero.");
      setResult(await inventoryApi.reconciliation(countId));
      await Promise.all([
        client.invalidateQueries({ queryKey: ["inventory-operations"] }),
        client.invalidateQueries({ queryKey: ["inventory-physical-counts"] }),
        client.invalidateQueries({ queryKey: ["inventory-physical-count-drafts"] }),
      ]);
    },
    onError: (error: Error) => toast.error(error.message),
  });
  const products = result?.products.filter(product => product.status === section) ?? [];
  const sectionApplied = section === "Counted" ? result?.countedApplicationStatus : result?.uncountedApplicationStatus;

  return <Dialog open={open} onOpenChange={value => !value && onClose()}>
      <DialogContent className="flex max-h-[94dvh] max-w-7xl flex-col overflow-hidden p-0">
        <DialogHeader className="border-b bg-gradient-to-r from-slate-950 to-emerald-950 px-6 py-5 text-white">
          <DialogTitle className="text-white">Conciliación de inventario</DialogTitle>
          <DialogDescription className="text-slate-300">Revisa los productos agrupados, sus borradores de origen y la acción para cada sección.</DialogDescription>
        </DialogHeader>
        <div className="space-y-5 overflow-y-auto px-6 py-5">
          {result && <>
            <div className="flex flex-wrap items-center justify-between gap-3">
              <div>
                <p className="font-medium">{result.drafts.length} {result.drafts.length === 1 ? "borrador agrupado" : "borradores agrupados"}</p>
                <p className="text-sm text-muted-foreground">Cada producto conserva visibles todos los borradores que aportaron al total.</p>
              </div>
              <div className="flex flex-wrap gap-2">
                <Select value={valuation} onValueChange={value => setValuation(value as "cost" | "average")}>
                  <SelectTrigger className="w-48"><SelectValue /></SelectTrigger>
                  <SelectContent><SelectItem value="cost">Precio costo</SelectItem><SelectItem value="average">Costo promedio</SelectItem></SelectContent>
                </Select>
                <Button variant="outline" onClick={onClose}>Cambiar selección</Button>
              </div>
            </div>
            <Tabs value={section} onValueChange={value => { setSection(value as ReconciliationSection); setConfirmZero(false); }}>
              <TabsList className="grid h-auto w-full grid-cols-2 rounded-2xl p-1">
                <TabsTrigger value="Counted" className="rounded-xl py-2.5">Contados · {result.products.filter(product => product.status === "Counted").length}</TabsTrigger>
                <TabsTrigger value="Uncounted" className="rounded-xl py-2.5">No contados · {result.products.filter(product => product.status === "Uncounted").length}</TabsTrigger>
              </TabsList>
              <TabsContent value="Counted"><ReconciliationTable products={products} valuation={valuation} /></TabsContent>
              <TabsContent value="Uncounted"><ReconciliationTable products={products} valuation={valuation} /></TabsContent>
            </Tabs>
            <Card className="border-emerald-200">
              <CardContent className="space-y-4 pt-6">
                <div className="flex flex-wrap items-center justify-between gap-3">
                  <div>
                    <p className="font-medium">{section === "Counted" ? "Productos contados" : "Productos no contados"}</p>
                    <p className="text-sm text-muted-foreground">{section === "Counted" ? "Guarda el consolidado o aplícalo al inventario." : "Guárdalos para contarlos después o aplícalos todos en cero."}</p>
                  </div>
                  {sectionApplied && <Badge variant="secondary">Aplicación: {sectionApplied}</Badge>}
                </div>
                {section === "Uncounted" && <label className="flex items-start gap-3 rounded-2xl border border-amber-300 bg-amber-50 p-4 text-sm text-amber-950">
                  <Checkbox className="mt-1" checked={confirmZero} onCheckedChange={checked => setConfirmZero(checked === true)} />
                  <span><strong>Confirmo que deseo ajustar a cero todos los productos no contados.</strong><span className="mt-1 block">La acción genera un documento normal de inventario y conserva su trazabilidad.</span></span>
                </label>}
                {draftDialogOpen && <div className="grid gap-3 rounded-2xl border border-emerald-200 bg-emerald-50/50 p-4 md:grid-cols-[1fr_auto] md:items-end">
                  <Field label={section === "Counted" ? "Nombre del consolidado" : "Nombre del borrador de no contados"}>
                    <Input autoFocus value={draftName} maxLength={120} onChange={event => setDraftName(event.target.value)} onKeyDown={event => { if (event.key === "Enter" && draftName.trim() && !save.isPending) { event.preventDefault(); save.mutate(); } }} placeholder="Escribe un nombre claro" />
                  </Field>
                  <div className="flex gap-2"><Button variant="outline" onClick={() => { setDraftDialogOpen(false); setDraftName(""); }}>Cancelar</Button><Button disabled={!draftName.trim() || save.isPending} onClick={() => save.mutate()}>{save.isPending && <Loader2 className="mr-2 h-4 w-4 animate-spin" />}Guardar</Button></div>
                </div>}
                <div className="flex flex-wrap justify-end gap-2 border-t pt-4">
                  <Button variant="outline" disabled={products.length === 0 || save.isPending || Boolean(sectionApplied) || draftDialogOpen} onClick={() => setDraftDialogOpen(true)}>
                    <Save className="mr-2 h-4 w-4" />Guardar como borrador
                  </Button>
                  <div className="w-64 max-w-full"><CostCenterSelect ariaLabel="Centro de costo del conteo" value={costCenterId} selected={chosenCenter ? labels.data?.get(chosenCenter) : sole} onChange={setChosenCenter} /></div>
                  <Button variant={section === "Uncounted" ? "destructive" : "default"} disabled={!costCenterId || products.length === 0 || apply.isPending || Boolean(sectionApplied) || (section === "Uncounted" && !confirmZero)} onClick={() => apply.mutate()}>
                    {apply.isPending ? <Loader2 className="mr-2 h-4 w-4 animate-spin" /> : section === "Uncounted" ? <AlertTriangle className="mr-2 h-4 w-4" /> : <CheckCircle2 className="mr-2 h-4 w-4" />}
                    {section === "Uncounted" ? "Aplicar todos en cero" : "Aplicar contados"}
                  </Button>
                </div>
              </CardContent>
            </Card>
          </>}
        </div>
      </DialogContent>
    </Dialog>;
}

export function PhysicalCountDraftEditForm({
  value,
  businessId,
  permissions,
  localDrafts,
  onCompleted,
}: {
  value: PhysicalCountDraftSelection;
  businessId: string;
  permissions: Set<string>;
  localDrafts: LocalDraftCoordinator<DurableInventoryOperationDraft>;
  onCompleted: (destination: "documents" | "drafts") => void;
}) {
  const { formatDateTime } = useBusinessDates(businessId);
  const draft = value?.count.drafts.find(item => item.draftId === value.draftId);
  const [lines, setLines] = useState<CountCaptureLine[]>([]);
  const [draftDialogOpen, setDraftDialogOpen] = useState(false);
  const [discardDialogOpen, setDiscardDialogOpen] = useState(false);
  const [name, setName] = useState("");
  const [captureStage, setCaptureStage] = useState<CountCaptureStage>("Count");
  const countRefs = useRef(new Map<string, HTMLInputElement>());
  const recountRefs = useRef(new Map<string, HTMLInputElement>());
  const hasCountedProduct = lines.some(line => validNumber(line.count));
  const countsComplete = lines.length > 0 && lines.every(line => validNumber(line.count));
  const recountsComplete = lines.length > 0 && lines.every(line => validNumber(line.recount));
  const tenant = useTenantContextStore(state => state.selectedTenantId);
  const [chosenCenter, setChosenCenter] = useState<string | null>(null);
  const { sole } = useSingleActiveCostCenter(tenant, !chosenCenter);
  const costCenterId = chosenCenter ?? sole?.costCenterId ?? null;
  const labels = useCostCenterLabels([chosenCenter]);
  const applyValid = !!costCenterId && countsComplete && (captureStage === "Count" || recountsComplete);
  const canCapture = permissions.has("inventory.physical-counts.capture");
  const canApply = permissions.has("inventory.counts.confirm") && permissions.has("inventory.physical-counts.manage");

  useEffect(() => {
    if (!draft) return;
    const nextLines = draft.lines.filter(line => line.initialQuantity !== null).map(fromDraftLine);
    const nextStage: CountCaptureStage = draft.captureStage === "Recount" || nextLines.some(line => line.recount.trim()) ? "Recount" : "Count";
    setName(draft.name);
    setCaptureStage(nextStage);
    setLines(nextLines);
    window.requestAnimationFrame(() => window.requestAnimationFrame(() => {
      const pending = nextLines.find(line => !validNumber(nextStage === "Count" ? line.count : line.recount));
      const input = pending ? (nextStage === "Count" ? countRefs : recountRefs).current.get(pending.productId) : null;
      if (input) { input.focus(); input.select(); }
    }));
  }, [draft]);

  const save = useMutation({
    mutationFn: () => inventoryApi.savePhysicalCountDraft(value!.count.inventoryPhysicalCountId, draft!.draftId, {
      businessId,
      version: draft!.version,
      name: name.trim(),
      readyForReconciliation: hasCountedProduct && (captureStage === "Count" || recountsComplete),
      captureStage,
      lines: mergeDraftLines(draft!, lines),
    }),
    onSuccess: () => {
      toast.success(!hasCountedProduct ? "Borrador actualizado sin productos contados." : captureStage === "Recount" && !recountsComplete ? "Borrador guardado para continuar el reconteo." : "Borrador actualizado y listo para conciliar.");
      setDraftDialogOpen(false);
      onCompleted("drafts");
    },
    onError: (error: Error) => toast.error(error.message),
  });
  const apply = useMutation({
    mutationFn: async () => {
      const countId = value!.count.inventoryPhysicalCountId;
      const saveCurrent = (sourceDraft: InventoryPhysicalCountDraft) => inventoryApi.savePhysicalCountDraft(countId, sourceDraft.draftId, {
        businessId,
        version: sourceDraft.version,
        name: name.trim(),
        readyForReconciliation: hasCountedProduct && (captureStage === "Count" || recountsComplete),
        captureStage,
        lines: mergeDraftLines(sourceDraft, lines),
      });
      let saved: InventoryPhysicalCountDetail;
      try {
        saved = await saveCurrent(draft!);
      } catch (error) {
        if (!isConflict(error)) throw error;
        const current = await inventoryApi.physicalCount(countId);
        const currentDraft = current.drafts.find(item => item.draftId === draft!.draftId);
        if (!currentDraft) throw new Error("El borrador ya no existe.");
        saved = await saveCurrent(currentDraft);
      }
      const updated = saved.drafts.find(item => item.draftId === draft!.draftId);
      if (!updated) throw new Error("No fue posible recuperar la versión guardada del borrador.");
      const reconciliation = await inventoryApi.prepareReconciliation(saved.inventoryPhysicalCountId, {
        businessId,
        drafts: [{ draftId: updated.draftId, version: updated.version }],
      });
      return inventoryApi.applyReconciliation(saved.inventoryPhysicalCountId, reconciliation.reconciliationId, { businessId, costCenterId, section: "Counted" });
    },
    onSuccess: () => {
      toast.success("Conteo enviado para aplicar al inventario.");
      onCompleted("documents");
    },
    onError: (error: Error) => toast.error(error.message || "No fue posible aplicar el conteo."),
  });
  const discard = useMutation({
    mutationFn: async () => {
      await inventoryApi.discardPhysicalCountDraft(
        value!.count.inventoryPhysicalCountId,
        draft!.draftId,
        { businessId, version: draft!.version },
      );
      try {
        const key = inventoryDraftKey(businessId, "count");
        const local = await localDrafts.load(key);
        if (!local || local.documentId === value!.count.inventoryPhysicalCountId)
          await localDrafts.remove(key);
      } catch {
        toast.error("El borrador se descartó en el servidor, pero no fue posible limpiar la copia local.");
      }
    },
    onSuccess: () => {
      toast.success("Borrador de conteo descartado.");
      setDiscardDialogOpen(false);
      onCompleted("drafts");
    },
    onError: (error: Error) => toast.error(error.message || "No fue posible descartar el borrador."),
  });

  if (!value || !draft) return null;
  return <div className="space-y-5">
    <div className="rounded-2xl border border-emerald-200 bg-gradient-to-r from-emerald-50 to-white p-5">
      <h3 className="text-lg font-semibold text-emerald-950">Conteo físico · {value.count.warehouseName}</h3>
      <p className="mt-1 text-sm text-emerald-900">Editando <strong>{draft.name}</strong>, guardado {formatDateTime(draft.updatedAt)}. Los conteos y reconteos existentes permanecen cargados.</p>
    </div>
    <Card className="overflow-visible">
      <CardHeader className="border-b bg-muted/20">
        <CardTitle className="text-base">Productos contados</CardTitle>
        <p className="text-sm text-muted-foreground">Mientras estás contando puedes agregar productos. Al iniciar el reconteo, el alcance queda bloqueado para conservar la trazabilidad.</p>
      </CardHeader>
      <CardContent className="space-y-4 pt-5">
        {canApply && <Field label="Centro de costo"><CostCenterSelect ariaLabel="Centro de costo del conteo" value={costCenterId} selected={chosenCenter ? labels.data?.get(chosenCenter) : sole} onChange={setChosenCenter} /></Field>}
        <CountCaptureProducts businessId={businessId} warehouseId={value.count.warehouseId} lines={lines} disabled={!canCapture || save.isPending || apply.isPending || discard.isPending} captureStage={captureStage} countRefs={countRefs} recountRefs={recountRefs} onChange={setLines} />
      </CardContent>
    </Card>
    <div className="flex flex-wrap items-center justify-between gap-3 border-t pt-4">
      <p className="text-sm text-muted-foreground">{lines.length} {lines.length === 1 ? "producto" : "productos"} cargados del borrador</p>
      <div className="flex flex-wrap gap-2">
        {canCapture && <Button variant="destructive" disabled={save.isPending || apply.isPending || discard.isPending} onClick={() => setDiscardDialogOpen(true)}><Trash2 className="mr-2 h-4 w-4" />Descartar borrador</Button>}
        {canCapture && <Button variant="outline" disabled={save.isPending || apply.isPending || discard.isPending} onClick={() => setDraftDialogOpen(true)}><Save className="mr-2 h-4 w-4" />Guardar borrador</Button>}
        {captureStage === "Count" && <Button variant="outline" disabled={!countsComplete || save.isPending || apply.isPending || discard.isPending} onClick={() => { setCaptureStage("Recount"); window.requestAnimationFrame(() => window.requestAnimationFrame(() => { const input = recountRefs.current.get(lines.find(line => !validNumber(line.recount))?.productId ?? lines[0]?.productId); input?.focus(); input?.select(); })); }}><RefreshCw className="mr-2 h-4 w-4" />Recontar</Button>}
        {canApply && <Button disabled={!applyValid || save.isPending || apply.isPending || discard.isPending} onClick={() => apply.mutate()}>{apply.isPending ? <Loader2 className="mr-2 h-4 w-4 animate-spin" /> : <CheckCircle2 className="mr-2 h-4 w-4" />}Aplicar inventario</Button>}
      </div>
    </div>
    <SaveDraftNameDialog open={draftDialogOpen} name={name} pending={save.isPending} onNameChange={setName} onClose={() => setDraftDialogOpen(false)} onSave={() => save.mutate()} />
    <Dialog open={discardDialogOpen} onOpenChange={(open) => { if (!discard.isPending) setDiscardDialogOpen(open); }}>
      <DialogContent>
        <DialogHeader>
          <DialogTitle>Descartar borrador de conteo</DialogTitle>
          <DialogDescription>Se eliminará este borrador de la lista activa y también cualquier recuperación local de conteo guardada en este dispositivo.</DialogDescription>
        </DialogHeader>
        <DialogFooter>
          <Button variant="outline" disabled={discard.isPending} onClick={() => setDiscardDialogOpen(false)}>Cancelar</Button>
          <Button variant="destructive" disabled={discard.isPending} onClick={() => discard.mutate()}>
            {discard.isPending && <Loader2 className="mr-2 h-4 w-4 animate-spin" />}
            Descartar
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  </div>;
}

function CountCaptureProducts({
  businessId,
  warehouseId,
  lines,
  disabled,
  captureStage,
  countRefs,
  recountRefs,
  onChange,
}: {
  businessId: string;
  warehouseId: string;
  lines: CountCaptureLine[];
  disabled: boolean;
  captureStage: CountCaptureStage;
  countRefs: React.MutableRefObject<Map<string, HTMLInputElement>>;
  recountRefs: React.MutableRefObject<Map<string, HTMLInputElement>>;
  onChange: (lines: CountCaptureLine[]) => void;
}) {
  const selectedIds = useMemo(() => new Set(lines.map(line => line.productId)), [lines]);
  const [adjustingProductId, setAdjustingProductId] = useState<string | null>(null);
  const [operation, setOperation] = useState<"add" | "subtract" | "replace">("add");
  const [quantity, setQuantity] = useState("");
  const quantityRef = useRef<HTMLInputElement>(null);
  const adjustingLine = lines.find(line => line.productId === adjustingProductId);
  const currentQuantity = adjustingLine ? (captureStage === "Count" ? adjustingLine.count : adjustingLine.recount) : "";
  const baseQuantity = currentQuantity.trim() === "" ? 0 : numeric(currentQuantity);
  const amount = numeric(quantity);
  const nextQuantity = operation === "replace" ? amount
    : Number((operation === "add" ? baseQuantity + amount : baseQuantity - amount).toFixed(6));
  const quantityError = !validNumber(quantity) ? "Ingresa una cantidad válida, mayor o igual a cero."
    : operation !== "replace" && !validNumber(String(baseQuantity)) ? "La cantidad actual no es válida. Usa Recontar para reemplazarla."
    : operation === "subtract" && amount > baseQuantity ? `Puedes restar como máximo ${fmt(baseQuantity)}.`
    : !Number.isFinite(nextQuantity) ? "La cantidad está fuera del rango permitido." : null;

  function focusPicker() {
    const input = document.getElementById(pickerId) as HTMLInputElement | null;
    input?.focus();
    input?.select();
  }
  function selectProduct(product: InventoryProductItem) {
    if (lines.some(line => line.productId === product.productId)) {
      setOperation("add");
      setQuantity("");
      setAdjustingProductId(product.productId);
    } else if (captureStage === "Recount") {
      toast.error("El reconteo solo permite productos incluidos en este conteo.");
      window.requestAnimationFrame(focusPicker);
    } else {
      onChange([...lines, fromProduct(product)]);
      window.requestAnimationFrame(() => {
        const input = countRefs.current.get(product.productId);
        input?.focus();
        input?.select();
      });
    }
  }
  function applyQuantity() {
    if (disabled || !adjustingLine || quantityError) return;
    update(adjustingLine.productId, captureStage === "Count" ? { count: String(nextQuantity) } : { recount: String(nextQuantity) });
    setAdjustingProductId(null);
  }
  function update(productId: string, values: Partial<CountCaptureLine>) {
    onChange(lines.map(line => line.productId === productId ? { ...line, ...values } : line));
  }
  function advance(event: KeyboardEvent<HTMLInputElement>, productId: string) {
    if (event.key !== "Enter") return;
    event.preventDefault();
    if (captureStage === "Recount") {
      const currentIndex = lines.findIndex(line => line.productId === productId);
      const pending = lines.slice(currentIndex + 1).find(line => !validNumber(line.recount));
      const input = pending ? recountRefs.current.get(pending.productId) : undefined;
      input?.focus();
      input?.select();
      if (!input) focusPicker();
      return;
    }
    const input = document.getElementById(pickerId) as HTMLInputElement | null;
    input?.focus();
    input?.select();
  }
  return <>
    <ProductPicker businessId={businessId} warehouseId={warehouseId} selectedProductIds={selectedIds}
      disabled={disabled || Boolean(adjustingProductId)} onSelect={selectProduct} label="Buscar producto" inputId={pickerId} />
    <div className="overflow-x-auto rounded-2xl border">
    <table className="w-full min-w-[820px] text-sm">
      <thead className="bg-muted/60 text-xs uppercase tracking-wide text-muted-foreground">
        <tr><th className="px-4 py-3 text-left">Producto</th><th className="px-4 py-3 text-right">Existencia sistema</th><th className="px-4 py-3 text-right">Contar</th><th className="px-4 py-3 text-right">Recontar</th><th className="w-14" /></tr>
      </thead>
      <tbody>
        {lines.length === 0 ? <EmptyRow columns={5} text="Busca el primer producto para comenzar el conteo." /> : lines.map(line => <tr key={line.productId} className="border-t">
          <td className="px-4 py-3"><strong>{line.productName}</strong><span className="block text-xs text-muted-foreground">{line.productCode || "Sin código"} · {line.unitCode}</span></td>
          <td className="px-4 py-3 text-right tabular-nums text-muted-foreground">{fmt(line.systemQuantity)}</td>
          <td className="px-4 py-3"><Input ref={element => { if (element) countRefs.current.set(line.productId, element); else countRefs.current.delete(line.productId); }} aria-label={`Contar ${line.productName}`} className="ml-auto w-36 text-right tabular-nums" inputMode="decimal" min="0" disabled={disabled || captureStage !== "Count"} value={line.count} onFocus={event => event.currentTarget.select()} onKeyDown={event => advance(event, line.productId)} onChange={event => update(line.productId, { count: event.target.value })} /></td>
          <td className="px-4 py-3"><Input ref={element => { if (element) recountRefs.current.set(line.productId, element); else recountRefs.current.delete(line.productId); }} aria-label={`Recontar ${line.productName}`} className="ml-auto w-36 text-right tabular-nums" inputMode="decimal" min="0" disabled={disabled || captureStage !== "Recount"} value={line.recount} onFocus={event => event.currentTarget.select()} onKeyDown={event => advance(event, line.productId)} onChange={event => update(line.productId, { recount: event.target.value })} placeholder={captureStage === "Recount" ? "Pendiente" : "Opcional"} /></td>
          <td className="px-3 py-3"><Button type="button" size="icon" variant="ghost" disabled={disabled} aria-label={`Quitar ${line.productName}`} onClick={() => onChange(lines.filter(item => item.productId !== line.productId))}><Trash2 className="h-4 w-4 text-destructive" /></Button></td>
        </tr>)}
      </tbody>
    </table>
    </div>
    <Dialog open={Boolean(adjustingLine)} onOpenChange={open => { if (!open) setAdjustingProductId(null); }}>
      <DialogContent className="max-w-md" onOpenAutoFocus={event => { event.preventDefault(); quantityRef.current?.focus(); }}
        onCloseAutoFocus={event => { event.preventDefault(); window.requestAnimationFrame(focusPicker); }}>
        <DialogHeader><DialogTitle>Actualizar cantidad</DialogTitle>
          <DialogDescription>{adjustingLine?.productName} · {captureStage === "Count" ? "Conteo" : "Reconteo"}</DialogDescription></DialogHeader>
        <p className="text-sm">{captureStage === "Count" ? "Conteo actual" : "Reconteo actual"}: <strong>{currentQuantity.trim() === "" ? "Sin registrar" : fmt(baseQuantity)}</strong></p>
        <form className="space-y-4" onSubmit={event => { event.preventDefault(); applyQuantity(); }}>
          <Tabs value={operation} onValueChange={value => { setOperation(value as typeof operation); window.requestAnimationFrame(() => { quantityRef.current?.focus(); quantityRef.current?.select(); }); }}>
            <TabsList className="grid w-full grid-cols-3" aria-label="Acción sobre la cantidad">
              <TabsTrigger value="add">Sumar</TabsTrigger><TabsTrigger value="subtract">Restar</TabsTrigger><TabsTrigger value="replace">Recontar</TabsTrigger>
            </TabsList>
            <TabsContent value={operation} className="space-y-3 pt-2">
              <Field label={operation === "add" ? "Cantidad a sumar" : operation === "subtract" ? "Cantidad a restar" : "Nueva cantidad"}>
                <Input ref={quantityRef} inputMode="decimal" value={quantity} onChange={event => setQuantity(event.target.value)}
                  aria-invalid={Boolean(quantity.trim() && quantityError)} aria-describedby="count-quantity-feedback" autoComplete="off" />
              </Field>
              <div id="count-quantity-feedback" aria-live="polite">
                {quantity.trim() && quantityError ? <p role="alert" className="text-sm text-destructive">{quantityError}</p>
                  : quantity.trim() && <p className="text-sm text-muted-foreground">{captureStage === "Count" ? "El conteo" : "El reconteo"} quedará en <strong>{fmt(nextQuantity)}</strong>.</p>}
              </div>
            </TabsContent>
          </Tabs>
          <DialogFooter><Button type="button" variant="outline" onClick={() => setAdjustingProductId(null)}>Cancelar</Button>
            <Button type="submit" disabled={disabled || Boolean(quantityError)}>Aplicar</Button></DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  </>;
}

function ReconciliationTable({ products, valuation }: { products: InventoryReconciliationProduct[]; valuation: "cost" | "average" }) {
  return <div className="mt-4 overflow-x-auto rounded-2xl border">
    <table className="w-full min-w-[1050px] text-sm">
      <thead className="bg-muted/60 text-xs uppercase tracking-wide text-muted-foreground">
        <tr><th className="px-4 py-3 text-left">Producto</th><th className="px-4 py-3 text-left">Borradores de origen</th><th className="px-4 py-3 text-right">Cantidad conciliada</th><th className="px-4 py-3 text-right">Existencia sistema</th><th className="px-4 py-3 text-right">Diferencia</th><th className="px-4 py-3 text-right">{valuation === "cost" ? "Precio costo" : "Costo promedio"}</th><th className="px-4 py-3 text-right">Valorización</th></tr>
      </thead>
      <tbody>
        {products.length === 0 ? <EmptyRow columns={7} text="No hay productos en esta sección." /> : products.map(product => {
          const cost = valuation === "cost" ? product.unitCost : product.averageUnitCost;
          const quantity = product.proposedQuantity ?? 0;
          return <tr key={product.productId} className="border-t align-top">
            <td className="px-4 py-4"><strong>{product.productName}</strong><span className="block text-xs text-muted-foreground">{product.productCode}</span></td>
            <td className="px-4 py-4">
              {product.sources.length === 0
                ? <span className="text-sm text-muted-foreground">No aparece en los borradores seleccionados.</span>
                : <div className="space-y-2"><span className="text-xs font-medium text-muted-foreground">{product.sources.length} {product.sources.length === 1 ? "borrador" : "borradores"}</span><div className="flex max-w-xl flex-wrap gap-2">{product.sources.map(source => <span key={source.draftId} className="inline-flex items-center gap-2 rounded-xl border border-emerald-200 bg-emerald-50 px-3 py-2 text-emerald-950"><FileText className="h-4 w-4 text-emerald-700" /><span><strong className="block text-xs">{source.draftName}</strong><small>{source.verificationQuantity === null ? "Contado" : "Recontado"}: {fmt(source.finalQuantity)}</small></span></span>)}</div></div>}
            </td>
            <td className="px-4 py-4 text-right font-semibold tabular-nums">{product.proposedQuantity === null ? "No contado" : fmt(product.proposedQuantity)}</td>
            <td className="px-4 py-4 text-right tabular-nums">{fmt(product.systemQuantity)}</td>
            <td className="px-4 py-4 text-right tabular-nums">{product.proposedQuantity === null ? "—" : fmt(product.proposedQuantity - product.systemQuantity)}</td>
            <td className="px-4 py-4 text-right tabular-nums">{cost === null ? "Restringido" : formatCurrency(cost)}</td>
            <td className="px-4 py-4 text-right font-medium tabular-nums">{cost === null ? "Restringido" : formatCurrency(quantity * cost)}</td>
          </tr>;
        })}
      </tbody>
    </table>
  </div>;
}

function SaveDraftNameDialog({
  open,
  name,
  pending,
  title = "Guardar borrador",
  onNameChange,
  onClose,
  onSave,
}: {
  open: boolean;
  name: string;
  pending: boolean;
  title?: string;
  onNameChange: (value: string) => void;
  onClose: () => void;
  onSave: () => void;
}) {
  return <Dialog open={open} onOpenChange={value => !value && onClose()}>
    <DialogContent className="max-w-md">
      <DialogHeader><DialogTitle>{title}</DialogTitle><DialogDescription>Asigna un nombre claro para encontrar este conteo después.</DialogDescription></DialogHeader>
      <Field label="Nombre del borrador"><Input autoFocus value={name} maxLength={120} onChange={event => onNameChange(event.target.value)} onKeyDown={event => { if (event.key === "Enter" && name.trim() && !pending) { event.preventDefault(); onSave(); } }} placeholder="Ej. Conteo pasillo principal" /></Field>
      <DialogFooter><Button variant="outline" onClick={onClose}>Cancelar</Button><Button disabled={!name.trim() || pending} onClick={onSave}>{pending && <Loader2 className="mr-2 h-4 w-4 animate-spin" />}Guardar</Button></DialogFooter>
    </DialogContent>
  </Dialog>;
}

function mergeDraftLines(draft: InventoryPhysicalCountDraft, captures: CountCaptureLine[]) {
  const values = new Map(captures.map(line => [line.productId, line]));
  const persisted = draft.lines.map(line => {
    const captured = values.get(line.productId);
    return {
      productId: line.productId,
      initialQuantity: captured ? numeric(captured.count) : null,
      verificationQuantity: captured?.recount.trim() ? numeric(captured.recount) : null,
      pendingReason: null,
    };
  });
  const persistedIds = new Set(draft.lines.map(line => line.productId));
  const added = captures.filter(line => !persistedIds.has(line.productId)).map(line => ({
    productId: line.productId,
    initialQuantity: numeric(line.count),
    verificationQuantity: line.recount.trim() ? numeric(line.recount) : null,
    pendingReason: null,
  }));
  return [...persisted, ...added];
}

function fromProduct(product: InventoryProductItem): CountCaptureLine {
  return { productId: product.productId, productCode: product.productCode, productName: product.productName, unitCode: product.unitCode, systemQuantity: product.quantityOnHand, count: "", recount: "" };
}

function fromDraftLine(line: InventoryPhysicalCountDraft["lines"][number]): CountCaptureLine {
  return { productId: line.productId, productCode: line.productCode, productName: line.productName, unitCode: "", systemQuantity: line.systemQuantity, count: line.initialQuantity === null ? "" : String(line.initialQuantity), recount: line.verificationQuantity === null ? "" : String(line.verificationQuantity) };
}

function validNumber(value: string) {
  return value.trim() !== "" && Number.isFinite(Number(value)) && Number(value) >= 0;
}

function numeric(value: string) {
  return Number(value);
}

function isConflict(error: unknown) {
  return Boolean(error && typeof error === "object" && "statusCode" in error && error.statusCode === 409);
}

function StatusBadge({ status }: { status: string }) {
  return <Badge variant={status === "Ready" ? "default" : "secondary"}>{draftStatusLabels[status] ?? status}</Badge>;
}

function EmptyRow({ columns, text }: { columns: number; text: string }) {
  return <tr><td colSpan={columns} className="p-10 text-center text-muted-foreground">{text}</td></tr>;
}

function Field({ label, children }: { label: string; children: React.ReactNode }) {
  return <label className="space-y-1.5 text-sm"><span className="font-medium">{label}</span>{children}</label>;
}
