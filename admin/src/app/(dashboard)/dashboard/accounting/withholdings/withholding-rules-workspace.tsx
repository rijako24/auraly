"use client";

import { useMemo, useState, type FormEvent, type ReactNode } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { BookOpenCheck, Pencil, Plus, ReceiptText } from "lucide-react";
import { toast } from "sonner";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardHeader, CardTitle } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { useCountries, useDivisions, useCities } from "@/hooks/use-parties";
import { displayRate, rateLabel } from "@/lib/manual-withholdings";
import { FormattedNumberInput } from "@/components/ui/formatted-number-input";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { AccountSelect } from "@/components/accounting/account-select";
import { Label } from "@/components/ui/label";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { taxationApi, type SaveWithholdingRule, type WithholdingKind, type WithholdingRule } from "@/services/api/taxation";
import { useBusinessContextStore } from "@/stores/business-context-store";
import { useAuthStore } from "@/stores/auth-store";
import { useReferenceOptions } from "@/hooks/use-reference-options";
import { referenceOptionKeys } from "@/hooks/use-reference-options";
import { referenceOptionsApi } from "@/services/api/reference-options";
import { AppliedWithholdingsReport } from "./applied-withholdings-report";

export function WithholdingRulesWorkspace({ embedded = false }: { embedded?: boolean }) {
  const [section, setSection] = useState("configuration");
  return <div className="space-y-6">
    {!embedded && <header><p className="text-sm font-medium text-emerald-600">Impuestos y cumplimiento</p><h1 className="text-3xl font-bold tracking-tight">Retenciones</h1><p className="mt-1 text-muted-foreground">Consulta las retenciones practicadas y configura el catálogo desde la misma sección.</p></header>}
    <Tabs value={section} onValueChange={setSection}>
      <TabsList className="h-auto rounded-2xl border bg-muted/50 p-1">
        <TabsTrigger value="configuration" className="rounded-xl">Configuración</TabsTrigger>
        <TabsTrigger value="report" className="rounded-xl">Retenciones aplicadas</TabsTrigger>
      </TabsList>
      <TabsContent value="configuration" className="mt-5"><WithholdingConfiguration /></TabsContent>
      <TabsContent value="report" className="mt-5"><AppliedWithholdingsReport /></TabsContent>
    </Tabs>
  </div>;
}

function WithholdingConfiguration() {
  const businessId = useBusinessContextStore((state) => state.selectedBusinessId);
  const canManage = useAuthStore((state) => state.user?.permissions.includes("commerce.taxation.withholdings.manage") ?? false);
  const canManageCatalog = useAuthStore((state) => state.user?.permissions.includes("catalog.update") ?? false);
  const kinds = useReferenceOptions("accounting-withholding-kind");
  const kindLabels = new Map((kinds.data ?? []).map((item) => [item.code, item.label]));
  const rules = useQuery({ queryKey: ["withholding-rules", businessId], queryFn: () => taxationApi.listRules(true), staleTime: 60_000, enabled: Boolean(businessId) });
  const [editing, setEditing] = useState<WithholdingRule | null | undefined>(undefined);
  const grouped = useMemo(() => [...(rules.data ?? [])].sort((a, b) => a.code.localeCompare(b.code) || b.version - a.version), [rules.data]);
  return <div className="space-y-5">
    <Card className="overflow-hidden">
      <CardHeader className="flex flex-wrap items-center justify-between gap-3 border-b">
        <CardTitle>Retenciones</CardTitle>
        {canManage && <Button onClick={() => setEditing(null)}><Plus className="size-4"/>Nueva retención</Button>}
      </CardHeader>
      <CardContent className="p-0">
        {rules.isLoading ? <p role="status" className="p-6">Cargando retenciones…</p>
          : rules.isError ? <p role="alert" className="p-6 text-destructive">No se pudo consultar el catálogo.</p>
          : !grouped.length ? <p className="flex items-center justify-center gap-2 p-8 text-sm text-muted-foreground">
            <ReceiptText className="size-5"/>Aún no hay retenciones configuradas.</p>
          : <ul className="divide-y">{grouped.map(rule => <li key={rule.ruleId}
            className="grid grid-cols-[1fr_auto] items-center gap-3 px-5 py-4 text-sm md:grid-cols-[minmax(0,2fr)_1fr_1fr_1fr_auto]">
            <div className="min-w-0"><p className="break-words font-semibold">{rule.name}</p>
              <p className="text-muted-foreground">{rule.code} · {kindLabels.get(rule.kind)}{rule.jurisdictionCode && " · " + rule.jurisdictionCode}</p></div>
            <div><b>{rateLabel(rule)}</b><p className="text-muted-foreground">{rule.kind === "Vat" ? "Sobre el IVA" : "Sobre el subtotal"}</p></div>
            <div>Base mínima<p className="tabular-nums">$ {rule.minimumBase.toLocaleString("es-CO")}</p></div>
            <div>{[rule.purchaseAccountId && "Compras", rule.saleAccountId && "Ventas"].filter(Boolean).join(" y ")}</div>
            <div className="col-span-2 flex items-center justify-between gap-2 md:col-span-1">
              <Badge variant={rule.isActive ? "secondary" : "outline"}>{rule.isActive ? "Activa" : "Inactiva"}</Badge>
              {canManage && <Button variant="ghost" size="icon" aria-label={"Editar " + rule.name}
                onClick={() => setEditing(rule)}><Pencil className="size-4"/></Button>}</div>
          </li>)}</ul>}
      </CardContent>
    </Card>
    {editing !== undefined && businessId && <RuleDialog businessId={businessId} source={editing} onClose={() => setEditing(undefined)}/>}
    <TaxResponsibilitiesMaster canCreate={canManageCatalog}/>
  </div>;
}

