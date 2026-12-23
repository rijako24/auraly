import { expect, test } from "@playwright/test";
import type { SaveVoucherDraft, VoucherDraft } from "../src/services/api/accounting";
import type { PaymentMethod } from "../src/services/api/payment-methods";
import { financialVoucherScenario, installFinancialVoucherContext, mockVoucherList } from "./support/financial-voucher";
import { paymentCatalogFixture } from "./support/payment-catalog";

for (const supplier of [false, true]) for (const posted of [false, true]) test(`formas largas en móvil: ${supplier ? "egreso" : "recibo"} ${posted ? "contabilizado" : "borrador"} conserva el ancho de la página`, async ({page,baseURL},info)=>{
  await page.setViewportSize({width:390,height:844});
  const scenario=financialVoucherScenario();
  scenario.draft.voucherTypeCode=supplier?"Disbursement":"CashReceipt";
  scenario.draft.lines[0]={...scenario.draft.lines[0],accountCode:supplier?"22050501":"13050501",accountName:supplier?"Proveedor":"Cliente",
    value:{...scenario.draft.lines[0].value,debit:supplier?100:0,credit:supplier?0:100,existingPosition:{subledgerKind:supplier?"Payable":"Receivable",subledgerId:scenario.positionId}}};
  const forms=paymentCatalogFixture({Cash:"Caja operativa adicional para verificar nombres completos",DebitCard:"Tarjeta débito adicional para verificar nombres completos",CreditCard:"Tarjeta crédito adicional para verificar nombres completos",Transfer:"Transferencia bancaria adicional para verificar nombres completos"},supplier).forms;
  const prototype=scenario.draft.lines[1];
  scenario.draft.lines=[scenario.draft.lines[0],...forms.map((form,index)=>({...prototype,accountCode:"110505000000000000000001",accountName:"Cuenta utilizada por el medio de pago",
    value:{...prototype.value,lineId:`bbbbbbbb-bbbb-bbbb-bbbb-${String(index+1).padStart(12,"0")}`,debit:supplier?0:25,credit:supplier?25:0,
      paymentEvidence:{tenderedAmount:25,paymentMethodId:form.paymentMethodId,paymentMethodTypeCode:form.methodCode,paymentMethodName:form.name,paymentMethodCode:form.code,paymentMethodVersion:form.version,cardFranchiseCode:"Visa",approvalNumber:"APROBACION-MOVIL",notes:null}}}))];
  if(posted){scenario.draft.sentAt="2026-11-21T06:00:00Z";scenario.draft.status="Posted";scenario.draft.canEdit=false;scenario.draft.row.status="Posted";}
  await installFinancialVoucherContext(page,baseURL!,scenario);
  await page.route(`**/manual/drafts/${scenario.documentId}`,route=>route.fulfill({json:scenario.draft}));
  await page.goto(`/dashboard/${supplier?"financial-traceability":"cash-receipts"}?document=${scenario.documentId}`);
  const panel=page.getByRole("region",{name:"Formas de pago del comprobante",exact:true});
  await expect(page.getByText("Iniciando Auraly", { exact: true })).toBeHidden();
  await expect(page.getByLabel("Fecha de pago", { exact: true })).toBeVisible();
  if (supplier) {
    await expect(panel).toHaveCount(0);
    await expect(page.getByRole("row", {name:"Partida 2",exact:true})).toBeVisible();
  } else await expect(panel.getByRole("group",{name:"Forma de pago 1",exact:true})).toBeVisible();
  await expect.poll(()=>page.getByRole("main").evaluate(main=>main.scrollWidth-main.clientWidth)).toBeLessThanOrEqual(1);
  for(const fieldset of await panel.locator("fieldset").all()) expect(await fieldset.evaluate(e=>e.getBoundingClientRect().width<=e.parentElement!.clientWidth)).toBe(true);
  const footer=page.locator('footer[aria-label="Totales y acciones del comprobante"]');
  for(const width of [1398,1366]) {
    await page.setViewportSize({width,height:782});
    await footer.scrollIntoViewIfNeeded();
    expect((await footer.boundingBox())!.height).toBeLessThan(165);
    expect(await footer.evaluate(e=>e.scrollWidth-e.clientWidth)).toBeLessThanOrEqual(1);
    await page.screenshot({path:info.outputPath(`voucher-footer-${width}.png`)});
  }
  await page.setViewportSize({width:390,height:844});
  if (!supplier) await panel.getByRole("group",{name:"Forma de pago 2",exact:true}).scrollIntoViewIfNeeded();
  await page.screenshot({path:info.outputPath("voucher-long-payments-mobile.png"),fullPage:true});
});

