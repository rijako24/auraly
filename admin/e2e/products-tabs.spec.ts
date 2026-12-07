import { expect, test } from "@playwright/test";
import { financialVoucherScenario, installFinancialVoucherContext } from "./support/financial-voucher";
import { formatCurrency } from "../src/lib/utils";

test.use({ serviceWorkers:"block" });

for (const viewport of [{width:1440,height:1000},{width:390,height:844}]) {
  test(`productos: pestañas bajo demanda y presentación compartida ${viewport.width}`, async({page,baseURL},testInfo)=>{
    await page.setViewportSize(viewport);
    const scenario=financialVoucherScenario();
    scenario.user.permissions.push("products.read");
    await installFinancialVoucherContext(page,baseURL!,scenario);
    const reads:string[]=[];
    const lookupReads:string[]=[];
    page.on("request",request=>{
      const path=new URL(request.url()).pathname;
      if(request.method()==="GET"&&(path.endsWith("/product-categories")||path.endsWith("/product-brands")||path.endsWith("/reference-options/product-composition-kind")))lookupReads.push(path);
    });
    await page.route("**/api/businesses/**",async route=>{
      const url=new URL(route.request().url());
      if(url.pathname.endsWith("/product-categories/browse")) {
        const depth=Number(url.searchParams.get("depth"));reads.push(`category:${depth}`);
        await route.fulfill({json:{items:[{productCategoryId:`category-${depth}`,parentProductCategoryId:null,name:`Clasificación ${depth}`,
          depth,path:`Ruta ${depth}`,displayOrder:0,isActive:true,isBrowsable:true}],page:1,pageSize:20,totalCount:1,totalPages:1}});
      } else if(url.pathname.endsWith("/products")) {
        reads.push(`products:${url.searchParams.get("areaId")??"all"}`);
        await route.fulfill({json:{items:[{productId:"product-1",businessId:scenario.businessId,productCode:"PRD-1",sku:"REF-1",name:"Producto de prueba",
          description:"Catálogo de prueba",unitPrice:12000,currency:"COP",isActive:true}],page:1,pageSize:20,totalCount:1,totalPages:1}});
      } else await route.fallback();
    });
    await page.goto("/dashboard/products");
    const tabs=page.getByRole("tablist",{name:"Explorar productos",exact:true});
    const products=tabs.getByRole("tab",{name:"Productos",exact:true});
    await expect(products).toHaveAttribute("aria-selected","true");
    await expect(page.getByText("Producto de prueba",{exact:true})).toBeVisible();
    expect(reads).toEqual(["products:all"]);
    expect(lookupReads).toEqual([]);
    await expect(page.getByRole("combobox",{name:"Explorar por"})).toHaveCount(0);
    const filters=page.locator("details").filter({has:page.locator("summary").filter({hasText:"Filtros"})});
    const tabBox=await tabs.boundingBox(),filterBox=await filters.boundingBox();
    expect(tabBox!.y).toBeGreaterThanOrEqual(filterBox!.y+filterBox!.height);
    const views=page.getByRole("group",{name:"Vista de los resultados",exact:true});
    await views.getByRole("button",{name:"Galería",exact:true}).click();
    expect(reads).toEqual(["products:all"]);
    for(const [depth,name] of ["Áreas","Líneas","Grupos","Subgrupos"].entries()) {
      const tab=tabs.getByRole("tab",{name,exact:true});
      await tab.click();
      await expect(tab).toHaveAttribute("aria-selected","true");
      await expect(page.getByText(`Clasificación ${depth}`,{exact:true})).toBeVisible();
      await expect(views.getByRole("button",{name:"Galería",exact:true})).toHaveAttribute("aria-pressed","true");
      expect(reads).toEqual(["products:all",...Array.from({length:depth+1},(_,index)=>`category:${index}`)]);
      const box=await tab.boundingBox();expect(box!.x).toBeGreaterThanOrEqual(0);expect(box!.x+box!.width).toBeLessThanOrEqual(viewport.width);
    }
    await testInfo.attach("consultas-al-abrir",{body:JSON.stringify(reads),contentType:"application/json"});
    expect(lookupReads).toEqual([]);
    await page.screenshot({path:`test-results/products-tabs-${viewport.width}.png`,fullPage:true});
    const last=tabs.getByRole("tab",{name:"Subgrupos",exact:true});
    await last.focus();await page.keyboard.press("Home");
    await expect(products).toBeFocused();await expect(products).toHaveAttribute("aria-selected","true");
    await expect(page.getByText("Producto de prueba",{exact:true})).toBeVisible();
    await tabs.getByRole("tab",{name:"Áreas",exact:true}).click();
    await page.getByText("Clasificación 0",{exact:true}).click();
    await expect(products).toHaveAttribute("aria-selected","true");
    await expect(page.getByRole("navigation",{name:"Categoría explorada"})).toContainText("Ruta 0");
    await expect.poll(()=>reads.at(-1)).toBe("products:category-0");
    await page.reload();
    await expect(products).toHaveAttribute("aria-selected","true");
    await expect(views.getByRole("button",{name:"Galería",exact:true})).toHaveAttribute("aria-pressed","true");
    await page.locator("summary").filter({hasText:"Filtros"}).click();
    await expect.poll(()=>lookupReads.length).toBe(3);
  });
}

