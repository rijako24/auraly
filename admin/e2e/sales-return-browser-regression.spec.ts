import { randomUUID } from "node:crypto";
import { expect, test } from "@playwright/test";
import { realAccountingContext, realPartyRequest, waitForRealPosting } from "./support/real-accounting-workspace";
import type { CatalogProductDetail, CreateCatalogProductRequest } from "../src/services/api/products";
import type { TaxProfile } from "../src/services/api/tax-profiles";
import type { PaymentMethod } from "../src/services/api/payment-methods";
import type { WarehouseMasterItem } from "../src/services/api/inventory";
import type { CustomerAcceptance, PartyWorkspaceDetail, SupplierAcceptance } from "../src/services/api/parties";
import type { ReturnableSale, SalesReturnAcceptance, SalesReturnDetail } from "../src/services/api/sales-returns";
import { formatCurrency } from "../src/lib/utils";

test("nota por valor y devolución parcial en cartera y efectivo desde la pantalla de ventas", async ({ page }) => {
  test.setTimeout(240_000);
  test.skip(process.env.AURALY_E2E_TARGET === "dev", "Usa una sede de prueba local con catálogo y caja propios.");
  await page.context().addInitScript(() => {
    window.print = () => window.dispatchEvent(new Event("afterprint"));
  });
  const context = await realAccountingContext(page);
  const { businessId, scopedJson } = context;
  const api = "/api/commerce/v1";
  const saleDrafts = `${api}/pos/drafts`;
  const suffix = randomUUID().slice(0, 8);
  const customer = await scopedJson<CustomerAcceptance>("POST", `${api}/customers`,
    await realPartyRequest(context, `Cliente nota de venta QA ${suffix}`));
  await scopedJson("PUT", `${api}/customers/${customer.customerId}/credit`,
    { businessId, creditLimit: 100_000, defaultDueDays: 30, isCreditEnabled: true });
  const { primarySite } = await scopedJson<PartyWorkspaceDetail>("GET", `${api}/parties/${customer.partyId}`);
  expect(primarySite).toBeTruthy();
  const supplierRequest = await realPartyRequest(context, `Proveedor nota de venta QA ${suffix}`);
  const supplier = await scopedJson<SupplierAcceptance>("POST", `${api}/suppliers`, {
    ...supplierRequest, purchaseEvidencePolicy: "InternalReceiptVoucher", defaultPaymentDueDays: 15,
  });
  const tax = (await scopedJson<TaxProfile[]>("GET", `${api}/tax-profiles`))
    .find(profile => profile.isActive && profile.rate === 0);
  expect(tax).toBeTruthy();
  const product = await scopedJson<CatalogProductDetail>("POST", `${api}/products`, {
    businessId, productCode: "", reference: suffix, name: `Producto nota de venta QA ${suffix}`, description: "",
    baseUnitCode: "EA", manageInventory: true, allowsFractionalSale: true, isWeighable: false, scale: null,
    isGenericProduct: false, productCategoryId: null, productBrandId: null, link: null, taxProfileId: tax!.taxProfileId,
    purchaseTaxProfileId: tax!.taxProfileId, purchaseTaxTreatment: "NotApplicable", barcodes: [], identifiers: [],
    prices: [{ amount: 100_000, currencyCode: "COP", costBasisAmount: 70_000, targetMarginPercent: 30 }],
    suppliers: [{ supplierId: supplier.supplierId, name: supplierRequest.party.displayName, isPrimary: true,
      identification: supplierRequest.party.identification, supplierProductCode: null, baseUnitCost: 70_000 }],
    purchasePackage: null,
  } satisfies CreateCatalogProductRequest);
  const { items: [center] } = await scopedJson<{ items: { costCenterId: string; name: string }[] }>("GET",
    `${api}/accounting/cost-centers?isActive=true&pageSize=1`);
  const warehouses = await scopedJson<WarehouseMasterItem[]>("GET", `${api}/inventory/warehouse-masters`);
  const warehouse = warehouses.find(item => item.isActive && item.useForSales && item.allowNegativeStockSales &&
    item.name.startsWith("Bodega nota de venta QA ")) ?? await scopedJson<{ warehouseId: string }>("POST", `${api}/inventory/warehouse-masters`, {
    name: `Bodega nota de venta QA ${suffix}`, useForSales: true, allowNegativeStockSales: true,
    priceFormationCostBasis: "LatestReceiptCost", isActive: true,
  });
  const costCenterId = center.costCenterId;
  const warehouseId = warehouse.warehouseId;
  const { workSessionId } = await scopedJson<{ workSessionId: string }>("POST", `${api}/work-sessions/current`,
    { businessId, warehouseId, costCenterId, openingCash: 0 });
  const { items: forms } = await scopedJson<{ items: PaymentMethod[] }>(
    "GET", `${api}/payment-methods?pageSize=100`);
  const cash = forms.find(form => form.isActive && form.useForSales && form.methodCode === "Cash");
  const credit = forms.find(form => form.isActive && form.useForSales && form.methodCode === "Credit");
  expect(cash).toBeTruthy();
  expect(credit).toBeTruthy();
  type Draft = { draftId: string; version: number; payableAmount: number; lines: { description: string }[] };
  let draft = await scopedJson<Draft>("POST", `${saleDrafts}/active`, { context: { businessId, warehouseId, workSessionId } });
  if (draft.lines.length > 0) {
    expect(draft.lines.every(line => line.description.startsWith("Producto nota de venta QA "))).toBe(true);
    draft = await scopedJson<Draft>("POST", `${saleDrafts}/${draft.draftId}/reset`, { expectedVersion: draft.version },
      { "Idempotency-Key": randomUUID() });
  }
  const { draft: withCustomer } = await scopedJson<{ draft: Draft }>("PUT", `${saleDrafts}/${draft.draftId}/customer`,
    { customerId: customer.customerId, partySiteId: primarySite!.partySiteId, expectedVersion: draft.version },
    { "Idempotency-Key": randomUUID() });
  const withItem = await scopedJson<Draft>("POST", `${saleDrafts}/${draft.draftId}/items`,
    { selector: product.productId, quantity: 1, expectedVersion: withCustomer.version }, { "Idempotency-Key": randomUUID() });
  expect(withItem.payableAmount).toBe(100_000);
  const formEvidence = (form: PaymentMethod) => ({
    paymentMethodId: form.paymentMethodId, paymentMethodVersion: form.version,
    paymentMethodCode: form.code, paymentMethodName: form.name, accountId: form.accountId,
  });
  const { receipt } = await scopedJson<{ receipt: { documentId: string; documentNumber: string } }>("POST",
    `${saleDrafts}/${draft.draftId}/complete`, {
      expectedVersion: withItem.version, documentType: "SalesReceipt", costCenterId,
      payments: [{ methodCode: "Cash", amount: 40_000, ...formEvidence(cash!) }],
      credit: { amount: 60_000, ...formEvidence(credit!) },
    }, { "Idempotency-Key": `online-sale-${draft.draftId}` });
  await waitForRealPosting(context, receipt.documentId);

  await page.goto("/dashboard/sales-returns");
  const newReturn = page.getByRole("button", { name: "Nueva devolución", exact: true });
  await newReturn.click();
  const editor = page.getByRole("dialog", { name: "Nueva devolución" });
  const saleRow = editor.getByRole("row").filter({ hasText: receipt.documentNumber });
  await editor.getByRole("combobox", { name: "Tipo de devolución" }).click();
  await page.getByRole("option", { name: "Nota crédito por valor" }).click();
  await expect(saleRow).toHaveCount(0);
  await expect(editor.getByText("Busca una factura o elige un cliente", { exact: false })).toBeVisible();
  await editor.getByPlaceholder("Factura, comprobante o CUFE").fill(receipt.documentNumber);
  await expect(saleRow).toHaveAttribute("tabindex", "0");
  await expect(editor.getByRole("columnheader", { name: "Productos", exact: true })).toHaveCount(0);
  await saleRow.click();
  const note = page.getByRole("dialog", { name: "Nueva nota crédito por valor" });
  await note.getByRole("textbox", { name: "Valor de la nota crédito" }).fill("20000");
  const chooseReason = async (dialog: typeof note) => {
    await dialog.getByText("Motivo", { exact: true }).locator("..").getByRole("combobox").click();
    await page.getByRole("option").first().click();
    const sessionCenter = dialog.getByRole("combobox", { name: "Centro de costo", exact: true });
    await expect(sessionCenter).toBeDisabled();
    await expect(sessionCenter).toContainText(center.name);
  };
  await chooseReason(note);
  const waitForReturn = () => page.waitForResponse(response => response.request().method() === "POST" &&
    response.url().endsWith("/sales-returns/confirm"));
  const postingNote = waitForReturn();
  await note.getByRole("button", { name: "Confirmar nota crédito" }).click();
  const noteResponse = await postingNote;
  expect(noteResponse.ok(), await noteResponse.text()).toBe(true);
  const acceptedNote = await noteResponse.json() as SalesReturnAcceptance;
  await expect(note).toBeHidden();
  await waitForRealPosting(context, acceptedNote.returnId);
  const salePath = `${api}/sales-returns/sales/${receipt.documentId}?businessId=${businessId}`;
  const afterNote = await scopedJson<ReturnableSale>("GET", salePath);
  expect(afterNote).toMatchObject({ activeCostCenterId: costCenterId, receivableOutstanding: 40_000, refundAvailable: 40_000 });
  expect(afterNote.lines[0]).toMatchObject({ availableQuantity: 1, returnedLineTotal: 20_000 });

  await newReturn.click();
  await expect(saleRow).toHaveAttribute("tabindex", "0");
  await saleRow.click();
  await editor.getByRole("button", { name: "Devolver todo lo disponible" }).click();
  await expect(editor.getByRole("button", { name: "Confirmar devolución" })).toBeDisabled();
  await editor.getByText("Cómo devolver el valor", { exact: true }).locator("..").getByRole("combobox").click();
  await page.getByRole("option", { name: "Efectivo" }).click();
  await chooseReason(editor);
  await expect(editor.getByText("A cartera", { exact: true }).locator("..")).toContainText(formatCurrency(40_000));
  await expect(editor.getByText("A reembolsar", { exact: true }).locator("..")).toContainText(formatCurrency(40_000));
  const postingReturn = waitForReturn();
  await editor.getByRole("button", { name: "Confirmar devolución" }).click();
  const returnResponse = await postingReturn;
  expect(returnResponse.ok(), await returnResponse.text()).toBe(true);
  const acceptedReturn = await returnResponse.json() as SalesReturnAcceptance;
  await expect(editor).toBeHidden();
  await waitForRealPosting(context, acceptedReturn.returnId);
  expect(await scopedJson<SalesReturnDetail>("GET", `${api}/sales-returns/${acceptedReturn.returnId}`))
    .toMatchObject({ receivableReversalAmount: 40_000, netSettlementAmount: 80_000, refundMethodCode: "Cash", status: "Processed" });
  const afterReturn = await scopedJson<ReturnableSale>("GET", salePath);
  expect(afterReturn).toMatchObject({ receivableOutstanding: 0, refundAvailable: 0 });
  expect(afterReturn.lines[0].availableQuantity).toBe(0);

  const noteRow = page.getByRole("row").filter({ hasText: acceptedNote.documentNumber });
  await expect(noteRow).toContainText("Nota crédito por valor");
  const rendering = page.waitForResponse(response => response.request().method() === "POST" &&
    response.url().endsWith("/pos/drafts/sales/receipts/render"));
  await noteRow.getByRole("button", { name: "Reimprimir" }).click();
  const printResponse = await rendering;
  expect(printResponse.ok(), await printResponse.text()).toBe(true);
  const { html } = await printResponse.json() as { html: string };
  expect(await page.evaluate(markup => new DOMParser().parseFromString(markup, "text/html").body.textContent, html))
    .toContain("Nota crédito por valor");
  await page.getByRole("row").filter({ hasText: acceptedReturn.documentNumber })
    .getByRole("button", { name: "Ver detalle" }).click();
  const history = page.getByRole("dialog", { name: `Devolución ${acceptedReturn.documentNumber}` });
  const amounts = history.getByRole("table", { name: "Resumen de importes" });
  await expect(amounts.getByRole("row", { name: /Aplicado a cartera/ })).toContainText(formatCurrency(40_000));
  await expect(amounts.getByRole("row", { name: /Reembolso/ })).toContainText(formatCurrency(40_000));
  await expect(amounts.getByRole("row", { name: /Total devuelto/ })).toContainText(formatCurrency(80_000));
  await test.info().attach("devolucion-venta-mixta", { body: await history.screenshot(), contentType: "image/png" });
  await page.goto("/dashboard/receivables");
  await page.getByText("Filtros", { exact: true }).click();
  const filtered = page.waitForResponse(response => new URL(response.url()).searchParams.get("search") === receipt.documentNumber);
  await page.getByPlaceholder("Número de documento o identificación").fill(receipt.documentNumber);
  await filtered;
  await page.getByRole("main").getByRole("button", { name: "Reportes", exact: true }).click();
  const portfolio = page.getByRole("dialog", { name: "Informe de cuentas por cobrar" });
  const adjustmentColumn = await portfolio.getByRole("columnheader", { name: "Notas y ajustes" })
    .evaluate(cell => (cell as HTMLTableCellElement).cellIndex);
  await expect(portfolio.getByRole("row").filter({ hasText: receipt.documentNumber })
    .getByRole("cell").nth(adjustmentColumn)).toHaveText(formatCurrency(60_000, "COP", 4));
});
