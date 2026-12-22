import { expect, test } from "@playwright/test";
import type { SaveVoucherDraft, VoucherDraft } from "../src/services/api/accounting";
import { financialVoucherScenario, installFinancialVoucherContext, mockVoucherList } from "./support/financial-voucher";

for (const numberOfInvoices of [1, 2]) {
  test(`captura retenciones en el egreso con ${numberOfInvoices} factura(s)`, async ({ page, baseURL }, info) => {
    test.setTimeout(120_000);
    const scenario = financialVoucherScenario();
    scenario.user.permissions.push("commerce.taxation.withholdings.manage", "commerce.taxation.withholdings.view");
    await installFinancialVoucherContext(page, baseURL!, scenario);
    const [first, cash] = scenario.draft.lines;
    const second = { ...first, value: { ...first.value, lineId: "dddddddd-dddd-4ddd-8ddd-000000000002",
      reference: "FACT-2", description: "Segunda factura", existingPosition: { subledgerKind: "Payable" as const,
        subledgerId: "dddddddd-dddd-4ddd-8ddd-000000000003" } } };
    const debts = numberOfInvoices === 1 ? [first] : [first, second];
    const centerId = "cccccccc-cccc-4ccc-8ccc-000000000001";
    const initial: VoucherDraft = { ...scenario.draft, lines: [...debts, { ...cash, value: { ...cash.value, credit: numberOfInvoices * 100 } }]
      .map(line => ({ ...line, value: { ...line.value, costCenterId: centerId } })) };
    const ruleId = "eeeeeeee-eeee-4eee-8eee-000000000001";
    const accountId = "eeeeeeee-eeee-4eee-8eee-000000000002";
    const ruleName = "Retefuente compras nacionales con nombre largo";
    let catalogReads = 0;
    let sent = 0;
    let saved: SaveVoucherDraft | undefined;
    let current = initial;
    await mockVoucherList(page, () => current);
    await page.route("**/accounting/open-positions?**", route => route.fulfill({ json: {
      items: debts.map(line => ({
        subledgerKind: "Payable", subledgerId: line.value.existingPosition!.subledgerId,
        sourceDocumentId: scenario.documentId, documentNumber: line.value.reference,
        observation: `Observación de origen de ${line.value.reference}`,
        occurredAt: initial.occurredAt, currencyCode: "COP", outstandingAmount: 100, availableAmount: 100,
        openingCredit: 100, accountId: line.value.accountId, partyId: initial.mainPartyId,
      })),
      totalCount: debts.length,
    } }));
    await page.route("**/taxation/withholding-rules?**", route => {
      catalogReads++;
      return route.fulfill({ json: [
        { ruleId, version: 1, name: ruleName, kind: "IncomeTax", rate: 10, minimumBase: 0,
          isActive: true, purchaseAccountId: accountId, purchaseAccountCode: "23654001", purchaseAccountName: "Retención por compras" },
        { ruleId: "eeeeeeee-eeee-4eee-8eee-000000000004", version: 1, name: "Solo ventas", kind: "IncomeTax",
          rate: 2.5, minimumBase: 0, isActive: true, saleAccountId: accountId },
      ] });
    });
    const draftPath = `**/accounting/manual/drafts/${scenario.documentId}`;
    await page.route(draftPath, route => {
      if (route.request().method() === "GET") return route.fulfill({ json: current });
      saved = route.request().postDataJSON() as SaveVoucherDraft;
      current = { ...current, ...saved, rowVersion: "AAAAAAAAAAI=", lines: saved.lines.map(value => {
        const original = initial.lines.find(line => line.value.lineId === value.lineId);
        return { value, partyName: current.mainPartyName ?? null, partyIdentification: null,
          costCenterName: "Centro de prueba", accountCode: original?.accountCode ?? "23654001", accountName: original?.accountName ?? "Retención por compras" };
      }) };
      return route.fulfill({ json: current });
    });
    await page.route(`${draftPath}/send`, route => {
      sent++;
      current = { ...current, sentAt: current.occurredAt, status: "Posted", canEdit: false, canSend: false,
        row: { ...current.row, status: "Posted", entryNumber: "ASI-QA" } };
      return route.fulfill({ json: current });
    });
    await page.goto(`/dashboard/financial-traceability?document=${scenario.documentId}`);
    const main = page.getByRole("main");
    const invoice = (index: number) => main.getByRole("row", { name: `Documento FACT-${index + 1}`, exact: true });
    const editor = (index: number) => main.getByRole("region", { name: `Retención de FACT-${index + 1}`, exact: true });
    const addWithholding = (index: number) => invoice(index).getByRole("button", { name: "Agregar retención", exact: true });
    const hideWithholding = (index: number) => invoice(index).getByRole("button", { name: "Ocultar retenciones", exact: true });
    await expect(main.getByRole("heading", { name: "Comprobante de egreso" })).toBeVisible();
    await main.getByRole("button", { name: "Ver documentos", exact: true }).click();
    await expect(invoice(0).getByRole("button", { name: "Actualizar abono", exact: true })).toBeVisible();
    await expect(editor(0)).toHaveCount(0);
    expect(catalogReads).toBe(0);
    for (let index = 0; index < numberOfInvoices; index++) {
      const target = editor(index);
      await expect(invoice(index).getByText(`Observación de origen de FACT-${index + 1}`, { exact: true })).toBeVisible();
      await addWithholding(index).click();
      await target.getByRole("combobox", { name: "Retención", exact: true }).click();
      await expect(page.getByRole("option", { name: /Solo ventas/ })).toHaveCount(0);
      await page.getByRole("option", { name: new RegExp(ruleName) }).click();
      await expect(target).toContainText("23654001");
      await target.getByRole("textbox", { name: "Base de retención", exact: true }).fill("100");
      await expect(target.getByRole("textbox", { name: "Valor retenido", exact: true })).toHaveValue("10");
      await expect(main.getByRole("button", { name: "Guardar comprobante", exact: true })).toBeDisabled();
      await expect(page.getByRole("dialog")).toHaveCount(0);
      if (index === 0) {
        if (numberOfInvoices === 2) {
          await expect(editor(1)).toHaveCount(0);
          await expect(addWithholding(1)).toBeDisabled();
        }
        for (const viewport of [{ width: 1440, height: 900 }, { width: 1366, height: 768 }, { width: 820, height: 900 }, { width: 390, height: 844 }]) {
          await page.setViewportSize(viewport);
          await invoice(index).scrollIntoViewIfNeeded();
          const balance = (await invoice(index).getByText(/^\$\s*100$/).boundingBox())!;
          const amount = (await invoice(index).getByRole("textbox", { name: `Abono a FACT-${index + 1}` }).boundingBox())!;
          expect(Math.abs(balance.y + balance.height / 2 - amount.y - amount.height / 2)).toBeLessThanOrEqual(2);
          expect(amount.width).toBeLessThan(180);
          expect(await target.evaluate(node => node.scrollWidth <= node.clientWidth), `Desborde a ${viewport.width}px`).toBe(true);
          await main.getByRole("region", { name: "Documentos pendientes del tercero" }).screenshot({
            path: info.outputPath(`egreso-retencion-${viewport.width}.png`),
          });
        }
        await page.setViewportSize({ width: 1366, height: 768 });
      }
      await target.getByRole("button", { name: "Agregar retención", exact: true }).click();
      await expect(target).toContainText("Neto de la factura");
      await expect(target).toContainText(/\$\s*90/);
      await hideWithholding(index).click();
      await expect(target).toHaveCount(0);
    }
    await addWithholding(0).click();
    await editor(0).getByRole("button", { name: "Agregar otra", exact: true }).click();
    await expect(editor(0).getByText("No hay más retenciones disponibles para esta operación.")).toBeVisible();
    await editor(0).getByRole("button", { name: "Cancelar", exact: true }).click();
    await editor(0).getByRole("button", { name: `Editar retención ${ruleName}`, exact: true }).click();
    await expect(editor(0).getByRole("textbox", { name: "Valor retenido", exact: true })).toHaveValue("10");
    await editor(0).getByRole("textbox", { name: "Base de retención", exact: true }).fill("80");
    await editor(0).getByRole("button", { name: "Guardar cambios", exact: true }).click();
    await expect(editor(0)).toContainText(/\$\s*92/);
    const retentionRow = main.getByRole("row", { name: `Partida ${numberOfInvoices + 2}`, exact: true });
    const base = retentionRow.getByRole("textbox", { name: "Base de la partida", exact: true });
    const credit = retentionRow.getByRole("textbox", { name: "Crédito de la partida", exact: true });
    await expect(base).toBeDisabled();
    await expect(credit).toBeDisabled();
    await expect(base).toHaveValue("80");
    await expect(credit).toHaveValue("8");
    await editor(0).getByRole("button", { name: `Editar retención ${ruleName}`, exact: true }).click();
    await editor(0).getByRole("textbox", { name: "Base de retención", exact: true }).fill("100");
    await editor(0).getByRole("button", { name: "Guardar cambios", exact: true }).click();
    await hideWithholding(0).click();
    const payment = invoice(0).getByRole("textbox", { name: "Abono a FACT-1", exact: true });
    await payment.fill("5");
    await invoice(0).getByRole("button", { name: "Actualizar abono" }).click();
    await expect(main.getByText("El valor a aplicar debe cubrir la retención y los ajustes de la factura.")).toBeVisible();
    await payment.fill("95");
    await invoice(0).getByRole("button", { name: "Actualizar abono" }).click();
    await addWithholding(0).click();
    await expect(editor(0)).toContainText(/\$\s*85/);
    await expect(base).toHaveValue("100");
    await expect(credit).toHaveValue("10");
    await hideWithholding(0).click();
    await payment.fill("100");
    await invoice(0).getByRole("button", { name: "Actualizar abono" }).click();
    expect(catalogReads).toBe(1);
    const cashRow = main.getByRole("row", { name: `Partida ${numberOfInvoices + 1}`, exact: true });
    await cashRow.getByRole("textbox", { name: "Crédito de la partida", exact: true }).fill(String(numberOfInvoices * 90));
    await expect(cashRow.getByRole("textbox", { name: "Crédito de la partida", exact: true })).toHaveValue(String(numberOfInvoices * 90));
    await main.getByRole("button", { name: "Guardar comprobante", exact: true }).click();
    await expect(page).toHaveURL(/financial-traceability$/);
    expect(sent).toBe(1);
    expect(saved?.lines.filter(line => !!line.withholding).map(line => [line.financialConceptTargetLineId, line.reference, line.credit, line.accountId]))
      .toEqual(debts.map(line => [line.value.lineId, line.value.reference, 10, accountId]));
    expect(saved?.lines.filter(line => line.accountId === cash.value.accountId).map(line => line.credit)).toEqual([numberOfInvoices * 90]);
    expect(new Set(saved?.lines.map(line => line.financialGroupId))).toEqual(new Set([scenario.documentId]));
  });
}
