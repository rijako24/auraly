import { expect, test, type WebSocketRoute } from "@playwright/test";

test.use({ timezoneId: "Pacific/Kiritimati" });

for (const missingCostCenter of [false, true]) {
test(`actualiza y edita la recepción con ${missingCostCenter ? "centro pendiente" : "centro registrado"}`, async ({ page, baseURL }) => {
  const tenantId = "11111111-1111-1111-1111-111111111111";
  const businessId = "22222222-2222-2222-2222-222222222222";
  const documentId = "33333333-3333-3333-3333-333333333333";
  const supplierId = "44444444-4444-4444-4444-444444444444";
  const warehouseId = "55555555-5555-5555-5555-555555555555";
  const permissions = ["dashboard.read", "purchasing.goods-receipts.read",
    "purchasing.goods-receipts.create", "purchasing.goods-receipts.confirm", "accounting.read"];
  const user = { userId: "66666666-6666-6666-6666-666666666666", tenantId,
    tenantKey: "TEST", username: "test", firstName: "Prueba", lastName: "Compras",
    roles: ["ACCOUNTANT"], permissions };
  const receivedAt = "2026-10-20T12:00:00Z";
  let status = "Accepted";
  const sockets: WebSocketRoute[] = [];
  await page.routeWebSocket("wss://qa.invalid/receipts", socket => { sockets.push(socket); });
  const listRequests: URLSearchParams[] = [];
  const detail = { documentId, documentNumber: "EMC-EDITAR", status: "Processed",
    businessId, costCenterId: missingCostCenter ? null : businessId, supplierId, supplierName: "Proveedor de prueba", warehouseId,
    warehouseName: "Principal", partySiteId: null, supplierInvoiceNumber: null,
    supplierInvoiceDate: receivedAt, receivedAt, updatedAt: receivedAt,
    acceptedAt: receivedAt, processedAt: receivedAt, dueDate: receivedAt,
    purchaseEvidenceType: "InternalReceiptVoucher", createsPayable: true,
    currencyCode: "COP", exchangeRate: 1, exchangeRateSource: "FunctionalCurrency",
    notes: null, netAmount: 50000, taxAmount: 0, grandTotal: 50000,
    functionalNetAmount: 50000, functionalTaxAmount: 0, functionalGrandTotal: 50000,
    lines: [{ lineNumber: 1, productId: "77777777-7777-7777-7777-777777777777",
      description: "Producto de prueba", quantity: 5, unitCost: 10000,
      presentationName: "KG", presentationQuantity: 5, unitsPerPresentation: 1,
      discountAmount: 0, taxCode: "IVA-0", taxRate: 0, taxTreatment: "NotApplicable",
      netAmount: 50000, taxAmount: 0, lineTotal: 50000,
      functionalNetAmount: 50000, functionalTaxAmount: 0, functionalLineTotal: 50000,
      allocatedLandedCostAmount: 0, recognizedInventoryCostAmount: 50000 }],
    additionalCostDocuments: [], referencedCostDocuments: [], accountingStatuses: [],
  };
  await page.context().addCookies([{ name: "auth_token", value: "e2e",
    url: baseURL!, httpOnly: true, sameSite: "Lax" }]);
  await page.addInitScript(({ tenantId, businessId, user }) => {
    localStorage.setItem("selected_tenant_id", tenantId);
    localStorage.setItem("selected_business_id", businessId);
    localStorage.setItem("auth-state", JSON.stringify({ state: { isAuthenticated: true, user }, version: 0 }));
  }, { tenantId, businessId, user });
  await page.route("**/api/**", async route => {
    const { pathname: path, searchParams } = new URL(route.request().url());
    if (path.includes("/goods-receipts/drafts/") && route.request().method() === "PUT") {
      const submitted = route.request().postDataJSON() as {
        draftId: string; costEditOfReceiptId: string; baseCostRevisionNumber: number; costCenterId: string;
        lines: { lineNumber: number; productId: string; quantity: number }[];
        receivedAt: string; supplierInvoiceDate: string; dueDate: string;
        supplierInvoiceNumber: string; purchaseEvidenceType: string;
      };
      expect(submitted.costEditOfReceiptId).toBe(documentId);
      expect(submitted.baseCostRevisionNumber).toBe(0);
      expect(submitted.costCenterId).toBe(businessId);
      expect(submitted.lines).toEqual([expect.objectContaining({
        lineNumber: 2, productId: "88888888-8888-8888-8888-888888888888", quantity: 4,
      })]);
      expect(submitted.purchaseEvidenceType).toBe("SupplierElectronicInvoice");
      expect(submitted.supplierInvoiceNumber).toBe("FE-PRUEBA");
      expect(submitted.receivedAt).toBe(receivedAt);
      expect(submitted.supplierInvoiceDate).toBe(receivedAt);
      expect(submitted.dueDate).toBe(receivedAt);
      await route.fulfill({ status: 200, contentType: "application/json",
        body: JSON.stringify({ draftId: submitted.draftId, concurrencyToken: "AQIDBA==" }) });
      return;
    }
    let body: unknown = [];
    if (path === "/api/auth/me") body = user;
    else if (path.endsWith("/pos/approvals/synchronization/negotiate"))
      body = { clientAccessUri: "wss://qa.invalid/receipts" };
    else if (path.endsWith("/execution-context/tenants")) body = [{ tenantId, name: "Prueba" }];
    else if (path.endsWith("/execution-context/businesses")) body = [{ tenantId, businessId, name: "Prueba", timeZone: "America/Bogota" }];
    else if (path.endsWith("/execution-context/access")) body = { tenantId, businessId, roles: user.roles, permissions };
    else if (path.endsWith("/accounting/cost-centers")) body = {
      items: [{ costCenterId: businessId, code: "01", name: "Operación principal", isActive: true }],
      page: 1, pageSize: 1, totalCount: missingCostCenter ? 2 : 1, totalPages: missingCostCenter ? 2 : 1,
    };
    else if (path.endsWith(`/goods-receipts/${documentId}/cost-edit`))
      body = { goodsReceiptId: documentId, baseCostRevisionNumber: 0, lastLineNumber: 1, draft: null };
    else if (path.endsWith(`/goods-receipts/${documentId}`)) body = detail;
    else if (path.endsWith("/goods-receipts/withholding-preview"))
      body = { lines: [], adjustments: [], withholdingTotal: 0, netAmount: 50000 };
    else if (path.endsWith("/goods-receipts")) {
      listRequests.push(searchParams);
      body = { items: [{ ...detail, status }], page: 1, pageSize: 25, totalCount: 1, totalPages: 1 };
    }
    else if (path.endsWith("/goods-receipts/options")) body = {
      warehouses: [{ warehouseId, name: "Principal" }], suppliers: [],
      purchaseEvidenceTypes: [
        { code: "InternalReceiptVoucher", label: "Comprobante interno" },
        { code: "SupplierElectronicInvoice", label: "Factura electrónica del proveedor" },
      ], withholdingConcepts: [], withholdingJurisdictions: [],
      purchaseCostEvidenceTypes: [], purchaseCostKinds: [], purchaseCostTreatments: [],
      purchaseCostAllocationMethods: [], purchaseTaxRates: [], purchaseTaxTreatments: [],
      purchaseCurrencies: [{ code: "COP", label: "Peso colombiano", description: null }],
      exchangeRateSources: [], purchaseCostAssociationModes: [],
    };
    else if (path.endsWith("/goods-receipts/products")) body = {
      items: [{
        productId: "88888888-8888-8888-8888-888888888888", name: "Producto nuevo", productCode: "PR-NUEVO",
        isAssociated: true, latestUnitCost: 10000, barcodes: [], baseUnitCode: "EA",
        purchasePresentationName: "Unidad", unitsPerPresentation: 1,
        taxCode: "IVA-0", taxRate: 0, taxTreatment: "NotApplicable",
      }], page: 1, pageSize: 10, totalCount: 1, totalPages: 1,
    };
    else if (path.endsWith("/purchase-orders"))
      body = { items: [], page: 1, pageSize: 100, totalCount: 0, totalPages: 0 };
    await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
  });
  await page.goto("/dashboard/purchasing/goods-receipts");
  const row = page.getByRole("row").filter({ hasText: "EMC-EDITAR" });
  await expect(row.getByText("En proceso", { exact: true })).toBeVisible();
  const search = page.getByPlaceholder("Documento, proveedor, factura o bodega");
  await search.fill("EMC-EDITAR");
  await expect.poll(() => listRequests.at(-1)?.get("search")).toBe("EMC-EDITAR");
  const refresh = page.getByRole("button", { name: "Actualizar recepciones" });
  await expect(refresh).toBeEnabled();
  await expect.poll(() => sockets.length).toBeGreaterThan(0);
  const socket = sockets.at(-1)!;
  const notice = JSON.stringify({ type: "message", data: {
    Stream: "GoodsReceipts", TenantId: tenantId, BusinessId: businessId,
  } });
  const previousReads = listRequests.length;
  status = "Processed";
  socket.send(notice);
  await expect(row.getByText("Procesada", { exact: true })).toBeVisible();
  expect(listRequests).toHaveLength(previousReads + 1);
  socket.send(notice);
  status = "Accepted";
  await refresh.click();
  await expect(row.getByText("En proceso", { exact: true })).toBeVisible();
  await expect(refresh).toBeEnabled();
  expect(listRequests).toHaveLength(previousReads + 2);
  await socket.close({ code: 1012, reason: "Reconexión con una compra en proceso" });
  status = "Processed";
  await expect(row.getByText("Procesada", { exact: true })).toBeVisible();
  expect(listRequests).toHaveLength(previousReads + 3);
  expect(listRequests.at(-1)?.get("search")).toBe("EMC-EDITAR");
  await expect(search).toHaveValue("EMC-EDITAR");
  await page.getByText("EMC-EDITAR", { exact: true }).click();
  const detailDialog = page.getByRole("dialog", { name: "EMC-EDITAR" });
  await detailDialog.getByRole("button", { name: "Editar compra" }).click();
  const editor = page.getByRole("dialog", { name: "Editar compra" });
  await expect(editor).toBeVisible();
  await expect(editor.getByText(/La compra genera su cuenta por pagar/)).toHaveCount(0);
  const center = editor.getByRole("combobox", { name: "Centro de costo de compra" });
  if (missingCostCenter) {
    await page.setViewportSize({ width: 390, height: 700 });
    await expect(center).toBeEnabled();
    await editor.getByRole("button", { name: "Guardar cambios" }).click();
    const warning = editor.getByRole("alert").filter({ hasText: "Selecciona el centro de costo." });
    await expect(warning).toBeInViewport({ ratio: 1 });
    expect(await warning.evaluate(element => element.scrollHeight <= element.clientHeight)).toBe(true);
    await expect(center).toBeFocused();
    await center.click();
    await page.getByRole("option", { name: "01 · Operación principal" }).click();
    await expect(warning).toHaveCount(0);
    await page.setViewportSize({ width: 1440, height: 1000 });
  } else {
    await expect(center).toBeDisabled();
  }
  await expect(center).toHaveText(/Operación principal/);
  await expect(editor.getByText("Peso colombiano", { exact: true })).toBeVisible();
  await expect(editor.getByRole("columnheader", { name: "Cantidad recibida" })).toBeVisible();
  await expect(editor.getByRole("combobox", { name: "IVA de compra de Producto de prueba" })).toHaveCount(0);
  const originalLine = editor.getByRole("row").filter({ hasText: "Producto de prueba" });
  await expect(originalLine.getByText("KG", { exact: true })).toBeVisible();
  const quantity = originalLine.getByRole("textbox", { name: "Cantidad en KG" });
  await expect(quantity).toBeEditable();
  await editor.getByPlaceholder(/^Escanea o busca/).fill("PR-NUEVO");
  await editor.getByRole("button", { name: "Agregar", exact: true }).click();
  await editor.getByRole("button", { name: "Eliminar Producto de prueba" }).click();
  await expect(editor.getByText("Producto de prueba", { exact: true })).toHaveCount(0);
  await editor.getByRole("row").filter({ hasText: "Producto nuevo" })
    .getByRole("textbox", { name: /^Cantidad en / }).first().fill("4");
  await editor.getByRole("combobox", { name: "Tipo de soporte" }).click();
  await page.getByRole("option", { name: "Factura electrónica del proveedor" }).click();
  await editor.getByPlaceholder("Número de factura").fill("FE-PRUEBA");
  await editor.getByRole("button", { name: /Facturas y otros costos/ }).click();
  await expect(editor.getByRole("button", { name: "Agregar factura" })).toBeVisible();
  await expect(editor.getByRole("button", { name: "Agregar comprobante" })).toBeVisible();
  await editor.getByRole("button", { name: "Guardar borrador" }).click();
  await expect(editor).toBeHidden();
  await page.getByRole("button", { name: "Nueva compra", exact: true }).click();
  const newReceipt = page.getByRole("dialog", { name: "Recepción de compra" });
  await expect(newReceipt).toBeVisible();
  await expect(newReceipt.getByText(/La compra genera su cuenta por pagar/)).toHaveCount(0);
  await expect(newReceipt.getByText("Fecha de emisión", { exact: true })).toBeVisible();
  await expect(newReceipt.getByText("Fecha de vencimiento", { exact: true })).toBeVisible();
});
}
