import { expectNoHorizontalOverflow } from "./support/layout-bounds";
import { expect, test, type Page, type Route } from "@playwright/test";

const tenantId = "11111111-1111-1111-1111-111111111111";
const businessId = "22222222-2222-2222-2222-222222222222";
const userId = "33333333-3333-3333-3333-333333333333";
const supplierId = "44444444-4444-4444-4444-444444444444";
const warehouseId = "55555555-5555-5555-5555-555555555555";
const productId = "66666666-6666-6666-6666-666666666666";
const permissions = ["dashboard.read", "purchasing.purchase-orders.read", "purchasing.purchase-orders.create", "catalog.costs.manage"];

const json = (route: Route, body: unknown) => route.fulfill({
  status: 200,
  contentType: "application/json",
  body: JSON.stringify(body),
});

async function authenticate(page: Page, grantedPermissions = permissions) {
  await page.context().addCookies([{
    name: "auth_token",
    value: "e2e",
    url: process.env.AURALY_E2E_BASE_URL ?? "http://127.0.0.1:3000",
    httpOnly: true,
    sameSite: "Lax",
  }]);
  await page.addInitScript(({ tenant, business, user, granted }) => {
    localStorage.setItem("selected_tenant_id", tenant);
    localStorage.setItem("selected_business_id", business);
    localStorage.setItem("auth-state", JSON.stringify({ state: {
      isAuthenticated: true,
      user: { userId: user, tenantId: tenant, tenantKey: "AURALY", username: "e2e", email: "e2e@auraly.test", firstName: "Prueba", lastName: "E2E", avatarUrl: null, roles: ["Administrator"], permissions: granted },
    }, version: 0 }));
  }, { tenant: tenantId, business: businessId, user: userId, granted: grantedPermissions });
}

