import { expect, test, type Locator, type Page } from "@playwright/test";
import { randomUUID } from "node:crypto";
import { realAccountingAuxiliary, realAccountingContext, realAccountingWorkspace, realPartyRequest, selectRealCashForm, waitForRealPosting } from "./support/real-accounting-workspace";
import { createRealProduct } from "./support/real-product";
import type { AccountingAccount, AccountingCostCenterPage, AccountingEntry, AccountingOpenPositionPage, SaveVoucherDraft, VoucherDraft } from "../src/services/api/accounting";
import type { GoodsReceiptAcceptance, GoodsReceiptDetail, GoodsReceiptDraft, GoodsReceiptCostVoucher, GoodsReceiptOptions, GoodsReceiptProductPage } from "../src/services/api/goods-receipts";
import type { PurchaseOrderDetail } from "../src/services/api/purchase-orders";
import type { ConfirmExpense, ExpenseDetail, ExpenseOptions } from "../src/services/api/expenses";
import type { SupplierAcceptance } from "../src/services/api/parties";
import { proposedAccountingDate } from "../src/lib/accounting-document-date";
import { formatCurrency } from "../src/lib/utils";
import type { PayablePage } from "../src/services/api/payables";
import type { WarehouseMasterItem } from "../src/services/api/inventory";
import type { PurchaseReturnAcceptance, ReturnableReceipt } from "../src/services/api/purchase-returns";
import type { CatalogProductDetail, CreateCatalogProductRequest } from "../src/services/api/products";
import type { TaxProfile } from "../src/services/api/tax-profiles";

function field(scope: Locator, label: RegExp | string) {
  return scope.getByText(label, { exact: typeof label === "string" }).locator("..");
}

