import { expect, test, type Page, type Route } from "@playwright/test";
import type { GoodsReceiptDetail, GoodsReceiptOptions } from "../src/services/api/goods-receipts";

const tenantId = "11111111-1111-1111-1111-111111111111";
const businessId = "22222222-2222-2222-2222-222222222222";
const userId = "33333333-3333-3333-3333-333333333333";
const supplierId = "44444444-4444-4444-4444-444444444444";
const supplierSiteId = "66666666-6666-6666-6666-666666666666";
const permissions = ["dashboard.read", "purchasing.goods-receipts.read", "purchasing.goods-receipts.create", "purchasing.goods-receipts.confirm", "accounting.read"];

const json = (route: Route, body: unknown) => route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
const receiptOptions: GoodsReceiptOptions = {
  warehouses: [{ warehouseId: "55555555-5555-5555-5555-555555555555", code: "PPL", name: "Principal" }],
  suppliers: [], purchaseEvidenceTypes: [{ code: "InternalReceiptVoucher", label: "Comprobante interno", description: null }],
  purchaseCostEvidenceTypes: [], purchaseCostKinds: [],
  purchaseCostTreatments: [], purchaseCostAllocationMethods: [], purchaseTaxRates: [], purchaseTaxTreatments: [],
  purchaseCurrencies: [{ code: "COP", label: "Peso colombiano", description: null }],
  exchangeRateSources: [{ code: "FunctionalCurrency", label: "Moneda funcional", description: null }],
};
const supplierOption = { partyId: supplierId, roleId: supplierId, partySiteId: supplierSiteId, siteName: "Principal",
  displayName: "Proveedor Andino", identification: "900100200", isPrimary: true, supplierPurchaseEvidencePolicy: "InternalReceiptVoucher",
  supplierDefaultPaymentDueDays: 30 };

async function authenticate(page: Page) {
  await page.context().addCookies([{ name: "auth_token", value: "e2e", url: process.env.AURALY_E2E_BASE_URL ?? "http://127.0.0.1:3000", httpOnly: true, sameSite: "Lax" }]);
  await page.addInitScript(({ tenant, business, user, granted }) => {
    localStorage.setItem("selected_tenant_id", tenant);
    localStorage.setItem("selected_business_id", business);
    localStorage.setItem("auth-state", JSON.stringify({ state: { isAuthenticated: true, user: {
      userId: user, tenantId: tenant, tenantKey: "AURALY", username: "e2e", email: "e2e@auraly.test",
      firstName: "Prueba", lastName: "E2E", avatarUrl: null, roles: ["Administrator"], permissions: granted,
    } }, version: 0 }));
  }, { tenant: tenantId, business: businessId, user: userId, granted: permissions });
}

test.beforeEach(async ({ page }) => {
  await page.route("**/api/**", route => json(route, []));
  await page.route("**/api/auth/me", route => json(route, { userId, tenantId, tenantKey: "AURALY", username: "e2e", email: "e2e@auraly.test", firstName: "Prueba", lastName: "E2E", avatarUrl: null, roles: ["Administrator"], permissions }));
  await page.route("**/api/execution-context/tenants", route => json(route, [{ tenantId, name: "Auraly" }]));
  await page.route("**/api/execution-context/businesses", route => json(route, [{ tenantId, businessId, name: "Auraly", timeZone: "America/Bogota" }]));
  await page.route("**/api/execution-context/access", route => json(route, { tenantId, businessId, roles: ["Administrator"], permissions }));
  await page.route("**/api/commerce/v1/goods-receipts?**", route => json(route, { items: [], page: 1, pageSize: 25, totalCount: 0, totalPages: 0 }));
  await page.route("**/api/commerce/v1/goods-receipts/options", route => json(route, receiptOptions));
  await page.route("**/api/commerce/v1/purchase-orders?**", route => json(route, { items: [], page: 1, pageSize: 100, totalCount: 0, totalPages: 0 }));
  await page.route("**/api/tenant-commercial/subscription", route => json(route, { dianDocumentMonthlyLimit: 100, dianDocumentsUsed: 0 }));
  await page.route("**/api/commerce/v1/portfolio/parties/site-options?**", route => json(route, {
    items: [supplierOption],
    page: 1, pageSize: 10, totalCount: 1, totalPages: 1,
  }));
  await page.route("**/api/commerce/v1/parties/role-options", route => json(route, {
    items: [supplierOption], page: 1, pageSize: 100, totalCount: 1, totalPages: 1,
  }));
  await page.route("**/api/commerce/v1/goods-receipts/cost-withholdings-preview", route => {
    const { documents } = route.request().postDataJSON() as { documents: { costDocumentId: string; lines: { amount: number }[] }[] };
    return json(route, documents.map(document => ({ costDocumentId: document.costDocumentId, calculation: {
      grossAmount: document.lines.reduce((sum, line) => sum + line.amount, 0), withholdingTotal: 0,
      netAmount: document.lines.reduce((sum, line) => sum + line.amount, 0), lines: [],
    } })));
  });

  await authenticate(page);
});

