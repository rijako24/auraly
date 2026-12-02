import { expect, test, type Locator, type Page } from "@playwright/test";
import { login } from "./support/auth";
import type { PriceRevisionListItem } from "../src/services/api/pricing";

test("muestra el tipo de costo base y solo las referencias diferentes", async ({ page, baseURL }) => {
  const tenantId = "10000000-0000-0000-0000-000000000001";
  const businessId = "10000000-0000-0000-0000-000000000002";
  const user = {
    tenantId, userId: "10000000-0000-0000-0000-000000000003", username: "pricing-test",
    firstName: "Prueba", lastName: "Precios", tenantKey: "@auraly", roles: [],
    permissions: ["pricing.read"],
  };
  const items: PriceRevisionListItem[] = ["WeightedAverageCost", "LatestReceiptCost"].map((basis, index) => ({
    proposalId: `proposal-${index}`, productId: `product-${index}`, productCode: `PR-COSTO-${index}`,
    productName: index === 0 ? "Producto costo promedio" : "Producto último costo",
    sourceDocumentId: "receipt-fixture", sourceLineNumber: index + 1, supplierName: "Proveedor de prueba",
    previousObservedUnitCost: null, observedUnitCost: index === 0 ? 9300.25 : 9600.50,
    currentSalePrice: 12500, currentPricePublishedAt: null, currentMarginPercent: null,
    salesTaxRate: 0, targetMarginPercent: 20, suggestedSalePrice: 12500,
    effectiveMarginAfterRounding: 20, status: "PendingReview", createdAt: "2026-11-27T23:38:00Z",
    concurrencyToken: `revision-${index}`, origin: index === 0 ? "Product" : "GoodsReceipt", costBasisType: basis,
    averageUnitCost: 9300.25, latestLandedUnitCost: 9600.50, latestUnitCost: 9000.75,
  }));

  await page.context().addCookies([{ name: "auth_token", value: "e2e", url: baseURL!, httpOnly: true }]);
  await page.addInitScript(({ businessId, user }) => {
    localStorage.setItem("selected_tenant_id", user.tenantId);
    localStorage.setItem("selected_business_id", businessId);
    localStorage.setItem("auth-state", JSON.stringify({ state: { isAuthenticated: true, user }, version: 0 }));
  }, { businessId, user });
  await page.route("**/api/**", (route) => {
    const { pathname } = new URL(route.request().url());
    if (pathname === "/api/auth/me") return route.fulfill({ json: user });
    if (pathname.endsWith("/execution-context/tenants")) return route.fulfill({ json: [{ tenantId, name: "Prueba" }] });
    if (pathname.endsWith("/execution-context/businesses")) return route.fulfill({ json: [{ businessId, tenantId, name: "Sede de prueba" }] });
    if (pathname.endsWith("/execution-context/access")) return route.fulfill({ json: { tenantId, businessId, roles: [], permissions: user.permissions } });
    if (pathname.endsWith("/pricing/proposals")) return route.fulfill({ json: { items, page: 1, pageSize: 25, totalCount: items.length, totalPages: 1 } });
    return route.fulfill({ json: [] });
  });

  await page.goto("/dashboard/products/pricing");
  const average = page.getByRole("row").filter({ hasText: items[0].productName });
  await expect(average.getByText(/Preparado desde producto/)).toBeVisible();
  await expect(average.getByTitle("Costo promedio", { exact: true })).toHaveText("CP");
  await expect(average.getByText("Base usada para preparar", { exact: true })).toBeVisible();
  await expect(average.locator("dl abbr")).toHaveText(["UC", "UP"]);
  await expect(average.locator("dl dd").nth(1)).toHaveText(/9\.000,75/);
  const latest = page.getByRole("row").filter({ hasText: items[1].productName });
  await expect(latest.getByTitle("Último costo", { exact: true })).toHaveText("UC");
  await expect(latest.getByText("Base usada para preparar", { exact: true })).toBeVisible();
  await expect(latest.locator("dl abbr")).toHaveText(["CP", "UP"]);
  await expect(latest.locator("dl dd").first()).toHaveText(/9\.300,25/);

  await page.setViewportSize({ width: 390, height: 844 });
  await expect(average.getByTitle("Costo promedio", { exact: true })).toBeVisible();
  await expect(latest.locator("dl abbr")).toHaveText(["CP", "UP"]);
});

function field(scope: Locator, label: RegExp | string) {
  return scope.getByText(label, { exact: typeof label === "string" }).locator("..");
}


async function chooseFirst(page: Page, scope: Locator, label: RegExp | string) {
  await field(scope, label).getByRole("combobox").click();
  await page.getByRole("option").first().click();
}

async function createProduct(page: Page, suffix: string) {
  const name = `Producto precio UI ${suffix}`;
  await page.goto("/dashboard/products");
  await page.getByRole("button", { name: "Nuevo producto" }).click();
  const dialog = page.getByRole("dialog");
  await dialog.getByPlaceholder(/Nombre claro/).fill(name);
  await dialog.getByPlaceholder(/Referencia del fabricante/).fill(`PREC-${suffix}`);
  await dialog.getByPlaceholder(/Escanea o escribe un c.digo/).fill(`771${suffix}`);
  await dialog.getByPlaceholder(/Escanea o escribe un c.digo/).press("Enter");
  await chooseFirst(page, dialog, "IVA de venta *");
  await chooseFirst(page, dialog, "IVA de compra *");
  await field(dialog, "Costo base").locator("input").fill("10000");
  await field(dialog, /Margen sobre el precio antes de IVA/).locator("input").fill("20");
  await dialog.getByRole("button", { name: "Crear producto" }).click();
  await expect(dialog).toBeHidden({ timeout: 20_000 });
  return name;
}

test("edita margen y precio con teclado y publica por lote desde la grilla", async ({ page }) => {
  test.setTimeout(150_000);
  await login(page);
  const suffix = String(Date.now()).slice(-9);
  const product = await createProduct(page, suffix);

  await page.goto("/dashboard/products/pricing");
  const search = page.getByPlaceholder("Producto, código o proveedor");
  await search.fill(product);
  const row = page.getByRole("row").filter({ hasText: product });
  await expect(row).toBeVisible({ timeout: 20_000 });
  const margin = row.locator('input[id^="pricing-margin-"]');
  const price = row.locator('input[id^="pricing-price-"]');
  await expect(margin).toBeEnabled();
  await margin.focus();
  await margin.fill("25");
  await margin.press("ArrowRight");
  await expect(price).toBeFocused();
  await price.fill("28000");
  await price.press("Tab");
  await expect(margin).not.toHaveValue("25");

  await row.getByRole("checkbox", { name: "Seleccionar fila" }).click();
  await expect(page.getByText("1 fila(s) seleccionada(s)")).toBeVisible();
  await page.getByRole("button", { name: /Publicar selecci.n/ }).click();
  await expect(page.getByText(/Precio publicado y notificado|precios publicados/)).toBeVisible({ timeout: 20_000 });
  // The default view lists proposals that still require action. A published row
  // leaves that queue rather than remaining as a stale editable row.
  await expect(row).toBeHidden({ timeout: 20_000 });

  await page.goto("/dashboard/products");
  await page.getByPlaceholder("Buscar por nombre o SKU").fill(product);
  const productRow = page.getByRole("row").filter({ hasText: product });
  await expect(productRow).toContainText("28.000", { timeout: 20_000 });
});
