import { expect, test, type Page } from "@playwright/test";
import type { AccountingAccount } from "@/services/api/accounting";

const tenantId = "11111111-1111-1111-1111-111111111111";
const businessId = "22222222-2222-2222-2222-222222222222";
const initial: AccountingAccount = { accountId: "44444444-4444-4444-4444-444444444444", code: "519595", name: "Servicios de prueba",
  accountType: "Expense", allowsPosting: true, requiresParty: false, isActive: true, level: "Subaccount", rowVersion: "AAAAAAAAAAE=" };

async function accountingSession(page: Page, baseURL: string, canConfigure = true) {
  const user = { userId: "33333333-3333-3333-3333-333333333333", tenantId,
    tenantKey: "@accounts", username: "accountant", firstName: "Prueba", lastName: "Contable",
    roles: [], permissions: ["accounting.read", ...(canConfigure ? ["accounting.configure"] : [])] };
  await page.context().addCookies([{ name: "auth_token", value: "accounts", url: baseURL, httpOnly: true, sameSite: "Lax" }]);
  await page.addInitScript(({ user, businessId }) => {
    localStorage.setItem("selected_tenant_id", user.tenantId);
    localStorage.setItem("selected_business_id", businessId);
    localStorage.setItem("auth-state", JSON.stringify({ state: { isAuthenticated: true, user }, version: 0 }));
  }, { user, businessId });
  return user;
}

async function openPuc(page: Page, baseURL: string, canConfigure = true, account: AccountingAccount = initial) {
  const user = await accountingSession(page, baseURL, canConfigure);
  const state = { rows: [{ ...account }], pages: [] as URL[], writes: [] as Record<string, unknown>[], failWrite: false, failList: false, pucReads: 0 };
  await page.route("**/api/**", async route => {
    const request = route.request(), url = new URL(request.url()), path = url.pathname;
    let body: unknown = [], status = 200;
    if (path === "/api/auth/me") body = user;
    else if (path.endsWith("/execution-context/tenants")) body = [{ tenantId, name: "Empresa" }];
    else if (path.endsWith("/execution-context/businesses")) body = [{ tenantId, businessId, name: "Sede" }];
    else if (path.endsWith("/execution-context/access")) body = { tenantId, businessId, permissions: user.permissions, roles: [] };
    else if (path.endsWith("/accounting/readiness")) body = { status: "Ready", blockingIssues: [] };
    else if (path.endsWith("/accounting/puc-configuration")) { state.pucReads++; body = { formats: [], dimensions: [] }; }
    else if (path.endsWith("/reference-options/accounting-balance-side")) body = [
      { id: "debit", code: "Debit", label: "Débito", sortOrder: 1 }, { id: "credit", code: "Credit", label: "Crédito", sortOrder: 2 },
    ];
    else if (path.endsWith("/reference-options/accounting-financial-function")) body = [
      { id: "general", code: "General", label: "General", sortOrder: 1 },
      { id: "bank", code: "Bank", label: "Banco", sortOrder: 2 },
      { id: "receivable", code: "Receivable", label: "Cuenta por cobrar", sortOrder: 3 },
      { id: "payable", code: "Payable", label: "Cuenta por pagar", sortOrder: 4 },
      { id: "supplier-advance", code: "SupplierAdvance", label: "Anticipo a proveedor", sortOrder: 5 },
      { id: "cost", code: "UnallocatedPurchaseCost", label: "Costo de compra por distribuir", sortOrder: 6 },
    ];
    else if (path.endsWith("/reference-options/accounting-account-type")) body = [{ id: "expense", code: "Expense", label: "Gasto", sortOrder: 1 }, { id: "asset", code: "Asset", label: "Activo", sortOrder: 2 }];
    else if (request.method() === "PUT" && path.includes("/accounting/accounts/")) {
      const value = request.postDataJSON(); state.writes.push(value);
      if (state.failWrite) { status = 409; body = { title: "Conflicto", detail: "La cuenta cambió. Actualiza la lista antes de guardar." }; }
      else { state.rows[0] = { ...state.rows[0], ...value, rowVersion: "AAAAAAAAAAI=" }; body = state.rows[0]; }
    } else if (path.endsWith("/accounting/accounts") && request.method() === "POST") {
      const value = request.postDataJSON(); state.writes.push(value);
      const row = { ...initial, ...value, rowVersion: "AAAAAAAAAAM=" };
      state.rows.push(row); body = row; status = 201;
    } else if (path.endsWith("/accounting/accounts")) {
      if (url.searchParams.has("page")) {
        state.pages.push(url);
        const search = url.searchParams.get("search")?.toLowerCase() ?? "";
        const filter = url.searchParams.get("financialFunction");
        const rows = state.rows.filter(row => (`${row.code} ${row.name}`.toLowerCase().includes(search)) &&
          (!filter || (row.semantics?.financialFunction ?? "General") === filter));
        body = { items: rows, page: 1, pageSize: Number(url.searchParams.get("pageSize") ?? 20), totalCount: rows.length, totalPages: rows.length ? 1 : 0 };
        if (state.failList) { status = 500; body = { title: "Error", detail: "No fue posible consultar el PUC." }; }
      } else body = state.rows;
    }
    await route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
  });
  await page.goto("/dashboard/accounting");
  await page.getByRole("button", { name: "Plan de cuentas", exact: true }).click();
  await expect(page.getByRole("cell", { name: account.name, exact: true })).toBeVisible();
  return state;
}