test("una recepción confirmada muestra el costo y no permite agregar facturas ni comprobantes", async ({ page }) => {
  const documentId = "88888888-8888-8888-8888-888888888888";
  const detail: GoodsReceiptDetail = {
    documentId, documentNumber: "EMC00-00000088", status: "Processed",
    warehouseId: receiptOptions.warehouses[0].warehouseId, warehouseName: "Principal",
    supplierId, supplierName: "Proveedor Andino", supplierInvoiceNumber: null,
    supplierInvoiceDate: "2026-10-28T10:00:00-05:00", receivedAt: "2026-10-28T10:00:00-05:00",
    createsPayable: true, dueDate: "2026-11-28T10:00:00-05:00", currencyCode: "COP",
    notes: null, netAmount: 10_000, taxAmount: 0, grandTotal: 10_000,
    acceptedAt: "2026-10-28T10:00:00-05:00", processedAt: "2026-10-28T10:01:00-05:00",
    lines: [{ lineNumber: 1, productId: "77777777-7777-7777-7777-777777777777",
      description: "Producto recibido", quantity: 1, unitCost: 10_000,
      discountAmount: 0, taxCode: "00", taxRate: 0, taxTreatment: "NotApplicable",
      presentationName: "Unidad", presentationQuantity: 1, unitsPerPresentation: 1,
      netAmount: 10_000, taxAmount: 0, lineTotal: 10_000, recognizedInventoryCostAmount: 10_000 }],
    purchaseEvidenceType: "InternalReceiptVoucher", purchaseOrderId: null, withholding: null,
    exchangeRate: 1, exchangeRateDate: null, exchangeRateSource: "FunctionalCurrency",
    functionalNetAmount: 10_000, functionalTaxAmount: 0, functionalGrandTotal: 10_000,
    additionalCostDocuments: null, referencedCostDocuments: null, accountingStatuses: null,
  };
  await page.route(`**/api/commerce/v1/goods-receipts/${documentId}`, route => json(route, detail));
  await page.goto(`/dashboard/purchasing/goods-receipts?receiptId=${documentId}`);
  const receipt = page.getByRole("dialog", { name: detail.documentNumber, exact: true });
  await expect(receipt).toContainText("Producto recibido");
  await expect(receipt.getByRole("button", { name: "Agregar comprobante", exact: true })).toHaveCount(0);
  await expect(receipt.getByRole("button", { name: "Agregar factura", exact: true })).toHaveCount(0);
});

test("emisión y vencimiento se pueden seleccionar y conservan el vencimiento propuesto", async ({ page }) => {
  let savedRequest: Record<string, unknown> | undefined;
  await page.route("**/api/commerce/v1/goods-receipts/drafts/*", route => {
    savedRequest = route.request().postDataJSON();
    return json(route, { ...savedRequest, updatedAt: new Date().toISOString(), concurrencyToken: "AQ==" });
  });
  await page.goto("/dashboard/purchasing/goods-receipts");
  await page.getByRole("button", { name: "Nueva compra" }).click();
  const dialog = page.getByRole("dialog", { name: /Recepción de compra/ });
  await dialog.getByRole("combobox", { name: "Seleccionar proveedor y sede" }).click();
  await page.getByRole("option", { name: /Proveedor Andino/ }).click();

  const issue = dialog.getByText("Fecha de emisión", { exact: true }).locator("..").getByRole("button").first();
  const initialIssue = await issue.textContent();
  await issue.click();
  await page.locator('[data-radix-popper-content-wrapper]:visible button[aria-label*=" de "]:not(:disabled)').first().click();
  await expect(issue).not.toHaveText(initialIssue ?? "");

  const due = dialog.getByText("Fecha de vencimiento", { exact: true }).locator("..").getByRole("button").first();
  const proposedDue = await due.textContent();
  await expect(due).toBeEnabled();
  await due.click();
  await page.locator('[data-radix-popper-content-wrapper]:visible button[aria-label*=" de "]:not(:disabled)').first().click();
  await expect(due).not.toHaveText(proposedDue ?? "");
  await expect(dialog.getByText("La compra genera su cuenta por pagar.", { exact: false })).toBeVisible();
  await expect(dialog.getByText("Contado", { exact: true })).toHaveCount(0);
  await dialog.getByRole("button", { name: "Guardar borrador", exact: true }).click();
  await expect(dialog).not.toBeVisible();
  expect(savedRequest?.createsPayable).toBe(true);
  expect(savedRequest?.dueDate).toBeTruthy();
});