test("una orden confirmada se edita con motivo y se bloquea al vincular una compra", async ({ page }) => {
  const editPermissions = [...permissions, "purchasing.purchase-orders.edit-confirmed"];
  await authenticate(page, editPermissions);
  let editBlockReason: string | null = null;
  let observations = "Observación original";
  let saves = 0;
  const order = {
    purchaseOrderId: "77777777-7777-7777-7777-777777777777",
    documentNumber: "OCP01-00000001", status: "Open", fulfillmentPercent: 0, businessId,
    warehouseId, warehouseName: "Bodega principal", supplierId, supplierName: "Proveedor",
    orderedAt: "2026-11-20T15:00:00Z", expectedAt: null, updatedAt: "2026-11-20T15:00:00Z",
    currencyCode: "COP", netAmount: 1000, taxAmount: 0, grandTotal: 1000,
    concurrencyToken: "AQIDBAUGBwg=", costCenterId: businessId,
    lines: [{ lineId: "88888888-8888-8888-8888-888888888888", lineNumber: 1, productId, description: "Producto",
      orderedQuantity: 1, receivedQuantity: 0, remainingQuantity: 1, unitCost: 1000, discountAmount: 0,
      taxRate: 0, taxCode: "ZZ", taxTreatment: "NotApplicable", presentationName: "Unidad",
      presentationQuantity: 1, unitsPerPresentation: 1, rotation30Days: 0, rotation90Days: 0,
      currentStock: 0, incomingQuantity: 0 }],
  };
  const pageOf = (items: unknown[]) => ({ items, page: 1, pageSize: 25, totalCount: items.length, totalPages: 1 });
  const user = { userId, tenantId, username: "e2e", roles: ["Administrator"], permissions: editPermissions };
  await page.route("**/api/**", async route => {
    const request = route.request();
    const pathname = new URL(request.url()).pathname;
    if (pathname.endsWith("/auth/me")) return json(route, user);
    if (pathname.endsWith("/execution-context/tenants")) return json(route, [{ tenantId, name: "Prueba" }]);
    if (pathname.endsWith("/execution-context/businesses")) return json(route, [{ tenantId, businessId, name: "Prueba", timeZone: "America/Bogota" }]);
    if (pathname.endsWith("/execution-context/access")) return json(route, { ...user, businessId });
    if (pathname.endsWith("/purchase-orders")) return json(route, pageOf([order]));
    if (pathname.endsWith(`/purchase-orders/${order.purchaseOrderId}`)) {
      return json(route, { ...order, editBlockReason, notes: observations });
    }
    if (pathname.endsWith("/goods-receipts/options")) return json(route, { warehouses: [{ warehouseId, name: "Bodega principal" }] });
    if (pathname.endsWith("/purchase-orders/confirm")) {
      const body = request.postDataJSON();
      expect(body).toMatchObject({ purchaseOrderId: order.purchaseOrderId, draftConcurrencyToken: order.concurrencyToken,
        amendmentReason: "Ajuste acordado", notes: "Observación corregida",
        lines: [{ orderedQuantity: 2.5, presentationQuantity: 2.5, unitCost: 900, discountAmount: 50 }] });
      saves++;
      observations = body.notes;
      editBlockReason = "Desvincula la orden del borrador de compra antes de editarla.";
      return json(route, order);
    }
    return json(route, []);
  });
  await page.goto("/dashboard/purchasing/purchase-orders");
  await page.getByText(order.documentNumber, { exact: true }).click();
  await page.getByRole("button", { name: "Editar orden", exact: true }).click();
  const editor = page.getByRole("dialog", { name: `Editar orden ${order.documentNumber}` });
  await page.setViewportSize({ width: 390, height: 844 });
  await expect(editor.getByRole("button", { name: "Guardar cambios" })).toBeDisabled();
  expect(await editor.evaluate(element => element.getBoundingClientRect().width)).toBeLessThanOrEqual(390);
  await editor.getByRole("textbox", { name: "Cantidad de Producto", exact: true }).fill("2.5");
  await editor.getByRole("textbox", { name: "Costo unitario de Producto", exact: true }).fill("900");
  await editor.getByRole("textbox", { name: "Descuento de Producto", exact: true }).fill("50");
  await editor.getByPlaceholder("Observaciones").fill("Observación corregida");
  await editor.getByLabel("Motivo de la edición").fill("Ajuste acordado");
  await editor.getByRole("button", { name: "Guardar cambios" }).click();
  await expect(editor).toHaveCount(0);
  expect(saves).toBe(1);
  await page.getByText(order.documentNumber, { exact: true }).click();
  await expect(page.getByText(editBlockReason!)).toBeVisible();
  await expect(page.getByRole("button", { name: "Editar orden", exact: true })).toHaveCount(0);
});

async function readLocalOrder(page: Page) {
  return page.evaluate(async (key) => {
    const database = await new Promise<IDBDatabase>((resolve, reject) => {
      const request = indexedDB.open("auraly-purchasing-work");
      request.onsuccess = () => resolve(request.result);
      request.onerror = () => reject(request.error);
    });
    try {
      if (!database.objectStoreNames.contains("purchase-order-drafts")) return null;
      return await new Promise<{ value: { lines: unknown[] } } | null>((resolve, reject) => {
        const request = database.transaction("purchase-order-drafts", "readonly")
          .objectStore("purchase-order-drafts").get(key);
        request.onsuccess = () => resolve(request.result ?? null);
        request.onerror = () => reject(request.error);
      });
    } finally {
      database.close();
    }
  }, `purchase-order:${userId}:${businessId}`);
}

