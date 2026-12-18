import { expect, test, type Locator, type Page } from "@playwright/test";
import { randomUUID } from "node:crypto";
import type { AccountingCostCenterPage, AccountingEntry, SaveVoucherDraft, VoucherDraft } from "../src/services/api/accounting";
import type { CustomerPaymentAcceptance, CustomerPaymentHistoryPage, ReceivableDetail } from "../src/services/api/receivables";
import type { CustomerAcceptance, SupplierAcceptance } from "../src/services/api/parties";
import { proposedAccountingDate } from "../src/lib/accounting-document-date";
import { financialVoucherScenario, installFinancialVoucherContext } from "./support/financial-voucher";
import { realAccountingAuxiliary, realAccountingContext, realAccountingWorkspace, realPartyRequest, selectRealCashForm, waitForRealPosting } from "./support/real-accounting-workspace";

for (const width of [1440, 768, 390]) {
  test(`corrige un comprobante conservando el original (${width})`, async ({ page, baseURL }, info) => {
    await page.setViewportSize({ width, height: 850 });
    const scenario = financialVoucherScenario();
    scenario.user.permissions.push("accounting.manual.correct-journal");
    const draft = scenario.draft;
    draft.voucherTypeCode = "Accounting";
    draft.description = "Descripción original";
    draft.status = "Posted";
    draft.sentAt = draft.occurredAt;
    draft.canEdit = false;
    draft.canSend = false;
    draft.financialEffects = { positions: [], payments: [], creditApplications: [], directMovements: [] };
    draft.row.status = "Posted";
    const centerId = "cccccccc-cccc-4ccc-8ccc-000000000001";
    for (const line of draft.lines) {
      line.value = { ...line.value, costCenterId: centerId, existingPosition: null, paymentEvidence: null };
    }
    let reads = 0;
    let writes = 0;
    let correctionId: string | undefined;
    await installFinancialVoucherContext(page, baseURL!, scenario);
    await page.route(`**/accounting/manual/drafts/${draft.documentId}`, async route => {
      expect(route.request().method()).toBe("GET");
      reads++;
      await route.fulfill({ json: draft });
    });
    await page.route(`**/accounting/manual/vouchers/${draft.documentId}/correction`, async route => {
      expect(route.request().method()).toBe("POST");
      const capture = route.request().postDataJSON();
      expect(capture.reason).toBe("Descripción transcrita con error");
      expect(capture.description).toBe("Descripción corregida");
      expect(capture.lines).toHaveLength(2);
      expect(capture.lines.map((line: { debit: number }) => line.debit)).toEqual([100, 0]);
      correctionId ??= capture.correctionId;
      expect(capture.correctionId).toBe(correctionId);
      writes++;
      if (width === 768 && writes === 1) {
        await route.fulfill({ status: 409, json: { detail: "El período del comprobante original está cerrado." } });
        return;
      }
      await route.fulfill({ status: 202, json: { documentId: capture.correctionId, status: "Posted" } });
    });

    await page.goto(`/dashboard/financial-traceability?document=${draft.documentId}`);
    const description = page.getByLabel("Descripción", { exact: true });
    await expect(description).toBeDisabled();
    await page.getByRole("button", { name: "Corregir comprobante", exact: true }).click();
    await expect(page.getByRole("button", { name: "Guardar borrador", exact: true })).toHaveCount(0);
    const save = page.getByRole("button", { name: "Guardar corrección", exact: true });
    await expect(save).toBeDisabled();
    await description.fill("Cambio que se descarta");
    await page.getByRole("button", { name: "Descartar cambios", exact: true }).click();
    await expect(description).toHaveValue("Descripción original");
    expect(writes).toBe(0);

    await page.getByRole("button", { name: "Corregir comprobante", exact: true }).click();
    await description.fill("Descripción corregida");
    await page.getByLabel("Motivo de la corrección").fill("Descripción transcrita con error");
    const debitInput = page.getByRole("row", { name: "Partida 1", exact: true }).getByLabel("Débito de la partida", { exact: true });
    await debitInput.fill("85");
    await save.click();
    const unbalanced = page.getByRole("alert").filter({ hasText: "Las partidas deben cuadrar" });
    await expect(unbalanced).toBeVisible();
    expect(writes).toBe(0);
    await debitInput.fill("100");
    await expect(unbalanced).toHaveCount(0);
    await save.scrollIntoViewIfNeeded();
    const screenshot = info.outputPath("edicion-comprobante.png");
    await page.screenshot({ path: screenshot });
    await info.attach("edición del comprobante", { path: screenshot, contentType: "image/png" });
    await save.click();
    if (width === 768) {
      await expect(page.getByRole("alert").filter({ hasText: "El período del comprobante original está cerrado." })).toBeVisible();
      await expect(description).toHaveValue("Descripción corregida");
      await save.click();
    }
    await expect(page.getByRole("button", { name: "Ver asiento de corrección" })).toBeVisible();
    await expect(page.getByText(/^Corregido · Documento interno/)).toBeVisible();
    await expect(description).toHaveValue("Descripción original");
    await expect(description).toBeDisabled();
    expect(writes).toBe(width === 768 ? 2 : 1);
    expect(reads).toBe(1);
  });
}

