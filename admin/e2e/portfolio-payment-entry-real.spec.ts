import { randomUUID } from "node:crypto";
import { expect, test } from "@playwright/test";
import type { AccountingAccount, AccountingCostCenterPage, AccountingEntry, AccountingOpenPositionPage, SaveVoucherDraft, VoucherDraft } from "../src/services/api/accounting";
import { writeFile } from "node:fs/promises";
import { closeOpeningNotificationHint, openingPortfolioContext } from "./support/opening-portfolio-fixture";
import type { PartySiteRoleOptionPage } from "../src/services/api/parties";
import { addCalendarDays, proposedAccountingDate } from "../src/lib/accounting-document-date";
import { realAccountingAuxiliary, realAccountingContext, realPartyRequest, waitForRealPosting } from "./support/real-accounting-workspace";

for (const supplier of [false, true]) {
  test(`menú real ${supplier ? "proveedor" : "cliente"}: conserva dos abonos y contabiliza una sola vez`, async ({ page }, testInfo) => {
    test.setTimeout(240_000);
    page.setDefaultTimeout(20_000);
    const initial = process.env.AURALY_E2E_DEV_OPENING_FIXTURE ? await openingPortfolioContext(page) : null;
    const context = initial?.context ?? await realAccountingContext(page);
    const { scopedJson } = context, api = "/api/commerce/v1", kind = supplier ? "Payable" : "Receivable";
    const originObservation = "Dos obligaciones QA para el menú de pago";
    test.skip(!!initial?.fixture.Payments?.[kind], "Este pago inicial ya tiene evidencia completa; conservar el mismo documento y sus abonos.");
    let name: string, party: { partyId: string; supplierId?: string; customerId?: string }, roleId: string, cash: AccountingAccount | null;
    if (initial) {
      expect(initial.fixture.Opening).toBeTruthy();
      const prepared = initial.fixture.Opening![kind];
      name = prepared.name; roleId = prepared.roleId;
      party = { partyId: prepared.partyId, ...(supplier ? { supplierId: roleId } : { customerId: roleId }) };
      const accounts = await scopedJson<AccountingAccount[]>("GET", `${api}/accounting/accounts`);
      cash = supplier ? accounts.find(account => account.accountId === initial.fixture.Opening!.cashAccountId)! : null;
    } else {
    name = `QA menú ${supplier ? "proveedor" : "cliente"} ${randomUUID().slice(0, 8)}`;
    party = await scopedJson<{ partyId: string; supplierId?: string; customerId?: string }>("POST",
      `${api}/${supplier ? "suppliers" : "customers"}`, {
        ...await realPartyRequest(context, name),
        ...(supplier ? { purchaseEvidencePolicy: "InternalReceiptVoucher", defaultPaymentDueDays: 0 } : {}),
      });
    roleId = supplier ? party.supplierId! : party.customerId!;
    cash = supplier ? await realAccountingAuxiliary(context, "1109", "Asset", "Cash", "Debit") : null;
    }
    const sites = await scopedJson<PartySiteRoleOptionPage>("GET",
      `${api}/portfolio/parties/site-options?role=${supplier ? "Supplier" : "Customer"}&roleId=${roleId}&page=1&pageSize=1`);
    expect(sites.items).toHaveLength(1);
    const { items: [center] } = await scopedJson<AccountingCostCenterPage>("GET",
      `${api}/accounting/cost-centers?isActive=true&pageSize=1`);
    expect(center).toBeTruthy();
    if (!initial) {
    const debt = await realAccountingAuxiliary(context, supplier ? "2296" : "1395", supplier ? "Liability" : "Asset",
      kind, supplier ? "Credit" : "Debit", null, true);
    const contra = await realAccountingAuxiliary(context, supplier ? "5196" : "4196", supplier ? "Expense" : "Revenue",
      "General", supplier ? "Debit" : "Credit");
    const openingId = randomUUID(), at = proposedAccountingDate(context.timeZone);
    const opening: SaveVoucherDraft = {
      documentId: openingId, documentType: "ManualAccountingVoucher", payloadVersion: 4, voucherTypeCode: "Accounting",
      occurredAt: at, conceptCode: "MANUAL_VOUCHER", description: originObservation,
      reference: null, rowVersion: null, adjustment: null, mainPartyId: party.partyId,
      lines: [1, 2].map(index => ({ accountId: debt.accountId, partyId: party.partyId, costCenterId: center.costCenterId,
        partySiteId: sites.items[0].partySiteId, description: `Factura QA ${index}`, reference: `MENU-${index}`,
        dueDate: at, lineId: randomUUID(), debit: supplier ? 0 : 1000, credit: supplier ? 1000 : 0 })),
    };
    opening.lines.push({ accountId: contra.accountId, partyId: party.partyId, costCenterId: center.costCenterId,
      description: "Contrapartida de prueba", lineId: randomUUID(), debit: supplier ? 2000 : 0, credit: supplier ? 0 : 2000 });
    const savedOpening = await scopedJson<VoucherDraft>("PUT", `${api}/accounting/manual/drafts/${openingId}`, opening);
    await scopedJson("POST", `${api}/accounting/manual/drafts/${openingId}/send`, { rowVersion: savedOpening.rowVersion });
    await waitForRealPosting(context, openingId);
    }
    await scopedJson("POST", `${api}/work-sessions/current`, { businessId: context.businessId, warehouseId: null, deviceId: null, costCenterId: center.costCenterId });
    const positions = await scopedJson<AccountingOpenPositionPage>("GET",
      `${api}/accounting/open-positions?subledgerKind=${kind}&counterpartyRoleId=${roleId}&page=1&pageSize=10`);
    expect(positions.items).toHaveLength(2);
    if (supplier) {
      await page.goto(`/dashboard/financial-traceability?new=1&payable=${positions.items[0].subledgerId}`);
    } else {
      await page.goto("/dashboard/receivables");
      await page.getByRole("button", { name: "Recibo de caja", exact: true }).first().click();
      await expect(page).toHaveURL(/cash-receipts\?new=1/);
    }
    const title = supplier ? "Comprobante de egreso" : "Recibo de caja";
    await expect(page.getByRole("heading", { name: title, exact: true })).toBeVisible();
    const capture = page.locator("main");
    const thirdParty = capture.getByRole("combobox", { name: "Seleccionar tercero principal", exact: true });
    if (!supplier) {
      await thirdParty.click();
      await page.getByPlaceholder("Buscar por nombre o identificación…", { exact: true }).fill(name);
      await page.getByRole("listbox").getByRole("option").filter({ hasText: name }).click();
    }
    await expect(thirdParty).toContainText(name);
    const description = `Dos abonos QA para ${name}`;
    await capture.getByLabel("Descripción", { exact: true }).fill(description);
    const documents = capture.getByRole("region", { name: "Documentos pendientes del tercero" });
    if (!(await documents.isVisible()))
      await capture.getByRole("button", { name: "Ver documentos", exact: true }).click();
    for (const [index, position] of positions.items.entries()) {
      const documentRow = documents.getByRole("row", { name: `Documento ${position.documentNumber}`, exact: true });
      if (!initial) await expect(documentRow).toContainText(originObservation);
      await documentRow.getByLabel(`Abono a ${position.documentNumber}`,{ exact: true }).fill(index === 0 ? "125" : "75");
      await documentRow.getByRole("button",{ name: supplier && index === 0 ? "Actualizar abono" : "Agregar a partidas", exact: true }).click();
    }
    if (supplier) {
      await capture.getByRole("button", { name: "Agregar partida", exact: true }).click();
      const row = capture.getByRole("row", { name: "Partida 3", exact: true });
      await row.getByRole("combobox", { name: "Seleccionar cuenta contable", exact: true }).click();
      await page.getByPlaceholder("Buscar por código o nombre…").fill(cash!.code);
      await page.getByRole("option", { name: new RegExp(`^${cash!.code} · `) }).click();
      await row.getByLabel("Descripción de la partida", { exact: true }).fill("Salida de efectivo para pagar las facturas seleccionadas");
      await row.getByLabel("Crédito de la partida", { exact: true }).fill("200");
    } else {
      await capture.getByRole("button", { name: "Agregar forma de pago", exact: true }).click();
      await capture.getByRole("combobox", { name: "Seleccionar forma de pago", exact: true }).click();
      await page.getByPlaceholder("Buscar código o nombre…").fill(initial?.fixture.Opening?.cashFormName ?? process.env.AURALY_E2E_CASH_FORM_NAME ?? "Efectivo");
      await page.getByRole("option").first().click();
      await capture.getByLabel("Valor recibido por la forma 1", { exact: true }).fill("200");
    }
    const copyCenter = capture.getByRole("button", {name: "Copiar centro de costo de los documentos a la partida 3"});
    if (await copyCenter.isVisible()) await copyCenter.click();
    const saving = page.waitForResponse(response => response.request().method() === "PUT" && response.url().includes("/manual/drafts/"));
    await capture.getByRole("button", { name: "Guardar borrador", exact: true }).click();
    const saveResponse = await saving;
    expect(saveResponse.ok(), await saveResponse.text()).toBe(true);
    const draft = await saveResponse.json() as VoucherDraft;
    expect(draft.description).toBe(description);
    const selected = draft.lines.filter(line => line.value.existingPosition);
    expect(selected.map(line => line.value.existingPosition!.subledgerId)).toEqual(positions.items.map(item => item.subledgerId));
    expect(selected.map(line => line.value.costCenterId)).toEqual(positions.items.map(item => item.costCenterId));
    expect(selected.map(line => supplier ? line.value.debit : line.value.credit)).toEqual([125, 75]);
    expect(selected.map(line => line.value.description)).toEqual(positions.items.map(item => `Aplicación ${item.documentNumber}`));
    expect(selected.every(line => line.value.partyId === party.partyId && line.value.partySiteId === sites.items[0].partySiteId)).toBe(true);
    await capture.screenshot({ path: testInfo.outputPath("selected-payment-desktop.png") });
    await page.setViewportSize({ width: 390, height: 844 });
    await closeOpeningNotificationHint(page);
    expect(await capture.evaluate(node => node.scrollWidth <= node.clientWidth)).toBe(true);
    await capture.screenshot({ path: testInfo.outputPath("selected-payment-mobile.png") });
    const sending = page.waitForResponse(response => response.request().method() === "POST" && response.url().endsWith(`/manual/drafts/${draft.documentId}/send`));
    await capture.getByRole("button", { name: "Guardar comprobante", exact: true }).click();
    const sentResponse = await sending;
    expect(sentResponse.ok(), await sentResponse.text()).toBe(true);
    await expect(page).toHaveURL(supplier ? /financial-traceability$/ : /cash-receipts$/);
    await waitForRealPosting(context, draft.documentId);
    const sent = await scopedJson<VoucherDraft>("GET", `${api}/accounting/manual/drafts/${draft.documentId}`);
    expect(sent.status, sent.row.errorMessage ?? undefined).toBe("Posted");
    expect(sent.description).toBe(description);
    const entry = await scopedJson<AccountingEntry>("GET", `${api}/accounting/entries/by-document/${draft.documentId}`);
    expect(entry.debitTotal).toBe(200); expect(entry.creditTotal).toBe(200);
    await scopedJson("POST", `${api}/accounting/manual/drafts/${draft.documentId}/send`, { rowVersion: sent.rowVersion });
    const final = await scopedJson<AccountingOpenPositionPage>("GET",
      `${api}/accounting/open-positions?subledgerKind=${kind}&counterpartyRoleId=${roleId}&page=1&pageSize=10`);
    const expected = positions.items.map((item, index) => Number((item.outstandingAmount - (index === 0 ? 125 : 75)).toFixed(4)));
    expect(positions.items.map(item => final.items.find(value => value.subledgerId === item.subledgerId)?.outstandingAmount)).toEqual(expected);
    const replayEntry = await scopedJson<AccountingEntry>("GET", `${api}/accounting/entries/by-document/${draft.documentId}`);
    expect(replayEntry.entryId).toBe(entry.entryId);
    if (!supplier) {
      await page.setViewportSize({ width: 1440, height: 1000 });
      await page.goto(`/dashboard/cash-receipts?document=${draft.documentId}`);
      await expect(capture.getByLabel("Descripción", { exact: true })).toHaveValue(description);
      for (const [index, position] of positions.items.entries()) {
        const line = capture.getByRole("row", { name: `Partida ${index + 1}`, exact: true });
        await expect(line.getByLabel("Descripción de la partida", { exact: true })).toHaveValue(`Aplicación ${position.documentNumber}`);
      }
      await capture.screenshot({ path: testInfo.outputPath("recibo-contabilizado-con-descripcion.png") });
    }
    if (initial) {
      initial.fixture.Payments ??= {};
      initial.fixture.Payments[kind] = { documentId: draft.documentId, outstanding: expected };
      await writeFile(initial.path, JSON.stringify(initial.fixture, null, 2), "utf8");
    }
  });
}

