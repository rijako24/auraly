"use client";

import { Checkbox } from "@/components/ui/checkbox";
import { useId, useState } from "react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs";
import { useUserAccessRoleOptions } from "@/hooks/use-roles";
import { useBusinessContextStore } from "@/stores/business-context-store";
import type { UserGrant } from "@/lib/party-user-role-selection";
import type { UserAccessRoleOption } from "@/services/api/users";

export function UserAccessEditor({ userId, original, value, onChange, canAdd, canRemove }: {
  userId: string;
  original: readonly UserGrant[];
  value: readonly UserGrant[];
  onChange: (value: UserGrant[]) => void;
  canAdd: boolean;
  canRemove: boolean;
}) {
  const { data, isLoading, isError, refetch } = useUserAccessRoleOptions(userId, canAdd || canRemove);
  const roles = data ?? [];
  const options = new Map(roles.map(role => [role.roleId, role]));
  const labels = roleLabels(roles);
  const names = new Map(original.map(grant => [grant.roleId, grant.roleName ?? "Rol asignado"]));
  for (const role of roles) if (role.isActive || names.has(role.roleId))
    names.set(role.roleId, labels.get(role.roleId) ?? role.name);
  const [chosen, setChosen] = useState("");
  const roleId = names.has(chosen) ? chosen : names.keys().next().value ?? "";
  const assigned = new Set(value.map(grant => grant.roleId));
  const global = value.some(grant => grant.roleId === roleId && grant.businessId === null);
  const hadGlobal = original.some(grant => grant.roleId === roleId && grant.businessId === null);
  const selected = new Set(value.filter(grant => grant.roleId === roleId).map(grant => grant.businessId));
  const previouslySelected = new Set(original.filter(grant => grant.roleId === roleId).map(grant => grant.businessId));
  const role = isError ? undefined : options.get(roleId);
  const assignAt = new Set(role?.assignAt);
  const removeAt = new Set(role?.removeAt);
  const canEdit = canAdd || canRemove;
  const roleUnavailable = canAdd && !!role?.isActive && assignAt.size === 0;

  function change(businessId: string | null, checked: boolean) {
    onChange(checked ? [...value, { roleId, businessId }]
      : value.filter(grant => grant.roleId !== roleId || grant.businessId !== businessId));
  }

  const catalogError = isError && canEdit && <div role="alert" className="flex flex-wrap items-center gap-2 text-sm">
    No se pudo consultar en qué sedes puedes cambiar los roles.
    <Button type="button" size="sm" variant="outline" onClick={() => void refetch()}>Reintentar</Button>
  </div>;
  const loading = isLoading && <p role="status" className="text-sm text-muted-foreground">Consultando acceso por sede…</p>;
  if (!names.size) return catalogError || loading || <p className="text-sm text-muted-foreground">Sin roles disponibles</p>;
  return <div className="space-y-3">
    {catalogError}
    {loading}
    <Tabs value={roleId} onValueChange={setChosen}>
      <TabsList aria-label="Roles para administrar sedes"
        className="h-auto max-h-48 w-full flex-wrap content-start justify-start gap-1.5 overflow-y-auto rounded-lg p-1.5">
        {[...names].map(([id, name]) => <TabsTrigger key={id} value={id}
          className="min-h-11 min-w-0 max-w-full touch-manipulation gap-2 whitespace-normal rounded-md border border-transparent px-2.5 text-left data-[state=active]:border-primary/65 data-[state=active]:font-semibold">
          <span className="min-w-0 [overflow-wrap:anywhere]">{name}</span>
          {assigned.has(id) && <Badge variant="outline" className="shrink-0 border-primary/15 bg-primary/10 text-primary">Asignado</Badge>}
        </TabsTrigger>)}
      </TabsList>
      <TabsContent value={roleId} className="mt-4 space-y-3">
        {hadGlobal && <label className="flex min-h-10 items-center gap-3 rounded-lg border px-3 py-2 text-sm">
          <Checkbox checked={global} disabled={!canEdit || (global && (!canRemove || !role?.canRemoveTenantWide))}
            onCheckedChange={checked => change(null, checked === true)} />
          Toda la empresa
        </label>}
        {roleUnavailable && <p className="text-sm text-muted-foreground">{role?.isPlatform
          ? "Para asignar este rol necesitas autorización para delegar permisos de plataforma."
          : "Tu cuenta no puede asignar este rol en las sedes disponibles."}</p>}
        <UserSiteCheckboxes title="Sedes con acceso para este rol" className="grid gap-2 sm:grid-cols-2"
          checked={id => global || selected.has(id)}
          disabled={id => {
            if (global || !canEdit) return true;
            const alreadyAssigned = previouslySelected.has(id);
            if (selected.has(id) !== alreadyAssigned) return false;
            return alreadyAssigned ? !canRemove || !removeAt.has(id) : !canAdd || !assignAt.has(id);
          }}
          reason={id => canEdit && role && !global && selected.has(id) === previouslySelected.has(id) &&
            (selected.has(id) ? canRemove && !removeAt.has(id) : canAdd && !assignAt.has(id))
            ? "Sin autorización en esta sede" : undefined}
          onChange={change} />
      </TabsContent>
    </Tabs>
  </div>;
}