for (const withProducts of [true, false]) {
test(`recuperar un cargo antiguo de contado conserva sus valores (${withProducts ? "con productos" : "captura incompleta"})`, async ({ page }) => {
  const documentId = "88888888-8888-8888-8888-888888888888";
  const costDocumentId = "99999999-9999-9999-9999-999999999999";
  let saved: { additionalCostDocuments: Array<{ createsPayable: boolean; dueDate: string; lines: Array<{ amount: number }> }> } | undefined;
  await page.addInitScript(({ businessId, supplierId, supplierSiteId, documentId, costDocumentId, withProducts }) => {
    localStorage.setItem(`auraly.goods-receipt.entry.${businessId}`, JSON.stringify({
      draftId: documentId, warehouseId: "55555555-5555-5555-5555-555555555555", supplierId, partySiteId: supplierSiteId,
      supplierInvoiceNumber: "COMPRA-ANTERIOR", supplierInvoiceDate: "2026-10-01", purchaseEvidenceType: "InternalReceiptVoucher",
      receivedAt: "2026-10-02T10:00", dueDate: "2026-10-01", notes: "Captura anterior", concurrencyToken: null,
      lines: withProducts ? [{ lineNumber: 1, productId: "77777777-7777-7777-7777-777777777777",
        description: "Producto de la captura", quantity: 1, unitCost: 1000, discountAmount: 0,
        taxCode: "00", taxRate: 0, taxTreatment: "NotApplicable", presentationName: "Unidad",
        presentationQuantity: 1, unitsPerPresentation: 1 }] : [],
      currencyCode: "COP", exchangeRate: 1, exchangeRateDate: "2026-10-01", exchangeRateSource: "FunctionalCurrency",
      additionalCostDocuments: [{ costDocumentId, supplierId, partySiteId: supplierSiteId, purchaseEvidenceType: "InternalReceiptVoucher",
        documentNumber: "FLETE-ANTERIOR", issuedAt: "2026-10-01", createsPayable: false, dueDate: null,
        currencyCode: "COP", exchangeRate: 1, exchangeRateDate: "2026-10-01", exchangeRateSource: "FunctionalCurrency",
        lines: [{ lineNumber: 1, costKind: "Freight", description: "Flete anterior", amount: 5000,
          taxableBaseAmount: 0, taxCode: "00", taxRate: 0, taxAmount: 0, taxTreatment: "NotApplicable",
          costTreatment: "Capitalize", allocationMethod: "Value" }] }],
    }));
  }, { businessId, supplierId, supplierSiteId, documentId, costDocumentId, withProducts });
  await page.route("**/api/commerce/v1/goods-receipts/withholding-preview", route =>
    json(route, { grossAmount: 1000, withholdingTotal: 0, netAmount: 1000, lines: [] }));
  await page.route("**/api/commerce/v1/goods-receipts/drafts/*", route => {
    saved = route.request().postDataJSON();
    return json(route, { ...saved, updatedAt: new Date().toISOString(), concurrencyToken: "AQ==" });
  });
  await page.goto("/dashboard/purchasing/goods-receipts");
  await page.getByRole("button", { name: "Nueva compra" }).click();
  const dialog = page.getByRole("dialog", { name: /Recepción de compra/ });
  await expect(dialog.locator("textarea")).toHaveValue("Captura anterior");
  if (!withProducts) {
    await expect(dialog.getByText("Los cargos se conservan en el borrador.", { exact: false })).toBeVisible();
    await dialog.getByRole("button", { name: "Confirmar entrada", exact: true }).click();
    await expect(page.getByText("Selecciona proveedor, sede, bodega, tipo de soporte y agrega al menos un producto.", { exact: true })).toBeVisible();
    await expect(dialog.locator("textarea")).toHaveValue("Captura anterior");
    expect(saved).toBeUndefined();
    return;
  }
  await dialog.getByRole("button", { name: "Guardar borrador", exact: true }).click();
  await expect(dialog).not.toBeVisible();
  expect(saved?.additionalCostDocuments[0].createsPayable).toBe(true);
  expect(saved?.additionalCostDocuments[0].dueDate.slice(0,10)).toBe("2026-10-01");
  expect(saved?.additionalCostDocuments[0].lines[0].amount).toBe(5000);
});
}

test("el descuento comercial porcentual recalcula al cambiar la cantidad y se guarda sin duplicar el importe", async ({ page }) => {
  let savedRequest: { lines: Array<{ commercialDiscountPercent: number; discountAmount: number }> } | undefined;
  await page.route("**/api/commerce/v1/goods-receipts/withholding-preview", route => {
    const line = route.request().postDataJSON().lines[0] as { quantity: number; commercialDiscountPercent?: number };
    const amount = line.quantity === 2 ? 1800 : line.commercialDiscountPercent === 10 ? 900 : 1000;
    return json(route, { grossAmount: amount, withholdingTotal: 0, netAmount: amount, lines: [] });
  });
  await page.route("**/api/commerce/v1/goods-receipts/products?**", route => json(route, {
    items: [{ productId: "77777777-7777-7777-7777-777777777777", productCode: "PR-1",
      name: "Producto con descuento", barcodes: [], isAssociated: true, latestUnitCost: 1000,
      averageUnitCost: 1000, taxCode: "00", taxRate: 0, taxTreatment: "NotApplicable",
      baseUnitCode: "NIU", purchasePresentationName: "Unidad", unitsPerPresentation: 1 }],
    page: 1, pageSize: 10, totalCount: 1, totalPages: 1,
  }));
  await page.route("**/api/commerce/v1/goods-receipts/drafts/*", route => {
    savedRequest = route.request().postDataJSON();
    return json(route, { ...savedRequest, concurrencyToken: "AQ==", updatedAt: new Date().toISOString() });
  });
  await page.goto("/dashboard/purchasing/goods-receipts");
  await page.getByRole("button", { name: "Nueva compra" }).click();
  const dialog = page.getByRole("dialog", { name: /Recepción de compra/ });
  await dialog.getByRole("combobox", { name: "Seleccionar proveedor y sede" }).click();
  await page.getByRole("option", { name: /Proveedor Andino/ }).click();
  await dialog.getByPlaceholder("Escanea o busca por código, referencia, nombre o código del proveedor").fill("Producto");
  const addProduct = dialog.getByRole("button", { name: "Agregar", exact: true });
  await expect(addProduct).toBeEnabled();
  await addProduct.click();
  const percentage = dialog.getByRole("textbox", { name: "Descuento comercial (%) de Producto con descuento", exact: true });
  await percentage.fill("10");
  await percentage.press("Tab");
  const row = dialog.getByRole("row").filter({ hasText: "Producto con descuento" });
  await expect(row).toContainText("900");
  await row.getByRole("spinbutton", { name: "Cantidad en Unidad", exact: true }).fill("2");
  await percentage.click();
  await expect(row).toContainText("1.800");
  await dialog.getByRole("button", { name: "Guardar borrador", exact: true }).click();
  await expect(dialog).not.toBeVisible();
  expect(savedRequest?.lines[0].commercialDiscountPercent).toBe(10);
  expect(savedRequest?.lines[0].discountAmount).toBe(0);
});

