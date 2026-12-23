import { expect, test, type Locator, type Page } from "@playwright/test";
import { createHash, randomUUID } from "node:crypto";
import type { AccountingCostCenterPage, AccountingEntry, AccountingOpenPosition, SaveVoucherDraft, VoucherDraft } from "../src/services/api/accounting";
import type { PaymentMethod, PaymentMethodPage } from "../src/services/api/payment-methods";
import type { WithholdingRule } from "../src/services/api/taxation";
import type { CustomerPaymentAcceptance, CustomerPaymentHistoryPage, ReceivableDetail } from "../src/services/api/receivables";
import type { CustomerAcceptance, SupplierAcceptance } from "../src/services/api/parties";
import { proposedAccountingDate } from "../src/lib/accounting-document-date";
import { financialVoucherScenario, installFinancialVoucherContext } from "./support/financial-voucher";
import { realAccountingAuxiliary, realAccountingContext, realAccountingWorkspace, realPartyRequest, waitForRealPosting } from "./support/real-accounting-workspace";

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
    draft.row.entryId = draft.documentId;
    const centerId = "cccccccc-cccc-4ccc-8ccc-000000000001";
    for (const line of draft.lines) {
      line.value = { ...line.value, costCenterId: centerId, existingPosition: null, paymentEvidence: null };
    }
    let editChecks = 0;
    let reads = 0;
    let positionReads = 0;
    let writes = 0;
    let correctionId: string | undefined;
    await installFinancialVoucherContext(page, baseURL!, scenario);
    await page.route("**/accounting/open-positions?**", async route => {
      positionReads++;
      expect(new URL(route.request().url()).searchParams.get("partyId")).toBe(draft.mainPartyId);
      await route.fulfill({ json: { items: [{
        subledgerId: scenario.positionId, subledgerKind: "Payable", documentNumber: "DOC-TERCERO",
        occurredAt: draft.occurredAt, currencyCode: "COP", outstandingAmount: 150, availableAmount: 150,
      }], page: 1, pageSize: 10, totalCount: 1 } });
    });
    await page.route(`**/accounting/manual/vouchers/${draft.documentId}/edit-availability?*`, async route => {
      editChecks++;
      expect(new URL(route.request().url()).searchParams.get("versionId")).toBe(draft.documentId);
      await route.fulfill({ json: true });
    });
    await page.route(`**/accounting/manual/drafts/${draft.documentId}`, async route => {
      expect(route.request().method()).toBe("GET");
      reads++;
      await route.fulfill({ json: draft });
    });
    await page.route("**/accounting/entries/by-document/*", async route => {
      const id = new URL(route.request().url()).pathname.split("/").at(-1);
      const isCorrection = id === correctionId;
      const lines = draft.lines.map(({ value, accountCode, accountName }, index) => ({
        ...value, accountCode, accountName, lineNumber: index + 1,
      }));
      const adjustedLines = [
        ...lines.map(line => ({ ...line, debit: line.credit, credit: line.debit })),
        ...lines.map(line => ({ ...line, description: "Partida corregida" })),
      ];
      await route.fulfill({ json: {
        entryId: id, sourceDocumentId: id, entryNumber: "ASI-ORIGINAL",
        description: isCorrection ? "Descripción corregida" : draft.description, debitTotal: 100, creditTotal: 100,
        lines: isCorrection ? adjustedLines : lines,
      } });
    });
    await page.route(`**/accounting/manual/vouchers/${draft.documentId}/correction`, async route => {
      expect(route.request().method()).toBe("POST");
      const capture = route.request().postDataJSON();
      expect(capture.reason).toBe("Edición desde el comprobante");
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
    expect(positionReads).toBe(0);
    expect(editChecks).toBe(0);
    await page.getByRole("button", { name: "Editar comprobante", exact: true }).click();
    const documents = page.getByRole("region", { name: "Documentos pendientes del tercero" });
    await expect(documents.getByRole("row", { name: "Documento DOC-TERCERO", exact: true })).toBeVisible();
    expect(editChecks).toBe(1);
    await expect(documents.getByRole("button", { name: "Agregar a partidas" })).toHaveCount(0);
    await page.getByRole("button", { name: "Ocultar documentos", exact: true }).click();
    await expect(documents).toHaveCount(0);
    await page.getByRole("button", { name: "Ver documentos", exact: true }).click();
    await expect(documents.getByText("DOC-TERCERO", { exact: true })).toBeVisible();
    expect(positionReads).toBe(1);
    await expect(page.getByRole("button", { name: "Guardar borrador", exact: true })).toHaveCount(0);
    const save = page.getByRole("button", { name: "Guardar cambios", exact: true });
    await expect(save).toBeDisabled();
    await description.fill("Cambio que se descarta");
    await page.getByRole("button", { name: "Descartar cambios", exact: true }).click();
    await expect(description).toHaveValue("Descripción original");
    expect(writes).toBe(0);

    await page.getByRole("button", { name: "Editar comprobante", exact: true }).click();
    await description.fill("Descripción corregida");
    await expect(page.getByLabel("Motivo de la corrección")).toHaveCount(0);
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
    await expect(page.getByRole("button", { name: "Ver asiento de corrección" })).toHaveCount(0);
    await expect(page.getByText(/^Contabilizado · Documento interno/)).toBeVisible();
    await expect(description).toHaveValue("Descripción corregida");
    await expect(page.getByLabel("Descripción de la partida", { exact: true }).first()).toHaveValue("Partida corregida");
    await expect(description).toBeDisabled();
    expect(writes).toBe(width === 768 ? 2 : 1);
    expect(reads).toBe(1);
  });
}

test("documento soporte contabilizado queda fuera de la edición manual", async ({ page, baseURL }) => {
  test.skip(process.env.AURALY_E2E_TARGET === "dev", "Escenario de interfaz con respuestas simuladas.");
  const scenario = financialVoucherScenario();
  scenario.user.permissions.push("accounting.manual.correct-journal");
  const draft = scenario.draft;
  draft.voucherTypeCode = "SupportDocument";
  draft.row.fiscalDocumentType = "SupportDocument";
  draft.sentAt = draft.occurredAt;
  draft.status = draft.row.status = "Posted";
  draft.canEdit = draft.canSend = false;
  await installFinancialVoucherContext(page, baseURL!, scenario);
  await page.route(`**/accounting/manual/drafts/${draft.documentId}`, route => route.fulfill({ json: draft }));
  await page.goto(`/dashboard/financial-traceability?document=${draft.documentId}`);
  await expect(page.getByText(/se gestiona desde su proceso DIAN/)).toBeVisible();
  await expect(page.getByRole("button", { name: /Editar comprobante|Editar recibo/ })).toHaveCount(0);
  await expect(page.getByLabel("Descripción", { exact: true })).toBeDisabled();
});

