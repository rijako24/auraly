import { expect, test, type Locator, type Page, type Route } from "@playwright/test";

const tenantId = "11111111-1111-1111-1111-111111111111";
const businessId = "22222222-2222-2222-2222-222222222222";
const userId = "33333333-3333-3333-3333-333333333333";
const productId = "44444444-4444-4444-4444-444444444444";
const partyId = "55555555-5555-5555-5555-555555555555";
const taxProfileId = "66666666-6666-6666-6666-666666666666";
const permissions = ["dashboard.read", "products.read", "products.create", "products.update", "parties.read", "parties.update", "users.create"];

test.use({ serviceWorkers: "block" });

const json = (route: Route, body: unknown) => route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });

async function authenticate(page: Page, extraPermissions: string[] = []) {
  await page.context().addCookies([{ name: "auth_token", value: "e2e", url: "http://127.0.0.1:3000", httpOnly: true, sameSite: "Lax" }]);
  await page.addInitScript(({ tenant, business, user, granted }) => {
    localStorage.setItem("selected_tenant_id", tenant);
    localStorage.setItem("selected_business_id", business);
    localStorage.setItem("auth-state", JSON.stringify({ state: { isAuthenticated: true, user: { userId: user, tenantId: tenant, tenantKey: "AURALY", username: "e2e", email: "e2e@auraly.test", firstName: "Prueba", lastName: "E2E", avatarUrl: null, roles: ["Administrator"], permissions: granted } }, version: 0 }));
  }, { tenant: tenantId, business: businessId, user: userId, granted: [...permissions, ...extraPermissions] });
}