test("un excedente requiere clasificación explícita y puede conservarse como borrador", async ({page,baseURL})=>{
  const scenario=financialVoucherScenario();
  scenario.draft.voucherTypeCode="CashReceipt";
  scenario.draft.lines[0].value={...scenario.draft.lines[0].value,debit:0,credit:50,
    existingPosition:{subledgerKind:"Receivable",subledgerId:scenario.positionId}};
  scenario.draft.lines[1].value={...scenario.draft.lines[1].value,debit:100,credit:0};
  let draft=scenario.draft,sends=0;
  const writes:SaveVoucherDraft[]=[];
  await installFinancialVoucherContext(page,baseURL!,scenario);
  await page.route("**/api/**",async route=>{
    const request=route.request(),path=new URL(request.url()).pathname;
    if(path.endsWith(`/manual/drafts/${draft.documentId}/send`)) {
      sends++;await route.fulfill({status:500,json:{}});return;
    }
    if(path.endsWith(`/manual/drafts/${draft.documentId}`)) {
      if(request.method()==="PUT") {
        const value=request.postDataJSON() as SaveVoucherDraft;writes.push(value);
        draft={...draft,...value,rowVersion:"AAAAAAAAAAI=",canSend:false,
          lines:value.lines.map((value,index)=>({...draft.lines[index],value}))};
      }
      await route.fulfill({json:draft});return;
    }
    await route.fallback();
  });
  await page.goto(`/dashboard/cash-receipts?document=${draft.documentId}`);
  await page.getByLabel("Descripción",{exact:true}).fill("Recepción mayor al abono aplicado");
  await page.getByRole("button",{name:"Guardar comprobante",exact:true}).click();
  await expect(page.getByRole("alert").filter({hasText:"por clasificar"})).toContainText("cuenta de anticipo");
  await expect(page.getByRole("alert").filter({hasText:"por clasificar"})).not.toContainText("concepto");
  expect(writes).toHaveLength(0);expect(sends).toBe(0);
  await expect(page.getByRole("row",{name:/^Partida \d+$/})).toHaveCount(2);
  await page.getByRole("button",{name:"Guardar borrador",exact:true}).click();
  await expect(page.getByRole("button",{name:"Guardar borrador",exact:true})).toBeDisabled();
  expect(writes).toHaveLength(1);expect(sends).toBe(0);
  expect(writes[0].lines).toHaveLength(2);
  expect(writes[0].lines.some(line=>line.financialConceptId)).toBe(false);
});

test("egreso usa el auxiliar de la partida y guarda sin solicitar formas de pago", async ({page,baseURL}, info) => {
  const scenario = financialVoucherScenario();
  const draft = scenario.draft;
  draft.lines[1].value.paymentEvidence = null;
  const writes: SaveVoucherDraft[] = [];
  let catalogReads = 0;
  await installFinancialVoucherContext(page,baseURL!,scenario);
  await page.route("**/api/**", async route => {
    const request = route.request(), url = new URL(request.url());
    if (url.pathname.includes("/payment-methods")) catalogReads++;
    if (!url.pathname.endsWith("/manual/drafts/" + draft.documentId)) return route.fallback();
    if (request.method() === "PUT") writes.push(request.postDataJSON());
    await route.fulfill({json:draft});
  });
  await page.goto("/dashboard/financial-traceability?document=" + draft.documentId);
  const line = page.getByRole("row", {name:"Partida 2", exact:true});
  await expect(line.getByRole("combobox", {name:"Seleccionar cuenta contable"})).toBeEnabled();
  await expect(page.getByRole("button",{name:/Agregar forma de pago|Agregar cuenta/})).toHaveCount(0);
  await expect(page.getByRole("region",{name:"Formas de pago del comprobante"})).toHaveCount(0);
  for (const width of [390,768,1366]) {
    await page.setViewportSize({width,height:844});
    await line.scrollIntoViewIfNeeded();
    await page.screenshot({path:info.outputPath(`egreso-${width}.png`)});
  }
  await page.getByLabel("Descripción",{exact:true}).fill("Abono desde caja");
  await page.getByRole("button",{name:"Guardar borrador",exact:true}).click();
  await expect.poll(() => writes.length).toBe(1);
  expect(writes[0].lines[1].accountId).toBe(draft.lines[1].value.accountId);
  expect(writes[0].lines[1].paymentEvidence ?? null).toBeNull();
  expect(catalogReads).toBe(0);
});