test("un PUC grande no se descarga en Automatización ni al abrir el Plan de cuentas", async ({ page, baseURL }) => {
  const user = await accountingSession(page, baseURL!);
  const accounts = Array.from({ length: 2_000 }, (_, index) => ({
    ...initial, accountId: `qa-account-${index}`, code: String(510000 + index), name: `Cuenta de prueba ${index}`,
  }));
  const categories = Array.from({ length: 30 }, (_, index) => ({
    category: `category-${index}`, displayName: `Concepto ${index}`, isRequired: true,
  }));
  const makePage = (rows: typeof accounts, pageNumber: number, size: number) => ({
    items: rows.slice((pageNumber - 1) * size, pageNumber * size), page: pageNumber, pageSize: size,
    totalCount: rows.length, totalPages: Math.ceil(rows.length / size),
  });
  let selected = accounts[1_999];
  let failOptions = true;
  const reads: string[] = [];
  const assignments: unknown[] = [];
  await page.route("**/api/**", async route => {
    const request = route.request(), url = new URL(request.url()), path = url.pathname;
    const size = Number(url.searchParams.get("pageSize") ?? 0), pageNumber = Number(url.searchParams.get("page") ?? 1);
    let body: unknown = [], status = 200;
    if (path === "/api/auth/me") body = user;
    else if (path.endsWith("/execution-context/tenants")) body = [{ tenantId, name: "Empresa" }];
    else if (path.endsWith("/execution-context/businesses")) body = [{ tenantId, businessId, name: "Sede" }];
    else if (path.endsWith("/execution-context/access")) body = { tenantId, businessId, permissions: user.permissions, roles: [] };
    else if (path.includes("/accounting/")) {
      if (request.method() === "PUT" && path.endsWith("/account-mappings")) {
        const assignment = request.postDataJSON();
        assignments.push(assignment);
        selected = accounts.find(account => account.accountId === assignment.accountId)!;
        await route.fulfill({ status: 204 });
        return;
      }
      reads.push(`${path.split("/").at(-1)}${size ? ":" + size : ""}`);
      if (path.endsWith("/accounts")) body = size ? makePage(accounts, pageNumber, size) : accounts;
      else if (path.endsWith("/account-options")) {
        expect(url.searchParams.get("category")).toBe(categories[0].category);
        const search = url.searchParams.get("search") ?? "";
        body = makePage(accounts.filter(account => account.code.startsWith(search) || account.name.toLowerCase().startsWith(search.toLowerCase())), pageNumber, size);
        if (failOptions) { status = 500; body = { detail: "Error de prueba" }; }
      } else if (path.endsWith("/account-mappings")) body = [{
        mappingId: "mapping", tenantId, businessId: null, category: categories[0].category,
        accountId: selected.accountId, accountCode: selected.code, accountName: selected.name, effectiveFrom: "2000-01-01",
      }];
      else if (path.endsWith("/category-definitions")) body = categories;
      else if (path.endsWith("/readiness")) body = { status: "Ready", blockingIssues: [] };
      else if (path.endsWith("/cost-centers")) body = makePage([], 1, 1);
    }
    await route.fulfill({ status, json: body });
  });

  await page.goto("/dashboard/accounting?section=puc");
  await expect(page.getByRole("cell", { name: "Cuenta de prueba 0", exact: true })).toBeVisible();
  expect(reads).toEqual(["accounts:20"]);
  await page.getByRole("button", { name: "Siguiente página", exact: true }).click();
  await expect(page.getByRole("cell", { name: "Cuenta de prueba 20", exact: true })).toBeVisible();
  expect(reads).toEqual(["accounts:20", "accounts:20"]);

  await page.getByRole("button", { name: "Automatización", exact: true }).click();
  const selector = page.getByRole("combobox", { name: "Cuenta automática de Concepto 0", exact: true });
  await expect(selector).toHaveText("511999 · Cuenta de prueba 1999");
  await expect(page.getByRole("combobox", { name: /^Cuenta automática de Concepto/ })).toHaveCount(30);
  await expect(page.getByText("2000 cuentas", { exact: true })).toBeVisible();
  expect(reads).not.toContain("accounts");
  expect(reads.some(read => read.startsWith("account-options"))).toBe(false);

  await selector.press("Enter");
  await expect(page.getByText("No fue posible consultar.", { exact: false })).toBeVisible();
  failOptions = false;
  await page.getByRole("button", { name: "Reintentar", exact: true }).click();
  await expect(page.getByRole("option", { name: "510000 · Cuenta de prueba 0", exact: true })).toBeVisible();
  await page.getByPlaceholder("Buscar por código o nombre…").fill("Cuenta de prueba 1500");
  const beforeSave = reads.length;
  await page.getByRole("option", { name: "511500 · Cuenta de prueba 1500", exact: true }).click();
  await expect(selector).toHaveText("511500 · Cuenta de prueba 1500");
  await expect(page.getByText("Cuenta automática actualizada")).toBeVisible();
  expect(assignments).toEqual([{tenantId,businessId:null,category:"category-0",accountId:"qa-account-1500",effectiveFrom:"2000-01-01",effectiveTo:null}]);
  expect(reads.slice(beforeSave).filter(read => !read.startsWith("account-options")).sort()).toEqual(["account-mappings","readiness"]);
  expect(reads.filter(read => read.startsWith("account-options")).every(read => read === "account-options:10")).toBe(true);
});