test("contabiliza la corrección de diario desde el navegador con API y SQL reales", async ({ page }) => {
  test.setTimeout(240_000);
  const context = await realAccountingWorkspace(page);
  const api = "/api/commerce/v1";
  const { scopedJson } = context;
  const party = await scopedJson<CustomerAcceptance>("POST", `${api}/customers`,
    await realPartyRequest(context, "Cliente QA corrección de diario"));
  const debit = await realAccountingAuxiliary(context, "5198", "Expense", "General", "Debit");
  const credit = await realAccountingAuxiliary(context, "2398", "Liability", "General", "Credit");
  const centers = await scopedJson<AccountingCostCenterPage>("GET", `${api}/accounting/cost-centers?isActive=true&pageSize=1`);
  expect(centers.items).toHaveLength(1);
  const { costCenterId } = centers.items[0];
  const id = randomUUID();
  const path = `${api}/accounting/manual/drafts/${id}`;
  const capture: SaveVoucherDraft = {
    documentId: id, documentType: "ManualAccountingVoucher", voucherTypeCode: "Accounting", payloadVersion: 4,
    occurredAt: proposedAccountingDate(context.timeZone), conceptCode: "MANUAL_VOUCHER", reference: null,
    description: "Registro original", mainPartyId: party.partyId, adjustment: null, rowVersion: null,
    lines: [
      { accountId: debit.accountId, partyId: party.partyId, costCenterId, description: "Gasto", debit: 100, credit: 0, lineId: randomUUID() },
      { accountId: credit.accountId, partyId: party.partyId, costCenterId, description: "Contrapartida", debit: 0, credit: 100, lineId: randomUUID() },
    ],
  };
  const draft = await scopedJson<VoucherDraft>("PUT", path, capture);
  await scopedJson("POST", `${path}/send`, { rowVersion: draft.rowVersion });
  await waitForRealPosting(context, id);
  await page.goto(`/dashboard/financial-traceability?document=${id}`);
  await page.getByRole("button", { name: "Corregir comprobante", exact: true }).click();
  await page.getByLabel("Motivo de la corrección").fill("Importe corregido en pruebas");
  await page.getByRole("row", { name: "Partida 1", exact: true }).getByLabel("Débito de la partida", { exact: true }).fill("85");
  await page.getByRole("row", { name: "Partida 2", exact: true }).getByLabel("Crédito de la partida", { exact: true }).fill("85");
  const saving = page.waitForResponse(response => response.request().method() === "POST" &&
    response.url().endsWith(`/manual/vouchers/${id}/correction`));
  await page.getByRole("button", { name: "Guardar corrección", exact: true }).click();
  const response = await saving;
  expect(response.ok(), await response.text()).toBe(true);
  const { documentId } = await response.json() as { documentId: string };
  await expect(page.getByRole("button", { name: "Ver asiento de corrección", exact: true })).toBeVisible();
  await waitForRealPosting(context, documentId);
  if (await page.getByRole("button", { name: "Actualizar estado", exact: true }).isVisible()) {
    await page.getByRole("button", { name: "Actualizar estado", exact: true }).click();
  }
  await expect(page.getByText(/^Corregido · Documento interno/)).toBeVisible();
  const entry = await scopedJson<AccountingEntry>("GET", `${api}/accounting/entries/by-document/${documentId}`);
  expect(entry.lines.map(line => [line.debit, line.credit])).toEqual([[0, 100], [100, 0], [85, 0], [0, 85]]);
  const original = await scopedJson<AccountingEntry>("GET", `${api}/accounting/entries/by-document/${id}`);
  expect(original.lines.map(line => [line.debit, line.credit])).toEqual([[100, 0], [0, 100]]);
});

