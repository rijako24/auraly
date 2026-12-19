import { expect, test, type Page } from "@playwright/test";

test.use({ hasTouch: true });

const tenantId = "11111111-1111-1111-1111-111111111111", businessId = "22222222-2222-2222-2222-222222222222";
const partyId = "44444444-4444-4444-4444-444444444444", accountId = "55555555-5555-5555-5555-555555555555";
const secondSiteId = "66666666-6666-6666-6666-666666666666";
const thirdSiteId = "77777777-7777-7777-7777-777777777777";
const accessRoles = [
  { roleId: "role-1", name: "Administrativo", isActive: true },
  { roleId: "role-2", name: "Transportador de entregas de la sede", isActive: true },
  { roleId: "role-platform", name: "Administrativo", isActive: true },
];

async function workspace(page: Page, baseURL: string, manageUsers = true, siteCount = 1, rejectRoleSave = false, taxRole?: "Supplier" | "Customer") {
  const permissions = [...(taxRole ? ["commerce.taxation.withholdings.manage","commerce.taxation.withholdings.view","customers.update","suppliers.update"] : []), "dashboard.read", "parties.read", "parties.update", "roles.read", "users.read",
    ...(manageUsers ? ["users.update", "users.create", "users.assign_role", "users.remove_role", "pos.approvals.manage_credential"] : [])];
  const user = { userId: "33333333-3333-3333-3333-333333333333", tenantId, username: "admin", firstName: "Prueba", lastName: "E2E", roles: ["Administrator"], permissions };
  await page.context().addCookies([{ name: "auth_token", value: "e2e", url: baseURL, httpOnly: true }]);
  await page.addInitScript(({ tenantId, businessId, user }) => {
    localStorage.setItem("selected_tenant_id", tenantId); localStorage.setItem("selected_business_id", businessId);
    localStorage.setItem("auraly:pwa-install-dismissed", "1");
    localStorage.setItem("auth-state", JSON.stringify({ state: { isAuthenticated: true, user }, version: 0 }));
  }, { tenantId, businessId, user });
  let username = "elias.beltran", writes = 0, searches = 0, identityWrites = 0, detailReads = 0, rowVersion = "AAAA";
  let releaseSearch!: () => void;
  const searchGate = new Promise<void>(resolve => { releaseSearch = resolve; });
  let releaseUser!: () => void;
  const userGate = new Promise<void>(resolve => { releaseUser = resolve; });
  const identity = { partyId, partyType: "NaturalPerson", identificationCountryId: null, identificationTypeCode: "CC", identification: "100000001", displayName: "Elías Beltrán", firstName: "Elías", lastName: "Beltrán", email: "elias@example.test", phone: "3000000000", roles: [taxRole ?? "User"], sites: [], primarySite: null, isActive: true, completionStatus: "Complete", rowVersion: "AAAA", userId: accountId };
  const sites = [{ businessId, name: "Sede principal" }, { businessId: secondSiteId, name: "Sede norte" },
    { businessId: thirdSiteId, name: "Sede sur" }].slice(0, siteCount);
  let grants = [{ roleId: "role-1", roleName: "Administrativo", businessId }];
  let created: unknown, accountReads = 0;
  const roleWrites: unknown[] = [];
  const account = () => ({ userId: accountId, username, email: identity.email, firstName: identity.firstName,
    lastName: identity.lastName, isActive: true, createdAt: "2026-01-01T00:00:00Z", roles: grants });
  await page.route("**/api/**", async route => {
    const url = new URL(route.request().url()), path = url.pathname;
    let body: unknown = [];
    if (path.endsWith("/auth/me")) body = user;
    else if (path.endsWith("/execution-context/tenants")) body = [{ tenantId, name: "Auraly" }];
    else if (path.endsWith("/execution-context/businesses")) body = sites.map(site => ({ ...site, tenantId, timeZone: "America/Bogota" }));
    else if (path.endsWith("/execution-context/access")) body = { tenantId, businessId, roles: user.roles, permissions };
    else if (path.endsWith("/reference-options/party-role")) body = [{ id: "user-role", code: "User", label: "Usuario" }];
    else if (path.endsWith(`/pos/approvals/users/${accountId}/supervisor-credential`)) body = { isConfigured: true, validUntil: null };
    else if (path.endsWith("/users/access-role-options")) body = accessRoles.map(role => {
      const isPlatform = role.roleId === "role-platform";
      const authorizedSites = isPlatform ? [] : sites.filter(site =>
        role.roleId === "role-1" || site.businessId === secondSiteId).map(site => site.businessId);
      return { ...role, isPlatform, createAt: authorizedSites, assignAt: authorizedSites,
        removeAt: authorizedSites, canRemoveTenantWide: role.roleId === "role-1" };
    });
    else if (path.endsWith(`/users/${accountId}/roles`) && route.request().method() === "PUT") {
      const changes = route.request().postDataJSON();
      roleWrites.push(changes);
      if (rejectRoleSave) return route.fulfill({ status: 403, json: {
        status: 403, title: "El rol incluye permisos que no puedes delegar en esa sede.",
      } });
      const removed = changes.remove as { roleId: string; businessId: string }[];
      grants = grants.filter(grant => !removed.some(item => item.roleId === grant.roleId && item.businessId === grant.businessId));
      grants.push(...changes.add.map((grant: { roleId: string; businessId: string }) => (
        { ...grant, roleName: accessRoles.find(role => role.roleId === grant.roleId)?.name })));
      body = account();
    }
    else if (path.endsWith("/roles")) body = { items: accessRoles, totalCount: accessRoles.length, page: 1, pageSize: 100 };
    else if (path.endsWith("/users") && route.request().method() === "POST") {
      created = route.request().postDataJSON(); body = account();
    }
    else if (path.endsWith(`/users/${accountId}`) && route.request().method() === "GET") {
      accountReads++; body = account();
    }
    else if (path.endsWith(`/users/${accountId}`) && route.request().method() === "PUT") {
      const value = route.request().postDataJSON().username;
      if (value === "ocupado") return route.fulfill({ status: 409, json: { detail: "El nombre de usuario ya está en uso.", message: "El nombre de usuario ya está en uso." } });
      writes++; await userGate; username = value; body = { userId: accountId, username };
    }
    else if (path.endsWith(`/parties/${partyId}`)) {
      if (route.request().method() === "PUT") {
        if (route.request().postDataJSON().rowVersion !== rowVersion) return route.fulfill({ status: 409, json: { detail: "El tercero cambió. Recarga sus datos." } });
        identityWrites++; rowVersion = `VERSION-${identityWrites}`;
      } else detailReads++;
      body = { ...identity, rowVersion,
        customer: taxRole === "Customer" ? {customerId:accountId,isActive:true,requiresElectronicInvoice:false} : null,
        supplier: taxRole === "Supplier" ? {supplierId:accountId,isActive:true,defaultPaymentDueDays:30} : null,
        seller: null, carrier: null, employee: null, user: taxRole ? null : account() };
    }
    else if (path.endsWith("/commerce/v1/parties")) {
      if (url.searchParams.get("search")) { searches++; await searchGate; }
      body = { items: [identity], page: 1, pageSize: 25, totalCount: 1, totalPages: 1 };
    }
    await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
  });
  return { releaseSearch, releaseUser, writes: () => writes, searches: () => searches, identityWrites: () => identityWrites,
    detailReads: () => detailReads, created: () => created, roleWrites: () => roleWrites, accountReads: () => accountReads };
}

