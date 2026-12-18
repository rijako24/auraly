import { randomUUID } from "node:crypto";
import { expect, test, type Locator, type Page } from "@playwright/test";
import { realAccountingContext, realPartyRequest, waitForRealPosting } from "./support/real-accounting-workspace";
import type { GoodsReceiptAcceptance, GoodsReceiptDetail, GoodsReceiptOptions, GoodsReceiptProductPage } from "../src/services/api/goods-receipts";
import type { SupplierAcceptance } from "../src/services/api/parties";
import type { CatalogProductDetail, CreateCatalogProductRequest } from "../src/services/api/products";
import type { PurchaseOrderDetail } from "../src/services/api/purchase-orders";
import type { TaxProfile } from "../src/services/api/tax-profiles";

const supplierProducts = "/api/commerce/v1/goods-receipts/supplier-products";

async function selectOption(page: Page, combo: Locator, label: string) {
  await combo.click();
  await page.getByRole("option").filter({ hasText: label }).first().click();
}

test("agrega desde la UI productos vinculados y nuevos en una orden y en una recepción", async ({ page }) => {
  test.setTimeout(240_000);
  test.skip(!["local", "dev"].includes(process.env.AURALY_E2E_TARGET ?? ""), "Requiere una base local de QA o Auraly DEV.");
  const context = await realAccountingContext(page);
  const { scopedJson, businessId } = context;
  const accounting = await scopedJson<{ status: string }>("GET", "/api/commerce/v1/accounting/readiness");
  expect(accounting.status, "La base QA debe tener contabilidad activa.").toBe("Ready");
  const marker = randomUUID().slice(0, 8);
  const supplierName = `Proveedor de compra UI ${marker}`;
  const otherName = `Proveedor original UI ${marker}`;
  const supplierRequest = await realPartyRequest(context, supplierName);
  const supplier = await scopedJson<SupplierAcceptance>("POST", "/api/commerce/v1/suppliers", {
    ...supplierRequest, purchaseEvidencePolicy: "InternalReceiptVoucher", defaultPaymentDueDays: 0,
  });
  const other = await scopedJson<SupplierAcceptance>("POST", "/api/commerce/v1/suppliers", {
    ...supplierRequest, operationId: randomUUID(),
    party: { ...supplierRequest.party, displayName: otherName, legalName: otherName,
      identification: String(Number(supplierRequest.party.identification) + 1) },
    purchaseEvidencePolicy: "InternalReceiptVoucher", defaultPaymentDueDays: 0,
  });
  const tax = (await scopedJson<TaxProfile[]>("GET", "/api/commerce/v1/tax-profiles")).find(profile => profile.rate === 0 && profile.isActive);
  expect(tax, "La sede de pruebas debe tener un perfil de IVA 0.").toBeTruthy();

  async function product(label: string, primary: SupplierAcceptance, name: string, packed: boolean) {
    const request: CreateCatalogProductRequest = {
      businessId, productCode: "", reference: `${label}-${marker}`, name: `${label} ${marker}`, description: "Prueba local de compra",
      baseUnitCode: "KG", manageInventory: true, allowsFractionalSale: true, isWeighable: false, scale: null,
      isGenericProduct: false, productCategoryId: null, productBrandId: null, link: null,
      taxProfileId: tax!.taxProfileId, purchaseTaxProfileId: tax!.taxProfileId, purchaseTaxTreatment: "NotApplicable",
      barcodes: [], identifiers: [], prices: [{ amount: 12500, currencyCode: "COP", costBasisAmount: 10000, targetMarginPercent: 20 }],
      suppliers: [{ supplierId: primary.supplierId, name, isPrimary: true,
        identification: primary === supplier ? supplierRequest.party.identification : String(Number(supplierRequest.party.identification) + 1),
        supplierProductCode: `${label}-${marker}`, baseUnitCost: 10000 }],
      purchasePackage: packed ? { code: "Caja", unitsPerPackage: 10 } : null,
    };
    return scopedJson<CatalogProductDetail>("POST", "/api/commerce/v1/products", request);
  }
  const linked = await product("Vinculado", supplier, supplierName, false);
  const newOrderItem = await product("Nuevo en orden", other, otherName, true);
  const newReceiptItem = await product("Nuevo en recepción", other, otherName, true);
  const warehouse = (await scopedJson<GoodsReceiptOptions>("GET", "/api/commerce/v1/goods-receipts/options")).warehouses[0] ??
    await scopedJson<{ warehouseId: string; name: string }>("POST", "/api/commerce/v1/inventory/warehouse-masters", {
      name: `Bodega de compras QA ${marker}`, allowNegativeStockSales: false,
      priceFormationCostBasis: "LatestReceiptCost", useForSales: true, isActive: true,
    });
  let centers = await scopedJson<{ items: Array<{ costCenterId: string; code: string; name: string }> }>(
    "GET", "/api/commerce/v1/accounting/cost-centers?isActive=true&pageSize=10");
  if (!centers.items.length) {
    await scopedJson("POST", "/api/commerce/v1/accounting/cost-centers", { code: "QA-COMPRA", name: "Centro de compra QA" });
    centers = await scopedJson("GET", "/api/commerce/v1/accounting/cost-centers?isActive=true&pageSize=10");
  }
  const center = centers.items[0];
  expect(center).toBeTruthy();

  const links: Array<{ supplierId: string; productId: string }> = [];
  page.on("request", request => {
    if (request.method() === "POST" && new URL(request.url()).pathname === supplierProducts) links.push(request.postDataJSON());
  });

  async function selectSupplier(dialog: Locator, label: string) {
    await dialog.getByRole("combobox", { name: label }).click();
    await page.getByPlaceholder(/Buscar por nombre o identificación/).fill(supplierName);
    await page.getByRole("option").filter({ hasText: supplierName }).first().click();
  }

  async function selectContext(dialog: Locator, centerLabel: string) {
    await selectOption(page, dialog.getByText("Bodega", { exact: true }).locator("..").getByRole("combobox"), warehouse.name);
    const combo = dialog.getByRole("combobox", { name: centerLabel });
    if (!(await combo.textContent())?.includes(center.name)) await selectOption(page, combo, center.name);
  }

  async function add(dialog: Locator, search: Locator, item: CatalogProductDetail, unassociated: boolean) {
    if (unassociated) await dialog.getByRole("button", { name: "Buscar en todo el catálogo" }).click();
    const before = links.length;
    await search.click();
    const matches = page.waitForResponse(response => {
      const url = new URL(response.url());
      return response.request().method() === "GET" &&
        url.pathname.endsWith("/goods-receipts/products") && url.searchParams.get("search") === item.reference;
    }, { timeout: 25_000 });
    await search.fill(item.reference!);
    const pageResponse = await matches;
    expect(pageResponse.ok(), await pageResponse.text()).toBe(true);
    const results = await pageResponse.json() as GoodsReceiptProductPage;
    expect(results.items.find(product => product.productId === item.productId)?.isAssociated).toBe(!unassociated);
    await search.click();
    const option = page.getByRole("option").filter({ hasText: item.name });
    await expect(option).toBeVisible();
    expect(links).toHaveLength(before);
    await option.click();
    const row = dialog.getByRole("row").filter({ hasText: item.name });
    await expect(row).toBeVisible();
    await expect(dialog.getByRole("heading", { name: "Asociar producto al proveedor" })).toHaveCount(0);
    if (unassociated) expect(links.slice(before)).toEqual([{ supplierId: supplier.supplierId, productId: item.productId }]);
    else expect(links).toHaveLength(before);
    return row;
  }

  await page.goto("/dashboard/purchasing/purchase-orders");
  await page.getByRole("button", { name: "Nueva orden", exact: true }).click();
  const order = page.getByRole("dialog", { name: "Nueva orden de compra" });
  await selectSupplier(order, "Seleccionar proveedor");
  await selectContext(order, "Centro de costo de la orden");
  const orderSearch = order.getByTestId("supplier-product-picker-search");
  const orderLinked = await add(order, orderSearch, linked, false);
  await expect(orderLinked).toContainText("KG");
  await orderLinked.getByRole("textbox", { name: `Cantidad de ${linked.name}` }).fill("3");
  const orderNew = await add(order, orderSearch, newOrderItem, true);
  const orderPresentation = orderNew.getByRole("combobox", { name: `Presentación de ${newOrderItem.name}` });
  await expect(orderPresentation).toHaveText("KG");
  await selectOption(page, orderPresentation, "Caja · 10 KG");
  await orderNew.getByRole("textbox", { name: `Cantidad de ${newOrderItem.name}` }).fill("2");

  const submittedOrder = page.waitForResponse(response => response.request().method() === "POST" &&
    new URL(response.url()).pathname.endsWith("/purchase-orders/confirm"), { timeout: 30_000 });
  await order.getByRole("button", { name: "Confirmar orden" }).click();
  const orderResponse = await submittedOrder;
  expect(orderResponse.ok(), await orderResponse.text()).toBe(true);
  const acceptedOrder = await orderResponse.json() as { purchaseOrderId: string };
  const storedOrder = await scopedJson<PurchaseOrderDetail>("GET", `/api/commerce/v1/purchase-orders/${acceptedOrder.purchaseOrderId}`);
  expect(storedOrder.lines.map(line => [line.productId, line.presentationName, line.presentationQuantity, line.orderedQuantity])).toEqual([
    [linked.productId, "KG", 3, 3], [newOrderItem.productId, "Caja", 2, 20],
  ]);

  await page.goto("/dashboard/purchasing/goods-receipts");
  await page.getByRole("button", { name: "Nueva compra" }).click();
  const receipt = page.getByRole("dialog", { name: "Recepción de compra" });
  await selectSupplier(receipt, "Seleccionar proveedor y sede");
  await selectContext(receipt, "Centro de costo de compra");
  const evidence = receipt.getByRole("combobox", { name: "Tipo de soporte" });
  if (!(await evidence.textContent())?.includes("Comprobante interno")) await selectOption(page, evidence, "Comprobante interno");
  const receiptSearch = receipt.getByPlaceholder(/^Escanea o busca/);
  const receiptLinked = await add(receipt, receiptSearch, linked, false);
  await receiptLinked.getByRole("textbox", { name: "Cantidad en KG" }).fill("4");
  await receiptLinked.getByRole("textbox", { name: `Costo unitario de ${linked.name}` }).fill("6000");
  const receiptNew = await add(receipt, receiptSearch, newReceiptItem, true);
  const receiptPresentation = receiptNew.getByRole("combobox", { name: `Presentación de ${newReceiptItem.name}` });
  await expect(receiptPresentation).toHaveText("KG");
  await selectOption(page, receiptPresentation, "Caja · 10 KG");
  await receiptNew.getByRole("textbox", { name: "Cantidad en Caja" }).fill("2");
  await receiptNew.getByRole("textbox", { name: `Costo unitario de ${newReceiptItem.name}` }).fill("6000");
  await expect(receiptNew).toContainText(/2 caja × 10 = 20 KG/i);

  const confirmStartedAt = Date.now();
  const submittedReceipt = page.waitForResponse(response => response.request().method() === "POST" &&
    new URL(response.url()).pathname.endsWith("/goods-receipts/confirm"), { timeout: 60_000 });
  await receipt.getByRole("button", { name: "Confirmar entrada" }).click();
  const receiptResponse = await submittedReceipt;
  expect(receiptResponse.ok(), await receiptResponse.text()).toBe(true);
  const acceptanceMs = Math.round(receiptResponse.request().timing().responseStart);
  const acceptedReceipt = await receiptResponse.json() as GoodsReceiptAcceptance;
  const receiptPath = `/api/commerce/v1/goods-receipts/${acceptedReceipt.documentId}`;
  await expect.poll(async () => (await scopedJson<GoodsReceiptDetail>("GET", receiptPath)).status,
    { timeout: 45_000 }).toBe("Processed");
  const processedMs = Date.now() - confirmStartedAt;
  await waitForRealPosting(context, acceptedReceipt.documentId);
  console.log(`Compra ${acceptedReceipt.documentNumber} (${acceptedReceipt.documentId}): aceptación ${acceptanceMs} ms, procesada ${processedMs} ms, asiento confirmado en ${Date.now() - confirmStartedAt} ms.`);
  const storedReceipt = await scopedJson<GoodsReceiptDetail>("GET", receiptPath);
  expect(storedReceipt.lines.map(line => [line.productId, line.presentationName, line.presentationQuantity, line.quantity])).toEqual([
    [linked.productId, "KG", 4, 4], [newReceiptItem.productId, "Caja", 2, 20],
  ]);
  expect(storedReceipt.grandTotal).toBe(144_000);
  expect(links.map(link => link.productId)).toEqual([newOrderItem.productId, newReceiptItem.productId]);
  for (const item of [newOrderItem, newReceiptItem]) {
    const products = await scopedJson<GoodsReceiptProductPage>("GET",
      `/api/commerce/v1/goods-receipts/products?supplierId=${supplier.supplierId}&search=${encodeURIComponent(item.reference!)}`);
    expect(products.items.find(product => product.productId === item.productId)?.isAssociated).toBe(true);
  }
});