test("edita una orden de compra y la bloquea al confirmar su recepción", async ({ page }) => {
  test.setTimeout(300_000);
  const context = await realAccountingContext(page);
  const { scopedJson, scopedResponse, businessId } = context;
  const productName = `Producto QA orden ${randomUUID().slice(0, 8)}`;
  const originalSupplierName = `Proveedor original QA ${randomUUID().slice(0, 8)}`;
  const originalSupplierRequest = await realPartyRequest(context, originalSupplierName);
  const originalSupplier = await scopedJson<SupplierAcceptance>("POST", "/api/commerce/v1/suppliers", {
    ...originalSupplierRequest, purchaseEvidencePolicy: "InternalReceiptVoucher", defaultPaymentDueDays: 15,
  });
  const tax = (await scopedJson<TaxProfile[]>("GET", "/api/commerce/v1/tax-profiles")).find(profile => profile.isActive && profile.rate === 0);
  expect(tax).toBeTruthy();
  await scopedJson<CatalogProductDetail>("POST", "/api/commerce/v1/products", {
    businessId, productCode: "", reference: randomUUID().slice(0, 8), name: productName, description: "Prueba de edición de orden",
    baseUnitCode: "EA", manageInventory: true, allowsFractionalSale: true, isWeighable: false, scale: null,
    isGenericProduct: false, productCategoryId: null, productBrandId: null, link: null, taxProfileId: tax!.taxProfileId,
    purchaseTaxProfileId: tax!.taxProfileId, purchaseTaxTreatment: "NotApplicable", barcodes: [], identifiers: [],
    prices: [{ amount: 12500, currencyCode: "COP", costBasisAmount: 10000, targetMarginPercent: 20 }],
    suppliers: [{ supplierId: originalSupplier.supplierId, name: originalSupplierName, isPrimary: true,
      identification: originalSupplierRequest.party.identification, supplierProductCode: null, baseUnitCost: 10000 }],
    purchasePackage: null,
  } satisfies CreateCatalogProductRequest);
  const supplierName = `QA orden proveedor ${randomUUID().slice(0, 8)}`;
  const supplier = await scopedJson<SupplierAcceptance>("POST", "/api/commerce/v1/suppliers", {
    ...await realPartyRequest(context, supplierName), purchaseEvidencePolicy: "InternalReceiptVoucher", defaultPaymentDueDays: 15,
  });
  const options = await scopedJson<GoodsReceiptOptions>("GET", "/api/commerce/v1/goods-receipts/options");
  const warehouse = options.warehouses[0] ?? await scopedJson<WarehouseMasterItem>("POST",
    "/api/commerce/v1/inventory/warehouse-masters", {
      name: `Bodega QA orden ${randomUUID().slice(0, 8)}`, allowNegativeStockSales: false,
      priceFormationCostBasis: "LatestReceiptCost", useForSales: true, isActive: true,
    });
  const catalog = await scopedJson<GoodsReceiptProductPage>("GET",
    `/api/commerce/v1/goods-receipts/products?supplierId=${supplier.supplierId}&includeUnassociated=true&search=${encodeURIComponent(productName)}&pageSize=10`);
  const product = catalog.items.find(item => item.name === productName);
  expect(product).toMatchObject({ isAssociated: false });
  const { items: [center] } = await scopedJson<AccountingCostCenterPage>("GET",
    "/api/commerce/v1/accounting/cost-centers?isActive=true&pageSize=1");
  expect(center).toBeTruthy();
  const unassociatedOrderId = randomUUID();
  const rejected = await scopedResponse("POST", "/api/commerce/v1/purchase-orders/confirm", {
    purchaseOrderId: unassociatedOrderId, businessId, warehouseId: warehouse.warehouseId, supplierId: supplier.supplierId,
    orderedAt: new Date().toISOString(), currencyCode: "COP", costCenterId: center.costCenterId, lines: [{
      lineId: randomUUID(), lineNumber: 1, productId: product!.productId, description: productName, orderedQuantity: 2.75,
      unitCost: 4000, discountAmount: 0, taxCode: product!.taxCode, taxRate: product!.taxRate, taxTreatment: product!.taxTreatment,
      presentationName: "Unidad", presentationQuantity: 2.75, unitsPerPresentation: 1,
    }],
  }, { "Idempotency-Key": `qa-missing-supplier-product-${unassociatedOrderId}` });
  expect(rejected.status).toBe(400);
  expect(JSON.stringify(rejected.body)).toContain("asociado con el proveedor");

  await page.goto("/dashboard/purchasing/purchase-orders");
  await page.getByRole("button", { name: "Nueva orden", exact: true }).click();
  const order = page.getByRole("dialog", { name: "Nueva orden de compra" });
  await order.getByRole("combobox", { name: "Seleccionar proveedor", exact: true }).click();
  await page.getByPlaceholder("Buscar por nombre o identificación…").fill(supplierName);
  await page.getByRole("option").filter({ hasText: supplierName }).click();
  await field(order, "Bodega").getByRole("combobox").click();
  await page.getByRole("option", { name: warehouse.name, exact: true }).click();
  await order.getByRole("combobox", { name: "Centro de costo de la orden" }).click();
  await page.getByRole("option", { name: `${center.code} · ${center.name}`, exact: true }).click();
  await order.getByRole("button", { name: "Buscar en todo el catálogo" }).click();
  await order.getByTestId("supplier-product-picker-search").fill(productName);
  let releaseSuggestion!: () => void;
  const pendingSuggestion = new Promise<void>(resolve => { releaseSuggestion = resolve; });
  await page.route("**/purchase-orders/suggestions", async route => {
    await pendingSuggestion;
    await route.continue();
  }, { times: 1 });
  const quantity = order.getByRole("textbox", { name: `Cantidad de ${productName}` });
  try {
    await page.getByRole("option").filter({ hasText: productName }).click();
    await quantity.fill("2,75");
  } finally {
    releaseSuggestion();
  }
  await expect(order.getByRole("button", { name: "Aplicar todos los sugeridos" })).toBeEnabled();
  await expect(quantity).toHaveValue("2.75");
  const orderResponse = page.waitForResponse(response => response.request().method() === "POST" && response.url().endsWith("/purchase-orders/confirm"));
  await order.getByRole("button", { name: "Confirmar orden" }).click();
  const confirmedOrderResponse = await orderResponse;
  expect(confirmedOrderResponse.status(), await confirmedOrderResponse.text()).toBe(201);
  const confirmedOrder = await confirmedOrderResponse.json() as { purchaseOrderId: string; documentNumber: string };
  await expect(order).toBeHidden();
  const orderPath = `/api/commerce/v1/purchase-orders/${confirmedOrder.purchaseOrderId}`;
  await page.getByText(confirmedOrder.documentNumber, { exact: true }).click();
  await page.getByRole("button", { name: "Editar orden", exact: true }).click();
  const editor = page.getByRole("dialog", { name: `Editar orden ${confirmedOrder.documentNumber}` });
  const save = editor.getByRole("button", { name: "Guardar cambios", exact: true });
  await expect(save).toBeDisabled();
  await editor.getByRole("textbox", { name: `Cantidad de ${productName}` }).fill("3.25");
  await editor.getByRole("textbox", { name: `Costo unitario de ${productName}` }).fill("8200");
  await editor.getByRole("textbox", { name: `Descuento de ${productName}` }).fill("50");
  await editor.getByLabel("Motivo de la edición").fill("Cantidad corregida después de confirmar");
  const amending = page.waitForResponse(response => response.request().method() === "POST" &&
    response.url().endsWith("/purchase-orders/confirm"));
  await save.click();
  const amended = await amending;
  expect(amended.ok(), await amended.text()).toBe(true);
  await expect(editor).toBeHidden();
  const revisedOrder = await scopedJson<PurchaseOrderDetail>("GET", orderPath);
  expect(revisedOrder).toMatchObject({ documentNumber: confirmedOrder.documentNumber, amendmentNumber: 1,
    lines: [{ productId: product!.productId, orderedQuantity: 3.25, unitCost: 8200, discountAmount: 50 }] });

  await page.goto("/dashboard/purchasing/goods-receipts");
  await page.getByRole("button", { name: "Nueva compra" }).click();
  const receipt = page.getByRole("dialog", { name: "Recepción de compra" });
  await receipt.getByRole("button", { name: "Confirmar entrada" }).click();
  const validation = receipt.getByRole("alert").filter({ hasText: "Selecciona el proveedor." });
  await expect(validation).toContainText("Selecciona la bodega.");
  await field(receipt, "Bodega").getByRole("combobox").click();
  await page.getByRole("option", { name: new RegExp(warehouse.code) }).click();
  await expect(validation).not.toContainText("Selecciona la bodega.");
  await receipt.getByText("Sin orden de compra", { exact: true }).click();
  await page.getByRole("option").filter({ hasText: confirmedOrder.documentNumber }).click();
  await expect(receipt.getByRole("textbox", { name: "Proveedor de la orden" })).toHaveValue(supplierName);
  await expect(field(receipt, "Bodega").getByRole("combobox")).toBeDisabled();
  await expect(receipt.getByRole("button", { name: /Asociar/ })).toHaveCount(0);
  await expect(receipt.getByRole("row", { name: new RegExp(productName) })
    .getByRole("textbox", { name: "Cantidad en Unidad" })).toHaveValue("3.25");
  await expect(validation).toHaveCount(0);
  const receiptResponse = page.waitForResponse(response => response.request().method() === "POST" && response.url().endsWith("/goods-receipts/confirm"));
  await receipt.getByRole("button", { name: "Confirmar entrada" }).click();
  const acceptedReceiptResponse = await receiptResponse;
  expect(acceptedReceiptResponse.status(), await acceptedReceiptResponse.text()).toBe(202);
  const accepted = await acceptedReceiptResponse.json() as GoodsReceiptAcceptance;
  await expect.poll(async () => (await scopedJson<GoodsReceiptDetail>("GET", `/api/commerce/v1/goods-receipts/${accepted.documentId}`)).status,
    { timeout: 45_000 }).toBe("Processed");
  const completed = await scopedJson<PurchaseOrderDetail>("GET", orderPath);
  expect(completed).toMatchObject({ status: "Received", supplierId: supplier.supplierId, warehouseId: warehouse.warehouseId,
    lines: [{ productId: product!.productId, receivedQuantity: 3.25, remainingQuantity: 0 }] });
  await page.goto("/dashboard/purchasing/purchase-orders");
  await page.getByText(confirmedOrder.documentNumber, { exact: true }).click();
  await expect(page.getByRole("button", { name: "Editar orden", exact: true })).toHaveCount(0);
  await expect(page.getByText(completed.editBlockReason!, { exact: true })).toBeVisible();
});


async function selectFirst(page: Page, dialog: Locator, label: RegExp | string) {
  const combo = field(dialog, label).getByRole("combobox");
  await expect(combo).toBeEnabled({ timeout: 20_000 });
  await combo.click();
  const option = page.getByRole("option").first();
  await expect(option).toBeVisible({ timeout: 20_000 });
  await option.click();
}