test("el PUC solo consulta la naturaleza y permite reintentar si falla", async ({ page, baseURL }) => {
  const state = await openPuc(page, baseURL!);
  let failed = true, reads = 0;
  const functions: string[] = [];
  page.on("request", request => { if (request.url().includes("accounting-financial-function")) functions.push(request.url()); });
  await page.route("**/api/commerce/v1/reference-options/accounting-balance-side", async route => {
    reads++;
    if (failed) await route.fulfill({ status: 500, json: { detail: "No fue posible consultar la naturaleza." } });
    else await route.fallback();
  });
  await page.getByRole("button", { name: "Nueva cuenta", exact: true }).click();
  const dialog = page.getByRole("dialog", { name: "Nueva cuenta PUC", exact: true });
  await expect(dialog.getByRole("alert")).toContainText("No fue posible consultar la naturaleza.");
  const beforeRetry = reads;
  failed = false;
  await dialog.getByRole("button", { name: "Reintentar", exact: true }).click();
  await expect(dialog.getByLabel("Naturaleza del saldo")).toBeVisible();
  expect(reads).toBe(beforeRetry + 1);
  expect(functions.length).toBeLessThanOrEqual(1);
  expect(state.pucReads).toBe(0);
});

test("renumerar conserva la identidad y solo recarga la página reordenada", async ({ page, baseURL }, info) => {
  const state = await openPuc(page, baseURL!);
  const count = state.pages.length;
  await page.getByRole("cell", { name: initial.name, exact: true }).click();
  const dialog = page.getByRole("dialog");
  await expect(dialog.getByText("Cuenta padre")).toHaveCount(0);
  await dialog.getByLabel("Código PUC").fill("529881001");
  await expect(dialog.getByText(/Niveles básicos/)).toContainText("5 › 52 › 5298 › 529881 › 529881001");
  for (const width of [390, 768, 1366]) {
    await page.setViewportSize({ width, height: 844 });
    await expect(dialog.getByRole("button", { name: "Guardar cambios" })).toBeInViewport();
    expect(await dialog.evaluate(node => node.scrollWidth <= node.clientWidth + 1)).toBeTruthy();
    await page.screenshot({ path: info.outputPath("codigo-" + width + ".png") });
  }
  await dialog.getByRole("button", { name: "Guardar cambios" }).click();
  await expect(dialog).toHaveCount(0);
  await expect(page.getByText("529881001", { exact: true })).toBeVisible();
  expect(state.pages).toHaveLength(count + 1);
  expect(state.writes).toEqual([{ code: "529881001", name: initial.name, requiresParty: false, rowVersion: initial.rowVersion }]);
});

