import { expect, test, type Page, type Route } from "@playwright/test";
import { buildRestaurantStaffOrderPath, compactRestaurantMenuCode } from "../src/lib/restaurant-links";

const tenantId = "11111111-1111-1111-1111-111111111111";
const businessId = "22222222-2222-2222-2222-222222222222";
const userId = "33333333-3333-3333-3333-333333333333";
const productId = "44444444-4444-4444-4444-444444444444";
const permissions = ["dashboard.read", "business_config.read", "businesses.update"];

test.use({ serviceWorkers: "block" });

const json = (route: Route, value: unknown, status = 200) => route.fulfill({
  status, contentType: "application/json", body: JSON.stringify(value),
});

async function setup(page: Page) {
  await page.context().addCookies([{ name: "auth_token", value: "restaurant-master-test",
    url: test.info().project.use.baseURL!, httpOnly: true, sameSite: "Lax" }]);
  const user = { userId, tenantId, tenantKey: "E2E", username: "restaurant-test",
    email: "restaurant@test.local", firstName: "Prueba", lastName: "Restaurante",
    roles: ["Administrador"], permissions };
  await page.addInitScript(({ user, tenantId, businessId }) => {
    localStorage.setItem("selected_tenant_id", tenantId);
    localStorage.setItem("selected_business_id", businessId);
    localStorage.setItem("theme", "light");
    localStorage.setItem("auth-state", JSON.stringify({ state: {
      isAuthenticated: true, user }, version: 0 }));
  }, { user, tenantId, businessId });
  const rooms: Array<Record<string, unknown>> = [];
  const tables: Array<Record<string, unknown>> = [];
  const stations: Array<Record<string, unknown>> = [];
  let productRoute: Record<string, unknown> | null = null;
  let roomReads = 0;
  let tableReads = 0;
  let stationReads = 0;
  let configurationReads = 0;
  const stationWrites: string[] = [];
  const configurations = new Map<string, Record<string, unknown>>();
  await page.route("**/api/**", (route) => {
    const path = new URL(route.request().url()).pathname;
    const method = route.request().method();
    if (path.endsWith("/auth/me")) return json(route, user);
    if (path.endsWith("/reference-options/restaurant-station-kind")) return json(route, [{ id: "preparation", code: "Preparation", label: "Preparación" }, { id: "pickup", code: "Pickup", label: "Retiro" }]);
    if (path.endsWith("/reference-options/restaurant-command-mode")) return json(route, [{ id: "virtual", code: "Virtual", label: "Solo pantalla" }, { id: "both", code: "Both", label: "Pantalla e impresora" }, { id: "physical", code: "Physical", label: "Solo impresora" }]);
    if (path.endsWith("/execution-context/tenants")) return json(route, [{ tenantId, name: "Empresa de prueba" }]);
    if (path.endsWith("/execution-context/businesses")) return json(route, [{ tenantId, businessId, name: "Restaurante prueba", pointOfSaleMode: "RestaurantBar" }]);
    if (path.endsWith("/execution-context/access")) return json(route, { tenantId, businessId, roles: user.roles, permissions });
    if (path.endsWith(`/businesses/${businessId}`))
      return json(route, { businessId, tenantId, name: "Restaurante prueba",
        pointOfSaleMode: "RestaurantBar" });
    if (path.endsWith("/commerce/v1/restaurant/rooms")) {
      if (method === "POST") {
        const request = route.request().postDataJSON();
        const room = { ...request, isActive: true, rowVersion: "AAAAAAAAAAA=" };
        rooms.push(room);
        return json(route, room, 201);
      }
      roomReads++;
      return json(route, { items: rooms, page: 1, pageSize: 100, totalCount: rooms.length });
    }
    if (path.endsWith("/commerce/v1/restaurant/tables")) {
      if (method === "POST") {
        const request = route.request().postDataJSON();
        const table = { ...request, isActive: true, rowVersion: "AAAAAAAAAAA=" };
        tables.push(table);
        return json(route, table, 201);
      }
      tableReads++;
      return json(route, { items: tables, page: 1, pageSize: 100, totalCount: tables.length });
    }
    if (path.endsWith("/commerce/v1/restaurant/stations")) {
      if (method === "POST") {
        stationWrites.push("create");
        const station = { ...route.request().postDataJSON(), isActive: true,
          rowVersion: "AAAAAAAAAAA=" };
        stations.push(station);
        return json(route, station, 201);
      }
      stationReads++;
      return json(route, { items: stations, page: 1, pageSize: 100,
        totalCount: stations.length });
    }
    if (/\/restaurant\/stations\/[^/]+\/command-configuration$/.test(path)) {
      const stationId = path.split("/").at(-2)!;
      const station = stations.find(item => item.stationId === stationId)!;
      const value = configurations.get(stationId) ?? { stationId, name: station.name, mode: "Virtual", printerDeviceId: null, printerProfileKey: null, rowVersion: "command-v1" };
      if (method === "PUT") {
        expect(station.isActive).toBe(true);
        stationWrites.push("command");
        const saved = { ...value, ...route.request().postDataJSON(), rowVersion: "command-v2" };
        configurations.set(stationId, saved);
        return json(route, saved);
      }
      configurationReads++;
      return json(route, value);
    }
    if (/\/restaurant\/stations\/[^/]+$/.test(path) && method === "PUT") {
      stationWrites.push("update");
      const station = stations.find(item => item.stationId === path.split("/").at(-1))!;
      Object.assign(station, route.request().postDataJSON(), { rowVersion: "station-v2" });
      return json(route, station);
    }
    if (path.endsWith(`/businesses/${businessId}/products`)) return json(route, {
      items: [{ productId, businessId, name: "Hamburguesa", productCode: "HAM-01", isActive: true }],
      page: 1, pageSize: 20, totalCount: 1, totalPages: 1,
    });
    if (path.endsWith("/commerce/v1/restaurant/digital-menu") && method === "GET")
      return route.fulfill({ status: 204 });
    if (path.endsWith("/commerce/v1/restaurant/digital-menu/preview"))
      return json(route, { title: "Restaurante prueba", introduction: null,
        categories: [{ categoryId: "55555555-5555-5555-5555-555555555555",
          name: "Hamburguesas", productCount: 1 }] });
    if (path.endsWith("/commerce/v1/restaurant/digital-menu/preview/products"))
      return json(route, { items: [{ productId, name: "Hamburguesa",
        description: "Pan artesanal", price: 25000, currencyCode: "COP",
        imageUrl: null }], hasMore: false });
    if (path.endsWith("/commerce/v1/restaurant/product-routes")) return json(route, {
      items: productRoute ? [productRoute] : [], page: 1, pageSize: 25,
      totalCount: productRoute ? 1 : 0,
    });
    if (path.endsWith(`/commerce/v1/restaurant/product-routes/${productId}`)) {
      if (method === "PUT") {
        productRoute = { productId, ...route.request().postDataJSON(),
          productName: "Hamburguesa", productCode: "HAM-01", rowVersion: "AAAAAAAAAAE=" };
        return json(route, productRoute);
      }
      if (method === "DELETE") {
        const deleted = productRoute;
        productRoute = null;
        return json(route, deleted);
      }
      return json(route, productRoute);
    }
    if (path.includes("/commerce/v1/restaurant/tables/") && method === "PUT") {
      const request = route.request().postDataJSON();
      const table = tables.find((item) => item.tableId === path.split("/").at(-1));
      Object.assign(table!, request, { rowVersion: "AAAAAAAAAAE=" });
      return json(route, table);
    }
    return json(route, []);
  });
  return { rooms, tables, stations, route: () => productRoute,
    stationWrites, reads: () => ({ roomReads, tableReads, stationReads, configurationReads }) };
}

