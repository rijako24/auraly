import { randomUUID } from "node:crypto";
import { expect, test, type Response } from "@playwright/test";
import type { AccountingCostCenterPage, AccountingEntry } from "../src/services/api/accounting";
import type { CustomerAcceptance, PartyWorkspaceDetail } from "../src/services/api/parties";
import type { SellerCatalogPage, SellerOrderResult } from "../src/services/api/seller-orders";
import type { CommerceOrderDetail, InvoiceOrdersResponse } from "../src/services/orders/commerce-orders-client";
import type { SalesWorkspaceOption } from "../src/services/pos/online-pos-client";
import type { CatalogProductDetail } from "../src/services/api/products";
import type { InventoryBalanceItem, InventoryReasonItem, Page as InventoryPage } from "../src/services/api/inventory";
import { realAccountingWorkspace, realPartyRequest, waitForRealPosting } from "./support/real-accounting-workspace";
import { createRealProduct } from "./support/real-product";

test.use({ actionTimeout: 60_000, serviceWorkers: "block" });

for (const scenario of [
  { count: 2, method: "Cash", label: "efectivo" },
  { count: 3, method: "Cash", label: "efectivo" },
  { count: 2, method: "Credit", label: "crédito" },
  { count: 3, method: "Credit", label: "crédito" },
]) test(`pedidos reales: edita, recupera y factura ${scenario.count} pedidos en ${scenario.label}`, async ({ page }) => {
  test.setTimeout(300_000);
  const context = await realAccountingWorkspace(page);
  const { scopedJson, businessId } = context;
  const api = "/api/commerce/v1";
  const workspace = (await scopedJson<SalesWorkspaceOption[]>("GET", `${api}/pos/workspace/options`))
    .find(item => item.businessId === businessId && item.pointOfSaleMode === "DirectSale");
  expect(workspace, "La base aislada necesita una bodega habilitada para venta directa.").toBeTruthy();
  const { items: [center] } = await scopedJson<AccountingCostCenterPage>("GET",
    `${api}/accounting/cost-centers?isActive=true&page=1&pageSize=1`);
  expect(center, "La sede de prueba necesita un centro de costo activo.").toBeTruthy();
  const session = await scopedJson<{ workSessionId: string }>("POST", `${api}/work-sessions/current`, {
    businessId, warehouseId: workspace!.warehouseId, deviceId: null, costCenterId: center.costCenterId,
  });
  const active = await scopedJson<{ draftId: string; version: number; sourceOrderId: string | null; lines: Array<{ description: string }> }>("POST", `${api}/pos/drafts/active`, {
    context: { businessId, warehouseId: workspace!.warehouseId, workSessionId: session.workSessionId },
  });
  if (active.lines.length) {
    if (active.sourceOrderId) {
      const abandoned = await scopedJson<CommerceOrderDetail>("GET", `${api}/orders/${active.sourceOrderId}`);
      expect(abandoned.notes, "Solo se limpia el pedido de un intento previo de esta prueba local.").toMatch(/^E2E-PED-/);
    } else {
      expect(active.lines.every(line => line.description.startsWith("Producto E2E ")), "No se reinicia una venta ajena a los productos de esta regresión local.").toBe(true);
    }
    await scopedJson("POST", `${api}/pos/drafts/${active.draftId}/reset`, { expectedVersion: active.version }, { "Idempotency-Key": randomUUID() });
  }
  const withSellerAndChannel = scenario.method === "Credit" && scenario.count === 2;
  const withSeller=withSellerAndChannel&&process.env.AURALY_E2E_ORDERS_INCLUDE_SELLER!=="0";
  const channel = withSellerAndChannel ? await scopedJson<{id:string}>("POST", `${api}/pricing/segments`, {
    name: `Canal pedido E2E ${randomUUID().slice(0,8)}`, channelStrategy: "PercentageOverBasePrice", channelValue: 10,
  }) : null;
  const customer = await scopedJson<CustomerAcceptance>("POST", `${api}/customers`, {
    ...await realPartyRequest(context, `Cliente E2E ${randomUUID().slice(0, 8)}`),
    ...(channel ? { pricing: { priceChannelId: channel.id } } : {}),
  });
  if (scenario.method === "Credit") await scopedJson("PUT", `${api}/customers/${customer.customerId}/credit`, {
    businessId, creditLimit: 1_000_000, defaultDueDays: 30, isCreditEnabled: true,
  });
  const party = await scopedJson<PartyWorkspaceDetail>("GET", `${api}/parties/${customer.partyId}`);
  const site = party.sites?.find(item => item.isActive) ?? party.primarySite;
  expect(site?.isActive, "El cliente necesita una sede activa explícita.").toBe(true);
  const productResponse = page.waitForResponse(response => response.request().method() === "POST" &&
    response.url().endsWith(`${api}/products`));
  const productName = await createRealProduct(page);
  const createdProduct = await (await productResponse).json() as CatalogProductDetail;
  expect(createdProduct.manageInventory).toBe(true);
  const reasons = await scopedJson<InventoryReasonItem[]>("GET", `${api}/reasons?reasonType=InventoryAdjustment`);
  const openingReason = reasons.find(reason => reason.code === "INITIAL_BALANCE" && reason.isActive);
  expect(openingReason, "La fixture local necesita su motivo activo de entrada inicial.").toBeTruthy();
  const stockDocumentId = randomUUID();
  const openingStock = scenario.method === "Cash" && scenario.count === 2 && workspace!.warehouseAllowsNegativeStockSales ? 1 : 20;
  await scopedJson("POST", `${api}/inventory-adjustments/confirm`, {
    documentId: stockDocumentId, businessId, warehouseId: workspace!.warehouseId,
    occurredAt: new Date().toISOString(), reasonCode: openingReason!.code,
    costCenterId: center.costCenterId, notes: "Existencias de la regresión local de pedidos",
    lines: [{ lineNumber: 1, productId: createdProduct.productId, quantityChange: openingStock, explicitUnitCost: 10000 }],
  }, { "Idempotency-Key": `inventory-adjustment-${stockDocumentId}` });
  const balancesPath = `${api}/inventory/balances?warehouseId=${workspace!.warehouseId}&productId=${createdProduct.productId}&page=1&pageSize=50`;
  await expect.poll(async () => {
    const balances = await scopedJson<InventoryPage<InventoryBalanceItem>>("GET", balancesPath);
    return balances.items[0]?.quantityOnHand;
  }, { timeout: 30_000, intervals: [500, 1000, 2000], message: "El ajuste inicial debe estar aplicado antes de vender" }).toBe(openingStock);
  const catalog = await scopedJson<SellerCatalogPage>("POST", `${api}/seller-orders/catalog`, {
    businessId, warehouseId: workspace!.warehouseId, customerId: customer.customerId, search: productName, skip: 0, take: 10,
  });
  const product = catalog.items.find(item => item.name === productName);
  expect(product).toBeTruthy();
  expect(product!.manageStock).toBe(true);
  expect(product!.unitPrice).toBeGreaterThan(0);
  expect(product!.documentUnitCost).toBeGreaterThan(0);
  if (channel) expect(product!.priceSource).toBe("PriceChannel");
  const seller = withSeller ? (await scopedJson<{items:Array<{roleId:string;displayName:string}>}>("GET",
    `${api}/parties/role-options?role=Seller&page=1&pageSize=10`)).items[0] : null;
  if (withSeller) expect(seller).toBeTruthy();
  const tag = `E2E-PED-${randomUUID()}`;
  const orders: SellerOrderResult[] = [];
  // The first order starts in the actual direct-sale screen; the remaining
  // independent orders prepare the bounded batch through the same public writer.
  await page.goto("/pos?workspace=change");
  await expect(page.getByRole("button",{name:"Continuar a ventas",exact:true})).toBeVisible();
  const warehousePicker=page.getByRole("combobox").filter({hasText:"Selecciona bodega"});
  if(await warehousePicker.count()){
    await warehousePicker.click();
    await page.getByRole("option").filter({hasText:workspace!.warehouseName}).first().click();
  }
  const centerPicker = page.getByRole("combobox", { name: "Centro de costo de facturación", exact: true });
  await centerPicker.click();
  await page.getByPlaceholder("Buscar centro por código o nombre…").fill(center.code);
  await page.getByRole("option", { name: `${center.code} · ${center.name}`, exact: true }).click();
  await page.getByRole("button", { name: "Comprobante de venta", exact: true }).click();
  const loadedDraft = page.waitForResponse(response => new URL(response.url()).pathname.endsWith("/pos/drafts/active") && response.ok());
  await page.getByRole("button", { name: "Continuar a ventas", exact: true }).click();
  expect((await (await loadedDraft).json()).lines).toHaveLength(0);
  await expect(page.getByRole("region", { name: "Catálogo de tiendas", exact: true })).toHaveCount(0);
  await page.locator("#pos-scanner").fill(product!.productCode);
  await page.locator("#pos-scanner").press("Enter");
  await expect(page.getByRole("spinbutton", { name: `Cantidad de ${productName}`, exact: true })).toHaveValue("1");
  await expect(page.locator("#pos-scanner")).toBeEnabled();
  await page.keyboard.press("F7");
  const customerPicker = page.getByRole("dialog", { name: "Buscar cliente", exact: true });
  await customerPicker.getByPlaceholder("Nombre o identificación").fill(party.displayName);
  await customerPicker.locator("button").filter({ hasText: party.displayName }).click();
  await expect(customerPicker).toBeHidden();
  if (seller) {
    await page.getByRole("button", { name: "Seleccionar vendedor", exact: true }).click();
    const picker = page.getByRole("dialog", { name: "Seleccionar vendedor", exact: true });
    await picker.getByRole("button").filter({ hasText: seller.displayName }).first().click();
    await expect(page.getByRole("button", { name: "Seleccionar vendedor", exact: true })).toContainText(seller.displayName);
  }
  const posSaved = page.waitForResponse(response => response.request().method() === "POST" && response.url().endsWith(`${api}/seller-orders`));
  await page.getByRole("button", { name: /^Guardar pedido/ }).click();
  const firstSaved = await posSaved;
  expect(firstSaved.ok(), await firstSaved.text()).toBe(true);
  orders.push(await firstSaved.json() as SellerOrderResult);
  await expect(page.getByRole("spinbutton", { name: /Cantidad de/ })).toHaveCount(0);
  for (let index = 1; index < scenario.count; index++) {
    orders.push(await scopedJson<SellerOrderResult>("POST", `${api}/seller-orders`, {
      businessId, warehouseId: workspace!.warehouseId, customerId: customer.customerId, partySiteId: site!.partySiteId,
      routeId: null, routeStopId: null, capturedOffline: false, notes: `${tag}-${index}`, sellerId: seller?.roleId ?? null,
      idempotencyKey: randomUUID(), lines: [{ productId: product!.productId, description: product!.name,
        quantity: 1, unitPrice: product!.unitPrice, discountAmount: 0, priceSource: product!.priceSource,
        documentUnitCost: product!.documentUnitCost }],
    }));
  }
  expect(orders.every(order => order.status === "Confirmed")).toBe(true);
  await page.goto("/dashboard/orders");
  const card = page.locator("article").filter({ has: page.getByRole("checkbox", { name: `Seleccionar ${orders[0].orderNumber}`, exact: true }) });
  await card.getByRole("button", { name: "Detalle", exact: true }).click();
  await page.getByRole("dialog", { name: `Pedido ${orders[0].orderNumber}`, exact: true })
    .getByRole("button", { name: "Editar pedido completo", exact: true }).click();
  const editing = page.getByRole("dialog", { name: `Editar ${orders[0].orderNumber}`, exact: true });
  await editing.getByRole("button", { name: "1", exact: true }).click();
  const quantity = page.getByRole("dialog", { name: "Cantidad", exact: true });
  await quantity.getByRole("textbox").fill("2");
  await quantity.getByRole("button", { name: "Aplicar", exact: true }).click();
  const changedNote = `${tag}-EDITADO`;
  await editing.getByRole("textbox", { name: "Observación del pedido", exact: true }).fill(changedNote);
  const updating = page.waitForResponse(response => response.request().method() === "PUT" && response.url().endsWith(`/seller-orders/${orders[0].orderId}`));
  await editing.getByRole("button", { name: /^Actualizar pedido/ }).click();
  const updated = await updating;
  expect(updated.ok(), await updated.text()).toBe(true);
  await expect(editing).toBeHidden();
  const afterEdit = await scopedJson<CommerceOrderDetail>("GET", `${api}/orders/${orders[0].orderId}`);
  expect(afterEdit.notes).toBe(changedNote);
  expect(afterEdit).toMatchObject({ customerId: customer.customerId, partySiteId: site!.partySiteId });
  expect(afterEdit.lines).toHaveLength(1);
  expect(afterEdit.lines[0]).toMatchObject({ productId: product!.productId, quantity: 2, unitPrice: product!.unitPrice });
  expect(afterEdit.total).toBe(product!.unitPrice * 2);
  expect(afterEdit.sellerId ?? null).toBe(seller?.roleId ?? null);
  await page.getByRole("button", { name: `Recuperar ${orders[0].orderNumber}`, exact: true }).click();
  await expect(page).toHaveURL(/\/pos(?:\?|$)/);
  const posQuantity = page.getByRole("spinbutton", { name: `Cantidad de ${productName}`, exact: true });
  await expect(posQuantity).toHaveValue("2", { timeout: 30_000 });
  await page.getByRole("button", { name: "Observación del pedido", exact: true }).click();
  const note = page.getByRole("dialog", { name: "Observación del pedido", exact: true });
  await expect(note.getByRole("textbox")).toHaveValue(changedNote);
  const recoveredNote = `${tag}-CAJA`;
  await note.getByRole("textbox").fill(recoveredNote);
  await note.getByRole("button", { name: "Aplicar", exact: true }).click();
  await expect(note).toBeHidden();
  await expect(page.locator("#pos-scanner")).toBeEnabled();
  if (seller) await expect(page.getByRole("button", { name: "Seleccionar vendedor", exact: true })).toContainText(seller.displayName);
  await posQuantity.fill("3");
  await posQuantity.press("Enter");
  await page.getByRole("button", { name: /^Guardar cambios/ }).click();
  const confirmation = page.getByRole("alertdialog", { name: "¿Actualizar el pedido recuperado?", exact: true });
  const savingRecovered = page.waitForResponse(response => response.request().method() === "PUT" && response.url().endsWith(`/seller-orders/${orders[0].orderId}`));
  await confirmation.getByRole("button", { name: "Sí, actualizar", exact: true }).click();
  const recoveredSaved = await savingRecovered;
  expect(recoveredSaved.ok(), await recoveredSaved.text()).toBe(true);
  await expect(posQuantity).toHaveCount(0);
  const afterRecovery = await scopedJson<CommerceOrderDetail>("GET", `${api}/orders/${orders[0].orderId}`);
  expect(afterRecovery.orderId).toBe(orders[0].orderId);
  expect(afterRecovery).toMatchObject({ customerId: customer.customerId, partySiteId: site!.partySiteId });
  expect(afterRecovery.claim).toBeNull();
  expect(afterRecovery.notes).toBe(recoveredNote);
  expect(afterRecovery.lines[0]).toMatchObject({ productId: product!.productId, quantity: 3, unitPrice: product!.unitPrice });
  expect(afterRecovery.total).toBe(product!.unitPrice * 3);
  await page.goto("/dashboard/orders");
  for (const order of orders) await page.getByRole("checkbox", { name: `Seleccionar ${order.orderNumber}`, exact: true }).check();
  await page.getByRole("button", { name: "Comprobante de venta", exact: true }).click();
  const printToggle = page.getByRole("button", { name: "Imprimir al facturar", exact: true });
  if (await printToggle.getAttribute("aria-pressed") === "true") await printToggle.click();
  await expect(printToggle).toHaveAttribute("aria-pressed", "false");
  const invoiceResponses: Response[] = [];
  const creditValidations: Response[] = [];
  page.on("response", response => {
    if (response.request().method() === "POST" && response.url().endsWith("/orders/invoice")) {
      invoiceResponses.push(response);
    }
    if (response.request().method() === "POST" && response.url().endsWith("/orders/invoice/credit-validation")) creditValidations.push(response);
  });
  if (scenario.method === "Credit") await page.getByRole("button", { name: "Crédito", exact: true }).click();
  await page.getByRole("combobox", { name: "Forma de pago del lote", exact: true }).click();
  const preferred = scenario.method === "Credit" ? process.env.AURALY_E2E_CREDIT_FORM_NAME : process.env.AURALY_E2E_CASH_FORM_NAME;
  if (preferred) await page.getByPlaceholder("Buscar forma de pago…", { exact: true }).fill(preferred);
  await (preferred ? page.getByRole("option").filter({ hasText: preferred }) : page.getByRole("option").first()).click();
  await page.getByRole("button", { name: `Emitir ${scenario.method === "Credit" ? "a crédito" : "de contado"} (${scenario.count})`, exact: true }).click();
  await expect(page.getByText(`${scenario.count} pedidos emitidos correctamente.`, { exact: true })).toBeVisible({ timeout: 90_000 });
  const emissions = await Promise.all(invoiceResponses.map(async response => {
    expect(response.ok(), await response.text()).toBe(true);
    return await response.json() as InvoiceOrdersResponse;
  }));
  expect(emissions).toHaveLength(scenario.count);
  const results = emissions.flatMap(item => item.results);
  expect(creditValidations).toHaveLength(scenario.method === "Credit" ? 1 : 0);
  if (scenario.method === "Credit") {
    expect(creditValidations[0].ok()).toBe(true);
    expect(creditValidations[0].request().postDataJSON().orderIds.sort()).toEqual(orders.map(order => order.orderId).sort());
  }
  expect(results.map(item => item.orderId).sort()).toEqual(orders.map(item => item.orderId).sort());
  expect(results.every(item => item.status === "Invoiced" && item.documentId)).toBe(true);
  expect(new Set(results.map(item => item.documentId)).size).toBe(scenario.count);
  for (const result of results) await waitForRealPosting(context, result.documentId!);
  const portfolio = await scopedJson<{ items: Array<{ documentNumber: string; outstandingAmount: number }> }>("GET",
    `${api}/receivables?customerId=${customer.customerId}&page=1&pageSize=20`);
  for (const [index, result] of results.entries()) {
    const detail = await scopedJson<CommerceOrderDetail>("GET", `${api}/orders/${result.orderId}`);
    expect(detail.invoiceDocumentId).toBe(result.documentId);
    expect(detail).toMatchObject({ customerId: customer.customerId, partySiteId: site!.partySiteId });
    expect(detail.sellerId ?? null).toBe(seller?.roleId ?? null);
    const entry = await scopedJson<AccountingEntry>("GET", `${api}/accounting/entries/by-document/${result.documentId}`);
    expect(entry.debitTotal).toBeGreaterThan(0);
    expect(entry.debitTotal).toBe(entry.creditTotal);
    const receivable = portfolio.items.find(item => item.documentNumber === result.documentNumber);
    if (scenario.method === "Credit") expect(receivable?.outstandingAmount).toBeGreaterThan(0);
    else expect(receivable?.outstandingAmount ?? 0).toBe(0);
    const command = invoiceResponses[index].request();
    const replay = await scopedJson<InvoiceOrdersResponse>("POST", `${api}/orders/invoice`,
      command.postDataJSON(), { "Idempotency-Key": command.headers()["idempotency-key"] });
    expect(replay.isReplay).toBe(true);
    expect(replay.results[0].documentId).toBe(result.documentId);
  }
  const balances = await scopedJson<InventoryPage<InventoryBalanceItem>>("GET", balancesPath);
  expect(balances.items).toHaveLength(1);
  expect(balances.items[0].quantityOnHand).toBe(openingStock - scenario.count - 2);
  console.info(`Pedidos QA · saldo de venta de ${openingStock} a ${balances.items[0].quantityOnHand}`);
  await page.screenshot({ path: `test-results/pedidos-reales-${scenario.count}-${scenario.method}.png`, fullPage: true });
});