type RealAccountingContext = Awaited<ReturnType<typeof realAccountingWorkspace>>;

async function verifyOpeningCorrection(page: Page, context: RealAccountingContext, payable: boolean) {
  const { scopedJson } = context;
  const api = "/api/commerce/v1";
  const party = await scopedJson<CustomerAcceptance | SupplierAcceptance>("POST", `${api}/${payable ? "suppliers" : "customers"}`,
    await realPartyRequest(context, "Tercero corrección de obligación"));
  const portfolio = await realAccountingAuxiliary(context, payable ? "2298" : "1398", payable ? "Liability" : "Asset",
    payable ? "Payable" : "Receivable", payable ? "Credit" : "Debit", null, true);
  const counterpart = await realAccountingAuxiliary(context, payable ? "5198" : "4198", payable ? "Expense" : "Revenue",
    "General", payable ? "Debit" : "Credit");
  const centers = await scopedJson<AccountingCostCenterPage>("GET", `${api}/accounting/cost-centers?isActive=true&pageSize=1`);
  const { costCenterId } = centers.items[0];
  const occurredAt = proposedAccountingDate(context.timeZone);
  const id = randomUUID();
  const path = `${api}/accounting/manual/drafts/${id}`;
  const capture: SaveVoucherDraft = {
    documentId: id, documentType: "ManualAccountingVoucher", voucherTypeCode: "Accounting", payloadVersion: 4,
    occurredAt, conceptCode: "MANUAL_VOUCHER", reference: `QA-${id.slice(0, 8)}`,
    description: "Apertura para corregir", mainPartyId: party.partyId, adjustment: null, rowVersion: null,
    lines: [
      { accountId: portfolio.accountId, partyId: party.partyId, costCenterId, description: "Obligación",
        debit: payable ? 0 : 100, credit: payable ? 100 : 0, dueDate: occurredAt, lineId: randomUUID() },
      { accountId: counterpart.accountId, partyId: party.partyId, costCenterId, description: "Contrapartida",
        debit: payable ? 100 : 0, credit: payable ? 0 : 100, lineId: randomUUID() },
    ],
  };
  const draft = await scopedJson<VoucherDraft>("PUT", path, capture);
  await scopedJson("POST", `${path}/send`, { rowVersion: draft.rowVersion });
  await waitForRealPosting(context, id);
  await page.goto(`/dashboard/financial-traceability?document=${id}`);
  await page.getByRole("button", { name: "Corregir comprobante", exact: true }).click();
  await page.getByLabel("Motivo de la corrección").fill("Corregir importe de apertura");
  await page.getByRole("row", { name: "Partida 1", exact: true })
    .getByLabel(payable ? "Crédito de la partida" : "Débito de la partida", { exact: true }).fill("85");
  await page.getByRole("row", { name: "Partida 2", exact: true })
    .getByLabel(payable ? "Débito de la partida" : "Crédito de la partida", { exact: true }).fill("85");
  const saving = page.waitForResponse(response => response.request().method() === "POST" &&
    response.url().endsWith(`/manual/vouchers/${id}/correction`));
  await page.getByRole("button", { name: "Guardar corrección", exact: true }).click();
  const response = await saving;
  expect(response.ok(), await response.text()).toBe(true);
  const { documentId } = await response.json() as { documentId: string };
  await waitForRealPosting(context, documentId);
  const repeated = await scopedJson<{ documentId: string; isDuplicate: boolean }>("POST",
    `${api}/accounting/manual/vouchers/${id}/correction`, response.request().postDataJSON());
  expect(repeated).toMatchObject({ documentId, isDuplicate: true });
  await expect(page.getByRole("button", { name: "Ver asiento de corrección", exact: true })).toBeVisible();
  const entry = await scopedJson<AccountingEntry>("GET", `${api}/accounting/entries/by-document/${documentId}`);
  expect(entry.lines.map(line => [line.debit, line.credit])).toEqual(payable
    ? [[100, 0], [0, 100], [0, 85], [85, 0]]
    : [[0, 100], [100, 0], [85, 0], [0, 85]]);
}