test(`recibo conserva dos formas del catálogo y muestra la cuenta utilizada sin recargas`, async ({ page, baseURL }, testInfo) => {
  const scenario = financialVoucherScenario();
  scenario.user.permissions.push("receivables.payments.create");
  scenario.draft.voucherTypeCode = "CashReceipt";
  scenario.draft.lines[0].value = { ...scenario.draft.lines[0].value, debit: 0, credit: 100,
    existingPosition: { subledgerKind: "Receivable", subledgerId: scenario.positionId } };
  scenario.draft.lines[1].value = { ...scenario.draft.lines[1].value, debit: 100, credit: 0 };
  const id = (number: number) => `00000000-0000-0000-0000-${String(number).padStart(12, "0")}`;
  const forms: PaymentMethod[] = Array.from({ length: 8 }, (_, index) => ({ paymentMethodId: id(index + 1), code: `CAJA-${index + 1}`,
    name: `Caja configurada ${index + 1}`, paymentTypeId: id(30), methodCode: "Cash", typeLabel: "Efectivo",
    accountId: id(index + 10), accountCode: `110505${index + 1}`, accountName: `Auxiliar de caja ${index + 1}`, bankAccountId: null,
    useForSales: false, useForReceipts: true, useForSupplierPayments: true, useForPayroll: false, useForVouchers: false,
    isActive: true, sortOrder: index, version: 1, rowVersion: "AAAAAAAAAAE=" }));
  let draft = scenario.draft, reads = 0, formReads = 0, sends = 0, positionReads = 0;
  const writes: SaveVoucherDraft[] = [];
  await installFinancialVoucherContext(page, baseURL!, scenario);
  await page.route("**/api/**", async route => {
    const request = route.request(), url = new URL(request.url());
    if (url.pathname.endsWith("/accounting/open-positions")) {
      positionReads++;
      await route.fulfill({ json: { items: [], page: 1, pageSize: 10, totalCount: 0, totalOutstandingAmount: 0 } }); return;
    }
    if (url.pathname.endsWith("/payment-methods/")) {
      formReads++;
      expect(url.searchParams.get("usage")).toBe("Receipts");
      await route.fulfill({ json: { items: forms, page: 1, pageSize: 10, totalCount: 8 } }); return;
    }
    if (url.pathname.endsWith(`/manual/drafts/${draft.documentId}`)) {
      if (request.method() === "GET") reads++;
      else if (request.method() === "PUT") {
        const value = request.postDataJSON() as SaveVoucherDraft; writes.push(value);
        draft = { ...draft, ...value, rowVersion: "AAAAAAAAAAI=", lines: value.lines.map(line => {
          const previous = draft.lines.find(item => item.value.lineId === line.lineId);
          const method = forms.find(item => item.paymentMethodId === line.paymentEvidence?.paymentMethodId);
          return { ...previous, value: line, accountCode: method?.accountCode ?? previous?.accountCode ?? null,
            accountName: method?.accountName ?? previous?.accountName ?? null, partyName: previous?.partyName ?? draft.mainPartyName ?? null,
            partyIdentification: previous?.partyIdentification ?? null, costCenterName: previous?.costCenterName ?? null };
        }) };
      }
      await route.fulfill({ json: draft }); return;
    }
    if (url.pathname.endsWith(`/manual/drafts/${draft.documentId}/send`)) {
      sends++;
      const monetary = draft.lines.filter(line => line.value.paymentEvidence?.paymentMethodId);
      draft = { ...draft, sentAt: "2026-11-10T15:00:00Z", status: "Posted", canEdit: false, canSend: false,
        row: { ...draft.row, status: "Posted" }, appliedPaymentMethods: monetary.map((line, index) => ({
          sourceLineId: line.value.lineId!, paymentMethodId: line.value.paymentEvidence!.paymentMethodId!, methodCode: "Cash",
          version: index === 0 ? 2 : 1, code: line.value.paymentEvidence!.paymentMethodCode!,
          name: index === 0 ? "Caja utilizada" : line.value.paymentEvidence!.paymentMethodName!,
          accountId: index === 0 ? id(100) : line.value.accountId!, accountCode: index === 0 ? "11059901" : line.accountCode!,
          accountName: index === 0 ? "Auxiliar vigente al contabilizar" : line.accountName!, bankAccountId: null })) } satisfies VoucherDraft;
      await route.fulfill({ json: draft }); return;
    }
    await route.fallback();
  });
  await page.goto(`/dashboard/financial-traceability?document=${draft.documentId}`);
    const panel = page.getByRole("region", { name: "Formas de pago del comprobante", exact: true });
    await expect(panel).toBeVisible();
    await expect(page.getByText("Grupo de partidas vinculadas",{exact:true})).toHaveCount(0);
    const rowCount = await page.getByRole("row", { name: /^Partida \d+$/ }).count();
    {
      const open = panel.getByRole("button", { name: "Agregar forma de pago", exact: true });
      await expect(panel.getByLabel("Valor de la nueva forma de pago", { exact: true })).toHaveCount(0);
      expect(formReads).toBe(0);
      await open.click();
      await panel.getByLabel("Valor de la nueva forma de pago", { exact: true }).fill("123");
      await panel.getByRole("button", { name: "Cancelar nueva forma" }).click();
      await expect(panel.getByLabel("Valor de la nueva forma de pago", { exact: true })).toHaveCount(0);
      await open.click();
      await expect(panel.getByLabel("Valor de la nueva forma de pago", { exact: true })).not.toHaveValue("123");
    }
    await panel.getByRole("combobox", { name: "Seleccionar forma de pago", exact: true }).click();
    await page.keyboard.press("Escape");
    await expect(page.getByRole("row", { name: /^Partida \d+$/ })).toHaveCount(rowCount);
    await expect(page.getByRole("button", { name: "Guardar borrador", exact: true })).toBeDisabled();
    await panel.getByRole("combobox", { name: "Forma de pago 1", exact: true }).click();
    await page.getByRole("option", { name: /Caja configurada 1/ }).click();
    await panel.getByLabel(`Valor recibido por la forma 1`, { exact: true }).fill("60");
    const fillFirst = panel.getByRole("button", { name: "Cargar valor pendiente en valor recibido por la forma 1" });
    await fillFirst.click();
    await expect(panel.getByLabel("Valor recibido por la forma 1", { exact: true })).toHaveValue("100");
    await expect(fillFirst).toBeDisabled();
    await panel.getByLabel("Valor recibido por la forma 1", { exact: true }).fill("60");
    await expect(panel.getByText(/Observación del pago|Otra forma de pago/)).toHaveCount(0);
    await expect(panel.getByRole("button",{name:"Quitar forma de pago 1"})).toHaveText("");
    await expect(panel.getByLabel("Número de aprobación")).toHaveCount(0);
    await expect(panel.getByLabel("Referencia de transferencia")).toHaveCount(0);
    await expect(page.getByRole("dialog", { name: /(?:Detalles|Datos) de la partida/ })).toHaveCount(0);
    await expect(page.getByRole("row", { name: "Partida 2", exact: true }).getByRole("combobox", { name: "Seleccionar cuenta contable", exact: true })).toBeDisabled();
    const add = panel.getByRole("group", { name: "Agregar forma de pago", exact: true });
    await add.getByRole("combobox", { name: "Seleccionar forma de pago", exact: true }).click();
    await page.getByRole("option", { name: /Caja configurada 1/ }).click();
    await expect(add.getByRole("alert")).toContainText("ya está en las partidas");
    await expect(page.getByRole("row", { name: /^Partida \d+$/ })).toHaveCount(rowCount);
    await add.getByRole("button", { name: "Cargar valor pendiente en valor de la nueva forma de pago" }).click();
    await expect(add.getByLabel("Valor de la nueva forma de pago", { exact: true })).toHaveValue("40");
    await add.getByRole("combobox", { name: "Seleccionar forma de pago", exact: true }).click();
    await page.getByRole("option", { name: /Caja configurada 8/ }).click();
    await expect(panel.getByLabel("Valor recibido por la forma 2", { exact: true })).toHaveValue("40");
    await expect(page.getByRole("row", { name: /^Partida \d+$/ })).toHaveCount(rowCount + 1);
    await expect(add).toHaveCount(0);
  await page.getByRole("button", { name: "Guardar borrador", exact: true }).click();
  await expect(page.getByRole("button", { name: "Guardar borrador", exact: true })).toBeDisabled();
  expect(writes).toHaveLength(1);
  expect(writes[0].lines.filter(line => line.paymentEvidence?.paymentMethodId).map(line => line.paymentEvidence!.paymentMethodId)).toEqual([forms[0].paymentMethodId, forms[7].paymentMethodId]);
  expect(writes[0].lines.every(line => line.financialGroupId === draft.documentId)).toBe(true);
  expect(writes[0].lines.reduce((sum, line) => sum + line.debit - line.credit, 0)).toBe(0);
  await page.getByRole("button", { name: "Ver documentos", exact: true }).click();
  await expect(page.getByRole("region", { name: "Documentos pendientes del tercero", exact: true })).toContainText("No hay documentos pendientes");
  await mockVoucherList(page, () => draft);
  await page.getByRole("button", { name: "Guardar comprobante", exact: true }).click();
  await page.getByRole("button", { name: "Ver documento", exact: true }).click();
  await expect(page.getByRole("region", { name: "Formas de pago utilizadas", exact: true })).toContainText("Caja utilizada · 11059901 · Auxiliar vigente al contabilizar");
  await expect(page.getByRole("row", { name: "Partida 2", exact: true })).toContainText("11059901");
  await expect(page.getByRole("region", { name: "Documentos pendientes del tercero", exact: true })).toHaveCount(0);
  await expect(page.getByRole("main")).toContainText("Contabilizado");
  await expect(page.getByRole("main")).not.toContainText("Posted");
  expect(positionReads).toBe(1);
  expect(reads).toBe(1); expect(formReads).toBe(1); expect(sends).toBe(1); expect(writes).toHaveLength(1);
  await page.screenshot({ path: testInfo.outputPath("voucher-configured-forms.png"), fullPage: true });
});

