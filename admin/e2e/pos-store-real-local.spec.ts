import { expect, test, type Page } from "@playwright/test";
import { login } from "./support/auth";

const businessId = process.env.AURALY_E2E_STORE_BUSINESS_ID;
const productName = process.env.AURALY_E2E_STORE_PRODUCT_NAME;
test.use({ serviceWorkers: "block", actionTimeout: 60_000 });
test.describe.configure({ mode: "serial" });

async function openStore(page: Page) {
  await login(page, undefined, 60_000);
  await page.addInitScript(id => localStorage.setItem("selected_business_id", id), businessId!);
  await page.goto("/pos?workspace=change");
  await page.getByRole("button", { name: "Comprobante de venta", exact: true }).click();
  const activeDraft = page.waitForResponse(response => response.url().endsWith("/pos/drafts/active") && response.ok());
  await page.getByRole("button", { name: "Continuar a ventas", exact: true }).click();
  const draft = await (await activeDraft).json() as { lines: unknown[] };
  await expect(page.getByRole("region", { name: "Catálogo de tiendas" })).toBeVisible();
  const quantities = page.getByRole("spinbutton", { name: /Cantidad de/ });
  await expect(quantities).toHaveCount(draft.lines.length);
  if (await quantities.count()) {
    await page.getByText("Acciones de captura", { exact: true }).click();
    await page.getByRole("button", { name: /^Reiniciar/ }).click();
    await page.getByRole("button", { name: "Sí, reiniciar", exact: true }).click();
    await expect(quantities).toHaveCount(0);
  }
}

async function capture(page: Page) {
  await page.getByRole("button", { name: `Agregar ${productName}`, exact: true }).click();
  await expect(page.getByRole("spinbutton", { name: `Cantidad de ${productName}`, exact: true })).toHaveValue("1");
}

test("tienda real: edita el producto y conserva talla, color y su nombre manual", async ({ page }) => {
  test.skip(!businessId || !productName, "Requiere la sede y producto de prueba locales.");
  test.setTimeout(180_000);
  await login(page, undefined, 60_000);
  let releaseImages!: () => void;
  const imagesReady = new Promise<void>(resolve => { releaseImages = resolve; });
  await page.route("**/api/businesses/*/products/*/images", async route => {
    await imagesReady;
    await route.continue();
  });
  await page.addInitScript(id => localStorage.setItem("selected_business_id", id), businessId!);
  await page.goto("/dashboard/products");
  await page.getByPlaceholder("Buscar por nombre o SKU").fill(productName!);
  const row = page.getByRole("row").filter({ hasText: productName! });
  await row.getByRole("button", { name: "Editar", exact: true }).click();
  const editor = page.getByRole("dialog");
  await expect(editor.locator("#product-name")).toHaveValue(productName!);
  await expect(editor.getByRole("combobox", { name: "Color", exact: true })).toContainText("Negro");
  await expect(editor.getByRole("combobox", { name: "Talla", exact: true })).toContainText("M");
  await editor.locator("#product-description").fill("Camiseta de prueba local: edición, talla y color verificados.");
  await expect(editor.getByText("Todavía no hay componentes configurados.", { exact: true })).toBeVisible();
  await editor.getByRole("button", { name: "Guardar producto", exact: true }).click();
  await expect(page.getByText("Espera a que termine de cargar la galería de imágenes antes de guardar el producto.", { exact: true })).toBeVisible();
  const gallery = page.waitForResponse(response => /\/products\/[^/]+\/images$/.test(new URL(response.url()).pathname) && response.ok());
  releaseImages();
  const originalImages = await (await gallery).json() as { productImageId: string }[];
  expect(originalImages.length).toBeGreaterThan(0);
  await expect(editor.locator("#product-images img").first()).toBeVisible();
  const saved = page.waitForResponse(response => response.request().method() === "PUT" && /\/commerce\/v1\/products\/[^/]+$/.test(new URL(response.url()).pathname), { timeout: 60_000 });
  await editor.getByRole("button", { name: "Guardar producto", exact: true }).click();
  const response = await saved;
  expect(response.ok(), await response.text()).toBe(true);
  expect(response.request().postDataJSON().images.map((image: { productImageId: string }) => image.productImageId)).toEqual(originalImages.map(image => image.productImageId));
  await expect(page.getByText("Producto guardado completamente", { exact: true })).toBeVisible();
});

