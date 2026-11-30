import assert from "node:assert/strict";
import test from "node:test";
import {
  configuredPasswordMask,
  userRoleAssignments,
  userRoleChanges,
  snapshotSaveHandlers,
} from "./party-user-role-selection";

const assignment = (roleId: string, businessId: string | null) => ({
  roleId,
  roleName: roleId,
  businessId,
  assignedAt: "2026-08-25T00:00:00Z",
});

test("calcula solo los cambios explícitos y conserva el resto de las sedes", () => {
  const changes = userRoleChanges(
    [assignment("global", null), assignment("local", "ABC-123"), assignment("other", "DEF-456")],
    [assignment("local", "abc-123"), assignment("other", "DEF-456"), assignment("global", "abc-123")],
  );
  assert.deepEqual(changes, {
    add: [{ roleId: "global", businessId: "abc-123" }],
    remove: [{ roleId: "global", businessId: null }],
  });
});

test("el alta asigna los roles solo a las sedes marcadas", () => {
  const roles = new Set(["vendedor"]);
  assert.deepEqual(userRoleAssignments(roles, new Set()), []);
  assert.deepEqual(userRoleAssignments(roles, new Set(["centro", "norte"])), [
    { roleId: "vendedor", businessId: "centro" }, { roleId: "vendedor", businessId: "norte" },
  ]);
});

test("la contraseña configurada se representa con una máscara, no con su valor", () => {
  assert.equal(configuredPasswordMask, "••••••••••");
});

test("el guardado conserva los handlers aunque una recarga desmonte los paneles", async () => {
  let saved = false;
  const handlers = new Map([["user", async () => { saved = true; }]]);
  const snapshot = snapshotSaveHandlers(handlers);
  handlers.clear();
  await Promise.all(snapshot.map((handler) => handler()));
  assert.equal(saved, true);
});
