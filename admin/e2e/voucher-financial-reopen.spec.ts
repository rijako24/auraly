import { expect, test } from "@playwright/test";
import { randomUUID } from "node:crypto";
import type { AccountingOpenPosition, SaveVoucherDraft } from "../src/services/api/accounting";
import { financialVoucherScenario, installFinancialVoucherContext } from "./support/financial-voucher";

const portfolioVoucherEntries = [
  { heading: "Comprobante de egreso", path: "/dashboard/financial-traceability", source: "fromPayables",
    partyParameter: "supplier", positionParameter: "payable", role: "Supplier", kind: "Payable" },
  { heading: "Recibo de caja", path: "/dashboard/cash-receipts", source: "fromReceivables",
    partyParameter: "customer", positionParameter: "receivable", role: "Customer", kind: "Receivable" },
] as const;

for (const entry of portfolioVoucherEntries) {
  test(`${entry.heading} desde cartera inicia con dos partidas al abrir solo con el tercero`, async ({ page, baseURL }) => {
    const scenario = financialVoucherScenario();
    const roleId = randomUUID();
    const partyId = scenario.draft.mainPartyId!;
    const partyName = "Tercero de cartera";
    const position: AccountingOpenPosition = {
      subledgerKind: entry.kind, subledgerId: scenario.positionId, partyId, partyName, partyIdentification: null,
      sourceDocumentId: scenario.documentId, sourceDocumentType: "ManualAccountingVoucher", documentNumber: "REF-CARTERA",
      occurredAt: scenario.draft.occurredAt, dueDate: null, currencyCode: "COP", counterpartyRoleId: roleId,
      originalAmount: 100, outstandingAmount: 100, pendingPaymentAmount: 0, pendingAdjustmentAmount: 0, availableAmount: 100,
      openingEntryId: randomUUID(), openingEntryLineNumber: 1, accountId: scenario.draft.lines[0].value.accountId,
      accountCode: "22050501", accountName: "Cuenta de cartera", accountIsActive: true, openingLinkIssue: null,
      openingDebit: entry.kind === "Receivable" ? 100 : 0, openingCredit: entry.kind === "Payable" ? 100 : 0, status: "Open",
    };

    await installFinancialVoucherContext(page, baseURL!, scenario);
    await page.route("**/portfolio/parties/role-options?**", async route => {
      const query = new URL(route.request().url()).searchParams;
      expect(query.get("role")).toBe(entry.role);
      expect(query.get("roleId")).toBe(roleId);
      await route.fulfill({ json: { items: [{ roleId, partyId, displayName: partyName, role: entry.role }],
        page: 1, pageSize: 1, totalCount: 1, totalPages: 1 } });
    });
    await page.route("**/accounting/open-positions?**", async route => {
      const query = new URL(route.request().url()).searchParams;
      if (query.get("subledgerId") !== scenario.positionId) { await route.fallback(); return; }
      await route.fulfill({ json: { items: [position], page: 1, pageSize: 1, totalCount: 1, totalOutstandingAmount: 100 } });
    });

    const parts = page.getByRole("row", { name: /^Partida \d+$/ });
    await page.goto(`${entry.path}?new=1`);
    await expect(parts).toHaveCount(2);

    const fromPortfolio = `${entry.path}?new=1&${entry.source}=1`;
    await page.goto(`${fromPortfolio}&${entry.partyParameter}=${roleId}`);
    await expect(page.getByRole("heading", { name: entry.heading, exact: true })).toBeVisible();
    await expect(page.getByRole("combobox", { name: "Seleccionar tercero principal" })).toContainText(partyName);
    await expect(parts).toHaveCount(2);
    await expect(page.getByRole("button", { name: "Ver documentos", exact: true })).toBeEnabled();

    await page.goto(`${fromPortfolio}&${entry.positionParameter}=${scenario.positionId}`);
    await expect(parts).toHaveCount(1);
    await expect(parts.first().getByLabel("Descripción de la partida")).toHaveValue("Aplicación REF-CARTERA");
  });
}