async function chooseAnotherDate(page: Page, scope: Locator, label: string) {
  const trigger = field(scope, label).getByRole("button").first();
  const before = await trigger.textContent();
  await trigger.click();
  const days = page.locator('[data-radix-popper-content-wrapper]:visible button[aria-label*=" de "]:not(:disabled)');
  await expect(days.first()).toBeVisible();
  const anotherDate = await days.evaluateAll((buttons, previous) =>
    buttons.map(button => button.getAttribute("aria-label")).find(label => label && label !== previous?.trim()), before);
  expect(anotherDate, "El calendario debe ofrecer una fecha habilitada distinta de la actual.").toBeTruthy();
  await page.getByRole("button", { name: anotherDate!, exact: true }).click();
  await expect(trigger).not.toHaveText(before ?? "");
}

for (const unallocatedAsset of [false, true]) {
test(`recibe compra por UI, conserva foco y descuento y retoma el cargo existente sin duplicar su deuda (${unallocatedAsset ? "activo por distribuir" : "gasto"})`, async ({ page }) => {
  test.setTimeout(360_000);
  const context = await realAccountingWorkspace(page);
  const { scopedJson, businessId } = context;
  const supplierName = `Proveedor de cargos ${randomUUID().slice(0, 8)}`;
  const supplier = await scopedJson<SupplierAcceptance>("POST", "/api/commerce/v1/suppliers", {
    ...await realPartyRequest(context, supplierName), purchaseEvidencePolicy: "InternalReceiptVoucher", defaultPaymentDueDays: 0,
  });
  await scopedJson("PUT", `/api/commerce/v1/taxation/counterparty-profiles/${supplier.supplierId}`, {
    businessId, counterpartyId: supplier.supplierId, withholdings: [], responsibilities: [], jurisdictionCode: "11001",
  });
  const issuedAt = `${proposedAccountingDate(context.timeZone).slice(0, 4)}-01-01T10:00:00-05:00`;
  const dueDate = `${proposedAccountingDate(context.timeZone).slice(0, 4)}-01-31T10:00:00-05:00`;
  const { items: [center] } = await scopedJson<AccountingCostCenterPage>("GET",
    "/api/commerce/v1/accounting/cost-centers?isActive=true&pageSize=1");
  expect(center).toBeTruthy();
  let sourceId: string, sourceAccountCode: string, sourceAccountName: string;
  let sourceReferences: string[] = [];
  if (unallocatedAsset) {
    const parentId = randomUUID();
    const parentCode = `1398${BigInt(`0x${parentId.replaceAll("-", "").slice(0, 12)}`)}`;
    const parentName = `Agrupación de costos ${parentId.slice(0, 8)}`;
    await scopedJson("POST", "/api/commerce/v1/accounting/accounts", {
      accountId: parentId, tenantId: process.env.AURALY_E2E_TENANT_ID, code: parentCode,
      name: parentName, accountType: "Asset", allowsPosting: false, requiresParty: false,
    });
    await page.goto("/dashboard/accounting");
    await page.getByRole("button", { name: "Plan de cuentas", exact: true }).click();
    await page.getByRole("button", { name: "Nueva cuenta", exact: true }).click();
    const editor = page.getByRole("dialog", { name: "Nueva cuenta PUC", exact: true });
    await editor.getByLabel("Código PUC", { exact: true }).fill(`${parentCode}01`);
    await editor.getByLabel("Nombre", { exact: true }).fill(`Flete por distribuir ${parentId.slice(0, 8)}`);
    await editor.getByLabel("Tipo de cuenta", { exact: true }).click();
    await page.getByRole("option", { name: "Activo", exact: true }).click();
    await expect(editor.getByText(/Niveles básicos/)).toContainText(parentCode + "01");
    await editor.getByLabel("Naturaleza del saldo", { exact: true }).click();
    await page.getByRole("option", { name: "Débito", exact: true }).click();
    await editor.getByRole("combobox", { name: "Función financiera", exact: true }).click();
    await page.getByRole("option", { name: "Costos de compra por distribuir", exact: true }).click();
    await expect(editor.getByLabel("Cuenta bancaria vinculada", { exact: true })).toHaveCount(0);
    await expect(editor.getByLabel("Medio de pago del auxiliar", { exact: true })).toHaveCount(0);
    const creating = page.waitForResponse(response => response.request().method() === "POST" && new URL(response.url()).pathname.endsWith("/accounting/accounts"));
    await editor.getByRole("button", { name: "Crear cuenta", exact: true }).click();
    const createdResponse = await creating;
    expect(createdResponse.ok(), await createdResponse.text()).toBe(true);
    const asset = await createdResponse.json() as AccountingAccount;
    expect(asset.semantics).toMatchObject({ financialFunction: "UnallocatedPurchaseCost", balanceSide: "Debit", bankAccountId: null, paymentMethodOptionId: null });
    sourceAccountCode = asset.code; sourceAccountName = asset.name;
    const control = await realAccountingAuxiliary(context, "2298", "Liability", "Payable", "Credit", null, true);
    sourceId = randomUUID();
    const headerReference = `FLETE-${sourceId.slice(0, 8)}`;
    const payableReference = `GUIA-PROV-${sourceId.slice(0, 8)}`;
    sourceReferences = [headerReference, payableReference];
    const capture: SaveVoucherDraft = {
      documentId: sourceId, documentType: "ManualAccountingVoucher", payloadVersion: 4, occurredAt: issuedAt,
      voucherTypeCode: "Accounting", mainPartyId: supplier.partyId, conceptCode: "MANUAL_VOUCHER",
      description: "Flete todavía no incorporado al inventario", reference: headerReference, adjustment: null, rowVersion: null,
      lines: [
        { accountId: asset.accountId, partyId: supplier.partyId, costCenterId: center.costCenterId, description: "Flete por distribuir", debit: 5000, credit: 0, lineId: randomUUID() },
        { accountId: control.accountId, partyId: supplier.partyId, costCenterId: center.costCenterId, description: "Obligación del flete", debit: 0, credit: 5000, lineId: randomUUID(), reference: payableReference, dueDate },
      ],
    };
    const draft = await scopedJson<VoucherDraft>("PUT", `/api/commerce/v1/accounting/manual/drafts/${sourceId}`, capture);
    const sent = await scopedJson<VoucherDraft>("POST", `/api/commerce/v1/accounting/manual/drafts/${sourceId}/send`, { rowVersion: draft.rowVersion });
    expect(["Pending", "Posted"], sent.row.errorMessage ?? undefined).toContain(sent.status);
  } else {
    const expenseOptions = await scopedJson<ExpenseOptions>("GET", "/api/commerce/v1/expenses/options?includeDirectories=false");
    const concept = expenseOptions.concepts.find(item => item.isActive);
    expect(concept, "El gasto asistido necesita un concepto con su cuenta automática.").toBeTruthy();
    const expense: ConfirmExpense = {
      expenseId: randomUUID(), businessId, supplierId: supplier.supplierId, partySiteId: null, conceptId: concept!.conceptId,
      costCenterId: center.costCenterId, supplierDocumentNumber: null, issuedAt, dueDate, currencyCode: "COP", description: "Flete ya reconocido",
      taxExclusiveAmount: 5000, vatAmount: 0, withholdingJurisdictionCode: null, evidenceUrl: null, purchaseEvidenceType: "InternalReceiptVoucher",
    };
    await scopedJson("POST", "/api/commerce/v1/expenses/confirm", expense, { "Idempotency-Key": expense.expenseId });
    await expect.poll(async () => (await scopedJson<ExpenseDetail>("GET", `/api/commerce/v1/expenses/${expense.expenseId}`)).status,
      { timeout: 45_000 }).toBe("Processed");
    sourceId = expense.expenseId; sourceAccountCode = concept!.expenseAccountCode; sourceAccountName = concept!.expenseAccountName;
  }
  async function originalDebt() {
    const page = await scopedJson<AccountingOpenPositionPage>("GET", `/api/commerce/v1/accounting/open-positions?subledgerKind=Payable&partyId=${supplier.partyId}&page=1&pageSize=10`);
    const position = page.items.find(item => item.sourceDocumentId === sourceId);
    expect(position).toBeTruthy();
    return position!;
  }
  await waitForRealPosting(context, sourceId);
  const sourceEntry = await scopedJson<AccountingEntry>("GET", `/api/commerce/v1/accounting/entries/by-document/${sourceId}`);
  let budgetReads = 0;
  page.on("request", request => {
    if (request.method() === "GET" && request.url().endsWith(`/goods-receipts/cost-vouchers/${sourceEntry.entryId}`)) budgetReads += 1;
  });
  const warehouses = await scopedJson<WarehouseMasterItem[]>("GET", "/api/commerce/v1/inventory/warehouse-masters");
  if (!warehouses.some(item => item.isActive && item.useForGoodsReceipts)) {
    await scopedJson("POST", "/api/commerce/v1/inventory/warehouse-masters", {
      name: "Bodega de regresión local", allowNegativeStockSales: false,
      priceFormationCostBasis: "LatestReceiptCost", useForSales: true, isActive: true,
    });
  }
  const productName = await createRealProduct(page);
  await page.goto("/dashboard/purchasing/goods-receipts");
  await page.getByRole("button", { name: "Nueva compra" }).click();
  await expect(page.getByRole("heading", { name: "Recepción de compra" })).toBeVisible();
  const dialog = page.getByRole("dialog", { name: /Recepción de compra/ });
  await field(dialog, "Proveedor · sede").getByRole("combobox").click();
  await page.getByPlaceholder("Buscar por nombre o identificación…").fill(supplierName);
  await page.getByRole("option").filter({ hasText: supplierName }).click();
  await selectFirst(page, dialog, "Bodega");
  await dialog.getByRole("combobox", { name: "Centro de costo de compra" }).click();
  await page.getByRole("option", { name: `${center.code} · ${center.name}`, exact: true }).click();
  const evidence = dialog.getByRole("combobox", { name: "Tipo de soporte" });
  await evidence.click();
  await page.getByRole("option", { name: "Comprobante interno" }).click();
  await expect(field(dialog, "Fecha de emisión").locator("button")).toBeEnabled();
  await chooseAnotherDate(page, dialog, "Fecha de emisión");
  await expect(field(dialog, "Fecha de vencimiento").locator("button")).toBeEnabled();
  await chooseAnotherDate(page, dialog, "Fecha de vencimiento");

  const search = dialog.getByPlaceholder(/Escanea o busca por c.digo/);
  await dialog.getByRole("button", { name: /Buscar en todo el cat.logo/ }).click();
  await search.fill(productName);
  await expect(dialog.getByRole("option", { name: new RegExp(productName) })).toBeVisible({ timeout: 20_000 });
  await search.press("Enter");

  const quantity = dialog.getByLabel(/Cantidad en/).first();
  await expect(quantity).toBeFocused({ timeout: 20_000 });
  await dialog.getByLabel(`Costo unitario de ${productName}`).fill("10000");
  const commercialDiscount = dialog.getByLabel(`Descuento comercial (%) de ${productName}`);
  const discountColumn = await dialog.getByLabel(`Descuento de ${productName}`, { exact: true }).evaluate(input => input.closest("td")?.cellIndex);
  expect(await commercialDiscount.evaluate(input => input.closest("td")?.cellIndex)).toBe(discountColumn);
  expect(await dialog.getByLabel(`Costo unitario de ${productName}`).evaluate(input => input.closest("td")?.cellIndex)).not.toBe(discountColumn);
  await commercialDiscount.fill("10");
  await quantity.fill("10");
  await quantity.press("Enter");
  await expect(search).toBeFocused();
  await expect(quantity).toHaveValue("10");
  await expect(quantity).toHaveAccessibleName("Cantidad en unidad");
  await expect(dialog.getByRole("row").filter({ hasText: productName })).toContainText("90.000 COP");
  const notes = dialog.getByPlaceholder("Observaciones de recepción");
  await expect(notes).toHaveCSS("resize", "none");
  const withholdingHeading = dialog.getByText("Retenciones", { exact: true });
  await expect(withholdingHeading).toBeVisible();
  expect((await notes.boundingBox())!.y).toBeGreaterThan((await withholdingHeading.boundingBox())!.y);
  await dialog.getByText("Descuento financiero acordado con el proveedor", { exact: true }).click();
  await dialog.getByLabel("Descuento financiero (%)", { exact: true }).fill("5");
  await expect(dialog.getByText(/Descuento financiero pactado: .*no reduce la obligación/)).toBeVisible();

  expect(budgetReads).toBe(0);
  await expect(dialog.getByRole("button", { name: "Confirmar entrada", exact: true })).toBeEnabled();
  const costsToggle = dialog.getByRole("button", { name: /Facturas y otros costos/ });
  await expect(costsToggle).toHaveAttribute("aria-expanded", "false");
  await costsToggle.click();
  await expect(costsToggle).toHaveAttribute("aria-expanded", "true");
  await expect(dialog.getByRole("button", { name: "Agregar factura", exact: true })).toBeVisible();
  const loadingCostVouchers = page.waitForResponse(response => response.request().method() === "GET" &&
    new URL(response.url()).pathname === "/api/commerce/v1/goods-receipts/cost-vouchers", { timeout: 45_000 });
  await dialog.getByRole("button", { name: "Agregar comprobante", exact: true }).click();
  const costVouchers = await loadingCostVouchers;
  expect(costVouchers.ok(), await costVouchers.text()).toBe(true);
  const costDialog = page.getByRole("dialog", { name: "Agregar comprobantes a la compra" });
  await expect(costDialog.getByRole("combobox", { name: "Tercero de los comprobantes de compra" }))
    .toContainText(supplierName, { timeout: 25_000 });
  const sourceChoice = costDialog.getByRole("row").filter({ hasText: sourceAccountCode });
  await expect(sourceChoice).toContainText(sourceAccountName);
  for (const reference of sourceReferences) {
    const searching = page.waitForResponse(response => {
      const url = new URL(response.url());
      return url.pathname.endsWith("/goods-receipts/cost-vouchers") && url.searchParams.get("search") === reference;
    });
    await costDialog.getByPlaceholder("Buscar comprobantes del tercero…").fill(reference);
    const result = await searching;
    expect(result.ok(), await result.text()).toBe(true);
    await expect(sourceChoice.getByText(reference, { exact: true })).toBeVisible();
    await expect(sourceChoice).toContainText(sourceEntry.entryNumber);
    await expect(sourceChoice).toContainText("Flete todavía no incorporado al inventario");
  }
  await sourceChoice.getByRole("textbox", { name: /^Valor a cargar de/ }).fill("2000");
  await costDialog.getByRole("button", { name: "Aplicar comprobantes", exact: true }).click();
  await expect(costDialog).toBeHidden();
  const linkedVoucher = dialog.getByRole("button", { name: `Revisar comprobante ${sourceEntry.entryNumber}`, exact: true }).locator("../..");
  await expect(linkedVoucher).toContainText(supplierName);
  await dialog.getByRole("button", { name: "Agregar comprobante", exact: true }).click();
  const existingAmount = sourceChoice.getByRole("textbox", { name: /^Valor a cargar de/ });
  await expect(existingAmount).toHaveValue(/2\s?000/);
  await expect(sourceChoice).toContainText(/3[.\s]000/);
  await sourceChoice.getByRole("button", { name: /^Cargar todo el disponible/ }).click();
  await expect(existingAmount).toHaveValue(/5\s?000/);
  await existingAmount.fill("3000");
  await costDialog.screenshot({ path: `../work/recepcion-comprobante-costos-${unallocatedAsset ? "activo" : "gasto"}-real.png` });
  await costDialog.getByRole("button", { name: "Aplicar comprobantes", exact: true }).click();
  await expect(costDialog).toBeHidden();
  const saving = page.waitForResponse(response => response.request().method() === "PUT" && response.url().includes("/goods-receipts/drafts/"));
  await dialog.getByRole("button", { name: "Guardar borrador", exact: true }).click();
  const saveResponse = await saving;
  expect(saveResponse.ok(), await saveResponse.text()).toBe(true);
  const saved = await saveResponse.json() as GoodsReceiptDraft;
  expect(saved.referencedCostDocuments).toEqual([expect.objectContaining({ entryId: sourceEntry.entryId, mode: "Distribute", partyName: supplierName,
    lines: [expect.objectContaining({ functionalAmount: 3000 })] })]);
  expect(saved.financialDiscount).toMatchObject({ percent: 5, anticipateInCost: false });
  await expect(dialog).toBeHidden();
  await page.getByRole("row").filter({ hasText: supplierName }).click();
  await expect(dialog).toBeVisible();
  await expect(dialog.getByLabel("Descuento financiero (%)", { exact: true })).toHaveValue(/5/);
  await dialog.getByText("Descuento financiero acordado con el proveedor", { exact: true }).click();
  await costsToggle.click();
  await expect(dialog.getByText(sourceEntry.entryNumber, { exact: true })).toBeVisible();
  expect(budgetReads).toBe(0);

  const confirm = dialog.getByRole("button", { name: "Confirmar entrada" });
  await dialog.screenshot({ path: "../work/recepcion-real-descuento.png" });
  const confirming = page.waitForResponse(response => response.request().method() === "POST" && response.url().endsWith("/goods-receipts/confirm"));
  await confirm.focus();
  await page.keyboard.press("Enter");
  const confirmed = await confirming;
  expect(confirmed.ok(), await confirmed.text()).toBe(true);
  const accepted = await confirmed.json() as GoodsReceiptAcceptance;
  expect(confirmed.request().postDataJSON().lines[0].commercialDiscountPercent).toBe(10);
  const toast = page.getByText(/fue confirmada y enviada al motor/).last();
  await expect(toast).toBeVisible({ timeout: 20_000 });
  const documentNumber = accepted.documentNumber;
  await expect(toast).toContainText(documentNumber);
  await expect(dialog).toBeHidden({ timeout: 20_000 });
  const row = page.getByRole("row").filter({ hasText: documentNumber });
  await waitForRealPosting(context, accepted.documentId);
  // The cloud worker finishes after acceptance; inspect the authoritative
  // state through an explicit refresh rather than expecting runtime polling.
  await page.getByRole("button", { name: "Actualizar recepciones", exact: true }).click();
  await expect(row).toContainText("Procesada", { timeout: 20_000 });
  const detail = await scopedJson<GoodsReceiptDetail>("GET", `/api/commerce/v1/goods-receipts/${accepted.documentId}`);
  expect(detail.lines[0]).toMatchObject({ quantity: 10, unitCost: 10000, commercialDiscountPercent: 10, discountAmount: 10000, netAmount: 90000 });
  expect(detail.createsPayable).toBe(true);
  expect(detail.lines[0].allocatedLandedCostAmount).toBe(3000);
  expect(detail.referencedCostDocuments).toEqual([expect.objectContaining({ entryId: sourceEntry.entryId, mode: "Distribute", partyName: supplierName })]);
  expect(await originalDebt()).toMatchObject({ originalAmount: 5000, outstandingAmount: 5000 });
  expect(budgetReads).toBe(0);
  const available = await scopedJson<GoodsReceiptCostVoucher>("GET", `/api/commerce/v1/goods-receipts/cost-vouchers/${sourceEntry.entryId}`);
  expect(available.lines.reduce((sum, line) => sum + line.assignedFunctionalAmount, 0)).toBe(3000);
  const entry = await scopedJson<AccountingEntry>("GET", `/api/commerce/v1/accounting/entries/by-document/${accepted.documentId}`);
  expect(entry.debitTotal).toBeGreaterThan(0);
  expect(entry.debitTotal).toBe(entry.creditTotal);
  const payables = await scopedJson<PayablePage>("GET", `/api/commerce/v1/payables?page=1&pageSize=25&search=${encodeURIComponent(accepted.documentNumber)}`);
  expect(payables.items).toHaveLength(1);
  expect(payables.items[0]).toMatchObject({ documentNumber: accepted.documentNumber, status: "Open", paidAmount: 0 });
  expect(payables.items[0].originalAmount).toBe(detail.withholding?.netAmount ?? detail.functionalGrandTotal);
  expect(payables.items[0].outstandingAmount).toBe(payables.items[0].originalAmount);

  // The same received goods and original debt also traverse the unchanged
  // purchase-return screen; no second fixture or alternate financial writer.
  await page.goto("/dashboard/purchasing/purchase-returns");
  await page.getByRole("button", { name: "Nueva devolución", exact: true }).click();
  await page.getByPlaceholder("Entrada, factura, proveedor, bodega o producto").fill(documentNumber);
  const received = page.getByRole("row").filter({ hasText: documentNumber });
  await expect(received).toBeVisible();
  await received.click();
  const returning = page.getByRole("dialog", { name: "Nueva devolución", exact: true });
  await expect(returning).toContainText(productName);
  await returning.getByRole("textbox", { name: `Cantidad a devolver de ${productName}`, exact: true }).fill("4");
  await returning.getByRole("combobox", { name: "Motivo" }).click();
  await page.getByRole("option").first().click();
  const submissions: unknown[] = [];
  let acceptedReturn: PurchaseReturnAcceptance | undefined;
  await page.route("**/api/commerce/v1/purchase-returns/confirm", async route => {
    submissions.push(route.request().postDataJSON());
    if (submissions.length === 1) {
      const upstream = await route.fetch().catch(() => { throw new Error("No se pudo consultar la devolución real; revisa la conexión TLS del ejecutor de pruebas."); });
      expect(upstream.ok(), await upstream.text()).toBe(true);
      acceptedReturn = await upstream.json() as PurchaseReturnAcceptance;
      await route.fulfill({ status: 503, contentType: "application/problem+json",
        body: JSON.stringify({ detail: "La respuesta de confirmación es incierta. Reintenta el mismo comprobante." }) });
    } else await route.continue();
  });
  const uncertain = page.waitForResponse(response => response.request().method() === "POST"
    && response.url().endsWith("/purchase-returns/confirm"));
  await returning.getByRole("button", { name: "Confirmar devolución", exact: true }).click();
  expect((await uncertain).status()).toBe(503);
  await expect(returning).toBeVisible();
  await expect(page.getByText("La respuesta de confirmación es incierta. Reintenta el mismo comprobante.", { exact: true })).toBeVisible();
  const returnResponse = page.waitForResponse(response => response.request().method() === "POST"
    && response.url().endsWith("/purchase-returns/confirm"));
  await returning.getByRole("button", { name: "Confirmar devolución", exact: true }).click();
  const returnedResponse = await returnResponse;
  expect(returnedResponse.ok(), await returnedResponse.text()).toBe(true);
  const returned = await returnedResponse.json() as PurchaseReturnAcceptance;
  expect(submissions).toHaveLength(2);
  expect(submissions[1]).toEqual(submissions[0]);
  expect(returned.returnId).toBe(acceptedReturn?.returnId);
  expect(returned.idempotentReplay).toBe(true);
  await expect(returning).toBeHidden();
  await expect(page.getByText(`Nota crédito ${returned.documentNumber} aceptada.`, { exact: true })).toBeVisible();
  await waitForRealPosting(context, returned.returnId);
  const returnable = await scopedJson<ReturnableReceipt>("GET", `/api/commerce/v1/purchase-returns/receipts/${accepted.documentId}`);
  expect(returnable.lines).toEqual([expect.objectContaining({ receivedQuantity: 10, returnedQuantity: 4, availableQuantity: 6 })]);
  const returnEntry = await scopedJson<AccountingEntry>("GET", `/api/commerce/v1/accounting/entries/by-document/${returned.returnId}`);
  expect(returnEntry.debitTotal).toBe(returnEntry.creditTotal);
  expect(returnEntry.debitTotal).toBeGreaterThan(0);
  const remaining = await scopedJson<PayablePage>("GET", `/api/commerce/v1/payables?page=1&pageSize=25&search=${encodeURIComponent(documentNumber)}`);
  expect(remaining.items[0]).toMatchObject({ originalAmount: 90000, outstandingAmount: 54000 });
  expect(await originalDebt()).toMatchObject({ originalAmount: 5000, outstandingAmount: 5000 });
  await page.screenshot({ path: "../work/devolucion-compra-real.png", fullPage: true });
  await page.goto("/dashboard/payables");
  await page.getByText("Filtros", { exact: true }).click();
  const filteredPortfolio = page.waitForResponse(response => new URL(response.url()).searchParams.get("search") === documentNumber);
  await page.getByPlaceholder("Número de documento o identificación").fill(documentNumber);
  await filteredPortfolio;
  await page.getByRole("main").getByRole("button", { name: "Reportes", exact: true }).click();
  const portfolio = page.getByRole("dialog", { name: "Informe de cuentas por pagar" });
  await expect(portfolio.getByRole("columnheader", { name: "Notas y ajustes" })).toBeVisible();
  await expect(portfolio.getByRole("row").filter({ hasText: documentNumber })
    .getByText(`Devuelto ${formatCurrency(36_000, "COP", 4)}`, { exact: true })).toBeVisible();

  let receiptReads = 0;
  const detailPath = `/api/commerce/v1/goods-receipts/${accepted.documentId}`;
  page.on("request", request => {
    if (request.method() === "GET" && new URL(request.url()).pathname === detailPath) receiptReads++;
  });
  await page.goto(`/dashboard/purchasing/goods-receipts?receiptId=${accepted.documentId}`);
  const receiptDialog = page.getByRole("dialog", { name: documentNumber, exact: true });
  await expect(receiptDialog).toContainText("54.000");
  expect(receiptReads).toBe(1);
  await receiptDialog.getByRole("button", { name: "Pagar", exact: true }).click();
  await page.getByRole("menuitem", { name: "Pago directo", exact: true }).click();
  await expect(receiptDialog).toBeHidden();
  const checkout = page.getByRole("dialog", { name: "Pago a proveedores", exact: true });
  await checkout.getByRole("combobox", { name: "Centro de costo del pago" }).click();
  await page.getByRole("option", { name: `${center.code} · ${center.name}`, exact: true }).click();
  await page.getByLabel(`Abono para ${documentNumber}`, { exact: true }).fill("1000");
  await selectRealCashForm(page, checkout);
  const paying = page.waitForResponse(response => response.request().method() === "POST" && response.url().endsWith("/payable-payments/confirm"));
  await checkout.getByRole("button", { name: "Sin imprimir", exact: true }).click();
  const paymentResponse = await paying;
  expect(paymentResponse.ok(), await paymentResponse.text()).toBe(true);
  const payment = await paymentResponse.json() as { paymentId: string; documentNumber: string; status: string };
  expect(payment.status).toBe("Accepted");
  await expect(page.getByText(`Pago a proveedor registrado: ${payment.documentNumber}.`, { exact: true })).toBeVisible();
  await waitForRealPosting(context, payment.paymentId);
  expect(receiptReads).toBe(1);
  const paymentKey = paymentResponse.request().headers()["idempotency-key"];
  expect(paymentKey).toBeTruthy();
  const replay = await scopedJson<{ paymentId: string; idempotentReplay: boolean }>("POST", "/api/commerce/v1/payable-payments/confirm",
    paymentResponse.request().postDataJSON(), { "Idempotency-Key": paymentKey });
  expect(replay).toMatchObject({ paymentId: payment.paymentId, idempotentReplay: true });
  await page.getByRole("row").filter({ hasText: documentNumber }).click();
  await expect(receiptDialog).toContainText("53.000");
  expect(receiptReads).toBe(2);
  const paymentEntry = await scopedJson<AccountingEntry>("GET", `/api/commerce/v1/accounting/entries/by-document/${payment.paymentId}`);
  expect(paymentEntry.debitTotal).toBe(1000);
  expect(paymentEntry.creditTotal).toBe(1000);
  expect(paymentEntry.lines.some(line => line.partyId === supplier.partyId)).toBe(true);
  await receiptDialog.screenshot({ path: "../work/recepcion-compra-egreso-real.png" });
  await receiptDialog.getByRole("button", { name: "Cerrar", exact: true }).click();
  await page.getByRole("button", { name: `Pagar compra ${documentNumber}`, exact: true }).click();
  await page.getByRole("menuitem", { name: "Comprobante de egreso", exact: true }).click();
  await expect(page).toHaveURL(/\/dashboard\/financial-traceability\?new=1&payable=/);
  await expect(page.getByRole("region", { name: "Formas de pago del comprobante" })).toHaveCount(0);
  await expect(page.getByRole("combobox", { name: "Seleccionar tercero principal", exact: true })).toContainText(supplierName);
  const obligation = page.getByRole("row", { name: "Partida 1", exact: true });
  await expect(obligation.getByLabel("Débito de la partida", { exact: true })).toHaveValue(/53[.,\s]000/);
  await obligation.getByLabel("Débito de la partida", { exact: true }).fill("1000");
  await obligation.getByRole("combobox", { name: "Centro de costo de la partida 1" }).click();
  await page.getByRole("option", { name: `${center.code} · ${center.name}`, exact: true }).click();
  const cashForms = await scopedJson<{ items: Array<{ accountCode: string }> }>("GET", "/api/commerce/v1/payment-methods?usage=VoucherPayments&methodCode=Cash&page=1&pageSize=1");
  const cash = cashForms.items[0]; expect(cash).toBeTruthy();
  await page.getByRole("button", { name: "Agregar partida", exact: true }).click();
  const treasury = page.getByRole("row", { name: "Partida 2", exact: true });
  await treasury.getByRole("combobox", { name: "Seleccionar cuenta contable", exact: true }).click();
  await page.getByPlaceholder("Buscar por código o nombre…").fill(cash.accountCode);
  await page.getByRole("option", { name: new RegExp(`^${cash.accountCode} · `) }).click();
  await treasury.getByRole("combobox", { name: "Centro de costo de la partida 2" }).click();
  await page.getByRole("option", { name: `${center.code} · ${center.name}`, exact: true }).click();
  await treasury.getByLabel("Descripción de la partida", { exact: true }).fill(`Pago de ${documentNumber}`);
  await treasury.getByLabel("Crédito de la partida", { exact: true }).fill("1000");
  const savingManual = page.waitForResponse(response => response.request().method() === "PUT" && response.url().includes("/manual/drafts/"));
  await page.getByRole("button", { name: "Guardar borrador", exact: true }).click();
  const manualSaved = await savingManual; expect(manualSaved.ok(), await manualSaved.text()).toBe(true);
  const manual = await manualSaved.json() as VoucherDraft;
  expect(manual.voucherTypeCode).toBe("Disbursement");
  const sendingManual = page.waitForResponse(response => response.request().method() === "POST" && response.url().endsWith(`/manual/drafts/${manual.documentId}/send`));
  await page.getByRole("button", { name: "Guardar comprobante", exact: true }).click();
  const sentManual = await sendingManual; expect(sentManual.ok(), await sentManual.text()).toBe(true);
  await waitForRealPosting(context, manual.documentId);
  const manualEntry = await scopedJson<AccountingEntry>("GET", `/api/commerce/v1/accounting/entries/by-document/${manual.documentId}`);
  expect(manualEntry.debitTotal).toBe(1000); expect(manualEntry.creditTotal).toBe(1000);
  const afterManual = await scopedJson<PayablePage>("GET", `/api/commerce/v1/payables?page=1&pageSize=25&search=${encodeURIComponent(documentNumber)}`);
  expect(afterManual.items[0]).toMatchObject({ originalAmount: 90000, outstandingAmount: 52000 });
  const manualReplay = await scopedJson<VoucherDraft>("POST", `/api/commerce/v1/accounting/manual/drafts/${manual.documentId}/send`, { rowVersion: manual.rowVersion });
  expect(manualReplay.row.entryId).toBe(manualEntry.entryId);

  await page.goto("/dashboard/purchasing/purchase-returns");
  await page.getByPlaceholder("Devolución, entrada o factura").fill(returned.documentNumber);
  const note = page.getByRole("row").filter({ hasText: returned.documentNumber });
  await note.getByRole("button", { name: "Editar nota" }).click();
  const correction = page.getByRole("dialog", { name: `Editar nota ${returned.documentNumber}` });
  const correctedQuantity = correction.getByLabel(`Cantidad a devolver de ${productName}`, { exact: true });
  await expect(correctedQuantity).toHaveValue("4");
  await correctedQuantity.fill("2");
  const correcting = page.waitForResponse(response => response.request().method() === "POST"
    && response.url().endsWith("/purchase-returns/confirm"));
  const correctionStarted = performance.now();
  await correction.getByRole("button", { name: "Guardar corrección" }).click();
  const replacement = await correcting;
  const correctionMs = Math.round(performance.now() - correctionStarted);
  expect(replacement.status(), await replacement.text()).toBe(202);
  const correctionBody = replacement.request().postDataJSON();
  expect(correctionBody.replacesReturnId).toBe(returned.returnId);
  const revision = await replacement.json() as PurchaseReturnAcceptance;
  await expect(correction).toBeHidden();
  console.log(`Corrección de proveedor ${revision.documentNumber} aceptada en ${correctionMs} ms.`);
  await waitForRealPosting(context, revision.returnId);
  const accountingPath = `/api/commerce/v1/accounting/entries/by-document/${revision.returnId}`;
  const correctionEntry = await scopedJson<AccountingEntry>("GET", accountingPath);
  const correctionKey = replacement.request().headers()["idempotency-key"];
  expect(correctionKey).toBeTruthy();
  const correctionReplay = await scopedJson<PurchaseReturnAcceptance>("POST", "/api/commerce/v1/purchase-returns/confirm",
    correctionBody, { "Idempotency-Key": correctionKey });
  expect(correctionReplay).toMatchObject({
    returnId: revision.returnId, documentNumber: revision.documentNumber, idempotentReplay: true, status: "Processed",
  });
  expect(await scopedJson<AccountingEntry>("GET", accountingPath)).toEqual(correctionEntry);
  const revised = await scopedJson<ReturnableReceipt>("GET", `/api/commerce/v1/purchase-returns/receipts/${accepted.documentId}`);
  expect(revised.lines).toEqual([expect.objectContaining({ receivedQuantity: 10, returnedQuantity: 2, availableQuantity: 8 })]);
  const remainingAfterEdit = await scopedJson<PayablePage>("GET", `/api/commerce/v1/payables?page=1&pageSize=25&search=${encodeURIComponent(documentNumber)}`);
  expect(remainingAfterEdit.items[0]).toMatchObject({ originalAmount: 90000, outstandingAmount: 70000 });
  expect(await originalDebt()).toMatchObject({ originalAmount: 5000, outstandingAmount: 5000 });
});
}