for (const methodCode of ["Cash", "DebitCard", "CreditCard", "Transfer"] as const) {
  test(`recibo captura ${methodCode} en el panel y agrega una sola partida con su evidencia`, async ({ page, baseURL }) => {
    const scenario = financialVoucherScenario();
    scenario.draft.voucherTypeCode = "CashReceipt";
    scenario.draft.lines = [{ ...scenario.draft.lines[0], value: { ...scenario.draft.lines[0].value,
      debit: 0, credit: 100, existingPosition: { subledgerKind: "Receivable", subledgerId: scenario.positionId } } }];
    const forms: PaymentMethod[] = ["Cash", "DebitCard", "CreditCard", "Transfer"].map((code, index) => ({
      paymentMethodId: `00000000-0000-0000-0000-00000000000${index + 1}`, code: `FORMA-${index}`, name: `Medio ${code}`,
      paymentTypeId: `00000000-0000-0000-0000-00000000001${index}`, methodCode: code, typeLabel: code,
      accountId: `00000000-0000-0000-0000-00000000002${index}`, accountCode: `11050${index}`, accountName: `Cuenta ${code}`,
      bankAccountId: null, useForSales: false, useForReceipts: true, useForSupplierPayments: true,
      useForPayroll: false, useForVouchers: false, isActive: true, sortOrder: index, version: 1, rowVersion: "AAAAAAAAAAE=",
    }));
    let draft = scenario.draft, reads = 0, formReads = 0, franchiseReads = 0;
    const writes: SaveVoucherDraft[] = [];
    await installFinancialVoucherContext(page, baseURL!, scenario);
    await page.route("**/api/**", async route => {
      const request = route.request(), path = new URL(request.url()).pathname;
      if (path.endsWith("/payment-methods/")) {
        expect(new URL(request.url()).searchParams.get("usage")).toBe("Receipts");
        const items = forms;
        formReads++; await route.fulfill({ json: { items, page: 1, pageSize: 10, totalCount: items.length } }); return;
      }
      if (path.endsWith("/reference-options/card-franchise")) {
        franchiseReads++; await route.fulfill({ json: [{ id: "visa", code: "Visa", label: "Visa" }] }); return;
      }
      if (path.endsWith(`/manual/drafts/${draft.documentId}`)) {
        if (request.method() === "GET") reads++;
        else {
          const value = request.postDataJSON() as SaveVoucherDraft; writes.push(value);
          draft = { ...draft, ...value, rowVersion: "AAAAAAAAAAI=", lines: value.lines.map(line => ({ value: line,
            accountCode: "110505", accountName: "Cuenta", partyName: draft.mainPartyName ?? null, partyIdentification: null, costCenterName: null })) };
        }
        await route.fulfill({ json: draft }); return;
      }
      await route.fallback();
    });
    await page.goto(`/dashboard/cash-receipts?document=${draft.documentId}`);
    const panel = page.getByRole("region", { name: "Formas de pago del comprobante", exact: true });
    const add = panel.getByRole("group", { name: "Agregar forma de pago", exact: true });
    await panel.getByRole("button",{name: "Agregar forma de pago",exact:true}).click();
    await add.getByRole("combobox", { name: "Seleccionar forma de pago", exact: true }).click();
    await page.getByRole("option", { name: `Medio ${methodCode}`, exact: false }).click();
    await expect(page.getByRole("dialog", { name: /Detalles/ })).toHaveCount(0);
    await expect(page.getByRole("row", { name: /^Partida \d+$/ })).toHaveCount(2);
    const activeForm = panel.getByRole("group",{name:"Forma de pago 1",exact:true});
    await activeForm.getByLabel("Valor recibido por la forma 1", { exact: true }).fill("100");
    const card = methodCode === "DebitCard" || methodCode === "CreditCard";
    await expect(activeForm.getByLabel("Número de aprobación", { exact: true })).toHaveCount(card ? 1 : 0);
    await expect(activeForm.getByLabel("Referencia de transferencia", { exact: true })).toHaveCount(methodCode === "Transfer" ? 1 : 0);
    if (card) {
      await activeForm.getByLabel("Número de aprobación", { exact: true }).fill("AP-123");
      await activeForm.getByRole("combobox", { name: "Franquicia de la forma 1", exact: true }).click();
      await page.getByRole("option", { name: "Visa", exact: true }).click();
    }
    if (methodCode === "Transfer") {
      await activeForm.getByLabel("Referencia de transferencia", { exact: true }).fill("TR-123");
    }
    await expect(page.getByRole("row", { name: /^Partida \d+$/ })).toHaveCount(2);
    await expect(add).toHaveCount(0);
    await page.getByRole("button", { name: "Guardar borrador", exact: true }).click();
    await expect(page.getByRole("button", { name: "Guardar borrador", exact: true })).toBeDisabled();
    expect(writes).toHaveLength(1);
    const payment = writes[0].lines.find(line => line.paymentEvidence?.paymentMethodId)!;
    expect(payment.debit).toBe(100); expect(payment.credit).toBe(0);
    expect(payment.financialGroupId).toBe(draft.documentId);
    expect(payment.reference ?? null).toBe(methodCode === "Transfer" ? "TR-123" : null);
    expect(payment.paymentEvidence?.approvalNumber ?? null).toBe(card ? "AP-123" : null);
    expect(payment.paymentEvidence?.cardFranchiseCode ?? null).toBe(card ? "Visa" : null);
    if (card) {
      await panel.getByRole("combobox", { name: "Forma de pago 1", exact: true }).click();
      await page.getByRole("option", { name: /Medio Cash/ }).click();
      await expect(panel.getByLabel("Número de aprobación", { exact: true })).toHaveCount(0);
      await page.getByRole("button", { name: "Guardar borrador", exact: true }).click();
      await expect(page.getByRole("button", { name: "Guardar borrador", exact: true })).toBeDisabled();
      const changed = writes[1].lines.find(line => line.lineId === payment.lineId)!;
      expect(changed.debit).toBe(100); expect(changed.credit).toBe(0); expect(changed.paymentEvidence?.approvalNumber).toBeNull();
      expect(changed.paymentEvidence?.cardFranchiseCode).toBeNull();
    }
    expect(reads).toBe(1); expect(formReads).toBe(1); expect(franchiseReads).toBe(card ? 1 : 0);
  });
}