test("reabrir y guardar una captura financiera conserva su versión, vínculos y evidencia sin otro GET", async ({ page, baseURL }) => {
  const scenario = financialVoucherScenario();
  const { documentId } = scenario;
  let draft = scenario.draft;
  const originalLines = structuredClone(draft.lines.map(line => line.value));
  let reads = 0, writes = 0, hiddenCatalogReads = 0;
  await installFinancialVoucherContext(page, baseURL!, scenario);
  await page.route("**/api/**", async route => {
    const request = route.request(), path = new URL(request.url()).pathname;
    if (path.endsWith("/reference-options/accounting-document-type")) hiddenCatalogReads++;
    if (!path.endsWith(`/accounting/manual/drafts/${documentId}`)) { await route.fallback(); return; }
    if (request.method() === "GET") reads++;
    else if (request.method() === "PUT") {
      writes++;
      const value = request.postDataJSON() as SaveVoucherDraft;
      expect(value.payloadVersion).toBe(4);
      expect(value.voucherTypeCode).toBe("Disbursement");
      expect(value.lines).toEqual(originalLines.map(line => ({ ...line, costCenterId: "cccccccc-cccc-4ccc-8ccc-000000000001" })));
      draft = { ...draft, description: value.description, rowVersion: "AAAAAAAAAAI=" };
    }
    await route.fulfill({ status: 200, json: draft });
  });
  await page.goto(`/dashboard/financial-traceability?document=${documentId}`);
  await expect(page.getByRole("button", { name: "Guardar comprobante", exact: true })).toBeEnabled();
  await expect(page.getByLabel("Descripción", { exact: true })).toHaveValue(draft.description);
  const clone = page.getByRole("button", { name: "Clonar comprobante", exact: true });
  await expect(clone).toBeEnabled();
  const foreground = await page.locator("body").evaluate(body => getComputedStyle(body).color);
  await expect(clone).toHaveCSS("color", foreground);
  await page.getByLabel("Descripción", { exact: true }).fill("Abono con descripción corregida");
  await expect(clone).toBeDisabled();
  await expect(clone).toHaveCSS("color", foreground);
  await page.getByRole("button", { name: "Guardar borrador", exact: true }).click();
  await expect(page.getByRole("button", { name: "Guardar comprobante", exact: true })).toBeEnabled();
  await expect(page.getByLabel("Descripción", { exact: true })).toHaveValue("Abono con descripción corregida");
  expect(reads).toBe(1);
  expect(writes).toBe(1);
  expect(hiddenCatalogReads).toBe(0);
});

test("las cuentas no disponibles de una captura no disparan consultas por partida", async ({ page, baseURL }) => {
  const scenario = financialVoucherScenario();
  let draft = { ...scenario.draft, canSend: false, lines: Array.from({ length: 50 }, (_, index) => ({
    ...scenario.draft.lines[0], accountCode: null, accountName: null, validationError: "Cuenta no disponible en esta sede",
    value: { ...scenario.draft.lines[0].value, lineId: randomUUID(), accountId: randomUUID(),
      existingPosition: null, debit: index % 2 ? 0 : 1, credit: index % 2 ? 1 : 0 },
  })) };
  let lookups = 0, writes = 0;
  await installFinancialVoucherContext(page, baseURL!, scenario);
  await page.route("**/api/**", async route => {
    const request = route.request(), path = new URL(request.url()).pathname;
    if (path.endsWith("/accounting/account-options")) {
      lookups++; await route.fulfill({ json: { items: [], page: 1, pageSize: 1, totalPages: 0, totalCount: 0 } }); return;
    }
    if (!path.endsWith(`/accounting/manual/drafts/${draft.documentId}`)) { await route.fallback(); return; }
    if (request.method() === "PUT") { writes++; draft = { ...draft, description: request.postDataJSON().description, rowVersion: "AAAAAAAAAAI=" }; }
    await route.fulfill({ json: draft });
  });
  await page.goto(`/dashboard/financial-traceability?document=${draft.documentId}`);
  await expect(page.getByText(/Revisa las partidas marcadas/)).toBeVisible();
  await page.getByLabel("Descripción", { exact: true }).fill("Revisar las cuentas del comprobante");
  await page.getByRole("button", { name: "Guardar borrador", exact: true }).click();
  await expect(page.getByRole("button", { name: "Guardar borrador", exact: true })).toBeDisabled();
  expect(writes).toBe(1); expect(lookups).toBe(0);
});