async function mockApi(page: Page, granted = permissions) {
  await page.route("**/api/**", route => {
    const url = new URL(route.request().url());
    const path = url.pathname;
    if (path.endsWith("/auth/me")) return json(route, { userId, tenantId, tenantKey: "AURALY", username: "e2e", email: "e2e@auraly.test", firstName: "Prueba", lastName: "E2E", avatarUrl: null, roles: ["Administrator"], permissions: granted });
    if (path.endsWith("/execution-context/tenants")) return json(route, [{ tenantId, name: "Auraly" }]);
    if (path.endsWith("/execution-context/businesses")) return json(route, [{ tenantId, businessId, name: "Auraly" }]);
    if (path.endsWith("/execution-context/access")) return json(route, { tenantId, businessId, roles: ["Administrator"], permissions: granted });
    if (path.endsWith(`/businesses/${businessId}/products`)) return json(route, { items: [{ productId, businessId, productCode: "PRD-001", sku: "REF-ORIGINAL", reference: "REF-ORIGINAL", name: "Producto base", description: "Producto para prueba", unitPrice: 12_000, currency: "COP", manageStock: true, isActive: true }], page: 1, pageSize: 25, totalCount: 1, totalPages: 1 });
    if (path.endsWith(`/businesses/${businessId}/product-categories`)) return json(route, []);
    if (path.endsWith("/commerce/v1/product-brands")) return json(route, []);
    if (path.endsWith("/commerce/v1/product-units")) return json(route, [{ productUnitId: "unit-1", code: "EA", name: "Unidad", symbol: "und", allowsFractionalQuantity: false, decimalPlaces: 0, isActive: true }]);
    if (path.endsWith("/commerce/v1/tax-profiles")) return json(route, [{ taxProfileId, businessId, code: "IVA19", dianTaxCode: "01", name: "IVA 19 %", rate: 19, isActive: true }]);
    if (path.endsWith(`/commerce/v1/products/${productId}/merchandising`)) return json(route, { productId, productCategoryId: null, productBrandId: null, baseUnitCode: "EA", unitGrossWeightKg: 0.75, manageInventory: true, allowsFractionalSale: false, isWeighable: false, scale: null, barcodes: [], link: null, linkedProducts: [], conversionMaximumLossPercent: null });
    if (path.endsWith(`/commerce/v1/products/${productId}/tax-configuration`)) return json(route, { productId, salesTaxProfileId: taxProfileId, purchaseTaxProfileId: taxProfileId, purchaseTaxTreatment: "DeductibleInputVat" });
    if (path.endsWith(`/commerce/v1/products/${productId}/recipe`)) return route.fulfill({ status: 404, json: { detail: "El producto de prueba no tiene receta." } });
    if (path.endsWith(`/commerce/v1/pricing/products/${productId}/context`)) return json(route, { productId, productName: "Producto base", preparedSalePrice: 12_000, publicSalePrice: 12_000, costBasisAmount: 10_000, costBasisOrigin: "Manual", currentMarginPercent: 20, inputMode: "Margin", salesTaxRate: 19, roundingIncrement: 1, roundingMode: "Nearest" });
    if (path.endsWith(`/commerce/v1/products/${productId}`)) return json(route, { productId, businessId, productCode: "PRD-001", reference: "REF-ORIGINAL", name: "Producto base", description: "Producto para prueba", isActive: true, barcodes: [], prices: [{ amount: 12_000, currencyCode: "COP", costBasisAmount: 10_000, targetMarginPercent: 20 }], suppliers: [], salesTaxProfileId: taxProfileId, purchaseTaxProfileId: taxProfileId, purchaseTaxTreatment: "DeductibleInputVat", baseUnitCode: "EA", manageInventory: true, isWeighable: false, unitGrossWeightKg: 0.75 });
    if (path.includes(`/businesses/${businessId}/products/${productId}/images`)) return json(route, []);
    if (path.includes(`/businesses/${businessId}/products/${productId}/aliases`) || path.includes(`/businesses/${businessId}/products/${productId}/search-terms`)) return json(route, []);
    if (path.endsWith("/commerce/v1/parties")) return json(route, { items: [{ partyId, partyType: "NaturalPerson", identificationTypeCode: "CC", identification: "100000001", verificationDigit: null, displayName: "Tercero base", legalName: null, firstName: "Tercero", lastName: "Base", email: "tercero@example.test", phone: "3000000000", roles: ["Seller"], primarySiteName: null, cityName: null, isActive: true, completionStatus: "Complete", rowVersion: "AAAA", customerId: null, supplierId: null, sellerId: "seller-1", carrierId: null, employeeId: null, userId: null, supplierPurchaseEvidencePolicy: null, supplierDefaultPaymentDueDays: null }], page: 1, pageSize: 25, totalCount: 1, totalPages: 1 });
    if (path.endsWith(`/commerce/v1/parties/${partyId}`)) return json(route, { partyId, partyType: "NaturalPerson", identificationCountryId: null, identificationTypeCode: "CC", identification: "100000001", verificationDigit: null, displayName: "Tercero base", legalName: null, firstName: "Tercero", lastName: "Base", email: "tercero@example.test", phone: "3000000000", roles: ["Seller"], primarySite: null, sites: [], customer: null, supplier: null, seller: { sellerId: "seller-1", code: "VEN-1", defaultCommissionPercent: 5, commissionBasis: "SaleAfterTax", commissionTrigger: "Sale", isActive: true }, carrier: null, employee: null, user: null, rowVersion: "AAAA" });
    if (path.endsWith(`/commerce/v1/parties/${partyId}/seller-access`)) return json(route, null);
    if (path.endsWith("/roles")) return json(route, { items: [{ roleId: "role-1", name: "Administrador", description: "Acceso", isActive: true }], page: 1, pageSize: 500, totalCount: 1, totalPages: 1 });
    if (path.endsWith("/commerce/v1/reference-options/party-role")) return json(route,
      [{code:"Customer",label:"Cliente"},{code:"Supplier",label:"Proveedor"},{code:"Seller",label:"Vendedor"},
        {code:"Carrier",label:"Transportador"},{code:"Employee",label:"Empleado"},{code:"User",label:"Usuario"},
        {code:"Waiter",label:"Mesero"}].map((option,index)=>({...option,id:`role-${index}`,description:"Configuración del rol",sortOrder:index})));
    if (path.includes("/commerce/v1/reference-options/")) return json(route, []);
    if (path.endsWith("/commerce/v1/masters/geography/countries")) return json(route, []);
    return json(route, []);
  });
}

type StoredDraft = { key: string; value: Record<string, unknown> };

