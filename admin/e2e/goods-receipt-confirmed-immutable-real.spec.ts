import { expect, test } from "@playwright/test";
import { randomUUID } from "node:crypto";
import { realAccountingWorkspace, realPartyRequest, selectRealCashForm, waitForRealPosting } from "./support/real-accounting-workspace";
import { createRealProduct } from "./support/real-product";
import { proposedAccountingDate } from "../src/lib/accounting-document-date";
import type { GoodsReceiptAcceptance, GoodsReceiptCostDocument, GoodsReceiptDetail, GoodsReceiptOptions,
  GoodsReceiptProductPage } from "../src/services/api/goods-receipts";
import type { SupplierAcceptance } from "../src/services/api/parties";
import type { PurchaseOrderDetail } from "../src/services/api/purchase-orders";
import type { PayablePage } from "../src/services/api/payables";

for (const withCosts of [false, true]) {
test(`corrige productos y factura de una compra contabilizada y recupera el pendiente de la orden (${withCosts ? "con cargos" : "sencilla"})`, async ({ page }) => {
  test.setTimeout(420_000);
  const context = await realAccountingWorkspace(page);
  const { scopedJson, businessId } = context;
  const supplierName = `Proveedor recepción ${randomUUID().slice(0, 8)}`;
  const supplier = await scopedJson<SupplierAcceptance>("POST", "/api/commerce/v1/suppliers", {
    ...await realPartyRequest(context, supplierName), purchaseEvidencePolicy: "SupplierElectronicInvoice",
    defaultPaymentDueDays: 0,
  });
  await scopedJson("PUT", `/api/commerce/v1/taxation/counterparty-profiles/${supplier.supplierId}`, {
    businessId, counterpartyId: supplier.supplierId, appliesWithholding: false,
    responsibilities: [], jurisdictionCode: "11001",
  });
  const productName = await createRealProduct(page);
  const replacementName = withCosts ? await createRealProduct(page) : productName;
  const options = await scopedJson<GoodsReceiptOptions>("GET", "/api/commerce/v1/goods-receipts/options");
  const warehouse = options.warehouses[0] ?? await scopedJson<{ warehouseId: string; name: string }>(
    "POST", "/api/commerce/v1/inventory/warehouse-masters", {
      name: `Bodega recepción ${randomUUID().slice(0, 8)}`,
      allowNegativeStockSales: false, priceFormationCostBasis: "LatestReceiptCost",
      useForSales: true, isActive: true,
    });
  async function associate(name: string) {
    const products = await scopedJson<GoodsReceiptProductPage>("GET",
      `/api/commerce/v1/goods-receipts/products?supplierId=${supplier.supplierId}&includeUnassociated=true&search=${encodeURIComponent(name)}&page=1&pageSize=10`);
    const item = products.items.find(candidate => candidate.name === name);
    expect(item).toBeTruthy();
    await scopedJson("POST", "/api/commerce/v1/goods-receipts/supplier-products", {
      supplierId: supplier.supplierId, productId: item!.productId,
      purchasePresentationName: "Unidad", unitsPerPresentation: 1, isPrimary: true,
    });
    return item!;
  }
  const product = await associate(productName);
  const replacement = withCosts ? await associate(replacementName) : product;
  const centers = await scopedJson<{ items: Array<{ costCenterId: string; code: string; name: string }> }>(
    "GET", "/api/commerce/v1/accounting/cost-centers?isActive=true&pageSize=10");
  const center = centers.items[0];
  expect(center).toBeTruthy();
  const costCenterId = center.costCenterId;
  const receiptId = randomUUID();
  const receivedAt = `${proposedAccountingDate(context.timeZone).slice(0, 4)}-01-01T10:00:00-05:00`;
  const dueDate = `${proposedAccountingDate(context.timeZone).slice(0, 4)}-01-31T10:00:00-05:00`;
  const orderId = randomUUID();
  const orderLineId = randomUUID();
  const line = { lineNumber: 1, productId: product.productId, description: productName,
    unitCost: 10000, discountAmount: 0, taxCode: "IVA-0", taxRate: 0,
    taxTreatment: "NotApplicable", presentationName: "Unidad", presentationQuantity: 5, unitsPerPresentation: 1 };
  const costs: GoodsReceiptCostDocument[] = withCosts ? (["SupplierElectronicInvoice", "InternalReceiptVoucher"] as const)
    .map((evidence, index) => ({
      costDocumentId: randomUUID(), documentNumber: `QA-CARGO-${randomUUID().slice(0, 8)}`,
      supplierId: supplier.supplierId, purchaseEvidenceType: evidence,
      issuedAt: receivedAt, dueDate, createsPayable: true, currencyCode: "COP",
      exchangeRate: 1, exchangeRateDate: receivedAt.slice(0, 10), exchangeRateSource: "FunctionalCurrency",
      lines: [{ lineNumber: 1, costKind: "Freight", description: `Cargo de prueba ${index + 1}`,
        amount: 2000, taxableBaseAmount: 0, taxCode: "IVA-0", taxRate: 0, taxAmount: 0,
        taxTreatment: "NotApplicable", costTreatment: "Capitalize", allocationMethod: "Value" }],
    })) : [];
  await scopedJson("POST", "/api/commerce/v1/purchase-orders/confirm", {
    purchaseOrderId: orderId, businessId, warehouseId: warehouse.warehouseId,
    supplierId: supplier.supplierId, orderedAt: receivedAt, currencyCode: "COP", costCenterId,
    lines: [{ ...line, lineId: orderLineId, orderedQuantity: 5 }],
  }, { "Idempotency-Key": orderId });
  const receipt = await scopedJson<GoodsReceiptAcceptance>("POST",
    "/api/commerce/v1/goods-receipts/confirm", {
      documentId: receiptId, businessId, warehouseId: warehouse.warehouseId,
      supplierId: supplier.supplierId, partySiteId: null, costCenterId,
      supplierInvoiceNumber: null, supplierInvoiceDate: receivedAt, receivedAt,
      createsPayable: true, dueDate, currencyCode: "COP", notes: null,
      lines: [{ ...line, quantity: 5, purchaseOrderLineId: orderLineId }],
      draftConcurrencyToken: null, withholdingConceptCode: null,
      withholdingJurisdictionCode: null, purchaseEvidenceType: "InternalReceiptVoucher",
      purchaseOrderId: orderId, exchangeRate: 1, exchangeRateDate: null,
      exchangeRateSource: "FunctionalCurrency", additionalCostDocuments: costs,
      referencedCostDocuments: null,
    }, { "Idempotency-Key": receiptId });
  expect(receipt.documentId).toBe(receiptId);
  await expect.poll(async () => (await scopedJson<GoodsReceiptDetail>("GET",
    `/api/commerce/v1/goods-receipts/${receiptId}`)).status,
  { timeout: 45_000 }).toBe("Processed");
  await waitForRealPosting(context, receiptId);
  for (const cost of costs) await waitForRealPosting(context, cost.costDocumentId);
  const receiptPath = `/api/commerce/v1/goods-receipts/${receiptId}`;
  const orderPath = `/api/commerce/v1/purchase-orders/${orderId}`;
  const before = await scopedJson<GoodsReceiptDetail>("GET", receiptPath);
  const originalOrder = await scopedJson<PurchaseOrderDetail>("GET", orderPath);
  const payablesPath = `/api/commerce/v1/payables?page=1&pageSize=10&supplierId=${supplier.supplierId}`;
  const originalDebts = await scopedJson<PayablePage>("GET", payablesPath);
  expect(originalOrder.status).toBe("Received");
  expect(before.payable?.payableId).toBeTruthy();
  expect(before.additionalCostDocuments ?? []).toHaveLength(costs.length);

  await page.goto(`/dashboard/purchasing/goods-receipts?receiptId=${receiptId}`);
  const detail = page.getByRole("dialog", { name: receipt.documentNumber, exact: true });
  await expect(detail).toBeVisible();
  await expect(detail).toContainText(productName);
  await expect(detail.getByRole("button", { name: "Agregar comprobante", exact: true })).toHaveCount(0);
  await expect(detail.getByRole("button", { name: "Agregar factura", exact: true })).toHaveCount(0);
  await detail.getByRole("button", { name: "Editar compra" }).click();
  const editor = page.getByRole("dialog", { name: "Editar compra" });
  await expect(editor).toBeVisible();
  const productRow = editor.getByRole("row").filter({ hasText: productName });
  await expect(productRow.getByRole("textbox", { name: "Cantidad en Unidad" })).toBeEditable();
  await expect(productRow.locator("td").nth(2).locator("input")).toBeEditable();
  await editor.getByRole("button", { name: /Facturas y otros costos/ }).click();
  await expect(editor.getByRole("button", { name: "Agregar comprobante", exact: true })).toHaveCount(1);
  await expect(editor.getByRole("button", { name: "Agregar factura", exact: true })).toHaveCount(1);
  for (const cost of costs) {
    const remove = editor.getByRole("button", { name: `Eliminar ${cost.documentNumber}` });
    const view = remove.locator("xpath=ancestor::td").getByRole("button", { name: "Ver", exact: true });
    await expect(view).toBeVisible();
    const [a, b] = await Promise.all([view.boundingBox(), remove.boundingBox()]);
    expect(a && b && a.x + a.width < b.x && Math.abs(a.y + a.height / 2 - b.y - b.height / 2) < 1).toBeTruthy();
    await remove.click();
  }
  if (withCosts) {
    await editor.getByPlaceholder(/^Escanea o busca/).fill(replacementName);
    await editor.getByRole("button", { name: "Agregar", exact: true }).click();
    await editor.getByLabel(`Eliminar ${productName}`).click();
  }
  await editor.getByRole("row").filter({ hasText: replacementName })
    .getByRole("textbox", { name: "Cantidad en Unidad" }).fill("4");
  await editor.getByLabel(`Costo unitario de ${replacementName}`).fill("11000");
  const invoice = `QA-${randomUUID().slice(0, 13)}`;
  await editor.getByRole("combobox", { name: "Tipo de soporte" }).click();
  await page.getByRole("option", { name: /Factura electrónica del proveedor/i }).click();
  await editor.getByPlaceholder("Número de factura").fill(invoice);
  const newCostNumber = `QA-FLETE-${randomUUID().slice(0, 8)}`;
  if (withCosts) {
    await editor.getByRole("button", { name: "Agregar factura", exact: true }).click();
    const costForm = page.getByRole("dialog", { name: "Agregar documento adicional", exact: true });
    await costForm.getByRole("combobox", { name: "Seleccionar proveedor y sede" }).click();
    await page.getByPlaceholder("Buscar por nombre o identificación…").fill(supplierName);
    await page.getByRole("option").filter({ hasText: supplierName }).click();
    await costForm.getByText("Número", { exact: true }).locator("..").getByRole("textbox").fill(newCostNumber);
    await costForm.getByText("Valor antes de IVA", { exact: true }).locator("..").getByRole("textbox").fill("2300");
    await costForm.getByRole("button", { name: "Agregar documento", exact: true }).click();
    await expect(costForm).toBeHidden();
  }
  await editor.getByRole("button", { name: "Guardar borrador" }).click();
  await expect(editor).toBeHidden();
  await page.goto(`/dashboard/purchasing/goods-receipts?receiptId=${receiptId}`);
  await expect(detail).toBeVisible();
  await detail.getByRole("button", { name: "Editar compra" }).click();
  expect(Number((await editor.getByLabel(`Costo unitario de ${replacementName}`).inputValue())
    .replace(/\s/g, ""))).toBe(11000);
  const confirmed = page.waitForResponse(response => response.request().method() === "POST" &&
    response.url().includes("/goods-receipts/confirm"));
  await editor.getByRole("button", { name: "Guardar cambios" }).click();
  const confirmation = await confirmed;
  expect(confirmation.ok(), await confirmation.text()).toBe(true);
  await expect.poll(async () => {
    const changed = await scopedJson<GoodsReceiptDetail>("GET", receiptPath);
    return { documentId: changed.documentId, invoice: changed.supplierInvoiceNumber,
      payableId: changed.payable?.payableId, outstandingMatchesTotal: changed.payable?.outstandingAmount === changed.grandTotal,
      net: changed.netAmount, costDocuments: (changed.additionalCostDocuments ?? []).map(item => item.documentNumber),
      lines: changed.lines.map(item => ({ productId: item.productId,
        quantity: item.quantity, cost: item.unitCost })) };
  }, { timeout: 70_000 }).toMatchObject({ documentId: receiptId, invoice,
    payableId: before.payable!.payableId, outstandingMatchesTotal: true, net: 44000,
    costDocuments: withCosts ? [newCostNumber] : [],
    lines: [{ productId: replacement.productId, quantity: 4, cost: 11000 }] });
  const resumed = await scopedJson<PurchaseOrderDetail>("GET", orderPath);
  expect(resumed).toMatchObject({ concurrencyToken: originalOrder.concurrencyToken,
    status: withCosts ? "Open" : "PartiallyReceived", lines: [{ productId: product.productId,
      orderedQuantity: 5, receivedQuantity: withCosts ? 0 : 4, remainingQuantity: withCosts ? 5 : 1 }] });

  if (withCosts) {
    const corrected = await scopedJson<GoodsReceiptDetail>("GET", receiptPath);
    const added = corrected.additionalCostDocuments?.find(item => item.documentNumber === newCostNumber);
    expect(added).toBeTruthy();
    await waitForRealPosting(context, added!.costDocumentId);
    const afterDebts = await scopedJson<PayablePage>("GET", payablesPath);
    expect(afterDebts.items).toHaveLength(originalDebts.items.length + 1);
    for (const debt of originalDebts.items.filter(item => item.payableId !== before.payable!.payableId))
      expect(afterDebts.items).toContainEqual(expect.objectContaining({
        payableId: debt.payableId, outstandingAmount: debt.outstandingAmount,
      }));
  } else {
    await page.goto(`/dashboard/purchasing/goods-receipts?receiptId=${receiptId}`);
    await detail.getByRole("button", { name: "Editar compra" }).click();
    await editor.getByPlaceholder(/^Escanea o busca/).fill(productName);
    await editor.getByRole("button", { name: "Agregar", exact: true }).click();
    await expect(editor.getByRole("row").filter({ hasText: productName })
      .getByRole("textbox", { name: "Cantidad en Unidad" })).toHaveValue("5");
    await editor.getByLabel(`Costo unitario de ${productName}`).fill("12000");
    const correctedInvoice = `${invoice}-CORREGIDA`;
    await editor.getByPlaceholder("Número de factura").fill(correctedInvoice);
    const confirmingIncrease = page.waitForResponse(response => response.request().method() === "POST" &&
      response.url().includes("/goods-receipts/confirm"));
    await editor.getByRole("button", { name: "Guardar cambios" }).click();
    const increase = await confirmingIncrease;
    expect(increase.ok(), await increase.text()).toBe(true);
    await expect.poll(async () => {
      const changed = await scopedJson<GoodsReceiptDetail>("GET", receiptPath);
      return [changed.supplierInvoiceNumber, changed.payable?.payableId, changed.payable?.outstandingAmount];
    }, { timeout: 70_000 }).toEqual([correctedInvoice, before.payable!.payableId, 60000]);
    const refilled = await scopedJson<PurchaseOrderDetail>("GET", orderPath);
    expect(refilled).toMatchObject({ concurrencyToken: originalOrder.concurrencyToken, status: "Received",
      lines: [{ orderedQuantity: 5, receivedQuantity: 5, remainingQuantity: 0 }] });

    await page.goto(`/dashboard/purchasing/goods-receipts?receiptId=${receiptId}`);
    await detail.getByRole("button", { name: "Pagar", exact: true }).click();
    await page.getByRole("menuitem", { name: "Pago directo", exact: true }).click();
    const checkout = page.getByRole("dialog", { name: "Pago a proveedores", exact: true });
    await checkout.getByRole("combobox", { name: "Centro de costo del pago" }).click();
    await page.getByRole("option", { name: `${center.code} · ${center.name}`, exact: true }).click();
    await page.getByLabel(`Abono para ${receipt.documentNumber}`, { exact: true }).fill("60000");
    await selectRealCashForm(page, checkout);
    const paying = page.waitForResponse(response => response.request().method() === "POST" &&
      response.url().endsWith("/payable-payments/confirm"));
    await checkout.getByRole("button", { name: "Sin imprimir", exact: true }).click();
    const paid = await paying;
    expect(paid.ok(), await paid.text()).toBe(true);
    const payment = await paid.json() as { paymentId: string };
    await waitForRealPosting(context, payment.paymentId);

    await page.goto(`/dashboard/purchasing/goods-receipts?receiptId=${receiptId}`);
    await detail.getByRole("button", { name: "Editar compra" }).click();
    await editor.getByRole("row").filter({ hasText: productName })
      .getByRole("textbox", { name: "Cantidad en Unidad" }).fill("4");
    const requestAfterPayment = page.waitForResponse(response => response.request().method() === "POST" &&
      response.url().includes("/goods-receipts/confirm"));
    await editor.getByRole("button", { name: "Guardar cambios" }).click();
    const rejected = await requestAfterPayment;
    expect(rejected.status()).toBe(409);
    expect(await rejected.text()).toContain("pagos y cruces");
    await expect(editor).toBeVisible();
    const afterPayment = await scopedJson<GoodsReceiptDetail>("GET", receiptPath);
    expect(afterPayment.payable).toMatchObject({ payableId: before.payable!.payableId, outstandingAmount: 0 });
    expect(afterPayment.lines).toMatchObject([{ productId: product.productId, quantity: 5, unitCost: 12000 }]);
  }
});
}