for (const multipleForms of [false, true]) test(`recibo evita la combinación ambigua empezando por ${multipleForms ? "varias formas" : "varias facturas"} sin borrar valores`, async ({ page, baseURL }, info) => {
  const scenario = financialVoucherScenario();
  const first = paymentCatalogFixture().forms[0];
  const second = { ...first, paymentMethodId: "10000000-0000-0000-0000-000000000099", name: "Segunda caja", code: "CAJA-2" };
  const otherInvoice = "99999999-9999-9999-9999-999999999998";
  const original = scenario.draft.lines[0];
  const invoiceLine = { ...original, value: { ...original.value, debit: 0, credit: multipleForms ? 100 : 50,
    financialGroupId: scenario.documentId, existingPosition: { subledgerKind: "Receivable" as const, subledgerId: scenario.positionId } } };
  const moneyLine = (form: typeof first, amount: number) => ({ ...scenario.draft.lines[1], value: {
    ...scenario.draft.lines[1].value, lineId: form.paymentMethodId, accountId: form.accountId,
    financialGroupId: scenario.documentId, debit: amount, credit: 0, paymentEvidence: {
      paymentMethodId: form.paymentMethodId, paymentMethodVersion: 1, paymentMethodTypeCode: "Cash",
      paymentMethodCode: form.code, paymentMethodName: form.name } } });
  scenario.draft.voucherTypeCode = "CashReceipt";
  scenario.draft.lines = [invoiceLine, ...(multipleForms ? [] : [{ ...invoiceLine, value: { ...invoiceLine.value,
    lineId: otherInvoice, reference: "FACT-2", existingPosition: { subledgerKind: "Receivable" as const, subledgerId: otherInvoice } } }]),
    moneyLine(first, multipleForms ? 60 : 100), ...(multipleForms ? [moneyLine(second, 40)] : [])];
  let reads = 0, positions = 0, catalogs = 0;
  await installFinancialVoucherContext(page, baseURL!, scenario);
  await page.route("**/api/**", async route => {
    const path = new URL(route.request().url()).pathname;
    if (path.endsWith(`/manual/drafts/${scenario.documentId}`)) { reads++; await route.fulfill({ json: scenario.draft }); return; }
    if (path.endsWith("/payment-methods/")) { catalogs++; await route.fulfill({ json: { items: [first, second], page: 1, pageSize: 10, totalCount: 2 } }); return; }
    if (path.endsWith("/accounting/open-positions")) {
      positions++;
      await route.fulfill({ json: { items: [scenario.positionId, otherInvoice].map((id, index) => ({
        subledgerKind: "Receivable", subledgerId: id, partyId: scenario.draft.mainPartyId,
        partyName: "Proveedor de prueba", sourceDocumentId: id, sourceDocumentType: "SalesInvoice",
        documentNumber: index ? "FACT-2" : "FACT-1", occurredAt: "2026-10-01T12:00:00Z", dueDate: "2026-10-30T12:00:00Z",
        originalAmount: 100, outstandingAmount: 100, availableAmount: 100, currencyCode: "COP",
        accountId: original.value.accountId, accountCode: "130505", accountName: "Clientes", openingDebit: 100, openingCredit: 0,
        openingLinkIssue: null, accountIsActive: true, pendingPaymentAmount: 0, pendingAdjustmentAmount: 0,
      })), page: 1, pageSize: 10, totalCount: 2, totalOutstandingAmount: 200 } }); return;
    }
    await route.fallback();
  });
  await page.goto(`/dashboard/cash-receipts?document=${scenario.documentId}`);
  const panel = page.getByRole("region", { name: "Formas de pago del comprobante", exact: true });
  const openAdditional = panel.getByRole("button", { name: "Agregar forma de pago", exact: true });
  const add = panel.getByRole("group", { name: "Agregar forma de pago", exact: true });
  await expect(page.getByRole("row", { name: /^Partida \d+$/ })).toHaveCount(3);
  if (!multipleForms) {
    await expect(openAdditional).toBeDisabled();
    await expect(panel.getByText("Este recibo aplica a varias facturas y admite una sola forma de pago. Puedes cambiar o quitar la existente.")).toBeVisible();
    await expect(panel.getByLabel("Valor recibido por la forma 1", { exact: true })).toHaveValue("100");
    await expect(page.getByRole("button", { name: "Guardar borrador", exact: true })).toBeDisabled();
    await page.getByRole("button", { name: "Eliminar partida 2", exact: true }).click();
    await expect(openAdditional).toBeEnabled();
  }
  await page.getByRole("button", { name: "Ver documentos", exact: true }).click();
  await expect(page.getByRole("row", { name: "Documento FACT-2", exact: true })).toBeVisible();
  if (!multipleForms) {
    for (const width of [390, 768, 1366]) {
      await page.setViewportSize({ width, height: 900 });
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
      await page.screenshot({ path: info.outputPath(`recibo-${width}.png`), fullPage: true });
    }
  }
  const nextInvoice = page.getByRole("row", { name: "Documento FACT-2", exact: true });
  if (multipleForms) {
    await expect(nextInvoice.getByRole("button", { name: "Agregar a partidas", exact: true })).toBeDisabled();
    await expect(nextInvoice).toContainText("Retira las formas adicionales");
    await expect(panel.getByLabel("Valor recibido por la forma 1", { exact: true })).toHaveValue("60");
    await expect(panel.getByLabel("Valor recibido por la forma 2", { exact: true })).toHaveValue("40");
    await panel.getByRole("button", { name: "Quitar forma de pago 2", exact: true }).click();
    await expect(nextInvoice.getByLabel("Abono a FACT-2")).toHaveValue("");
    await nextInvoice.getByRole("button", { name: "Usar saldo disponible de FACT-2" }).click();
    await expect(nextInvoice.getByLabel("Abono a FACT-2")).toHaveValue("100");
    await expect(nextInvoice.getByRole("button", { name: "Agregar a partidas", exact: true })).toBeEnabled();
    await nextInvoice.getByRole("button", { name: "Agregar a partidas", exact: true }).click();
    await expect(nextInvoice.getByRole("button", {name:"Actualizar abono"})).toBeVisible();
    await expect(nextInvoice.getByText(/En este comprobante/)).toHaveCount(0);
    await nextInvoice.getByLabel("Abono a FACT-2").fill("1");
    await expect(nextInvoice.getByText(/En este comprobante/)).toBeVisible();
    await expect(openAdditional).toBeDisabled();
    await expect(panel.getByLabel("Valor recibido por la forma 1", { exact: true })).toHaveValue("60");
  } else {
    await openAdditional.click();
    await add.getByRole("combobox", { name: "Seleccionar forma de pago", exact: true }).click();
    await page.getByRole("option", { name: /Segunda caja/ }).click();
    await panel.getByLabel("Valor recibido por la forma 2", { exact: true }).fill("25");
    await expect(nextInvoice.getByRole("button", { name: "Agregar a partidas", exact: true })).toBeDisabled();
    await expect(panel.getByLabel("Valor recibido por la forma 1", { exact: true })).toHaveValue("100");
  }
  expect(reads).toBe(1); expect(positions).toBe(1); expect(catalogs).toBe(multipleForms ? 0 : 1);
});