for (const width of [1440, 1366, 768, 390]) {
  test(`escalas compactas y comparación de publicación a ${width}px`, async ({page}, info) => {
    await page.setViewportSize({ width, height: width === 1366 ? 768 : 850 });
    const grants = ["pricing.segments.manage","pricing.cost-basis.read","pricing.read"];
    await authenticate(page, grants);
    await mockApi(page, [...permissions, ...grants]);
    await page.route(`**/api/commerce/v1/pricing/products/${productId}/context`, route=>json(route,{
      productId,productName:"Producto base",preparedSalePrice:13685,publicSalePrice:27370.01,
      costBasisAmount:10000,costBasisOrigin:"Manual",currentMarginPercent:13.043478,inputMode:"SalePrice",salesTaxRate:19,
      roundingIncrement:1,roundingMode:"Nearest",publicationComparison:{
        published:{price:27370.01,cost:20000,marginPercent:13.0435},pending:{price:13685,cost:10000,marginPercent:13.043478}}
    }));
    await page.route(`**/api/commerce/v1/pricing/segments/products/${productId}/tiers`,route=>json(route,{
      costBasisAmount:20000,rows:[1,5].map(n=>({channelId:"channel-"+n,channelName:"Escala "+n,originalItemId:"tier-"+n,
        originalVersion:"0000000000000001",amount:27370.01,minimumQuantity:n,targetMarginPercent:13.04351,autoUpdatePrice:true}))
    }));
    await page.goto("/dashboard/products");
    await page.getByText("Producto base",{exact:true}).first().click();
    const dialog=page.getByRole("dialog");
    const pricing=dialog.locator("#product-taxes");
    const badge=dialog.getByText("Pendiente de publicar",{exact:true});
    const published=dialog.getByRole("region",{name:"Valores vigentes"});
    const preparedCard=pricing.getByText("Precio de venta preparado",{exact:true}).locator("..");
    await expect(preparedCard.getByText("Pendiente de publicar",{exact:true})).toBeVisible();
    await expect(preparedCard).toContainText(/13\D*685/);
    await expect(published.locator("dt")).toHaveText(["Costo base vigente","Margen vigente","Precio vigente con IVA"]);
    await expect(published.locator("dd")).toHaveText([/20\D*000/, /13,0435/, /27\D*370,01/]);
    const detailsBounds = await dialog.boundingBox();
    for (const content of [pricing, published, dialog.getByRole("button", { name: "Editar información" }),
      dialog.getByRole("button", { name: "Desactivar" }), dialog.getByRole("button", { name: "Cerrar", exact: true })]) {
      const bounds = await content.boundingBox();
      expect(bounds!.x).toBeGreaterThanOrEqual(detailsBounds!.x - 1);
      expect(bounds!.x + bounds!.width).toBeLessThanOrEqual(detailsBounds!.x + detailsBounds!.width + 1);
    }
    if (width === 390) await dialog.screenshot({ path: info.outputPath("producto-ver-movil.png") });
    await expect(pricing.getByRole("table")).toHaveCount(0);
    await pricing.screenshot({path:info.outputPath("precio-ver.png")});
    await expect(dialog.getByRole("region",{name:"Canales de precio por cantidad"}).getByRole("row")).toHaveCount(3);
    await dialog.getByRole("button",{name:"Editar información"}).click();
    const prepared=dialog.getByRole("textbox",{name:/Precio de venta con IVA/});
    await expect(prepared).toHaveValue(/13\D*685/);
    expect((await prepared.boundingBox())!.width).toBeGreaterThanOrEqual(110);
    await expect(badge).toBeVisible();
    await expect(published).toContainText(/27\D*370,01/);
    const preparedId=await prepared.getAttribute("id");
    expect(await badge.evaluate((element,inputId)=>!!(element.compareDocumentPosition(document.getElementById(inputId)!) & Node.DOCUMENT_POSITION_FOLLOWING),preparedId ?? "")).toBe(true);
    await prepared.locator("xpath=ancestor::section[1]/..").screenshot({path:info.outputPath("precio-editar.png")});
    if (width === 390) await published.screenshot({path:info.outputPath("precio-vigente-movil.png")});
    await prepared.fill("14000");
    await expect(dialog.getByText("Preparado · sin guardar",{exact:true})).toBeVisible();
    await expect(published).toContainText(/27\D*370,01/);
    const grid=dialog.getByRole("region",{name:"Editar escalas por cantidad"});
    const combos=grid.getByRole("combobox",{name:"Canal de precios por cantidad"});
    await expect(combos).toHaveCount(2);
    await expect(combos.first()).toBeEnabled();
    const quantity=grid.getByLabel("Desde",{exact:true}).first();
    if(width>=768) {
      const a=await combos.first().boundingBox(), b=await quantity.boundingBox();
      expect(Math.abs(a!.y-b!.y)).toBeLessThan(6);
    }
    expect(await grid.evaluate(node=>node.scrollWidth-node.clientWidth)).toBeLessThanOrEqual(1);
    const price=grid.getByRole("textbox",{name:"Precio con IVA"}).first();
    const margin=grid.getByRole("textbox",{name:"Margen %"}).first();
    await price.fill("26000");
    await margin.fill("0");
    await expect(price).toHaveValue(/23\D*800/);
    await margin.fill("");
    await expect(margin).toHaveValue("");
    await expect(price).toHaveValue(/23\D*800/);
    await margin.blur();
    await expect(margin).toHaveValue("0");
    await grid.screenshot({path:info.outputPath("escalas.png")});
    await grid.getByRole("button",{name:"Retirar escala de Escala 1"}).click();
    await expect(combos).toHaveCount(1);
  });
}
const pixel = {
  name: "producto-local.png",
  mimeType: "image/png",
  buffer: Buffer.from("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=", "base64"),
};