async function verifyReceiptReallocation(page: Page, context: RealAccountingContext) {
  const { scopedJson, businessId } = context;
  const api = "/api/commerce/v1";
  const name = `Cliente corrección ${randomUUID().slice(0, 8)}`;
  const customer = await scopedJson<CustomerAcceptance>("POST", `${api}/customers`, await realPartyRequest(context, name));
  const account = await realAccountingAuxiliary(context, "3198", "Equity", "General", "Credit");
  const centers = await scopedJson<AccountingCostCenterPage>("GET", `${api}/accounting/cost-centers?isActive=true&pageSize=1`);
  const center = centers.items[0];
  expect(center).toBeTruthy();
  async function chooseCenter(dialog: Locator, label: string) {
    if (centers.totalCount === 1) return;
    await dialog.getByRole("combobox", { name: label, exact: true }).click();
    await dialog.getByPlaceholder("Buscar centro por código o nombre…").fill(center.code);
    await dialog.getByRole("option", { name: `${center.code} · ${center.name}`, exact: true }).click();
  }
  const date = proposedAccountingDate(context.timeZone);
  const [original, first, second] = ["ORIGINAL", "DESTINO-A", "DESTINO-B"].map(prefix => ({
    receivableId: randomUUID(), documentNumber: `${prefix}-${randomUUID().slice(0, 8)}`,
  }));
  await scopedJson("POST", `${api}/receivables/preexisting/import`, {
    businessId, costCenterId: center.costCenterId, items: [original, first, second].map(item => ({
      ...item, customerId: customer.customerId, issuedAt: date, dueDate: date, amount: 100,
      counterpartAccountId: account.accountId,
    })),
  });
  for (const invoice of [original, first, second]) await waitForRealPosting(context, invoice.receivableId);

  await page.goto("/dashboard/receivables");
  await page.getByRole("button", { name: "Abono a cartera", exact: true }).click();
  const wizard = page.getByRole("dialog", { name: "Abono a cartera", exact: true });
  await wizard.getByRole("combobox", { name: "Seleccionar cliente", exact: true }).click();
  await page.getByPlaceholder("Buscar por nombre o identificación…").fill(name);
  await page.getByRole("option").filter({ hasText: name }).click();
  await chooseCenter(wizard, "Centro de costo del pago");
  await wizard.getByLabel(`Abono para ${original.documentNumber}`, { exact: true }).fill("100");
  await wizard.getByRole("button", { name: "Ir a pagar", exact: true }).click();
  await page.getByRole("menuitem", { name: "Pago directo", exact: true }).click();
  await selectRealCashForm(page, wizard);
  const paymentWrite = page.waitForResponse(response => response.request().method() === "POST" &&
    response.url().endsWith("/receivable-payments/confirm"));
  await wizard.getByRole("button", { name: "Sin imprimir", exact: true }).click();
  const paid = await paymentWrite;
  expect(paid.ok(), await paid.text()).toBe(true);
  const payment = await paid.json() as CustomerPaymentAcceptance;
  await waitForRealPosting(context, payment.paymentId);
  await expect(wizard).toBeHidden();
  await page.getByRole("tab", { name: "Recaudos", exact: true }).click();
  const paymentRow = page.getByRole("row").filter({ hasText: payment.documentNumber });
  await paymentRow.getByRole("button", { name: "Corregir aplicaciones", exact: true }).click();
  const correction = page.getByRole("dialog", { name: "Corregir aplicaciones del recibo", exact: true });
  await expect(correction).toContainText(original.documentNumber);
  await chooseCenter(correction, "Centro de costo");
  const save = correction.getByRole("button", { name: "Guardar corrección", exact: true });
  await expect(save).toBeDisabled();
  await correction.getByLabel("Motivo de la corrección").fill("Reasignación verificada E2E");
  for (const [position, amount] of [[first, "60"], [second, "40"]] as const) {
    await correction.getByRole("combobox", { name: "Agregar factura", exact: true }).click();
    await correction.getByPlaceholder("Buscar por número de factura…").fill(position.documentNumber);
    await correction.getByRole("option").filter({ hasText: position.documentNumber }).click();
    await correction.getByLabel(`Valor para ${position.documentNumber}`, { exact: true }).fill(amount);
  }
  await expect(save).toBeEnabled();
  await correction.screenshot({ path: test.info().outputPath("recibo-distribucion-real.png") });
  const historyPath = /\/receivable-payments(?:\?|$)/;
  let resumeHistory!: () => void;
  const historyPaused = new Promise<void>(resolve => { resumeHistory = resolve; });
  await page.route(historyPath, async route => { await historyPaused; await route.continue(); });
  let documentId: string;
  try {
    const captureWrite = page.waitForResponse(response => response.request().method() === "POST" &&
      response.url().endsWith("/allocation-correction"));
    await save.click();
    const response = await captureWrite;
    expect(response.ok(), await response.text()).toBe(true);
    ({ documentId } = await response.json() as { documentId: string });
    await waitForRealPosting(context, documentId);
    const repeated = await scopedJson<{ documentId: string; isDuplicate: boolean }>("POST",
      `${api}/accounting/manual/receipts/${payment.paymentId}/allocation-correction`, response.request().postDataJSON());
    expect(repeated).toMatchObject({ documentId, isDuplicate: true });
    await correction.getByRole("button", { name: "Cerrar", exact: true }).click();
    await expect(paymentRow.getByRole("button", { name: "Ver corrección", exact: true })).toBeVisible();
  } finally {
    resumeHistory();
    await page.unroute(historyPath);
  }

  const entry = await scopedJson<AccountingEntry>("GET", `${api}/accounting/entries/by-document/${documentId}`);
  expect(entry.lines.map(line => [line.debit, line.credit])).toEqual([[100, 0], [0, 60], [0, 40]]);
  expect(new Set(entry.lines.map(line => line.accountId)).size).toBe(1);
  const history = await scopedJson<CustomerPaymentHistoryPage>("GET", `${api}/customers/${customer.customerId}/payments?page=1&pageSize=25`);
  expect(history.items).toHaveLength(1);
  expect(history.items[0]).toMatchObject({ paymentId: payment.paymentId, totalAmount: 100, netAppliedAmount: 100,
    allocationCorrectionId: documentId, payments: [{ methodCode: "Cash", amount: 100 }],
  });
  expect(history.items[0].applications).toEqual(expect.arrayContaining([
    expect.objectContaining({ receivableId: first.receivableId, amount: 60 }),
    expect.objectContaining({ receivableId: second.receivableId, amount: 40 }),
  ]));
  for (const [position, balance] of [[original, 100], [first, 40], [second, 60]] as const) {
    const current = await scopedJson<ReceivableDetail>("GET", `${api}/receivables/${position.receivableId}`);
    expect(current.outstandingAmount).toBe(balance);
  }
}

test("contabiliza y corrige recibos y obligaciones con API y SQL reales", async ({ page }) => {
  test.setTimeout(480_000);
  const context = await realAccountingContext(page);
  try {
    await test.step("Reasignar un recibo y verificar caja, saldos e idempotencia", () => verifyReceiptReallocation(page, context));
    await test.step("Corregir una cuenta por cobrar", () => verifyOpeningCorrection(page, context, false));
    await test.step("Corregir una cuenta por pagar", () => verifyOpeningCorrection(page, context, true));
  } finally {
    await page.request.post("/api/auth/logout");
  }
});