test("un recibo de caja asociado a un turno remite a Anular recaudo", async ({ page, baseURL }) => {
  test.skip(process.env.AURALY_E2E_TARGET === "dev", "Escenario de interfaz con respuestas simuladas.");
  await page.setViewportSize({ width: 390, height: 850 });
  const scenario = financialVoucherScenario();
  scenario.user.permissions.push("accounting.manual.correct-journal", "receivables.payments.create");
  const { draft, positionId } = scenario;
  draft.voucherTypeCode = "CashReceipt";
  draft.workSessionId = randomUUID();
  draft.sentAt = draft.occurredAt;
  draft.status = draft.row.status = "Posted";
  draft.row.entryId = randomUUID();
  draft.row.entryNumber = "ASI-001";
  const centerId = "cccccccc-cccc-4ccc-8ccc-000000000001";
  draft.lines[0].value = { ...draft.lines[0].value, debit: 0, credit: 100, costCenterId: centerId,
    existingPosition: { subledgerKind: "Receivable", subledgerId: positionId } };
  draft.lines[1].value = { ...draft.lines[1].value, debit: 100, credit: 0, costCenterId: centerId };
  draft.financialEffects = { positions: [], creditApplications: [], directMovements: [],
    payments: [{ paymentId: randomUUID(), advanceAmount: 0, allocations: [{ positionId }] }] };
  await installFinancialVoucherContext(page, baseURL!, scenario);
  await page.route(`**/accounting/manual/drafts/${draft.documentId}`, route => route.fulfill({ json: draft }));
  await page.goto(`/dashboard/cash-receipts?document=${scenario.documentId}`);
  await expect(page.getByText(/Para corregir el recaudo, usa Anular recaudo/)).toBeVisible();
  await expect(page.getByRole("button", { name: "Editar recibo", exact: true })).toHaveCount(0);
});

for (const receipt of [false, true]) {
  test(`la impresión conserva el número y muestra las cuentas corregidas (${receipt ? "recibo" : "manual"})`, async ({page, baseURL}) => {
    const scenario = financialVoucherScenario();
    const {draft, documentId} = scenario;
    const correctionId = randomUUID();
    draft.voucherTypeCode = receipt ? "CashReceipt" : "Accounting";
    draft.status = draft.row.status = "Posted";
    draft.sentAt = draft.occurredAt;
    draft.reversalDocumentId = correctionId;
    draft.reversalStatus = "Posted";
    draft.reversalCorrectionReason = "Auxiliar corregido";
    draft.row.reversalIsCorrection = true;
    draft.row.entryId = randomUUID();
    draft.row.entryNumber = "ASI-000001";
    draft.row.sourceDocumentNumber = receipt ? "RC-000001" : "ASI-000001";
    const number = draft.row.sourceDocumentNumber;
    await installFinancialVoucherContext(page, baseURL!, scenario);
    await page.route(`**/accounting/manual/drafts/${documentId}`, route => route.fulfill({json:draft}));
    const readEntries: string[] = [];
    await page.route(`**/accounting/postings/by-document/${documentId}`, route => route.fulfill({json:{status:"Posted", sourceDocumentType:"ManualAccountingVoucher"}}));
    await page.route("**/accounting/entries/by-document/*", route => {
      const id = new URL(route.request().url()).pathname.split("/").at(-1)!;
      readEntries.push(id);
      const adjusted = id === correctionId;
      const line = (lineNumber: number, accountCode: string, debit: number, credit: number) => ({lineNumber, accountCode,
        accountName: "Auxiliar " + accountCode, description:"Partida de prueba",debit,credit});
      const original = [line(1,"110505",100,0),line(2,"130505",0,100)];
      const reversal = [line(1,"110505",0,100),line(2,"130505",100,0)];
      const lines = adjusted ? receipt ? [reversal[1],line(2,"130510",0,100)]
        : [...reversal,line(3,"110505",100,0),line(4,"130510",0,100)] : original;
      return route.fulfill({json:{sourceDocumentId:id,sourceDocumentType:"ManualAccountingVoucher",
        entryNumber:adjusted?"ASI-000002":"ASI-000001", occurredAt:draft.occurredAt, postedAt:draft.occurredAt,
        description:adjusted?"Descripción corregida":"Descripción original",debitTotal:100,creditTotal:100,lines}});
    });
    await page.goto(`/dashboard/${receipt?"cash-receipts":"financial-traceability"}?document=${documentId}`);
    await page.getByRole("button",{name:"Ver comprobante contabilizado",exact:true}).click();
    const modal = page.getByRole("dialog");
    await expect(modal.getByRole("heading",{name:"Comprobante contable " + number,exact:true})).toBeVisible();
    await expect(modal.getByText("130510",{exact:true})).toBeVisible();
    await expect(modal.getByText("130505",{exact:true})).toHaveCount(0);
    await modal.getByRole("button",{name:"Abrir reporte",exact:true}).click();
    await expect(modal.getByText("Comprobante contable " + number,{exact:true}).first()).toBeVisible();
    await expect(modal.getByText("130510",{exact:true})).toBeVisible();
    await expect(modal.getByText("130505",{exact:true})).toHaveCount(0);
    expect(readEntries.sort()).toEqual([documentId,correctionId].sort());
  });
}