export function UserAccessFields({ roles, roleIds, siteIds, onRolesChange, onSitesChange, error }: {
  roles: readonly UserAccessRoleOption[];
  roleIds: ReadonlySet<string>;
  siteIds: ReadonlySet<string>;
  onRolesChange: (ids: Set<string>) => void;
  onSitesChange: (ids: Set<string>) => void;
  error?: string;
}) {
  const activeRoles = roles.filter(role => role.isActive);
  const labels = roleLabels(activeRoles);
  const selectedRoles = activeRoles.filter(role => roleIds.has(role.roleId));

  function change(current: ReadonlySet<string>, id: string, checked: boolean) {
    const next = new Set(current);
    if (checked) next.add(id);
    else next.delete(id);
    return next;
  }

  return <div className="grid gap-5 sm:grid-cols-2">
    <fieldset className="min-w-0 space-y-2">
      <legend className="text-sm font-semibold">Roles de acceso</legend>
      {activeRoles.map(role => {
        const unavailable = !role.createAt.length || [...siteIds].some(id => !role.createAt.includes(id));
        return <label key={role.roleId} className="flex min-h-10 items-center gap-3 rounded-lg border px-3 py-2">
          <Checkbox checked={roleIds.has(role.roleId)} disabled={unavailable && !roleIds.has(role.roleId)}
            onCheckedChange={checked => onRolesChange(change(roleIds, role.roleId, checked === true))} />
          <span className="min-w-0 break-words text-sm">{labels.get(role.roleId)}
            {unavailable && <span className="block text-xs text-muted-foreground">{role.isPlatform && !role.createAt.length
              ? "Requiere autorización de plataforma" : "Sin autorización para esta selección"}</span>}
          </span>
        </label>;
      })}
      {!activeRoles.length && <p className="text-sm text-muted-foreground">No hay roles activos disponibles.</p>}
    </fieldset>
    <UserSiteCheckboxes title="Sedes con acceso" className="min-w-0 space-y-2" checked={id => siteIds.has(id)}
      disabled={id => !siteIds.has(id) && selectedRoles.some(role => !role.createAt.includes(id))}
      onChange={(id, checked) => onSitesChange(change(siteIds, id, checked))} />
    {error && <p role="alert" className="text-sm text-destructive sm:col-span-2">{error}</p>}
  </div>;
}

export function canCreateSelectedAccess(roles: readonly UserAccessRoleOption[], roleIds: ReadonlySet<string>, siteIds: ReadonlySet<string>) {
  const options = new Map(roles.map(role => [role.roleId, role]));
  return [...roleIds].every(id => {
    const role = options.get(id);
    return role?.isActive && [...siteIds].every(site => role.createAt.includes(site));
  });
}

function roleLabels(roles: readonly UserAccessRoleOption[]) {
  const bases = roles.map(role => ({ role, label: role.isPlatform ? `${role.name} · Plataforma` : role.name }));
  const counts = new Map<string, number>();
  for (const { label } of bases) counts.set(label, (counts.get(label) ?? 0) + 1);
  return new Map(bases.map(({ role, label }) => [role.roleId,
    counts.get(label) === 1 ? label : `${label} · ${role.description?.trim() || role.roleId.slice(-8)}`]));
}

function UserSiteCheckboxes({ title, className, checked, disabled, reason, onChange }: {
  title: string;
  className: string;
  checked: (id: string) => boolean;
  disabled?: (id: string) => boolean;
  reason?: (id: string) => string | undefined;
  onChange: (id: string, checked: boolean) => void;
}) {
  const businesses = useBusinessContextStore(state => state.businesses);
  const descriptionId = useId();
  return <fieldset className={className}>
    <legend className="mb-2 text-sm font-semibold">{title}</legend>
    {businesses.map(({ businessId, name }) => {
      const disabledReason = reason?.(businessId);
      const id = `${descriptionId}-${businessId}`;
      return <label key={businessId}
        className="flex min-h-11 touch-manipulation items-center gap-3 rounded-lg border px-3 py-2 text-sm">
      <Checkbox aria-label={name} aria-describedby={disabledReason ? id : undefined}
        checked={checked(businessId)} disabled={disabled?.(businessId)}
        onCheckedChange={next => onChange(businessId, next === true)} />
      <span className="min-w-0 break-words">{name}
        {disabledReason && <span id={id} className="block text-xs text-muted-foreground">{disabledReason}</span>}
      </span>
    </label>;
    })}
    {!businesses.length && <p className="text-sm text-muted-foreground">No hay sedes autorizadas.</p>}
  </fieldset>;
}