test("la orden precarga y explica el sugerido semanal y permite recalcularlo", async ({ page }, testInfo) => {
  const partyRequests: URL[] = [];
  const productSearches: string[] = [];
  let associations = 0;
  let finishAssociation!: () => void;
  const associationResponse = new Promise<void>(resolve => { finishAssociation = resolve; });
  const unrelatedProduct = { productId: "88888888-8888-8888-8888-888888888888", productCode: "PRD-002", name: "Té verde",
    latestUnitCost: 4000, taxCode: "01", taxRate: 19, taxTreatment: "DeductibleInputVat", barcodes: [],
    baseUnitCode: "KG", isAssociated: false, purchasePresentationName: "Unidad", unitsPerPresentation: 1 };
  await page.route("**/api/auth/me", route => json(route, { userId, tenantId, tenantKey: "AURALY", username: "e2e", email: "e2e@auraly.test", firstName: "Prueba", lastName: "E2E", avatarUrl: null, roles: ["Administrator"], permissions }));
  await page.route("**/api/execution-context/tenants", route => json(route, [{ tenantId, name: "Auraly" }]));
  await page.route("**/api/execution-context/businesses", route => json(route, [{ tenantId, businessId, name: "Auraly", timeZone: "America/Bogota" }]));
  await page.route(`**/api/businesses/${businessId}`, route => json(route, { tenantId, businessId, name: "Auraly", pointOfSaleMode: "Retail" }));
  await page.route("**/api/execution-context/access", route => json(route, { tenantId, businessId, roles: ["Administrator"], permissions }));
  await page.route("**/api/commerce/v1/purchase-orders?**", route => json(route, { items: [], page: 1, pageSize: 25, totalCount: 0, totalPages: 0 }));
  await page.route("**/api/commerce/v1/accounting/cost-centers?**", route => json(route, {
    items: [{ costCenterId: businessId, code: "01", name: "Principal", isActive: true }],
    page: 1, pageSize: 1, totalCount: 1, totalPages: 1,
  }));
  await page.route("**/api/commerce/v1/goods-receipts/options", route => json(route, {
    warehouses: [{ warehouseId, code: "PPL", name: "Principal" }, { warehouseId: "77777777-7777-7777-7777-777777777777", code: "AUX", name: "Auxiliar" }],
    suppliers: [], purchaseEvidenceTypes: [], withholdingConcepts: [], withholdingJurisdictions: [],
  }));
  await page.route("**/api/commerce/v1/parties/role-options?**", route => {
    partyRequests.push(new URL(route.request().url()));
    return json(route, {
    items: [{ partyId: supplierId, roleId: supplierId, role: "Supplier", displayName: "Proveedor Andino", identification: "900100200", supplierPurchaseEvidencePolicy: null, supplierDefaultPaymentDueDays: 30 }],
    page: 1, pageSize: 10, totalCount: 1, totalPages: 1,
    });
  });
  await page.route("**/api/commerce/v1/goods-receipts/products?**", route => {
    const params = new URL(route.request().url()).searchParams;
    productSearches.push(params.get("search") ?? "");
    if (params.get("includeUnassociated") === "true")
      return json(route, { items: [unrelatedProduct], page: 1, pageSize: 10, totalCount: 1, totalPages: 1 });
    return json(route, {
    items: [{ productId, productCode: "PRD-001", reference: null, name: "Café tostado", supplierProductCode: null, latestUnitCost: 20_000, averageUnitCost: 19_000, taxCode: "01", taxRate: 19, taxTreatment: "DeductibleInputVat", barcodes: [], baseUnitCode: "KG", isAssociated: true, purchasePresentationName: "Caja", unitsPerPresentation: 6, isPrimary: true }],
    page: 1, pageSize: 50, totalCount: 1, totalPages: 1,
    });
  });
  await page.route("**/api/commerce/v1/goods-receipts/supplier-products", async route => {
    associations++;
    expect(route.request().postDataJSON()).toEqual({ supplierId, productId: unrelatedProduct.productId });
    await associationResponse;
    return json(route, { ...unrelatedProduct, isAssociated: true });
  });
  await page.route("**/api/commerce/v1/purchase-orders/suggestions", async route => {
    const request = route.request().postDataJSON() as { targetCoverageDays: number };
    const presentations = request.targetCoverageDays === 7 ? 2 : 4;
    return json(route, [{ productId, targetCoverageDays: request.targetCoverageDays, rotation30Days: 60, rotation90Days: 120, dailyDemand90Days: 1.33, forecastDailyDemand: 1.8, currentStock: 1, incomingQuantity: 0, presentationName: "Caja", unitsPerPresentation: 6, suggestedQuantity: presentations * 6, suggestedPresentationQuantity: presentations, baseUnitName: "Kilogramo", rotationCalculatedAt: "2026-08-31T12:00:00Z" }]);
  });

  await authenticate(page);
  await page.goto("/dashboard/purchasing/purchase-orders");
  await page.getByRole("button", { name: "Nueva orden" }).click();
  const dialog = page.getByRole("dialog", { name: "Nueva orden de compra" });

  await expect(dialog.locator('input[type="datetime-local"]')).toHaveCount(0);
  const orderDate = dialog.getByText("Fecha de orden", { exact: true }).locator("..").getByRole("button").first();
  const initialOrderDate = await orderDate.textContent();
  await orderDate.click();
  await page.locator('[data-radix-popper-content-wrapper]:visible button[aria-label*=" de "]').first().click();
  await expect(orderDate).not.toHaveText(initialOrderDate ?? "");
  const expectedDate = dialog.getByText("Entrega esperada", { exact: true }).locator("..").getByRole("button").first();
  const initialExpectedDate = await expectedDate.textContent();
  await expectedDate.click();
  await page.locator('[data-radix-popper-content-wrapper]:visible button[aria-label*=" de "]').first().click();
  await expect(expectedDate).not.toHaveText(initialExpectedDate ?? "");
  expect(partyRequests).toHaveLength(0);
  await dialog.getByRole("combobox", { name: "Seleccionar proveedor" }).click();
  const supplier = page.getByRole("option", { name: /Proveedor Andino/ });
  await supplier.hover();
  await expect(supplier).toHaveAttribute("data-selected", "true");
  await supplier.click();
  expect(partyRequests).toHaveLength(1);
  expect(partyRequests[0].searchParams.get("role")).toBe("Supplier");
  expect(partyRequests[0].searchParams.get("pageSize")).toBe("10");
  const warehouse = dialog.getByText("Bodega", { exact: true }).locator("..").getByRole("combobox");
  await warehouse.click();
  const auxiliary = page.getByRole("option", { name: /Auxiliar/ });
  const backgroundBeforeHover = await auxiliary.evaluate(element => getComputedStyle(element).backgroundColor);
  await auxiliary.hover();
  await expect.poll(() => auxiliary.evaluate(element => getComputedStyle(element).backgroundColor)).not.toBe(backgroundBeforeHover);
  await auxiliary.click();
  await expect(warehouse).toContainText("Auxiliar");
  await dialog.getByTestId("supplier-product-picker-search").click();
  await expect(dialog.getByText("Escribe al menos una letra, código o referencia para buscar.")).toBeVisible();
  await expect.poll(() => productSearches).toEqual([]);
  await dialog.getByTestId("supplier-product-picker-search").fill("C");
  await page.getByRole("option", { name: /Café tostado/ }).click();

  const quantity = dialog.getByRole("textbox", { name: "Cantidad de Café tostado" });
  await expect(quantity).toHaveValue("12");
  await expect(dialog.getByRole("button", { name: /12.*Kilogramo/ })).toBeVisible();
  const presentation = dialog.getByRole("combobox", { name: "Presentación de Café tostado" });
  await expect(presentation).toHaveText("KG");
  await presentation.click();
  await page.getByRole("option", { name: "Caja · 6 KG", exact: true }).click();
  await quantity.fill("");
  await quantity.blur();
  await expect(quantity).toHaveValue("");
  await quantity.pressSequentially("0,333333");
  await expect(quantity).toHaveValue("0.333333");
  await dialog.getByTestId("purchase-order-lines").screenshot({ path: testInfo.outputPath("cantidad-y-unidad.png") });
  await dialog.getByRole("button", { name: /12.*Kilogramo/ }).click();
  await dialog.getByText("Ver sugerido", { exact: true }).click();
  await expect(dialog.getByText(/rotación de 30 días \(60\).*90 días \(120\)/)).toBeVisible();
  await expect(dialog.locator("tbody tr").first().locator("td").nth(5).locator("input")).toHaveValue(/20\s000/);
  // Table layout rounds fractional column widths up; clientWidth rounds down.
  // Descendant bounds must still remain inside the container.
  await expectNoHorizontalOverflow(dialog.getByTestId("purchase-order-lines"), 1);

  await dialog.getByText("Días sugeridos", { exact: true }).locator("..").locator("input").fill("14");
  await expect(dialog.getByText("Sugerido · 14 días")).toBeVisible();
  await expect(quantity).toHaveValue("2");
  await dialog.getByRole("button", { name: "Aplicar todos los sugeridos" }).click();
  await expect(quantity).toHaveValue("4");
  const selectedOrderDate = await orderDate.textContent();
  const selectedExpectedDate = await expectedDate.textContent();
  await expect.poll(async () => (await readLocalOrder(page))?.value.lines.length ?? 0).toBe(1);

  await dialog.getByRole("button", { name: "Cerrar", exact: true }).click();
  await page.getByRole("button", { name: "Nueva orden" }).click();
  const restored = page.getByRole("dialog", { name: "Nueva orden de compra" });
  await expect(restored.getByRole("combobox", { name: "Seleccionar proveedor" })).toContainText("Proveedor Andino");
  await expect(restored.getByText("Bodega", { exact: true }).locator("..").getByRole("combobox")).toContainText("Auxiliar");
  await expect(restored.getByText("Fecha de orden", { exact: true }).locator("..").getByRole("button").first()).toHaveText(selectedOrderDate ?? "");
  await expect(restored.getByText("Entrega esperada", { exact: true }).locator("..").getByRole("button").first()).toHaveText(selectedExpectedDate ?? "");
  await expect(restored.locator("tbody tr").first()).toContainText("Café tostado");
  await expect(restored.getByRole("textbox", { name: "Cantidad de Café tostado" })).toHaveValue("4");
  await restored.getByRole("button", { name: "Quitar selección de Seleccionar proveedor" }).click();
  const clearSupplier = page.getByRole("dialog", { name: "Quitar proveedor" });
  await expect(clearSupplier).toContainText("limpiaremos esas líneas");
  await clearSupplier.getByRole("button", { name: "Conservar proveedor actual" }).click();
  await expect(restored.getByRole("combobox", { name: "Seleccionar proveedor" })).toContainText("Proveedor Andino");
  await expect(restored.locator("tbody tr").first()).toContainText("Café tostado");
  await restored.getByRole("button", { name: "Quitar selección de Seleccionar proveedor" }).click();
  await page.getByRole("dialog", { name: "Quitar proveedor" }).getByRole("button", { name: "Quitar y limpiar productos" }).click();
  await expect(restored.getByRole("combobox", { name: "Seleccionar proveedor" })).toContainText("Buscar proveedor");
  await expect(restored.locator("tbody tr")).toHaveCount(0);
  await restored.getByRole("combobox", { name: "Seleccionar proveedor" }).click();
  await page.getByRole("option", { name: /Proveedor Andino/ }).click();
  await restored.getByRole("button", { name: "Buscar en todo el catálogo" }).click();
  await restored.getByTestId("supplier-product-picker-search").fill("Té verde");
  const tea = page.getByRole("option", { name: /Té verde/ });
  await expect(tea).toBeVisible();
  expect(associations).toBe(0);
  await tea.click();
  try {
    await expect(restored.getByRole("status")).toContainText("Agregando producto…");
    await expect(restored.getByRole("button", { name: "Guardar borrador" })).toBeDisabled();
    await expect(restored.getByRole("button", { name: "Confirmar orden" })).toBeDisabled();
  } finally {
    finishAssociation();
  }
  await expect(restored.getByRole("textbox", { name: "Cantidad de Té verde" })).toHaveValue("1");
  await expect(restored.getByRole("heading", { name: "Asociar producto al proveedor" })).toHaveCount(0);
  expect(associations).toBe(1);
  await restored.getByRole("button", { name: "Descartar captura" }).click();
  await expect(restored).toBeHidden();
  await expect.poll(() => readLocalOrder(page)).toBeNull();
});