for (const siteCount of [2, 3]) {
  test(`crear usuario muestra las ${siteCount} sedes autorizadas y guarda las marcadas`, async ({ page, baseURL }) => {
    const workspaceState = await workspace(page, baseURL!, true, siteCount);
    await page.goto("/dashboard/users/new?name=Elena+Torres&email=elena@example.test");
    await page.getByRole("textbox", { name: "Usuario", exact: true }).fill("elena.torres");
    await page.getByLabel("Contraseña de acceso y modo sin conexión POS").fill("Clave-prueba-2026!");
    await expect(page.getByRole("checkbox", { name: /Administrativo · Plataforma/ })).toBeDisabled();
    await page.getByRole("checkbox", { name: "Administrativo", exact: true }).check();
    const sites = page.getByRole("group", { name: "Sedes con acceso", exact: true });
    await expect(sites.getByRole("checkbox")).toHaveCount(siteCount);
    await page.getByRole("button", { name: "Crear Usuario" }).click();
    await expect(page.getByRole("alert").filter({ hasText: "Selecciona al menos un rol y una sede." })).toBeVisible();
    await sites.getByRole("checkbox", { name: "Sede norte" }).check();
    await page.getByRole("button", { name: "Crear Usuario" }).click();
    await expect.poll(workspaceState.created).toMatchObject({ roles: [{ roleId: "role-1", businessId: secondSiteId }] });
  });
}