test("un borrador revisado se puede guardar sin cambiar sus partidas", async ({ page, baseURL }) => {
  const scenario = financialVoucherScenario();
  const { documentId } = scenario;
  let draft = { ...scenario.draft, canSend: false, lines: scenario.draft.lines.map((line, index) => index === 0
    ? { ...line, requiresAccountFunctionReview: true, validationError: "Cambió la función de esta cuenta." }
    : line) };
  let writes = 0;
  await installFinancialVoucherContext(page, baseURL!, scenario);
  await page.route(`**/accounting/manual/drafts/${documentId}`, async route => {
    if (route.request().method() === "PUT") {
      writes++;
      const value = route.request().postDataJSON() as SaveVoucherDraft;
      expect(value.lines.map(line => line.lineId)).toEqual(scenario.draft.lines.map(line => line.value.lineId));
      draft = { ...scenario.draft, rowVersion: "AAAAAAAAAAI=" };
    }
    await route.fulfill({ json: draft });
  });
  await page.goto(`/dashboard/financial-traceability?document=${documentId}`);
  await expect(page.getByRole("alert").filter({ hasText: "Cambió la función contable" })).toBeVisible();
  const save = page.getByRole("button", { name: "Guardar borrador", exact: true });
  await expect(save).toBeEnabled();
  await save.click();
  await expect(save).toBeDisabled();
  await expect(page.getByRole("alert").filter({ hasText: "Cambió la función contable" })).toHaveCount(0);
  expect(writes).toBe(1);
});

test("el egreso prepara la partida del descuento financiero con la cuenta configurada sin releer el documento", async ({ page, baseURL }) => {
  const scenario = financialVoucherScenario();
  const draft = { ...scenario.draft, lines: [{ ...scenario.draft.lines[1],
    value: { ...scenario.draft.lines[1].value, credit: 90 } }] };
  let positionReads = 0;
  const position: AccountingOpenPosition = {
    subledgerKind: "Payable", subledgerId: scenario.positionId, partyId: scenario.draft.mainPartyId!,
    partyName: "Proveedor de prueba", partyIdentification: "900123456",
    sourceDocumentId: randomUUID(), sourceDocumentType: "GoodsReceipt", documentNumber: "COMPRA-DESC-1",
    occurredAt: "2026-10-22T12:00:00+00:00", dueDate: null, currencyCode: "COP",
    originalAmount: 100, outstandingAmount: 100, pendingPaymentAmount: 0, pendingAdjustmentAmount: 0,
    availableAmount: 100, openingEntryId: randomUUID(), openingEntryLineNumber: 1,
    accountId: scenario.draft.lines[0].value.accountId, accountCode: "22050501", accountName: "Proveedor",
    accountIsActive: true, openingDebit: 0, openingCredit: 100, openingLinkIssue: null,
    counterpartyRoleId: null, status: "Open", financialDiscountEligibleAmount: 10,
    financialDiscountAnticipated: false, financialDiscountDecided: false, financialDiscountPendingReturn: false,
    financialDiscountEarnedAccountId: "edededed-eded-eded-eded-edededededed",
    financialDiscountEarnedAccountCode: "42104001", financialDiscountEarnedAccountName: "Descuento obtenido",
  };
  await installFinancialVoucherContext(page, baseURL!, scenario);
  await page.route("**/api/**", async route => {
    const path = new URL(route.request().url()).pathname;
    if (path.endsWith("/reference-options/accounting-subledger-kind")) {
      await route.fulfill({ json: [{ id: "payable", code: "Payable", label: "Cuenta por pagar" }] }); return;
    }
    if (path.endsWith("/accounting/open-positions")) {
      positionReads++;
      const query = new URL(route.request().url()).searchParams;
      expect(query.get("effectiveOn")).toBe("2026-10-23");
      await route.fulfill({ json: { items: [position], page: 1, pageSize: 10, totalCount: 1, totalOutstandingAmount: 100 } }); return;
    }
    if (path.endsWith(`/accounting/manual/drafts/${scenario.documentId}`)) {
      await route.fulfill({ json: draft }); return;
    }
    await route.fallback();
  });
  await page.goto(`/dashboard/financial-traceability?document=${scenario.documentId}`);
  expect(positionReads).toBe(0);
  await page.getByRole("button", { name: "Ver documentos", exact: true }).click();
  const grid = page.getByRole("region", { name: "Documentos pendientes del tercero" });
  const row = grid.getByRole("row", { name: "Documento COMPRA-DESC-1" });
  await expect(row).toBeVisible();
  await row.getByRole("button", { name: "Usar saldo disponible de COMPRA-DESC-1" }).click();
  await grid.getByRole("combobox", { name: "Decisión del descuento financiero de COMPRA-DESC-1" }).click();
  await page.getByRole("option", { name: "Sí lo obtuve" }).click();
  await expect(grid).toContainText(/Salida de dinero requerida:.*90/);
  await row.getByRole("button", { name: "Agregar" }).click();
  await expect(page.getByRole("row", { name: "Partida 3", exact: true })).toContainText("42104001");
  expect(positionReads).toBe(1);
});