test("crea y edita estación y comanda sin pedir código y actualiza solo la página cuyo orden cambió", async ({ page }) => {
  const data = await setup(page);
  await page.goto("/dashboard/settings/restaurant#estaciones");
  await page.getByRole("button", { name: "Nueva estación", exact: true }).click();
  const dialog = page.getByRole("dialog", { name: "Nueva estación", exact: true });
  await expect(dialog.getByLabel("Código", { exact: true })).toHaveCount(0);
  await dialog.getByLabel("Nombre", { exact: true }).fill("Barra unificada");
  await expect(dialog.getByLabel("Nombre de la comanda")).toHaveValue("Barra unificada");
  await dialog.getByLabel("Meta (min)").fill("1");
  await dialog.getByRole("button", { name: "Guardar estación", exact: true }).click();
  await expect(dialog).toBeHidden();
  await expect(page.getByRole("button", { name: "Editar estación Barra unificada", exact: true })).toBeVisible();
  expect(data.stations).toHaveLength(1);
  expect(data.stations[0].code).toBe(String(data.stations[0].stationId).replaceAll("-", ""));
  expect(data.stationWrites).toEqual(["create"]);
  expect(data.reads().configurationReads).toBe(0);
  await page.getByRole("button", { name: "Editar estación Barra unificada", exact: true }).click();
  const editor = page.getByRole("dialog", { name: "Editar estación Barra unificada", exact: true });
  await editor.getByLabel("Nombre", { exact: true }).fill("Barra principal");
  await editor.getByLabel("Nombre de la comanda").fill("Pedidos de barra");
  await editor.getByRole("button", { name: "Guardar estación", exact: true }).click();
  await expect(editor).toBeHidden();
  await expect(page.getByRole("button", { name: "Editar estación Barra principal", exact: true })).toBeVisible();
  expect(data.stationWrites).toEqual(["create", "update", "command"]);
  expect(data.reads()).toMatchObject({ stationReads: 3, configurationReads: 1 });
});

test("un error al crear estación conserva los datos y muestra el motivo concreto", async ({ page }) => {
  const data = await setup(page);
  await page.route("**/api/commerce/v1/restaurant/stations", route => route.request().method() === "POST"
    ? json(route, { detail: "La sede no está disponible para crear estaciones." }, 400)
    : route.fallback());
  await page.goto("/dashboard/settings/restaurant#estaciones");
  await page.getByRole("button", { name: "Nueva estación", exact: true }).click();
  const dialog = page.getByRole("dialog", { name: "Nueva estación", exact: true });
  await dialog.getByLabel("Nombre", { exact: true }).fill("COCINA2");
  await dialog.getByRole("button", { name: "Guardar estación", exact: true }).click();
  await expect(dialog.getByRole("alert")).toContainText("La sede no está disponible para crear estaciones.");
  await expect(dialog.getByLabel("Nombre", { exact: true })).toHaveValue("COCINA2");
  expect(data.stations).toHaveLength(0);
});

test("guarda la comanda antes de desactivar la estación y permite reactivarla en el mismo editor", async ({ page }) => {
  const data = await setup(page);
  const stationId = "66666666-6666-6666-6666-666666666666";
  data.stations.push({ stationId, businessId, code: "COCINA", name: "Cocina", sortOrder: 0,
    kind: "Preparation", targetMinutes: null, isActive: true, rowVersion: "station-v1" });
  await page.goto("/dashboard/settings/restaurant#estaciones");
  await page.getByRole("button", { name: "Editar estación Cocina", exact: true }).click();
  const dialog = page.getByRole("dialog");
  await dialog.getByLabel("Nombre de la comanda").fill("Comanda renovada");
  await dialog.getByRole("switch", { name: "Estación activa", exact: true }).click();
  await dialog.getByRole("button", { name: "Guardar estación", exact: true }).click();
  await expect(dialog).toBeHidden();
  expect(data.stationWrites).toEqual(["command", "update"]);
  expect(data.stations[0].isActive).toBe(false);
  await page.getByRole("button", { name: "Editar estación Cocina", exact: true }).click();
  await expect(dialog.getByLabel("Nombre de la comanda")).toBeDisabled();
  await dialog.getByRole("switch", { name: "Estación activa", exact: true }).click();
  await dialog.getByLabel("Nombre de la comanda").fill("Comanda activa");
  await dialog.getByRole("button", { name: "Guardar estación", exact: true }).click();
  await expect(dialog).toBeHidden();
  expect(data.stationWrites).toEqual(["command", "update", "update", "command"]);
  expect(data.stations[0].isActive).toBe(true);
  expect(data.reads()).toMatchObject({ stationReads: 1, configurationReads: 1 });
});

test("crea salón y mesa, edita sin perder el formulario y funciona en claro/oscuro", async ({ page }) => {
  const data = await setup(page);
  await page.goto("/dashboard/settings/restaurant");
  await expect(page.getByRole("heading", { name: "Salones, mesas y estaciones" })).toBeVisible();
  await page.getByRole("button", { name: "Nuevo salón" }).click();
  await page.getByLabel("Nombre", { exact: true }).fill("Terraza");
  await page.getByRole("button", { name: "Crear salón" }).click();
  await expect(page.getByText("Terraza", { exact: true }).first()).toBeVisible();
  await page.getByRole("button", { name: "Nueva mesa" }).click();
  await page.getByLabel("Número o código").fill("T-01");
  await page.getByLabel("Nombre opcional").fill("Junto a la ventana");
  await page.getByLabel("Capacidad").fill("4");
  await page.getByRole("dialog").getByRole("combobox").click();
  await page.getByRole("option", { name: "Terraza" }).click();
  await page.getByRole("button", { name: "Crear mesa" }).click();
  await expect(page.getByRole("heading", { name: "T-01" })).toBeVisible();
  await page.getByRole("button", { name: "Editar mesa" }).click();
  await page.getByLabel("Capacidad").fill("6");
  await page.getByRole("button", { name: "Guardar mesa" }).click();
  await expect(page.getByText("6 personas")).toBeVisible();
  expect(data.rooms).toHaveLength(1);
  expect(data.tables).toHaveLength(1);
  expect(data.tables[0].capacity).toBe(6);
  await page.getByRole("button", { name: "Nueva estación" }).click();
  await expect(page.getByLabel("Código", { exact: true })).toHaveCount(0);
  await page.getByLabel("Nombre", { exact: true }).fill("Cocina principal");
  await page.getByRole("button", { name: "Guardar estación" }).click();
  await expect(page.getByText("Cocina principal")).toBeVisible();
  expect(data.stations).toHaveLength(1);
  const routing = page.getByRole("region", { name: "Destinos de productos" });
  await routing.getByLabel("Buscar y agregar producto").fill("Hamburguesa");
  await routing.getByRole("option", { name: /Hamburguesa/ }).click();
  const destination = page.getByRole("dialog", { name: "Destino de Hamburguesa" });
  await destination.getByRole("combobox").click();
  await page.getByRole("option", { name: /Cocina principal/ }).click();
  await destination.getByRole("button", { name: "Agregar a la lista" }).click();
  await expect(routing.getByText("Hamburguesa", { exact: true })).toBeVisible();
  await expect(routing.getByText("Cocina principal", { exact: true })).toBeVisible();
  await expect(routing.getByLabel("Buscar y agregar producto")).toBeFocused();
  expect(data.route()?.stationId).toBe(data.stations[0].stationId);
  expect(data.reads()).toEqual({ roomReads: 1, tableReads: 1, stationReads: 2, configurationReads: 0 });
  await page.screenshot({ path: "../tmp/restaurant-master-light.png", fullPage: true });
  await page.evaluate(() => document.documentElement.classList.add("dark"));
  await page.screenshot({ path: "../tmp/restaurant-master-dark.png", fullPage: true });
  await page.setViewportSize({ width: 390, height: 844 });
  await page.screenshot({ path: "../tmp/restaurant-master-mobile.png", fullPage: true });
  await routing.getByRole("button", { name: "Editar destino de Hamburguesa" }).click();
  await destination.getByLabel("Nombre corto en comanda").fill("Burger");
  await destination.getByRole("button", { name: "Guardar cambios" }).click();
  await expect(routing.getByText(/En comanda: Burger/)).toBeVisible();
  await routing.getByRole("button", { name: "Eliminar destino de Hamburguesa" }).click();
  await page.getByRole("dialog", { name: "Eliminar destino" })
    .getByRole("button", { name: "Eliminar destino" }).click();
  await expect(routing.getByText("Aún no hay productos asignados.", { exact: false })).toBeVisible();
});

