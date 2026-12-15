import { expect, test } from "@playwright/test";

test.use({ timezoneId: "Asia/Tokyo" });

for (const scenario of ["closed", "delivery-credit", "paid-mixed", "keep-original", "keep-recorded-transfer", "replace", "driver", "paid-from-invoices", "driver-paid-from-invoices"] as const) {
const corrected = scenario.endsWith("paid-from-invoices");
const driver = scenario.startsWith("driver");
const declared = scenario === "closed";
const keepsOriginal = scenario === "keep-original" || scenario === "paid-mixed";
const keepsRecorded = scenario === "keep-recorded-transfer";
const replacesRecorded = scenario === "replace";
const changesToTransfer = scenario === "delivery-credit" || replacesRecorded || driver;
const issuedOnCredit = scenario !== "paid-mixed";
const originalForm = replacesRecorded ? "Efectivo registrado" : keepsRecorded ? "Transferencia registrada" : issuedOnCredit ? "Cartera domicilio" : "Efectivo local, Tarjeta débito local";
test(corrected ? `${driver?"Mis despachos":"Despachos"} actualiza el medio corregido en Facturas y evita un segundo cobro` :
  driver ? "Mi despacho entrega, devuelve y cierra antes de liquidar en caja" :
  replacesRecorded ? "despacho corrige el recaudo de cartera antes de cerrar y liquidar en caja" :
  declared ? "despacho cerrado conserva los gastos pendientes y bloquea entregas y liquidación" :
  keepsOriginal ? `despacho conserva el pago original al registrar la devolución (${scenario})` :
  keepsRecorded ? "despacho conserva el medio capturado al ajustar el neto de una devolución" :
  `despacho registra la devolución y cambia el medio original ${originalForm}`, async ({ page, baseURL }, info) => {
  test.setTimeout(120_000);
  const tenantId = "11111111-1111-1111-1111-111111111111";
  const businessId = "22222222-2222-2222-2222-222222222222";
  const user = { userId: "33333333-3333-3333-3333-333333333333", tenantId, username: "dispatch-review",
    roles: [], permissions: ["dispatches.read", "dispatches.read-all", "dispatches.settle", "sales.payments.correct", "dispatches.view-prices","work-sessions.differences.read"] };
  const actor = driver ? {...user, userId:"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",username:"driver",permissions:["dispatches.read","dispatches.delivery.execute"]} : user;
  const summary = { dispatchId: "dispatch-review", dispatchNumber: "DSP-REVIEW", driverName: "Transportador",
    scheduledDate: "2026-11-17", status: declared || replacesRecorded ? "PendingSettlement" : "InDelivery", documentCount: 1, lineCount: 1, hasClosure: declared };
  const row = { dispatchSourceDocumentId: "source-1", sourceDocumentId: "sale-1", documentType: "SalesReceipt",
    documentNumber: "CVI-100", customerName: "Cliente", sellerName: "Vendedor", documentTotal: 100000,
    status: declared ? "PartiallyDelivered" : keepsOriginal || driver ? "Pending" : "Delivered", hasRecordedPayment: keepsRecorded || replacesRecorded,
    creditAmount: issuedOnCredit ? 100000 : 0,
    paymentForms: [originalForm], returnTotal: declared ? 20000 : 0 };
  const returned = { returnLineId: "return-1", originalLineNumber: 1, productId: "product-1", productCode: "PRD-001",
    description: "Aceite de coco", quantity: 1, inventoryDisposition: "Sellable",
    reasonCode: "CUSTOMER_RETURN", reasonDescription: "Devolución del cliente" };
  const form = { paymentMethodId: "55555555-5555-5555-5555-555555555555",
    name: changesToTransfer ? "Transferencia de reparto" : "Efectivo de reparto",
    code: changesToTransfer ? "TRANSFER-QA" : "CASH-QA", methodCode: changesToTransfer ? "Transfer" : "Cash",
    version: 1, accountCode: changesToTransfer ? "11100501" : "11050501", accountName: changesToTransfer ? "Banco" : "Caja",
    bankAccountId: changesToTransfer ? "bank-id" : null };
  const recorded = { applicationType: "CreditAdvance", paymentId: "payment-existing", amount: 100000,
    paymentMethod: replacesRecorded ? "Cash" : "Transfer", formName: originalForm, reference: replacesRecorded ? null : "TRANSFERENCIA", evidenceUrl: null,
    paymentMethodId: "77777777-7777-7777-7777-777777777777", paymentMethodVersion: 1 };
  const document = { ...row, deliveryStatus: row.status, creditAmount: issuedOnCredit ? 100000 : 0,
    creditCollectibleAmount: issuedOnCredit && !corrected ? 100000 : 0, uncollectedPaymentAmount: issuedOnCredit ? 0 : 100000,
    creditPaidOutsideDispatch: corrected, issuedPaymentForms: corrected ? ["Transferencia confirmada"] : [originalForm],
    cashSessionPaymentForms: corrected ? ["Transferencia confirmada"] : [],
    returns: declared ? [returned] : [], collectionMode: "Session",
    lines: [{ ...returned, quantity: 5, lineTotal: 100000, unitPrice: 20000 }],
    payments: [...(issuedOnCredit && scenario!=="delivery-credit" && scenario!=="driver" ? [{ applicationType: "CreditDocument", amount: 0, evidenceUrl: "https://media.auraly.test/signed.png" }] : []),
      ...(keepsRecorded || replacesRecorded ? [recorded] : []),
      ...(corrected ? [{...recorded,paymentMethod:"Cash",formName:"Efectivo provisional"}] : [])] };
  const settlement = { status: "PendingReview", expectedCash: 0, grossCash: 0, approvedCashExpenses: 0, returnTotal: 20000,
    remainingCreditTotal: 80000, balanceDifference: 0, dispatchTotal: 100000, difference: 0, depositTotal: 0 };
  const expense = { expenseId:"expense-1",category:"Peajes",amount:1250,approvalStatus:"Pending" };
  let expenseReads=0, deliveryReads=0, notDeliveredReads=0;
  let releaseDetail!: () => void;
  const detailGate = new Promise<void>(resolve => {releaseDetail=resolve;});
  let captureWasSaved = false, closures = 0, settlements = 0;
  let captured: {documents: {payments: {paymentId?:string}[]}[]} | undefined;
  const review = {...settlement,remainingCreditTotal:0,creditAdvanceTotal:80000,depositTotal:80000,
    declaredCash:0,declaredCard:0,declaredTransfer:80000,cardTotal:0,transporterClosedAt:"2026-11-17T15:00:00Z"};
  await page.context().addCookies([{ name: "auth_token", value: "e2e", url: baseURL!, httpOnly: true }]);
  await page.addInitScript(({ tenantId, businessId, user, actor }) => {
    localStorage.setItem("selected_tenant_id", tenantId);
    localStorage.setItem("selected_business_id", businessId);
    localStorage.setItem("auth-state", JSON.stringify({ state: { isAuthenticated: true, user:location.pathname.endsWith("/deliveries")?actor:user }, version: 0 }));
  }, { tenantId, businessId, user, actor });
  await page.route("**/api/**", async route => {
    const url = new URL(route.request().url());
    const path = url.pathname.replace(/\/$/, "");
    let body: unknown = [];
    const currentUser = page.url().endsWith("/deliveries") ? actor : user;
    if (path.endsWith("/auth/me")) body = currentUser;
    else if (path.endsWith("/execution-context/tenants")) body = [{ tenantId, name: "Prueba" }];
    else if (path.endsWith("/execution-context/businesses")) body = [{ tenantId, businessId, name: "Sede", timeZone: "America/Bogota" }];
    else if (path.endsWith("/execution-context/access")) body = { tenantId, businessId, roles: [], permissions: currentUser.permissions };
    else if (path.endsWith("/dispatches")) body = { items: [summary], page: 1, pageSize: 25, totalCount: 1, totalPages: 1 };
    else if (path.endsWith("/dispatches/dispatch-review")) body = { ...summary, summary, lines: [], shortages: [], documents: [row],
      expenseTotal:declared?expense.amount:0,pendingExpenseCount:declared?1:0 };
    else if (path.endsWith("/reference-options/payment-method")) body = [
      { code: "Cash", label: "Efectivo" }, { code: "Transfer", label: "Transferencia" },
      { code: "DebitCard", label: "Tarjeta débito" }, { code: "CreditCard", label: "Tarjeta crédito" },
    ];
    else if (path.endsWith("/payment-methods")) {
      expect(url.searchParams.get("methodCode")).toBe(form.methodCode);
      expect(url.searchParams.get("usage")).toBe("Receipts");
      body = { items: [form], page: 1, pageSize: 10, totalCount: 1, totalPages: 1 };
    }
    else if (path.endsWith("/delivery-reasons") && url.searchParams.get("type") === "NotDelivered") {
      notDeliveredReads++;
      body = [{ dispatchReasonId: "absent", reasonType: "NotDelivered", code: "ABSENT", name: "Cliente ausente" }];
    }
    else if (path.endsWith("/delivery-reasons") && url.searchParams.get("type") === "DeliveryReturn")
      body = [{ dispatchReasonId: "return", reasonType: "DeliveryReturn", code: returned.reasonCode, name: returned.reasonDescription }];
    else if (path.endsWith("/execution")) {
      if(closures){
        expect(url.searchParams.get("review")).toBe("true");
        body={...captured,settlement:review,isAssignedDriver:false};
      }else if(url.searchParams.has("sourceId")){
        deliveryReads++;
        if (corrected) await detailGate;
        expect(url.searchParams.get("review")==="true").toBe(!driver);
        expect(url.searchParams.get("sourceId")).toBe(row.dispatchSourceDocumentId);
        body = { ...summary, documents: [document], expenses: [], settlement: null, closureStatus:declared?settlement.status:null, isAssignedDriver:driver };
      }else if(driver){
        const initial=corrected?{...document,creditPaidOutsideDispatch:false,issuedPaymentForms:[originalForm],cashSessionPaymentForms:[],creditCollectibleAmount:100000}:document;
        body={...summary,documents:[initial],expenses:[],settlement:null,isAssignedDriver:true};
      }else{
        expenseReads++;
        body = { ...summary, documents:[document], expenses:[expense], settlement };
      }
    }
    else if (path.endsWith("/close-route")) {
      closures++;
      expect(route.request().postDataJSON()).toMatchObject({declaredCash:0,declaredCard:0,declaredTransfer:80000});
      body={...captured,settlement:review};
    }
    else if(path.endsWith("/closures/inbox")){
      expect(closures).toBe(1);
      body={items:[{closureId:"closure",type:"Dispatch",dispatchClosure:{...summary,...review,businessId,
        businessName:"Sede",openedAt:"2026-11-17T12:00:00Z",closedAt:review.transporterClosedAt}}],
        page:1,pageSize:50,totalItems:1};
    }
    else if(path.endsWith("/payments/payment-1/verification")){
      const payment=captured!.documents[0].payments.find(item=>item.paymentId==="payment-1");
      expect(route.request().postDataJSON().isVerified).toBe(true);
      body={dispatchId:summary.dispatchId,dispatchSourceDocumentId:row.dispatchSourceDocumentId,
        payment:{...payment,verifiedAt:"2026-11-17T15:10:00Z"},grossCash:0,expectedCash:0,cashDifference:0,transferTotal:80000,cardTotal:0};
    }
    else if(path.endsWith("/settle")){
      expect(route.request().postDataJSON().cashReceived).toBe(0);
      settlements++;
      body={...captured,status:"SettlementProcessing",settlement:{...review,status:"Processing"}};
    }
    else if (path.endsWith("/delivery-results")) {
      expect(url.searchParams.get("review")).toBe(driver?null:"true");
      expect(url.searchParams.get("delivery")).toBe(driver?null:"true");
      const request = route.request().postDataJSON();
      expect(request.replacePayment).toBe(!driver&&!keepsOriginal&&!keepsRecorded);
      expect(request.deliveryStatus).toBe("PartiallyDelivered");
      expect(request.returns).toEqual([expect.objectContaining({ originalLineNumber: 1, quantity: 1 })]);
      expect(request.payments).toContainEqual(expect.objectContaining(keepsOriginal ? {
        applicationType: "KeepCurrent", paymentMethod: null, amount: 0,
      } : {
        applicationType: issuedOnCredit ? "CreditAdvance" : "InvoicePayment",
        paymentMethod: keepsRecorded ? recorded.paymentMethod : form.methodCode,
        paymentMethodId: keepsRecorded ? recorded.paymentMethodId : form.paymentMethodId, amount: 80000,
      }));
      if (keepsOriginal) expect(request.payments.filter((payment: { amount: number }) => payment.amount > 0)).toHaveLength(0);
      if (changesToTransfer) expect(request.payments).toContainEqual(expect.objectContaining({reference:"TRF-DESPACHO"}));
      if (scenario==="delivery-credit"||scenario==="driver") expect(request.payments).toHaveLength(1);
      if (keepsRecorded) expect(request.payments.filter((payment: { amount: number }) => payment.amount > 0)).toEqual([
        expect.objectContaining({ amount: 80000, reference: recorded.reference, paymentMethodVersion: recorded.paymentMethodVersion }),
      ]);
      captureWasSaved = true;
      const saved = { ...summary, status:"PendingSettlement",isAssignedDriver:driver, expenses: [], settlement: null,
        documents: [{ ...document, returnTotal: 20000, returns: [returned], deliveryStatus: "PartiallyDelivered", payments: [...document.payments.filter(payment=>payment.applicationType!=="CreditAdvance"), {
          ...request.payments[0], paymentId: "payment-1", formName: keepsOriginal || keepsRecorded ? originalForm : form.name,
        }] }] };
      captured = saved;
      body = saved;
    }
    await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
  });
  await page.goto(driver?"/dashboard/deliveries":"/dashboard/dispatches");
  const workspace = page.getByRole("dialog", { name: summary.dispatchNumber, exact: true });
  const documentRow = workspace.getByRole("row").filter({ hasText: row.documentNumber });
  if(driver){
    await page.getByRole("button",{name:/DSP-REVIEW/}).click();
    await page.getByRole("button",{name:"Entregar",exact:true}).click();
  }else{
    await page.getByRole("cell", { name: summary.dispatchNumber, exact: true }).click();
    await expect(workspace.getByText(originalForm, { exact: true })).toBeVisible();
    await expect(workspace.getByRole("tab")).toHaveCount(0);
    expect(expenseReads).toBe(0);
    if(scenario==="closed"){
      const expenses=workspace.getByRole("button",{name:/^Gastos/});
      await expect(expenses).toHaveAttribute("aria-expanded","false");
      await expect(expenses).toContainText(/1.250/);
      await expenses.click();
      await expect(workspace.getByText("Pendiente",{exact:true})).toBeVisible();
      await expect(workspace.getByRole("button",{name:/Aprobar|Rechazar|Registrar gasto|liquidar|Registrar cierre|Editar entrega|Verificado|No encontrado|Corregir/i})).toHaveCount(0);
      expect(expenseReads).toBe(1);
      return;
    }
    await expect(documentRow.getByText(/\$\s*100\.000/)).toBeVisible();
    const action=workspace.getByRole("button",{name:/^(Registrar|Editar) entrega de CVI-100$/});
    await expect(action).toHaveCount(1);
    await expect(documentRow.getByRole("cell").last().getByRole("button",{name:/entrega de CVI-100$/})).toBeVisible();
    await expect(documentRow.getByRole("button",{name:/medio de pago|corregir/i})).toHaveCount(0);
    await action.click();
  }
  const dialog = page.getByRole("dialog", { name: "Confirmar entrega", exact: true });
  if (corrected) {
    try {
      await expect(dialog.getByText("Validando saldo…")).toBeVisible();
      await expect(dialog.getByRole("button",{name:"Confirmar entrega",exact:true})).toHaveCount(0);
      await dialog.getByRole("button",{name:"No se entregó",exact:true}).click();
      expect(notDeliveredReads).toBe(0);
    } finally { releaseDetail(); }
    await expect(dialog.getByText("Transferencia confirmada", {exact:true})).toBeVisible();
    await expect(dialog.getByText("Cliente ausente",{exact:true})).toBeVisible();
    expect(notDeliveredReads).toBe(1);
    await dialog.getByRole("button",{name:"Entregado",exact:true}).click();
    await expect(dialog.getByRole("button",{name:/^(Efectivo|Transferencia|Tarjeta débito|Tarjeta crédito)$/})).toHaveCount(0);
    await dialog.getByRole("button",{name:"Cancelar"}).click();
    if(!driver)await expect(documentRow.getByText("Transferencia confirmada")).toBeVisible();
    expect(deliveryReads).toBe(1);
    return;
  }
  await expect(dialog.getByRole("checkbox",{name:/Recaudar saldo de crédito/})).toHaveCount(0);
  await dialog.getByRole("button",{name:"Agregar devolución"}).click();
  const returns = page.getByRole("dialog",{name:"Agregar productos devueltos"});
  await returns.getByRole("spinbutton",{name:"Cantidad devuelta de Aceite de coco"}).fill("1");
  await returns.getByRole("button",{name:"Aplicar devolución"}).click();
  for (const width of [1366, 820, 390]) {
    await page.setViewportSize({ width, height: 844 });
    expect(await dialog.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
    await dialog.screenshot({ path: info.outputPath(`completar-recaudo-${width}.png`) });
  }
  const methods = ["Efectivo", "Transferencia", "Tarjeta débito", "Tarjeta crédito"];
  if (!issuedOnCredit) {
    for (const label of methods) await expect(dialog.getByRole("button", { name: label, exact: true })).toHaveCount(0);
    await expect(dialog.getByRole("button",{name:"Mantener forma de pago actual"})).toHaveCount(0);
  }
  if (!keepsOriginal && !keepsRecorded) {
    for (const label of methods) await expect(dialog.getByRole("button", { name: label, exact: true })).toBeVisible();
    await dialog.getByRole("button", { name: changesToTransfer ? "Transferencia" : "Efectivo", exact: true }).click();
    if (changesToTransfer) {
      const transfer = page.getByRole("dialog", { name: "Datos de la transferencia", exact: true });
      await expect(transfer.getByRole("combobox", { name: "Forma de pago de la entrega" })).toContainText(form.name);
      await transfer.getByRole("textbox", { name: "Referencia", exact: true }).fill("TRF-DESPACHO");
      await transfer.getByRole("button", { name: "Guardar transferencia", exact: true }).click();
      await expect(dialog.getByText("Factura firmada por el cliente",{exact:true})).toHaveCount(0);
    }
    await expect(dialog.getByText("A recibir",{exact:true}).locator("..")).toContainText(/80\.000/);
  }
  await dialog.getByRole("button", { name: "Confirmar entrega", exact: true }).click();
  await expect(dialog).toHaveCount(0);
  expect(captureWasSaved).toBe(true);
  if(!driver){
    await expect(workspace.getByText(keepsOriginal || keepsRecorded ? originalForm : form.name, { exact: true })).toBeVisible();
    await expect(documentRow.getByText(/Devolución.*20\.000/)).toBeVisible();
    await expect(documentRow.getByText(/Neto.*80\.000/)).toBeVisible();
  }
  if (replacesRecorded || driver) {
    await page.getByRole("button",{name:driver?"Cerrar despacho":"Registrar cierre",exact:true}).click();
    const closure=page.getByRole("dialog",{name:"Cerrar despacho",exact:true});
    await closure.getByLabel("Efectivo contado").fill("0");
    await closure.getByLabel("Total de tarjetas").fill("0");
    await closure.getByLabel("Total de transferencias").fill("80000");
    await closure.getByRole("button",{name:"Confirmar cierre"}).click();
    await expect(closure).toHaveCount(0);
    if(driver) await expect(page.getByRole("region",{name:"Declaración guardada"})).toBeVisible();
    else await expect(workspace.getByText(/La liquidación se realiza en Cierres de caja/)).toBeVisible();
    await expect(workspace.getByRole("button",{name:/liquidar|Registrar cierre|Editar entrega/i})).toHaveCount(0);
    await expect(page.getByRole("dialog",{name:"Recepción y liquidación del despacho"})).toHaveCount(0);
    expect(closures).toBe(1);
    expect(settlements).toBe(0);
    await page.goto("/dashboard/cash-differences");
    await page.getByRole("row").filter({hasText:summary.dispatchNumber}).getByRole("button",{name:"Conciliar"}).click();
    const modal=page.getByRole("dialog",{name:"Recepción y liquidación del despacho"});
    const settle=modal.getByRole("button",{name:"Aceptar liquidación"});
    await expect(settle).toBeDisabled();
    await expect(modal.locator("summary").filter({hasText:/Devoluciones/})).toContainText(/20\.000/);
    await modal.getByRole("button",{name:/Verificado CVI-100/}).click();
    await expect(settle).toBeEnabled();
    await settle.click();
    await expect(settle).toHaveCount(0);
    expect(settlements).toBe(1);
  }
});
}

for (const viewport of [{width:1366,height:768},{width:820,height:1180},{width:390,height:844}]) {
test(`despacho ${viewport.width}: carga transportadores y documentos por sede y fechas, con varias bodegas y sin consultas ocultas`, async ({ page, baseURL }, testInfo) => {
  await page.setViewportSize(viewport);
  test.setTimeout(120_000);
  await page.clock.setFixedTime(new Date("2026-11-17T01:30:00Z"));
  const tenantId = "11111111-1111-1111-1111-111111111111", businessId = "22222222-2222-2222-2222-222222222222";
  const user = { userId: "33333333-3333-3333-3333-333333333333", tenantId, tenantKey: "AURALY", username: "dispatch-test",
    firstName: "Prueba", lastName: "Despachos", roles: [], permissions: ["dispatches.read", "dispatches.read-all", "dispatches.create", "dispatches.attach-documents",  "dispatches.release", "dispatches.settle", "sales.reprint", "dispatches.view-prices"] };
  await page.context().addCookies([{ name: "auth_token", value: "e2e", url: baseURL!, httpOnly: true }]);
  await page.addInitScript(({ tenantId, businessId, user }) => {
    localStorage.setItem("selected_tenant_id", tenantId); localStorage.setItem("selected_business_id", businessId);
    localStorage.setItem("auth-state", JSON.stringify({ state: { isAuthenticated: true, user }, version: 0 }));
  }, { tenantId, businessId, user });
  const candidateQueries: URLSearchParams[] = [], selectionQueries: URLSearchParams[] = [], driverQueries: URLSearchParams[] = [], routeQueries: URLSearchParams[] = [];
  let optionsReads = 0, listReads = 0, createBody: Record<string, unknown> | null = null;
  const documents = Array.from({length:12},(_,index) => ({ documentId: `source-${index}`, documentType: index === 1 ? "SalesInvoice" : "SalesReceipt",
    documentNumber: index === 1 ? "FV-200" : `CV-${100+index}`, issuedAt: "2026-11-16T15:00:00Z", warehouseId: `warehouse-${index}`,
    warehouseName: `Bodega ${index + 1}`, customerName: "Cliente del despacho", sellerName: index===11?"Vendedor segundo lote":"Vendedor",
    lineCount: 1, documentTotal: index===11?2500.75:1000 }));
  let detailReads=0,dispatchStatus="Prepared";
  let finishCreate!: () => void, finishDetail!: () => void;
  const createGate=new Promise<void>(resolve=>{finishCreate=resolve;});
  const detailGate=new Promise<void>(resolve=>{finishDetail=resolve;});
  const printLoads: string[][] = [], printRenders: string[][] = [], printAudits: string[][] = [];
  const closurePrints: unknown[] = [];
  const lines=[20.5,30,0.3].map((amount,index)=>({dispatchLineId:`line-${index}`,dispatchSourceDocumentId:`source-${index%2}`,
    sourceLineNumber:index===2?2:1,productId:`product-${index}`,productCode:`PRD-${index+1}`,description:`Producto ${index+1}`,
    assignedQuantity:amount,verifiedQuantity:index===2?0.1:0,shortageQuantity:0,status:index===2?"PartiallyVerified":"Pending",rowVersion:"AAAAAAAAAAA="}));
  const summary=()=>({dispatchId:"dispatch-created",dispatchNumber:"DSP-TEST",status:dispatchStatus,rowVersion:"AAAAAAAAAAA=",
    documentCount:2,lineCount:3,expectedQuantity:50.8,verifiedQuantity:lines.reduce((sum,line)=>sum+line.verifiedQuantity,0),shortageQuantity:0,
    pendingLineCount:lines.filter(line=>line.verifiedQuantity<line.assignedQuantity).length,hasClosure:dispatchStatus==="Closed"});
  await page.route("**/api/**", async route => {
    const url = new URL(route.request().url()), path = url.pathname;
    let body: unknown = [];
    if (path.endsWith("/auth/me")) body = user;
    else if (path.endsWith("/execution-context/tenants")) body = [{ tenantId, name: "Prueba" }];
    else if (path.endsWith("/execution-context/businesses")) body = [{ tenantId, businessId, name: "Sede seleccionada", timeZone: "America/Bogota" }];
    else if (path.endsWith("/execution-context/access")) body = { tenantId, businessId, roles: [], permissions: user.permissions };
    else if (path.endsWith("/tenants/branding/print")) body = {
      tenantId, displayName:"Prueba", legalName:"Prueba Despacho", logoUrl:"https://media.auraly.test/brand.png"
    };
    else if (path.endsWith("/sales/dispatches/dispatch-created/receipts")) {
      const ids = url.searchParams.has("documentId") ? [url.searchParams.get("documentId")!] : ["source-0","source-1"];
      printLoads.push(ids);
      body = ids.map(documentId => ({documentId, documentType:"SalesReceipt", templateVersion:1}));
    } else if(path.endsWith("/sales/receipts/render")) {
      const receipts = route.request().postDataJSON().receipts as Array<{documentId:string; companyLogoSource:string}>;
      expect(receipts.every(receipt => receipt.companyLogoSource === "https://media.auraly.test/brand.png")).toBe(true);
      printRenders.push(receipts.map(receipt => receipt.documentId));
      body = {html:"<!doctype html><html><body>Impresión de prueba</body></html>"};
    } else if(path.endsWith("/sales/dispatches/dispatch-created/reprint-audit")) {
      printAudits.push(route.request().postDataJSON().documentIds);
    }
    else if (path.endsWith("/dispatches/options")) {
      optionsReads++;
      routeQueries.push(url.searchParams);
      body = { items: [{routeId:"route-1",name:"Ruta Centro",code:"CENTRO",sellerName:"Vendedor"}],page:1,pageSize:10,totalCount:1,totalPages:1 };
    }
    else if (path.endsWith("/parties/role-options")) {
      const role = url.searchParams.get("role");
      if(role==="Carrier")driverQueries.push(url.searchParams);
      const option=role==="Seller" ? {roleId:"seller-1",displayName:"Vendedor de pruebas"}
        : role==="Customer" ? {roleId:"customer-1",displayName:"Cliente de pruebas"}
        : {roleId:"carrier-party",displayName:"Transportador habilitado"};
      body = { items: [{ ...option, partyId:"party-1",role }], page: 1, pageSize: 10, totalCount: 1, totalPages: 1 };
    } else if (path.endsWith("/dispatches/candidates/selection")) {
      selectionQueries.push(url.searchParams);
      expect(url.searchParams.has("page")).toBe(false);
      body = selectionQueries.length===1 ? [documents[0],documents[1],documents[10]] : documents.slice(10);
    } else if (path.endsWith("/dispatches/candidates")) {
      candidateQueries.push(url.searchParams);
      expect(url.searchParams.get("warehouseId")).toBeNull();
      expect(url.searchParams.get("dateRangeVersion")).toBe("2");
      expect(url.searchParams.get("pageSize")).toBe("10");
      const empty=url.searchParams.get("search")==="Sin coincidencias";
      body = { items: empty ? [] : url.searchParams.get("page") === "2" ? documents.slice(10) : documents.slice(0,10), page: Number(url.searchParams.get("page")), pageSize: 10, totalCount: empty ? 0 : 12, totalPages: empty ? 0 : 2, maximumDocuments:500 };
    } else if (path.endsWith("/dispatches") && route.request().method() === "POST") {
      createBody = route.request().postDataJSON();
      await createGate;
      body = summary();
    } else if (path.endsWith("/dispatches")) {
      listReads++; body = { items: [], page: 1, pageSize: 25, totalCount: 0, totalPages: 0 };
    } else if (path.endsWith("/dispatches/dispatch-created")) {
      detailReads++;
      expect(url.searchParams.get("documentPageSize")).toBe("10");
      expect(url.searchParams.get("includeLines")).toBe("false");
      await detailGate;
      body = { dispatchId: "dispatch-created", businessId, dispatchNumber: "DSP-TEST", scheduledDate: "2026-11-16", driverName: "Transportador habilitado", vehiclePlate:"ABC123", notes:"Entrega en jornada de la tarde",
        status: dispatchStatus, documents: documents.slice(0,2).map(row=>({...row,dispatchSourceDocumentId:row.documentId,sourceDocumentId:row.documentId})),
        lines: [], shortages: [], rowVersion: "AAAAAAAAAAA=",summary:summary(),pagination:{documentPage:1,documentPageSize:10,linePage:1,linePageSize:10,includeLines:false} };
    } else if(path.endsWith("/dispatch-created/closure-receipt")) {
      closurePrints.push(route.request().postDataJSON());
      body={html:"<!doctype html><html><body>Cierre de despacho</body></html>"};
    } else if(path.endsWith("/dispatch-created/release")) {
      dispatchStatus="Released";body=summary();
    }
    await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
  });
  await page.goto("/dashboard/dispatches");
  await expect(page.getByRole("button", { name: "Crear despacho", exact: true })).toBeEnabled();
  expect(optionsReads).toBe(0); expect(candidateQueries).toHaveLength(0); expect(driverQueries).toHaveLength(0);
  await page.getByRole("button", { name: "Crear despacho", exact: true }).click();
  const createDialog = page.getByRole("dialog", { name: "Nuevo despacho de mercancía" });
  const added=createDialog.getByRole("region",{name:"Documentos agregados"});
  await expect(added).toBeVisible();
  const total=createDialog.getByRole("status",{name:"Total del despacho"});
  await expect(total).toContainText(/\$\s*0/);
  const emptyDialogHeight=await createDialog.evaluate(element=>element.clientHeight);
  const emptyGridHeight=await added.evaluate(element=>element.clientHeight);
  expect(emptyGridHeight).toBeGreaterThan(180);
  expect(candidateQueries).toHaveLength(0);
  await createDialog.getByRole("combobox",{name:"Transportador del despacho"}).click();
  await page.getByRole("option",{name:"Transportador habilitado",exact:true}).click();
  expect(driverQueries).toHaveLength(1);
  expect(driverQueries[0].get("role")).toBe("Carrier");
  await createDialog.getByRole("button",{name:"Agregar documentos",exact:true}).click();
  const dialog=page.getByRole("dialog",{name:"Agregar documentos"});
  await expect(dialog.getByText("CV-100",{exact:true}).first()).toBeVisible();
  expect(await dialog.evaluate(element=>element.clientHeight)).toBeLessThan(emptyDialogHeight);
  await expect(dialog.getByRole("button",{name:/Filtros/})).toHaveAttribute("aria-expanded","false");
  await expect(dialog.getByRole("combobox",{name:"Ruta de los clientes"})).toHaveCount(0);
  expect(optionsReads).toBe(0);
  expect(candidateQueries[0].get("from")).toBe("2026-11-16");
  expect(candidateQueries[0].get("to")).toBe("2026-11-16");
  const search = dialog.getByPlaceholder("Buscar factura o cliente");
  const available=dialog.getByRole("region",{name:"Documentos disponibles para despacho"});
  const availableHeight=await available.evaluate(element=>element.clientHeight);
  await search.fill("Sin coincidencias");
  await expect(available.getByText("No hay ventas pendientes de asignar en este rango.")).toBeVisible();
  await expect(search).toBeFocused();
  expect(await search.evaluate(input=>{
    const clip=input.closest(".overflow-y-auto")!.getBoundingClientRect(), field=input.getBoundingClientRect();
    return Math.min(field.top-clip.top,field.left-clip.left,clip.right-field.right);
  })).toBeGreaterThanOrEqual(3);
  const emptyHeight=await available.evaluate(element=>element.clientHeight);
  expect(emptyHeight).toBeGreaterThanOrEqual(viewport.width>=1024?availableHeight-1:280);
  await expect(available.getByText("1-0 de 0")).toHaveCount(0);
  await expect(dialog.getByRole("button",{name:"Agregar seleccionados"})).toBeInViewport();
  await dialog.screenshot({path:testInfo.outputPath("despacho-lista-vacia.png")});
  await search.clear();
  await expect(dialog.getByRole("checkbox",{name:"Seleccionar CV-100"})).toBeEnabled();
  await dialog.getByRole("checkbox",{name:"Seleccionar CV-100"}).check();
  await expect(dialog.getByText("1 seleccionado",{exact:false})).toBeVisible();
  await search.fill("Sin coincidencias");
  await expect(available.getByText("No hay ventas pendientes de asignar en este rango.")).toBeVisible();
  await expect(dialog.getByText("1 seleccionado",{exact:true})).toBeVisible();
  await search.clear();
  await expect(dialog.getByRole("checkbox",{name:"Seleccionar CV-100"})).toBeChecked();
  await expect(dialog.getByText("Documentos seleccionados",{exact:true})).toHaveCount(0);
  await page.screenshot({path:testInfo.outputPath("despacho-filtros-contraidos.png"),fullPage:true});
  await dialog.getByRole("button",{name:/Filtros/}).click();
  await dialog.getByRole("combobox",{name:"Seleccionar vendedor"}).click();
  await page.getByRole("option",{name:"Vendedor de pruebas"}).click();
  await expect.poll(()=>candidateQueries.at(-1)?.get("sellerId")).toBe("seller-1");
  await dialog.getByRole("combobox",{name:"Seleccionar cliente"}).click();
  await page.getByRole("option",{name:"Cliente de pruebas"}).click();
  await expect.poll(()=>candidateQueries.at(-1)?.get("customerId")).toBe("customer-1");
  await dialog.getByRole("combobox",{name:"Ruta de los clientes"}).click();
  await page.getByRole("option",{name:/Ruta Centro/}).click();
  await expect.poll(()=>candidateQueries.at(-1)?.get("routeId")).toBe("route-1");
  expect(routeQueries[0].get("sellerId")).toBe("seller-1");
  await page.screenshot({path:testInfo.outputPath("despacho-filtros-expandidos.png"),fullPage:true});
  await dialog.getByRole("button",{name:"Quitar selección de Ruta de los clientes"}).click();
  await expect(dialog.getByRole("combobox",{name:"Ruta de los clientes"})).toContainText("Todas las rutas");
  await search.fill("Cliente del despacho");
  await expect(dialog.getByRole("button",{name:/Seleccionar todos los documentos/})).toBeDisabled();
  await expect.poll(()=>candidateQueries.at(-1)?.get("search")).toBe("Cliente del despacho");
  await dialog.getByRole("button",{name:/Seleccionar todos los documentos/}).click();
  await expect(dialog.getByText("3 seleccionados",{exact:false})).toBeVisible();
  expect(selectionQueries[0].get("sellerId")).toBe("seller-1");
  expect(selectionQueries[0].get("customerId")).toBe("customer-1");
  expect(selectionQueries[0].get("routeId")).toBeNull();
  expect(selectionQueries[0].get("search")).toBe("Cliente del despacho");
  await dialog.getByRole("button",{name:"Agregar seleccionados"}).click();
  await expect(dialog).toHaveCount(0);
  await expect(added.getByText("CV-110",{exact:true})).toBeVisible();
  await expect(total).toContainText("3.000");
  await createDialog.getByRole("button",{name:"Agregar documentos",exact:true}).click();
  await dialog.getByRole("button",{name:/Filtros/}).click();
  await dialog.getByLabel("Documentos desde").click();
  await page.getByRole("button",{name:"15 de noviembre de 2026",exact:true}).click();
  await expect.poll(()=>candidateQueries.at(-1)?.get("from")).toBe("2026-11-15");
  await dialog.getByRole("combobox",{name:"Tipo de documento del despacho"}).click();
  await page.getByRole("option",{name:"Comprobantes de venta"}).click();
  await expect.poll(()=>candidateQueries.at(-1)?.get("documentType")).toBe("SalesReceipt");
  await expect(dialog.getByRole("checkbox",{name:"Seleccionar CV-100"})).toBeDisabled();
  await dialog.getByRole("button",{name:/Seleccionar todos los documentos/}).click();
  await expect(dialog.getByText("1 seleccionado",{exact:false})).toBeVisible();
  expect(selectionQueries).toHaveLength(2);
  expect(selectionQueries[1].get("from")).toBe("2026-11-15");
  expect(selectionQueries[1].get("documentType")).toBe("SalesReceipt");
  await dialog.getByRole("button",{name:"Agregar seleccionados"}).click();
  await expect(added.getByText("CV-111",{exact:true})).toBeVisible();
  const addedRow=added.getByRole("listitem").filter({hasText:"CV-111"});
  await expect(addedRow.getByText(/Vendedor segundo lote/).filter({visible:true})).toBeVisible();
  await expect(addedRow.getByText(/16.*nov/).filter({visible:true})).toBeVisible();
  await expect(total).toContainText("5.500,75");
  expect(await createDialog.evaluate(element=>element.clientHeight)).toBe(emptyDialogHeight);
  expect(await added.evaluate(element=>element.clientHeight)).toBe(emptyGridHeight);
  await page.screenshot({path:testInfo.outputPath("despacho-documentos-agregados.png"),fullPage:true});
  if (viewport.width===390){
    await page.setViewportSize({width:viewport.width,height:650});
    const list=added.getByRole("list");
    await expect.poll(()=>list.evaluate(element=>element.scrollHeight>element.clientHeight)).toBe(true);
    await added.getByText("CV-111",{exact:true}).scrollIntoViewIfNeeded();
    expect(await list.evaluate(element=>element.scrollTop)).toBeGreaterThan(0);
    await expect(createDialog.getByRole("button",{name:"Crear despacho",exact:true})).toBeInViewport();
    await page.setViewportSize(viewport);
  }
  await added.getByRole("button",{name:"Quitar CV-111 del despacho"}).click();
  await expect(added.getByText("CV-111",{exact:true})).toHaveCount(0);
  await expect(total).toContainText("3.000");
  await createDialog.getByRole("button",{name:"Agregar documentos",exact:true}).click();
  await dialog.getByRole("checkbox",{name:"Seleccionar CV-102"}).check();
  await dialog.getByRole("button",{name:"Cancelar",exact:true}).click();
  await expect(added.getByText("CV-102",{exact:true})).toHaveCount(0);
  await expect(total).toContainText("3.000");
  await expect(added.getByText("CV-110",{exact:true})).toBeVisible();
  expect(await createDialog.evaluate(element=>element.scrollWidth<=element.clientWidth)).toBe(true);
  await createDialog.getByRole("button",{name:"Crear despacho",exact:true}).click();
  try {
    await expect(createDialog.getByRole("button",{name:"Creando despacho…",exact:true})).toBeDisabled();
    await expect(createDialog.getByRole("button",{name:"Cancelar",exact:true})).toBeDisabled();
  } finally { finishCreate(); }
  await expect.poll(()=>createBody).not.toBeNull();
  expect(createBody).toEqual(expect.objectContaining({businessId,driverCarrierId:"carrier-party",sourceDocumentIds:["source-0","source-1","source-10"]}));
  expect(createBody).not.toHaveProperty("warehouseId");
  expect(createBody).not.toHaveProperty("routeId");
  expect(listReads).toBe(1);
  expect(optionsReads).toBe(1);
  expect(driverQueries).toHaveLength(1);

  try {
    await expect(page.getByRole("dialog",{name:"Despacho",exact:true}).getByText("Cargando documentos del despacho…")).toBeVisible();
  } finally { finishDetail(); }
  const workspace=page.getByRole("dialog",{name:"DSP-TEST",exact:true});
  await expect(workspace.getByRole("region", {name: "Documentos del despacho"})).toBeVisible();
  await expect(workspace.getByText("ABC123")).toBeVisible();
  await expect(workspace.getByText("Entrega en jornada de la tarde")).toBeVisible();
  await expect(workspace.getByRole("spinbutton", {name:"Cantidad de PRD-1"})).toHaveCount(0);
  await page.screenshot({path:testInfo.outputPath("despacho-documentos.png"),fullPage:true});
  if (viewport.width === 1366) {
    for (const action of ["Imprimir", "Reimprimir CV-100"]) {
      await workspace.getByRole("button", {name:action, exact:true}).click();
      const print = page.getByRole("dialog", {name:action==="Imprimir"?"Imprimir documentos del despacho":action});
      await print.getByRole("button", {name:"Imprimir", exact:true}).click();
      await expect(print).toHaveCount(0);
    }
    expect(printLoads).toEqual([["source-0","source-1"],["source-0"]]);
    expect(printRenders).toEqual(printLoads);
    expect(printAudits).toEqual(printLoads);
  }
  await expect(workspace.getByText("Preparado",{exact:true})).toBeVisible();
  await expect(workspace.getByRole("tab")).toHaveCount(0);
  await expect(workspace.getByRole("button",{name:"Cancelar despacho",exact:true})).toBeVisible();
  await workspace.getByRole("button",{name:"Liberar despacho",exact:true}).click();
  await expect(workspace.getByText("Listo para salir",{exact:true})).toBeVisible();
  await expect(workspace.getByRole("button",{name:"Liberar despacho",exact:true})).toHaveCount(0);
  expect(detailReads).toBe(1);
  expect(await workspace.evaluate(element=>element.scrollWidth<=element.clientWidth)).toBe(true);
  const titleBox=await workspace.getByRole("heading",{name:"DSP-TEST",exact:true}).boundingBox();
  if(titleBox && titleBox.y<0) console.log(JSON.stringify(await workspace.evaluate(element=>{
    const dimensions=(node:Element)=>({tag:node.tagName,role:node.getAttribute("role"),top:node.getBoundingClientRect().top,
      height:node.getBoundingClientRect().height,scrollTop:node.scrollTop,scrollHeight:node.scrollHeight,clientHeight:node.clientHeight,
      overflow:getComputedStyle(node).overflow,shrink:getComputedStyle(node).flexShrink});
    return {dialog:dimensions(element),children:[...element.children].map(dimensions),body:dimensions(document.body)};
  })));
  expect(titleBox).not.toBeNull();expect(titleBox!.y).toBeGreaterThanOrEqual(0);
  expect(titleBox!.y+titleBox!.height).toBeLessThan(viewport.height);
  await page.screenshot({path:testInfo.outputPath("despacho-verificacion-cantidad.png"),fullPage:true});

  dispatchStatus="Closed";
  await workspace.getByRole("button",{name:"Actualizar despacho"}).click();
  await expect(workspace.getByText("Liquidado",{exact:true})).toBeVisible();
  await workspace.getByRole("button",{name:"Imprimir",exact:true}).click();
  const print=page.getByRole("dialog",{name:"Imprimir documentos del despacho"});
  for(const name of ["Todas las facturas y comprobantes","Cierre del transportador","Liquidación definitiva"])
    await expect(print.getByRole("radio",{name})).toBeInViewport();
  await expect(print.getByRole("radio",{name:"Liquidación definitiva"})).toBeChecked();
  await expect(print.getByRole("combobox")).toHaveCount(1);
  await print.screenshot({path:testInfo.outputPath("despacho-opciones-impresion.png")});
  await print.getByRole("radio",{name:"Cierre del transportador"}).check();
  await print.getByRole("combobox",{name:"Formato de impresión"}).click();
  await page.getByRole("option",{name:"Medio oficio",exact:true}).click();
  await print.getByRole("button",{name:"Imprimir",exact:true}).click();
  await expect(print).toHaveCount(0);
  expect(closurePrints).toEqual([expect.objectContaining({format:"HalfLegal",finalSettlement:false,administrative:true})]);
});

}
