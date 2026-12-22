import { expect, test } from "@playwright/test";
import { financialVoucherScenario, installFinancialVoucherContext } from "./support/financial-voucher";
import type { ConfirmPurchaseReturnRequest } from "../src/services/api/purchase-returns";

test("consulta y reimprime devoluciones del proveedor con permiso de lectura", async ({ page, baseURL }, info) => {
  test.setTimeout(120_000);
  const context = financialVoucherScenario();
  context.user.permissions = ["purchasing.purchase-returns.read"];
  await installFinancialVoucherContext(page, baseURL!, context);
  const item = { returnId: context.documentId, documentNumber: "DCP-01", supplierName: "Proveedor histórico",
    originalGoodsReceiptId: context.positionId, originalDocumentNumber: "REC-123", supplierInvoiceNumber: "FAC-456",
    totalAmount: 23800, posted: true, isFiscal: false, status: "Processed", returnedAt: "2026-08-02T12:00:00Z" };
  const queries: URLSearchParams[] = [];
  let receiptReads = 0;
  let detailReads = 0;
  const mutations: string[] = [];
  await page.addInitScript(() => { window.print = () => {}; });
  await page.route("**/api/**", async (route) => {
    const request = route.request();
    const { pathname, searchParams } = new URL(request.url());
    if (pathname.includes("/purchase-returns/") && request.method() !== "GET") mutations.push(pathname);
    if (pathname.endsWith("/purchase-returns/notes")) {
      queries.push(searchParams);
      return route.fulfill({ json: { items: [item], page: 1, pageSize: 25, totalCount: 1 } });
    }
    if (pathname.endsWith(`/notes/${item.returnId}`)) {
      detailReads++;
      return route.fulfill({ json: { reasonCode: "QualityIssue", reasonName: "Calidad", notes: "<script>Texto de prueba</script>",
        netAmount: 20000, taxAmount: 3800, payableCreditAmount: 23800, supplierCreditAmount: 0,
        lines: [{ originalLineNumber: 1, quantity: 4, description: "Producto devuelto", lineTotal: 23800 }] } });
    }
    if (pathname.includes("/purchase-returns/receipts")) receiptReads++;
    if (pathname.endsWith("/parties/role-options")) return route.fulfill({ json: { items: [{ partyId: context.positionId,
      roleId: context.documentId, role: "Supplier", displayName: item.supplierName, identification: "123" }], page: 1, totalPages: 1, totalCount: 1 } });
    await route.fallback();
  });
  await page.goto("/dashboard/purchasing/purchase-returns", { waitUntil: "domcontentloaded" });
  await expect(page.getByRole("region", { name: "Devoluciones realizadas" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Nueva devolución" })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Editar nota" })).toHaveCount(0);
  await expect(page.getByText("Factura FAC-456")).toBeVisible();
  await page.getByPlaceholder("Devolución, entrada o factura").fill("FAC-456");
  await expect.poll(() => queries.at(-1)?.get("search")).toBe("FAC-456");
  await page.getByRole("combobox", { name: "Proveedor" }).click();
  await page.getByRole("option", { name: /Proveedor histórico/ }).click();
  await expect.poll(() => queries.at(-1)?.get("supplierId")).toBe(context.documentId);
  await page.getByRole("button", { name: "Devoluciones desde" }).click();
  await page.getByRole("button", { name: "Elegir hoy" }).click();
  await expect.poll(() => queries.at(-1)?.get("from")).toMatch(/^\d{4}-\d{2}-\d{2}$/);
  await page.getByRole("button", { name: "Limpiar filtros" }).click();
  await expect(page.getByRole("button", { name: "Limpiar filtros" })).toHaveCount(0);
  await page.getByPlaceholder("Devolución, entrada o factura").fill("DCP-01");
  await expect.poll(() => queries.at(-1)?.get("search")).toBe("DCP-01");
  await expect.poll(() => queries.at(-1)?.has("supplierId")).toBe(false);
  await page.getByRole("button", { name: "Reimprimir", exact: true }).click();
  const printed = page.frameLocator("iframe[srcdoc]");
  await expect(printed.locator("h1")).toHaveText("Devolución DCP-01");
  await expect(printed.getByText("<script>Texto de prueba</script>", { exact: true })).toBeAttached();
  await expect(printed.locator("script")).toHaveCount(0);
  expect(detailReads).toBe(1);
  await expect(page.getByRole("dialog")).toHaveCount(0);
  await page.getByRole("button", { name: "Ver detalle", exact: true }).click();
  const detail = page.getByRole("dialog", { name: "Devolución DCP-01" });
  await expect(detail.getByRole("table", { name: "Productos y cargos" }).getByText("Producto devuelto")).toBeVisible();
  const amounts = detail.getByRole("table", { name: "Resumen de importes" });
  await expect(amounts.getByRole("rowheader", { name: "Base", exact: true })).toBeVisible();
  await expect(amounts.getByRole("rowheader", { name: "Impuestos", exact: true })).toBeVisible();
  await expect(amounts.getByRole("rowheader", { name: "Total devuelto", exact: true })).toBeVisible();
  await expect(amounts.getByRole("rowheader", { name: "Aplicado a cuentas por pagar", exact: true })).toBeVisible();
  await detail.screenshot({ path: info.outputPath("detalle-devolucion-proveedor.png") });
  await detail.getByRole("button", { name: "Cerrar", exact: true }).click();
  await expect(detail).toHaveCount(0);
  expect(receiptReads).toBe(0);
  expect(mutations).toEqual([]);
});