test("el acceso editado en Usuarios y Terceros usa el mismo comando", async ({ page, baseURL }) => {
  const workspaceState = await workspace(page, baseURL!, true, 2);
  await page.goto(`/dashboard/users/${accountId}`);
  await page.getByRole("tab", { name: "Roles" }).click();
  await page.getByRole("checkbox", { name: "Sede norte" }).check();
  await page.getByRole("button", { name: "Guardar acceso" }).click();
  await expect(page.getByRole("button", { name: "Guardar acceso" })).toBeDisabled();
  expect(workspaceState.accountReads()).toBe(1);
  await page.goto("/dashboard/parties");
  await page.getByRole("button", { name: "Editar", exact: true }).first().click();
  const dialog = page.getByRole("dialog");
  await dialog.getByRole("tab", { name: /^Usuario/ }).click();
  await expect(dialog.getByRole("checkbox", { name: "Sede norte" })).toBeChecked();
  await dialog.getByRole("checkbox", { name: "Sede principal" }).uncheck();
  await dialog.getByRole("button", { name: "Guardar tercero", exact: true }).click();
  await expect.poll(workspaceState.roleWrites).toEqual([
    { add: [{ roleId: "role-1", businessId: secondSiteId }], remove: [] },
    { add: [], remove: [{ roleId: "role-1", businessId }] },
  ]);
});