test("tienda real: ficha de producto carga portada y miniatura", async ({ page }) => {
  test.skip(!businessId || !productName, "Requiere la sede y producto de prueba locales.");
  await login(page, undefined, 60_000);
  await page.addInitScript(id => localStorage.setItem("selected_business_id", id), businessId!);
  await page.goto("/dashboard/products");
  await page.getByPlaceholder(/Buscar por nombre o SKU/).fill(productName!);
  const row = page.getByRole("row").filter({ hasText: productName! });
  await row.locator("td").first().click();
  const gallery = page.getByRole("dialog").locator("#product-images");
  await expect(gallery.locator("img")).toHaveCount(2);
  await expect.poll(() => gallery.locator("img").evaluateAll(images => images.every(image => (image as HTMLImageElement).complete && (image as HTMLImageElement).naturalWidth > 0))).toBe(true);
  await gallery.scrollIntoViewIfNeeded();
  await page.screenshot({ path: "test-results/product-demo-gallery.png", animations: "disabled" });
});

test("tienda real: imágenes, familia, edición de línea, pausa, recuperación, faltante, exacto, cambio y venta", async ({ page }) => {
  test.skip(!businessId || !productName, "Requiere la sede y producto de prueba locales.");
  test.setTimeout(180_000);
  await openStore(page);
  const catalog = page.getByRole("region", { name: "Catálogo de tiendas" });
  const tile = catalog.getByRole("button", { name: `Agregar ${productName}`, exact: true });
  await expect(tile.locator("img")).toBeVisible();
  await expect.poll(() => tile.locator("img").evaluate((image: HTMLImageElement) => image.complete && image.naturalWidth > 0)).toBe(true);
  const familyBrowse = page.waitForResponse(response => new URL(response.url()).pathname.endsWith("/pos/catalog/products/search") && response.ok());
  await tile.locator("..").getByRole("button", { name: `Ver familia de ${productName}`, exact: true }).click();
  const familyProducts = await (await familyBrowse).json() as { items: Array<{ name: string; productCode: string }> };
  const searchValue = familyProducts.items.find(product => product.name === productName)!.productCode;
  await expect(tile).toBeVisible();
  const catalogSearch = page.getByRole("textbox", { name: "Buscar producto en tiendas", exact: true });
  await catalogSearch.fill(searchValue);
  await expect(catalog.getByRole("button", { name: /^Agregar DEMO/ })).toHaveCount(1);
  await capture(page);
  await page.getByRole("button", { name: `Agregar uno de ${productName}`, exact: true }).click();
  await expect(page.getByRole("spinbutton", { name: `Cantidad de ${productName}`, exact: true })).toHaveValue("2");
  await expect(page.getByRole("button", { name: /^Cobrar/ })).toBeEnabled();
  await page.keyboard.press("F2");
  const editor = page.locator('form[aria-keyshortcuts="Enter Escape"]');
  await editor.getByLabel("Nombre del producto en el documento").fill(`${productName} · línea QA`);
  await editor.getByRole("button", { name: /Aplicar cambios/ }).click();
  await expect(editor).toBeHidden();
  await expect(page.getByRole("spinbutton", { name: `Cantidad de ${productName} · línea QA`, exact: true })).toHaveValue("2");
  await page.getByRole("button", { name: "Buscar cliente", exact: true }).click();
  const customerPicker = page.getByRole("dialog").filter({ has: page.getByRole("heading", { name: "Buscar cliente", exact: true }) });
  const selectedCustomer = customerPicker.locator("button").filter({ has: page.locator("strong") }).first();
  const customerName = (await selectedCustomer.locator("strong").innerText()).trim();
  const customerChanged = page.waitForResponse(response => response.request().method() === "PUT" && /\/drafts\/[^/]+\/customer$/.test(new URL(response.url()).pathname) && response.ok());
  await selectedCustomer.click();
  const customerSelection = await (await customerChanged).json() as { draft: { customerId: string } };
  await expect(customerPicker).toBeHidden();
  await expect(page.getByRole("button", { name: "Buscar cliente", exact: true })).toContainText(customerName);
  const pauseResponse = page.waitForResponse(response => response.request().method() === "POST" && /\/drafts\/[^/]+\/pause$/.test(new URL(response.url()).pathname) && response.ok());
  const refreshedTemporaries = page.waitForResponse(response => new URL(response.url()).pathname.endsWith("/drafts/temporaries/search") && response.ok());
  await page.getByRole("button", { name: /^Pausar venta/ }).click();
  const pauseResult = await pauseResponse;
  const pausedDraftId = new URL(pauseResult.request().url()).pathname.match(/\/drafts\/([^/]+)\/pause$/)![1];
  const temporaries = await (await refreshedTemporaries).json() as Array<{ draftId: string }>;
  const pausedIndex = temporaries.findIndex(item => item.draftId === pausedDraftId);
  expect(pausedIndex).toBeGreaterThanOrEqual(0);
  await expect(page.getByRole("spinbutton", { name: /Cantidad de/ })).toHaveCount(0);
  await page.getByRole("button", { name: "Ver ventas en espera", exact: true }).click();
  let customerReads = 0;
  page.on("request", request => { if (new URL(request.url()).pathname.endsWith("/drafts/customers/get")) customerReads++; });
  const recoveredResponse = page.waitForResponse(response => /\/temporaries\/[^/]+\/recover$/.test(new URL(response.url()).pathname) && response.ok());
  await page.getByRole("dialog", { name: "Ventas y pedidos", exact: true }).locator("article").nth(pausedIndex).getByRole("button", { name: "Continuar", exact: true }).click();
  const recovered = await (await recoveredResponse).json() as { draftId: string; customerId: string };
  expect(recovered.draftId).toBe(pausedDraftId);
  expect(recovered.customerId).toBe(customerSelection.draft.customerId);
  await expect(page.getByRole("spinbutton", { name: /Cantidad de/ })).toHaveValue("2");
  await expect(page.getByRole("button", { name: "Buscar cliente", exact: true })).toContainText(customerName);
  await expect(page.getByRole("heading", { name: "Ventas y pedidos", exact: true })).toBeHidden();
  expect(customerReads).toBe(1);
  await page.getByRole("button", { name: /^Cobrar/ }).click();
  const payment = page.getByRole("dialog", { name: "Finalizar venta" });
  const cash = payment.getByRole("textbox", { name: "Valor recibido en Efectivo", exact: true });
  await cash.fill("1");
  await expect(payment.getByText(/^Faltan/)).toBeVisible();
  await expect(payment.getByRole("button", { name: "Sin imprimir", exact: true })).toBeDisabled();
  await payment.getByRole("button", { name: /^Cerrar/ }).click();
  await expect(payment).toBeHidden();
  await expect(catalogSearch).toHaveValue(searchValue);
  await page.getByRole("button", { name: /^Cobrar/ }).click();
  await expect(payment).toBeVisible();
  await cash.fill("99800");
  await expect(payment.getByText("Pago completo", { exact: true })).toBeVisible();
  await cash.fill("100000");
  await expect(payment.getByText(/Cambio listo:/)).toBeVisible();
  const confirmation = page.waitForResponse(response => response.request().method() === "POST" && /\/pos\/drafts\/[^/]+\/complete$/.test(new URL(response.url()).pathname), { timeout: 60_000 });
  await payment.getByRole("button", { name: "Sin imprimir", exact: true }).click();
  const response = await confirmation;
  expect(response.ok(), await response.text()).toBe(true);
  await expect(payment).toBeHidden();
  await expect(page.getByRole("spinbutton", { name: /Cantidad de/ })).toHaveCount(0);
  await expect(page.getByText("Entregar al cliente", { exact: true })).toBeVisible();
  await expect(catalogSearch).toHaveValue("");
  await page.screenshot({ path: "test-results/store-real-sale-completed.png", fullPage: true });
});

