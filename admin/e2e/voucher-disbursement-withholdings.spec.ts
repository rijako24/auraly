import { randomUUID } from "node:crypto";
import { expect, test, type Response } from "@playwright/test";
import { realAccountingAuxiliary, realAccountingContext, realPartyRequest, waitForRealPosting } from "./support/real-accounting-workspace";
import type { AccountingCostCenterPage, AccountingEntry, AccountingOpenPositionPage, SaveVoucherDraft, VoucherDraft } from "../src/services/api/accounting";
import type { SupplierAcceptance, PartySiteRoleOptionPage } from "../src/services/api/parties";
import type { WithholdingRule } from "../src/services/api/taxation";
import type { PaymentMethod, PaymentMethodPage } from "../src/services/api/payment-methods";
import type { SupplierPaymentHistoryPage } from "../src/services/api/payables";
import { proposedAccountingDate } from "../src/lib/accounting-document-date";

type PostedVoucher = Omit<VoucherDraft, "financialEffects"> & {
  financialEffects: {
    positions: Array<{ positionId: string; amount: number }>;
    payments: Array<{ allocations: Array<{ subledgerId: string; amount: number }>; tenders: Array<{ amount: number }> }>;
  };
};

test("egreso aplica retención por factura, paga el neto y rechaza repetirla", async ({ page }, info) => {
  test.setTimeout(540_000);
  page.setDefaultTimeout(60_000);
  const context = await realAccountingContext(page);
  const { scopedJson, scopedResponse, businessId } = context;
  const api = "/api/commerce/v1";
  const drafts = `${api}/accounting/manual/drafts`;
  const suffix = randomUUID().slice(0, 8);
  const supplierName = `Proveedor retención de egresos QA ${suffix}`;
  const supplier = await scopedJson<SupplierAcceptance>("POST", `${api}/suppliers`, {
    ...await realPartyRequest(context, supplierName), purchaseEvidencePolicy: "InternalReceiptVoucher", defaultPaymentDueDays: 15,
  });
  const { items: [site] } = await scopedJson<PartySiteRoleOptionPage>("GET",
    `${api}/portfolio/parties/site-options?role=Supplier&roleId=${supplier.supplierId}&page=1&pageSize=1`);
  const { items: [center] } = await scopedJson<AccountingCostCenterPage>("GET", `${api}/accounting/cost-centers?isActive=true&pageSize=1`);
  const [cash, debt, expense, withholdingAccount] = await Promise.all([
    realAccountingAuxiliary(context, "1109", "Asset", "Cash", "Debit"),
    realAccountingAuxiliary(context, "2296", "Liability", "Payable", "Credit", null, true),
    realAccountingAuxiliary(context, "5196", "Expense", "General", "Debit"),
    realAccountingAuxiliary(context, "2365", "Liability", "General", "Credit"),
  ]);
  const rule = await scopedJson<WithholdingRule>("POST", `${api}/taxation/withholding-rules`, {
    businessId, code: `RFE-${suffix}`, name: `Retefuente compras QA ${suffix}`,
    kind: "IncomeTax", rate: 10, minimumBase: 0, isActive: true, purchaseAccountId: withholdingAccount.accountId,
  });
  const at = proposedAccountingDate(context.timeZone);
  const dimensions = { partyId: supplier.partyId, partySiteId: site.partySiteId, costCenterId: center.costCenterId };
  const labels = ["FACT-UNO", "FACT-DOS", "FACT-TRES", "FACT-RET"].map(item => `${item}-${suffix}`);
  const observations = labels.map(label => `Observación del documento de origen ${label}`);
  const payableIds: string[] = [];
  const sourceIds: string[] = [];
  for (const [index, label] of labels.entries()) {
    const withheldAtOrigin = index === 3;
    const retentionLineId = randomUUID();
    const origin: SaveVoucherDraft = {
      documentId: randomUUID(), documentType: "ManualAccountingVoucher", payloadVersion: 4, voucherTypeCode: "Accounting",
      occurredAt: at, conceptCode: "MANUAL_VOUCHER", description: observations[index], reference: label, rowVersion: null,
      mainPartyId: supplier.partyId, adjustment: null,
      lines: [
        { ...dimensions, accountId: expense.accountId, description: label, lineId: randomUUID(), debit: 1000, credit: 0 },
        { ...dimensions, accountId: debt.accountId, description: label, reference: label, dueDate: at,
          lineId: randomUUID(), debit: 0, credit: withheldAtOrigin ? 900 : 1000 },
        ...(withheldAtOrigin ? [{ ...dimensions, accountId: withholdingAccount.accountId, description: rule.name,
          lineId: retentionLineId, debit: 0, credit: 100, baseAmount: 1000,
          withholding: { ruleId: rule.ruleId, ruleVersion: rule.version, manualLineId: retentionLineId, taxableBase: 1000, amount: 100, reason: "" } }] : []),
      ],
    };
    const draft = await scopedJson<VoucherDraft>("PUT", `${drafts}/${origin.documentId}`, origin);
    const sent = await scopedJson<PostedVoucher>("POST", `${drafts}/${origin.documentId}/send`, { rowVersion: draft.rowVersion });
    await waitForRealPosting(context, origin.documentId);
    sourceIds.push(origin.documentId);
    payableIds.push(sent.financialEffects.positions[0].positionId);
  }
  const listPositions = () => scopedJson<AccountingOpenPositionPage>("GET",
    `${api}/accounting/open-positions?subledgerKind=Payable&counterpartyRoleId=${supplier.supplierId}&page=1&pageSize=10`);
  const positions = await listPositions();
  const position = (index: number) => positions.items.find(item => item.subledgerId === payableIds[index])!;
  const main = page.getByRole("main");
  const documentLabel = (index: number) => position(index).supplierInvoiceNumber?.trim() ||
    position(index).fiscalNumber?.trim() || position(index).documentNumber;
  const invoice = (index: number) => main.getByRole("row", { name: `Documento ${documentLabel(index)}`, exact: true });
  const editor = (index: number) => main.getByRole("region", { name: `Retención de ${documentLabel(index)}`, exact: true });
  const addWithholding = (index: number) => invoice(index).getByRole("button", { name: "Agregar retención", exact: true });
  const hideWithholding = (index: number) => invoice(index).getByRole("button", { name: "Ocultar retenciones", exact: true });
  const catalogReads: string[] = [];
  page.on("request", request => {
    if (request.method() === "GET" && new URL(request.url()).pathname.endsWith("/taxation/withholding-rules")) catalogReads.push(request.url());
  });

  async function openEgreso(documents: Array<[number, number]>) {
    await page.goto(`/dashboard/financial-traceability?new=1&supplier=${supplier.supplierId}&fromPayables=1`);
    await expect(main.getByRole("combobox", { name: "Seleccionar tercero principal" })).toContainText(supplierName);
    await main.getByLabel("Descripción", { exact: true }).fill(`Egreso QA de retenciones ${suffix}`);
    const loadingDocuments = page.waitForResponse(response => {
      const url = new URL(response.url());
      return response.request().method() === "GET" && url.pathname.endsWith("/accounting/open-positions") &&
        url.searchParams.get("partyId") === supplier.partyId && url.searchParams.get("voucherTypeCode") === "Disbursement";
    }, { timeout: 45_000 });
    await main.getByRole("button", { name: "Ver documentos", exact: true }).click();
    const documentsResponse = await loadingDocuments;
    expect(documentsResponse.ok(), `Documentos pendientes del proveedor: HTTP ${documentsResponse.status()}`).toBe(true);
    for (const [index, amount] of documents) {
      const number = documentLabel(index);
      const row = invoice(index);
      await expect(row.getByText(observations[index], { exact: true })).toBeVisible();
      await row.getByLabel(`Abono a ${number}`, { exact: true }).fill(String(amount));
      await row.getByRole("button", { name: "Agregar a partidas", exact: true }).click();
      await expect(addWithholding(index)).toBeEnabled();
    }
  }

  async function addRetention(index: number, base: number, captureLayout = false) {
    const target = editor(index);
    await addWithholding(index).click();
    await target.getByRole("combobox", { name: "Retención", exact: true }).click();
    await page.getByRole("option").filter({ hasText: rule.name }).click();
    await target.getByRole("textbox", { name: "Base de retención", exact: true }).fill(String(base));
    await expect(target).toContainText(withholdingAccount.code);
    await expect(target.getByRole("textbox", { name: "Valor retenido", exact: true })).toHaveValue(String(base / 10));
    await expect(page.getByRole("dialog")).toHaveCount(0);
    if (captureLayout) {
      for (const viewport of [{ width: 1440, height: 900 }, { width: 1366, height: 768 }, { width: 820, height: 900 }, { width: 390, height: 844 }]) {
        await page.setViewportSize(viewport);
        expect(await target.evaluate(node => node.scrollWidth <= node.clientWidth)).toBe(true);
        await target.screenshot({ path: info.outputPath(`retencion-en-factura-${viewport.width}.png`) });
      }
      await page.setViewportSize({ width: 1366, height: 768 });
    }
    await target.getByRole("button", { name: "Agregar retención", exact: true }).click();
    await expect(target.getByRole("button", { name: `Editar retención ${rule.name}` })).toHaveCount(1);
    await expect(target).toContainText("Neto de la factura");
    await hideWithholding(index).click();
    await expect(target).toHaveCount(0);
  }

  async function addCash(amount: number) {
    await main.getByRole("button", { name: "Agregar partida", exact: true }).click();
    const row = main.getByRole("row", { name: /^Partida \d+$/ }).last();
    await row.getByRole("combobox", { name: "Seleccionar cuenta contable", exact: true }).click();
    await page.getByPlaceholder("Buscar por código o nombre…").fill(cash.code);
    await page.getByRole("option", { name: new RegExp(`^${cash.code} · `) }).click();
    await row.getByRole("textbox", { name: "Crédito de la partida", exact: true }).fill(String(amount));
    const copyCenter = row.getByRole("button", { name: /Copiar centro de costo de los documentos/ });
    if (await copyCenter.isVisible()) await copyCenter.click();
  }

  async function confirm() {
    const sending = page.waitForResponse(response => response.request().method() === "POST" && /\/manual\/drafts\/[^/]+\/send$/.test(response.url()));
    await main.getByRole("button", { name: "Guardar comprobante", exact: true }).click();
    return sending;
  }

  async function expectPosted(allocations: Array<[number, number]>, retained: Array<[number, number]>, gross: number, net: number) {
    const response = await confirm();
    expect(response.ok(), await response.text()).toBe(true);
    const acceptance = await response.json() as VoucherDraft;
    await expect(page).toHaveURL(/financial-traceability$/);
    await waitForRealPosting(context, acceptance.documentId);
    const accepted = await scopedJson<PostedVoucher>("GET", `${drafts}/${acceptance.documentId}`);
    const payment = accepted.financialEffects.payments[0];
    expect(accepted.financialEffects.payments).toHaveLength(1);
    expect(payment.tenders.map(line => line.amount)).toEqual([net]);
    expect(payment.allocations.map(line => [line.subledgerId, line.amount]).sort())
      .toEqual(allocations.map(([index, amount]) => [payableIds[index], amount]).sort());
    expect(accepted.financialEffects.positions.map(line => [line.positionId, line.amount]).sort())
      .toEqual(retained.map(([index, amount]) => [payableIds[index], amount]).sort());
    const entry = await scopedJson<AccountingEntry>("GET", `${api}/accounting/entries/by-document/${accepted.documentId}`);
    expect([entry.debitTotal, entry.creditTotal]).toEqual([gross, gross]);
    const replay = await scopedJson<VoucherDraft>("POST", `${drafts}/${accepted.documentId}/send`, { rowVersion: accepted.rowVersion });
    expect(replay.row.entryId).toBe(entry.entryId);
    const report = await scopedJson<{ items: Array<{ documentId: string; amount: number }> }>("GET",
      `${api}/taxation/withholdings/applied?from=${at.slice(0, 10)}&to=${at.slice(0, 10)}&page=1&pageSize=100`);
    expect(report.items.filter(item => item.documentId === accepted.documentId).map(item => item.amount).sort()).toEqual(retained.map(([, amount]) => amount).sort());
    return accepted;
  }

  await openEgreso([[0, 600]]);
  await addRetention(0, 600, true);
  await addWithholding(0).click();
  await editor(0).getByRole("button", { name: "Agregar otra", exact: true }).click();
  const otherRetentions = editor(0).getByRole("combobox", { name: "Retención", exact: true });
  if (await otherRetentions.isVisible()) {
    await otherRetentions.click();
    await expect(page.getByRole("option").filter({ hasText: rule.name })).toHaveCount(0);
    await page.keyboard.press("Escape");
  } else await expect(editor(0).getByText("No hay más retenciones disponibles para esta operación.")).toBeVisible();
  await editor(0).getByRole("button", { name: "Cancelar", exact: true }).click();
  await hideWithholding(0).click();
  await addCash(540);
  await expectPosted([[0, 540]], [[0, 60]], 600, 540);
  expect((await listPositions()).items.find(item => item.subledgerId === payableIds[0])?.outstandingAmount).toBe(400);

  for (const [index, message] of [
    [0, "Esa retención ya se registró en un egreso anterior para la misma factura."],
    [3, "El documento de origen ya incluye esa retención."],
  ] as const) {
    await openEgreso([[index, 100]]);
    await addRetention(index, 100);
    await addCash(90);
    const rejected = await confirm();
    expect(rejected.status(), await rejected.text()).toBe(400);
    await expect(main.getByText(message, { exact: false })).toBeVisible();
    expect((await listPositions()).items.find(item => item.subledgerId === payableIds[index])?.outstandingAmount).toBe(index === 0 ? 400 : 900);
  }

  await openEgreso([[0, 400], [1, 1000], [2, 1000]]);
  const before = catalogReads.length;
  await addRetention(1, 1000);
  await addRetention(2, 1000);
  expect(catalogReads.length - before).toBe(1);
  await addCash(2200);
  const original = await expectPosted([[0, 400], [1, 900], [2, 900]], [[1, 100], [2, 100]], 2400, 2200);
  expect((await listPositions()).items.map(item => [item.subledgerId, item.outstandingAmount])).toEqual([[payableIds[3], 900]]);
  const entryNumber = original.row.entryNumber;
  if (!entryNumber) throw new Error("El egreso contabilizado no tiene número de comprobante.");
  const expectListedTotal = async (total: number) => {
    await main.getByPlaceholder("Número del documento, comprobante o identificador").fill(entryNumber);
    const row = main.getByRole("row").filter({ hasText: entryNumber });
    await expect(row).toHaveCount(1);
    const amount = await page.evaluate(value =>
      new Intl.NumberFormat("es-CO", { style: "currency", currency: "COP", maximumFractionDigits: 4 }).format(value), total);
    await expect(row.getByRole("cell", { name: amount, exact: true })).toHaveCount(2);
    return row;
  };
  await page.goto("/dashboard/financial-traceability");
  await expectListedTotal(2400);
  const correctionPath = `/manual/disbursements/${original.documentId}/correction`;
  async function saveCorrection(): Promise<Response> {
    const save = main.getByRole("button", { name: "Guardar cambios", exact: true });
    async function submit() {
      const response = page.waitForResponse(value => value.request().method() === "POST" && value.url().endsWith(correctionPath),
        { timeout: 55_000 }).catch(() => null);
      await save.click();
      return response;
    }
    const first = await submit();
    if (first) return first;
    // A local transport timeout can lose the response after the SQL commit.
    // Re-submit the same editor so its correction ID remains the same.
    await expect(save).toBeEnabled();
    const retry = await submit();
    if (!retry) throw new Error("El egreso no devolvió su confirmación después del reintento.");
    return retry;
  }

  await test.step("Corrige las facturas, la retención y el auxiliar de pago del egreso contabilizado", async () => {
    const nextCash = await realAccountingAuxiliary(context, "1109", "Asset", "Cash", "Debit");
    const forms = await scopedJson<PaymentMethodPage>("GET", `${api}/payment-methods?page=1&pageSize=100&methodCode=Cash`);
    const cashType = forms.items.find(item => item.methodCode === "Cash");
    expect(cashType).toBeTruthy();
    const methodId = randomUUID();
    const { method } = await scopedJson<{ method: PaymentMethod }>("PUT", `${api}/payment-methods/${methodId}`, {
      paymentMethodId: methodId, paymentTypeId: cashType!.paymentTypeId, name: `Caja corregida ${suffix}`,
      code: `CC-${suffix}`, accountId: nextCash.accountId, useForSupplierPayments: true, isActive: true, sortOrder: 1,
      useForSales: false, useForReceipts: false, useForPayroll: false, useForVouchers: true,
    });
    await page.goto(`/dashboard/financial-traceability?document=${original.documentId}`);
    await main.getByRole("button", { name: "Editar comprobante", exact: true }).click();
    await expect(main.getByLabel("Motivo de la corrección")).toHaveCount(0);
    await expect(main.getByText(/Se guardará un asiento vinculado|Ver asiento de corrección/)).toHaveCount(0);
    await expect(invoice(0)).toContainText(observations[0]);
    await expect(invoice(1).getByLabel(`Abono a ${documentLabel(1)}`)).toHaveValue(/1\D000/);
    const tender = main.getByRole("group", { name: "Forma de pago 1", exact: true });
    await expect(tender.getByRole("combobox", { name: "Forma de pago 1", exact: true })).toContainText(cash.code);
    await expect(tender.getByLabel("Valor pagado por la forma 1", { exact: true })).toHaveValue(/2\D200/);
    await main.getByRole("row", { name: "Partida 1", exact: true }).getByRole("button", { name: /Eliminar partida/ }).click();
    const row = invoice(1);
    await row.getByLabel(`Abono a ${documentLabel(1)}`).fill("800");
    await row.getByRole("button", { name: "Actualizar abono", exact: true }).click();
    await addWithholding(1).click();
    await editor(1).getByRole("button", { name: `Editar retención ${rule.name}` }).click();
    await expect(editor(1).getByLabel("Base de retención")).toHaveValue(/1\D000/);
    await editor(1).getByLabel("Base de retención").fill("800");
    await editor(1).getByRole("button", { name: "Guardar cambios", exact: true }).click();
    await hideWithholding(1).click();
    await addWithholding(2).click();
    await editor(2).getByRole("button", { name: `Quitar retención ${rule.name}` }).click();
    await invoice(3).getByLabel(`Abono a ${documentLabel(3)}`).fill("100");
    await invoice(3).getByRole("button", { name: "Agregar a partidas", exact: true }).click();
    await tender.getByRole("combobox", { name: "Forma de pago 1", exact: true }).click();
    await page.getByPlaceholder("Buscar código o nombre…").fill(method.code);
    await page.getByRole("option").filter({ hasText: nextCash.code }).click();
    await tender.getByLabel("Valor pagado por la forma 1", { exact: true }).fill("1820");
    await main.getByLabel("Descripción", { exact: true }).fill("Egreso con pago y retenciones corregidos");
    const response = await saveCorrection();
    expect(response.ok(), await response.text()).toBe(true);
    const { documentId } = await response.json() as { documentId: string };
    await waitForRealPosting(context, documentId);
    expect(await scopedJson("POST", `${api}/accounting/manual/disbursements/${original.documentId}/correction`,
      response.request().postDataJSON())).toMatchObject({ documentId, isDuplicate: true });
    const result = await listPositions();
    expect(result.items.map(item => [item.subledgerId, item.outstandingAmount]).sort()).toEqual([
      [payableIds[0], 400], [payableIds[1], 200], [payableIds[3], 800],
    ].sort());
    const adjusted = await scopedJson<AccountingEntry>("GET", `${api}/accounting/entries/by-document/${documentId}`);
    expect(adjusted.lines.find(line => line.accountCode === cash.code)?.debit).toBe(2200);
    expect(adjusted.lines.filter(line => line.accountId === nextCash.accountId).map(line => line.credit)).toEqual([1820]);
    expect(adjusted.lines.filter(line => line.accountId === withholdingAccount.accountId && line.credit > 0)
      .map(line => line.credit)).toEqual([80]);
    const report = await scopedJson<{ items: Array<{ documentId: string; amount: number }> }>("GET",
      `${api}/taxation/withholdings/applied?from=${at.slice(0, 10)}&to=${at.slice(0, 10)}&page=1&pageSize=100`);
    expect(report.items.filter(item => [original.documentId, documentId].includes(item.documentId))
      .map(item => [item.documentId, item.amount])).toEqual([[documentId, 80]]);
    await page.reload();
    await expect(main.getByLabel("Descripción", { exact: true })).toHaveValue("Egreso con pago y retenciones corregidos");
    await main.getByRole("button", { name: "Ver comprobante contabilizado", exact: true }).click();
    const document = page.getByRole("dialog", { name: `Comprobante contable ${original.row.entryNumber}` });
    await expect(document.getByText(nextCash.code, { exact: true })).toBeVisible();
    await expect(document.getByText(cash.code, { exact: true })).toHaveCount(0);
    await document.getByRole("button", { name: "Abrir reporte", exact: true }).click();
    await expect(page.getByText(`Comprobante contable ${original.row.entryNumber}`, { exact: true }).first()).toBeVisible();
    await expect(page.getByRole("table").getByText(nextCash.code, { exact: true })).toBeVisible();
    await page.evaluate(() => { window.print = () => globalThis.document.documentElement.setAttribute("data-print-tested", "true"); });
    await page.getByRole("button", { name: "Imprimir", exact: true }).click();
    await expect(page.locator("html")).toHaveAttribute("data-print-tested", "true");
    await page.screenshot({ path: info.outputPath("egreso-corregido-reporte.png") });

    await page.goto("/dashboard/financial-traceability");
    await (await expectListedTotal(1900)).getByRole("button", { name: "Ver documento" }).click();
    await main.getByRole("button", { name: "Editar comprobante", exact: true }).click();
    await expect(main.getByLabel("Descripción", { exact: true })).toHaveValue("Egreso con pago y retenciones corregidos");
    await expect(tender.getByLabel("Valor pagado por la forma 1", { exact: true })).toHaveValue(/1\D820/);
    await expect(tender.getByRole("combobox", { name: "Forma de pago 1", exact: true })).toContainText(method.name);
    await expect(invoice(1).getByLabel(`Abono a ${documentLabel(1)}`)).toHaveValue("800");
    await expect(invoice(3).getByLabel(`Abono a ${documentLabel(3)}`)).toHaveValue("100");
    const previousSelection = main.getByRole("row", { name: /^Partida \d+$/ }).filter({
      has: page.locator(`input[value="Aplicación ${position(3).documentNumber}"]`),
    });
    await previousSelection.getByRole("button", { name: /Eliminar partida/ }).click();
    await invoice(0).getByLabel(`Abono a ${documentLabel(0)}`).fill("200");
    await invoice(0).getByRole("button", { name: "Agregar a partidas", exact: true }).click();
    await invoice(1).getByLabel(`Abono a ${documentLabel(1)}`).fill("750");
    await invoice(1).getByRole("button", { name: "Actualizar abono", exact: true }).click();
    await addWithholding(1).click();
    await editor(1).getByRole("button", { name: `Editar retención ${rule.name}` }).click();
    await expect(editor(1).getByLabel("Base de retención")).toHaveValue("800");
    await editor(1).getByLabel("Base de retención").fill("750");
    await editor(1).getByRole("button", { name: "Guardar cambios", exact: true }).click();
    await hideWithholding(1).click();
    await tender.getByLabel("Valor pagado por la forma 1", { exact: true }).fill("1875");
    await main.getByLabel("Descripción", { exact: true }).fill("Segunda edición del egreso");
    const secondResponse = await saveCorrection();
    expect(secondResponse.ok(), await secondResponse.text()).toBe(true);
    const { documentId: secondId } = await secondResponse.json() as { documentId: string };
    const secondCapture = secondResponse.request().postDataJSON();
    expect(secondCapture.expectedVersionId).toBe(documentId);
    await waitForRealPosting(context, secondId);
    const endpoint = `${api}/accounting/manual/disbursements/${original.documentId}/correction`;
    expect(await scopedJson("POST", endpoint, secondCapture)).toMatchObject({ documentId: secondId, isDuplicate: true });
    expect(await scopedResponse("POST", endpoint, { ...secondCapture, correctionId: randomUUID() })).toMatchObject({ status: 409 });
    expect((await listPositions()).items.map(item => [item.subledgerId, item.outstandingAmount]).sort()).toEqual([
      [payableIds[0], 200], [payableIds[1], 250], [payableIds[3], 900],
    ].sort());
    const secondEntry = await scopedJson<AccountingEntry>("GET", `${api}/accounting/entries/by-document/${secondId}`);
    expect(secondEntry.lines.filter(line => line.accountId === nextCash.accountId).map(line => [line.debit, line.credit]))
      .toEqual([[1820, 0], [0, 1875]]);
    const paymentHistory = await scopedJson<SupplierPaymentHistoryPage>("GET",
      `${api}/suppliers/${supplier.supplierId}/payments?page=1&pageSize=25`);
    expect(paymentHistory.items.filter(item => item.sourceDocumentId === original.documentId)).toEqual([
      expect.objectContaining({ documentNumber: original.row.entryNumber, totalAmount: 1875, netAppliedAmount: 1875 }),
    ]);
    const currentTax = await scopedJson<{ items: Array<{ documentId: string; amount: number }> }>("GET",
      `${api}/taxation/withholdings/applied?from=${at.slice(0, 10)}&to=${at.slice(0, 10)}&page=1&pageSize=100`);
    expect(currentTax.items.filter(item => [original.documentId, documentId, secondId].includes(item.documentId))
      .map(item => [item.documentId, item.amount])).toEqual([[secondId, 75]]);
    await page.reload();
    await expect(main.getByLabel("Descripción", { exact: true })).toHaveValue("Segunda edición del egreso");
    await main.getByRole("button", { name: "Ver comprobante contabilizado", exact: true }).click();
    await expect(document.getByText(nextCash.code, { exact: true })).toHaveCount(1);
    await expect(document.getByText("Comprobante balanceado", { exact: true })).toBeVisible();
    await document.getByRole("button", { name: "Abrir reporte", exact: true }).click();
    await expect(page.getByText(`Comprobante contable ${original.row.entryNumber}`, { exact: true }).first()).toBeVisible();
    await expect(page.getByText(/Versión corregida|Asiento de ajuste/)).toHaveCount(0);
    await page.screenshot({ path: info.outputPath("egreso-segunda-edicion-reporte.png") });
    await page.goto("/dashboard/financial-traceability");
    await expectListedTotal(1950);
    await page.screenshot({ path: info.outputPath("egreso-segunda-edicion-listado.png") });
  });

  await test.step("Bloquear en el clic la edición del gasto abonado y del pagado", async () => {
    for (const source of [sourceIds[0], sourceIds[2]]) {
      await page.goto(`/dashboard/financial-traceability?document=${source}`);
      const edit = page.getByRole("button", { name: "Editar comprobante", exact: true });
      await expect(edit).toBeEnabled();
      await edit.click();
      await expect(page.getByRole("alert").filter({ hasText: "La cuenta por pagar ya tiene un pago" })).toBeVisible();
      await expect(page.getByLabel("Descripción", { exact: true })).toBeDisabled();
      await expect(page.getByRole("button", { name: "Guardar cambios", exact: true })).toHaveCount(0);
    }
  });
});