async function catalogDrafts(page: Page) {
  return page.evaluate(async () => {
    const database = await new Promise<IDBDatabase>((resolve, reject) => {
      const request = indexedDB.open("auraly-catalog-work", 1);
      request.onupgradeneeded = () => request.result.createObjectStore("catalog-drafts", { keyPath: "key" });
      request.onsuccess = () => resolve(request.result);
      request.onerror = () => reject(request.error);
    });
    const drafts = await new Promise<StoredDraft[]>((resolve, reject) => {
      const request = database.transaction("catalog-drafts", "readonly").objectStore("catalog-drafts").getAll();
      request.onsuccess = () => resolve(request.result as StoredDraft[]);
      request.onerror = () => reject(request.error);
    });
    database.close();
    return drafts;
  });
}

async function waitForDraft(page: Page, prefix: string) {
  await expect.poll(async () => (await catalogDrafts(page)).some(item => item.key.startsWith(prefix))).toBe(true);
  return (await catalogDrafts(page)).find(item => item.key.startsWith(prefix))!;
}

async function expectDraftRemoved(page: Page, prefix: string) {
  await expect.poll(async () => (await catalogDrafts(page)).some(item => item.key.startsWith(prefix))).toBe(false);
}

function field(scope: Locator, label: string) {
  return scope.getByText(label, { exact: true }).locator("..");
}