for (const cash of [false, true]) test(`contabiliza la corrección de diario ${cash ? "con efectivo" : "sin tesorería"} desde el navegador con API y SQL reales`, async ({ page }) => {
  test.setTimeout(240_000);
  const context = await realAccountingWorkspace(page);
  const api = "/api/commerce/v1";
  const { scopedJson } = context;
  const party = await scopedJson<CustomerAcceptance>("POST", `${api}/customers`,
    await realPartyRequest(context, "Cliente QA corrección de diario"));
  const debit = cash ? await realAccountingAuxiliary(context, "1109", "Asset", "Cash", "Debit")
    : await realAccountingAuxiliary(context, "5198", "Expense", "General", "Debit");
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
  await page.getByRole("button", { name: "Editar comprobante", exact: true }).click();
  await expect(page.getByLabel("Motivo de la corrección")).toHaveCount(0);
  await page.getByLabel("Descripción", { exact: true }).fill("Registro corregido");
  await page.getByRole("row", { name: "Partida 1", exact: true }).getByLabel("Débito de la partida", { exact: true }).fill("85");
  await page.getByRole("row", { name: "Partida 2", exact: true }).getByLabel("Crédito de la partida", { exact: true }).fill("85");
  const saving = page.waitForResponse(response => response.request().method() === "POST" &&
    response.url().endsWith(`/manual/vouchers/${id}/correction`));
  await page.getByRole("button", { name: "Guardar cambios", exact: true }).click();
  const response = await saving;
  expect(response.ok(), await response.text()).toBe(true);
  const { documentId } = await response.json() as { documentId: string };
  await expect(page.getByRole("button", { name: "Ver asiento de corrección", exact: true })).toHaveCount(0);
  await waitForRealPosting(context, documentId);
  if (await page.getByRole("button", { name: "Actualizar estado", exact: true }).isVisible()) {
    await page.getByRole("button", { name: "Actualizar estado", exact: true }).click();
  }
  await expect(page.getByText(/^Contabilizado · Documento interno/)).toBeVisible();
  const entry = await scopedJson<AccountingEntry>("GET", `${api}/accounting/entries/by-document/${documentId}`);
  expect(entry.lines.map(line => [line.debit, line.credit])).toEqual([[0, 100], [100, 0], [85, 0], [0, 85]]);
  const original = await scopedJson<AccountingEntry>("GET", `${api}/accounting/entries/by-document/${id}`);
  expect(original.lines.map(line => [line.debit, line.credit])).toEqual([[100, 0], [0, 100]]);
  await page.reload();
  await expect(page.getByLabel("Descripción", { exact: true })).toHaveValue("Registro corregido");
  const correctedLine = page.getByRole("row", { name: "Partida 1", exact: true });
  await expect(correctedLine.getByLabel("Débito de la partida", { exact: true })).toHaveValue(/^\D*85(?:[,.]0+)?$/);
  await page.getByRole("button", { name: "Editar comprobante", exact: true }).click();
  await expect(page.getByLabel("Descripción", { exact: true })).toHaveValue("Registro corregido");
  await page.getByLabel("Descripción", { exact: true }).fill("Registro definitivo");
  await correctedLine.getByLabel("Débito de la partida", { exact: true }).fill("73");
  await page.getByRole("row", { name: "Partida 2", exact: true }).getByLabel("Crédito de la partida", { exact: true }).fill("73");
  const secondWrite = page.waitForResponse(r => r.request().method() === "POST" && r.url().endsWith(`/manual/vouchers/${id}/correction`));
  await page.getByRole("button", { name: "Guardar cambios", exact: true }).click();
  const secondResponse = await secondWrite;
  expect(secondResponse.ok(), await secondResponse.text()).toBe(true);
  const second = await secondResponse.json() as { documentId: string };
  await waitForRealPosting(context, second.documentId);
  const endpoint = `${api}/accounting/manual/vouchers/${id}/correction`;
  for (const accepted of [response, secondResponse]) {
    const replay = await scopedJson("POST", endpoint, accepted.request().postDataJSON());
    expect(replay).toMatchObject({ isDuplicate: true, documentId: (await accepted.json()).documentId });
  }
  expect((await context.scopedResponse("POST", endpoint, { ...response.request().postDataJSON(), correctionId: randomUUID() })).status).toBe(409);
  const finalEntry = await scopedJson<AccountingEntry>("GET", `${api}/accounting/entries/by-document/${second.documentId}`);
  expect(finalEntry.lines.map(line => [line.debit, line.credit])).toEqual([[0,85],[85,0],[73,0],[0,73]]);
  await page.reload();
  await expect(page.getByLabel("Descripción", { exact: true })).toHaveValue("Registro definitivo");
  await page.getByRole("button", { name: "Editar comprobante", exact: true }).click();
  await expect(correctedLine.getByLabel("Débito de la partida", { exact: true })).toHaveValue(/^\D*73(?:[,.]0+)?$/);
  await page.getByRole("button", { name: "Descartar cambios", exact: true }).click();
  await page.getByRole("button", { name: "Ver comprobante contabilizado", exact: true }).click();
  const report = page.getByRole("dialog", { name: `Comprobante contable ${original.entryNumber}` });
  await expect(report.getByText("Registro definitivo", { exact: true })).toBeVisible();
  await page.screenshot({ path: test.info().outputPath("generico-segunda-edicion.png") });
  await report.getByRole("button", { name: "Abrir reporte", exact: true }).click();
  await expect(page.getByText("Registro definitivo", { exact: false }).last()).toBeVisible();
});

type RealAccountingContext = Awaited<ReturnType<typeof realAccountingWorkspace>>;