test("agrega una mesa existente y permite mover sus sillas y agregar muebles", async ({ page }) => {
  const data = await setup(page);
  const roomId = "66666666-6666-6666-6666-666666666666";
  const tableId = "77777777-7777-7777-7777-777777777777";
  data.rooms.push({ roomId, businessId, name: "Salón principal", sortOrder: 0,
    isActive: true, rowVersion: "AAAAAAAAAAA=" });
  data.tables.push({ tableId, businessId, roomId, code: "M-01", name: null,
    capacity: 4, isActive: true, rowVersion: "AAAAAAAAAAA=" });
  let objects: Array<Record<string, unknown>> = [];
  await page.route(`**/api/commerce/v1/restaurant/rooms/${roomId}/floorplan**`, (route) => {
    if (route.request().method() === "PUT") {
      objects = route.request().postDataJSON().objects;
      return json(route, { roomId, roomName: "Salón principal", rowVersion: "AAAAAAAAAAE=",
        hasCustomLayout: true, hasUnpublishedChanges: true, objects, tables: data.tables });
    }
    return json(route, { roomId, roomName: "Salón principal", rowVersion: "AAAAAAAAAAA=",
      hasCustomLayout: false, hasUnpublishedChanges: false, objects, tables: data.tables });
  });
  await page.goto("/dashboard/restaurant/floorplan");
  await expect(page.getByRole("heading", { name: "Diseña tu restaurante" })).toBeVisible();
  await expect(page.getByText("Agregar al plano", { exact: true })).toHaveCount(0);
  await page.getByRole("combobox", { name: "Elegir mesa creada para agregar al plano" }).click();
  await page.getByRole("option", { name: "Mesa M-01" }).click();
  await page.getByRole("button", { name: "Mesa M-01" }).click();
  await page.getByRole("button", { name: "Mover las 4 sillas actuales" }).click();
  await expect(page.locator('[data-floor-kind="Chair"]')).toHaveCount(4);
  const chair = page.locator('[data-floor-kind="Chair"]').first();
  const initialLeft = await chair.evaluate((element) => element.style.left);
  const box = await chair.boundingBox();
  expect(box).not.toBeNull();
  await page.mouse.move(box!.x + box!.width / 2, box!.y + box!.height / 2);
  await page.mouse.down();
  await page.mouse.move(box!.x + box!.width / 2 + 80, box!.y + box!.height / 2 + 30);
  await page.mouse.up();
  await expect.poll(() => chair.evaluate((element) => element.style.left)).not.toBe(initialLeft);
  await page.getByRole("button", { name: "Mueble", exact: true }).click();
  await expect(page.locator('[data-floor-kind="Bench"]')).toHaveCount(1);
  await page.getByRole("button", { name: "Guardar plano" }).click();
  await expect.poll(() => objects.length).toBe(6);
  expect(objects.filter((item) => item.kind === "Chair")).toHaveLength(4);
  expect(objects.filter((item) => item.kind === "Bench")).toHaveLength(1);
});

test("el menú digital sin configurar abre su formulario inicial", async ({ page }) => {
  await setup(page);
  await page.goto("/dashboard/restaurant/menu");
  await expect(page.getByRole("heading", { name: "Presentación" })).toBeVisible();
  await expect(page.getByLabel("Nombre del menú")).toHaveValue("Mi restaurante");
  await expect(page.getByText("No pudimos cargar el menú.")).toHaveCount(0);
  await page.getByLabel("Nombre del menú").fill("La Casona");
  await page.getByRole("button", { name: "Vista previa" }).click();
  const preview = page.getByRole("dialog", { name: "Vista previa del menú" });
  await expect(preview.getByRole("heading", { name: "La Casona" })).toBeVisible();
  await expect(preview.getByText("Hamburguesa", { exact: true }).first()).toBeVisible();
  await preview.getByRole("button", { name: "Vista de computador" }).click();
  await expect(preview.getByText(/25\.000/).first()).toBeVisible();
});