test("un conflicto al guardar conserva la captura y no sobrescribe otra versión", async ({ page }) => {
  const draftRequests: string[] = [];
  await page.route("**/api/commerce/v1/goods-receipts/drafts/*", route => {
    draftRequests.push(route.request().method());
    return route.fulfill({ status: 409, contentType: "application/problem+json",
      body: JSON.stringify({ status: 409, detail: "El borrador cambió en otra sesión." }) });
  });
  await page.goto("/dashboard/purchasing/goods-receipts");
  await page.getByRole("button", { name: "Nueva compra" }).click();
  const dialog = page.getByRole("dialog", { name: /Recepción de compra/ });
  await dialog.locator("textarea").fill("Conservar mi captura sin sobrescribir otra sesión");
  await dialog.getByRole("button", { name: "Guardar borrador", exact: true }).click();
  await expect(page.getByText("El borrador cambió en otra sesión. Ábrelo desde la lista para revisar la versión actual antes de guardar.")).toBeVisible();
  await expect(dialog.locator("textarea")).toHaveValue("Conservar mi captura sin sobrescribir otra sesión");
  expect(draftRequests).toEqual(["PUT"]);
});


test("sin cupo DIAN conserva la recepción y permite volver al comprobante", async ({ page }) => {
  let quotaReads = 0;
  await page.route("**/api/tenant-commercial/subscription", route => {
    quotaReads += 1;
    return json(route, { dianDocumentMonthlyLimit: 100, dianDocumentsUsed: 0, hasDianDocumentQuota: false });
  });
  await page.route("**/api/commerce/v1/goods-receipts/options", route => json(route, {
    ...receiptOptions, purchaseEvidenceTypes: [
      ...receiptOptions.purchaseEvidenceTypes,
      { code: "BuyerElectronicSupportDocument", label: "Documento soporte electrónico", description: null },
    ],
  }));
  await page.route("**/api/commerce/v1/portfolio/parties/site-options?**", route => json(route, {
    items: [{ ...supplierOption, supplierPurchaseEvidencePolicy: null }],
    page: 1, pageSize: 10, totalCount: 1, totalPages: 1,
  }));
  await page.goto("/dashboard/purchasing/goods-receipts");
  await expect(page.getByRole("button", { name: "Nueva compra" })).toBeVisible();
  expect(quotaReads).toBe(0);
  await page.getByRole("button", { name: "Nueva compra" }).click();
  const editor = page.getByRole("dialog", { name: /Recepción de compra/ });
  await editor.getByRole("combobox", { name: "Seleccionar proveedor y sede" }).click();
  await page.getByRole("option", { name: /Proveedor Andino/ }).click();
  await editor.locator("textarea").fill("Recepción que debe conservarse");
  const evidence = editor.getByRole("combobox", { name: "Tipo de soporte", exact: true });
  await evidence.click();
  await page.getByRole("option", { name: "Documento soporte electrónico", exact: true }).click();
  const notice = page.getByRole("dialog", { name: "No tienes documentos DIAN disponibles" });
  await expect(notice).toBeVisible();
  await notice.getByRole("button", { name: "Volver al comprobante" }).click();
  await expect(editor.locator("textarea")).toHaveValue("Recepción que debe conservarse");
  await evidence.click();
  await page.getByRole("option", { name: "Comprobante interno", exact: true }).click();
  await expect(evidence).toHaveText("Comprobante interno");
  expect(quotaReads).toBe(1);
});