for (const supplier of [true, false]) {
  const kind = supplier ? "Payable" : "Receivable";
  test(`obligación manual ${kind} conserva referencia y vence al plazo al liquidarla desde cartera`, async ({ page }, info) => {
    test.setTimeout(360_000);
    page.setDefaultTimeout(25_000);
    const context = await realAccountingContext(page);
    const { scopedJson, businessId } = context;
    const api = "/api/commerce/v1";
    const suffix = randomUUID().slice(0, 8);
    const name = `QA apertura ${kind} ${suffix}`;
    const reference = `REF-${suffix}`;
    const observation = `Obligación manual de prueba ${reference}`;
    const days = supplier ? 15 : 30;
    const amount = 840;
    const party = await scopedJson<{ partyId: string; supplierId?: string; customerId?: string }>("POST",
      `${api}/${supplier ? "suppliers" : "customers"}`, {
        ...await realPartyRequest(context, name),
        ...(supplier ? { purchaseEvidencePolicy: "InternalReceiptVoucher", defaultPaymentDueDays: days } : {}),
      });
    const roleId = supplier ? party.supplierId! : party.customerId!;
    if (!supplier) await scopedJson("PUT", `${api}/customers/${roleId}/credit`, {
      businessId, isCreditEnabled: true, defaultDueDays: days, creditLimit: 10_000,
    });
    const [debt, counterpart, cash] = await Promise.all([
      realAccountingAuxiliary(context, supplier ? "2296" : "1395", supplier ? "Liability" : "Asset",
        kind, supplier ? "Credit" : "Debit", null, true),
      realAccountingAuxiliary(context, supplier ? "5196" : "4196", supplier ? "Expense" : "Revenue",
        "General", supplier ? "Debit" : "Credit"),
      supplier ? realAccountingAuxiliary(context, "1109", "Asset", "Cash", "Debit") : Promise.resolve(null),
    ]);
    const { items: [center] } = await scopedJson<AccountingCostCenterPage>("GET", `${api}/accounting/cost-centers?isActive=true&pageSize=1`);
    expect(center).toBeTruthy();
    const form = page.getByRole("main");
    const row = (index: number) => form.getByRole("row", { name: `Partida ${index}`, exact: true });

    async function accountLine(index: number, account: AccountingAccount, side: "Débito" | "Crédito") {
      const target = row(index);
      await target.getByRole("combobox", { name: "Seleccionar cuenta contable", exact: true }).click();
      await page.getByPlaceholder("Buscar por código o nombre…").fill(account.code);
      await page.getByRole("option", { name: `${account.code} · ${account.name}`, exact: true }).click();
      await target.getByLabel(`${side} de la partida`, { exact: true }).fill(String(amount));
      const centerPicker = target.getByRole("combobox", { name: `Centro de costo de la partida ${index}`, exact: true });
      if (await centerPicker.isVisible() && !(await centerPicker.textContent())?.includes(center.name)) {
        await centerPicker.click();
        await page.getByPlaceholder("Buscar centro por código o nombre…").fill(center.code);
        await page.getByRole("option", { name: `${center.code} · ${center.name}`, exact: true }).click();
      }
    }

    async function post() {
      const accepted = page.waitForResponse(response => response.request().method() === "POST" &&
        /\/accounting\/manual\/drafts\/[^/]+\/send$/.test(response.url()));
      await form.getByRole("button", { name: "Guardar comprobante", exact: true }).click();
      const response = await accepted;
      expect(response.ok(), await response.text()).toBe(true);
      const voucher = await response.json() as VoucherDraft;
      await waitForRealPosting(context, voucher.documentId);
      const entry = await scopedJson<AccountingEntry>("GET", `${api}/accounting/entries/by-document/${voucher.documentId}`);
      expect([entry.debitTotal, entry.creditTotal]).toEqual([amount, amount]);
      return { voucher, entry };
    }

    await page.goto("/dashboard/financial-traceability?new=1");
    await form.getByRole("combobox", { name: "Seleccionar tercero principal", exact: true }).click();
    await page.getByPlaceholder("Buscar por nombre o identificación…").fill(name);
    await page.getByRole("option").filter({ hasText: name }).click();
    await form.getByLabel("Descripción", { exact: true }).fill(observation);
    await accountLine(1, debt, supplier ? "Crédito" : "Débito");
    await accountLine(2, counterpart, supplier ? "Débito" : "Crédito");
    await expect(row(2).getByRole("button", { name: "Datos de la partida 2" })).toHaveCount(0);
    await row(1).getByRole("button", { name: "Datos de la partida 1", exact: true }).click();
    const openingData = form.getByRole("region", { name: "Datos de la partida 1", exact: true });
    await openingData.getByLabel("Referencia del documento", { exact: true }).fill(reference);
    await expect(openingData).toContainText(`Plazo del ${supplier ? "proveedor" : "cliente"} · ${days} días`, { timeout: 60_000 });
    if (supplier) await expect(openingData.getByLabel("Vencimiento", { exact: true })).not.toHaveText("Selecciona una fecha");
    else await openingData.getByRole("button", { name: /^Usar / }).click();
    await openingData.screenshot({ path: info.outputPath("referencia-y-vencimiento.png") });
    await openingData.getByRole("button", { name: "Ocultar datos", exact: true }).click();
    const opening = await post();
    const due = addCalendarDays(opening.voucher.occurredAt.slice(0, 10), days);
    expect(opening.entry.lines).toEqual(expect.arrayContaining([
      expect.objectContaining({ accountCode: debt.code, debit: supplier ? 0 : amount, credit: supplier ? amount : 0 }),
      expect.objectContaining({ accountCode: counterpart.code, debit: supplier ? amount : 0, credit: supplier ? 0 : amount }),
    ]));
    const { items: [position] } = await scopedJson<AccountingOpenPositionPage>("GET",
      `${api}/accounting/open-positions?subledgerKind=${kind}&counterpartyRoleId=${roleId}&page=1&pageSize=10`);
    expect(position).toMatchObject({ documentNumber: reference, observation, outstandingAmount: amount });
    expect(position.dueDate?.slice(0, 10)).toBe(due);

    await page.goto(`/dashboard/${supplier ? "payables" : "receivables"}`);
    await page.getByRole("tab", { name: "Facturas", exact: true }).click();
    await page.getByText("Filtros", { exact: true }).click();
    const portfolioSearch = page.getByPlaceholder("Número de documento o identificación", { exact: true });
    await portfolioSearch.fill(reference);
    const portfolioRow = page.getByRole("row").filter({ hasText: reference });
    await expect(portfolioRow).toContainText(name, { timeout: 60_000 });
    await portfolioRow.screenshot({ path: info.outputPath("referencia-en-cartera.png") });
    await portfolioSearch.fill("");
    await page.getByRole("tab", { name: supplier ? "Proveedores" : "Clientes", exact: true }).click();
    await page.getByRole("combobox", { name: supplier ? "Filtrar proveedor y sede" : "Filtrar cliente y sede", exact: true }).click();
    await page.getByPlaceholder("Buscar por nombre o identificación…", { exact: true }).fill(name);
    await page.getByRole("option").filter({ hasText: name }).click();
    await page.getByRole("row").filter({ hasText: name }).getByRole("button", {
      name: supplier ? "Comprobante de egreso" : "Recibo de caja", exact: true,
    }).click();
    await expect(form.getByRole("combobox", { name: "Seleccionar tercero principal", exact: true })).toContainText(name);
    await form.getByLabel("Descripción", { exact: true }).fill(`Liquidación QA de ${reference}`);
    await form.getByRole("button", { name: "Ver documentos", exact: true }).click();
    const documents = form.getByRole("region", { name: "Documentos pendientes del tercero" });
    await documents.getByText("Filtros", { exact: true }).click();
    const searched = page.waitForResponse(response => {
      const url = new URL(response.url());
      return url.pathname.endsWith("/accounting/open-positions") && url.searchParams.get("search") === reference;
    }, { timeout: 70_000 });
    await documents.getByLabel("Buscar documento", { exact: true }).fill(reference);
    await documents.getByRole("button", { name: "Ver detalle", exact: true }).click();
    const searchedResponse = await searched;
    expect(searchedResponse.ok(), await searchedResponse.text()).toBe(true);
    const invoice = documents.getByRole("row", { name: `Documento ${reference}`, exact: true });
    await expect(invoice).toContainText(due, { timeout: 30_000 });
    await expect(invoice).toContainText(observation);
    await invoice.screenshot({ path: info.outputPath("referencia-en-el-comprobante.png") });
    await invoice.getByLabel(`Abono a ${reference}`, { exact: true }).fill(String(amount));
    await invoice.getByRole("button", { name: "Agregar a partidas", exact: true }).click();
    await expect(row(1).getByLabel("Descripción de la partida", { exact: true })).toHaveValue(`Aplicación ${reference}`);
    if (supplier) {
      if (await row(2).count() === 0) await form.getByRole("button", { name: "Agregar partida", exact: true }).click();
      await accountLine(2, cash!, "Crédito");
    } else {
      await form.getByRole("button", { name: "Agregar forma de pago", exact: true }).click();
      await form.getByRole("combobox", { name: "Seleccionar forma de pago", exact: true }).click();
      await page.getByPlaceholder("Buscar código o nombre…").fill(process.env.AURALY_E2E_CASH_FORM_NAME ?? "Efectivo");
      await page.getByRole("option").first().click();
      await form.getByLabel("Valor recibido por la forma 1", { exact: true }).fill(String(amount));
      const copyCenter = row(2).getByRole("button", { name: "Copiar centro de costo de los documentos a la partida 2", exact: true });
      if (await copyCenter.isVisible()) await copyCenter.click();
    }
    await post();
    const final = await scopedJson<{ documentNumber: string; outstandingAmount: number; dueDate: string }>("GET",
      `${api}/${supplier ? "payables" : "receivables"}/${position.subledgerId}`);
    expect(final).toMatchObject({ documentNumber: reference, outstandingAmount: 0 });
    expect(final.dueDate.slice(0, 10)).toBe(due);
  });
}
