import { expect, test } from "@playwright/test";
import { expectNoHorizontalOverflow } from "./support/layout-bounds";

test.use({ serviceWorkers: "block", timezoneId: "Asia/Tokyo" });

test("comandas muestran entrega y acciones de impresión, y pedidos muestran entrega en los tres tamaños", async ({ page, baseURL }, testInfo) => {
  test.setTimeout(120_000);
  const tenantId = "11111111-1111-1111-1111-111111111111";
  const businessId = "22222222-2222-2222-2222-222222222222";
  const createdAt = "2026-12-03T22:07:00Z";
  const orderNumber = "PED01-00000003";
  const address = "Carrera 4 # 12-31 Torre 2, apartamento 104, entrada por la calle principal";
  const user = { userId: "33333333-3333-3333-3333-333333333333", tenantId,
    username: "pruebas", roles: ["ADMINISTRATOR"], permissions: ["dashboard.read", "orders.read", "restaurant.commands.read", "restaurant.commands.manage", "restaurant.cancellations.approve"] };
  const order = { orderId: "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", orderNumber, source: 3,
    status: "RestaurantPreparing", restaurantOrderMode: "Delivery", createdAt, customerName: "Ana de prueba",
    customerPhone: "3005551941", deliveryAddress: address, currency: "COP", total: 18000, lineCount: 1,
    lines: [], canInvoice: true, acceptanceVersion: null, customerId: null, customerIdentification: null,
    partySiteId: null, partySiteName: null, invoiceDocumentId: null, claim: null, subtotal: 18000, discountTotal: 0 };
  const card = { stationName: "Cocina", receivedAt: createdAt, state: "Pending", lines: [] };
  const cancelledProduct = { additionId: "55555555-5555-5555-5555-555555555555", productName: "Plato reservado", quantity: 1.375,
    addedByName: "Pruebas", cancellationId: "66666666-6666-6666-6666-666666666666", cancellationQuantity: 1.375,
    cancellationStatus: "Requested", cancellationRowVersion: "cHJ1ZWJh" };
  const cards = [
    { ...card, cardId: "7e54ce86-0000-0000-0000-000000000001", commandNumber: "7E54CE86", tableCode: orderNumber,
      restaurantOrderMode: "Delivery", orderCustomerName: order.customerName, orderCustomerPhone: order.customerPhone, orderDeliveryAddress: address,
      printState: "Submitted" },
    { ...card, cardId: "3f12f5a7-0000-0000-0000-000000000001", commandNumber: "3F12F5A7", tableCode: "PED01-00000004",
      restaurantOrderMode: "Pickup", orderCustomerName: "Luis de prueba", orderCustomerPhone: "3205550101",
      printState: "Failed", printError: "La impresora no está disponible" },
    { ...card, cardId: "4f12f5a7-0000-0000-0000-000000000001", commandNumber: "4F12F5A7", tableCode: "M-4", printState: "Pending" },
    { ...card, cardId: "5f12f5a7-0000-0000-0000-000000000001", commandNumber: "5F12F5A7", tableCode: "PED01-00000005",
      restaurantOrderMode: "Pickup", state: "Delivered", lines: [cancelledProduct] },
  ];
  const emptyPage = { items: [], page: 1, pageSize: 20, totalCount: 0, hasMore: false };
  const workspace = { businessId, tenantId, name: "Restaurante", businessName: "Restaurante", timeZone: "America/Bogota" };
  const reprintRequests: string[] = [];

  await page.context().addCookies([{ name: "auth_token", value: "qa", url: baseURL!, httpOnly: true }]);
  await page.addInitScript(({ tenant, business, authUser }) => {
    localStorage.setItem("selected_tenant_id", tenant);
    localStorage.setItem("selected_business_id", business);
    localStorage.setItem("auth-state", JSON.stringify({ state: { isAuthenticated: true, user: authUser }, version: 0 }));
  }, { tenant: tenantId, business: businessId, authUser: user });
  await page.route("**/api/**", async (route) => {
    const path = new URL(route.request().url()).pathname;
    let body: unknown = emptyPage;
    if (path === "/api/auth/me") body = user;
    if (path.endsWith("/execution-context/tenants")) body = [{ tenantId, name: "Pruebas" }];
    if (path.endsWith("/execution-context/businesses") || path.endsWith("/pos/workspace/options")) body = [workspace];
    if (path.endsWith("/execution-context/access")) body = { tenantId, businessId, roles: user.roles, permissions: user.permissions };
    if (path.endsWith("/command-cards")) body = { ...emptyPage, items: cards };
    if (path.endsWith(`/cancellations/${cancelledProduct.cancellationId}/components`)) {
      body = [{ productId: "77777777-7777-7777-7777-777777777777", productName: "Arroz", expectedQuantity: 1.375 }];
    }
    if (path.endsWith("/reprint") && route.request().method() === "POST") {
      reprintRequests.push(path);
      return route.fulfill({ status: 204 });
    }
    if (path.endsWith("/commerce/v1/orders")) body = { ...emptyPage, items: [order], totalCount: 1 };
    if (path.endsWith(`/orders/${order.orderId}`)) body = order;
    if (path.endsWith("/synchronization/negotiate")) return route.fulfill({ status: 503, json: { title: "Desconectado en la prueba" } });
    return route.fulfill({ json: body });
  });

  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto("/restaurant/commands");
  const delivery = page.getByRole("article").filter({ hasText: "7E54CE86" });
  await expect(delivery.getByRole("heading", { name: "Domicilio" })).toBeVisible();
  await expect(delivery.getByText(orderNumber)).toBeVisible();
  await expect(delivery.getByText("N.º de comanda")).toBeVisible();
  await expect(delivery.locator("time")).toHaveAttribute("datetime", createdAt);
  await expect(delivery.locator("time")).toContainText(/05:07|17:07/);
  await expect(delivery.getByText("Ana de prueba")).toBeVisible();
  await expect(delivery.getByRole("link", { name: order.customerPhone })).toHaveAttribute("href", `tel:${order.customerPhone}`);
  await expect(delivery.getByText(address)).toBeVisible();
  const pickup = page.getByRole("article").filter({ hasText: "3F12F5A7" });
  await expect(pickup.getByRole("heading", { name: "Recogida" })).toBeVisible();
  await expect(pickup.getByText("Luis de prueba")).toBeVisible();
  await expect(pickup.getByText("Dirección", { exact: true })).toHaveCount(0);
  const table = page.getByRole("article").filter({ hasText: "4F12F5A7" });
  await expect(table.getByRole("button", { name: "Mesa M-4" })).toBeVisible();
  await expect(table.locator("dl")).toHaveCount(0);
  await expect(delivery.getByText("Tirilla entregada a Windows")).toHaveCount(0);
  await expect(delivery.getByRole("alert")).toHaveCount(0);
  const reprint = delivery.getByRole("button", { name: "Reimprimir copia" });
  await expect(reprint).toBeVisible();
  await expect(pickup.getByRole("alert")).toContainText("La impresora no está disponible");
  await expect(pickup.getByRole("button", { name: "Reimprimir copia" })).toBeVisible();
  await expect(table.getByText("Tirilla pendiente de envío")).toBeVisible();
  await expect(table.getByRole("button", { name: "Reimprimir copia" })).toHaveCount(0);
  const correction = page.getByRole("article").filter({ hasText: "5F12F5A7" });
  await expect(correction.getByText("Entregada", { exact: true })).toBeVisible();
  await expect(correction.getByRole("button", { name: "No se preparó" })).toBeVisible();
  await expect(correction.getByRole("button", { name: "Ya se preparó" })).toBeVisible();
  await expect(correction.getByRole("button", { name: "Rechazar" })).toHaveCount(0);
  await correction.getByRole("button", { name: "Parcial", exact: true }).click();
  const partial = page.getByRole("dialog", { name: "Consumo parcial" });
  const consumed = partial.getByRole("textbox", { name: /Arroz/ });
  const confirmPartial = partial.getByRole("button", { name: "Confirmar consumo" });
  await expect(consumed).toHaveValue("");
  await expect(confirmPartial).toBeDisabled();
  await consumed.fill("0,375");
  await expect(consumed).toHaveValue("0.375");
  await expect(confirmPartial).toBeEnabled();
  await consumed.fill("");
  await consumed.blur();
  await expect(consumed).toHaveValue("");
  await expect(confirmPartial).toBeDisabled();
  await partial.getByRole("button", { name: "Volver" }).click();

  for (const viewport of [{ width: 390, height: 844 }, { width: 820, height: 1180 }, { width: 1440, height: 900 }]) {
    await page.setViewportSize(viewport);
    await expect(delivery.getByText(address)).toBeVisible();
    await expectNoHorizontalOverflow(delivery);
    await expectNoHorizontalOverflow(pickup);
  }
  await delivery.screenshot({ path: testInfo.outputPath("comanda-reimprimir.png"), animations: "disabled" });
  await reprint.click();
  await expect(page.getByText("Se solicitó una copia de la comanda.")).toBeVisible();
  expect(reprintRequests).toEqual([`/api/commerce/v1/restaurant/command-cards/${cards[0].cardId}/reprint`]);

  await page.goto("/dashboard/orders");
  await expect(page.getByText("1 producto · Domicilio")).toBeVisible();
  await expect(page.getByText(address)).toBeVisible();
  await page.getByRole("button", { name: new RegExp(orderNumber) }).first().click();
  const detail = page.getByRole("dialog", { name: `Pedido ${orderNumber}` });
  await expect(detail.getByText("Domicilio", { exact: true })).toBeVisible();
  await expect(detail.getByText(address)).toBeVisible();
  for (const viewport of [{ width: 390, height: 844 }, { width: 820, height: 1180 }, { width: 1440, height: 900 }]) {
    await page.setViewportSize(viewport);
    await expect(detail.getByText(address)).toBeVisible();
    await expectNoHorizontalOverflow(detail);
  }
});
