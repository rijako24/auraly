import { expect, test } from "@playwright/test";
import { financialVoucherScenario, installFinancialVoucherContext } from "./support/financial-voucher";

for (const width of [390, 820, 1440]) {
  test(`catálogo de retención manual conserva mínimo y cuentas por operación a ${width} px`, async ({page, baseURL}, info) => {
    test.setTimeout(90_000);
    await page.setViewportSize({width, height: 844});
    const scenario = financialVoucherScenario();
    scenario.user.permissions.push("commerce.taxation.withholdings.manage", "commerce.taxation.withholdings.view");
    await installFinancialVoucherContext(page, baseURL!, scenario);
    const writes: Record<string, unknown>[] = [];
    let queries = 0;
    await page.route("**/api/**", async route => {
      const request = route.request();
      const path = new URL(request.url()).pathname;
      if (path.endsWith("/withholding-rules")) {
        if (request.method() === "GET") { queries++; return route.fulfill({ json: [] }); }
        writes.push(request.postDataJSON());
        return route.fulfill({ json: { ...writes[0], ruleId:"ret", version:1, baseKind:"TaxExclusiveAmount" } });
      }
      if (path.endsWith("/accounting/account-options")) return route.fulfill({ json: {
        items: [{accountId:"asset", code:"135515", name:"Retención a favor", accountType:"Asset", isActive:true, allowsPosting:true},
          {accountId:"liability", code:"236540", name:"Retención por pagar", accountType:"Liability", isActive:true, allowsPosting:true}],
        totalCount:2, page:1, pageSize:10, totalPages:1 } });
      if (path.endsWith("/reference-options/accounting-withholding-kind")) return route.fulfill({json:[
        {id:"rf", code:"IncomeTax", label:"Retefuente", isActive:true, sortOrder:1},
        {id:"iva", code:"Vat", label:"ReteIVA", isActive:true, sortOrder:2},
        {id:"ica", code:"IndustryCommerce", label:"ReteICA", isActive:true, sortOrder:3},
      ]});
      await route.fallback();
    });
    await page.goto("/dashboard/accounting/withholdings");
    await page.getByRole("button", {name:"Nueva retención"}).click({timeout:45000});
    const modal = page.getByRole("dialog", {name:"Nueva retención"});
    await modal.getByLabel("Código", {exact:true}).fill("RF");
    await modal.getByLabel("Nombre", {exact:true}).fill("Retención servicios");
    await modal.getByLabel("Tarifa", {exact:true}).fill("2.5");
    await modal.getByLabel("Base mínima", {exact:true}).fill("100000");
    await modal.getByRole("combobox", {name:"Cuenta de compras"}).click();
    await page.getByRole("option", {name:/236540/}).click();
    await modal.getByRole("combobox", {name:"Cuenta de ventas"}).click();
    await page.getByRole("option", {name:/135515/}).click();
    expect(await modal.evaluate(el => el.scrollWidth <= el.clientWidth)).toBe(true);
    await page.screenshot({path:info.outputPath("catalogo.png")});
    await modal.getByRole("button", {name:/Guardar/}).click();
    await expect(page.getByText("Retención servicios",{exact:true})).toBeVisible();
    expect(writes).toMatchObject([{rate:2.5, minimumBase:100000, saleAccountId:"asset", purchaseAccountId:"liability"}]);
    expect(queries).toBe(1);
  });
}