test("el menú registra un solo pedido aunque se pierda la respuesta y abre el WhatsApp de la sede", async ({ page }, info) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await page.addInitScript(() => {
    window.open = (url) => {
      const attributes = document.documentElement.dataset;
      attributes.whatsappOpened = String(url);
      attributes.confirmationAtPopup = document.querySelector('[role="dialog"] h2')?.textContent ?? "";
      attributes.whatsappAttempts = String(Number(attributes.whatsappAttempts ?? 0) + 1);
      return null;
    };
  });
  const code = "a".repeat(32);
  const orderId = "55555555-5555-5555-5555-555555555555";
  const unitPrice = 25000.45;
  const quantity = 1.375;
  const total = 34375.62;
  const productName = "Hamburguesa de la casa";
  const productDescription = "Carne a la parrilla, queso madurado y pan artesanal.";
  const coverUrl = "/demo/restaurant/alitas-bbq.png";
  const productImageUrl = "/demo/restaurant/hamburguesa.png";
  const logoUrl = "/test-casona-logo.svg";
  const groupId = "66666666-6666-6666-6666-666666666666";
  const extraId = "77777777-7777-7777-7777-777777777777";
  const extraPrice = 3500.25;
  const submissions: unknown[] = [];
  let productReads = 0;
  await page.route(`**${logoUrl}`, route => route.fulfill({ contentType: "image/svg+xml", body:
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><rect width="64" height="64" rx="11" fill="#26392c"/><rect x="6" y="6" width="52" height="52" rx="8" fill="none" stroke="#cebc8f"/><text x="32" y="43" text-anchor="middle" fill="#f0dfab" font-family="Georgia,serif" font-size="34">C</text></svg>' }));
  let releaseMenu!: () => void;
  const menuMayLoad = new Promise<void>(resolve => { releaseMenu = resolve; });
  await page.route(`**/api/public/v1/restaurant-menus/${code}**`, async route => {
    const path = new URL(route.request().url()).pathname;
    if (path.endsWith("/products")) {
      productReads++;
      return json(route, { items: [{ productId, name: productName, description: productDescription,
        price: unitPrice, currencyCode: "COP", canOrder: true, allowsFractionalSale: true, imageUrl: productImageUrl,
        optionGroups: [{ groupId, name: "Acompañamientos", minimum: 0, maximum: 1,
          options: [{ productId: extraId, name: "Papas artesanales", referencePrice: extraPrice, currencyCode: "COP" }] }] }], hasMore: false });
    }
    if (path.endsWith("/orders/quote")) {
      const [line] = route.request().postDataJSON().lines;
      const lineTotal = Math.round(unitPrice * line.quantity * 100) / 100;
      const extra = line.options?.find((option: { productId: string; quantity?: number }) => option.productId === extraId);
      const extraQuantity = extra ? (extra.quantity ?? 1) * line.quantity : 0;
      const extraTotal = Math.round(extraPrice * extraQuantity * 100) / 100;
      return json(route, { version: (extra ? "B" : "A").repeat(64),
        total: lineTotal + extraTotal, currency: "COP",
        lines: [{ ...line, name: productName, unitPrice, lineTotal }, ...(extra ? [{ productId: extraId,
          name: "Papas artesanales", quantity: extraQuantity, unitPrice: extraPrice, lineTotal: extraTotal, parentLine: 1 }] : [])] });
    }
    if (path.endsWith("/orders")) {
      submissions.push(route.request().postDataJSON());
      if (submissions.length === 1) return route.abort();
      return json(route, { orderId, tenantId, businessId, whatsAppNumber: "+573005551940",
        orderNumber: "PED01-00000001", total, currency: "COP" });
    }
    await menuMayLoad;
    return json(route, { title: "La Casona", introduction: "Cocina a la parrilla", acceptPickupOrders: true, acceptDeliveryOrders: true,
      coverUrl, logoUrl,
      categories: [{ categoryId: productId, name: "Platos", productCount: 1 }] });
  });
  await page.goto(`/p/${compactRestaurantMenuCode(code)}`);
  try {
    const loading = page.getByRole("status").filter({ hasText: "Cargando" });
    const pageTurn = loading.locator('[aria-hidden="true"] span').last();
    await expect(loading).toBeVisible();
    await expect(loading.getByText("Cargando", { exact: true })).toHaveClass("sr-only");
    await expect(page.getByRole("main")).toHaveCSS("background-color", "rgb(255, 255, 255)");
    await expect(page.getByText("Iniciando Auraly")).toHaveCount(0);
    await expect(pageTurn).toHaveCSS("animation-iteration-count", "infinite");
    await page.screenshot({ path: info.outputPath("carga-menu-movil.png") });
    await page.emulateMedia({ reducedMotion: "reduce" });
    await expect(pageTurn).toHaveCSS("animation-name", "none");
  } finally {
    releaseMenu();
  }
  await expect(page.getByRole("status").filter({ hasText: "Cargando" })).toHaveCount(0);
  await expect(page.getByRole("img", { name: "Portada del restaurante" })).toHaveAttribute("src", coverUrl);
  const coverBounds = await page.getByRole("img", { name: "Portada del restaurante" }).boundingBox();
  expect(coverBounds?.x).toBe(0);
  expect(coverBounds?.width).toBe(390);
  await expect(page.getByRole("img", { name: "Logo de la empresa" })).toHaveAttribute("src", logoUrl);
  await expect(page.locator("header").getByText(productName)).toHaveCount(0);
  await expect.poll(() => page.locator("header img").evaluateAll(images =>
    images.every(image => (image as HTMLImageElement).naturalWidth > 0))).toBe(true);
  await page.screenshot({ path: info.outputPath("carta-con-portada-y-logo.png") });
  await page.getByRole("button", { name: `Ver ${productName}` }).click();
  const product = page.getByRole("dialog", { name: productName });
  await expect(product.getByRole("img", { name: `Foto de ${productName}` })).toHaveAttribute("src", productImageUrl);
  await expect(product.getByRole("img", { name: `Foto de ${productName}` })).toHaveCSS("object-fit", "cover");
  await expect(product.getByText(productDescription)).toBeVisible();
  await expect(product.getByText(/\$\s*3\.500,25 por unidad/)).toBeVisible();
  await page.screenshot({ path: info.outputPath("ficha-plato-movil.png"), animations: "disabled" });
  await product.getByRole("button", { name: "Agregar al pedido" }).click();
  await expect(page.getByRole("article").filter({ hasText: productName }).getByText("1 en tu pedido")).toBeVisible();
  await expect(page.getByRole("link", { name: "Hecho por Auraly" })).toHaveAttribute("href", "https://www.auralyapp.co/");
  await page.getByRole("button", { name: /Ver pedido/ }).click();
  const cart = page.getByRole("dialog", { name: "Tu pedido" });
  await expect(cart.getByRole("tab", { name: "Domicilio" })).toHaveAttribute("aria-selected", "true");
  await expect(cart.getByRole("textbox", { name: "Dirección de entrega" })).toBeVisible();
  const totalDisplay = cart.getByText("Total de productos", { exact: true }).locator("..");
  const optionEditor = cart.getByRole("button", { name: `Editar adicionales de ${productName}` });
  const addExtra = product.getByRole("button", { name: "Agregar una unidad de Papas artesanales" });
  const removeExtra = product.getByRole("button", { name: "Quitar una unidad de Papas artesanales" });
  await optionEditor.click();
  await expect(product.getByRole("img", { name: `Foto de ${productName}` })).toBeVisible();
  await expect(product.getByText(/\$\s*3\.500,25 por unidad/)).toBeVisible();
  await addExtra.click();
  await addExtra.click();
  await expect(product.getByRole("group", { name: "Cantidad de Papas artesanales por plato" }).getByRole("status")).toHaveText("2");
  await product.getByRole("button", { name: "Guardar adicionales" }).click();
  await expect(cart.getByText("2 × Papas artesanales")).toBeVisible();
  await expect(totalDisplay).toHaveText(/^Total de productos\s*\$\s*32\.001$/);
  const extras = cart.getByRole("list", { name: `Adicionales de ${productName}` });
  await expect(extras.getByText(/\$\s*7\.000,5/)).toBeVisible();
  await page.screenshot({ path: info.outputPath("pedido-adicional-valor-movil.png"), animations: "disabled" });
  await optionEditor.click();
  await removeExtra.click();
  await removeExtra.click();
  await product.getByRole("button", { name: "Guardar adicionales" }).click();
  await expect(cart.getByText("Papas artesanales", { exact: false })).toHaveCount(0);
  await expect(totalDisplay).toHaveText(/^Total de productos\s*\$\s*25\.000$/);
  expect(productReads).toBe(1);
  await cart.getByRole("tab", { name: "Domicilio" }).click();
  await expect(cart.getByRole("textbox", { name: "Dirección de entrega" })).toBeVisible();
  await cart.getByRole("tab", { name: "Recoger" }).click();
  await expect(cart.getByRole("textbox", { name: "Dirección de entrega" })).toHaveCount(0);
  await cart.getByRole("button", { name: "Cerrar ventana" }).click();
  await page.getByRole("button", { name: /Ver pedido/ }).click();
  await expect(cart.getByRole("tab", { name: "Recoger" })).toHaveAttribute("aria-selected", "true");
  await cart.getByRole("button", { name: `Aumentar ${productName}` }).click();
  await expect(cart.getByRole("spinbutton", { name: `Cantidad de ${productName}` })).toHaveValue("2");
  await cart.getByRole("button", { name: `Disminuir ${productName}` }).click();
  await cart.getByRole("spinbutton", { name: `Cantidad de ${productName}` }).fill(String(quantity));
  await cart.getByRole("textbox", { name: `Indicaciones para ${productName}` }).fill("Sin cebolla");
  await expect(cart.getByRole("button", { name: "Revisar total" })).toHaveCount(0);
  await expect(cart.getByRole("button", { name: `Eliminar ${productName}` })).toBeVisible();
  await expect(cart.getByText("34.375,62", { exact: false })).toBeVisible();
  await expect(totalDisplay).toHaveText(/^Total de productos\s*\$\s*34\.376$/);
  await cart.getByRole("tab", { name: "Domicilio" }).click();
  await cart.getByRole("textbox", { name: "Nombre" }).fill("Elena");
  await cart.getByRole("textbox", { name: "Teléfono" }).fill("3005551999");
  await cart.getByRole("textbox", { name: "Dirección de entrega" }).fill("Calle 10 # 4-20");
  await page.screenshot({ path: info.outputPath("pedido-menu-movil.png"), animations: "disabled" });
  await cart.getByRole("button", { name: "Registrar y abrir WhatsApp" }).click();
  await expect(cart.getByRole("alert")).toContainText("Reintenta");
  expect(await page.locator("html").getAttribute("data-whatsapp-attempts")).toBeNull();
  await cart.getByRole("button", { name: "Confirmar y abrir WhatsApp" }).click();
  const receipt = page.getByRole("dialog", { name: "Pedido registrado" });
  const whatsapp = receipt.getByRole("link", { name: "Abrir WhatsApp de la sede" });
  await expect(whatsapp).toBeVisible();
  await expect(page.locator("html")).toHaveAttribute("data-whatsapp-attempts", "1");
  await expect(page.locator("html")).toHaveAttribute("data-confirmation-at-popup", "Pedido registrado");
  await expect(page.locator("html")).toHaveAttribute("data-whatsapp-opened", (await whatsapp.getAttribute("href"))!);
  await expect(receipt.getByText(/Total de productos/)).toHaveText(/^Total de productos\s*\$\s*34\.376$/);
  const target = new URL((await whatsapp.getAttribute("href"))!);
  expect(target.hostname).toBe("wa.me");
  expect(target.pathname).toBe("/573005551940");
  const message = target.searchParams.get("text")!;
  const [greeting, spacer, ...details] = message.split("\n");
  expect(greeting).toMatch(/^Hola, hice el pedido https?:\/\/\S+$/);
  expect(spacer).toBe("");
  expect(details.slice(0, 4)).toEqual([
    "*Nombre* Elena", "*Teléfono* 3005551999", "*Entrega* Domicilio", "*Dirección* Calle 10 # 4-20",
  ]);
  expect(details[4]).toMatch(/^\*Total de productos\* \$\s*34\.376$/);
  const shareUrl = new URL(greeting.slice("Hola, hice el pedido ".length));
  expect(shareUrl.pathname).toMatch(/^\/p\/PED01-00000001\/[A-Za-z0-9_-]{64}$/);
  expect(shareUrl.search).toBe("");
  expect(submissions).toHaveLength(2);
  expect(submissions[0]).toMatchObject({ lines: [{ productId, quantity }] });
  expect(submissions[0]).toEqual(submissions[1]);

  const preview = await page.request.get(shareUrl.href, {
    maxRedirects: 0, headers: { "User-Agent": "WhatsApp/2.25" },
  });
  expect(preview.status()).toBe(200);
  const previewHtml = await preview.text();
  expect(previewHtml).toContain('<meta property="og:title" content="Pedido PED01-00000001">');
  expect(previewHtml).not.toMatch(/auraly|og:image|Elena|3005551999|Calle 10 # 4-20/i);
  const invalidShare = new URL(shareUrl);
  invalidShare.pathname = "/p/PED01-00000001/invalido";
  expect((await page.request.get(invalidShare.href)).status()).toBe(400);
  await page.goto(shareUrl.href);
  const detailPath = `/dashboard/orders?${new URLSearchParams({ orderId, tenantId, businessId })}`;
  await expect(page).toHaveURL(url => url.pathname === "/login" && url.searchParams.get("redirect") === detailPath);
});

test("los dos enlaces reutilizan la carta y solo pedidos pide sede y habilita el carrito", async ({ page }) => {
  const firstCode = "a".repeat(32);
  const secondCode = "b".repeat(32);
  const productReads: string[] = [];
  const menuReads: string[] = [];
  const coverUrl = "/demo/restaurant/alitas-bbq.png";
  const sites = [{ publicCode: firstCode, name: "Centro", address: "Calle 10 # 4-20" },
    { publicCode: secondCode, name: "Norte", address: "Avenida 19 # 90-10" }];
  await page.route("**/api/public/v1/restaurant-menus/**", route => {
    const url = new URL(route.request().url());
    const code = url.pathname.split("/")[5];
    if (url.pathname.endsWith("/orders/quote")) {
      return json(route, { version: "A".repeat(64), currency: "COP", total: 23000, lines: [] });
    }
    if (url.pathname.endsWith("/products")) {
      productReads.push(code);
      return json(route, { items: [{ productId, name: "Plato del Norte", price: 23000, currencyCode: "COP", imageUrl: null, canOrder: true }], hasMore: false });
    }
    menuReads.push(url.pathname + url.search);
    return json(route, { title: code === firstCode ? "Carta Centro" : "Carta Norte", coverUrl, acceptPickupOrders: true,
      sites: url.searchParams.has("includeSites") ? sites : null,
      categories: [{ categoryId: productId, name: "Platos", productCount: 1 }] });
  });
  await page.goto(`/p/${compactRestaurantMenuCode(firstCode)}`);
  const picker = page.getByRole("dialog", { name: "Elige una sede" });
  await expect(picker).toBeVisible();
  await expect(page.locator('main header img[alt="Portada del restaurante"]')).toHaveAttribute("src", coverUrl);
  await page.keyboard.press("Escape");
  await expect(picker).toBeVisible();
  await expect(picker.getByRole("button", { name: /Centro.*Calle 10/ })).toBeVisible();
  const second = picker.getByRole("link", { name: /Norte.*Avenida 19/ });
  await expect(second).toBeVisible();
  expect(productReads).toEqual([]);
  await second.click();
  await expect(page.getByRole("heading", { name: "Carta Norte" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Plato del Norte" })).toBeVisible();
  const add = page.getByRole("button", { name: "Agregar Plato del Norte al pedido" });
  await expect(add).toBeVisible();
  await add.click();
  await page.getByRole("button", { name: /Ver pedido/ }).click();
  const pickupCart = page.getByRole("dialog", { name: "Tu pedido" });
  await expect(pickupCart.getByText("Recogida en el local")).toBeVisible();
  await expect(pickupCart.getByRole("textbox", { name: "Dirección de entrega" })).toHaveCount(0);
  await pickupCart.getByRole("button", { name: "Cerrar ventana" }).click();
  expect(productReads).toEqual([secondCode]);
  const oldMenuPath = `/menu/${secondCode.toUpperCase()}`;
  const redirected = await page.request.get(`${oldMenuPath}?redirect=https://example.invalid`, { maxRedirects: 0 });
  expect(redirected.status()).toBe(307);
  expect(new URL(redirected.headers().location, redirected.url()).href)
    .toBe(new URL(`/m/${compactRestaurantMenuCode(secondCode)}`, redirected.url()).href);
  await page.goto(oldMenuPath);
  await expect(page).toHaveURL(new RegExp(`/m/${compactRestaurantMenuCode(secondCode)}$`));
  await expect(page.getByRole("heading", { name: "Plato del Norte" })).toBeVisible();
  await expect(picker).toHaveCount(0);
  await expect(add).toHaveCount(0);
  await page.getByRole("button", { name: "Ver Plato del Norte" }).click();
  await expect(page.getByRole("dialog", { name: "Plato del Norte" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Agregar al pedido" })).toHaveCount(0);
  expect(productReads).toEqual([secondCode, secondCode]);
  expect(menuReads).toEqual([
    `/api/public/v1/restaurant-menus/${firstCode}?includeSites=true`,
    `/api/public/v1/restaurant-menus/${secondCode}`,
    `/api/public/v1/restaurant-menus/${secondCode}`,
  ]);
});

test("Todos recorre la carta por scroll y busca en productos de cualquier página", async ({ page }) => {
  const publicCode = "c".repeat(32);
  const drinks = "77777777-7777-7777-7777-777777777777";
  const firstPage = Array.from({ length: 24 }, (_, index) => ({
    productId: `plato-${index + 1}`, name: `Plato ${index + 1}`, price: 10000, currencyCode: "COP",
  }));
  const lemonade = { productId: "limonada", name: "Limonada natural", price: 6000, currencyCode: "COP" };
  const reads: [string | null, string | null, string | null][] = [];
  const endpoint = `/api/public/v1/restaurant-menus/${publicCode}`;
  await page.route(`**${endpoint}`, route => json(route, {
    title: "Carta para recorrer", categories: [
      { categoryId: productId, name: "Platos", productCount: 24 },
      { categoryId: drinks, name: "Bebidas", productCount: 1 },
    ],
  }));
  await page.route(`**${endpoint}/products?**`, route => {
    const { searchParams } = new URL(route.request().url());
    const category = searchParams.get("categoryId");
    const search = searchParams.get("search");
    const number = searchParams.get("page");
    reads.push([category, search, number]);
    const lastPage = Boolean(category || search || number === "2");
    return json(route, { items: lastPage ? [lemonade] : firstPage, hasMore: !lastPage });
  });
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto(`/m/${compactRestaurantMenuCode(publicCode)}`);
  await expect(page.getByRole("button", { name: "Todos", exact: true })).toHaveAttribute("aria-pressed", "true");
  await expect(page.locator("article")).toHaveCount(24);
  expect(reads).toEqual([[null, null, "1"]]);
  await page.getByRole("textbox", { name: "Buscar en la carta" }).fill("limon");
  await expect(page.getByRole("heading", { name: "Limonada natural" })).toBeVisible();
  await expect(page.locator("article")).toHaveCount(1);
  expect(reads).toEqual([[null, null, "1"], [null, "limon", "1"]]);
  await page.getByRole("textbox", { name: "Buscar en la carta" }).clear();
  await expect(page.locator("article")).toHaveCount(24);
  await page.getByRole("button", { name: "Ver más productos" }).scrollIntoViewIfNeeded();
  await expect(page.locator("article")).toHaveCount(25);
  expect(reads).toEqual([[null, null, "1"], [null, "limon", "1"], [null, null, "1"], [null, null, "2"]]);
  await page.getByRole("button", { name: "Bebidas", exact: true }).click();
  await expect(page.getByRole("button", { name: "Bebidas", exact: true })).toHaveAttribute("aria-pressed", "true");
  await expect(page.locator("article")).toHaveCount(1);
  expect(reads.at(-1)).toEqual([drinks, null, "1"]);
});

test("una configuración publicada ofrece los dos enlaces y el QR apunta a consulta", async ({ page }) => {
  await setup(page);
  const publicCode = "a".repeat(32);
  await page.route("**/commerce/v1/restaurant/digital-menu", route => json(route, {
    publicCode, title: "Carta Central", isPublished: true, acceptPickupOrders: true, products: [],
  }));
  await page.route(`**/api/public/v1/restaurant-menus/${publicCode}/qr?url=*`, route => route.fulfill({
    contentType: "image/svg+xml",
    body: '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 32 32"><path d="M2 2h28v28H2z" fill="#065f55"/></svg>',
  }));
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto("/dashboard/restaurant/menu");
  const menu = page.getByRole("link", { name: "Ver menú" });
  const orders = page.getByRole("link", { name: "Ver pedidos" });
  const qr = page.getByRole("img", { name: "QR del menú de consulta" });
  const origin = new URL(page.url()).origin;
  const compactCode = "qqqqqqqqqqqqqqqqqqqqqg";
  const menuUrl = `${origin}/m/${compactCode}`;
  await expect(page.getByRole("heading", { name: "Presentación" })).toHaveCount(1);
  await expect(menu).toHaveAttribute("href", menuUrl);
  await expect(orders).toHaveAttribute("href", `${origin}/p/${compactCode}`);
  await expect(qr).toHaveAttribute("src", `/api/public/v1/restaurant-menus/${publicCode}/qr?url=${encodeURIComponent(menuUrl)}`);
  await expect(qr).toBeVisible();
  await qr.evaluate((image: HTMLImageElement) => image.decode());
  expect(await qr.evaluate(image => image.getBoundingClientRect().width)).toBeGreaterThan(160);
});

test("los adicionales se aplican por plato y pueden quedar fuera de la carta", async ({ page }) => {
  await setup(page);
  const extraId = "88888888-8888-8888-8888-888888888888";
  const products = [{ productId, productName: "Hamburguesa", productCode: "HAM-01" }];
  const configuration = { title: "Carta Central", isPublished: false, products };
  await page.route(`**/businesses/${businessId}/products?*`, route => json(route, {
    items: [{ productId: extraId, name: "Gaseosa", productCode: "BEB-01", isActive: true }],
    page: 1, totalPages: 1, totalCount: 1,
  }));
  await page.route("**/commerce/v1/restaurant/digital-menu", route => {
    if (route.request().method() !== "PUT") return json(route, configuration);
    const saved = route.request().postDataJSON();
    expect(saved.products).toHaveLength(1);
    expect(saved.products[0]).toMatchObject({ productId, optionGroups: [
      { name: "Bebidas", minimum: 0, maximum: 1, productIds: [extraId] },
    ] });
    return json(route, { ...configuration,
      products: [{ ...products[0], optionGroups: saved.products[0].optionGroups }],
      optionProducts: [{ productId: extraId, name: "Gaseosa" }] });
  });
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto("/dashboard/restaurant/menu");
  const extras = page.getByRole("button", { name: "Adicionales de Hamburguesa" });
  const dialog = page.getByRole("dialog", { name: "Adicionales de Hamburguesa" });
  await extras.click();
  await dialog.getByRole("button", { name: "Añadir grupo" }).click();
  await dialog.press("Escape");
  await expect(extras).toHaveText("Adicionales");
  await extras.click();
  await expect(dialog.getByRole("textbox", { name: "Nombre" })).toHaveCount(0);
  await dialog.getByRole("button", { name: "Añadir grupo" }).click();
  await dialog.getByRole("button", { name: "Aplicar" }).click();
  await expect(extras).toHaveText("Adicionales");
  await extras.click();
  await dialog.getByRole("button", { name: "Añadir grupo" }).click();
  await dialog.getByRole("textbox", { name: "Nombre" }).fill("Bebidas");
  await dialog.getByLabel("Buscar adicional").fill("Gaseosa");
  await dialog.getByRole("option", { name: /Gaseosa/ }).click();
  await dialog.getByRole("button", { name: "Aplicar" }).click();
  await expect(extras).toHaveText("Adicionales (1)");
  await page.getByRole("button", { name: "Guardar menú" }).click();
  await expect(page.getByText("Menú guardado como privado")).toBeVisible();
  await extras.click();
  await expect(dialog.getByText("Gaseosa", { exact: true })).toBeVisible();
  await dialog.getByRole("button", { name: "Quitar Gaseosa" }).click();
  await dialog.getByRole("button", { name: "Cancelar" }).click();
  await expect(extras).toHaveText("Adicionales (1)");
  await extras.click();
  await expect(dialog.getByText("Gaseosa", { exact: true })).toBeVisible();
});

test("el menú configura las sedes antes de los productos con los controles de Auraly", async ({ page }) => {
  await setup(page);
  const secondSiteId = "77777777-7777-7777-7777-777777777777";
  const sites = [
    { tenantId, businessId, name: "Restaurante prueba", pointOfSaleMode: "RestaurantBar", isActive: true },
    { tenantId, businessId: secondSiteId, name: "Sede Norte", pointOfSaleMode: "RestaurantBar",
      isActive: true, address: "Calle 10" },
  ];
  const configuration = {
    title: "Carta Central", isPublished: false, siteBusinessIds: [businessId],
    products: [{ productId, productName: "Bandeja paisa" }],
  };
  await page.route("**/execution-context/businesses**", route => json(route, sites));
  await page.route(/\/api\/businesses\?/, route => json(route, { items: sites }));
  await page.route("**/commerce/v1/restaurant/digital-menu", route => {
    if (route.request().method() === "PUT") {
      const changes = route.request().postDataJSON();
      expect(changes).toMatchObject({ isPublished: true, acceptPickupOrders: true,
        acceptDeliveryOrders: true, siteBusinessIds: [businessId, secondSiteId] });
      return json(route, { ...configuration, ...changes, products: configuration.products });
    }
    return json(route, configuration);
  });
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto("/dashboard/restaurant/menu");
  const pickup = page.getByRole("checkbox", { name: "Recogida en el restaurante" });
  const delivery = page.getByRole("checkbox", { name: "Domicilio" });
  await expect(pickup).toBeDisabled();
  await page.getByText("Publicar el menú", { exact: true }).click();
  await expect(pickup).toBeEnabled();
  await page.getByText("Recogida en el restaurante", { exact: true }).click();
  await delivery.focus();
  await delivery.press("Space");
  for (const method of [pickup, delivery]) {
    await expect(method).toBeChecked();
    await expect(method).toHaveAttribute("data-state", "checked");
  }
  const branches = page.getByRole("group", { name: "Sedes que usan esta carta" });
  const products = page.getByRole("heading", { name: "Productos de la carta" });
  await expect(branches.getByRole("checkbox", { name: /Sede principal/ })).toBeDisabled();
  const secondBranch = branches.getByRole("checkbox", { name: /Sede Norte/ });
  await expect(secondBranch).not.toBeChecked();
  await branches.getByText("Calle 10", { exact: true }).click();
  await expect(secondBranch).toHaveAttribute("data-state", "checked");
  expect((await branches.boundingBox())!.y).toBeLessThan((await products.boundingBox())!.y);
  await page.getByRole("button", { name: "Guardar menú" }).click();
  await expect(page.getByText("Menú publicado", { exact: true })).toBeVisible();
});

test("el enlace abre la sede y la lista inicial permite aceptar y combinar estados", async ({ page }, info) => {
  await setup(page);
  const targetSite = "77777777-7777-7777-7777-777777777777";
  const orderId = "55555555-5555-5555-5555-555555555555";
  let detailReads = 0;
  const requestedStatuses: (string | null)[] = [];
  const defaultStatuses = "Available,PendingRestaurantAcceptance,InReview,RestaurantPreparing,RestaurantReadyForDelivery";
  const orderNumber = "PED02-00000001";
  const order = { orderId, businessId: targetSite, orderNumber, customerName: "Elena",
    status: "PendingRestaurantAcceptance", source: 3, currency: "COP", total: 33500, lineCount: 2,
    createdAt: new Date().toISOString(), canInvoice: false, acceptanceVersion: "AAAAAAAAAAA=" };
  await page.route("**/execution-context/businesses**", route => json(route, [
    { tenantId, businessId, name: "Sede inicial", timeZone: "America/Bogota" },
    { tenantId, businessId: targetSite, name: "Sede del pedido", timeZone: "America/Bogota" },
  ]));
  await page.route("**/execution-context/access**", route => json(route, {
    tenantId, businessId: targetSite, roles: ["Administrador"], permissions: [...permissions, "orders.read", "orders.review", "orders.update", "orders.recover"],
  }));
  await page.route("**/pos/workspace/options**", route => json(route, [
    { businessId: targetSite, warehouseId: "99999999-9999-9999-9999-999999999999", businessName: "Sede del pedido", pointOfSaleMode: "RestaurantBar" },
  ]));
  await page.route("**/commerce/v1/routes?**", route => json(route, {
    items: [], page: 1, pageSize: 100, totalCount: 0, totalPages: 0,
  }));
  await page.route("**/commerce/v1/orders?**", route => {
    const url = new URL(route.request().url());
    requestedStatuses.push(url.searchParams.get("statuses"));
    const matches = route.request().headers()["x-business-id"] === targetSite &&
      url.searchParams.get("statuses") === defaultStatuses;
    return json(route, { items: matches ? [order] : [], page: 1, pageSize: 20, totalCount: matches ? 1 : 0, hasMore: false });
  });
  const initialDetail = { ...order, restaurantOrderMode: "Delivery", subtotal: 33500, discountTotal: 0,
    customerPhone: "3005551999", deliveryAddress: "Calle 5",
    lines: [{ orderItemId: "line-1", productName: "Bandeja paisa", quantity: 1,
      unitPrice: 25000, lineTotal: 25000, reservedQuantity: 0, preparationNote: "Sin cebolla" },
    { orderItemId: "line-2", productName: "Limonada natural", quantity: 1,
      unitPrice: 8500, lineTotal: 8500, reservedQuantity: 0, preparationNote: "" }],
    stockReview: [] as Array<{ orderItemId: string; pendingQuantity: number; availableQuantity: number; missingQuantity: number; productAvailable: boolean }> };
  let currentDetail: typeof initialDetail & { quantityEditVersion?: string } = initialDetail;
  await page.route(`**/commerce/v1/orders/${orderId}`, route => {
    detailReads++;
    expect(route.request().headers()["x-business-id"]).toBe(targetSite);
    return json(route, currentDetail);
  });
  let edits = 0;
  await page.route(`**/commerce/v1/orders/${orderId}/restaurant-quantities`, route => {
    const quantity = [0.875, 0.5, 1.5][edits++];
    expect(route.request().method()).toBe("PUT");
    expect(route.request().postDataJSON()).toEqual({
      expectedVersion: currentDetail.quantityEditVersion ?? currentDetail.acceptanceVersion, lines: edits === 1
        ? [{ orderItemId: "line-1", quantity }, { orderItemId: "line-2", quantity: 0 }]
        : [{ orderItemId: "line-1", quantity }],
    });
    const total = 25000 * quantity;
    currentDetail = { ...currentDetail, acceptanceVersion: edits === 1 ? "BBBBBBBBBBB=" : edits === 2 ? "DDDDDDDDDDD=" : "",
      quantityEditVersion: edits === 3 ? "FFFFFFFFFFF=" : undefined,
      subtotal: total, total, lineCount: 1, stockReview: currentDetail.stockReview.map(issue => ({
        ...issue, pendingQuantity: quantity, missingQuantity: 0,
      })), lines: [{ ...currentDetail.lines[0], quantity, lineTotal: total }] };
    return json(route, currentDetail);
  });
  await page.route(`**/commerce/v1/orders/${orderId}/accept-restaurant`, route => {
    expect(route.request().headers()["x-business-id"]).toBe(targetSite);
    expect(route.request().postDataJSON()).toEqual({ expectedVersion: currentDetail.acceptanceVersion });
    if (currentDetail.status === "PendingRestaurantAcceptance") {
      const stockReview = [{ orderItemId: "line-1", pendingQuantity: 0.875, availableQuantity: 0.5, missingQuantity: 0.375, productAvailable: true }];
      currentDetail = { ...currentDetail, status: "InReview", stockReview, acceptanceVersion: "CCCCCCCCCCC=" };
      return json(route, { orderId, status: "InReview", canInvoice: false, acceptanceVersion: currentDetail.acceptanceVersion,
        stockReview, reservations: [{ orderItemId: "line-1", reservedQuantity: 0 }] });
    }
    currentDetail = { ...currentDetail, status: "RestaurantPreparing", acceptanceVersion: "", quantityEditVersion: "EEEEEEEEEEE=" };
    return json(route, { orderId, status: "RestaurantPreparing", canInvoice: true, quantityEditVersion: currentDetail.quantityEditVersion,
      reservations: [{ orderItemId: "line-1", reservedQuantity: 1 }] });
  });
  await page.goto(buildRestaurantStaffOrderPath(orderNumber, { orderId, tenantId, businessId: targetSite })!);
  const detail = page.getByRole("dialog", { name: `Pedido ${orderNumber}` });
  await expect(detail.getByText("Sin cebolla")).toBeVisible();
  await expect(detail.locator("header").getByText("Calle 5")).toBeVisible();
  await expect(detail.locator("header").getByRole("link", { name: "3005551999" })).toHaveAttribute("href", "tel:3005551999");
  await detail.getByRole("button", { name: "Editar cantidades" }).click();
  await expect(detail.getByRole("button", { name: "Aceptar pedido" })).toHaveCount(0);
  const editableQuantity = detail.getByRole("textbox", { name: "Cantidad de Bandeja paisa" });
  await editableQuantity.fill("0,875");
  await detail.getByRole("button", { name: "Aumentar Bandeja paisa" }).click();
  await expect(editableQuantity).toHaveValue("1.875");
  await detail.getByRole("button", { name: "Disminuir Bandeja paisa" }).click();
  await expect(editableQuantity).toHaveValue("0.875");
  await detail.getByRole("button", { name: "Quitar Bandeja paisa" }).click();
  await expect(editableQuantity).toHaveValue("0");
  await expect(detail.getByRole("status").filter({ hasText: "Se quitará al guardar" })).toBeVisible();
  await detail.getByRole("button", { name: "Restaurar Bandeja paisa" }).click();
  await expect(editableQuantity).toHaveValue("1");
  await editableQuantity.fill("0,875");
  await detail.getByRole("button", { name: "Quitar Limonada natural" }).click();
  await detail.screenshot({ path: info.outputPath("editar-pedido-cantidades.png") });
  await detail.getByRole("button", { name: "Guardar cambios" }).click();
  await expect(detail.getByText("Limonada natural", { exact: true })).toHaveCount(0);
  await detail.getByRole("button", { name: "Aceptar pedido" }).click();
  await expect(detail.getByText("Existencias insuficientes")).toBeVisible();
  await expect(detail.getByText("0,375", { exact: true })).toBeVisible();
  await detail.getByRole("button", { name: "Editar cantidades" }).click();
  await detail.getByRole("textbox", { name: "Cantidad de Bandeja paisa" }).fill("0,5");
  await detail.getByRole("button", { name: "Guardar cambios" }).click();
  await expect(detail.getByText("Pendiente de validar reserva")).toBeVisible();
  await detail.getByRole("button", { name: "Volver a validar existencias" }).click();
  await expect(detail.getByText("En preparación", { exact: true })).toBeVisible();
  await detail.getByRole("button", { name: "Editar cantidades" }).click();
  await detail.getByRole("button", { name: "Aumentar Bandeja paisa" }).click();
  await expect(editableQuantity).toHaveValue("1.5");
  await detail.getByRole("button", { name: "Guardar cambios" }).click();
  await expect(detail.getByRole("button", { name: "Editar cantidades" })).toBeVisible();
  await expect(detail.getByRole("button", { name: "Aceptar pedido" })).toHaveCount(0);
  await detail.getByRole("button", { name: "Cerrar detalle" }).click();
  await expect(page.getByText("En preparación", { exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: `Recuperar ${orderNumber}` })).toHaveCount(0);
  await expect(page.getByRole("checkbox", { name: `Seleccionar ${orderNumber}` })).toBeEnabled();
  expect(detailReads).toBe(1);

  await page.getByRole("button", { name: /Filtros/ }).click();
  const statusTrigger = page.getByRole("button", { name: "Estado · 5 estados" });
  await statusTrigger.click();
  const statusFilter = page.getByRole("dialog", { name: "Estados del pedido" });
  for (const label of ["Disponibles", "Por aceptar", "Requieren revisión", "En preparación", "Listo para entregar"]) {
    await expect(statusFilter.getByRole("checkbox", { name: label, exact: true })).toBeChecked();
  }
  const requestCount = requestedStatuses.length;
  await statusFilter.screenshot({ path: info.outputPath("estados-pedidos-escritorio.png") });
  await statusFilter.getByText("Por aceptar", { exact: true }).click();
  await expect(statusFilter.getByRole("checkbox", { name: "Por aceptar", exact: true })).not.toBeChecked();
  await page.keyboard.press("Escape");
  await expect(statusTrigger).toBeFocused();

  await page.setViewportSize({ width: 820, height: 1180 });
  await statusTrigger.click();
  await expect(statusFilter.getByRole("checkbox", { name: "Por aceptar", exact: true })).toBeChecked();
  await statusFilter.screenshot({ path: info.outputPath("estados-pedidos-tablet.png") });
  await page.keyboard.press("Escape");

  await page.setViewportSize({ width: 390, height: 700 });
  await statusTrigger.click();
  await expect(statusFilter.getByRole("checkbox", { name: "Por aceptar", exact: true })).toBeChecked();
  await statusFilter.getByText("Por aceptar", { exact: true }).click();
  await statusFilter.getByText("Facturados", { exact: true }).click();
  await expect(statusFilter.getByRole("checkbox", { name: "Facturados", exact: true })).toBeChecked();
  expect(requestedStatuses).toHaveLength(requestCount);
  expect(await statusFilter.evaluate(element => {
    const rect = element.getBoundingClientRect();
    return rect.left >= 0 && rect.right <= window.innerWidth && rect.top >= 0 && rect.bottom <= window.innerHeight;
  })).toBe(true);
  await statusFilter.screenshot({ path: info.outputPath("estados-pedidos-movil.png") });
  const filtered = page.waitForResponse(response => new URL(response.url()).searchParams.get("statuses") ===
    "Available,InReview,RestaurantPreparing,RestaurantReadyForDelivery,Invoiced");
  await statusFilter.getByRole("button", { name: "Aplicar estados" }).click();
  expect((await filtered).ok()).toBe(true);
  await expect(statusFilter).toBeHidden();
  expect(requestedStatuses).toHaveLength(requestCount + 1);

  await statusTrigger.click();
  await statusFilter.getByText("Todos los estados", { exact: true }).click();
  await expect(statusFilter.getByRole("checkbox", { name: "Todos los estados", exact: true })).toBeChecked();
  await expect(statusFilter.getByRole("checkbox", { name: "Facturados", exact: true })).not.toBeChecked();
  const allStatuses = page.waitForResponse(response => {
    const url = new URL(response.url());
    return url.pathname.endsWith("/commerce/v1/orders") && !url.searchParams.has("statuses");
  });
  await statusFilter.getByRole("button", { name: "Aplicar estados" }).click();
  expect((await allStatuses).ok()).toBe(true);
  await expect(page.getByRole("button", { name: "Estado · Todos los estados" })).toBeVisible();
});

test("libera desde el detalle y conserva el estado de cocina", async ({ page }) => {
  await setup(page);
  const orderId = "55555555-5555-5555-5555-555555555555";
  const claimId = "66666666-6666-6666-6666-666666666666";
  const orderNumber = "PED01-00000008";
  let releaseCount = 0;
  const order: Record<string, unknown> = {
    orderId, orderNumber, businessId, customerName: "Cliente de prueba", status: "RestaurantPreparing",
    source: 3, currency: "COP", total: 25000, lineCount: 1, createdAt: new Date().toISOString(),
    canInvoice: true, restaurantOrderMode: "Delivery", deliveryAddress: "Calle 5",
    claim: { claimId, workSessionId: "session", deviceId: null, userId: "cashier", isOwnedByCurrentActor: false },
  };
  await page.route("**/execution-context/businesses", route => json(route, [
    { tenantId, businessId, name: "Restaurante prueba", timeZone: "America/Bogota" },
  ]));
  await page.route("**/execution-context/access", route => json(route, {
    tenantId, businessId, roles: ["Administrador"], permissions: [...permissions, "orders.read", "orders.recovery.release"],
  }));
  await page.route("**/commerce/v1/routes?**", route => json(route, {
    items: [], page: 1, pageSize: 100, totalCount: 0, totalPages: 0,
  }));
  await page.route("**/commerce/v1/orders?**", route => json(route, {
    items: [order], page: 1, pageSize: 20, totalCount: 1, hasMore: false,
  }));
  await page.route(`**/commerce/v1/orders/${orderId}`, route => json(route, {
    ...order, subtotal: 25000, discountTotal: 0, lines: [
      { orderItemId: "item", productName: "Bandeja de la casa", quantity: 1, unitPrice: 25000, lineTotal: 25000 },
    ],
  }));
  await page.route(`**/commerce/v1/orders/${orderId}/claim/revoke`, route => {
    expect(route.request().postDataJSON()).toEqual({ claimId, note: "La caja anterior quedó desocupada." });
    releaseCount++;
    order.claim = null;
    return json(route, { orderId, claimId });
  });
  await page.goto(buildRestaurantStaffOrderPath(orderNumber, { orderId, tenantId, businessId })!);
  const detail = page.getByRole("dialog", { name: `Pedido ${orderNumber}` });
  await detail.getByRole("button", { name: "Liberar pedido" }).click();
  const note = detail.getByRole("textbox", { name: "Observación opcional" });
  await expect(note).toBeEmpty();
  await expect(detail.getByText("En preparación al liberar")).toBeVisible();
  await note.fill("La caja anterior quedó desocupada.");
  for (const viewport of [{ width: 390, height: 844 }, { width: 820, height: 1024 }, { width: 1366, height: 768 }]) {
    await page.setViewportSize(viewport);
    await detail.getByRole("button", { name: "Confirmar liberación" }).scrollIntoViewIfNeeded();
    await detail.screenshot({ path: test.info().outputPath(`orders-release-${viewport.width}.png`) });
  }
  await detail.getByRole("button", { name: "Confirmar liberación" }).click();
  await expect(detail.getByText("En preparación", { exact: true })).toBeVisible();
  await expect(detail.getByRole("button", { name: "Liberar pedido" })).toHaveCount(0);
  expect(releaseCount).toBe(1);
});