async function findRecaudo(page: Page, documentNumber: string) {
  await page.getByRole("tab", { name: "Recaudos", exact: true }).click();
  const search = page.getByPlaceholder("Número de documento o identificación", { exact: true });
  if (!(await search.isVisible())) await page.locator("summary").filter({ hasText: /^Filtros$/ }).click();
  await search.fill(documentNumber);
  const row = page.getByRole("row").filter({ hasText: documentNumber });
  await expect(row).toHaveCount(1, { timeout: 30_000 });
  return row;
}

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
  await page.getByRole("button", { name: "Editar comprobante", exact: true }).click();
  await expect(page.locator("#voucher-documents-content")).toContainText("Obligaciones registradas en el comprobante");
  await expect(page.locator("#voucher-documents-content")).toContainText(capture.reference!);
  await expect(page.getByRole("region", { name: "Documentos pendientes del tercero" })).toBeVisible();
  await expect(page.getByLabel("Motivo de la corrección")).toHaveCount(0);
  await page.getByRole("row", { name: "Partida 1", exact: true })
    .getByLabel(payable ? "Crédito de la partida" : "Débito de la partida", { exact: true }).fill("85");
  await page.getByRole("row", { name: "Partida 2", exact: true })
    .getByLabel(payable ? "Débito de la partida" : "Crédito de la partida", { exact: true }).fill("85");
  const saving = page.waitForResponse(response => response.request().method() === "POST" &&
    response.url().endsWith(`/manual/vouchers/${id}/correction`));
  await page.getByRole("button", { name: "Guardar cambios", exact: true }).click();
  const response = await saving;
  expect(response.ok(), await response.text()).toBe(true);
  const { documentId } = await response.json() as { documentId: string };
  await waitForRealPosting(context, documentId);
  const repeated = await scopedJson<{ documentId: string; isDuplicate: boolean }>("POST",
    `${api}/accounting/manual/vouchers/${id}/correction`, response.request().postDataJSON());
  expect(repeated).toMatchObject({ documentId, isDuplicate: true });
  await expect(page.getByRole("button", { name: "Ver asiento de corrección", exact: true })).toHaveCount(0);
  const entry = await scopedJson<AccountingEntry>("GET", `${api}/accounting/entries/by-document/${documentId}`);
  expect(entry.lines.map(line => [line.debit, line.credit])).toEqual(payable
    ? [[100, 0], [0, 100], [0, 85], [85, 0]]
    : [[0, 100], [100, 0], [85, 0], [0, 85]]);
  await page.reload();
  await page.getByRole("button", { name: "Editar comprobante", exact: true }).click();
  const documents = page.locator("#voucher-documents-content");
  await expect(documents).toContainText(capture.reference!);
  const first = page.getByRole("row", { name: "Partida 1", exact: true }).getByLabel(payable ? "Crédito de la partida" : "Débito de la partida", { exact: true });
  await expect(first).toHaveValue(/^\D*85(?:[,.]0+)?$/);
  await first.fill("70");
  await page.getByRole("row", { name: "Partida 2", exact: true }).getByLabel(payable ? "Débito de la partida" : "Crédito de la partida", { exact: true }).fill("70");
  const saveAgain = page.waitForResponse(r => r.request().method() === "POST" && r.url().endsWith(`/manual/vouchers/${id}/correction`));
  await page.getByRole("button", { name: "Guardar cambios", exact: true }).click();
  const result = await saveAgain;
  expect(result.ok(), await result.text()).toBe(true);
  const current = (await result.json()).documentId;
  await waitForRealPosting(context, current);
  const updated = await scopedJson<VoucherDraft>("GET", path);
  expect(updated.reversalDocumentId).toBe(current);
  expect(updated.paymentVersion?.openings).toMatchObject([{ amount: 70, subledgerKind: payable ? "Payable" : "Receivable" }]);
  await page.reload();
  await page.getByRole("button", { name: "Editar comprobante", exact: true }).click();
  await expect(first).toHaveValue(/^\D*70(?:[,.]0+)?$/);

  // A payment may arrive between opening the editor and saving.
  const money = await realAccountingAuxiliary(context, "1109", "Asset", "Cash", "Debit");
  const linked = updated.paymentVersion!.openings![0].positionId;
  expect(linked).toBeTruthy();
  async function postMovement(voucherTypeCode: string, lines: SaveVoucherDraft["lines"]) {
    const documentId = randomUUID();
    const url = `${api}/accounting/manual/drafts/${documentId}`;
    const pending = await scopedJson<VoucherDraft>("PUT", url, {
      ...capture, documentId, reference: null, voucherTypeCode, lines,
    });
    const sent = await scopedJson<VoucherDraft>("POST", url + "/send", { rowVersion: pending.rowVersion });
    await waitForRealPosting(context, documentId);
    return sent;
  }
  const dimensions = { partyId: party.partyId, costCenterId, description: "Abono de prueba" };
  if (payable) {
    const advance = await realAccountingAuxiliary(context, "1330", "Asset", "SupplierAdvance", "Debit", null, true);
    const prepayment = await postMovement("Disbursement", [
      { ...dimensions, lineId: randomUUID(), accountId: advance.accountId, debit: 20, credit: 0 },
      { ...dimensions, lineId: randomUUID(), accountId: money.accountId, debit: 0, credit: 20 },
    ]);
    const credit = prepayment.financialEffects!.positions[0].positionId!;
    await postMovement("Accounting", [
      { ...dimensions, lineId: randomUUID(), accountId: portfolio.accountId, debit: 20, credit: 0,
        existingPosition: { subledgerKind: "Payable", subledgerId: linked! } },
      { ...dimensions, lineId: randomUUID(), accountId: advance.accountId, debit: 0, credit: 20,
        existingPosition: { subledgerKind: "SupplierCredit", subledgerId: credit } },
    ]);
  } else {
    await postMovement("CashReceipt", [
      { ...dimensions, lineId: randomUUID(), accountId: money.accountId, debit: 70, credit: 0 },
      { ...dimensions, lineId: randomUUID(), accountId: portfolio.accountId, debit: 0, credit: 70,
        existingPosition: { subledgerKind: "Receivable", subledgerId: linked! } },
    ]);
  }
  await page.getByLabel("Descripción", { exact: true }).fill("Esta edición se debe rechazar");
  const conflict = page.waitForResponse(r => r.request().method() === "POST" && r.url().endsWith(`/manual/vouchers/${id}/correction`));
  await page.getByRole("button", { name: "Guardar cambios", exact: true }).click();
  expect((await conflict).status()).toBe(409);
  expect((await scopedJson<VoucherDraft>("GET", path)).reversalDocumentId).toBe(current);
  await page.getByRole("button", { name: "Descartar cambios", exact: true }).click();
  await page.getByRole("button", { name: "Editar comprobante", exact: true }).click();
  await expect(page.getByRole("alert").filter({hasText: payable ? "un anticipo o saldo a favor aplicado" : "un recaudo registrado"})).toBeVisible();
  await expect(first).toBeDisabled();
  await page.screenshot({path: test.info().outputPath(payable ? "anticipo-aplicado.png" : "cartera-pagada.png")});
}