test("producto recupera creación y edición; cancelar elimina el borrador", async ({ page }) => {
  test.setTimeout(150_000);
  await mockApi(page);
  await authenticate(page);
  await page.goto("/dashboard/products");

  await page.getByRole("button", { name: "Nuevo producto" }).click();
  let dialog = page.getByRole("dialog", { name: "Crear producto" });
  await dialog.getByPlaceholder("Nombre claro para venta y búsqueda").fill("Producto recuperable local");
  await dialog.getByPlaceholder("Referencia del fabricante").fill("LOCAL-CREATE-01");
  await dialog.getByLabel("Peso del producto en kilogramos").fill("1.275");
  await dialog.locator('input[type="file"]').setInputFiles(pixel);
  const created = await waitForDraft(page, "product-create:");
  expect(JSON.stringify(created.value)).not.toContain("createdAt");

  await dialog.getByRole("button", { name: "Cerrar ventana", exact: true }).click();
  await expect(dialog).toBeHidden();
  await page.getByRole("button", { name: "Nuevo producto" }).click();
  dialog = page.getByRole("dialog", { name: "Crear producto" });
  await expect(dialog.getByPlaceholder("Nombre claro para venta y búsqueda")).toHaveValue("Producto recuperable local");
  await expect(dialog.getByLabel("Peso del producto en kilogramos")).toHaveValue("1.275");

  await page.reload();
  await page.getByRole("button", { name: "Nuevo producto" }).click();
  dialog = page.getByRole("dialog", { name: "Crear producto" });
  await expect(dialog.getByPlaceholder("Nombre claro para venta y búsqueda")).toHaveValue("Producto recuperable local");
  await expect(dialog.getByPlaceholder("Referencia del fabricante")).toHaveValue("LOCAL-CREATE-01");
  await expect(dialog.getByLabel("Peso del producto en kilogramos")).toHaveValue("1.275");
  await expect(dialog.locator('img[alt="producto-local.png"]').first()).toBeVisible();
  await dialog.getByRole("button", { name: "Cancelar" }).click();
  await expectDraftRemoved(page, "product-create:");

  const firstEdit = page.getByRole("button", { name: "Editar" }).first();
  await expect(firstEdit).toBeVisible({ timeout: 20_000 });
  await firstEdit.click();
  dialog = page.getByRole("dialog");
  const reference = dialog.locator("#product-reference");
  const originalReference = await reference.inputValue();
  await reference.fill("LOCAL-EDIT-01");
  await dialog.locator('input[type="file"]').setInputFiles(pixel);
  await waitForDraft(page, "product-edit:");

  await dialog.getByRole("button", { name: "Cerrar ventana", exact: true }).click();
  await page.getByRole("button", { name: "Editar" }).first().click();
  dialog = page.getByRole("dialog");
  await expect(dialog.locator("#product-reference")).toHaveValue("LOCAL-EDIT-01");

  await page.reload();
  await page.getByRole("button", { name: "Editar" }).first().click();
  dialog = page.getByRole("dialog");
  await expect(dialog.locator("#product-reference")).toHaveValue("LOCAL-EDIT-01");
  await expect(dialog.locator('img[alt="producto-local.png"]').first()).toBeVisible();
  await dialog.getByRole("button", { name: "Cancelar" }).click();
  await expectDraftRemoved(page, "product-edit:");
  await page.getByRole("button", { name: "Editar" }).first().click();
  await expect(page.getByRole("dialog").locator("#product-reference")).toHaveValue(originalReference);
  await page.getByRole("dialog").getByRole("button", { name: "Cancelar" }).click();
});

test("la X de Productos conserva el último cambio y permite reabrir sin bloquear la página", async ({ page }) => {
  await mockApi(page);
  await authenticate(page);
  await page.addInitScript(() => {
    const originalPut = IDBObjectStore.prototype.put;
    const counter = window as typeof window & { catalogDraftWrites: number };
    counter.catalogDraftWrites = 0;
    IDBObjectStore.prototype.put = function (...args) {
      if (this.name === "catalog-drafts") counter.catalogDraftWrites++;
      return originalPut.apply(this, args);
    };
  });
  await page.goto("/dashboard/products");

  for (let index = 0; index < 3; index++) {
    await page.getByRole("button", { name: "Nuevo producto" }).click();
    const createDialog = page.getByRole("dialog", { name: "Crear producto" });
    if (index === 0) {
      const writesBefore = await page.evaluate(() => (window as typeof window & { catalogDraftWrites: number }).catalogDraftWrites);
      await createDialog.getByPlaceholder("Nombre claro para venta y búsqueda").pressSequentially("Producto rápido 0", { delay: 1 });
      await createDialog.getByRole("button", { name: "Cerrar ventana", exact: true }).click();
      await expect(createDialog).toBeHidden();
      const writesAfter = await page.evaluate(() => (window as typeof window & { catalogDraftWrites: number }).catalogDraftWrites);
      expect(writesAfter - writesBefore).toBeLessThanOrEqual(3);
      continue;
    }
    await createDialog.getByPlaceholder("Nombre claro para venta y búsqueda").fill(`Producto rápido ${index}`);
    await createDialog.getByRole("button", { name: "Cerrar ventana", exact: true }).click();
    await expect(createDialog).toBeHidden();
  }
  await page.getByRole("button", { name: "Nuevo producto" }).click();
  await expect(page.getByRole("dialog", { name: "Crear producto" }).getByPlaceholder("Nombre claro para venta y búsqueda")).toHaveValue("Producto rápido 2");
  await page.getByRole("dialog", { name: "Crear producto" }).getByRole("button", { name: "Cancelar" }).click();

  for (let index = 0; index < 3; index++) {
    await page.getByRole("button", { name: "Editar" }).first().click();
    const editDialog = page.getByRole("dialog");
    await editDialog.locator("#product-reference").fill(`CAMBIO-RAPIDO-${index}`);
    await editDialog.getByRole("button", { name: "Cerrar ventana", exact: true }).click();
    await expect(editDialog).toBeHidden();
  }
  await page.getByRole("button", { name: "Editar" }).first().click();
  await expect(page.getByRole("dialog").locator("#product-reference")).toHaveValue("CAMBIO-RAPIDO-2");
  await page.getByRole("dialog").getByRole("button", { name: "Cancelar" }).click();
  await expectDraftRemoved(page, "product-edit:");
});