test("el PUC abre la cuenta desde la fila, guarda y reabre sin volver a consultar la lista", async ({ page, baseURL }, info) => {
  const state = await openPuc(page, baseURL!);
  await page.getByRole("combobox", { name: "Filtrar por función financiera" }).click();
  await page.getByRole("option", { name: "General", exact: true }).click();
  await expect.poll(() => state.pages.at(-1)?.searchParams.get("financialFunction")).toBe("General");
  await expect(page.getByRole("cell", { name: initial.name, exact: true })).toBeVisible();
  const count = state.pages.length;
  await page.getByRole("cell", { name: initial.name, exact: true }).click();
  await expect(page.getByRole("dialog", { name: "Editar cuenta PUC" })).toBeVisible();
  await expect(page.getByLabel("Código PUC", { exact: true })).toBeEnabled();
  await page.getByLabel("Nombre", { exact: true }).fill("Servicios corregidos");
  await page.getByRole("checkbox", { name: "Exigir tercero en cada partida" }).check();
  await page.getByRole("button", { name: "Guardar cambios" }).click();
  await expect(page.getByRole("dialog")).toHaveCount(0);
  await expect(page.getByRole("cell", { name: "Servicios corregidos", exact: true })).toBeVisible();
  expect(state.pages).toHaveLength(count);
  expect(state.writes).toEqual([{ name: "Servicios corregidos", requiresParty: true, rowVersion: initial.rowVersion }]);
  const row = page.getByRole("row").filter({ hasText: "Servicios corregidos" });
  await row.focus(); await page.keyboard.press("Enter");
  await expect(page.getByLabel("Nombre", { exact: true })).toHaveValue("Servicios corregidos");
  await expect(page.getByRole("checkbox", { name: "Exigir tercero en cada partida" })).toBeChecked();
  await page.getByRole("button", { name: "Cancelar", exact: true }).click();
  await page.screenshot({ path: info.outputPath("puc-lista.png"), fullPage: true });
  await page.getByPlaceholder("Buscar cuenta por código o nombre").fill("inexistente");
  await expect.poll(() => state.pages.at(-1)?.searchParams.get("search")).toBe("inexistente");
  await expect(page.getByRole("cell", { name: "Servicios corregidos", exact: true })).toHaveCount(0);
});