for (const order of ["pago primero", "factura primero", "manual"] as const) {
  test('reutiliza las partidas con tercero heredado, ' + order, async ({ page, baseURL }, testInfo) => {
    const scenario = financialVoucherScenario();
    const { draft } = scenario;
    draft.voucherTypeCode = order === "manual" ? "Accounting" : "CashReceipt";
    draft.lines = draft.lines.map((item, index) => ({
      ...item, accountCode: null, accountName: null,
      value: { lineId: item.value.lineId, financialGroupId: draft.documentId, partyId: draft.mainPartyId!,
        accountId: null, costCenterId: null, debit: 0, credit: 0, reference: null,
        description: order === "manual" && index === 0 ? "Conservar captura" : "" },
    }));
    const originalCenter = "cccccccc-cccc-4ccc-8ccc-000000000002";
    if (order === "manual") draft.lines[0].value.partyId = null;
    const method = paymentCatalogFixture().forms[0];
    await installFinancialVoucherContext(page, baseURL!, scenario);
    await page.route("**/api/**", async route => {
      const path = new URL(route.request().url()).pathname;
      if (path.endsWith("/manual/drafts/" + draft.documentId)) return route.fulfill({ json: draft });
      if (path.endsWith("/accounting/cost-centers")) return route.fulfill({json: {page:1,pageSize:2,totalCount:2,totalPages:1,items:[
        {tenantId:scenario.tenantId,costCenterId:scenario.businessId,code:"01",name:"Otra sede",isActive:true},
        {tenantId:scenario.tenantId,costCenterId:originalCenter,code:"02",name:"Transporte",isActive:true},
      ]}});
      if (path.endsWith("/payment-methods/")) return route.fulfill({ json: { items: [method], page: 1, pageSize: 10, totalCount: 1 } });
      if (path.endsWith("/accounting/open-positions")) {
        const position = {
        subledgerKind:"Receivable", subledgerId:scenario.positionId, partyId:draft.mainPartyId,
        partyName:draft.mainPartyName, sourceDocumentId:scenario.positionId, sourceDocumentType:"MigratedReceivable",
        costCenterId:originalCenter, observation:"Entrega en la mañana", documentNumber:"VTA00-42832", fiscalNumber:"FE-102", occurredAt:"2026-10-01T12:00:00Z",
        originalAmount:100, outstandingAmount:100, availableAmount:80, currencyCode:"COP",
        accountId:"44444444-4444-4444-4444-444444444444", accountCode:"130505", accountName:"Clientes", openingDebit:100, openingCredit:0,
        openingLinkIssue:null, accountIsActive:true, pendingPaymentAmount:20, pendingAdjustmentAmount:0
        };
        return route.fulfill({ json: { items: [position, {
          ...position, subledgerId: scenario.businessId, documentNumber: "VTA00-42833", fiscalNumber: "FE-103", observation: "  ",
        }], page: 1, pageSize: 10, totalCount: 2, totalOutstandingAmount: 200 } });
      }
      await route.fallback();
    });
    await page.goto("/dashboard/" + (order === "manual" ? "financial-traceability" : "cash-receipts") + "?document=" + draft.documentId);
    await expect(page.getByRole("combobox", { name: "Centro de costo de la partida 1" })).toBeVisible();
    await expect(page.getByLabel(order === "manual" ? "Fecha contable" : "Fecha de pago", { exact: true })).toBeVisible();
    await expect(page.getByRole("button", { name: "Actualizar estado", exact: true })).toHaveCount(0);
    await expect(page.getByRole("combobox", { name: "Centro de costo del comprobante" })).toHaveCount(0);
    async function pay() {
      const panel = page.getByRole("region", {name:"Formas de pago del comprobante"});
      await panel.getByRole("button", {name:"Agregar forma de pago", exact:true}).click();
      await panel.getByRole("combobox", {name:"Seleccionar forma de pago", exact:true}).click();
      await page.getByRole("option").filter({hasText:method.name}).click();
    }
    if (order === "pago primero") await pay();
    await page.getByRole("button", {name:"Ver documentos",exact:true}).click();
    const row = page.getByRole("row",{name:"Documento FE-102",exact:true});
    await expect(row).toContainText("VTA00-42832");
    await expect(row.getByTitle("Entrega en la mañana")).toBeVisible();
    const noNote = page.getByRole("row", {name:"Documento FE-103", exact:true});
    await expect(noNote).toContainText("VTA00-42833");
    await expect(noNote.locator("p[title]")).toHaveCount(0);
    await row.scrollIntoViewIfNeeded();
    await page.screenshot({ path: testInfo.outputPath("ver-documentos.png") });
    await expect(row).not.toContainText("MigratedReceivable");
    const amount = row.getByLabel("Abono a FE-102");
    await expect(amount).toHaveValue("");
    await expect(amount).toHaveAttribute("placeholder","0");
    await row.getByRole("button",{name:"Usar saldo disponible de FE-102"}).click();
    await expect(amount).toHaveValue("80");
    await amount.fill("50");
    await row.getByRole("button",{name:"Agregar a partidas"}).click();
    if (order === "factura primero") await pay();
    await expect(page.getByRole("row",{name:/^Partida \d+$/})).toHaveCount(2);
    const linked = page.getByRole("row",{name: order === "factura primero" ? "Partida 1" : "Partida 2",exact:true});
    await expect(linked).toContainText("130505");
    await expect(linked.getByRole("combobox",{name:/Centro de costo de la partida/})).toContainText("02 · Transporte");
    await expect(linked.getByRole("button",{name:/Copiar centro/})).toHaveCount(0);
    const other = page.getByRole("row",{name:order === "factura primero" ? "Partida 2" : "Partida 1",exact:true});
    await other.getByRole("button",{name:/Copiar centro de costo de los documentos/}).click();
    await expect(other.getByRole("combobox",{name:/Centro de costo de la partida/})).toContainText("02 · Transporte");
    if (order === "manual") {
      await other.getByRole("button",{name:/Copiar tercero principal a la partida/}).click();
      await expect(other.getByRole("combobox",{name:"Seleccionar tercero",exact:true})).toContainText("Proveedor de prueba");
      await expect(other.getByLabel("Descripción de la partida",{exact:true})).toHaveValue("Conservar captura");
      await expect(other.getByRole("button",{name:/Copiar descripción/})).toHaveCount(0);
      await other.getByLabel("Descripción de la partida",{exact:true}).fill("");
      await other.getByRole("button",{name:/Copiar descripción a la partida/}).click();
      await expect(other.getByLabel("Descripción de la partida",{exact:true})).toHaveValue(draft.description);
      await other.getByRole("button",{name:/Cuadrar .* en débito/}).click();
      await expect(other.getByLabel("Débito de la partida",{exact:true})).toHaveValue("50");
    }
    await expect(linked.getByRole("button",{name:/(?:Detalles|Datos) de la partida/})).toHaveCount(0);
    if (order === "manual") {
      await expect(page.getByRole("button", {name:"Agregar forma de pago", exact:true})).toHaveCount(0);
    } else {
      await expect(page.getByRole("button", {name:/(?:Detalles|Datos) de la partida/})).toHaveCount(0);
    }
  });
}
