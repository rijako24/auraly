"use client";

import { Checkbox } from "@/components/ui/checkbox";
import { useState } from "react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { useRoles } from "@/hooks/use-roles";
import { useBusinessContextStore } from "@/stores/business-context-store";
import type { UserGrant } from "@/lib/party-user-role-selection";

export function UserAccessEditor({ original, value, onChange, canAdd, canRemove }: {
  original: readonly UserGrant[];
  value: readonly UserGrant[];
  onChange: (value: UserGrant[]) => void;
  canAdd: boolean;
  canRemove: boolean;
}) {
  const { data, isError, refetch } = useRoles({ page: 1, pageSize: 100 }, canAdd);
  const roles = data?.items ?? [];
  const names = new Map(original.map(grant => [grant.roleId, grant.roleName ?? "Rol asignado"]));
  const active = new Set<string>();
  for (const role of roles)
    if (role.isActive) {
      names.set(role.roleId, role.name);
      active.add(role.roleId);
    }
  const [chosen, setChosen] = useState("");
  const roleId = names.has(chosen) ? chosen : names.keys().next().value ?? "";
  const assigned = new Set(value.map(grant => grant.roleId));
  const global = value.some(grant => grant.roleId === roleId && grant.businessId === null);
  const hadGlobal = original.some(grant => grant.roleId === roleId && grant.businessId === null);
  const selected = new Set(value.filter(grant => grant.roleId === roleId).map(grant => grant.businessId));
  const previouslySelected = new Set(original.filter(grant => grant.roleId === roleId).map(grant => grant.businessId));

  function change(businessId: string | null, checked: boolean) {
    onChange(checked ? [...value, { roleId, businessId }]
      : value.filter(grant => grant.roleId !== roleId || grant.businessId !== businessId));
  }

  const catalogError = isError && canAdd && <div role="alert" className="flex flex-wrap items-center gap-2 text-sm">
    No se pudieron cargar los roles.
    <Button type="button" size="sm" variant="outline" onClick={() => void refetch()}>Reintentar</Button>
  </div>;
  if (!names.size) return catalogError || <p className="text-sm text-muted-foreground">Sin roles disponibles</p>;
  return <div className="space-y-3">
    {catalogError}
    <Tabs value={roleId} onValueChange={setChosen}>
      <TabsList aria-label="Roles para administrar sedes"
        className="h-auto max-h-48 w-full flex-wrap content-start justify-start gap-1.5 overflow-y-auto rounded-lg p-1.5">
        {[...names].map(([id, name]) => <TabsTrigger key={id} value={id}
          className="min-h-10 min-w-0 max-w-full gap-2 whitespace-normal rounded-md border border-transparent px-2.5 text-left data-[state=active]:border-primary/65 data-[state=active]:font-semibold">
          <span className="min-w-0 [overflow-wrap:anywhere]">{name}</span>
          {assigned.has(id) && <Badge variant="outline" className="shrink-0 border-primary/15 bg-primary/10 text-primary">Asignado</Badge>}
        </TabsTrigger>)}
      </TabsList>
      <TabsContent value={roleId} className="mt-4 space-y-3">
        {hadGlobal && <label className="flex min-h-10 items-center gap-3 rounded-lg border px-3 py-2 text-sm">
          <Checkbox checked={global} disabled={!canRemove} onCheckedChange={checked => change(null, checked === true)} />
          Toda la empresa
        </label>}
        <UserSiteCheckboxes title="Sedes con acceso para este rol" className="grid gap-2 sm:grid-cols-2"
          checked={id => global || selected.has(id)}
          disabled={id => global || (previouslySelected.has(id) ? !canRemove : !canAdd || !active.has(roleId))}
          onChange={change} />
      </TabsContent>
    </Tabs>
  </div>;
}

export function UserAccessFields({ roles, roleIds, siteIds, onRolesChange, onSitesChange, error }: {
  roles: readonly { roleId: string; name: string; isActive: boolean }[];
  roleIds: ReadonlySet<string>;
  siteIds: ReadonlySet<string>;
  onRolesChange: (ids: Set<string>) => void;
  onSitesChange: (ids: Set<string>) => void;
  error?: string;
}) {
  const activeRoles = roles.filter(role => role.isActive);

  function change(current: ReadonlySet<string>, id: string, checked: boolean) {
    const next = new Set(current);
    if (checked) next.add(id);
    else next.delete(id);
    return next;
  }

  return <div className="grid gap-5 sm:grid-cols-2">
    <fieldset className="min-w-0 space-y-2">
      <legend className="text-sm font-semibold">Roles de acceso</legend>
      {activeRoles.map(role => <label key={role.roleId} className="flex min-h-10 items-center gap-3 rounded-lg border px-3 py-2">
        <Checkbox checked={roleIds.has(role.roleId)}
          onCheckedChange={checked => onRolesChange(change(roleIds, role.roleId, checked === true))} />
        <span className="break-words text-sm">{role.name}</span>
      </label>)}
      {!activeRoles.length && <p className="text-sm text-muted-foreground">No hay roles activos disponibles.</p>}
    </fieldset>
    <UserSiteCheckboxes title="Sedes con acceso" className="min-w-0 space-y-2" checked={id => siteIds.has(id)}
      onChange={(id, checked) => onSitesChange(change(siteIds, id, checked))} />
    {error && <p role="alert" className="text-sm text-destructive sm:col-span-2">{error}</p>}
  </div>;
}

function UserSiteCheckboxes({ title, className, checked, disabled, onChange }: {
  title: string;
  className: string;
  checked: (id: string) => boolean;
  disabled?: (id: string) => boolean;
  onChange: (id: string, checked: boolean) => void;
}) {
  const businesses = useBusinessContextStore(state => state.businesses);
  return <fieldset className={className}>
    <legend className="mb-2 text-sm font-semibold">{title}</legend>
    {businesses.map(({ businessId, name }) => <label key={businessId}
      className="flex min-h-10 items-center gap-3 rounded-lg border px-3 py-2 text-sm">
      <Checkbox checked={checked(businessId)} disabled={disabled?.(businessId)}
        onCheckedChange={next => onChange(businessId, next === true)} />
      <span className="break-words">{name}</span>
    </label>)}
    {!businesses.length && <p className="text-sm text-muted-foreground">No hay sedes autorizadas.</p>}
  </fieldset>;
}