test("nota crédito de proveedor por valor y corrección real", async ({ page }, info) => {
  test.setTimeout(150_000);
  const context = await realAccountingWorkspace(page);
  const { scopedJson } = context;
  const supplierName = `Proveedor NC ${randomUUID().slice(0, 10)}`;
  await scopedJson("POST", "/api/commerce/v1/suppliers", {
    ...await realPartyRequest(context, supplierName),
    purchaseEvidencePolicy: "InternalReceiptVoucher", defaultPaymentDueDays: 0,
  });
  const account = await realAccountingAuxiliary(context, "5195", "Expense", "General", "Debit");
  await scopedJson("PUT", "/api/commerce/v1/accounting/account-mappings", {
    tenantId: process.env.AURALY_E2E_TENANT_ID, businessId: context.businessId, category: "SupplierCommercialDiscount",
    accountId: account.accountId, effectiveFrom: "2000-01-01", effectiveTo: null,
  });
  await page.goto("/dashboard/purchasing/purchase-returns");
  await page.getByRole("button", { name: "Nueva devolución", exact: true }).click();
  let dialog = page.getByRole("dialog", { name: "Nueva devolución" });
  await dialog.getByRole("combobox", { name: "Tipo de devolución" }).click();
  await page.getByRole("option", { name: "Nota crédito por valor" }).click();
  await dialog.getByRole("combobox", { name: "Seleccionar proveedor y sede" }).click();
  await page.getByPlaceholder("Buscar por nombre o identificación…").fill(supplierName);
  await page.getByRole("option").filter({ hasText: supplierName }).click();
  await dialog.getByRole("combobox", { name: "Centro de costo del descuento" }).click();
  await page.getByRole("option").first().click();
  await expect(dialog.getByRole("combobox", { name: "Cuenta del descuento" })).toHaveCount(0);
  const amount = dialog.getByLabel("Valor del descuento", { exact: true });
  await amount.fill("55000");
  await dialog.getByRole("combobox", { name: "Motivo" }).click();
  await page.getByRole("option").first().click();
  async function confirm(button: string) {
    await dialog.screenshot({ path: info.outputPath(button + ".png") });
    const posting = page.waitForResponse(r => r.url().endsWith("/purchase-returns/confirm") && r.request().method() === "POST");
    await dialog.getByRole("button", { name: button, exact: true }).click();
    const accepted = await posting;
    expect(accepted.ok(), await accepted.text()).toBe(true);
    const result = await accepted.json() as PurchaseReturnAcceptance;
    await expect(dialog).toHaveCount(0);
    await waitForRealPosting(context, result.returnId);
    return result;
  }
  const original = await confirm("Confirmar nota crédito");
  await page.getByPlaceholder("Devolución, entrada o factura").fill(original.documentNumber);
  const row = page.getByRole("row").filter({ hasText: original.documentNumber });
  await row.getByRole("button", { name: "Editar nota" }).click();
  dialog = page.getByRole("dialog", { name: `Editar nota ${original.documentNumber}` });
  const revisedAmount = dialog.getByLabel("Valor del descuento", { exact: true });
  await expect(revisedAmount).toHaveValue("55 000");
  await expect(dialog.getByRole("combobox", { name: "Centro de costo del descuento" })).toBeEnabled();
  await revisedAmount.fill("27000");
  const corrected = await confirm("Guardar corrección");
  expect(corrected.returnId).not.toEqual(original.returnId);
  await page.getByPlaceholder("Devolución, entrada o factura").fill(supplierName);
  const visibleNote = page.getByRole("row").filter({ hasText: supplierName });
  await expect(visibleNote).toHaveCount(1);
  await expect(visibleNote).toContainText(corrected.documentNumber);
  await expect(visibleNote.getByRole("cell", { name: "Contabilizada" })).toBeVisible();
});
