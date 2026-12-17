import { expect, test } from "@playwright/test";

test.describe("enterprise login experience", () => {
  test("shows the generic tenant prompt with the Auraly example", async ({ page }) => {
    await page.goto("/login");

    await expect(page.getByRole("heading", { name: "Bienvenido de vuelta" })).toBeVisible();
    await expect(page.getByText("Plataforma empresarial conectada")).toBeVisible();
    await expect(page.locator("#tenantKey")).toHaveAttribute("placeholder", "@auraly");
    await expect(page.locator("#tenantKey")).toBeEnabled();
    await expect(page.getByRole("button", { name: "Iniciar sesión" })).toBeVisible();
  });

  test("locks the tenant when the company link identifies it", async ({ page }) => {
    await page.goto("/login?tenant=%40auraly-demo");

    const tenantInput = page.locator("#tenantKey");
    await expect(tenantInput).toHaveValue("@auraly-demo");
    await expect(tenantInput).toBeDisabled();
    await expect(page.getByText("Empresa identificada")).toBeVisible();
    await expect(page.getByText("Este enlace ya está conectado con tu empresa.")).toBeVisible();
  });

  test("prefills the last company remembered on this device", async ({ page }) => {
    await page.goto("/login");
    await page.evaluate(() => localStorage.setItem("auraly:last-tenant-key", "@empresa-recordada"));
    await page.reload();

    await expect(page.locator("#tenantKey")).toHaveValue("@empresa-recordada");
    await expect(page.locator("#tenantKey")).toBeEnabled();
    await expect(page.getByText("Recordamos esta empresa en este dispositivo. Puedes cambiarla si lo necesitas.")).toBeVisible();
  });

  test("remembers the canonical company only after a successful login", async ({ page }) => {
    const user = {
      userId: "10000000-0000-0000-0000-000000000001",
      tenantId: "a0a10000-0000-0000-0000-000000000000",
      tenantKey: "@auraly",
      username: "admin",
      email: "admin@auraly.ai",
      firstName: "Administrador",
      lastName: "Auraly",
      avatarUrl: null,
      roles: [],
      permissions: [],
    };
    await page.route("**/api/auth/login", async (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify({ user }),
    }));
    await page.route("**/api/auth/me", async (route) => route.fulfill({
      status: 200,
      contentType: "application/json",
      body: JSON.stringify(user),
    }));
    await page.goto("/login");
    await page.locator("#tenantKey").fill("  @AURALY  ");
    await page.locator("#username").fill("admin");
    await page.locator("#password").fill("valid-password");
    await page.getByRole("button", { name: "Iniciar sesión" }).click();

    await expect.poll(() => page.evaluate(() => localStorage.getItem("auraly:last-tenant-key"))).toBe("@auraly");
  });
});