for (const distribute of [false, true]) {
  test(`varios comprobantes cargan el valor total y parcial ${distribute ? "y mantienen la revisión por peso" : "sin consultar el detalle"}`, async ({ page }, info) => {
    if (distribute) await page.setViewportSize({ width: 820, height: 1024 });
    const entryId = "91000000-0000-0000-0000-000000000001";
    const sourceId = "91000000-0000-0000-0000-000000000002";
    const secondEntryId = "91000000-0000-0000-0000-000000000004";
    let voucherReads = 0;
    let candidateReads = 0;
    let finishInitialCandidates: () => void = () => {};
    const initialCandidatesReady = new Promise<void>(resolve => { finishInitialCandidates = resolve; });
    let budgetUnavailable = false;
    let expectedVoucherReads = 0;
    let saved: { referencedCostDocuments: Array<{ entryId: string; mode: string; lines: Array<{ functionalAmount: number }> }>; additionalCostDocuments: unknown[] } | undefined;
    await page.route("**/api/commerce/v1/accounting/cost-centers?**", route => json(route, {
      items: [{ costCenterId: businessId, tenantId, code: "CC01", name: "Principal", isActive: true }],
      page: 1, pageSize: 1, totalCount: 1, totalPages: 1,
    }));
    await page.route("**/api/commerce/v1/goods-receipts/options", route => json(route, {
      ...receiptOptions,
      purchaseCostAssociationModes: [
        { code: "Associate", label: "Solo asociar", description: "Sin modificar el costo" },
        { code: "Distribute", label: "Distribuir entre los productos", description: "Repartir el valor elegido" },
      ],
      purchaseCostAllocationMethods: [{ code: "Value", label: "Por valor", description: null }, { code: "Weight", label: "Por peso", description: null }],
    }));
    await page.route("**/api/commerce/v1/parties/role-options?**", route => json(route, {
      items: [{ ...supplierOption, role: "Supplier" }], page: 1, pageSize: 10, totalCount: 1, totalPages: 1,
    }));
    await page.route("**/api/commerce/v1/goods-receipts/cost-vouchers?**", async route => {
      candidateReads += 1;
      if (candidateReads === 1) await initialCandidatesReady;
      const query = new URL(route.request().url()).searchParams;
      expect(query.get("partyId")).toBe(supplierId);
      expect(query.get("pageSize")).toBe("10");
      const items = [{ entryId, entryNumber: "CC-FLETE", documentNumber: "FLETE-5000000",
        occurredAt: "2026-09-30T12:00:00-05:00", partyName: "Proveedor Andino", description: "Flete ya reconocido",
        accountCode: "5195", accountName: "Fletes", concept: "Transporte", eligibleLineCount: 1,
        eligibleFunctionalAmount: 5000000, assignedFunctionalAmount: 0,
        budgetLines: [{ entryLineNumber: 1, availableFunctionalAmount: 5000000 }] }, {
        entryId: secondEntryId, entryNumber: "ASI-EMPAQUE", documentNumber: "ASI-EMPAQUE",
        occurredAt: "2026-09-29T12:00:00-05:00", partyName: "Proveedor Andino", description: "Empaque de transporte",
        accountCode: "5195", accountName: "Fletes", concept: "Empaque", eligibleLineCount: 2,
        eligibleFunctionalAmount: 20000, assignedFunctionalAmount: 0,
        budgetLines: [{ entryLineNumber: 3, availableFunctionalAmount: 6000 }, { entryLineNumber: 4, availableFunctionalAmount: 14000 }] }];
      const search = query.get("search");
      const filtered = search ? items.filter(item => item.documentNumber.includes(search)) : items;
      return json(route, { items: filtered, page: 1, pageSize: 10, totalCount: filtered.length, totalPages: 1 });
    });
    await page.route(`**/api/commerce/v1/goods-receipts/cost-vouchers/${entryId}`, route => {
      voucherReads += 1;
      if (budgetUnavailable) return route.fulfill({ status: 503, contentType: "application/json", body: JSON.stringify({ title: "Consulta no disponible" }) });
      return json(route, { entryId, entryNumber: "CC-FLETE", sourceDocumentId: sourceId, sourceDocumentType: "Expense", lines: [
        { lineNumber: 1, accountId: "cost", accountCode: "5195", accountName: "Fletes", partyId: supplierId,
          partyName: "Proveedor Andino", description: "Transporte", debit: 5000000, credit: 0, eligibleFunctionalAmount: 5000000, assignedFunctionalAmount: 0 },
        { lineNumber: 2, accountId: "vat", accountCode: "2408", accountName: "IVA descontable", partyId: supplierId,
          partyName: "Proveedor Andino", description: "IVA", debit: 950000, credit: 0, eligibleFunctionalAmount: 0, assignedFunctionalAmount: 0 },
        { lineNumber: 3, accountId: "payable", accountCode: "2205", accountName: "Proveedores", partyId: supplierId,
          partyName: "Proveedor Andino", description: "Obligación", debit: 0, credit: 5950000, eligibleFunctionalAmount: 0, assignedFunctionalAmount: 0 },
      ] });
    });
    const withholdings = [
      { ruleId: "d4444444-4444-4444-4444-444444444441", name: "Retención en la fuente", amount: 25 },
      { ruleId: "d4444444-4444-4444-4444-444444444442", name: "Retención de industria y comercio", amount: 8 },
    ];
    await page.route("**/api/commerce/v1/goods-receipts/withholding-preview", route => json(route, {
      grossAmount: 1000, withholdingTotal: 33, netAmount: 967,
      lines: withholdings.map(rule => ({ ...rule, ruleVersion: 1, taxableBase: 1000 })),
    }));
    await page.route("**/api/commerce/v1/goods-receipts/drafts/*", route => {
      saved = route.request().postDataJSON();
      return json(route, { ...saved, updatedAt: new Date().toISOString(), concurrencyToken: "AQ==" });
    });
    await page.addInitScript(({ businessId, supplierId, supplierSiteId, withholdings }) => {
      localStorage.setItem(`auraly.goods-receipt.entry.${businessId}`, JSON.stringify({
        draftId: "91000000-0000-0000-0000-000000000003", warehouseId: "55555555-5555-5555-5555-555555555555",
        supplierId, partySiteId: supplierSiteId, supplierInvoiceDate: "2026-10-01", purchaseEvidenceType: "InternalReceiptVoucher",
        receivedAt: "2026-10-01T10:00", dueDate: "2026-10-31", notes: "Mercancía con cargo existente", concurrencyToken: null,
        currencyCode: "COP", exchangeRate: 1, exchangeRateDate: "2026-10-01", exchangeRateSource: "FunctionalCurrency", additionalCostDocuments: [],
        withholdingAdjustments: withholdings.map(rule => ({ ruleId: rule.ruleId, ruleVersion: 1,
          manualLineId: rule.ruleId, taxableBase: 1000, amount: rule.amount, reason: "" })),
        lines: [{ lineNumber: 1, productId: "77777777-7777-7777-7777-777777777777", description: "Producto de prueba", quantity: 1,
          unitCost: 1000, discountAmount: 0, taxCode: "00", taxRate: 0, taxTreatment: "NotApplicable", presentationName: "Unidad", presentationQuantity: 1, unitsPerPresentation: 1 }],
      }));
    }, { businessId, supplierId, supplierSiteId, withholdings });
    await page.goto("/dashboard/purchasing/goods-receipts");
    expect(voucherReads).toBe(0);
    await page.getByRole("button", { name: "Nueva compra" }).click();
    const editor = page.getByRole("dialog", { name: /Recepción de compra/ });
    await expect(editor.locator("textarea")).toHaveValue("Mercancía con cargo existente");
    await editor.getByRole("button", { name: /Facturas y otros costos/ }).click();
    await expect(editor.getByRole("button", { name: "Agregar factura", exact: true })).toBeVisible();
    await editor.getByRole("button", { name: "Agregar comprobante", exact: true }).click();
    const modal = page.getByRole("dialog", { name: "Agregar comprobantes a la compra" });
    const grid = modal.getByRole("region", { name: "Grilla de comprobantes" });
    const gridSize = () => grid.evaluate(node => node.clientHeight);
    const modalSize = () => modal.evaluate(node => node.clientHeight);
    const initialSize = [await gridSize(), await modalSize()];
    try {
      await modal.getByRole("combobox", { name: "Tercero de los comprobantes de compra" }).click();
      await page.getByRole("option", { name: /Proveedor Andino/ }).click();
      await expect(grid.getByRole("status")).toHaveText("Consultando comprobantes…");
      expect([await gridSize(), await modalSize()]).toEqual(initialSize);
      await modal.screenshot({ path: info.outputPath("comprobantes-cargando.png") });
    } finally {
      finishInitialCandidates();
    }
    await expect(modal.getByRole("combobox", { name: "Comprobante para asociar a la compra" })).toHaveCount(0);
    await expect(modal.getByText("Flete ya reconocido")).toBeVisible();
    const otherRow = modal.getByRole("row").filter({ hasText: "Empaque de transporte" });
    expect((await otherRow.getByRole("cell").first().innerText()).match(/ASI-EMPAQUE/g)).toHaveLength(1);
    const apply = modal.getByRole("button", { name: "Aplicar comprobantes", exact: true });
    await expect(apply).toBeDisabled();
    const search = modal.getByPlaceholder("Buscar comprobantes del tercero…", { exact: true });
    await search.fill("Documento inexistente");
    await expect(grid.getByText("No hay comprobantes de costo contabilizados para este tercero.")).toBeVisible();
    expect([await gridSize(), await modalSize()]).toEqual(initialSize);
    await modal.screenshot({ path: info.outputPath("comprobantes-sin-resultados.png") });
    await search.fill("FLETE-5000000");
    await expect(otherRow).toHaveCount(0);
    await modal.getByLabel("Valor a cargar de FLETE-5000000", { exact: true }).fill("3000000");
    await search.clear();
    await expect(otherRow).toBeVisible();
    await modal.getByLabel("Valor a cargar de ASI-EMPAQUE", { exact: true }).fill("20001");
    await expect(apply).toBeDisabled();
    await expect(otherRow.getByRole("alert")).toHaveText("Supera el disponible.");
    await otherRow.getByRole("button", { name: "Cargar todo el disponible de ASI-EMPAQUE" }).click();
    await expect(modal.getByText(/2 comprobantes.*3\.020\.000/)).toBeVisible();
    await modal.screenshot({ path: info.outputPath("comprobantes-en-grilla.png") });
    await apply.click();
    await expect(modal).toBeHidden();
    await expect(editor.getByText("CC-FLETE", { exact: true })).toBeVisible();
    await expect(editor.getByText("FLETE-5000000", { exact: true })).toBeVisible();
    await expect(editor.getByText("Flete ya reconocido", { exact: true })).toBeVisible();
    await expect(editor.getByText("ASI-EMPAQUE", { exact: true })).toBeVisible();
    await expect(editor.getByRole("button", { name: "Revisar comprobante ASI-EMPAQUE" }).locator("../.."))
      .toContainText("Proveedor Andino");
    if (!distribute) {
      await editor.getByRole("button", { name: "Agregar comprobante", exact: true }).click();
      await expect(modal.getByLabel("Valor a cargar de FLETE-5000000", { exact: true })).toHaveValue(/3\s?000\s?000/);
      const existing = modal.getByLabel("Valor a cargar de ASI-EMPAQUE", { exact: true });
      await expect(existing).toHaveValue(/20\s?000/);
      await expect(apply).toBeDisabled();
      await existing.fill("0");
      await expect(modal.getByText(/1 comprobante.*3\.000\.000/)).toBeVisible();
      await modal.getByRole("button", { name: "Cancelar", exact: true }).click();
      await editor.getByRole("button", { name: "Agregar comprobante", exact: true }).click();
      await expect(existing).toHaveValue(/20\s?000/);
      await existing.fill("8000");
      await expect(otherRow).toContainText(/12[.\s]000/);
      await expect(modal.getByText(/2 comprobantes.*3\.008\.000/)).toBeVisible();
      await modal.screenshot({ path: info.outputPath("comprobantes-reabiertos.png") });
      await apply.click();
      await expect(modal).toBeHidden();
    }
    const taxTable = editor.getByRole("table", { name: "Retenciones aplicadas" });
    for (const rule of withholdings) {
      await expect(taxTable.getByRole("row").filter({ hasText: rule.name })).toContainText(String(rule.amount));
    }
    const taxPanel = taxTable.locator("..");
    for (const viewport of [{ width: 390, height: 844 }, { width: 1366, height: 768 }]) {
      await page.setViewportSize(viewport);
      expect(await taxPanel.evaluate(node => node.scrollWidth <= node.clientWidth)).toBe(true);
      const notes = editor.getByPlaceholder("Observaciones de recepción");
      const observation = await notes.locator("..").boundingBox();
      const panel = await taxPanel.boundingBox();
      const summary = await editor.getByText("Resumen consolidado · COP", { exact: true }).locator("..").boundingBox();
      expect(observation!.y - panel!.y - panel!.height).toBeGreaterThanOrEqual(0);
      expect(observation!.y - panel!.y - panel!.height).toBeLessThanOrEqual(24);
      expect(Math.abs(observation!.x - panel!.x)).toBeLessThanOrEqual(1);
      expect(Math.abs(observation!.width - panel!.width)).toBeLessThanOrEqual(1);
      if (viewport.width >= 1280) {
        expect(observation!.x + observation!.width).toBeLessThan(summary!.x);
        const notesBox = await notes.boundingBox();
        expect(Math.abs(notesBox!.y + notesBox!.height - summary!.y - summary!.height)).toBeLessThanOrEqual(1);
      }
      const capture = notes.locator(viewport.width >= 1280 ? "../../.." : "../..");
      await capture.screenshot({ path: info.outputPath(`retenciones-y-observaciones-${viewport.width}.png`) });
    }
    if (distribute) {
      await expect(editor.locator("p").filter({ hasText: /^Costo total.*3\.021\.000 COP$/ })).toBeVisible();
      const financialDiscount = editor.getByRole("button", { name: "Descuento financiero acordado con el proveedor" });
      await expect(financialDiscount).toHaveAttribute("aria-expanded", "false");
      await financialDiscount.click();
      await expect(financialDiscount).toHaveAttribute("aria-expanded", "true");
      await expect(editor.getByLabel("Descuento financiero (%)", { exact: true })).toHaveValue("");
      await editor.getByLabel("Descuento financiero (%)", { exact: true }).fill("10");
      await editor.getByText("Aplicarlo al costo al confirmar la compra", { exact: true }).click();
      await expect(editor.getByText(/Descuento financiero -.*100/)).toBeVisible();
      await expect(editor.locator("p").filter({ hasText: /^Costo total.*3\.020\.900 COP$/ })).toBeVisible();
    }
    if (distribute) {
      budgetUnavailable = true;
      await editor.getByRole("button", { name: "Revisar comprobante CC-FLETE", exact: true }).click();
      const review = page.getByRole("dialog", { name: "Revisar comprobante de la compra" });
      await expect(review.getByRole("alert")).toContainText("No se pudo consultar el comprobante");
      await expect(review.getByRole("button", { name: "Actualizar comprobante", exact: true })).toBeDisabled();
      const failedReads = voucherReads;
      expect(failedReads).toBeGreaterThanOrEqual(1);
      expect(failedReads).toBeLessThanOrEqual(2);
      budgetUnavailable = false;
      await review.getByRole("button", { name: "Reintentar", exact: true }).click();
      await expect(review.getByRole("button", { name: "Actualizar comprobante", exact: true })).toBeEnabled();
      expectedVoucherReads = failedReads + 1;
      expect(voucherReads).toBe(expectedVoucherReads);
      await expect(review.getByText("2408 · IVA descontable")).toHaveCount(0);
      await expect(review.getByText("2205 · Proveedores")).toHaveCount(0);
      await review.getByRole("combobox", { name: "Método de reparto de 5195" }).click();
      await page.getByRole("option", { name: "Por peso" }).click();
      await expect(review.getByRole("button", { name: "Actualizar comprobante", exact: true })).toBeDisabled();
      await expect(review.getByRole("alert")).toContainText("cada producto necesita un peso positivo");
      await review.getByLabel("Peso total de Producto de prueba").fill("2");
      await review.getByRole("button", { name: "Actualizar comprobante", exact: true }).click();
      await expect(review).toBeHidden();
    }
    await editor.getByRole("button", { name: "Guardar borrador", exact: true }).click();
    await expect(editor).toBeHidden();
    expect(saved!.additionalCostDocuments).toHaveLength(0);
    expect(saved!.referencedCostDocuments).toEqual([
      expect.objectContaining({ entryId, reference: "FLETE-5000000", observation: "Flete ya reconocido", partyName: "Proveedor Andino",
        mode: "Distribute", lines: [expect.objectContaining({ functionalAmount: 3000000, allocationMethod: distribute ? "Weight" : "Value" })] }),
      expect.objectContaining({ entryId: secondEntryId, reference: null, observation: "Empaque de transporte", mode: "Distribute", lines: [
        { entryLineNumber: 3, functionalAmount: distribute ? 6000 : 2400, allocationMethod: "Value" },
        { entryLineNumber: 4, functionalAmount: distribute ? 14000 : 5600, allocationMethod: "Value" },
      ] }),
    ]);
    expect(voucherReads).toBe(expectedVoucherReads);
    expect(candidateReads).toBe(3);
  });
}

