import { randomUUID } from "node:crypto";
import { expect, test } from "@playwright/test";
import { realAccountingAuxiliary, realAccountingContext, realPartyRequest, waitForRealPosting } from "./support/real-accounting-workspace";
import type { AccountingCostCenterPage, AccountingEntry, AccountingOpenPositionPage, SaveVoucherDraft, VoucherDraft } from "../src/services/api/accounting";
import type { SupplierAcceptance, PartySiteRoleOptionPage } from "../src/services/api/parties";
import type { WithholdingRule } from "../src/services/api/taxation";
import { proposedAccountingDate } from "../src/lib/accounting-document-date";

type PostedVoucher = Omit<VoucherDraft, "financialEffects"> & {
  financialEffects: {
    positions: Array<{ positionId: string; amount: number }>;
    payments: Array<{ allocations: Array<{ subledgerId: string; amount: number }>; tenders: Array<{ amount: number }> }>;
  };
};

test("egreso aplica retención por factura, paga el neto y rechaza repetirla", async ({ page }, info) => {
  test.setTimeout(480_000);
  page.setDefaultTimeout(35_000);
  const context = await realAccountingContext(page);
  const { scopedJson, businessId } = context;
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
    await main.getByRole("button", { name: "Ver documentos", exact: true }).click();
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
  await expectPosted([[0, 400], [1, 900], [2, 900]], [[1, 100], [2, 100]], 2400, 2200);
  expect((await listPositions()).items.map(item => [item.subledgerId, item.outstandingAmount])).toEqual([[payableIds[3], 900]]);
});