function TaxResponsibilitiesMaster({ canCreate }: { canCreate: boolean }) {
  const queryClient = useQueryClient();
  const options = useReferenceOptions("tax-responsibility");
  const [creating, setCreating] = useState(false);
  const [code, setCode] = useState("");
  const [label, setLabel] = useState("");
  const [description, setDescription] = useState("");
  const create = useMutation({
    mutationFn: () => referenceOptionsApi.create("tax-responsibility", {
      code: code.trim().toUpperCase(), label: label.trim(), description: description.trim() || null,
    }),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: referenceOptionKeys.catalog("tax-responsibility") });
      setCode(""); setLabel(""); setDescription(""); setCreating(false);
      toast.success("Responsabilidad tributaria creada");
    },
    onError: (error) => toast.error(error instanceof Error ? error.message : "No fue posible crear la responsabilidad"),
  });
  const submit = (event: FormEvent) => { event.preventDefault(); create.mutate(); };
  return <>
    <Card className="overflow-hidden rounded-3xl"><CardHeader className="border-b bg-muted/30"><div className="flex flex-col gap-3 sm:flex-row sm:items-center sm:justify-between"><div><CardTitle>Responsabilidades tributarias</CardTitle><p className="mt-1 max-w-3xl text-sm text-muted-foreground">Catálogo compartido por las reglas y por Terceros. No son reglas: describen la condición fiscal del cliente o proveedor.</p></div>{canCreate && <Button variant="outline" onClick={() => setCreating(true)}><Plus className="mr-2 h-4 w-4"/>Nueva responsabilidad</Button>}</div></CardHeader><CardContent className="p-0">
      {options.isLoading ? <p className="p-8 text-center text-sm text-muted-foreground">Cargando responsabilidades…</p> : (options.data ?? []).length === 0 ? <div className="p-10 text-center"><BookOpenCheck className="mx-auto mb-3 h-9 w-9 text-primary"/><p className="font-medium">No hay responsabilidades configuradas</p></div> : <div className="overflow-x-auto"><table className="w-full text-sm"><thead className="bg-muted/50"><tr><th className="p-3 text-left">Código</th><th className="p-3 text-left">Nombre</th><th className="p-3 text-left">Descripción</th></tr></thead><tbody>{(options.data ?? []).map(option => <tr key={option.id} className="border-t hover:bg-muted/20"><td className="p-3 font-semibold">{option.code}</td><td className="p-3">{option.label}</td><td className="p-3 text-muted-foreground">{option.description || "—"}</td></tr>)}</tbody></table></div>}
    </CardContent></Card>
    <Dialog open={creating} onOpenChange={setCreating}><DialogContent><DialogHeader><DialogTitle>Nueva responsabilidad tributaria</DialogTitle><DialogDescription>Agrega un valor al catálogo maestro que usan retenciones, clientes y proveedores.</DialogDescription></DialogHeader><form className="space-y-4" onSubmit={submit}><Field label="Código"><Input value={code} onChange={event => setCode(event.target.value)} maxLength={64} placeholder="Ej. O-99" required/></Field><Field label="Nombre"><Input value={label} onChange={event => setLabel(event.target.value)} maxLength={160} required/></Field><Field label="Descripción"><Input value={description} onChange={event => setDescription(event.target.value)} maxLength={500} placeholder="Opcional"/></Field><DialogFooter><Button type="button" variant="outline" onClick={() => setCreating(false)}>Cancelar</Button><Button type="submit" disabled={create.isPending || !code.trim() || !label.trim()}>{create.isPending ? "Creando…" : "Crear responsabilidad"}</Button></DialogFooter></form></DialogContent></Dialog>
  </>;
}

