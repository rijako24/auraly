import { expect, test } from "@playwright/test";
import { financialVoucherScenario, installFinancialVoucherContext } from "./support/financial-voucher";

for (const width of [390, 1366]) {
  test("Maestros conserva el padre y unifica motivos por operación a " + width, async ({page, baseURL}) => {
    const context = financialVoucherScenario();
    context.user.permissions.push("products.update", "products.read", "inventory.reasons.manage");
    await installFinancialVoucherContext(page, baseURL!, context);
    await page.setViewportSize({width, height: 800});
    let reads = 0, writes = 0, cashReads = 0, accountReads = 0;
    const savedOperations: string[] = [];
    const categories = [{productCategoryId:"area", name:"ASEO", parentProductCategoryId:null, isActive:true, depth:0, path:"ASEO"}];
    await page.route("**/api/**", async route => {
      const request = route.request(), url = new URL(request.url()), path = url.pathname;
      if (path.endsWith("/product-categories")) {
        if (request.method() === "GET") { reads++; return route.fulfill({json:categories}); }
        const body = request.postDataJSON();
        expect(body.parentProductCategoryId).toBe("area");
        writes++;
        if (writes > 1) return route.fulfill({status:400,json:{errors:{Name:["Nombre repetido"]}}});
        return route.fulfill({status:201,json:{...body, productCategoryId:"line", depth:1, path:"ASEO > " + body.name}});
      }
      if (path.endsWith("/reference-options/inventory-operation-type"))
        return route.fulfill({json:[
          {code:"StockCount", label:"Inventarios"}, {code:"InventoryAdjustment", label:"Movimientos de mercancía"},
          {code:"WarehouseTransfer", label:"Traslados"}, {code:"ProductConversion", label:"Conversiones"},
          {code:"Damage", label:"Averías"}, {code:"Production", label:"Producción"},
        ]});
      if (path.endsWith("/reference-options/business-reason-operation"))
        return route.fulfill({json:[{code:"CashIn", label:"Entrada de dinero"},{code:"CashOut",label:"Salida de dinero"}]});
      if (path.endsWith("/category-definitions")) return route.fulfill({json:[
        {category:"InventoryDifferences",displayName:"Diferencias de inventario",accountCode:"519501",accountName:"Diferencias"},
      ]});
      if (path.endsWith("/account-options")) {
        accountReads++;
        return route.fulfill({json:{
          items:[{accountId:"puc",code:"519595",name:"Gastos varios"}],page:1,pageSize:10,totalCount:1,totalPages:1,
        }});
      }
      if (path.endsWith("/inventory/reasons")) {
        if (request.method() === "POST") {
          const body = request.postDataJSON();
          expect(body).not.toHaveProperty("counterpartAccountingCategory");
          expect(body).not.toHaveProperty("counterpartAccountId");
          expect(body).not.toHaveProperty("defaultCostCenterId");
          savedOperations.push(body.operationType);
          return route.fulfill({json:{...body,inventoryReasonId:"new"}});
        }
        expect(url.searchParams.get("operationType")).toBe("StockCount");
        return route.fulfill({json:[{name:"Conteo físico",isActive:true,inventoryReasonId:"1",operationType:"StockCount"}]});
      }
      if (path.includes("/work-sessions/cash-reasons")) cashReads++;
      return route.fallback();
    });
    await page.goto("/dashboard/settings/masters");
    const button = (name: string) => page.getByRole("button", {name, exact:true});
    await page.locator("nav button").filter({hasText:"Productos"}).click();
    for (let i=0;i<2;i++) {
      await button("Crear línea en ASEO").click();
      await page.getByLabel("Nombre", {exact:true}).fill("ASEO HOGAR");
      await button("Guardar").click();
      if (i === 0) {
        await expect(page.getByRole("dialog")).toHaveCount(0);
        await button("Expandir todo").click();
        await expect(button("Editar ASEO HOGAR")).toBeVisible();
      } else {
        await expect(page.getByText("Nombre repetido")).toBeVisible();
        await button("Cancelar").click();
      }
    }
    expect([reads,writes]).toEqual([1,2]);
    await page.locator("nav button").filter({hasText:"Motivos"}).click();
    await expect(page.getByText("Conteo físico",{exact:true})).toBeVisible();
    await expect(page.getByText("Centro de costo por defecto")).toHaveCount(0);
    await page.getByLabel("Nombre visible").fill("Ajuste local");
    const operation = page.getByRole("combobox", {name:"Operación", exact:true});
    await expect(operation).toHaveCount(1);
    await expect(page.getByRole("tab", {name:/^(Caja|Inventario)$/})).toHaveCount(0);
    await expect(page.locator("main").getByRole("button", {name:/^(Caja|Inventario)$/})).toHaveCount(0);
    const inventoryAccount = page.getByText(/Cuenta de contrapartida del PUC|Sin cuenta habilitada|519501/);
    await expect(inventoryAccount).toHaveCount(0);
    await expect(page.getByText("Nombre repetido", {exact:true})).toBeHidden({timeout:10000});
    await page.screenshot({path:test.info().outputPath("inventario.png"),fullPage:true,animations:"disabled"});
    await button("Crear motivo").click();
    const savedReason = page.getByRole("button", {name:/Ajuste local/});
    await savedReason.click();
    await expect(inventoryAccount).toHaveCount(0);
    expect(accountReads).toBe(0);
    expect(cashReads).toBe(0);
    await button("Cancelar").click();
    await expect(page.getByText("Motivo creado", {exact:true})).toBeHidden({timeout:10000});
    await operation.click();
    for (const name of ["Inventarios", "Movimientos de mercancía", "Traslados"])
      await expect(page.getByRole("option", {name, exact:true})).toBeVisible();
    await expect(page.getByRole("option",{name:/Entrada de dinero|Salida de dinero/})).toHaveCount(0);
    await expect(page.getByRole("combobox",{name:/Categoría contable/})).toHaveCount(0);
    expect(cashReads).toBe(0);
    expect(savedOperations).toEqual(["StockCount"]);
  });
}