test("muestra roles asignados y guarda las sedes de varios roles de forma independiente en móvil", async ({ page, baseURL }, info) => {
  await page.setViewportSize({ width: 390, height: 844 });
  const state = await workspace(page, baseURL!, true, 2);
  await page.goto("/dashboard/parties");
  await page.getByRole("button", { name: "Editar", exact: true }).first().click();
  const dialog = page.getByRole("dialog");
  await dialog.getByRole("tab", { name: /^Usuario/ }).click();
  const roles = dialog.getByRole("tablist", { name: "Roles para administrar sedes" });
  const administrative = roles.getByRole("tab", { name: "Administrativo Asignado", exact: true });
  const platform = roles.getByRole("tab", { name: "Administrativo · Plataforma", exact: true });
  const delivery = roles.getByRole("tab", { name: /^Transportador de entregas de la sede/ });
  const primary = dialog.getByRole("checkbox", { name: "Sede principal" });
  const north = dialog.getByRole("checkbox", { name: "Sede norte" });

  await expect(administrative).toHaveAttribute("aria-selected", "true");
  await expect(administrative.getByText("Asignado")).toBeVisible();
  await expect(delivery.getByText("Asignado")).toHaveCount(0);
  await expect(roles).toBeVisible();
  expect(await roles.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
  await platform.tap();
  await expect(platform).toHaveAttribute("aria-selected", "true");
  await expect(dialog.getByText("Para asignar este rol necesitas autorización para delegar permisos de plataforma.")).toBeVisible();
  await expect(primary).toBeDisabled();
  await expect(north).toBeDisabled();
  const content = await dialog.getByRole("region", { name: "Datos del tercero" }).boundingBox();
  const actions = await dialog.getByRole("group", { name: "Acciones del tercero" }).boundingBox();
  expect(content!.y + content!.height).toBeLessThanOrEqual(actions!.y);
  await dialog.screenshot({ path: info.outputPath("roles-plataforma-movil.png") });
  await delivery.tap();
  await expect(delivery).toHaveAttribute("aria-selected", "true");
  await expect(administrative.getByText("Asignado")).toBeVisible();
  await expect(primary).not.toBeChecked();
  await expect(primary).toBeDisabled();
  await expect(dialog.getByRole("checkbox", { name: "Sede sur" })).toHaveCount(0);
  await north.tap();
  await expect(north).toBeChecked();
  await expect(delivery.getByText("Asignado")).toBeVisible();
  await administrative.tap();
  await expect(primary).toBeChecked();
  await expect(north).not.toBeChecked();

  await dialog.getByRole("button", { name: "Guardar tercero", exact: true }).click();
  await expect.poll(state.roleWrites).toEqual([{ add: [{ roleId: "role-2", businessId: secondSiteId }], remove: [] }]);
  await delivery.tap();
  await expect(north).toBeChecked();
});

test("muestra el motivo del servidor si el permiso cambia antes de guardar el tercero", async ({ page, baseURL }) => {
  const state = await workspace(page, baseURL!, true, 2, true);
  await page.goto("/dashboard/parties");
  await page.getByRole("button", { name: "Editar", exact: true }).first().click();
  const dialog = page.getByRole("dialog");
  await dialog.getByRole("tab", { name: /^Usuario/ }).click();
  await dialog.getByRole("checkbox", { name: "Sede norte" }).check();
  await dialog.getByRole("button", { name: "Guardar tercero", exact: true }).click();
  await expect(page.getByText("El rol incluye permisos que no puedes delegar en esa sede.")).toBeVisible();
  expect(state.roleWrites()).toHaveLength(1);
  expect(state.identityWrites()).toBe(1);
  await expect(dialog.getByRole("checkbox", { name: "Sede principal" })).toBeChecked();
  await dialog.getByRole("button", { name: "Cancelar", exact: true }).click();
  await dialog.getByRole("button", { name: "Editar información", exact: true }).click();
  await dialog.getByRole("tab", { name: /^Usuario/ }).click();
  await expect(dialog.getByRole("checkbox", { name: "Sede norte" })).not.toBeChecked();
});

test("la ficha conserva los roles visibles y bloquea cambios si no puede consultar los permisos", async ({ page, baseURL }) => {
  await workspace(page, baseURL!, true, 2);
  let available = false;
  await page.route("**/users/access-role-options?**", route => available
    ? route.fallback()
    : route.fulfill({ status: 503, json: { status: 503, title: "Servicio temporalmente no disponible" } }));
  await page.goto("/dashboard/parties");
  await page.getByRole("button", { name: "Editar", exact: true }).first().click();
  const dialog = page.getByRole("dialog");
  await dialog.getByRole("tab", { name: /^Usuario/ }).click();
  await expect(dialog.getByRole("alert")).toContainText("No se pudo consultar en qué sedes puedes cambiar los roles.");
  const primary = dialog.getByRole("checkbox", { name: "Sede principal" });
  const north = dialog.getByRole("checkbox", { name: "Sede norte" });
  await expect(primary).toBeChecked();
  await expect(primary).toBeDisabled();
  await expect(north).toBeDisabled();
  available = true;
  await dialog.getByRole("button", { name: "Reintentar" }).click();
  await expect(north).toBeEnabled();
  await expect(primary).toBeChecked();
});

for (const width of [1366, 390]) {
  test(`tercero muestra y guarda el nombre de usuario sin cambiar contraseña ${width}`, async ({ page, baseURL }, info) => {
    await page.setViewportSize({ width, height: 844 });
    const state = await workspace(page, baseURL!);
    await page.goto("/dashboard/parties");
    await page.getByRole("button", { name: "Editar", exact: true }).first().click();
    const dialog = page.getByRole("dialog");
    await dialog.getByRole("tab", { name: /^Usuario/ }).click();
    const username = dialog.getByLabel("Nombre de usuario", { exact: true });
    await expect(dialog.getByRole("heading", { name: "Clave de autorización", exact: true })).toBeVisible();
    await expect(dialog.getByText(/independiente de la contraseña de acceso y se puede revocar/)).toBeVisible();
    await expect(dialog.getByRole("button", { name: "Revocar al guardar" })).toBeVisible();
    await expect(dialog.getByLabel("Nueva clave", { exact: true })).toBeEditable();
    await expect(dialog.getByLabel("Confirmar clave", { exact: true })).toBeEditable();
    await expect(dialog.getByRole("combobox", { name: "Vigencia" })).toBeEnabled();
    await expect(username).toHaveValue("elias.beltran");
    await username.fill(" ");
    await dialog.getByRole("button", { name: "Guardar tercero", exact: true }).click();
    await expect(dialog.getByRole("alert")).toHaveText("El nombre de usuario debe tener entre 1 y 100 caracteres.");
    expect(state.identityWrites()).toBe(0); expect(state.writes()).toBe(0);
    await username.fill("ocupado");
    await dialog.getByRole("button", { name: "Guardar tercero", exact: true }).click();
    await expect(dialog.getByRole("alert")).toHaveText("El nombre de usuario ya está en uso.");
    await expect(dialog.getByRole("button", { name: "Guardar tercero", exact: true })).toBeEnabled();
    expect(state.detailReads()).toBe(2); expect(state.identityWrites()).toBe(1);
    await username.fill("elias.transporte");
    await page.screenshot({ path: info.outputPath(`party-username-${width}.png`) });
    expect(await dialog.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
    await dialog.getByRole("button", { name: "Guardar tercero", exact: true }).click();
    try {
      await expect(username).toBeDisabled();
      await expect(dialog.getByRole("button", { name: "Guardando...", exact: true })).toBeDisabled();
    } finally { state.releaseUser(); }
    await expect(username).toHaveValue("elias.transporte");
    await expect(username).toHaveAttribute("readonly", "");
    expect(state.writes()).toBe(1);
    expect(state.identityWrites()).toBe(2); expect(state.detailReads()).toBe(3);
  });

  test(`la búsqueda mantiene el indicador centrado durante toda la animación ${width}`, async ({ page, baseURL }, info) => {
    await page.setViewportSize({ width, height: 844 });
    const state = await workspace(page, baseURL!);
    await page.goto("/dashboard/parties");
    const input = page.getByPlaceholder(/Nombre, documento, correo o/);
    await expect(page.getByText("Elías Beltrán", { exact: true })).toBeVisible();
    await input.fill("Beltrán");
    const spinner = page.getByLabel("Buscando", { exact: true });
    await expect(spinner).toBeVisible();
    try {
      const offsets = await spinner.evaluate(async element => {
        const input = element.closest("label")!.querySelector("input")!;
        const samples: number[] = [];
        for (let index = 0; index < 40; index++) {
          await new Promise(requestAnimationFrame);
          const icon = element.getBoundingClientRect(), box = input.getBoundingClientRect();
          samples.push(icon.y + icon.height / 2 - box.y - box.height / 2);
        }
        return samples;
      });
      await info.attach("spinner-position", { body: JSON.stringify(offsets), contentType: "application/json" });
      expect(Math.max(...offsets.map(Math.abs))).toBeLessThanOrEqual(1);
      expect(state.searches()).toBe(1);
    } finally { state.releaseSearch(); }
    await expect(spinner).toBeHidden();
  });
}

test("sin permiso de usuarios el nombre es visible pero no editable", async ({ page, baseURL }) => {
  await workspace(page, baseURL!, false);
  await page.goto("/dashboard/parties");
  await page.getByRole("button", { name: "Editar", exact: true }).first().click();
  await page.getByRole("tab", { name: /^Usuario/ }).click();
  await expect(page.getByLabel("Nombre de usuario", { exact: true })).toHaveValue("elias.beltran");
  await expect(page.getByLabel("Nombre de usuario", { exact: true })).toHaveAttribute("readonly", "");
});

for (const role of ["Supplier", "Customer"] as const) {
  test(`la ficha de tercero guarda la retención y el auxiliar de ${role}`, async ({page,baseURL}, info) => {
    await page.setViewportSize({ width: role === "Supplier" ? 390 : 1366, height: 844 });
    await workspace(page, baseURL!, true, 1, false, role);
    let saved: unknown;
    await page.route("**/api/**", async route => {
      const path = new URL(route.request().url()).pathname;
      const send = (json: unknown) => route.fulfill({ json });
      if (path.endsWith("/reference-options/party-role"))
        return send([{ id:accountId, code:role, label:role==="Supplier" ? "Proveedor" : "Cliente" }]);
      if (path.endsWith("/reference-options/accounting-withholding-kind"))
        return send([{code:"IncomeTax",label:"Retención en la fuente"}]);
      if (path.endsWith("/reference-options/counterparty-withholding-mode"))
        return send([{code:"Always",label:"Permanente"},{code:"AboveBase",label:"Supera la base"}]);
      if (path.endsWith("/withholding-rules"))
        return send([{ruleId:partyId, version:1, kind:"IncomeTax", name:"Servicios", isActive:true, rate:4,
          purchaseAccountId:accountId,purchaseAccountCode:"236525",saleAccountId:businessId,saleAccountCode:"135515"}]);
      if (path.endsWith("/counterparty-profiles/"+accountId)) {
        if (route.request().method()==="PUT") saved = route.request().postDataJSON();
        return send(saved ?? {businessId,counterpartyId:accountId,responsibilities:[],withholdings:[]});
      }
      if (path.endsWith("/customer-pricing-options")) return send({priceChannels:[]});
      if (path.endsWith("/credit-terms") || path.endsWith("/credit-policy"))
        return send({allowsCreditSales:false,customerId:accountId});
      await route.fallback();
    });
    await page.goto("/dashboard/parties");
    await page.getByRole("button", { name: "Editar", exact: true }).first().click();
    const dialog = page.getByRole("dialog");
    await dialog.getByRole("tab", { name: role==="Supplier" ? /^Proveedor/ : /^Cliente/ }).click();
    await dialog.getByRole("combobox",{name:"Retención en la fuente", exact:true}).click({timeout:12000});
    await page.getByRole("option",{name:"Permanente"}).click();
    const account = dialog.getByRole("combobox",{name:"Cuenta de Retención en la fuente"});
    await account.click();
    await page.getByRole("option",{name:role==="Supplier" ? /236525/ : /135515/}).click();
    await account.scrollIntoViewIfNeeded();
    await page.screenshot({path:info.outputPath("perfil-"+role+".png")});
    await dialog.getByRole("button",{name:"Guardar tercero",exact:true}).click();
    await expect.poll(()=>saved).toMatchObject({counterpartyId:accountId,withholdings:[
      {kind:"IncomeTax",mode:"Always",ruleId:partyId},
    ]});
  });
}