test("el PUC guarda el nombre de un auxiliar anterior sin exigir completar su configuración ni marcar tercero", async ({ page, baseURL }) => {
  const bank: AccountingAccount = {
    ...initial, code: "11100500042", name: "Banco existente", accountType: "Asset", configurationLocked: true,
    semantics: { financialFunction: "Bank", balanceSide: "Debit", businessId: null,
      bankAccountId: null, paymentMethodOptionId: null },
  };
  const state = await openPuc(page, baseURL!, true, bank);
  const reads = state.pages.length;
  await page.getByRole("cell", { name: bank.name, exact: true }).click();
  const dialog = page.getByRole("dialog", { name: "Editar cuenta PUC" });
  await expect(dialog.getByRole("checkbox", { name: "Exigir tercero en cada partida" })).not.toBeChecked();
  await expect(dialog.getByLabel("Función financiera", { exact: true })).toBeDisabled();
  await expect(dialog.getByLabel("Código PUC")).toBeDisabled();
  await dialog.getByLabel("Nombre", { exact: true }).fill("Banco operativo");
  await dialog.getByRole("button", { name: "Guardar cambios" }).click();
  await expect(page.getByRole("cell", { name: "Banco operativo", exact: true })).toBeVisible();
  expect(state.writes).toEqual([{ name: "Banco operativo", requiresParty: false, rowVersion: bank.rowVersion }]);
  expect(state.rows[0].semantics).toEqual(bank.semantics);
  expect(state.pages).toHaveLength(reads);
});

test("el PUC guarda las propiedades modificadas de una cuenta sin uso", async ({ page, baseURL }) => {
  const account: AccountingAccount = { ...initial, semantics: { financialFunction: "General",
    balanceSide: "Debit", businessId: null, bankAccountId: null, paymentMethodOptionId: null } };
  const state = await openPuc(page, baseURL!, true, account);
  const reads = state.pages.length;
  await page.getByRole("cell", { name: account.name, exact: true }).click();
  const dialog = page.getByRole("dialog", { name: "Editar cuenta PUC" });
  await dialog.getByLabel("Naturaleza del saldo", { exact: true }).click();
  await page.getByRole("option", { name: "Crédito", exact: true }).click();
  await dialog.getByRole("button", { name: "Guardar cambios" }).click();
  await expect(dialog).toHaveCount(0);
  expect(state.writes).toEqual([{ name: account.name, requiresParty: false, rowVersion: account.rowVersion,
    semantics: { balanceSide: "Credit", financialFunction: "General", bankAccountId: null, paymentMethodOptionId: null } }]);
  expect(state.pages).toHaveLength(reads);
});

