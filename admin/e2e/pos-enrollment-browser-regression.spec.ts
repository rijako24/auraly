import { expect, test } from "@playwright/test";
import { paymentCatalogFixture } from "./support/payment-catalog";

test.use({ timezoneId: "Asia/Tokyo" });

test("enrolamiento se recupera en la misma pantalla sin filtrar la URL técnica", async ({ page, baseURL }) => {
  const now = new Date("2026-11-17T01:30:00Z");
  await page.clock.setFixedTime(now);
  const tenantId = "11111111-1111-1111-1111-111111111111";
  const businessId = "22222222-2222-2222-2222-222222222222";
  const warehouseId = "33333333-3333-3333-3333-333333333333";
  const userId = "44444444-4444-4444-4444-444444444444";
  const workSessionId = "55555555-5555-5555-5555-555555555555";
  const costCenterId = "99999999-9999-9999-9999-999999999999";
  const costCenter = { costCenterId, tenantId, code: "PRINCIPAL", name: "Operación principal", isActive: true };
  const user = {
    userId,
    tenantId,
    tenantKey: "TEST",
    username: "admin",
    firstName: "Admin",
    lastName: "Prueba",
    roles: ["ADMINISTRATOR"],
    permissions: [
      "sales.create",
      "pos.devices.enroll",
      "sales.returns.read",
      "sales.returns.create",
      "sales.returns.confirm",
    ],
  };
  const workspace = {
    businessId,
    warehouseId,
    businessName: "Sede prueba",
    warehouseName: "Principal",
    warehouseCode: "VEN",
    warehouseAllowsNegativeStockSales: false,
    hasActiveEdgeEnrollment: false,
    fiscalReadyForOnlineSales: false,
    hasDianDocumentQuota: false,
  };
  const draft = {
    draftId: "66666666-6666-6666-6666-666666666666",
    businessId,
    warehouseId,
    userId,
    workSessionId,
    status: "Active",
    version: 1,
    lines: [],
    untaxedAmount: 0,
    taxAmount: 0,
    payableAmount: 0,
  };
  let redeemed = false;
  let completed = false;
  let catalogPrepared = false;
  let workSessionOpened = false;
  let loggedOut = false;
  let redeemAttempts = 0;
  let completeCalls = 0;
  let workSessionCalls = 0;
  let cookieReturnCalls = 0;
  let authorizationCalls = 0;
  let cloudLoginCalls = 0;
  let localOrderReads = 0;
  let localPaymentReads = 0;
  let cloudPaymentReads = 0;
  const cashForm = paymentCatalogFixture().forms[0];

  await page.addInitScript(() => window.localStorage.setItem("auraly:last-tenant-key", "TEST"));

  await page.context().addCookies([{
    name: "auth_token",
    value: "e2e",
    url: baseURL!,
    httpOnly: true,
    sameSite: "Lax",
  }]);
  await page.addInitScript(({ tenantId, businessId, user }) => {
    localStorage.setItem("selected_tenant_id", tenantId);
    localStorage.setItem("selected_business_id", businessId);
    localStorage.setItem("auth-state", JSON.stringify({
      state: { isAuthenticated: true, user },
      version: 0,
    }));
  }, { tenantId, businessId, user });

  await page.route("http://127.0.0.1:47831/**", async (route) => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    if (path === "/edge/v1/enrollment/redeem") {
      redeemAttempts += 1;
      if (redeemAttempts === 1) {
        await route.fulfill({
          status: 502,
          contentType: "application/problem+json",
          body: JSON.stringify({
            detail: "Host desconocido. (api-auraly-dev-w5usmo6w.azurewebsites.net:443)",
          }),
        });
        return;
      }
      redeemed = true;
      await route.fulfill({ status: 200, contentType: "application/json", body: "{}" });
      return;
    }
    if (path === "/edge/v1/auth/complete-enrollment") {
      completed = true;
      completeCalls += 1;
      await route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify(localSession(false)),
      });
      return;
    }
    if (path === "/edge/v1/work-sessions/current") {
      workSessionOpened = true;
      workSessionCalls += 1;
      await route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify(localSession(true)),
      });
      return;
    }
    if (path === "/edge/v1/auth/logout") {
      loggedOut = true;
      await route.fulfill({ status: 200, contentType: "application/json", body: "{}" });
      return;
    }
    if (path === "/edge/v1/auth/login") {
      loggedOut = false;
      await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(localSession(false)) });
      return;
    }
    if (path === "/edge/v1/synchronization/refresh") {
      catalogPrepared = true;
      await route.fulfill({ status: 202, contentType: "application/json", body: "{}" });
      return;
    }
    if (path === "/edge/v1/health") {
      await route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({
          status: !redeemed ? "EnrollmentRequired" : !completed ? "IdentitySynchronizing" : !catalogPrepared ? "Synchronizing" : loggedOut ? "LoginRequired" : "Ready",
          initialEnrollmentSessionAvailable: redeemed && !completed,
          serverConnected: redeemed,
          pushConnected: redeemed,
          deviceSeriesCode: redeemed ? "07" : "",
          businessId: redeemed ? businessId : "",
          warehouseId: redeemed ? warehouseId : "",
          businessName: redeemed ? "Sede prueba" : "",
          timeZone: "America/Bogota",
          warehouseName: redeemed ? "Principal" : "",
          costCenterId: redeemed ? costCenterId : null,
          costCenterName: redeemed ? "PRINCIPAL · Operación principal" : null,
          warehouseAllowsNegativeStockSales: false,
          userDisplayName: completed && !loggedOut ? "Admin Prueba" : "",
          userId: completed && !loggedOut ? userId : null,
          workSessionId: workSessionOpened && !loggedOut ? workSessionId : null,
          deviceId: redeemed ? "77777777-7777-7777-7777-777777777777" : null,
          permissions: completed && !loggedOut ? [...user.permissions, "catalog.read", "orders.read", "orders.invoice"] : [],
          fiscalReady: false,
          fiscalWarnings: [],
          dianQuotaAvailable: null,
          identityReady: redeemed,
          catalogStatus: redeemed ? catalogPrepared ? "Ready" : "Bootstrapping" : "Empty",
          synchronizationInProgress: redeemed && !completed,
          automaticRetryScheduled: false,
          automaticRetryAttempt: 0,
          lastSynchronizationAt: completed ? new Date().toISOString() : null,
          lastSynchronizationFailed: completed && !catalogPrepared,
          pendingSynchronizationCount: 0,
          oldestPendingSynchronizationAt: null,
          lastSynchronizationError: completed && !catalogPrepared
            ? "No fue posible validar la página del catálogo."
            : null,
          catalogUpdatedAt: completed ? new Date().toISOString() : null,
          catalogProcessedProducts: catalogPrepared ? 1 : 0,
          catalogTotalProducts: redeemed ? 1 : 0,
          catalogProgressPercent: catalogPrepared ? 100 : redeemed ? 0 : null,
          preparationStage: catalogPrepared ? "Finalizing" : redeemed ? "Catalog" : "Identity",
          preparationCompletedSteps: catalogPrepared ? 2 : redeemed ? 1 : 0,
          preparationTotalSteps: 2,
          preparationCanResume: redeemed && !catalogPrepared,
          synchronizationStages: completed ? [] : ["usuarios y permisos"],
          failedSynchronizationStage: completed && !catalogPrepared ? "catálogo" : null,
        }),
      });
      return;
    }
    if (path === "/edge/v1/events") {
      await route.fulfill({
        status: 200,
        contentType: "text/event-stream",
        body: "event: state\ndata: ready\n\n",
      });
      return;
    }
    if (path === "/edge/v1/drafts/active") {
      await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(draft) });
      return;
    }
    if (path === "/edge/v1/temporaries") {
      await route.fulfill({ status: 200, contentType: "application/json", body: "[]" });
      return;
    }
    if (path === "/edge/v1/orders") {
      localOrderReads++;
      const parameters = new URL(route.request().url()).searchParams;
      expect(parameters.get("createdFrom")).toBe("2026-11-16T05:00:00.000Z");
      expect(parameters.get("createdTo")).toBe("2026-11-17T05:00:00.000Z");
      await route.fulfill({ json: { items: [], page: 1, pageSize: 25, totalCount: 0, totalPages: 0 } });
      return;
    }
    if (path === "/edge/v1/payment-methods") {
      localPaymentReads++;
      const parameters = new URL(route.request().url()).searchParams;
      if (localPaymentReads === 1) {
        expect(parameters.get("methodCode")).toBeNull();
        expect(parameters.get("excludeMethodCode")).toBe("Credit");
      } else expect(parameters.get("methodCode")).toBe("Cash");
      await route.fulfill({ json: { items: [cashForm], page: 1, pageSize: 10, totalCount: 1 } });
      return;
    }
    if (path === "/edge/v1/sales/next-number") {
      await route.fulfill({ status: 200, contentType: "application/json", body: "null" });
      return;
    }
    if (path === "/edge/v1/server-returns/search") {
      await route.fulfill({
        status: 200,
        contentType: "application/json",
        body: JSON.stringify({
          items: [{
            documentId: "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
            documentNumber: "VTA-EDGE-001",
            fiscalNumber: "CVI-EDGE-001",
            cufe: "CUDE-EDGE-001",
            issuedAt: "2026-09-15T14:00:00-05:00",
            customerId: null,
            customerName: "Consumidor final",
            customerIdentification: "222222222222",
            warehouseId,
            warehouseName: "Principal",
            totalAmount: 11_900,
            returnedAmount: 0,
            hasAvailableQuantity: true,
            fiscalStatus: "Accepted",
          }],
          page: 1,
          pageSize: 25,
          totalCount: 1,
          totalPages: 1,
        }),
      });
      return;
    }
    await route.fulfill({ status: 200, contentType: "application/json", body: "{}" });
  });

  await page.route("**/api/**", async (route) => {
    const path = new URL(route.request().url()).pathname;
    if (path.includes("/payment-methods")) cloudPaymentReads++;
    let body: unknown = {};
    if (path === "/api/auth/login") {
      cloudLoginCalls += 1;
      expect(route.request().postDataJSON()).toMatchObject({ tenantKey: "TEST", username: "admin", password: "prueba-local" });
      body = { user };
    }
    else if (path === "/api/auth/me") body = user;
    else if (path.endsWith("/workspace/bootstrap")) {
      body = {
        tenantId,
        tenantName: "Tenant prueba",
        userId,
        userDisplayName: "Admin Prueba",
        options: [workspace],
        canEnrollPosDevice: true,
        activeEnrolledDeviceCount: 0,
        maximumEnrolledDevices: 5,
      };
    } else if (path.endsWith("/accounting/cost-centers")) {
      body = { items: [costCenter], page: 1, pageSize: 1, totalCount: 1, totalPages: 1 };
    } else if (path === "/api/commerce/v1/pos/enrollments") {
      expect(route.request().postDataJSON()).toMatchObject({ costCenterId });
      authorizationCalls += 1;
      body = {
        enrollmentSessionId: "88888888-8888-8888-8888-888888888888",
        redemptionCode: "123456",
        expiresAt: new Date(now.getTime() + 60_000).toISOString(),
        workspace: { ...workspace, costCenterId, costCenterName: "PRINCIPAL · Operación principal" },
      };
    } else if (path === "/api/commerce/v1/sales-returns/sales") cookieReturnCalls += 1;
    await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
  });

  await page.goto("/pos#edgeToken=test-session-token-with-at-least-32-bytes");
  await expect(page.getByRole("heading", { name: "Prepara facturación" })).toBeVisible();
  await expect(page.getByRole("combobox", { name: "Centro de costo de facturación" })).toContainText(costCenter.name);
  await page.getByRole("checkbox").check();
  await page.getByRole("button", { name: "Continuar a ventas" }).click();

  await expect(page.getByRole("heading", { name: "No se pudo completar la preparación" })).toBeVisible();
  await expect(page.getByText(/azurewebsites|:443/i)).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Reintentar preparación" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Volver" })).toHaveCount(1);
  await expect(page.getByRole("button", { name: "Salir de Auraly" })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Repetir enrolamiento" })).toHaveCount(0);

  for (const width of [390, 768, 1024]) {
    await page.setViewportSize({ width, height: 720 });
    const panel = page.locator('[aria-live="polite"]').filter({ has: page.getByRole("heading", { name: "No se pudo completar la preparación" }) });
    const bounds = await panel.evaluate((element) => {
      const frame = element.getBoundingClientRect();
      const content = element.firstElementChild!.getBoundingClientRect();
      return { contained: content.top >= frame.top && content.bottom <= frame.bottom + 1,
        width: document.documentElement.scrollWidth, viewport: window.innerWidth };
    });
    expect(bounds.contained).toBe(true);
    expect(bounds.width).toBeLessThanOrEqual(bounds.viewport);
  }
  await page.setViewportSize({ width: 1440, height: 1000 });

  await page.getByRole("button", { name: "Reintentar preparación" }).click();
  await expect.poll(() => redeemAttempts).toBe(2);
  await expect.poll(() => completeCalls).toBe(1);
  await expect(page.getByRole("heading", { name: "No se pudo completar la preparación" })).toBeVisible();
  await expect(page.getByText("Productos y precios")).toBeVisible();
  await expect(page.getByRole("button", { name: "Volver" })).toHaveCount(1);
  await expect(page.getByRole("button", { name: "Salir de Auraly" })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Repetir enrolamiento" })).toHaveCount(0);

  await page.getByRole("button", { name: "Reintentar preparación" }).click();
  await expect(page).toHaveURL(/\/login(?:\?|$)/, { timeout: 15_000 });
  await expect.poll(() => loggedOut).toBe(true);
  expect(redeemAttempts).toBe(2);
  expect(completeCalls).toBe(1);
  expect(workSessionCalls).toBe(1);

  await page.reload();
  await expect(page).toHaveURL(/\/login(?:\?|$)/, { timeout: 15_000 });
  expect(completeCalls).toBe(1);
  expect(workSessionCalls).toBe(1);
  await page.goto("/pos#edgeToken=test-session-token-with-at-least-32-bytes");
  await expect(page).toHaveURL(/\/login(?:\?|$)/, { timeout: 15_000 });
  expect(authorizationCalls).toBe(1);
  await page.getByLabel("Usuario").fill("admin");
  await page.getByLabel("Contraseña", { exact: true }).fill("prueba-local");
  await page.getByRole("button", { name: "Iniciar sesión" }).click();
  await expect(page).toHaveURL(/\/dashboard\/sales-returns(?:#|$)/, { timeout: 15_000 });
  await page.goto("/pos");
  await expect(page.locator("#pos-scanner")).toBeEnabled({ timeout: 15_000 });
  expect(cloudLoginCalls).toBe(1);
  await page.getByRole("tab", { name: /^Pedidos/ }).click();
  await expect.poll(() => localOrderReads).toBeGreaterThan(0);
  await page.getByRole("button", { name: "Expandir", exact: true }).click();
  await page.getByRole("combobox", { name: "Forma de pago del lote" }).click();
  await expect(page.getByRole("option", { name: /Efectivo/ })).toBeVisible();
  await page.getByRole("option", { name: /Efectivo/ }).click();
  expect(localPaymentReads).toBe(1);
  expect(cloudPaymentReads).toBe(0);
  await page.getByRole("button", { name: "Cerrar pedidos", exact: true }).click();
  const returns = page.getByRole("button", { name: /Devoluciones/ });
  await expect(returns).toBeEnabled();
  await returns.click();
  await expect(page.getByRole("heading", { name: "Devoluciones de venta" })).toBeVisible();
  await expect(page.getByText("VTA-EDGE-001")).toBeVisible();
  expect(cookieReturnCalls).toBe(0);

  function localSession(opened: boolean) {
    return {
      sessionId: "99999999-9999-9999-9999-999999999999",
      workSessionId: opened ? workSessionId : "00000000-0000-0000-0000-000000000000",
      userId,
      username: "admin",
      displayName: "Admin Prueba",
      permissions: [
        "sales.create",
        "orders.read",
        "orders.invoice",
        "sales.returns.read",
        "sales.returns.create",
        "sales.returns.confirm",
        "catalog.read",
      ],
      expiresAt: new Date(now.getTime() + 86_400_000).toISOString(),
      token: "local-user-session",
    };
  }
});