function RuleDialog({ businessId, source, onClose }: { businessId: string; source: WithholdingRule | null; onClose: () => void }) {
  const queryClient = useQueryClient();
  const kinds = useReferenceOptions("accounting-withholding-kind");
  const [kind, setKind] = useState<WithholdingKind>(source?.kind ?? "IncomeTax");
  const [name, setName] = useState(source?.name ?? "");
  const [code, setCode] = useState(source?.code ?? "");
  const [rate, setRate] = useState<number | null>(source ? displayRate(source) : null);
  const [minimum, setMinimum] = useState<number | null>(source?.minimumBase ?? 0);
  const [purchase, setPurchase] = useState(source?.purchaseAccountId ?? "");
  const [sale, setSale] = useState(source?.saleAccountId ?? "");
  const [isActive, setActive] = useState(source?.isActive ?? true);
  const [city, setCity] = useState(source?.jurisdictionCode ?? "");
  const [division, setDivision] = useState("");
  const ica = kind === "IndustryCommerce";
  const countries = useCountries(false, ica);
  const divisions = useDivisions(ica ? countries.data?.find(item => item.code === "CO")?.countryId ?? "" : "");
  const cities = useCities(ica ? division : "");
  const save = useMutation({
    mutationFn: (input: SaveWithholdingRule) => source
      ? taxationApi.updateRule(source.ruleId, input) : taxationApi.createRule(input),
    onSuccess: saved => {
      queryClient.setQueryData<WithholdingRule[]>(["withholding-rules", businessId], current =>
        [...(current ?? []).filter(item => item.ruleId !== saved.ruleId), saved]);
      queryClient.setQueriesData<WithholdingRule[]>({ queryKey: ["withholding-rules", businessId],
        predicate: query => query.queryKey.length > 2 }, current => current &&
          [...current.filter(item => item.ruleId !== saved.ruleId), ...(saved.isActive ? [saved] : [])]);
      toast.success("Retención guardada");
      onClose();
    },
  });
  function submit(event: FormEvent) {
    event.preventDefault();
    if (rate == null || minimum == null || (!purchase && !sale) || (ica && !city)) {
      toast.error("Revisa la tarifa, la base mínima, el municipio y las cuentas.");
      return;
    }
    save.mutate({ businessId, code: code.trim(), name: name.trim(), kind, version: source?.version,
      rate: ica ? Number((rate / 10).toFixed(6)) : rate, minimumBase: minimum,
      jurisdictionCode: ica ? city : null, purchaseAccountId: purchase || null, saleAccountId: sale || null, isActive });
  }
  return <Dialog open onOpenChange={open => { if (!open && !save.isPending) onClose(); }}>
    <DialogContent className="max-h-[92dvh] overflow-y-auto sm:max-w-2xl">
      <DialogHeader><DialogTitle>{source ? "Editar retención" : "Nueva retención"}</DialogTitle>
        <DialogDescription>Selecciona un auxiliar para cada operación en la que se pueda usar.</DialogDescription>
      </DialogHeader>
      <form onSubmit={submit} className="space-y-5">
        <div className="grid gap-4 sm:grid-cols-2">
          <Field label="Código"><Input aria-label="Código" required maxLength={32} value={code} disabled={!!source}
            onChange={event => setCode(event.target.value)}/></Field>
          <Field label="Nombre"><Input aria-label="Nombre" required maxLength={120} value={name}
            onChange={event => setName(event.target.value)}/></Field>
          <Field label="Tipo de retención">
            <Select value={kind} onValueChange={value => { setKind(value as WithholdingKind); setRate(null); }}>
              <SelectTrigger aria-label="Tipo de retención"><SelectValue/></SelectTrigger>
              <SelectContent>{kinds.data?.map(item => <SelectItem key={item.code} value={item.code}>{item.label}</SelectItem>)}</SelectContent>
            </Select>
          </Field>
          <Field label="Base de cálculo"><Input readOnly value={kind === "Vat" ? "IVA" : "Subtotal sin impuestos"}/></Field>
          <Field label={ica ? "Tarifa por mil (‰)" : "Tarifa (%)"}>
            <FormattedNumberInput ariaLabel="Tarifa" kind="number" maximumFractionDigits={ica ? 5 : 6}
              value={rate ?? ""} onValueChange={setRate}/></Field>
          <Field label="Base mínima de la operación (COP)">
            <FormattedNumberInput ariaLabel="Base mínima" kind="currency" value={minimum ?? ""} onValueChange={setMinimum}/></Field>
          {ica && <>
            <Field label="Departamento"><Select value={division} onValueChange={value => { setDivision(value); setCity(""); }}>
              <SelectTrigger aria-label="Departamento"><SelectValue placeholder="Selecciona un departamento"/></SelectTrigger>
              <SelectContent>{divisions.data?.map(item => <SelectItem key={item.administrativeDivisionId}
                value={item.administrativeDivisionId}>{item.name}</SelectItem>)}</SelectContent>
            </Select></Field>
            <Field label="Municipio"><Select value={city} onValueChange={setCity} disabled={!division}>
              <SelectTrigger aria-label="Municipio"><SelectValue placeholder="Selecciona un municipio"/></SelectTrigger>
              <SelectContent>{city && !division && <SelectItem value={city}>{city}</SelectItem>}
                {cities.data?.map(item => <SelectItem key={item.cityId} value={item.code}>{item.name} · {item.code}</SelectItem>)}
              </SelectContent></Select></Field>
          </>}
          <Field label="Cuenta de compras · Pasivo">
            <AccountSelect ariaLabel="Cuenta de compras" clearable liabilityOnly financialFunction="General" value={purchase} onChange={setPurchase}
              accounts={source?.purchaseAccountId && source.purchaseAccountCode ? [{ accountId: source.purchaseAccountId,
                code: source.purchaseAccountCode, name: source.purchaseAccountName ?? "" }] : []}/>
          </Field>
          <Field label="Cuenta de ventas · Activo">
            <AccountSelect ariaLabel="Cuenta de ventas" clearable assetOnly financialFunction="General" value={sale} onChange={setSale}
              accounts={source?.saleAccountId && source.saleAccountCode ? [{ accountId: source.saleAccountId,
                code: source.saleAccountCode, name: source.saleAccountName ?? "" }] : []}/>
          </Field>
        </div>
        <label className="flex items-center gap-2 text-sm"><Checkbox checked={isActive}
          onCheckedChange={value => setActive(value === true)}/>Retención activa</label>
        {save.isError && <p role="alert" className="text-sm text-destructive">{save.error.message}</p>}
        <DialogFooter><Button type="button" variant="outline" onClick={onClose}>Cancelar</Button>
          <Button type="submit" disabled={save.isPending}>Guardar retención</Button></DialogFooter>
      </form>
    </DialogContent>
  </Dialog>;
}

function Field({ label, children }: { label: string; children: ReactNode }) { return <div className="space-y-2"><Label>{label}</Label>{children}</div>; }
