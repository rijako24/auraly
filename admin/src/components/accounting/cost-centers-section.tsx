"use client";

import { useState, type FormEvent } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import type { ColumnDef, SortingState } from "@tanstack/react-table";
import { toast } from "sonner";
import { accountingApi, type AccountingCostCenter } from "@/services/api/accounting";
import { useAuthStore } from "@/stores/auth-store";
import { DataTable } from "@/components/tables/data-table";
import { ServerSearchInput } from "@/components/tables/server-search-input";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";

export function CostCentersSection({ tenantId }: { tenantId: string }) {
  const client = useQueryClient();
  const canConfigure = useAuthStore(state => state.user?.permissions.includes("accounting.configure") ?? false);
  const [page, setPage] = useState(1), [pageSize, setPageSize] = useState(20), [search, setSearch] = useState("");
  const [includeInactive, setIncludeInactive] = useState(true), [sorting, setSorting] = useState<SortingState>([]);
  const [editing, setEditing] = useState<AccountingCostCenter | null>(null);
  const [code, setCode] = useState(""), [name, setName] = useState("");
  const key = ["accounting-cost-centers", tenantId, page, pageSize, search, includeInactive, sorting];
  const list = useQuery({ queryKey: key, queryFn: () => accountingApi.costCenterPage({ page, pageSize, search,
    isActive: includeInactive ? undefined : true, sortBy: sorting[0]?.id === "name" ? "name" : "code",
    sortDirection: sorting[0]?.desc ? "desc" : "asc" }) });
  const fail = (error: Error) => toast.error(error.message);
  const reset = () => { setEditing(null); setCode(""); setName(""); };
  const saved = async (row: AccountingCostCenter) => {
    client.setQueryData(["accounting-cost-center", tenantId, row.costCenterId], row);
    client.setQueriesData<Map<string, AccountingCostCenter>>({ queryKey: ["accounting-cost-center-labels", tenantId] }, old => {
      if (!old?.has(row.costCenterId)) return old;
      const next = new Map(old); next.set(row.costCenterId, row); return next;
    });
    await client.invalidateQueries({ queryKey: ["accounting-cost-center-options", tenantId], refetchType: "none" });
    await client.invalidateQueries({ queryKey: ["accounting-cost-centers", tenantId], refetchType: "none" });
    reset();
    // A creation/rename/activation can change page membership,
    // order and other rows' versions. Only this visible bounded page is reread.
    await list.refetch();
    toast.success("Centro guardado para toda la empresa");
  };
  const save = useMutation({ mutationFn: () => editing
    ? accountingApi.updateCostCenter(editing.costCenterId, { code, name, isActive: editing.isActive, rowVersion: editing.rowVersion })
    : accountingApi.createCostCenter({ costCenterId: crypto.randomUUID(), tenantId, code, name }), onSuccess: saved, onError: fail });
  const status = useMutation({ mutationFn: (row: AccountingCostCenter) => accountingApi.setCostCenterStatus(row.costCenterId, !row.isActive, row.rowVersion), onSuccess: saved, onError: fail });
  const edit = (row: AccountingCostCenter) => { setEditing(row); setCode(row.code); setName(row.name); };
  const columns: ColumnDef<AccountingCostCenter>[] = [
    { accessorKey: "code", header: "Código", enableSorting: true },
    { accessorKey: "name", header: "Nombre", enableSorting: true },
    { id: "status", header: "Estado", enableSorting: false, cell: ({ row }) => <Badge variant={row.original.isActive ? "secondary" : "outline"}>{row.original.isActive ? "Activo" : "Inactivo"}</Badge> },
    { id: "actions", header: "Acciones", enableSorting: false, cell: ({ row }) => canConfigure && <div className="flex gap-2"><Button size="sm" variant="outline" onClick={() => edit(row.original)}>Editar centro</Button><Button size="sm" variant="ghost" disabled={status.isPending} onClick={() => status.mutate(row.original)}>{row.original.isActive ? "Desactivar centro" : "Reactivar centro"}</Button></div> },
  ];
  const submit = (event: FormEvent) => { event.preventDefault(); save.mutate(); };
  return <div className="space-y-5">
      <Card><CardHeader><CardTitle>{editing ? "Editar centro de costo" : "Nuevo centro de costo"}</CardTitle><p className="text-sm text-muted-foreground">Los centros pertenecen a la empresa y se pueden usar en todas sus sedes.</p></CardHeader><CardContent>
        <form onSubmit={submit}><fieldset disabled={!canConfigure || save.isPending} className="space-y-4">
          <div className="space-y-2"><Label htmlFor="center-code">Código</Label><Input id="center-code" aria-label="Código del centro" value={code} maxLength={32} onChange={event => setCode(event.target.value)} required /></div>
          <div className="space-y-2"><Label htmlFor="center-name">Nombre</Label><Input id="center-name" aria-label="Nombre del centro" value={name} maxLength={160} onChange={event => setName(event.target.value)} required /></div>
          <div className="flex gap-2"><Button>{editing ? "Guardar centro" : "Crear centro"}</Button>{editing && <Button type="button" variant="outline" onClick={reset}>Cancelar</Button>}</div>
        </fieldset></form>
      </CardContent></Card>
    <Card><CardHeader><CardTitle>Centros de costo</CardTitle></CardHeader><CardContent className="space-y-4">
      <ServerSearchInput value={search} onSearch={value => { setSearch(value); setPage(1); }} isSearching={list.isFetching} placeholder="Buscar centro por código o nombre" />
      <label className="flex items-center gap-2 text-sm"><Checkbox checked={includeInactive} onCheckedChange={value => { setIncludeInactive(value === true); setPage(1); }} />Incluir inactivos</label>
      {list.isError ? <p role="alert">{list.error.message} <Button variant="link" onClick={() => void list.refetch()}>Reintentar</Button></p> : <DataTable columns={columns} data={list.data?.items ?? []} isLoading={list.isLoading} page={page} pageSize={pageSize} pageCount={list.data?.totalPages} totalItems={list.data?.totalCount} enableRowSelection={false} sorting={sorting} onSortingChange={next => { setSorting(next); setPage(1); }} onPaginationChange={(next, size) => { setPage(next); setPageSize(size); }} />}
    </CardContent></Card>
  </div>;
}