test("tienda real: guarda un pedido desde el borrador compartido y lo recupera para cobrar", async ({ page }) => {
  test.skip(!businessId || !productName, "Requiere la sede y producto de prueba locales.");
  test.setTimeout(180_000);
  await openStore(page);
  await capture(page);
  await page.getByRole("button", { name: /^Guardar pedido/ }).click();
  const customer = page.getByRole("dialog").filter({ has: page.getByRole("heading", { name: "Buscar cliente", exact: true }) });
  await expect(customer).toBeVisible();
  const customerRow = customer.locator("button").filter({ has: page.locator("strong") }).first();
  await expect(customerRow.or(customer.getByText("No encontramos clientes.", { exact: true }))).toBeVisible();
  const saved = page.waitForResponse(response => response.request().method() === "POST" && /\/seller-orders$/.test(new URL(response.url()).pathname));
  const clearedDraft = page.waitForResponse(response => response.request().method() === "POST" &&
    /\/pos\/drafts\/[^/]+\/complete-order$/.test(new URL(response.url()).pathname));
  if (await customerRow.isVisible()) await customerRow.click();
  else {
    await customer.getByRole("button", { name: "Nuevo cliente", exact: true }).click();
    const create = page.getByRole("dialog").filter({ has: page.getByRole("heading", { name: "Crear cliente", exact: true }) });
    const field = (name: string) => create.getByText(name, { exact: true }).locator("..");
    await field("Número").locator("input").fill(String(Date.now()).slice(-10));
    await field("Nombre completo").locator("input").fill("Cliente QA Tiendas local");
    await field("Dirección").locator("input").fill("Calle de prueba 123");
    await field("País").getByRole("combobox").click();
    await page.getByRole("option", { name: "Colombia", exact: true }).click();
    await field("Departamento / estado").getByRole("combobox").click();
    await page.getByRole("option").first().click();
    await field("Ciudad").getByRole("combobox").click();
    await page.getByRole("option").first().click();
    await create.getByRole("button", { name: "Crear y seleccionar", exact: true }).click();
  }
  const response = await saved;
  expect(response.ok(), await response.text()).toBe(true);
  const cleared = await clearedDraft;
  expect(cleared.ok(), await cleared.text()).toBe(true);
  await expect(customer).toBeHidden();
  await expect(page.getByRole("spinbutton", { name: /Cantidad de/ })).toHaveCount(0);
  const order = await response.json() as { orderNumber: string };
  await page.screenshot({ path: "test-results/store-real-order-saved.png", fullPage: true });
  await page.getByRole("button", { name: "Ver pedidos", exact: true }).click();
  await page.getByRole("button", { name: `Recuperar ${order.orderNumber}`, exact: true }).click();
  await expect(page.getByRole("spinbutton", { name: /Cantidad de/ })).toHaveValue("1");
  await expect(page.getByText("Pedido recuperado · ocupado por esta sesión", { exact: true })).toBeVisible();
  await page.getByRole("button", { name: /^Cobrar/ }).click();
  const payment = page.getByRole("dialog", { name: "Finalizar venta" });
  await payment.getByRole("textbox", { name: "Valor recibido en Efectivo", exact: true }).fill("100000");
  const completion = page.waitForResponse(result => result.request().method() === "POST" && /\/pos\/drafts\/[^/]+\/complete$/.test(new URL(result.url()).pathname), { timeout: 60_000 });
  await payment.getByRole("button", { name: "Sin imprimir", exact: true }).click();
  const completed = await completion;
  expect(completed.ok(), await completed.text()).toBe(true);
  await expect(payment).toBeHidden();
  await expect(page.getByRole("spinbutton", { name: /Cantidad de/ })).toHaveCount(0);
});