test("el filtro de documentos inicia vacío y puede volver a todos los saldos", async ({ page, baseURL }) => {
  const scenario = financialVoucherScenario();
  const kinds: string[] = [];
  await installFinancialVoucherContext(page, baseURL!, scenario);
  await page.route("**/api/**", async route => {
    const url = new URL(route.request().url());
    if (url.pathname.endsWith("/reference-options/accounting-subledger-kind")) {
      await route.fulfill({ json: [{ id: "payable", code: "Payable", label: "Cuenta por pagar" }] });
      return;
    }
    if (url.pathname.endsWith(`/accounting/manual/drafts/${scenario.documentId}`)) {
      await route.fulfill({ json: scenario.draft });
      return;
    }
    if (url.pathname.endsWith("/accounting/open-positions")) {
      kinds.push(url.searchParams.get("subledgerKind") ?? "");
      await route.fulfill({ json: { items: [], page: 1, pageSize: 10, totalCount: 0, totalOutstandingAmount: 0 } });
      return;
    }
    await route.fallback();
  });
  await page.goto(`/dashboard/financial-traceability?document=${scenario.documentId}`);
  await page.getByRole("button", { name: "Ver documentos", exact: true }).click();
  const grid = page.getByRole("region", { name: "Documentos pendientes del tercero" });
  await grid.getByText("Filtros", { exact: true }).click();
  const selector = grid.getByRole("combobox", { name: "Tipo de saldo pendiente" });
  await expect(selector).toContainText("Todos los saldos");
  await expect.poll(() => kinds).toContain("All");
  await selector.click();
  await page.getByRole("option", { name: "Cuenta por pagar", exact: true }).click();
  await expect.poll(() => kinds).toContain("Payable");
  await grid.getByRole("button", { name: "Limpiar tipo de saldo" }).click();
  await expect(selector).toContainText("Todos los saldos");
  expect(kinds.filter(kind => kind === "All").length).toBe(1);
});