test("el PUC crea desde el encabezado y conserva el formulario cuando hay conflicto de edición", async ({ page, baseURL }, info) => {
  const state = await openPuc(page, baseURL!);
  await page.getByRole("button", { name: "Nueva cuenta", exact: true }).click();
  await expect(page.getByRole("button", { name: "Crear cuenta", exact: true })).toBeDisabled();
  await expect(page.getByLabel("Función financiera", { exact: true })).toBeVisible();
  await expect(page.getByLabel("Función financiera", { exact: true })).toBeDisabled();
  await expect(page.getByLabel("Sede del auxiliar", { exact: true })).toHaveCount(0);
  await expect(page.locator("#puc-business")).toHaveCount(0);
  await expect(page.getByRole("dialog")).toContainText("se comparte entre todas sus sedes");
  await expect(page.getByRole("checkbox", { name: "Exigir tercero en cada partida" })).toBeVisible();
  await expect(page.getByRole("checkbox", { name: "Exigir tercero en cada partida" })).toBeDisabled();
  await page.getByLabel("Código PUC", { exact: true }).fill("51959899");
  await expect(page.getByRole("checkbox", { name: "Exigir tercero en cada partida" })).toBeEnabled();
  await page.getByRole("checkbox", { name: "Exigir tercero en cada partida" }).check();
  await page.getByLabel("Nombre", { exact: true }).fill("Cuenta nueva");
  await page.getByLabel("Tipo de cuenta", { exact: true }).click();
  await page.getByRole("option", { name: "Gasto", exact: true }).click();
  await expect(page.getByRole("dialog").getByText("Niveles básicos · 5 › 51 › 5195 › 519598 › 51959899", { exact: true })).toBeVisible();
  await expect(page.getByLabel("Función financiera", { exact: true })).toBeDisabled();
  await page.getByLabel("Naturaleza del saldo", { exact: true }).click();
  await page.getByRole("option", { name: "Débito", exact: true }).click();
  await expect(page.getByLabel("Cuenta bancaria vinculada", { exact: true })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Configurar auxiliares PUC", exact: true })).toHaveCount(0);
  await page.screenshot({ path: info.outputPath("puc-auxiliar-libre.png"), fullPage: true });
  const desktop = page.viewportSize()!;
  for (const width of [390, 768]) {
    await page.setViewportSize({ width, height: 844 });
    const dialog = page.getByRole("dialog");
    expect(await dialog.evaluate(node => node.scrollWidth <= node.clientWidth + 1)).toBeTruthy();
    await expect(dialog.getByRole("button", { name: "Crear cuenta" })).toBeInViewport();
    await page.screenshot({ path: info.outputPath(`puc-${width}.png`) });
  }
  await page.setViewportSize(desktop);
  const count = state.pages.length;
  await page.getByRole("button", { name: "Crear cuenta", exact: true }).click();
  await expect(page.getByRole("cell", { name: "Cuenta nueva", exact: true })).toBeVisible();
  expect(state.pages).toHaveLength(count + 1);
  expect(state.writes[0]).toMatchObject({ code: "51959899", requiresParty: true, semantics: { balanceSide: "Debit" } });
  expect(state.writes[0]).toHaveProperty("semantics.financialFunction", "General");
  await page.getByRole("row").filter({ hasText: initial.name }).getByRole("button", { name: "Editar", exact: true }).click();
  state.failWrite = true;
  await page.getByLabel("Nombre", { exact: true }).fill("Corrección concurrente");
  await page.getByRole("button", { name: "Guardar cambios" }).click();
  await expect(page.getByRole("dialog").getByRole("alert")).toContainText("La cuenta cambió");
  await expect(page.getByLabel("Nombre", { exact: true })).toHaveValue("Corrección concurrente");
  await page.getByRole("button", { name: "Cancelar", exact: true }).click();
  await expect(page.getByRole("cell", { name: initial.name, exact: true })).toBeVisible();
  state.failList = true;
  await page.getByRole("button", { name: "Actualizar", exact: true }).click();
  await expect(page.getByRole("main").getByRole("alert")).toContainText("No fue posible consultar el PUC");
  state.failList = false;
  await page.getByRole("button", { name: "Reintentar", exact: true }).click();
  await expect(page.getByRole("cell", { name: initial.name, exact: true })).toBeVisible();
});

test("nueva cuenta PUC permite elegir y guardar desde el alta su función financiera", async ({ page, baseURL }) => {
  const state = await openPuc(page, baseURL!);
  await page.getByRole("button", { name: "Nueva cuenta", exact: true }).click();
  const dialog = page.getByRole("dialog", { name: "Nueva cuenta PUC", exact: true });
  const selector = dialog.getByRole("combobox", { name: "Función financiera", exact: true });
  await expect(selector).toBeVisible();
  await expect(selector).toBeDisabled();
  await dialog.getByLabel("Código PUC", { exact: true }).fill("13300599");
  await dialog.getByLabel("Nombre", { exact: true }).fill("Anticipo nuevo de proveedor");
  await dialog.getByLabel("Tipo de cuenta", { exact: true }).click();
  await page.getByRole("option", { name: "Activo", exact: true }).click();
  await expect(selector).toBeDisabled();
  await dialog.getByLabel("Naturaleza del saldo", { exact: true }).click();
  await page.getByRole("option", { name: "Débito", exact: true }).click();
  await selector.click();
  await expect(page.getByRole("option", { name: "Cuenta por pagar", exact: true })).toHaveCount(0);
  await page.getByRole("option", { name: "Anticipo a proveedor", exact: true }).click();
  await expect(dialog.getByRole("checkbox", { name: "Exigir tercero en cada partida" })).toBeChecked();
  await dialog.getByRole("button", { name: "Crear cuenta", exact: true }).click();
  const row = page.getByRole("row").filter({ hasText: "Anticipo nuevo de proveedor" });
  await expect(row.getByRole("cell", { name: "Anticipo a proveedor", exact: true })).toBeVisible();
  expect(state.writes).toMatchObject([{ code: "13300599", allowsPosting: true, requiresParty: true,
    semantics: { balanceSide: "Debit", financialFunction: "SupplierAdvance" } }]);
});

test("el selector configura costo por distribuir y conserva el tercero", async ({ page, baseURL }) => {
  const account: AccountingAccount = { ...initial, code: "149805", accountType: "Asset", name: "Costos por distribuir",
    semantics: { financialFunction: "General", balanceSide: "Debit",
      businessId: null, bankAccountId: null, paymentMethodOptionId: null } };
  const state = await openPuc(page, baseURL!, true, account);
  await page.getByRole("cell", { name: account.name, exact: true }).click();
  const dialog = page.getByRole("dialog");
  const selector = dialog.getByRole("combobox", { name: "Función financiera", exact: true });
  await selector.click();
  await expect(page.getByRole("option", { name: "Cuenta por pagar", exact: true })).toHaveCount(0);
  await page.getByRole("option", { name: "Costo de compra por distribuir", exact: true }).click();
  await dialog.getByRole("checkbox", { name: "Exigir tercero en cada partida" }).check();
  await expect(selector).toHaveText("Costo de compra por distribuir");
  await dialog.getByRole("button", { name: "Guardar cambios" }).click();
  await expect(dialog).toHaveCount(0);
  expect(state.writes).toEqual([{ name: account.name, requiresParty: true, rowVersion: account.rowVersion,
    semantics: { balanceSide: "Debit", financialFunction: "UnallocatedPurchaseCost", bankAccountId: null, paymentMethodOptionId: null } }]);
});

for (const width of [390, 820, 1440]) {
  test(`un auxiliar de anticipos guarda su función y exige tercero a ${width} px`, async ({ page, baseURL }, info) => {
    const account: AccountingAccount = { ...initial, code: "13300501", accountType: "Asset", name: "Anticipo a comercializador",
      level: "Auxiliary", semantics: { financialFunction: "General", balanceSide: "Debit",
        businessId: null, bankAccountId: null, paymentMethodOptionId: null } };
    await page.setViewportSize({ width, height: 900 });
    const state = await openPuc(page, baseURL!, true, account);
    await page.getByRole("row").filter({ hasText: account.name }).getByRole("button", { name: "Editar" }).click();
    const dialog = page.getByRole("dialog", { name: "Editar cuenta PUC" });
    await dialog.getByRole("combobox", { name: "Función financiera", exact: true }).click();
    await expect(page.getByRole("option", { name: "Cuenta por pagar", exact: true })).toHaveCount(0);
    await page.getByRole("option", { name: "Anticipo a proveedor", exact: true }).click();
    await expect(dialog.getByRole("checkbox", { name: "Exigir tercero en cada partida" })).toBeChecked();
    await expect(dialog.getByRole("checkbox", { name: "Exigir tercero en cada partida" })).toBeDisabled();
    await expect(dialog.getByRole("button", { name: "Guardar cambios" })).toBeInViewport();
    await page.screenshot({ path: info.outputPath("puc-anticipo.png") });
    await dialog.getByRole("button", { name: "Guardar cambios" }).click();
    await expect(dialog).toHaveCount(0);
    expect(state.writes[0]).toMatchObject({ requiresParty: true, semantics: { financialFunction: "SupplierAdvance" } });
    await page.getByRole("combobox", { name: "Filtrar por función financiera" }).click();
    await page.getByRole("option", { name: "Anticipo a proveedor", exact: true }).click();
    await expect.poll(() => state.pages.at(-1)?.searchParams.get("financialFunction")).toBe("SupplierAdvance");
    await expect(page.getByRole("cell", { name: "Anticipo a proveedor", exact: true })).toBeVisible();
  });
}

test("el PUC de solo lectura no ofrece crear ni editar", async ({ page, baseURL }) => {
  await openPuc(page, baseURL!, false);
  await expect(page.getByRole("button", { name: "Nueva cuenta", exact: true })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Editar", exact: true })).toHaveCount(0);
  await page.getByRole("cell", { name: initial.name, exact: true }).click();
  await expect(page.getByRole("dialog")).toHaveCount(0);
});