test("recupera una compra histórica de QA, elige el centro, guarda el borrador y confirma", async ({ page }) => {
  test.setTimeout(180_000);
  const receiptId = process.env.AURALY_E2E_LEGACY_RECEIPT_ID;
  test.skip(!["local", "dev"].includes(process.env.AURALY_E2E_TARGET ?? "") || !receiptId,
    "Requiere una recepción de QA preparada sin centro de costo.");
  const { scopedJson } = await realAccountingContext(page);
  const receiptPath = `/api/commerce/v1/goods-receipts/${receiptId}`;
  const before = await scopedJson<GoodsReceiptDetail>("GET", receiptPath);
  expect(before.costCenterId).toBeNull();
  expect(before.supplierName).toMatch(/^Proveedor de compra UI /);
  expect(before.status).toBe("Processed");

  const centerPath = "/api/commerce/v1/accounting/cost-centers";
  const available = await scopedJson<{ items: Array<{ name: string; costCenterId: string }> }>(
    "GET", `${centerPath}?isActive=true&pageSize=10`);
  expect(available.items.length, "La sede QA debe tener al menos un centro activo.").toBeGreaterThan(0);
  const marker = randomUUID().slice(0, 8);
  const center = available.items.length > 1 ? available.items[0] :
    await scopedJson<{ name: string; costCenterId: string }>(
      "POST", centerPath, { code: `QA-${marker}`, name: `Centro compras QA ${marker}` });

  const url = `/dashboard/purchasing/goods-receipts?receiptId=${receiptId}`;
  const detail = page.getByRole("dialog", { name: before.documentNumber, exact: true });
  const editor = page.getByRole("dialog", { name: "Editar compra", exact: true });
  const combo = editor.getByRole("combobox", { name: "Centro de costo de compra" });
  const save = editor.getByRole("button", { name: "Guardar cambios", exact: true });
  async function openEditor() {
    await page.goto(url);
    await detail.getByRole("button", { name: "Editar compra" }).click();
    await expect(combo).toBeVisible();
  }
  await openEditor();
  await expect(combo).toBeEnabled();
  await expect(combo).toHaveText("Selecciona un centro de costo");
  await save.click();
  const warning = editor.getByRole("alert").filter({ hasText: "Selecciona el centro de costo." });
  await expect(warning).toBeInViewport({ ratio: 1 });
  await expect(combo).toBeFocused();
  await selectOption(page, combo, center.name);
  await editor.getByRole("button", { name: "Guardar borrador" }).click();
  await expect(editor).toBeHidden();
  await openEditor();
  await expect(combo).toContainText(center.name);
  const submitted = page.waitForResponse(response => response.request().method() === "POST" &&
    new URL(response.url()).pathname.endsWith("/goods-receipts/confirm"), { timeout: 60_000 });
  await save.click();
  const confirmation = await submitted;
  expect(confirmation.ok(), await confirmation.text()).toBe(true);
  await expect.poll(async () => (await scopedJson<GoodsReceiptDetail>("GET", receiptPath)).costCenterId,
    { timeout: 45_000 }).toBe(center.costCenterId);
  const after = await scopedJson<GoodsReceiptDetail>("GET", receiptPath);
  expect(after.grandTotal).toBe(before.grandTotal);
  console.log(`Compra histórica ${after.documentNumber}: centro guardado al confirmar la revisión.`);
});