for (const sample of [
  { kind: "Payable", label: "Cuenta por pagar", debit: 0, credit: 500 },
  { kind: "Receivable", label: "Cuenta por cobrar", debit: 500, credit: 0 },
  { kind: "SupplierCredit", label: "Saldo a favor con proveedor", debit: 500, credit: 0 },
  { kind: "CustomerCredit", label: "Saldo a favor del cliente", debit: 0, credit: 500 },
] as const) {
  test(`agregar ${sample.kind} captura el abono contra su cuenta original y conserva la respuesta sin refetch`, async ({ page, baseURL }) => {
    if (sample.kind === "CustomerCredit") await page.setViewportSize({ width: 390, height: 844 });
    const scenario = financialVoucherScenario();
    scenario.draft.voucherTypeCode = "Accounting";
    let draft = scenario.draft;
    let positionReads = 0, draftReads = 0, writes = 0;
    let failKinds = sample.kind === "Payable";
    const position: AccountingOpenPosition = {
      subledgerKind: sample.kind, subledgerId: "88888888-8888-8888-8888-888888888888", partyId: draft.mainPartyId!,
      partyName: "Proveedor de prueba", partyIdentification: "900123456", sourceDocumentId: "cccccccc-cccc-cccc-cccc-cccccccccccc",
      sourceDocumentType: sample.kind === "Payable" ? "GoodsReceipt" : "Expense",
      supplierInvoiceNumber: sample.kind === "Payable" ? "FC-9201" : null, documentNumber: "DOC-PENDIENTE-250", occurredAt: draft.occurredAt,
      dueDate: null, currencyCode: "COP", originalAmount: 500, outstandingAmount: 500, pendingPaymentAmount: 0,
      pendingAdjustmentAmount: 0, availableAmount: 500, openingEntryId: "dddddddd-dddd-dddd-dddd-dddddddddddd",
      openingEntryLineNumber: 1, accountId: "eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee", accountCode: "22050599",
      accountName: "Auxiliar original", accountIsActive: true, openingDebit: sample.debit, openingCredit: sample.credit,
      openingLinkIssue: null, counterpartyRoleId: null, status: "Pending",
    };
    await installFinancialVoucherContext(page, baseURL!, scenario);
    await page.route("**/api/**", async route => {
      const request = route.request(), url = new URL(request.url()), path = url.pathname;
      if (path.endsWith("/reference-options/accounting-subledger-kind")) {
        if (failKinds) { await route.fulfill({ status: 503, json: { detail: "Catálogo temporalmente no disponible" } }); return; }
        await route.fulfill({ json: [{ id: "payable", code: "Payable", label: "Cuenta por pagar" },
          { id: sample.kind, code: sample.kind, label: sample.label }].filter((item, index, all) => all.findIndex(other => other.code === item.code) === index) }); return;
      }
      if (path.endsWith("/accounting/open-positions")) {
        expect(url.searchParams.get("partyId")).toBe(draft.mainPartyId);
        expect(url.searchParams.get("page")).toBe("1");
        if (url.searchParams.get("subledgerKind") !== sample.kind && url.searchParams.get("subledgerKind") !== "All")
          { await route.fulfill({ json: { items: [], page: 1, pageSize: 10, totalCount: 0, totalOutstandingAmount: 0 } }); return; }
        positionReads++;
        await route.fulfill({ json: { items: [position], page: 1, pageSize: 10, totalCount: 1, totalOutstandingAmount: 500 } }); return;
      }
      if (!path.endsWith(`/accounting/manual/drafts/${draft.documentId}`)) { await route.fallback(); return; }
      if (request.method() === "GET") draftReads++;
      else if (request.method() === "PUT") {
        writes++;
        const command = request.postDataJSON() as SaveVoucherDraft;
        const line = command.lines.at(-1)!;
        expect(line.existingPosition).toEqual({ subledgerKind: sample.kind, subledgerId: position.subledgerId });
        expect(line.accountId).toBe(position.accountId);
        expect(line.partyId).toBe(position.partyId);
        expect(line.financialGroupId).toBe(draft.documentId);
        expect(line.debit).toBe(sample.credit > 0 ? 300 : 0);
        expect(line.credit).toBe(sample.debit > 0 ? 300 : 0);
        draft = { ...draft, rowVersion: "AAAAAAAAAAI=", lines: command.lines.map(value => ({ value,
          accountCode: position.accountCode, accountName: position.accountName, partyName: position.partyName,
          partyIdentification: position.partyIdentification, costCenterName: null })) };
      }
      await route.fulfill({ json: draft });
    });
    await page.goto(`/dashboard/financial-traceability?document=${draft.documentId}`);
    expect(positionReads).toBe(0);
    await page.getByRole("button", { name: "Ver documentos", exact: true }).click();
    const grid = page.getByRole("region", { name: "Documentos pendientes del tercero" });
    await grid.getByText("Filtros", { exact: true }).click();
    if (failKinds) {
      await expect(grid.getByRole("button", { name: "Reintentar tipos de saldo", exact: true })).toBeVisible();
      failKinds = false;
      await grid.getByRole("button", { name: "Reintentar tipos de saldo", exact: true }).click();
      await expect(grid.getByRole("combobox", { name: "Tipo de saldo pendiente" })).toContainText("Todos los saldos");
    }
    const number = position.supplierInvoiceNumber ?? position.documentNumber;
    const row = grid.getByRole("row", { name: `Documento ${number}` });
    await expect(row.getByRole("button", { name: number, exact: true })).toBeVisible();
    if (position.supplierInvoiceNumber) await expect(row).toContainText(position.documentNumber);
    await expect(row.getByLabel("Abono a " + number)).toHaveValue("");
    await expect(row.getByRole("button", { name: "Agregar a partidas" })).toBeDisabled();
    await grid.getByRole("button", { name: "Ver detalle", exact: true }).click();
    await expect(row).toContainText("22050599 · Auxiliar original");
    await row.getByLabel(`Abono a ${number}`).fill("600");
    await expect(row.getByRole("button", { name: "Agregar" })).toBeDisabled();
    await row.getByLabel(`Abono a ${number}`).fill("250");
    await row.getByRole("button", { name: "Agregar" }).click();
    await expect(page.getByRole("row", { name: "Partida 3", exact: true })).toContainText("22050599");
    await expect(page.getByRole("row", { name: "Partida 3", exact: true }).getByRole("combobox", { name: "Seleccionar cuenta contable", exact: true })).toBeDisabled();
    await expect(row.getByLabel(`Abono a ${number}`)).toHaveValue(/250/);
    await row.getByLabel(`Abono a ${number}`).fill("300");
    await row.getByRole("button", { name: "Actualizar" }).click();
    await expect(page.getByRole("row", { name: "Partida 4", exact: true })).toHaveCount(0);
    await page.getByRole("button", { name: "Guardar borrador", exact: true }).click();
    await expect(page.getByRole("button", { name: "Guardar borrador", exact: true })).toBeDisabled();
    expect(positionReads).toBe(1); expect(draftReads).toBe(1); expect(writes).toBe(1);
  });
}

