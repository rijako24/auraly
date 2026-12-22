import assert from "node:assert/strict";
import test from "node:test";
import { authorizedNavigationGroups, authorizedNavigationItems } from "./sidebar-nav-config";

test("closure inbox is visible to cash reviewers and dispatch receivers, never to a driver alone", () => {
  for (const permission of ["work-sessions.differences.read", "dispatches.settle"])
    assert.equal(authorizedNavigationItems([permission]).some(item => item.href === "/dashboard/cash-differences"), true);
  assert.equal(authorizedNavigationItems(["dispatches.delivery.execute"]).some(item => item.href === "/dashboard/cash-differences"), false);
});

test("login permissions are the single visibility source for every navigation surface", () => {
  const items = authorizedNavigationItems(["catalog.read"]);

  assert.deepEqual(items.map((item) => item.name), ["Productos"]);
  assert.equal(items.some((item) => item.href === "/dashboard/settings/fiscal"), false);
  assert.deepEqual(
    authorizedNavigationGroups(["catalog.read"]),
    [{ label: "Catálogo", items }],
  );
});

test("the fiscal workspace is exposed as DIAN only with its backend permission", () => {
  assert.deepEqual(
    authorizedNavigationItems(["fiscal.configuration.read"])
      .map(({ name, href }) => ({ name, href })),
    [{ name: "DIAN", href: "/dashboard/settings/fiscal" }],
  );
});

test("purchase credit notes follow sales debit notes in Finance", () => {
  const groups = authorizedNavigationGroups(["sales.debit-notes.read", "purchasing.purchase-returns.read"]);
  assert.deepEqual(groups.find(group => group.label === "Finanzas")?.items.map(item => item.name),
    ["Notas débito de venta", "Notas crédito de compra"]);
});

test("reservations and calendar belong to attention and growth and remain opt-in", () => {
  assert.deepEqual(
    authorizedNavigationGroups(["reservations.read"])
      .map((group) => ({
        label: group.label,
        items: group.items.map((item) => item.name),
      })),
    [{
      label: "Atención y crecimiento",
      items: ["Reservaciones", "Calendario"],
    }],
  );

  assert.equal(
    authorizedNavigationItems([])
      .some((item) => item.name === "Reservaciones" || item.name === "Calendario"),
    false,
  );
});

test("cashier inventory availability does not expose the inventory workspace", () => {
  const cashierPermissions = [
    "sales.create",
    "sales.reprint",
    "pos.customer.create",
    "orders.read",
    "work-sessions.read",
    "work-sessions.cash.manage",
    "work-sessions.cash.drawer.open",
    "pos.inventory.availability.read",
  ];

  assert.deepEqual(
    authorizedNavigationItems(cashierPermissions).map((item) => item.name),
    ["Punto de venta", "Facturas", "Pedidos"],
  );
});

test("waiter attention opens POS without revealing cashier workspaces", () => {
  assert.deepEqual(
    authorizedNavigationItems(["restaurant.attend"]).map((item) => item.name),
    ["Punto de venta", "Restaurante y Bar"],
  );
  assert.deepEqual(
    authorizedNavigationGroups(["restaurant.attend"]).map((group) => group.label),
    ["Comercial", "Restaurante y Bar"],
  );
});

test("kitchen access opens the restaurant module without opening POS", () => {
  assert.deepEqual(
    authorizedNavigationItems(["restaurant.commands.read"]).map((item) => item.name),
    ["Restaurante y Bar", "Comandas"],
  );
});

test("orders and personal routes are independent navigation capabilities", () => {
  assert.deepEqual(
    authorizedNavigationItems(["orders.read"]).map((item) => item.name),
    ["Pedidos"],
  );
  assert.deepEqual(
    authorizedNavigationItems(["routes.read"]).map((item) => item.name),
    ["Mis rutas"],
  );
  assert.deepEqual(
    authorizedNavigationItems(["routes.read", "routes.read-all"]).map((item) => item.name),
    ["Mis rutas", "Rutas comerciales"],
  );
});

test("company navigation opens the own profile or platform administration according to permissions", () => {
  assert.deepEqual(
    authorizedNavigationItems(["tenant.profile.read"]).map(({ name, href }) => ({ name, href })),
    [{ name: "Empresa", href: "/dashboard/company" }],
  );
  assert.deepEqual(
    authorizedNavigationItems(["tenants.read"]).map(({ name, href }) => ({ name, href })),
    [{ name: "Empresa", href: "/dashboard/tenants" }],
  );
});

test("platform users see one company entry even with own-profile permissions", () => {
  const permissions = ["tenant.profile.read", "tenant.profile.update", "tenants.read"];
  const items = authorizedNavigationItems(permissions);
  assert.deepEqual(
    items.map(({ name, href }) => ({ name, href })),
    [{ name: "Empresa", href: "/dashboard/tenants" }],
  );
  assert.deepEqual(authorizedNavigationGroups(permissions), [
    { label: "Administración", items },
  ]);
});

test("company navigation disappears without read access and restores the own profile after platform access is removed", () => {
  assert.deepEqual(authorizedNavigationItems(["tenant.profile.update", "tenants.update"]), []);
  assert.deepEqual(authorizedNavigationGroups([]), []);
  const permissions = ["tenant.profile.read", "tenants.read"];
  assert.equal(authorizedNavigationItems(permissions).length, 1);
  assert.deepEqual(
    authorizedNavigationGroups(permissions.filter(permission => permission !== "tenants.read"))
      .flatMap(group => group.items.map(({ name, href }) => ({ name, href }))),
    [{ name: "Empresa", href: "/dashboard/company" }],
  );
});