test("sin permiso de caja el selector de motivos no ofrece ni consulta operaciones de caja", async ({page,baseURL}) => {
  const context = financialVoucherScenario();
  context.user.permissions.push("inventory.reasons.manage");
  await installFinancialVoucherContext(page,baseURL!,context);
  let cashReads = 0;
  await page.route("**/api/**", async route => {
    const path = new URL(route.request().url()).pathname;
    if (path.endsWith("/reference-options/inventory-operation-type"))
      return route.fulfill({json:[{code:"StockCount",label:"Inventarios"}]});
    if (path.endsWith("/reference-options/business-reason-operation"))
      return route.fulfill({json:[{code:"CashIn",label:"Entrada de dinero"},{code:"CashOut",label:"Salida de dinero"}]});
    if (path.endsWith("/work-sessions/cash-reasons")) cashReads++;
    return route.fallback();
  });
  await page.goto("/dashboard/settings/masters");
  await page.locator("nav button").filter({hasText:"Motivos"}).click();
  await page.getByRole("combobox",{name:"Operación",exact:true}).click();
  await expect(page.getByRole("option",{name:"Inventarios"})).toBeVisible();
  await expect(page.getByRole("option",{name:/de dinero/})).toHaveCount(0);
  expect(cashReads).toBe(0);
});


test("administrar motivos desde devoluciones abre la operación del proveedor", async ({page,baseURL}) => {
  const context = financialVoucherScenario();
  context.user.permissions.push("inventory.reasons.manage");
  await installFinancialVoucherContext(page,baseURL!,context);
  await page.route("**/api/**", async route => {
    const { pathname, searchParams } = new URL(route.request().url());
    if (pathname.endsWith("/reference-options/inventory-operation-type"))
      return route.fulfill({json:[{code:"StockCount",label:"Inventarios"}]});
    if (pathname.endsWith("/reference-options/business-reason-operation"))
      return route.fulfill({json:[{code:"PurchaseReturn",label:"Devolución a proveedor"}]});
    if (pathname.endsWith("/inventory/reasons")) {
      expect(searchParams.get("operationType")).toBe("PurchaseReturn");
      return route.fulfill({json:[{inventoryReasonId:"01",code:"WrongProduct",name:"Producto equivocado",isActive:true,
        operationType:"PurchaseReturn",displayOrder:10,requiresReference:false}]});
    }
    return route.fallback();
  });
  await page.goto("/dashboard/settings/masters?reasonOperation=PurchaseReturn");
  await expect(page.getByRole("combobox",{name:"Operación",exact:true})).toContainText("Devolución a proveedor");
  await expect(page.getByText("Producto equivocado")).toBeVisible();
});