for (const [kind, debit, credit] of [["Payable", 0, 100], ["Receivable", 100, 0]] as const) {
  test(`referencia y vencimiento solo en una nueva obligación ${kind}`, async ({ page, baseURL }, info) => {
    const scenario = financialVoucherScenario();
    scenario.draft.voucherTypeCode = "Accounting";
    scenario.user.permissions.push("receivables.read");
    const [initial, counterpart] = scenario.draft.lines;
    scenario.draft.lines = [
      { ...initial, accountFunction: kind, value: { ...initial.value, debit, credit, existingPosition: null, reference: null } },
      { ...counterpart, accountFunction: "General", value: { ...counterpart.value, debit: credit, credit: debit, paymentEvidence: null } },
    ];
    await installFinancialVoucherContext(page, baseURL!, scenario);
    const isPayable = kind === "Payable";
    const days = isPayable ? 15 : 30;
    const partyId = scenario.draft.mainPartyId!;
    const clientId = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";
    if (isPayable) {
      await page.route("**/portfolio/parties/site-options?**", route => new URL(route.request().url()).searchParams.get("partyId") === partyId
        ? route.fulfill({ json: { items: [{ partyId, roleId: partyId, displayName: "Proveedor de prueba",
          supplierDefaultPaymentDueDays: days }] } })
        : route.fallback());
    } else {
      await page.route("**/portfolio/parties/site-options?**", route => route.fulfill({ json: { items: [{ partyId, roleId: clientId }] } }));
      await page.route(`**/customers/${clientId}/credit`, route => route.fulfill({ json: { isCreditEnabled: true, defaultDueDays: days } }));
    }
    let draft = scenario.draft;
    let write: SaveVoucherDraft | undefined;
    await page.route(`**/accounting/manual/drafts/${draft.documentId}`, route => {
      if (route.request().method() === "PUT") {
        write = route.request().postDataJSON() as SaveVoucherDraft;
        draft = { ...draft, ...write, rowVersion: "AAAAAAAAAAM=", lines: write.lines.map((value, index) => ({ ...draft.lines[index], value })) };
      }
      return route.fulfill({ json: draft });
    });
    await page.goto(`/dashboard/financial-traceability?document=${draft.documentId}`);
    const opening = page.getByRole("row", { name: "Partida 1", exact: true });
    const general = page.getByRole("row", { name: "Partida 2", exact: true });
    await expect(general.getByRole("button", { name: "Datos de la partida 2" })).toHaveCount(0);
    await opening.getByRole("button", { name: "Datos de la partida 1", exact: true }).click();
    const panel = page.getByRole("region", { name: "Datos de la partida 1", exact: true });
    await expect(panel).toBeFocused();
    await expect(panel.getByLabel("Referencia del documento")).toHaveAttribute("maxlength", kind === "Payable" ? "80" : "64");
    await expect(panel.getByText(`Plazo del ${isPayable ? "proveedor" : "cliente"} · ${days} días`, { exact: true })).toBeVisible();
    await panel.getByLabel("Referencia del documento").fill("ORIGEN-482");
    const due = panel.getByLabel("Vencimiento", { exact: true });
    if (isPayable) await expect(due).not.toHaveText("Selecciona una fecha");
    else await panel.getByRole("button", { name: /^Usar / }).click();
    for (const viewport of [{ width: 390, height: 844 }, { width: 1366, height: 768 }]) {
      await page.setViewportSize(viewport);
      expect(await panel.evaluate(node => node.scrollWidth <= node.clientWidth)).toBe(true);
      await panel.screenshot({ path: info.outputPath(`plazo-${viewport.width}.png`) });
    }
    await panel.getByRole("button", { name: "Ocultar datos", exact: true }).click();
    await expect(page.getByRole("dialog", { name: /Detalles de la partida/ })).toHaveCount(0);
    await page.getByRole("button", { name: "Guardar borrador", exact: true }).click();
    await expect(page.getByRole("button", { name: "Guardar borrador", exact: true })).toBeDisabled();
    expect(write?.lines[0]).toMatchObject({ reference: "ORIGEN-482", debit, credit });
    if (isPayable) expect(write?.lines[0].dueDate ?? null).toBeNull();
    else expect(write?.lines[0].dueDate).toMatch(/^\d{4}-\d{2}-\d{2}T/);
    expect(write?.lines[1].dueDate ?? null).toBeNull();
  });
}