for (const count of [2, 100]) test(`las facturas adicionales comparten consultas de proveedores y retenciones (${count})`, async ({ page }) => {
  const documentId = "88888888-8888-8888-8888-888888888888";
  const suppliers = Array.from({ length: count }, (_, index) => ({ ...supplierOption,
    roleId: `77777777-7777-7777-7777-${String(index + 1).padStart(12, "0")}`,
    partyId: `88888888-8888-8888-8888-${String(index + 1).padStart(12, "0")}`,
    partySiteId: `99999999-9999-9999-9999-${String(index + 1).padStart(12, "0")}`, displayName: `Transportador ${index + 1}` }));
  const costs = suppliers.map((supplier, index) => ({ costDocumentId: crypto.randomUUID(), supplierId: supplier.roleId,
    partySiteId: supplier.partySiteId,
    withholdingAdjustments: [{ruleId:"rf", ruleVersion:1, manualLineId:crypto.randomUUID(), taxableBase:null, amount:null, reason:""}],
    purchaseEvidenceType: "InternalReceiptVoucher", documentNumber: `FLETE-${index + 1}`, issuedAt: "2026-10-01",
    createsPayable: true, dueDate: "2026-10-31", currencyCode: "COP", exchangeRate: 1,
    exchangeRateDate: "2026-10-01", exchangeRateSource: "FunctionalCurrency", lines: [{ lineNumber: 1,
      costKind: "Freight", description: "Flete", amount: 1000, taxableBaseAmount: 0, taxCode: "00", taxRate: 0,
      taxAmount: 0, taxTreatment: "NotApplicable", costTreatment: "Capitalize", allocationMethod: "Value" }] }));
  let metadataReads = 0, previewReads = 0, individualReads = 0, failPreview = false;
  await page.route("**/api/commerce/v1/portfolio/parties/site-options?**", route => {
    const params = new URL(route.request().url()).searchParams;
    const items = [supplierOption, ...suppliers].filter(supplier =>
      (!params.get("partySiteId") || supplier.partySiteId === params.get("partySiteId")) &&
      (!params.get("roleId") || supplier.roleId === params.get("roleId")));
    return json(route, { items, page: 1, pageSize: 25, totalCount: items.length, totalPages: 1 });
  });
  await page.route("**/api/commerce/v1/parties/role-options", route => {
    metadataReads++;
    expect(route.request().method()).toBe("POST");
    expect(route.request().postDataJSON().roleIds).toHaveLength(count);
    return json(route, { items: suppliers, page: 1, pageSize: count, totalCount: count, totalPages: 1 });
  });
  await page.route("**/api/commerce/v1/parties/role-options?**", route => { individualReads++; return json(route, {}); });
  await page.route("**/api/commerce/v1/goods-receipts/cost-withholding-preview", route => { individualReads++; return json(route, {}); });
  await page.route("**/api/commerce/v1/goods-receipts/cost-withholdings-preview", route => {
    previewReads++;
    expect(route.request().postDataJSON().documents).toHaveLength(count);
    if (failPreview) return route.fulfill({ status: 503, json: { detail: "No está disponible la vista previa." } });
    return json(route, costs.map(cost => ({ costDocumentId: cost.costDocumentId,
      calculation: { grossAmount: 1000, withholdingTotal: 100, netAmount: 900, lines: [] } })));
  });
  await page.addInitScript(({ businessId, documentId, supplierId, supplierSiteId, costs }) => {
    localStorage.setItem(`auraly.goods-receipt.entry.${businessId}`, JSON.stringify({ draftId: documentId,
      warehouseId: "55555555-5555-5555-5555-555555555555", supplierId, partySiteId: supplierSiteId,
      supplierInvoiceNumber: "PRUEBA-LOTE", supplierInvoiceDate: "2026-10-01", purchaseEvidenceType: "InternalReceiptVoucher",
      receivedAt: "2026-10-02T10:00", dueDate: "2026-10-31", notes: "Revisar lote", lines: [], currencyCode: "COP",
      exchangeRate: 1, exchangeRateDate: "2026-10-01", exchangeRateSource: "FunctionalCurrency", additionalCostDocuments: costs }));
  }, { businessId, documentId, supplierId, supplierSiteId, costs });
  await page.goto("/dashboard/purchasing/goods-receipts");
  await page.getByRole("button", { name: "Nueva compra" }).click();
  const dialog = page.getByRole("dialog", { name: /Recepción de compra/ });
  await dialog.getByRole("button", { name: /Facturas y otros costos/ }).click();
  await expect(dialog.getByRole("cell", { name: `Transportador ${count}`, exact: true })).toBeVisible();
  await expect.poll(() => previewReads).toBe(1);
  await dialog.locator("textarea").fill("Cambio de observación sin nuevas lecturas");
  await expect(dialog.locator("textarea")).toHaveValue("Cambio de observación sin nuevas lecturas");
  expect(metadataReads).toBe(1);
  expect(previewReads).toBe(1);
  expect(individualReads).toBe(0);
  if (count === 2) {
    await dialog.getByRole("row").filter({ hasText: "FLETE-1" }).getByRole("button", { name: "Ver", exact: true }).click();
    const editing = page.getByRole("dialog", { name: "Editar documento adicional" });
    const number = editing.getByText("Número", { exact: true }).locator("..").getByRole("textbox");
    await number.fill("REFERENCIA-CORREGIDA");
    await expect(number).toHaveValue("REFERENCIA-CORREGIDA");
    expect(previewReads).toBe(1);
    expect(metadataReads).toBe(1);
    failPreview = true;
    await editing.getByText("Valor antes de IVA", { exact: true }).locator("..").getByRole("textbox").fill("2000");
    await expect(editing.getByRole("alert")).toContainText("No fue posible calcular las retenciones");
    await expect(number).toHaveValue("REFERENCIA-CORREGIDA");
    expect(previewReads).toBe(2);
    failPreview = false;
    await editing.getByRole("button", { name: "Reintentar", exact: true }).click();
    await expect(editing.getByRole("alert")).toHaveCount(0);
    await editing.getByRole("button", { name: "Guardar cambios", exact: true }).click();
    await expect(editing).toBeHidden();
    await expect(dialog.getByRole("cell", { name: "REFERENCIA-CORREGIDA", exact: true })).toBeVisible();
    expect(previewReads).toBe(3);
    expect(metadataReads).toBe(1);
    expect(individualReads).toBe(0);
  }
});