async function verifyManualReceipt(page: Page, context: RealAccountingContext, manualReceiptId: string, workSessionId?: string) {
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

  let sessionPaymentId: string | undefined;
  let sessionCashForm: PaymentMethod | undefined;
  if (manualReceiptId) {
    const target = await scopedJson<{ items: AccountingOpenPosition[] }>("GET",
      `${api}/accounting/open-positions?subledgerKind=Receivable&subledgerId=${original.receivableId}`);
    const { items: [cashType] } = await scopedJson<PaymentMethodPage>("GET",
      `${api}/payment-methods?page=1&pageSize=1&methodCode=Cash`);
    expect(cashType?.paymentTypeId, "La sede QA necesita el tipo de pago Efectivo").toBeTruthy();
    const [originalCash, newCash, taxAccount] = await Promise.all([
      realAccountingAuxiliary(context, "1109", "Asset", "Cash", "Debit"),
      realAccountingAuxiliary(context, "1109", "Asset", "Cash", "Debit"),
      realAccountingAuxiliary(context, "1355", "Asset", "General", "Debit"),
    ]);
    const suffix = randomUUID().slice(0, 8);
    async function createReceiptForm(prefix: string, accountId: string) {
      const paymentMethodId = randomUUID();
      const { method } = await scopedJson<{method: PaymentMethod}>("PUT", `${api}/payment-methods/${paymentMethodId}`, {
        paymentMethodId, paymentTypeId: cashType.paymentTypeId, name: `Caja recibo ${prefix} ${suffix}`,
        code: `${prefix}-${suffix}`, accountId, isActive: true, sortOrder: 1,
        useForReceipts: true, useForVouchers: true, useForSales: false, useForSupplierPayments: false, useForPayroll: false,
      });
      return method;
    }
    const cash = await createReceiptForm("CR1", originalCash.accountId);
    const path = `${api}/accounting/manual/drafts/${manualReceiptId}`;
    const capture: SaveVoucherDraft = {
      documentId: manualReceiptId, workSessionId, documentType: "ManualAccountingVoucher", voucherTypeCode: "CashReceipt", payloadVersion: 4,
      occurredAt: date, conceptCode: "MANUAL_VOUCHER", reference: null, description: "Recibo de prueba para editar",
      mainPartyId: customer.partyId, adjustment: null, rowVersion: null,
      lines: [
        { accountId: cash.accountId, partyId: customer.partyId, costCenterId: center.costCenterId, description: "Efectivo",
          debit: 100, credit: 0, lineId: randomUUID(), financialGroupId: manualReceiptId,
          paymentEvidence: { paymentMethodId: cash.paymentMethodId, paymentMethodTypeCode: cash.methodCode,
            paymentMethodVersion: cash.version, paymentMethodCode: cash.code, paymentMethodName: cash.name, tenderedAmount: 100 } },
        { accountId: target.items[0].accountId, partyId: customer.partyId, costCenterId: center.costCenterId, description: "Aplicación",
          debit: 0, credit: 100, lineId: randomUUID(), financialGroupId: manualReceiptId,
          existingPosition: { subledgerKind: "Receivable", subledgerId: original.receivableId } },
      ],
    };
    const draft = await scopedJson<VoucherDraft>("PUT", path, capture);
    await scopedJson("POST", `${path}/send`, { rowVersion: draft.rowVersion });
    await waitForRealPosting(context, manualReceiptId);

    if (workSessionId) {
      const posted = await scopedJson<VoucherDraft>("GET", path);
      expect(posted.workSessionId).toBe(workSessionId);
      sessionPaymentId = posted.financialEffects!.payments[0].paymentId;
      sessionCashForm = cash;
    } else {
      const method = await createReceiptForm("CR2", newCash.accountId);
      const rule = await scopedJson<WithholdingRule>("POST", `${api}/taxation/withholding-rules`, {
        businessId, code: `RFV-${suffix}`, name: `Retefuente recibo ${suffix}`,
        kind: "IncomeTax", rate: 10, minimumBase: 0, isActive: true, saleAccountId: taxAccount.accountId,
      });
      const originalEntry = await scopedJson<AccountingEntry>("GET", `${api}/accounting/entries/by-document/${manualReceiptId}`);
      const editorPath = `/dashboard/cash-receipts?document=${manualReceiptId}`;
      const endpoint = `${api}/accounting/manual/receipts/${manualReceiptId}/correction`;
      async function startEditing() {
        await page.goto(editorPath);
        await page.getByRole("button", { name: "Editar recibo", exact: true }).click();
        await expect(page.getByRole("region", { name: "Documentos pendientes del tercero" })).toBeVisible();
        await expect(page.getByLabel("Motivo de la corrección")).toHaveCount(0);
        await expect(page.getByText(/Se guardará un asiento vinculado|Ver asiento de corrección/)).toHaveCount(0);
      }
      const invoice = (position: typeof original) => page.getByRole("row", { name: `Documento ${position.documentNumber}`, exact: true });
      const abono = (position: typeof original) => invoice(position).getByLabel(`Abono a ${position.documentNumber}`, { exact: true });
      async function setApplication(position: typeof original, amount: string, update = false) {
        await abono(position).fill(amount);
        await invoice(position).getByRole("button", { name: update ? "Actualizar abono" : "Agregar a partidas", exact: true }).click();
      }
      const tax = page.getByRole("region", { name: `Retención de ${first.documentNumber}`, exact: true });
      async function setRetention(base: string, amount: string, edit = false) {
        await invoice(first).getByRole("button", { name: "Retención del cliente", exact: true }).click();
        if (edit) {
          await tax.getByRole("button", { name: `Editar retención ${rule.name}`, exact: true }).click();
          await expect(tax.getByLabel("Valor retenido")).toHaveValue("4");
        } else {
          await tax.getByLabel("Retención", { exact: true }).click();
          await page.getByRole("option").filter({ hasText: rule.name }).click();
        }
        await tax.getByLabel("Base de retención").fill(base);
        await tax.getByLabel("Valor retenido").fill(amount);
        await tax.getByRole("button", { name: edit ? "Guardar cambios" : "Registrar retención", exact: true }).click();
        await invoice(first).getByRole("button", { name: "Ocultar retenciones", exact: true }).click();
      }
      async function saveCorrection(expectedVersionId: string) {
        const posting = page.waitForResponse(response => response.request().method() === "POST" && response.url().endsWith(endpoint));
        await page.getByRole("button", { name: "Guardar cambios", exact: true }).click();
        const response = await posting;
        expect(response.ok(), await response.text()).toBe(true);
        const { documentId } = await response.json() as { documentId: string };
        const body = response.request().postDataJSON();
        expect(body.expectedVersionId).toBe(expectedVersionId);
        await waitForRealPosting(context, documentId);
        expect(await scopedJson("POST", endpoint, body)).toMatchObject({ documentId, isDuplicate: true });
        return documentId;
      }
      const received = page.getByLabel("Valor recibido por la forma 1", { exact: true });
      const formSelector = page.getByRole("group", { name: "Forma de pago 1", exact: true }).getByRole("combobox");
      await startEditing();
      await expect(abono(original)).toHaveValue("100");
      await expect(received).toHaveValue("100");
      await setApplication(original, "60", true);
      await setApplication(first, "40");
      await setRetention("40", "4");
      await formSelector.click();
      await page.getByPlaceholder("Buscar código o nombre…").fill(method.code);
      await page.getByRole("option").filter({ hasText: newCash.code }).click();
      await received.fill("96");
      await page.getByLabel("Descripción", { exact: true }).fill("Primera edición del recibo");
      const firstVersion = await saveCorrection(manualReceiptId);

      await startEditing();
      await expect(page.getByLabel("Descripción", { exact: true })).toHaveValue("Primera edición del recibo");
      await expect(formSelector).toContainText(method.name);
      await expect(received).toHaveValue("96");
      await expect(abono(original)).toHaveValue("60");
      await expect(abono(first)).toHaveValue("40");
      await setApplication(first, "50", true);
      await setApplication(second, "20");
      await setRetention("50", "5", true);
      await received.fill("125");
      await page.getByLabel("Descripción", { exact: true }).fill("Segunda edición del recibo");
      const secondVersion = await saveCorrection(firstVersion);
      for (const [position, balance] of [[original, 40], [first, 50], [second, 80]] as const) {
        const current = await scopedJson<ReceivableDetail>("GET", `${api}/receivables/${position.receivableId}`);
        expect(current.outstandingAmount).toBe(balance);
      }
      const ledger = await scopedJson<AccountingEntry>("GET", `${api}/accounting/entries/by-document/${secondVersion}`);
      expect(ledger.lines.filter(line => line.accountId === newCash.accountId).map(line => [line.debit, line.credit]))
        .toEqual([[0, 96], [125, 0]]);
      const history = await scopedJson<CustomerPaymentHistoryPage>("GET", `${api}/customers/${customer.customerId}/payments?page=1&pageSize=25`);
      expect(history.items).toHaveLength(1);
      expect(history.items[0]).toMatchObject({ sourceDocumentId: manualReceiptId, documentNumber: originalEntry.entryNumber,
        totalAmount: 125, netAppliedAmount: 125 });
      const report = await scopedJson<{items: Array<{documentId: string; amount: number}>}>("GET",
        `${api}/taxation/withholdings/applied?from=${date.slice(0, 10)}&to=${date.slice(0, 10)}&page=1&pageSize=100&sales=true`);
      expect(report.items.filter(item => [manualReceiptId, firstVersion, secondVersion].includes(item.documentId))
        .map(item => [item.documentId, item.amount])).toEqual([[secondVersion, 5]]);
      await page.goto(editorPath);
      await page.getByRole("button", { name: "Ver comprobante contabilizado", exact: true }).click();
      const dialog = page.getByRole("dialog", { name: `Comprobante contable ${originalEntry.entryNumber}` });
      await expect(dialog.getByText("Comprobante balanceado", { exact: true })).toBeVisible();
      await expect(dialog.getByText(newCash.code, { exact: true })).toHaveCount(1);
      await dialog.getByRole("button", { name: "Abrir reporte", exact: true }).click();
      await expect(page.getByText(/Versión corregida|Asiento de ajuste/)).toHaveCount(0);
      await page.screenshot({ path: test.info().outputPath("recibo-segunda-edicion-reporte.png") });
      await page.goto("/dashboard/cash-receipts");
      await page.getByPlaceholder("Número o referencia del recibo").fill(originalEntry.entryNumber);
      const listedReceipt = page.getByRole("row").filter({ hasText: originalEntry.entryNumber });
      await expect(listedReceipt).toHaveCount(1);
      const listedAmount = await page.evaluate(() =>
        new Intl.NumberFormat("es-CO", { style: "currency", currency: "COP", maximumFractionDigits: 4 }).format(130));
      await expect(listedReceipt.getByRole("cell", { name: listedAmount, exact: true })).toHaveCount(2);
      await page.screenshot({ path: test.info().outputPath("recibo-segunda-edicion-listado.png") });
      return;
    }
  }

  if (!workSessionId || !sessionPaymentId || !sessionCashForm) throw new Error("El escenario requiere un recibo asociado al turno.");
  const sessionPath = `${api}/work-sessions/${workSessionId}`;
  const preview = await scopedJson<{ expectedCash: number; paymentTotals: Array<{paymentMethodCode: string; requiresCount: boolean; netAmount: number}> }>(
    "GET", `${sessionPath}/closure-preview`);
  await scopedJson("POST", `${sessionPath}/close`, {
    countedCash: preview.expectedCash,
    paymentCounts: preview.paymentTotals.filter(item => item.requiresCount).map(item => ({
      paymentMethodCode: item.paymentMethodCode, countedAmount: item.netAmount,
    })),
  }, { "Idempotency-Key": randomUUID() });
  const closure = await scopedJson("GET", `${sessionPath}/closure`);

  const historyPath = `${api}/customers/${customer.customerId}/payments?page=1&pageSize=25`;
  const balance = async (id: string) => (await scopedJson<ReceivableDetail>("GET", `${api}/receivables/${id}`)).outstandingAmount;
  const originalPayment = (await scopedJson<CustomerPaymentHistoryPage>("GET", historyPath)).items[0];
  expect(originalPayment).toMatchObject({ paymentId: sessionPaymentId, totalAmount: 100, netAppliedAmount: 100 });
  await page.goto("/dashboard/receivables");
  const paymentRow = await findRecaudo(page, originalPayment.documentNumber);
  await expect(paymentRow.getByRole("button", { name: "Editar recibo", exact: true })).toHaveCount(0);
  await paymentRow.getByRole("button", { name: "Anular recaudo", exact: true }).click();
  const annulment = page.getByRole("dialog", { name: "Anular recaudo", exact: true });
  await expect(annulment.locator(`input[value="Reabrir ${original.documentNumber}"]`)).toBeVisible();
  if (centers.totalCount > 1) {
    const firstCenter = annulment.getByRole("combobox", { name: "Centro de costo de la partida 1", exact: true });
    if (await firstCenter.getByText("Selecciona un centro de costo").count()) await chooseCenter(annulment, "Centro de costo de la partida 1");
    const secondCenter = annulment.getByRole("combobox", { name: "Centro de costo de la partida 2", exact: true });
    if (await secondCenter.getByText("Selecciona un centro de costo").count()) await chooseCenter(annulment, "Centro de costo de la partida 2");
  }
  await page.screenshot({ path: test.info().outputPath("anular-recaudo-turno-cerrado.png") });
  const write = page.waitForResponse(response => response.request().method() === "POST" &&
    /\/accounting\/manual\/drafts\/.+\/send$/.test(response.url()));
  await annulment.getByRole("button", { name: "Guardar comprobante", exact: true }).click();
  const accepted = await write;
  expect(accepted.ok(), await accepted.text()).toBe(true);
  const cancelled = await accepted.json() as VoucherDraft;
  await waitForRealPosting(context, cancelled.documentId);
  expect(await balance(original.receivableId)).toBe(100);
  expect(await scopedJson("GET", `${sessionPath}/closure`)).toEqual(closure);

  const refresh = annulment.getByRole("button", { name: "Actualizar estado", exact: true });
  if (await refresh.isVisible()) await refresh.click();
  await annulment.getByRole("button", { name: "Registrar abono en otra factura", exact: true }).click();
  const wizard = page.getByRole("dialog", { name: "Abono a cartera", exact: true });
  await expect(wizard.getByRole("combobox", { name: "Seleccionar cliente", exact: true })).toContainText(name);
  await chooseCenter(wizard, "Centro de costo del pago");
  await wizard.getByLabel(`Abono para ${first.documentNumber}`, { exact: true }).fill("100");
  await wizard.getByRole("combobox", { name: "Medio de pago", exact: true }).first().click();
  await page.getByRole("option").filter({ hasText: sessionCashForm.name }).click();
  const paymentWrite = page.waitForResponse(response => response.request().method() === "POST" &&
    response.url().endsWith("/receivable-payments/confirm"));
  await wizard.getByRole("button", { name: "Sin imprimir", exact: true }).click();
  const paid = await paymentWrite;
  expect(paid.ok(), await paid.text()).toBe(true);
  const payment = await paid.json() as CustomerPaymentAcceptance;
  const submittedPayment = paid.request();
  expect(submittedPayment.postDataJSON().workSessionId ?? null).toBeNull();
  await waitForRealPosting(context, payment.paymentId);
  expect(await scopedJson("POST", `${api}/receivable-payments/confirm`, submittedPayment.postDataJSON(), {
    "Idempotency-Key": submittedPayment.headers()["idempotency-key"],
  })).toMatchObject({ paymentId: payment.paymentId, idempotentReplay: true });
  await expect(wizard).toBeHidden();
  const annulledRow = await findRecaudo(page, originalPayment.documentNumber);
  await expect(annulledRow).toContainText("Aplicación revertida");
  await expect(annulledRow.getByRole("button", { name: "Anular recaudo", exact: true })).toHaveCount(0);
  expect(await balance(first.receivableId)).toBe(0);
  expect(await balance(original.receivableId)).toBe(100);
  expect(await scopedJson("GET", `${sessionPath}/closure`)).toEqual(closure);
  const history = (await scopedJson<CustomerPaymentHistoryPage>("GET", historyPath)).items;
  expect(history).toHaveLength(2);
  expect(history.find(item => item.paymentId === sessionPaymentId)).toMatchObject({
    totalAmount: 100, netAppliedAmount: 0, payments: originalPayment.payments,
  });
  expect(history.find(item => item.paymentId === payment.paymentId)).toMatchObject({
    totalAmount: 100, netAppliedAmount: 100, applications: [{ receivableId: first.receivableId, amount: 100 }],
  });
}

