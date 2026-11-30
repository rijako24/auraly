export const configuredPasswordMask = "••••••••••";

export type UserGrant = { roleId: string; businessId: string | null; roleName?: string };

export function userRoleAssignments(roleIds: ReadonlySet<string>, siteIds: ReadonlySet<string>) {
  return [...siteIds].flatMap(businessId => [...roleIds].map(roleId => ({ roleId, businessId })));
}

export function userRoleChanges(before: readonly UserGrant[], after: readonly UserGrant[]) {
  const key = (grant: UserGrant) => `${grant.roleId.toLowerCase()}:${grant.businessId?.toLowerCase() ?? ""}`;
  const existing = new Set(before.map(key));
  const wanted = new Set(after.map(key));
  const toRequest = ({ roleId, businessId }: UserGrant) => ({ roleId, businessId });
  return {
    add: after.filter(grant => !existing.has(key(grant))).map(toRequest),
    remove: before.filter(grant => !wanted.has(key(grant))).map(toRequest),
  };
}

export type PartyRoleSaveHandler = { save: () => Promise<void>; validate?: () => void };

export function snapshotSaveHandlers<T>(handlers: ReadonlyMap<string, T>) {
  return [...handlers.values()];
}