for (const scenarioType of ["caja", "tarjeta", "legacy"]) {
  const legacy = scenarioType === "legacy";
  const card = scenarioType === "tarjeta";
  test(`vínculos existentes y evidencia se guardan sin selector de grupos ni sesión desde ${scenarioType}`, async ({ page, baseURL }) => {
    const scenario = financialVoucherScenario();
    scenario.draft.voucherTypeCode="Accounting";
    if (legacy) {
      scenario.draft.lines[1].accountFunction = "General";
      scenario.draft.lines[1].accountName = "Fletes";
      scenario.draft.lines[1].value.reference = "FLETE-012";
    } else if (card) {
      const payment = scenario.draft.lines[1];
      payment.accountName = "Tarjeta";
      payment.accountFunction = "CardClearing";
      payment.value.paymentEvidence = { paymentMethodId: "cccccccc-cccc-cccc-cccc-cccccccccccc",
        paymentMethodTypeCode: "DebitCard", paymentMethodCode: "TD", paymentMethodVersion: 1, paymentMethodName: "Débito" };
    }
    scenario.draft.lines=scenario.draft.lines.map(line=>({...line,value:{...line.value,financialGroupId:legacy?null:scenario.documentId}}));
    let draft = legacy ? { ...scenario.draft, payloadVersion: 2, voucherTypeCode: null,
      lines: scenario.draft.lines.map(line => ({ ...line, value: { ...line.value, existingPosition: null, paymentEvidence: null } })) } : scenario.draft;
    let reads = 0, writes = 0, sessionCalls = 0, positionReads = 0;
    await installFinancialVoucherContext(page, baseURL!, scenario);
    await page.route("**/api/**", async route => {
      const request = route.request(), path = new URL(request.url()).pathname;
      if (path.endsWith("/accounting/open-positions")) {
        positionReads++;
        await route.fulfill({ json: { items: [], page: 1, pageSize: 10, totalCount: 0, totalOutstandingAmount: 0 } }); return;
      }
      if (path.endsWith("/reference-options/card-franchise")) { await route.fulfill({ json: [{ id: "visa", code: "Visa", label: "Visa" }] }); return; }
      if (path.endsWith("/work-sessions/current")) {
        sessionCalls++; await route.fulfill({ status: 500, json: {} }); return;
      }
      if (!path.endsWith(`/accounting/manual/drafts/${draft.documentId}`)) { await route.fallback(); return; }
      if (request.method() === "GET") reads++;
      else if (request.method() === "PUT") {
        writes++;
        const command = request.postDataJSON() as SaveVoucherDraft;
        expect(command.payloadVersion).toBe(4);
        expect(command.workSessionId).toBeNull();
        expect(command.lines[0].financialGroupId??null).toBe(legacy?null:scenario.documentId);
        expect(command.lines[0].financialGroupId).toBe(command.lines[1].financialGroupId);
        if (legacy) {
          expect(command.lines[1].paymentEvidence ?? null).toBeNull();
          expect(command.lines[1].reference).toBe("FLETE-012");
        } else if (card) {
          expect(command.lines[1].paymentEvidence).toEqual({ ...scenario.draft.lines[1].value.paymentEvidence,
            approvalNumber: "AP-123", cardFranchiseCode: "Visa" });
        } else expect(command.lines[1].paymentEvidence).toEqual({ notes: "Evidencia conservada", tenderedAmount: 100 });
        draft = { ...draft, ...command, rowVersion: "AAAAAAAAAAM=", lines: command.lines.map((value, index) => ({ ...draft.lines[index], value })) };
      }
      await route.fulfill({ json: draft });
    });
    await page.goto(`/dashboard/financial-traceability?document=${draft.documentId}`);
    if (legacy) await page.getByRole("button", { name: "Usar captura financiera", exact: true }).click();
    const row = page.getByRole("row", { name: "Partida 2", exact: true });
    const action = row.getByRole("button", { name: "Datos de la partida 2", exact: true });
    if (legacy) {
      await expect(action).toHaveCount(0);
      await expect(row.getByLabel("Referencia del documento")).toHaveCount(0);
    } else {
      await action.click();
      const panel = page.getByRole("region", { name: "Datos de la partida 2", exact: true });
      await expect(panel).toBeFocused();
      await expect(panel.getByLabel("Referencia del documento")).toHaveCount(0);
      await expect(row.getByLabel("Referencia del documento")).toHaveCount(0);
      await expect(panel.getByLabel("Vencimiento", { exact: true })).toHaveCount(0);
      await expect(panel.getByRole("combobox", { name: /Grupo de la partida|Forma de pago de la partida/ })).toHaveCount(0);
      if (card) {
        await expect(panel.getByLabel("Efectivo entregado en la partida")).toHaveCount(0);
        await panel.getByLabel("Autorización del pago", { exact: true }).fill("AP-123");
        await panel.getByRole("combobox", { name: "Franquicia del pago" }).click();
        await page.getByRole("option", { name: "Visa", exact: true }).click();
      } else {
        await expect(panel.getByLabel("Autorización del pago")).toHaveCount(0);
        await expect(panel.getByRole("combobox", { name: "Franquicia del pago" })).toHaveCount(0);
        await expect(panel.getByLabel("Efectivo entregado en la partida")).toHaveValue("100");
        await panel.getByLabel("Observación del pago", { exact: true }).fill("Evidencia conservada");
      }
      await panel.getByRole("button", { name: "Ocultar datos" }).click();
      await expect(action).toBeFocused();
      await expect(page.getByRole("button", { name: "Datos de la partida 1", exact: true })).toHaveCount(0);
    }
    await expect(page.getByRole("dialog", { name: /Detalles de la partida|Datos de la partida/ })).toHaveCount(0);
    await expect(page.getByRole("button", { name: /sesión de trabajo|cierre de caja/i })).toHaveCount(0);
    await page.getByRole("button", { name: "Guardar borrador", exact: true }).click();
    await expect(page.getByRole("button", { name: "Guardar borrador", exact: true })).toBeDisabled();
    expect(reads).toBe(1); expect(writes).toBe(1); expect(sessionCalls).toBe(0); expect(positionReads).toBe(0);
  });
}

test("un comprobante financiero sin tercero principal no se contabiliza desde la vista", async ({ page, baseURL }) => {
  const scenario = financialVoucherScenario();
  const draft = { ...scenario.draft, mainPartyId: null, mainPartyName: null, mainPartyIdentification: null };
  let sends = 0;
  await installFinancialVoucherContext(page, baseURL!, scenario);
  await page.route("**/api/**", async route => {
    const path = new URL(route.request().url()).pathname;
    if (path.endsWith(`/accounting/manual/drafts/${draft.documentId}/send`)) {
      sends++; await route.fulfill({ status: 500, json: {} }); return;
    }
    if (path.endsWith(`/accounting/manual/drafts/${draft.documentId}`)) {
      await route.fulfill({ json: draft }); return;
    }
    await route.fallback();
  });
  await page.goto(`/dashboard/financial-traceability?document=${draft.documentId}`);
  await expect(page.getByText("Obligatorio para contabilizar.", { exact: false })).toBeVisible();
  await page.getByRole("button", { name: "Guardar comprobante", exact: true }).click();
  await expect(page.getByRole("alert").filter({ hasText: "tercero principal" })).toBeVisible();
  expect(sends).toBe(0);
});