test("contabiliza y corrige obligaciones dos veces con API y SQL reales", async ({ page }) => {
  test.setTimeout(480_000);
  const context = await realAccountingContext(page);
  try {
    page.setDefaultTimeout(45_000);
    await test.step("Corregir una cuenta por cobrar", () => verifyOpeningCorrection(page, context, false));
    await test.step("Corregir una cuenta por pagar", () => verifyOpeningCorrection(page, context, true));
  } finally {
    await page.request.post("/api/auth/logout");
  }
});

test("edita un recibo de caja dos veces con API y SQL reales", async ({ page }) => {
  test.setTimeout(540_000);
  page.setDefaultTimeout(60_000);
  const context = await realAccountingContext(page);
  try {
    await verifyManualReceipt(page, context, randomUUID());
  } finally {
    await page.request.post("/api/auth/logout");
  }
});

test("anula un recaudo de turno cerrado y aplica a la factura correcta desde cartera", async ({ page }) => {
  test.setTimeout(360_000);
  page.setDefaultTimeout(40_000);
  const context = await realAccountingWorkspace(page);
  const { businessId, scopedJson } = context;
  const workspaces = await scopedJson<{businessId: string; warehouseId: string; pointOfSaleMode: string}[]>("GET", "/api/commerce/v1/pos/workspace/options");
  const warehouse = workspaces.find(item => item.businessId === businessId && item.pointOfSaleMode === "DirectSale");
  expect(warehouse).toBeTruthy();
  const { items: [center] } = await scopedJson<AccountingCostCenterPage>("GET", "/api/commerce/v1/accounting/cost-centers?isActive=true&pageSize=1");
  const session = await scopedJson<{workSessionId: string}>("POST", "/api/commerce/v1/work-sessions/current",
    { businessId, warehouseId: warehouse!.warehouseId, deviceId: null, costCenterId: center.costCenterId });
  await verifyManualReceipt(page, context, randomUUID(), session.workSessionId);
});