test("tercero recupera creación y edición sin persistir claves", async ({ page }) => {
  test.setTimeout(150_000);
  await mockApi(page);
  await authenticate(page);
  await page.goto("/dashboard/parties");

  await page.getByRole("button", { name: "Nuevo tercero" }).click();
  let dialog = page.getByRole("dialog");
  await dialog.getByRole("button", { name: /^Usuario/ }).click();
  await field(dialog, "Nombre visible").locator("input").fill("Usuario recuperable local");
  await field(dialog, "Contraseña de acceso y modo sin conexión POS").locator("input").fill("ClaveTemporal123!");
  const created = await waitForDraft(page, "party-create:");
  const serialized = JSON.stringify(created.value);
  expect(serialized).not.toContain("ClaveTemporal123!");
  expect(serialized).not.toContain("createdAt");

  await dialog.getByRole("button", { name: "Cerrar ventana", exact: true }).click();
  await page.getByRole("button", { name: "Nuevo tercero" }).click();
  dialog = page.getByRole("dialog");
  await expect(field(dialog, "Nombre visible").locator("input")).toHaveValue("Usuario recuperable local");

  await page.reload();
  await page.getByRole("button", { name: "Nuevo tercero" }).click();
  dialog = page.getByRole("dialog");
  await expect(field(dialog, "Nombre visible").locator("input")).toHaveValue("Usuario recuperable local");
  await expect(field(dialog, "Contraseña de acceso y modo sin conexión POS").locator("input")).toHaveValue("");
  await dialog.getByRole("button", { name: "Cancelar" }).click();
  await expectDraftRemoved(page, "party-create:");

  const firstEdit = page.getByRole("button", { name: "Editar" }).first();
  await expect(firstEdit).toBeVisible({ timeout: 20_000 });
  await firstEdit.click();
  dialog = page.getByRole("dialog");
  const name = field(dialog, "Nombre visible").locator("input");
  const originalName = await name.inputValue();
  await name.fill("Tercero recuperado desde IndexedDB");
  await waitForDraft(page, "party-edit:");

  await dialog.getByRole("button", { name: "Cerrar ventana", exact: true }).click();
  await page.getByRole("button", { name: "Editar" }).first().click();
  dialog = page.getByRole("dialog");
  await expect(field(dialog, "Nombre visible").locator("input")).toHaveValue("Tercero recuperado desde IndexedDB");

  await page.reload();
  await page.getByRole("button", { name: "Editar" }).first().click();
  dialog = page.getByRole("dialog");
  await expect(field(dialog, "Nombre visible").locator("input")).toHaveValue("Tercero recuperado desde IndexedDB");
  await dialog.getByRole("button", { name: "Cancelar" }).click();
  await expectDraftRemoved(page, "party-edit:");
  await dialog.getByRole("button", { name: "Cerrar", exact: true }).click();
  await page.getByRole("button", { name: "Editar" }).first().click();
  await expect(field(page.getByRole("dialog"), "Nombre visible").locator("input")).toHaveValue(originalName);
  await page.getByRole("dialog").getByRole("button", { name: "Cancelar" }).click();
});