for (const width of [1440, 390]) {
  test(`la receta desglosa costos con IVA en ver, editar y crear a ${width}px`, async ({ page, baseURL }, info) => {
    await page.setViewportSize({ width, height: 960 });
    const scenario = financialVoucherScenario();
    scenario.user.permissions.push("products.read", "catalog.read", "catalog.create", "catalog.update", "catalog.costs.read");
    await installFinancialVoucherContext(page, baseURL!, scenario);
    const productId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    const componentId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
    const product = { productId, businessId: scenario.businessId, productCode: "ALM-1", sku: "ALM-1",
      name: "Almuerzo de prueba", unitPrice: 18000, currency: "COP", isActive: true, manageInventory: false };
    const ingredient = { ingredientProductId: componentId, productCode: "ING-1", name: "Arroz integral",
      quantityPerUnit: 0.125, baseUnitCode: "KG", unitCostWithTax: 1190, componentCostWithTax: 148.75 };
    const previews: number[] = [];
    await page.route("**/api/**", async route => {
      const path = new URL(route.request().url()).pathname;
      if (path === `/api/businesses/${scenario.businessId}/products`) {
        return route.fulfill({ json: { items: [product], page: 1, pageSize: 20, totalCount: 1, totalPages: 1 } });
      }
      if (path.endsWith(`/products/${productId}/recipe`)) {
        return route.fulfill({ json: { productId, version: 1, isEnabled: true, compositionKind: "Ingredients",
          ingredients: [ingredient], costBasisAmount: 148.75 } });
      }
      if (path.endsWith(`/products/${productId}/merchandising`)) {
        return route.fulfill({ json: { productId, baseUnitCode: "EA", manageInventory: false, isGenericProduct: false,
          allowsFractionalSale: false, isWeighable: false, barcodes: [], linkedProducts: [] } });
      }
      if (path.endsWith(`/pricing/products/${productId}/context`)) {
        return route.fulfill({ json: { productId, productName: product.name, costBasisAmount: 148.75, costBasisOrigin: "Composition",
          preparedSalePrice: 18000, publicSalePrice: 18000, currentMarginPercent: 30,
          salesTaxRate: 0, roundingIncrement: 1, roundingMode: "None", isCostLinked: true, inputMode: "Margin" } });
      }
      if (path.endsWith(`/products/${productId}/tax-configuration`)) {
        return route.fulfill({ json: { productId, salesTaxProfileId: "tax-zero", purchaseTaxProfileId: "tax-zero", purchaseTaxTreatment: "NotApplicable" } });
      }
      if (path.endsWith(`/products/${productId}`)) return route.fulfill({ json: product });
      if (path.endsWith("/reference-options/product-composition-kind")) {
        return route.fulfill({ json: [{ id: "ingredients", code: "Ingredients", label: "Ingredientes" }, { id: "combo", code: "Combo", label: "Combo" }] });
      }
      if (path.endsWith("/products/recipe-ingredients")) {
        return route.fulfill({ json: { items: [{ ...ingredient, productId: componentId }], page: 1, pageSize: 10, totalCount: 1, totalPages: 1 } });
      }
      if (path.endsWith("/products/composition-cost")) {
        const components = route.request().postDataJSON();
        expect(components).toEqual([{ ingredientProductId: componentId, quantityPerUnit: expect.any(Number) }]);
        const quantity = components[0].quantityPerUnit;
        previews.push(quantity);
        const amount = quantity * ingredient.unitCostWithTax;
        return route.fulfill({ json: { costBasisAmount: amount, components: [{ ingredientProductId: componentId,
          unitCostWithTax: ingredient.unitCostWithTax, componentCostWithTax: amount }] } });
      }
      await route.fallback();
    });

    await page.goto("/dashboard/products");
    await page.getByText(product.name, { exact: true }).click();
    const productDialog = page.getByRole("dialog", { name: product.name });
    const recipeTable = productDialog.getByRole("table", { name: "Costos de la composición" });
    const totalFor = (amount: number) => productDialog.getByRole("status").filter({ hasText: "Costo total por unidad con IVA" })
      .getByText(formatCurrency(amount, "COP", 6), { exact: true });
    await expect(recipeTable.getByRole("cell").filter({ hasText: `${formatCurrency(1190, "COP", 6)} / KG` })).toBeVisible();
    await expect(recipeTable.getByText(formatCurrency(148.75, "COP", 6), { exact: true })).toBeVisible();
    await expect(totalFor(148.75)).toBeVisible();
    expect(previews).toEqual([]);
    await recipeTable.screenshot({ path: info.outputPath("receta-ver.png") });

    await productDialog.getByRole("button", { name: "Editar información" }).click();
    const quantity = recipeTable.getByRole("spinbutton", { name: "Cantidad de Arroz integral" });
    await expect(quantity).toHaveValue("0.125");
    await quantity.fill("0.375");
    await expect(totalFor(446.25)).toBeVisible();
    await expect(recipeTable.getByText(formatCurrency(446.25, "COP", 6), { exact: true })).toBeVisible();
    expect(previews).toEqual([0.375]);
    await recipeTable.screenshot({ path: info.outputPath("receta-editar.png") });

    await page.keyboard.press("Escape");
    await expect(productDialog).toHaveCount(0);
    await page.getByRole("button", { name: "Nuevo producto" }).click();
    const createDialog = page.getByRole("dialog", { name: "Crear producto" });
    await createDialog.getByLabel("Agregar ingrediente", { exact: true }).fill("Arroz");
    await createDialog.getByRole("option", { name: /Arroz integral/ }).click();
    const createTable = createDialog.getByRole("table", { name: "Costos de la composición" });
    await expect(createTable.getByText(formatCurrency(1190, "COP", 6), { exact: true })).toBeVisible();
    await createTable.getByRole("spinbutton", { name: "Cantidad de Arroz integral" }).fill("0.05");
    await expect(createTable.getByText(formatCurrency(59.5, "COP", 6), { exact: true })).toBeVisible();
    await expect(createDialog.getByRole("status").filter({ hasText: "Costo total por unidad con IVA" })).toContainText(formatCurrency(59.5, "COP", 6));
    expect(previews).toEqual([0.375, 1, 0.05]);
    await createTable.screenshot({ path: info.outputPath("receta-crear.png") });
  });
}