test("bloquea la anulación de un recaudo conciliado en la apertura y en el guardado", async ({ page }) => {
  test.setTimeout(420_000);
  page.setDefaultTimeout(50_000);
  const context = await realAccountingWorkspace(page);
  const { businessId, scopedJson } = context;
  const api = "/api/commerce/v1";
  const key = randomUUID();
  const bankAccountId = randomUUID();
  const types = await scopedJson<{id: string; code: string}[]>("GET", `${api}/reference-options/bank-account-type`);
  const type = types.find(item => item.code === "Checking");
  expect(type).toBeTruthy();
  await scopedJson("PUT", `${api}/accounting/bank-accounts/${bankAccountId}`, {
    bankAccountId, accountTypeOptionId: type!.id, accountNumber: key.replaceAll("-", ""),
    bankName: "Banco QA", displayName: `Banco anulación ${key.slice(0, 8)}`, isPrimary: false, isActive: true,
  });
  const bank = await realAccountingAuxiliary(context, "1110", "Asset", "Bank", "Debit", bankAccountId);
  const account = await realAccountingAuxiliary(context, "3198", "Equity", "General", "Credit");
  const { items: [center], totalCount } = await scopedJson<AccountingCostCenterPage>("GET",
    `${api}/accounting/cost-centers?isActive=true&pageSize=1`);
  const label = `Conciliación QA ${key.slice(0, 8)}`;
  const customer = await scopedJson<CustomerAcceptance>("POST", `${api}/customers`, await realPartyRequest(context, label));
  const date = proposedAccountingDate(context.timeZone);
  const day = date.slice(0, 10);
  const receivableId = randomUUID();
  const documentNumber = `CF-${key.slice(0, 8)}`;
  await scopedJson("POST", `${api}/receivables/preexisting/import`, {
    businessId, costCenterId: center.costCenterId, items: [{
      receivableId, documentNumber, customerId: customer.customerId, issuedAt: date, dueDate: date,
      amount: 100, counterpartAccountId: account.accountId,
    }],
  });
  await waitForRealPosting(context, receivableId);
  const { items: [transferType] } = await scopedJson<PaymentMethodPage>("GET", `${api}/payment-methods?page=1&pageSize=1&methodCode=Transfer`);
  const paymentMethodId = randomUUID();
  const { method: transfer } = await scopedJson<{method: PaymentMethod}>("PUT", `${api}/payment-methods/${paymentMethodId}`, {
    paymentMethodId, paymentTypeId: transferType.paymentTypeId, code: `TRQ-${key.slice(0, 8)}`,
    name: label, accountId: bank.accountId, bankAccountId, isActive: true, sortOrder: 1, useForReceipts: true,
  });
  const paymentId = randomUUID();
  const payment = await scopedJson<CustomerPaymentAcceptance>("POST", `${api}/receivable-payments/confirm`, {
    paymentId, businessId, customerId: customer.customerId, paidAt: date, paidOn: day,
    workSessionId: null, costCenterId: center.costCenterId, currencyCode: "COP",
    allocations: [{ receivableId, amount: 100 }], payments: [{
      methodCode: "Transfer", amount: 100, reference: key, bankAccountId,
      paymentMethodId, paymentMethodVersion: transfer.version, paymentMethodCode: transfer.code, paymentMethodName: transfer.name,
    }],
  }, { "Idempotency-Key": paymentId });
  await waitForRealPosting(context, paymentId);
  const entry = await scopedJson<AccountingEntry>("GET", `${api}/accounting/entries/by-document/${paymentId}`);
  await page.goto("/dashboard/receivables");
  const row = await findRecaudo(page, payment.documentNumber);
  const action = row.getByRole("button", { name: "Anular recaudo", exact: true });
  await action.click();
  const dialog = page.getByRole("dialog", { name: "Anular recaudo", exact: true });
  await expect(dialog.locator(`input[value="Reabrir ${documentNumber}"]`)).toBeVisible();
  if (totalCount > 1) {
    for (const index of [1, 2]) {
      const control = dialog.getByRole("combobox", { name: `Centro de costo de la partida ${index}`, exact: true });
      if (!await control.getByText("Selecciona un centro de costo").count()) continue;
      await control.click();
      await page.getByPlaceholder("Buscar centro por código o nombre…").fill(center.code);
      await page.getByRole("option", { name: `${center.code} · ${center.name}`, exact: true }).click();
    }
  }
  const reconciliationId = randomUUID();
  const file = Buffer.from(`Fecha,Referencia,Importe\n${day},${key},100\n`);
  const reconciliation = await scopedJson<{
    summary: { rowVersion: string }; statementLines: { statementLineId: string }[];
    bookLines: { entryId: string; entryLineNumber: number }[];
  }>("POST", `${api}/accounting/bank-reconciliations`, {
    reconciliationId, bankAccountId, periodFrom: day, periodTo: day, openingBalance: 0, closingBalance: 100,
    fileName: "extracto-qa.csv", fileSha256: createHash("sha256").update(file).digest("hex"), originalFileBase64: file.toString("base64"),
    lines: [{ lineNumber: 1, transactionDate: day, description: label, reference: key, amount: 100, balance: 100 }],
  });
  const book = reconciliation.bookLines.find(line => line.entryId === entry.entryId);
  expect(book).toBeTruthy();
  await scopedJson("POST", `${api}/accounting/bank-reconciliations/${reconciliationId}/allocations`, {
    matchId: randomUUID(), statementLineId: reconciliation.statementLines[0].statementLineId,
    entryId: book!.entryId, entryLineNumber: book!.entryLineNumber, amount: 100, rowVersion: reconciliation.summary.rowVersion,
  });
  const send = page.waitForResponse(response => response.request().method() === "POST" &&
    /\/accounting\/manual\/drafts\/.+\/send$/.test(response.url()));
  await dialog.getByRole("button", { name: "Guardar comprobante", exact: true }).click();
  const blocked = await send;
  expect(blocked.status(), await blocked.text()).toBe(409);
  await expect(dialog.getByRole("alert").filter({ hasText: "conciliación bancaria vigente" })).toBeVisible();
  await page.reload();
  await findRecaudo(page, payment.documentNumber);
  await action.click();
  await expect(dialog.getByRole("alert")).toContainText("conciliación bancaria vigente");
  expect((await scopedJson<ReceivableDetail>("GET", `${api}/receivables/${receivableId}`)).outstandingAmount).toBe(0);
  const history = await scopedJson<CustomerPaymentHistoryPage>("GET", `${api}/customers/${customer.customerId}/payments?page=1&pageSize=25`);
  expect(history.items).toMatchObject([{ paymentId, netAppliedAmount: 100 }]);
});
