import { expect, test } from "@playwright/test";
import { randomUUID } from "node:crypto";
import { realAccountingWorkspace, realPartyRequest, waitForRealPosting } from "./support/real-accounting-workspace";
import { createRealProduct } from "./support/real-product";
import { proposedAccountingDate } from "../src/lib/accounting-document-date";
import type { GoodsReceiptAcceptance, GoodsReceiptCostDocument, GoodsReceiptDetail, GoodsReceiptOptions,
  GoodsReceiptProductPage } from "../src/services/api/goods-receipts";
import type { SupplierAcceptance } from "../src/services/api/parties";
import type { PurchaseOrderDetail } from "../src/services/api/purchase-orders";

for (const withCosts of [false, true]) {
test(`corrige productos y factura de una compra contabilizada y recupera el pendiente de la orden (${withCosts ? "con cargos" : "sencilla"})`, async ({ page }) => {
  test.setTimeout(240_000);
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
  const replacementName = await createRealProduct(page);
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
  const replacement = await associate(replacementName);
  const centers = await scopedJson<{ items: Array<{ costCenterId: string }> }>(
    "GET", "/api/commerce/v1/accounting/cost-centers?isActive=true&pageSize=10");
  const costCenterId = centers.items[0]?.costCenterId;
  expect(costCenterId).toBeTruthy();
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
  for (const cost of costs) await editor.getByRole("button", { name: `Eliminar ${cost.documentNumber}` }).click();
  await editor.getByPlaceholder(/^Escanea o busca/).fill(replacementName);
  await editor.getByRole("button", { name: "Agregar", exact: true }).click();
  await editor.getByLabel(`Eliminar ${productName}`).click();
  await editor.getByRole("row").filter({ hasText: replacementName })
    .getByRole("textbox", { name: "Cantidad en Unidad" }).fill("4");
  await editor.getByLabel(`Costo unitario de ${replacementName}`).fill("11000");
  const invoice = `QA-${randomUUID().slice(0, 13)}`;
  await editor.getByRole("combobox", { name: "Tipo de soporte" }).click();
  await page.getByRole("option", { name: /Factura electrónica del proveedor/i }).click();
  await editor.getByPlaceholder("Número de factura").fill(invoice);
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
      net: changed.netAmount, costDocuments: changed.additionalCostDocuments?.length ?? 0,
      lines: changed.lines.map(item => ({ productId: item.productId,
        quantity: item.quantity, cost: item.unitCost })) };
  }, { timeout: 70_000 }).toMatchObject({ documentId: receiptId, invoice,
    payableId: before.payable!.payableId, outstandingMatchesTotal: true, net: 44000, costDocuments: 0,
    lines: [{ productId: replacement.productId, quantity: 4, cost: 11000 }] });
  const resumed = await scopedJson<PurchaseOrderDetail>("GET", orderPath);
  expect(resumed).toMatchObject({ concurrencyToken: originalOrder.concurrencyToken, status: "Open",
    lines: [{ productId: product.productId, orderedQuantity: 5, receivedQuantity: 0, remainingQuantity: 5 }] });
});
}
