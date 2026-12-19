import { expect, test } from "@playwright/test";

const tenantId = "11111111-1111-1111-1111-111111111111";
const businessId = "22222222-2222-2222-2222-222222222222";
const supplierId = "33333333-3333-3333-3333-333333333333";
const warehouseId = "44444444-4444-4444-4444-444444444444";
const orderId = "55555555-5555-5555-5555-555555555555";
const productId = "66666666-6666-6666-6666-666666666666";
const lineId = "77777777-7777-7777-7777-777777777777";
const siteId = "88888888-8888-8888-8888-888888888888";
const supplierName = "Proveedor de la orden";
const permissions = ["dashboard.read", "purchasing.goods-receipts.read", "purchasing.goods-receipts.create",
  "purchasing.goods-receipts.confirm", "purchasing.purchase-orders.read", "catalog.costs.manage"];
const user = { tenantId, userId: "99999999-9999-9999-9999-999999999999", username: "compras", roles: ["Administrator"], permissions };
const pageOf = (items: unknown[]) => ({ items, page: 1, pageSize: 10, totalCount: items.length, totalPages: 1 });

test.use({ serviceWorkers: "block" });

for (const multipleSites of [false, true]) {
  test(`recuperar compra con ${multipleSites ? "dos sedes comerciales" : "una sede comercial"} sin volver a escoger proveedor`, async ({ page, baseURL }) => {
    await page.context().addCookies([{ name: "auth_token", value: "e2e", url: baseURL!, httpOnly: true }]);
    await page.addInitScript(({ businessId, user }) => {
      localStorage.setItem("selected_tenant_id", user.tenantId);
      localStorage.setItem("selected_business_id", businessId);
      localStorage.setItem("auth-state", JSON.stringify({ state: { isAuthenticated: true, user }, version: 0 }));
    }, { businessId, user });
    const order = { purchaseOrderId: orderId, documentNumber: "OCP01-00000001", supplierId, supplierName,
      warehouseId, costCenterId: businessId, status: "Open", fulfillmentPercent: 0, currencyCode: "COP", notes: null };
    const presentationName = multipleSites ? "Caja" : "Kilogramo";
    const unitsPerPresentation = multipleSites ? 5 : 1;
    const site = { partySiteId: siteId, partyId: supplierId, roleId: supplierId, displayName: supplierName,
      identification: "900100000", siteName: "Principal", isPrimary: multipleSites,
      supplierPurchaseEvidencePolicy: multipleSites ? "SupplierElectronicInvoice" : "InternalReceiptVoucher", supplierDefaultPaymentDueDays: 15 };
    let receivedOrder = 0;
    let scopedSiteQueries = 0;
    let linkedDraftSaves = 0;
    await page.route("**/api/**", async route => {
      const url = new URL(route.request().url());
      const path = url.pathname;
      let json: unknown = [];
      if (path.endsWith("/auth/me")) json = user;
      else if (path.endsWith("/execution-context/tenants")) json = [{ tenantId, name: "Prueba" }];
      else if (path.endsWith("/execution-context/businesses")) json = [{ tenantId, businessId, name: "Prueba", timeZone: "America/Bogota" }];
      else if (path.endsWith("/execution-context/access")) json = { tenantId, businessId, roles: user.roles, permissions };
      else if (path.endsWith("/accounting/cost-centers")) json = {
        ...pageOf([{ costCenterId: businessId, code: "01", name: "Principal", isActive: true }]), pageSize: 1,
      };
      else if (path.endsWith("/purchase-orders")) json = pageOf(url.searchParams.get("status") === "Open" ? [order] : []);
      else if (path.endsWith("/receipt-source")) {
        receivedOrder++;
        json = { ...order, amendmentNumber: 2, lines: [{ lineId, productId, productCode: "P01", description: "Aceite de coco",
          remainingQuantity: 2.75, orderedQuantity: 2.75, baseUnitCode: "KG", unitsPerPresentation, presentationName,
          unitCost: 4000, taxCode: "IVA19", taxRate: 19, taxTreatment: multipleSites ? "DeductibleInputVat" : "CapitalizedCost" }] };
      } else if (path.endsWith("/portfolio/parties/site-options")) {
        const sites = multipleSites ? [site, { ...site, siteName: "Norte", isPrimary: false, partySiteId: businessId }] : [site];
        if (url.searchParams.has("roleId")) {
          expect(url.searchParams.get("roleId")).toBe(supplierId);
          expect(url.searchParams.get("pageSize")).toBe("1");
          scopedSiteQueries++;
          json = { ...pageOf(sites.slice(0, 1)), pageSize: 1, totalCount: sites.length, totalPages: sites.length };
        } else json = pageOf(sites);
      } else if (path.endsWith("/goods-receipts/confirm")) {
        throw new Error("Una recepción incompleta no debe enviarse a confirmar.");
      } else if (path.endsWith("/goods-receipts/supplier-products")) {
        throw new Error("La recepción vinculada no debe asociar productos.");
      } else if (path.endsWith("/goods-receipts/products")) {
        throw new Error("La orden recuperada debe incluir la unidad sin buscar el producto de nuevo.");
      } else if (path.endsWith("/goods-receipts/withholding-preview")) {
        json = { lines: [], adjustments: [], withholdingTotal: 0, netAmount: 11000 };
      } else if (path.includes("/goods-receipts/drafts/") && route.request().method() === "PUT") {
        const draft = route.request().postDataJSON();
        expect(draft).toMatchObject({ purchaseOrderId: orderId, purchaseOrderAmendment: 2 });
        if (++linkedDraftSaves === 1) {
          expect(draft).toMatchObject({ supplierId, warehouseId, concurrencyToken: null,
            lines: [{ productId, quantity: 2.75, purchaseOrderLineId: lineId }] });
          return route.fulfill({ json: { draftId: draft.draftId, concurrencyToken: "AQIDBA==" } });
        }
        expect(draft.concurrencyToken).toBe("AQIDBA==");
        expect(draft).toMatchObject({ supplierId, warehouseId, partySiteId: siteId, purchaseOrderId: orderId,
          purchaseEvidenceType: site.supplierPurchaseEvidencePolicy, lines: [{ productId, quantity: 2.75, purchaseOrderLineId: lineId,
            ...(multipleSites ? { unitCost: 0, taxCode: "IVA19", taxRate: 19, supplierTaxAmount: 1900 }
              : { unitCost: 4000, taxCode: "IVA5", taxRate: 5, supplierTaxAmount: 540 }),
            taxTreatment: multipleSites ? "DeductibleInputVat" : "CapitalizedCost" }] });
        expect(draft.lines).toHaveLength(1);
        json = { draftId: draft.draftId, concurrencyToken: "AQIDBA==" };
      } else if (path.endsWith("/goods-receipts/options")) json = {
        warehouses: [{ warehouseId, name: "Bodega principal", code: "PPL" }], suppliers: [],
        purchaseEvidenceTypes: [{ code: "SupplierElectronicInvoice", label: "Factura electrónica del proveedor" }, { code: "InternalReceiptVoucher", label: "Comprobante interno" }], withholdingConcepts: [], withholdingJurisdictions: [],
        purchaseCostEvidenceTypes: [], purchaseCostKinds: [], purchaseCostTreatments: [], purchaseCostAllocationMethods: [],
        purchaseTaxRates: [], purchaseTaxTreatments: [], purchaseCurrencies: [], exchangeRateSources: [], purchaseCostAssociationModes: [],
        purchaseTaxProfiles: [{ code: "IVA19", name: "IVA general", rate: 19 }, { code: "IVA5", name: "IVA reducido", rate: 5 }],
      };
      else if (path.endsWith("/goods-receipts")) json = pageOf([]);
      await route.fulfill({ json });
    });
    await page.goto("/dashboard/purchasing/goods-receipts");
    await page.getByRole("button", { name: "Nueva compra" }).click();
    const dialog = page.getByRole("dialog", { name: "Recepción de compra" });
    const warehouse = dialog.getByText("Bodega", { exact: true }).locator("..").getByRole("combobox");
    const validation = dialog.getByRole("alert").filter({ hasText: "Agrega al menos un producto." });
    if (!multipleSites) {
      await dialog.getByRole("button", { name: "Confirmar entrada" }).click();
      await expect(validation.locator("li")).toHaveText([
        "Selecciona el proveedor.", "Selecciona la bodega.", "Selecciona el tipo de soporte.", "Agrega al menos un producto.",
      ]);
      await warehouse.click();
      await page.getByRole("option", { name: /Bodega principal/ }).click();
      await expect(validation).not.toContainText("Selecciona la bodega.");
      await dialog.getByRole("combobox", { name: "Seleccionar proveedor y sede" }).click();
      await page.getByRole("option", { name: /Proveedor de la orden/ }).click();
      await expect(validation).toHaveText("Agrega al menos un producto.");
      await expect(validation.locator("li")).toHaveCount(0);
    }
    await dialog.getByText("Sin orden de compra", { exact: true }).click();
    await page.getByRole("option", { name: /OCP01-00000001/ }).click();
    const supplier = dialog.getByRole("textbox", { name: "Proveedor de la orden" });
    await expect(supplier).toHaveValue(supplierName);
    expect(linkedDraftSaves).toBe(1);
    await expect(supplier).toHaveAttribute("readonly", "");
    await expect(dialog.getByRole("combobox", { name: "Seleccionar proveedor y sede" })).toHaveCount(0);
    await expect(warehouse).toContainText("Bodega principal");
    await expect(warehouse).toBeDisabled();
    await expect(dialog.getByText(/Para recibir otros productos/)).toBeVisible();
    await expect(dialog.getByRole("button", { name: "Buscar en todo el catálogo" })).toHaveCount(0);
    const line = dialog.getByRole("row", { name: /Aceite de coco/ });
    await expect(dialog.getByRole("button", { name: /Asociar/ })).toHaveCount(0);
    await expect(line.getByRole("textbox", { name: `Cantidad en ${presentationName}` })).toHaveValue(multipleSites ? "0.55" : "2.75");
    if (multipleSites) {
      const presentation = line.getByRole("combobox").filter({ hasText: "Caja" });
      await expect(presentation).toHaveText("Caja · 5 KG");
      await presentation.click();
      await expect(page.getByRole("option", { name: "KG", exact: true })).toBeVisible();
      await expect(page.getByRole("option", { name: "Caja · 5 KG", exact: true })).toBeVisible();
      await page.keyboard.press("Escape");
    } else {
      await expect(line.getByText("KG", { exact: true })).toBeVisible();
    }
    await expect(dialog.getByRole("combobox", { name: "Tipo de soporte" })).toContainText(multipleSites ? "Factura electrónica" : "Comprobante interno");
    await expect(line.getByText(multipleSites ? "IVA descontable" : "Mayor valor del costo", { exact: true })).toBeVisible();
    const tax = line.getByRole("combobox", { name: "IVA de compra de Aceite de coco" });
    await expect(tax).toHaveText("19 %");
    const taxAmount = line.getByRole("textbox", { name: "Valor de IVA de Aceite de coco" });
    await expect(taxAmount).toHaveValue(/2[ .]?090/);
    if (multipleSites) {
      const unitCost = line.getByRole("textbox", { name: "Costo unitario de Aceite de coco" });
      await unitCost.fill("");
      await unitCost.blur();
      await taxAmount.fill("1900");
      await taxAmount.blur();
      const evidence = dialog.getByRole("combobox", { name: "Tipo de soporte" });
      await evidence.click();
      await page.getByRole("option", { name: "Comprobante interno" }).click();
      await expect(line.getByText("IVA descontable", { exact: true })).toBeVisible();
      await expect(taxAmount).toHaveValue(/1[ .]?900/);
      await evidence.click();
      await page.getByRole("option", { name: /Factura electrónica/ }).click();
      await expect(line.getByRole("cell", { name: /\$\s*1\.900\s*COP/ })).toBeVisible();
    } else {
      await tax.click();
      await page.getByRole("option", { name: "IVA reducido · 5 %" }).click();
      await expect(tax).toHaveText("5 %");
      await expect(taxAmount).toHaveValue(/550/);
      await expect(line.getByText(/\$\s*11\.550/, { exact: false })).toBeVisible();
      await taxAmount.fill("540");
      await taxAmount.blur();
      await expect(line.getByText(/\$\s*11\.540/)).toBeVisible();
    }
    await expect(validation).toHaveCount(0);
    await dialog.getByRole("button", { name: "Guardar borrador" }).click();
    await expect(dialog).toBeHidden();
    expect(receivedOrder).toBe(1);
    expect(scopedSiteQueries).toBe(1);
  });
}