for (const width of [390, 820, 1366, 1440]) {
  test(`edita notas crédito del proveedor sin duplicar cantidades y conserva el proveedor (${width})`, async ({ page, baseURL }, info) => {
    test.setTimeout(120_000);
    await page.setViewportSize({ width, height: width === 820 ? 1024 : width === 1366 ? 768 : 870 });
    const context = financialVoucherScenario();
    context.user.permissions.push("purchasing.purchase-returns.read", "purchasing.purchase-returns.create",
      "purchasing.purchase-returns.confirm", "inventory.reasons.manage");
    await installFinancialVoucherContext(page, baseURL!, context);
    const first = { returnId: context.documentId, documentNumber: "DCP00-000001", supplierName: "Proveedor local",
      originalGoodsReceiptId: context.positionId, totalAmount: 23800, posted: true, isFiscal: false, returnedAt: "2026-08-02T12:00:00Z" };
    const second = { ...first, returnId: context.businessId, documentNumber: "DCP00-000002", originalGoodsReceiptId: null, totalAmount: 55000 };
    const requests: ConfirmPurchaseReturnRequest[] = [];
    await page.route("**/api/**", async route => {
      const { pathname } = new URL(route.request().url());
      const send = (json: unknown) => route.fulfill({ json });
      if (pathname.endsWith("/purchase-returns/options")) return send({
        account: {accountId:context.businessId,code:"133005",name:"Saldo del proveedor"},
        warehouses: [{ warehouseId: context.positionId, code: "VEN", name: "Principal" }] });
      if (pathname.endsWith("/v1/payables")) {
        const query = new URL(route.request().url()).searchParams;
        expect(query.get("supplierId")).toBe(context.tenantId);
        expect(query.get("partySiteId")).toBe(context.positionId);
        return send({ items: [{ payableId: context.positionId, documentNumber: "FAC-AJUSTE-01",
          outstandingAmount: 90000, currencyCode: "COP" }], page: 1, totalPages: 1, totalCount: 1 });
      }
      if (pathname.endsWith("/inventory/products")) {
        expect(new URL(route.request().url()).searchParams.get("forPurchaseReturn")).toBe("true");
        return send({ items: [{ productId: context.documentId, productCode: "P001", productName: "Producto suelto",
          quantityOnHand: 5, unitCode: "EA" }], page: 1, totalPages: 1, totalCount: 1 });
      }
      if (pathname.endsWith("/v1/reasons")) return send([{ inventoryReasonId: "1", code: "QualityIssue", name: "Calidad" }]);
      if (pathname.endsWith("/purchase-returns/receipts")) return send({ items: [], page: 1, pageSize: 25, totalCount: 0, totalPages: 0 });
      if (pathname.endsWith("/purchase-returns/notes")) return send({ items: [first, second, { ...second, returnId: context.tenantId,
        isFiscal: true, documentNumber: "DIAN-03" }], page: 1, pageSize: 25, totalCount: 3 });
      if (pathname.endsWith(`/notes/${first.returnId}`)) return send({ reasonCode: "QualityIssue", notes: "Original",
        lines: [{ originalLineNumber: 1, quantity: 4 }] });
      if (pathname.endsWith(`/notes/${second.returnId}`)) return send({ reasonCode: "QualityIssue", notes: "Descuento",
        lines: [], discount: { supplierId: context.tenantId, partySiteId: context.positionId,
          accountId: context.documentId, costCenterId: context.businessId, amount: 55000 } });
      if (pathname.endsWith(`/receipts/${context.positionId}`)) return send({ goodsReceiptId: context.positionId,
        documentNumber: "REC-123", warehouseName: "Principal", supplierName: "Proveedor local", grandTotal: 59500,
        receivedAt: "2026-08-01T12:00:00Z", costCenterId: context.businessId, costCenterLabel: "01 · Principal",
        purchaseEvidenceType: "SupplierElectronicInvoice", lines: [{ originalLineNumber: 1, productId: context.positionId,
          description: "Producto A", receivedQuantity: 10, returnedQuantity: 6, availableQuantity: 4, unitCost: 5000, lineTotal: 59500 }] });
      if (pathname.endsWith("/purchase-returns/confirm")) {
        requests.push(route.request().postDataJSON());
        return send({ documentNumber: "DCP00-000003", status: "Accepted" });
      }
      if (pathname.endsWith("/site-options")) return send({items:[
        {partySiteId:context.positionId,roleId:context.tenantId,displayName:first.supplierName,siteName:"Principal",identification:"123"}
      ],page:1,pageSize:1,totalCount:1,totalPages:1});
      if (pathname.includes("/cost-center")) return send({items:[
        {costCenterId:context.businessId,code:"01",name:"Principal",isActive:true}
      ],page:1,pageSize:1,totalCount:1,totalPages:1});
      await route.fallback();
    });
    await page.goto("/dashboard/purchasing/purchase-returns");
    await page.getByRole("button", { name: "Nueva devolución", exact: true }).click();
    const newReturn = page.getByRole("dialog", { name: "Nueva devolución" });
    const kind = newReturn.getByRole("combobox", { name: "Tipo de devolución" });
    await expect(newReturn.getByRole("heading", { name: "Selecciona la entrada de compra" })).toBeVisible();
    await expect(newReturn.getByRole("combobox", { name: "Auxiliar del saldo a favor con proveedores" })).toHaveCount(0);
    await expect(newReturn.getByRole("combobox", { name: "Centro de costo de la compra" })).toBeDisabled();
    await kind.click();
    await page.getByRole("option", { name: "Nota crédito por valor" }).click();
    await expect(newReturn.getByRole("combobox", { name: "Centro de costo del descuento" })).toBeEnabled();
    await expect(newReturn.getByRole("combobox", { name: "Cuenta del descuento" })).toHaveCount(0);
    await expect(newReturn.getByRole("textbox", { name: "Observación" })).toBeVisible();
    await expect(newReturn.getByRole("heading", { name: "Selecciona la entrada de compra" })).toHaveCount(0);
    await newReturn.getByRole("button", { name: "Cancelar", exact: true }).click();
    await expect(page.getByRole("region", { name: "Devoluciones realizadas" })).toBeVisible();
    const edit = page.getByRole("button", { name: "Editar nota" });
    await expect(edit).toHaveCount(2);
    await page.screenshot({ path: info.outputPath("historial-devoluciones-proveedor.png") });
    await edit.first().click();
    const dialog = page.getByRole("dialog");
    const save = dialog.getByRole("button", { name: "Guardar corrección" });
    const quantity = dialog.getByLabel("Cantidad a devolver de Producto A");
    await expect(dialog.getByRole("combobox", { name: "Centro de costo de la compra" })).toBeDisabled();
    await expect(dialog.getByText("Nota crédito emitida por el proveedor")).toBeVisible();
    await expect(dialog.getByText("01 · Principal", { exact: true })).toBeVisible();
    await expect(quantity).toHaveValue("4");
    const bounds = await quantity.boundingBox();
    expect(bounds).not.toBeNull();
    expect(bounds!.x + bounds!.width).toBeLessThanOrEqual(width);
    await quantity.fill("9");
    await save.click();
    await expect(page.getByText(/supera el saldo disponible/)).toBeVisible();
    expect(requests).toHaveLength(0);
    await quantity.fill("8");
    await page.screenshot({ path: info.outputPath("unidades.png") });
    await save.click();
    await expect(dialog).toHaveCount(0);
    expect(requests[0]).toMatchObject({ replacesReturnId: first.returnId, originalGoodsReceiptId: context.positionId,
      lines: [{ originalLineNumber: 1, quantity: 8 }] });
    await edit.last().click();
    await dialog.getByLabel("Valor del descuento", { exact: true }).fill("27000");
    await page.screenshot({ path: info.outputPath("descuento.png") });
    await save.click();
    await expect(dialog).toHaveCount(0);
    expect(requests[1]).toMatchObject({ replacesReturnId: second.returnId, originalGoodsReceiptId: null, lines: [],
      discount: { amount: 27000, supplierId: context.tenantId, costCenterId: context.businessId } });
    expect(requests[1].discount).not.toHaveProperty("accountId");

    await page.getByRole("button", { name: "Nueva devolución", exact: true }).click();
    await kind.click();
    await page.getByRole("option", { name: "Productos sin compra asociada" }).click();
    await expect(newReturn.getByRole("combobox", { name: "Centro de costo de la devolución" })).toBeEnabled();
    await newReturn.getByRole("combobox", { name: "Motivo" }).click();
    await page.getByRole("option", { name: "Calidad" }).click();
    await newReturn.getByRole("combobox", { name: "Seleccionar proveedor y sede" }).click();
    await page.getByRole("option", { name: /Proveedor local/ }).click();
    await newReturn.getByRole("combobox", { name: "Bodega" }).click();
    await page.getByRole("option", { name: "VEN · Principal" }).click();
    await newReturn.getByTestId("product-picker-search").fill("Producto suelto");
    await newReturn.getByRole("option", { name: /Producto suelto/ }).click();
    await newReturn.getByLabel("Cantidad de Producto suelto").fill("2");
    await newReturn.getByLabel("Valor unitario de Producto suelto").fill("4000");
    await expect(newReturn.getByText(/Auxiliar de saldo a favor/)).toContainText("133005");
    const observation = newReturn.getByRole("textbox", { name: "Observación" });
    await observation.fill("Acuerdo con el proveedor");
    const observationBounds = (await observation.boundingBox())!;
    const labelBounds = (await newReturn.locator("label[for=purchase-return-notes]").boundingBox())!;
    const summaryBounds = (await newReturn.getByRole("region", { name: "Saldo a favor", exact: true }).boundingBox())!;
    if (width >= 768) {
      expect(Math.abs(labelBounds.y - summaryBounds.y)).toBeLessThan(2);
      expect(Math.abs(observationBounds.y + observationBounds.height - summaryBounds.y - summaryBounds.height)).toBeLessThan(2);
    } else {
      expect(observationBounds.y + observationBounds.height).toBeLessThan(summaryBounds.y);
      expect(Math.abs(observationBounds.width - summaryBounds.width)).toBeLessThan(2);
    }
    await page.screenshot({ path: info.outputPath("sin-compra.png") });
    await newReturn.getByRole("button", { name: "Confirmar devolución" }).click();
    await expect(newReturn).toHaveCount(0);
    expect(requests[2]).toMatchObject({ originalGoodsReceiptId: null, lines: [], notes: "Acuerdo con el proveedor",
      unlinked: { warehouseId: context.positionId, costCenterId: context.businessId,
        lines: [{ productId: context.documentId, quantity: 2, unitValue: 4000 }] } });
    expect(requests[2]).not.toHaveProperty("supplierCreditAccountId");

    await page.getByRole("button", { name: "Nueva devolución", exact: true }).click();
    await kind.click();
    await page.getByRole("option", { name: "Nota crédito por valor" }).click();
    await newReturn.getByRole("combobox", { name: "Motivo" }).click();
    await page.getByRole("option", { name: "Calidad" }).click();
    await newReturn.getByRole("combobox", { name: "Seleccionar proveedor y sede" }).click();
    await page.getByRole("option", { name: /Proveedor local/ }).click();
    await newReturn.getByRole("combobox", { name: "Obligación a descontar" }).click();
    await page.getByRole("option", { name: /FAC-AJUSTE-01/ }).click();
    await newReturn.getByLabel("Valor del descuento", { exact: true }).fill("100000");
    await expect(newReturn.getByText("A la obligación", { exact: true }).locator("..")).toContainText("90.000");
    await expect(newReturn.getByText("Saldo a favor", { exact: true }).last().locator("..")).toContainText("10.000");
    await newReturn.getByRole("button", { name: "Confirmar nota crédito" }).click();
    await expect(newReturn).toHaveCount(0);
    expect(requests[3]).toMatchObject({ originalGoodsReceiptId: null, lines: [],
      discount: { payableId: context.positionId, amount: 100000, costCenterId: context.businessId } });
  });
}
