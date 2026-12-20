import { paymentCatalogFixture } from "./support/payment-catalog";
import { expect, test, type Route } from "@playwright/test";

for (const scenario of [
  { direction: "receivable", shortcut: "Control+f", role: "Customer", dialog: "Abono a cartera", invoicePath: "/pos/receivables", confirmationPath: "/pos/receivable-payments/confirm", documentNumber: "ABO-001" },
  { direction: "payable", shortcut: "Control+g", role: "Supplier", dialog: "Pago a proveedores", invoicePath: "/pos/payables", confirmationPath: "/pos/payable-payments/confirm", documentNumber: "PGP-001" },
] as const) for (const mode of ["web", "instalado en línea", "enrolado"] as const) for (const printOption of [
  { label: "Predeterminado", button: null, format: "HalfLetter" },
  { label: "Sin imprimir", button: "Sin imprimir", format: null },
  { label: "Tirilla", button: "Tirilla", format: "Receipt" },
  { label: "Media carta", button: "Media carta", format: "HalfLetter" },
  { label: "Oficio", button: "Oficio", format: "HalfLegal" },
  { label: "Carta", button: "Carta", format: "Letter" },
  ...(scenario.direction === "receivable"
    ? [{ label: "Reintento de un abono anterior al selector", button: "Sin imprimir", format: null }]
    : []),
] as const) {
  test(`${scenario.dialog} en POS ${mode} · ${printOption.label}`, async ({ page, baseURL }, info) => {
    const installed = mode !== "web";
    const prepared = mode === "enrolado";
    const mobile = printOption.label === "Sin imprimir";
    const changeDate = scenario.direction === "receivable" && printOption.label === "Tirilla";
    const legacyRetry = printOption.label === "Reintento de un abono anterior al selector";
    const mixed = printOption.label === "Oficio";
    await page.clock.setFixedTime(new Date("2026-12-17T02:30:00Z"));
    await page.setViewportSize(mobile ? { width: 390, height: 844 }
      : changeDate ? { width: 820, height: 1024 } : { width: 1366, height: 768 });
    const defaultFormat = printOption.label === "Predeterminado" ? "HalfLetter" : "Receipt";
    const tenantId = "11111111-1111-1111-1111-111111111111";
    const businessId = "22222222-2222-2222-2222-222222222222";
    const warehouseId = "33333333-3333-3333-3333-333333333333";
    const partyId = "44444444-4444-4444-4444-444444444444";
    const invoiceId = "55555555-5555-5555-5555-555555555555";
    const paymentId = "66666666-6666-6666-6666-666666666666";
    const workSessionId = "88888888-8888-8888-8888-888888888888";
    const originalPaidAt = "2026-12-16T21:00:00.000Z";
    const permissions = ["pos.sales.create", "pos.receivables.payments.create", "pos.payables.payments.create"];
    const user = { userId: "77777777-7777-7777-7777-777777777777", tenantId, tenantKey: "TEST",
      username: "cajero", firstName: "Laura", lastName: "Prueba", roles: [], permissions };
    const workspace = { businessId, warehouseId, businessName: "Sede prueba", warehouseName: "Principal",
      warehouseCode: "B01", warehouseAllowsNegativeStockSales: true, hasActiveEdgeEnrollment: false,
      costCenterId: "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", costCenterName: "Operación principal", timeZone: "America/Bogota" };
    await page.context().addCookies([{ name: "auth_token", value: "e2e", url: baseURL!, httpOnly: true, sameSite: "Lax" }]);
    await page.addInitScript(({ tenantId, businessId, warehouseId, user, installed, defaultFormat }) => {
      localStorage.setItem("selected_tenant_id", tenantId);
      localStorage.setItem("selected_business_id", businessId);
      localStorage.setItem("auth-state", JSON.stringify({ state: { isAuthenticated: true, user }, version: 0 }));
      localStorage.setItem(`auraly.pos.sales-workspace:${tenantId}:${user.userId}`, `${businessId}:${warehouseId}`);
      localStorage.setItem("auraly.printing.configuration.v1", JSON.stringify({ posOutputFormat: defaultFormat }));
      if (installed) sessionStorage.setItem("auraly.pos.edge-token", "e2e-edge");
    }, { tenantId, businessId, warehouseId, user, installed, defaultFormat });
    if (legacyRetry) {
      const cash = paymentCatalogFixture().forms[0];
      const fingerprint = JSON.stringify({
        direction: scenario.direction, businessId, partyId, workSessionId,
        allocations: [{ id: invoiceId, amount: 125000 }], discountDecisions: {},
        tenders: [{ methodCode: "Cash", paymentMethodId: cash.paymentMethodId, paymentMethodVersion: cash.version,
          paymentMethodCode: cash.code, paymentMethodName: cash.name, accountId: cash.accountId, amount: 125000,
          reference: null, cardFranchiseCode: null, approvalNumber: null, bankAccountId: null, notes: null,
          tenderedAmount: 125000 }],
        costCenterId: workspace.costCenterId,
      });
      await page.addInitScript(({ key, value }) => sessionStorage.setItem(key, value), {
        key: `portfolio-payment:${scenario.direction}:${businessId}:${workSessionId}`,
        value: JSON.stringify({ fingerprint, paymentId, paidAt: originalPaidAt, sessionId: workSessionId }),
      });
    }

    let renderBody: { format: string; receipt: { direction: string; documentNumber: string; nit: string; responsibleName: string; allocations: Array<{ documentNumber: string }> } } | null = null;
    let localPrint: { direction: string; documentNumber: string; partyIdentification: string; allocations: Array<{ documentNumber: string }> } | null = null;
    let localPrintCount = 0;
    let localPrintFormat: string | null = null;
    const edgePaths: string[] = [];
    const renderGate: { release?: () => void } = {};
    let confirmCount = 0;
    let confirmation: { paymentId: string; paidAt: string; paidOn?: string } | undefined;
    let confirmationKey: string | null = null;
    let paymentDetailReads = 0;
    let configurationReads = 0;
    const handle = async (route: Route) => {
      const path = new URL(route.request().url()).pathname;
      const edge = path.startsWith("/edge/v1/");
      if (edge) edgePaths.push(`${route.request().method()} ${path}`);
      const headers: Record<string, string> = edge ? {
        "Access-Control-Allow-Origin": new URL(baseURL!).origin,
        "Access-Control-Allow-Credentials": "true",
        "Access-Control-Allow-Headers": "Content-Type,X-Auraly-Edge-Session,X-Auraly-User-Session,Idempotency-Key",
        "Access-Control-Allow-Methods": "GET,POST,OPTIONS",
      } : {};
      if (route.request().method() === "OPTIONS")
        return route.fulfill({ status: 204, headers });
      let body: unknown = [];
      if (edge && path.endsWith("/health")) body = prepared
        ? { ...workspace, status: "Ready", identityReady: true, userId: user.userId, userDisplayName: "Laura Prueba",
          workSessionId, permissions, catalogStatus: "Ready", serverConnected: true, pushConnected: true,
          fiscalReady: true, fiscalWarnings: [], deviceSeriesCode: "01" }
        : { status: "EnrollmentRequired", identityReady: false };
      else if (edge && path.endsWith("/configuration/printers"))
        body = { configuration: { posOutputFormat: defaultFormat, posPrinterName: "Impresora facturas",
            templateRoutes: ["Receipt", "HalfLetter", "HalfLegal", "Letter"].map(format =>
              ({ documentType: "SalesInvoice", format, printerName: `Impresora ${format}` })) },
            installedPrinters: ["Impresora facturas"] };
      else if (edge && path.endsWith("/print/portfolio-payment")) {
        localPrintCount++;
        localPrintFormat = new URL(route.request().url()).searchParams.get("format");
        localPrint = route.request().postDataJSON();
        return route.fulfill({ status: 204, headers });
      }
      else if (path === "/api/auth/me") body = user;
      else if (path.endsWith("/execution-context/tenants")) body = [{ tenantId, name: "Pruebas" }];
      else if (path.endsWith("/execution-context/businesses")) body = [{ tenantId, businessId, name: "Sede prueba", timeZone: "America/Bogota" }];
      else if (path.endsWith("/execution-context/access")) body = { tenantId, businessId, roles: [], permissions };
      else if (path.endsWith("/workspace/bootstrap")) body = { tenantId, tenantName: "Empresa prueba", userId: user.userId,
        userDisplayName: "Laura Prueba", options: [workspace], canEnrollPosDevice: false,
        activeEnrolledDeviceCount: 0, maximumEnrolledDevices: 0 };
      else if (path.endsWith("/workspace/options")) body = [workspace];
      else if (path.endsWith("/workspace/select")) body = workspace;
      else if (path.endsWith("/work-sessions/current")) body = { workSessionId };
      else if (path.endsWith("/drafts/active")) body = { draftId: edge ? { value: "draft" } : "draft", ...workspace,
        userId: user.userId, workSessionId,
        status: "Active", version: 1, lines: [], charges: [], untaxedAmount: 0, taxAmount: 0, payableAmount: 0 };
      else if (path.endsWith(edge ? "/portfolio/parties" : "/parties/role-options")) body = { items: [{ role: scenario.role, roleId: partyId,
        partyId, displayName: "Tercero prueba", identification: "1001" }], page: 1, totalPages: 1, totalCount: 1 };
      else if (path.endsWith(edge ? scenario.invoicePath.replace("/pos/", "/portfolio/") : scenario.invoicePath)) body = { items: [{
        ...(scenario.direction === "receivable" ? { receivableId: invoiceId } : { payableId: invoiceId }),
        documentNumber: "FV-001", dueDate: "2026-10-01T12:00:00-05:00", outstandingAmount: 125000,
        issuedOn: "2026-09-01", originalAmount: 150000, paidAmount: 25000, adjustmentAmount: 0,
        observation: "Documento para pago de prueba",
        currencyCode: "COP", isOverdue: false }], page: 1, pageSize: 20, totalPages: 1, totalCount: 1,
        totalOutstanding: 125000, totalOverdue: 0,
        currencyTotals: [{ currencyCode: "COP", outstandingAmount: 125000, overdueAmount: 0 }] };
      else if (path.endsWith("/reference-options/payment-method")) body = [
        { id: "cash", code: "Cash", label: "Efectivo", sortOrder: 1 },
        { id: "transfer", code: "Transfer", label: "Transferencia", sortOrder: 2 },
      ];
      else if (path.endsWith(edge ? "/portfolio/settlement-configuration" : "/pos/settlement-configuration")) {
        configurationReads++;
        body = { isAccountingEnabled: false, bankAccounts: [], paymentMethods: paymentCatalogFixture({}, scenario.direction === "payable") };
      }
      else if (path.endsWith(edge ? scenario.confirmationPath.replace("/pos/", "/portfolio/").replace("/confirm", "") : scenario.confirmationPath)) {
        expect(edge).toBe(prepared);
        confirmCount++;
        confirmation = route.request().postDataJSON();
        confirmationKey = await route.request().headerValue("idempotency-key");
        body = { paymentId, documentNumber: scenario.documentNumber,
          accountingJobId: "99999999-9999-9999-9999-999999999999", status: "Accepted", idempotentReplay: legacyRetry };
      }
      else if (path.endsWith(`/${paymentId}`)) paymentDetailReads++;
      else if (path.endsWith("/tenants/branding") || path.endsWith("/tenants/branding/print"))
        body = { tenantId, displayName: "Empresa prueba", legalName: "Empresa prueba SAS", nit: "900123456", verificationDigit: "7", logoUrl: null };
      else if (path.endsWith(`/businesses/${businessId}`)) body = { businessId, name: "Sede prueba", address: "Calle 1", phone: "3001234567" };
      else if (path.endsWith("/portfolio-payments/receipt/render")) {
        renderBody = route.request().postDataJSON();
        await new Promise<void>(resolve => { renderGate.release = resolve; });
        body = { html: "<!doctype html><html><body>Comprobante POS</body></html>" };
      }
      await route.fulfill({ status: 200, headers, contentType: "application/json", body: JSON.stringify(body) });
    };
    await page.route("**/api/**", handle);
    if (installed) await page.route("http://127.0.0.1:47831/edge/v1/**", handle);

    await page.goto("/pos");
    if (installed) expect(await page.evaluate(() => sessionStorage.getItem("auraly.pos.edge-token"))).toBe("e2e-edge");
    await expect(page.locator("#pos-scanner")).toBeEnabled();
    const dialog = page.getByRole("dialog", { name: scenario.dialog });
    await expect(async () => {
      await page.keyboard.press(scenario.shortcut);
      await expect(dialog).toBeVisible({ timeout: 500 });
    }).toPass({ timeout: 10_000 });
    await expect(dialog.getByRole("combobox", { name: "Medio de pago" })).toHaveCount(0);
    expect(configurationReads).toBe(0);
    await dialog.getByRole("combobox", {
      name: scenario.direction === "receivable" ? "Seleccionar cliente" : "Seleccionar proveedor",
    }).click();
    await page.getByRole("option", { name: /Tercero prueba/ }).click();
    const allocation = dialog.getByRole("textbox", { name: "Abono para FV-001" });
    await expect(allocation).toBeVisible();
    await expect(dialog.getByRole("group", { name: "Documento FV-001" }).getByText("Documento para pago de prueba")).toBeVisible();
    await expect(dialog.getByText("Total seleccionado", { exact: true })).toBeVisible();
    const center = dialog.getByRole("textbox", { name: "Centro de costo del turno" });
    await expect(center).toHaveValue("Operación principal");
    await expect(center).not.toBeEditable();
    await expect(dialog.getByRole("region", { name: "Medios de pago" }).getByRole("combobox", { name: "Medio de pago" })).toBeVisible();
    const cashAmount = dialog.getByRole("textbox", { name: "Valor recibido en Efectivo" });
    await expect(cashAmount).toHaveValue("125.000");
    await expect(dialog.getByRole("button", { name: "Ir a pagar" })).toHaveCount(0);
    const date = dialog.locator("#portfolio-payment-date");
    if (scenario.direction === "receivable") {
      await expect(date).toHaveText("16 de diciembre de 2026");
      if (changeDate) {
        await date.click();
        await page.getByRole("button", { name: "15 de diciembre de 2026", exact: true }).click();
        await allocation.fill("120000");
        await expect(cashAmount).toHaveValue("120.000");
        await allocation.fill("125000");
        await expect(cashAmount).toHaveValue("125.000");
        await expect(date).toHaveText("15 de diciembre de 2026");
      }
    } else {
      await expect(date).toHaveCount(0);
    }
    if (mobile) {
      await expect.poll(() => page.evaluate(() => getComputedStyle(document.body).overflow)).toBe("hidden");
      const bounds = await dialog.boundingBox();
      expect(bounds!.x).toBeGreaterThanOrEqual(8);
      expect(bounds!.y).toBeGreaterThanOrEqual(8);
      expect(bounds!.x + bounds!.width).toBeLessThanOrEqual(382);
      expect(bounds!.y + bounds!.height).toBeLessThanOrEqual(836);
      expect(await dialog.evaluate(node => node.scrollWidth <= node.clientWidth)).toBe(true);
      const scroll = await page.evaluate(() => scrollY);
      await page.mouse.move(1, 1);
      await page.mouse.wheel(0, 500);
      await page.evaluate(() => new Promise<void>(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve()))));
      expect(await page.evaluate(() => scrollY)).toBe(scroll);
      if (scenario.direction === "receivable") {
        await date.scrollIntoViewIfNeeded();
        await expect(date).toBeInViewport();
      }
      await page.screenshot({ path: info.outputPath("payment-mobile-viewport.png") });
      const confirm = dialog.getByRole("button", { name: "Confirmar pago" });
      await confirm.scrollIntoViewIfNeeded();
      await expect(confirm).toBeInViewport();
      await expect(cashAmount).toBeInViewport();
      await page.screenshot({ path: info.outputPath("payment-mobile-methods.png") });
    } else if (changeDate || mixed) {
      await dialog.getByRole("heading", { name: "Medios de pago", exact: true }).scrollIntoViewIfNeeded();
      await page.screenshot({ path: info.outputPath("portfolio-payment.png") });
    }
    if (mixed) {
      await cashAmount.fill("50000");
      await cashAmount.press("Enter");
      expect(confirmCount).toBe(0);
      await expect(dialog.getByRole("button", { name: "Confirmar pago" })).toBeDisabled();
      await cashAmount.press("F2");
      const details = page.getByRole("dialog", { name: "Datos de la transferencia", exact: true });
      await details.getByLabel("Referencia", { exact: true }).fill("TR-001");
      await details.getByRole("button", { name: "Guardar transferencia" }).click();
      const transferAmount = dialog.getByRole("textbox", { name: "Valor recibido en Transferencia" });
      await expect(transferAmount).toBeFocused();
      await expect(transferAmount).toHaveValue("75.000");
      await allocation.fill("124000");
      await expect(cashAmount).toHaveValue("50.000");
      await expect(transferAmount).toHaveValue("75.000");
      await expect(dialog.getByRole("button", { name: "Confirmar pago" })).toBeDisabled();
      await allocation.fill("125000");
      await transferAmount.press("o");
    } else if (printOption.button) await dialog.getByRole("button", { name: printOption.button, exact: true }).click();
    else await cashAmount.press("Enter");

    await expect(dialog).not.toBeVisible();
    if (printOption.format && installed)
      await expect.poll(() => localPrint, { message: JSON.stringify({ edgePaths, renderBody }) }).not.toBeNull();
    if (printOption.format && !installed) await expect.poll(() => renderBody).not.toBeNull();
    expect(confirmCount).toBe(1);
    expect(configurationReads).toBe(1);
    expect(confirmation).toMatchObject({ workSessionId, costCenterId: workspace.costCenterId,
      payments: mixed ? [{ methodCode: "Cash", amount: 50000 }, { methodCode: "Transfer", amount: 75000, reference: "TR-001" }]
        : [{ methodCode: "Cash", amount: 125000 }] });
    expect(confirmation).toMatchObject({ paidAt: legacyRetry ? originalPaidAt : "2026-12-17T02:30:00.000Z" });
    if (legacyRetry) {
      expect(confirmation?.paymentId).toBe(paymentId);
      expect(confirmationKey).toBe(`receivable-payment-${paymentId}`);
    }
    if (scenario.direction === "receivable" && !legacyRetry) {
      expect(confirmation?.paidOn).toBe(changeDate ? "2026-12-15" : "2026-12-16");
    } else {
      expect(confirmation).not.toHaveProperty("paidOn");
    }
    expect(paymentDetailReads).toBe(0);
    if (!printOption.format) {
      if (mobile) await expect.poll(() => page.evaluate(() => getComputedStyle(document.body).overflow)).not.toBe("hidden");
      expect(localPrintCount).toBe(0);
      expect(renderBody).toBeNull();
      return;
    }
    expect(installed ? localPrint : renderBody!.receipt).toMatchObject({
      direction: scenario.direction === "receivable" ? "Receivable" : "Payable",
      documentNumber: scenario.documentNumber,
      status: "Accepted",
    });
    if (!installed) {
      expect(renderBody!.format).toBe(printOption.format);
      expect(renderBody!.receipt).toMatchObject({
        nit: "900123456", responsibleName: "Laura Prueba",
        allocations: [{ documentNumber: "FV-001" }],
      });
      renderGate.release?.();
    } else {
      expect(localPrintFormat).toBe(printOption.format);
      expect(localPrint).toMatchObject({ partyIdentification: "1001",
        allocations: [{ documentNumber: "FV-001" }] });
      expect(localPrintCount).toBe(1);
      expect(renderBody).toBeNull();
    }
  });
}