test.describe("login on a prepared register", () => {
  test("keeps login local when Edge is initially unavailable and recovers on submit", async ({ page }) => {
    let edgeReady = false;
    let cloudLogins = 0;
    let localLogins = 0;
    await page.route("**/api/auth/login", async (route) => {
      cloudLogins++;
      await route.abort();
    });
    await page.route("**/edge/v1/**", async (route) => {
      const headers = {
        "access-control-allow-origin": "*",
        "access-control-allow-methods": "GET, POST, OPTIONS",
        "access-control-allow-headers": "content-type,x-auraly-edge-session,x-auraly-user-session",
      };
      const request = route.request();
      if (request.method() === "OPTIONS") return route.fulfill({ status: 204, headers });
      if (!edgeReady) return route.fulfill({ status: 503, headers });
      if (request.url().endsWith("/health")) return route.fulfill({ headers, json: {
        status: "LoginRequired", identityReady: true, pointOfSaleMode: "DirectSale",
        businessName: "Caja de prueba", serverConnected: false,
      } });
      if (!request.url().endsWith("/auth/login")) return route.abort();
      localLogins++;
      return route.fulfill({ headers, json: {
        token: "synthetic-local-session", userId: "test-cashier", permissions: ["sales.create"],
      } });
    });
    await page.route("**/pos", (route) => route.fulfill({ body: "Punto de venta" }));

    await page.goto("/login#edgeToken=synthetic-launch-token");
    await expect(page.getByText("Servicio local no disponible", { exact: true })).toBeVisible();
    await page.getByLabel("Usuario", { exact: true }).fill("test-cashier");
    await page.getByLabel("Contraseña", { exact: true }).fill("test-password");
    const submit = page.getByRole("button", { name: "Iniciar sesión", exact: true });
    await submit.click();
    await expect(page.getByText("El servicio local aún no está disponible. Vuelve a intentar el acceso.")).toBeVisible();
    expect(cloudLogins).toBe(0);
    edgeReady = true;
    await submit.click();
    await expect(page).toHaveURL(/\/pos$/);
    expect(localLogins).toBe(1);
    expect(cloudLogins).toBe(0);
  });

  test("releases a local session that belongs to a different signed-in cloud user", async ({ page }) => {
    const cloudUser = { userId: "cloud-cashier", permissions: ["sales.create"], roles: ["Cajero"] };
    await page.addInitScript((user) => {
      if (location.pathname !== "/pos") return;
      localStorage.setItem("auth-state", JSON.stringify({ state: { isAuthenticated: true, user }, version: 0 }));
      localStorage.setItem("auraly.pos.user-session", "previous-user-session");
    }, cloudUser);
    const operationalRequests: string[] = [];
    let logoutRequests = 0;
    await page.route("**/edge/v1/**", async (route) => {
      const request = route.request();
      const action = new URL(request.url()).pathname;
      const headers = {
        "access-control-allow-origin": "*",
        "access-control-allow-headers": "content-type,x-auraly-edge-session,x-auraly-user-session",
      };
      if (request.method() === "OPTIONS") return route.fulfill({ status: 204, headers });
      if (action.endsWith("/auth/logout")) {
        logoutRequests++;
        return route.fulfill({ status: 204, headers });
      }
      if (action.endsWith("/health")) {
        const localUser = request.headers()["x-auraly-user-session"] ? "previous-admin" : null;
        return route.fulfill({ headers, json: {
          status: localUser ? "Ready" : "LoginRequired", identityReady: true,
          userId: localUser, userDisplayName: "Administrador anterior",
          businessName: "Caja de prueba", pointOfSaleMode: "DirectSale", serverConnected: true,
        } });
      }
      operationalRequests.push(action);
      return route.fulfill({ status: 500, headers });
    });

    await page.goto("/pos#edgeToken=synthetic-launch-token");
    await expect(page).toHaveURL(/\/login$/);
    await expect(page.getByText("Equipo preparado")).toBeVisible();
    expect(await page.evaluate(() => localStorage.getItem("auraly.pos.user-session"))).toBeNull();
    expect(logoutRequests).toBe(1);
    expect(operationalRequests).toEqual([]);
  });

  test("keeps the company hidden while identifying the register after returning to login", async ({ page }) => {
    let finishHealth!: () => void;
    const healthResponse = new Promise<void>((resolve) => { finishHealth = resolve; });
    await page.route("**/edge/v1/health", async (route) => {
      const headers = {
        "access-control-allow-origin": "*",
        "access-control-allow-headers": "content-type,x-auraly-edge-session,x-auraly-user-session",
      };
      if (route.request().method() === "OPTIONS") return route.fulfill({ status: 204, headers });
      await healthResponse;
      return route.fulfill({ headers, json: {
        status: "LoginRequired", identityReady: true, pointOfSaleMode: "DirectSale",
        businessName: "Caja de prueba", serverConnected: false,
      } });
    });
    const healthRequest = page.waitForRequest((request) =>
      request.url().endsWith("/edge/v1/health") && request.method() === "GET");
    const company = page.locator("#tenantKey");
    try {
      await page.goto("/login?redirect=%2Fpos#edgeToken=synthetic-launch-token");
      await healthRequest;
      await expect(company).toHaveCount(0);
      finishHealth();
      await expect(page.getByText("Equipo preparado")).toBeVisible();
      await expect(company).toHaveCount(0);
      await page.goto("/login?redirect=%2Fdashboard");
      await expect(page.getByText("Equipo preparado")).toBeVisible();
      await expect(company).toHaveCount(0);
      await page.goto("/login?cloud=1&redirect=%2Fdashboard");
      await expect(company).toBeVisible();
    } finally {
      finishHealth();
    }
  });

  for (const scenario of ["offline", "cloud failure", "invalid credentials"] as const) {
    test(`handles ${scenario} without offering local access prematurely`, async ({ page }) => {
      let finishCloud!: () => void;
      const cloudResponse = new Promise<void>((resolve) => { finishCloud = resolve; });
      await page.route("**/edge/v1/**", async (route) => {
        const headers = {
          "access-control-allow-origin": "*",
          "access-control-allow-methods": "GET, POST, OPTIONS",
          "access-control-allow-headers": "content-type,x-auraly-edge-session,x-auraly-user-session",
        };
        const request = route.request();
        if (request.method() === "OPTIONS") return route.fulfill({ status: 204, headers });
        const path = new URL(request.url()).pathname;
        if (path === "/edge/v1/health") return route.fulfill({ headers, json: {
          status: "LoginRequired", identityReady: true, pointOfSaleMode: "DirectSale",
          businessName: "Caja de prueba", serverConnected: scenario !== "offline",
        } });
        if (path !== "/edge/v1/auth/login") return route.abort();
        if (scenario === "invalid credentials") return route.fulfill({
          status: 401, headers, json: { code: "InvalidCredentials", detail: "Credenciales incorrectas" },
        });
        return route.fulfill({ headers, json: {
          token: "synthetic-local-session", userId: "test-cashier",
          permissions: ["sales.create", "sales.reports.read"],
        } });
      });
      await page.route("**/api/auth/login", async (route) => {
        await cloudResponse;
        await route.fulfill({ status: 503, json: { message: "Auraly Cloud no está disponible" } });
      });
      await page.route("**/pos", (route) => route.fulfill({ body: "Punto de venta" }));
      const localEntry = page.getByRole("button", { name: /facturación local|Punto de venta local/i });

      try {
        await page.goto("/login?tenant=%40auraly#edgeToken=synthetic-launch-token");
        await expect(page.getByText("Equipo preparado")).toBeVisible();
        await expect(localEntry).toHaveCount(0);
        await page.getByLabel("Usuario", { exact: true }).fill("test-cashier");
        await page.getByLabel("Contraseña", { exact: true }).fill("test-password");

        if (scenario === "cloud failure") {
          const cloudRequest = page.waitForRequest("**/api/auth/login");
          await page.getByRole("button", { name: "Iniciar sesión", exact: true }).click();
          await cloudRequest;
          await expect(page.getByRole("button", { name: "Iniciando sesión..." })).toBeDisabled();
          await expect(localEntry).toHaveCount(0);
          finishCloud();
          await page.getByRole("button", { name: "Entrar a Punto de venta local", exact: true }).click();
          await expect(page).toHaveURL(/\/pos$/);
        } else {
          await page.getByRole("button", { name: "Iniciar sesión", exact: true }).click();
          if (scenario === "offline") await expect(page).toHaveURL(/\/pos$/);
          else await expect(page.getByText("Credenciales incorrectas")).toBeVisible();
          await expect(localEntry).toHaveCount(0);
        }
      } finally {
        finishCloud();
      }
    });
  }
});