for (const inputMode of ["Margin", "SalePrice"] as const) {
  test(`guardar un producto conserva el modo ${inputMode} y envía una preparación coherente`, async ({page}) => {
    const grants = ["pricing.segments.manage","pricing.cost-basis.read","pricing.read"];
    await mockApi(page, [...permissions, ...grants]);
    await authenticate(page, grants);
    const detail = {productId,businessId,productCode:"PRD-001",reference:"REF-ORIGINAL",name:"Producto base",
      description:"Producto para prueba",isActive:true,isIngredient:false,isGenericProduct:false,barcodes:[],
      prices:[{amount:12000,currencyCode:"COP",costBasisAmount:10000,targetMarginPercent:20}],
      suppliers:[{supplierId:partyId,identification:"900000001",name:"Proveedor de prueba",supplierProductCode:null,
        baseUnitCost:10000,isPrimary:true,purchasePresentationName:"Unidad",unitsPerPresentation:1}],
      salesTaxProfileId:taxProfileId,purchaseTaxProfileId:taxProfileId,purchaseTaxTreatment:"DeductibleInputVat",
      baseUnitCode:"EA",manageInventory:true,isWeighable:false,unitGrossWeightKg:0.75};
    let writes=0;
    let saved: {
      prices:Array<{amount:number;preparedAmount:number;costBasisAmount:number;targetMarginPercent:number;inputMode:string}>;
      channelChanges?: {rows: Array<{channelId:string; targetMarginPercent:number; inputMode:string}>};
    }|undefined;
    await page.route(`**/api/commerce/v1/products/${productId}`,async route=>{
      if(route.request().method()==="PUT"){
        writes++;
        saved=route.request().postDataJSON();
        return json(route,detail);
      }
      return json(route,detail);
    });
    await page.route(`**/api/commerce/v1/pricing/products/${productId}/context`,route=>json(route,{
      productId,productName:"Producto base",preparedSalePrice:12000,publicSalePrice:12000,costBasisAmount:10000,
      costBasisOrigin:"Manual",currentMarginPercent:20,inputMode,salesTaxRate:19,roundingIncrement:1,roundingMode:"Nearest",isCostLinked:false,
    }));
    await page.route(`**/api/commerce/v1/pricing/segments/products/${productId}/tiers`,route=>json(route,{
      costBasisAmount:20000,rows:[{channelId:"channel-existing",channelName:"Escala vigente",originalItemId:"tier-existing",
        originalVersion:"0000000000000001",amount:27370.01,minimumQuantity:1,targetMarginPercent:13.04351,autoUpdatePrice:false}]
    }));
    await page.goto("/dashboard/products");
    await page.getByRole("button",{name:"Editar",exact:true}).first().click();
    const dialog=page.getByRole("dialog");
    await expect.poll(async () => (await dialog.getByRole("textbox",{name:"Costo base *",exact:true}).inputValue()).replace(/\D/g,"" )).toBe("10000");
    await expect(dialog.getByText("Proveedor de prueba",{exact:true}).first()).toBeVisible();
    await expect(dialog.getByText("Precio publicado",{exact:true})).toBeVisible();
    await expect(dialog.getByRole("textbox",{name:/Precio de venta con IVA/})).toHaveValue(/12\D*000/);
    await expect(dialog.getByRole("region",{name:"Valores vigentes"})).toHaveCount(0);
    const tiers=dialog.getByRole("region",{name:"Editar escalas por cantidad"});
    const channelPrice=tiers.getByRole("textbox",{name:"Precio con IVA"});
    const channelMargin=tiers.getByRole("textbox",{name:"Margen %"});
    await channelPrice.fill("26000");
    await channelMargin.fill("0");
    await channelMargin.fill("");
    await expect(channelPrice).toHaveValue(/23\D*800/);
    await dialog.locator("#product-name").fill(`Producto con modo ${inputMode}`);
    await dialog.getByRole("button",{name:"Guardar producto",exact:true}).click();
    await expect.poll(()=>saved?.prices[0]?.inputMode).toBe(inputMode);
    expect(saved!.prices[0].costBasisAmount).toBe(10000);
    expect(saved!.prices[0].amount).toBe(12000);
    expect(saved!.prices[0].preparedAmount).toBe(inputMode==="Margin"?14875:12000);
    expect(saved!.prices[0].targetMarginPercent).toBe(inputMode==="Margin"?20:0.8333);
    expect(saved!.channelChanges?.rows).toMatchObject([{channelId:"channel-existing",targetMarginPercent:0,inputMode:"Margin"}]);
    expect(writes).toBe(1);
  });
}
