import { expect, test } from "@playwright/test";

test.use({ timezoneId: "Asia/Tokyo" });

for (const scenario of ["late-credit", "delivery-credit", "delivery-transfer", "keep-original", "keep-recorded-transfer"] as const) {
const declared = scenario === "late-credit";
const keepsOriginal = scenario === "keep-original";
const keepsRecorded = scenario === "keep-recorded-transfer";
const issuedOnCredit = scenario !== "delivery-transfer";
const originalForm = keepsRecorded ? "Transferencia registrada" : issuedOnCredit ? "Cartera domicilio" : "Transferencia original";
test(declared ? "despacho completa un recaudo después de la declaración y conserva la devolución" :
  keepsOriginal ? "despacho registra una devolución desde el lápiz sin exigir otro medio" :
  keepsRecorded ? "despacho conserva el medio capturado al ajustar el neto de una devolución" :
  `despacho registra la devolución y cambia el medio original ${originalForm}`, async ({ page, baseURL }, info) => {
  const tenantId = "11111111-1111-1111-1111-111111111111";
  const businessId = "22222222-2222-2222-2222-222222222222";
  const user = { userId: "33333333-3333-3333-3333-333333333333", tenantId, username: "dispatch-review",
    roles: [], permissions: ["dispatches.read", "dispatches.read-all", "dispatches.settle", "sales.payments.correct", "dispatches.view-prices"] };
  const summary = { dispatchId: "dispatch-review", dispatchNumber: "DSP-REVIEW", driverName: "Transportador",
    scheduledDate: "2026-11-17", status: declared ? "PendingSettlement" : "InDelivery", documentCount: 1, lineCount: 1, hasClosure: declared };
  const row = { dispatchSourceDocumentId: "source-1", sourceDocumentId: "sale-1", documentType: "SalesReceipt",
    documentNumber: "CVI-100", customerName: "Cliente", sellerName: "Vendedor", documentTotal: 100000,
    status: declared ? "PartiallyDelivered" : keepsOriginal ? "Pending" : "Delivered", hasRecordedPayment: keepsRecorded,
    paymentForms: [originalForm], returnTotal: declared ? 20000 : 0 };
  const returned = { returnLineId: "return-1", originalLineNumber: 1, productId: "product-1", productCode: "PRD-001",
    description: "Aceite de coco", quantity: 1, inventoryDisposition: "Sellable",
    reasonCode: "CUSTOMER_RETURN", reasonDescription: "Devolución del cliente" };
  const form = { paymentMethodId: "55555555-5555-5555-5555-555555555555", name: "Efectivo de reparto",
    code: "CASH-QA", methodCode: "Cash", version: 1, accountCode: "11050501", accountName: "Caja" };
  const recorded = { applicationType: "CreditAdvance", paymentId: "payment-existing", amount: 100000,
    paymentMethod: "Transfer", formName: originalForm, reference: "TRANSFERENCIA", evidenceUrl: null,
    paymentMethodId: "77777777-7777-7777-7777-777777777777", paymentMethodVersion: 1 };
  const document = { ...row, deliveryStatus: row.status, creditAmount: issuedOnCredit ? 100000 : 0,
    creditCollectibleAmount: issuedOnCredit ? 100000 : 0, uncollectedPaymentAmount: issuedOnCredit ? 0 : 100000,
    returns: declared ? [returned] : [], collectionMode: issuedOnCredit ? "Session" : "Dispatch",
    lines: [{ ...returned, quantity: 5, lineTotal: 100000, unitPrice: 20000 }],
    payments: [...(issuedOnCredit ? [{ applicationType: "CreditDocument", amount: 0, evidenceUrl: "https://media.auraly.test/signed.png" }] : []),
      ...(keepsRecorded ? [recorded] : [])] };
  const settlement = { status: "PendingReview", expectedCash: 0, grossCash: 0, approvedCashExpenses: 0, returnTotal: 20000,
    remainingCreditTotal: 80000, balanceDifference: 0, dispatchTotal: 100000, difference: 0, depositTotal: 0 };
  let captureWasSaved = false;
  await page.context().addCookies([{ name: "auth_token", value: "e2e", url: baseURL!, httpOnly: true }]);
  await page.addInitScript(({ tenantId, businessId, user }) => {
    localStorage.setItem("selected_tenant_id", tenantId);
    localStorage.setItem("selected_business_id", businessId);
    localStorage.setItem("auth-state", JSON.stringify({ state: { isAuthenticated: true, user }, version: 0 }));
  }, { tenantId, businessId, user });
  await page.route("**/api/**", async route => {
    const url = new URL(route.request().url());
    const path = url.pathname.replace(/\/$/, "");
    let body: unknown = [];
    if (path.endsWith("/auth/me")) body = user;
    else if (path.endsWith("/execution-context/tenants")) body = [{ tenantId, name: "Prueba" }];
    else if (path.endsWith("/execution-context/businesses")) body = [{ tenantId, businessId, name: "Sede", timeZone: "America/Bogota" }];
    else if (path.endsWith("/execution-context/access")) body = { tenantId, businessId, roles: [], permissions: user.permissions };
    else if (path.endsWith("/dispatches")) body = { items: [summary], page: 1, pageSize: 25, totalCount: 1, totalPages: 1 };
    else if (path.endsWith("/dispatches/dispatch-review")) body = { ...summary, summary, lines: [], shortages: [], documents: [row] };
    else if (path.endsWith("/reference-options/payment-method")) body = [
      { code: "Cash", label: "Efectivo" }, { code: "Transfer", label: "Transferencia" },
      { code: "DebitCard", label: "Tarjeta débito" }, { code: "CreditCard", label: "Tarjeta crédito" },
    ];
    else if (path.endsWith("/payment-methods")) body = { items: [form], page: 1, pageSize: 10, totalCount: 1, totalPages: 1 };
    else if (path.endsWith("/delivery-reasons") && url.searchParams.get("type") === "DeliveryReturn")
      body = [{ dispatchReasonId: "return", reasonType: "DeliveryReturn", code: returned.reasonCode, name: returned.reasonDescription }];
    else if (path.endsWith("/execution")) body = { ...summary, documents: [document], expenses: [], settlement: declared ? settlement : null };
    else if (path.endsWith("/delivery-results")) {
      expect(url.searchParams.get("review")).toBe("true");
      expect(url.searchParams.get("delivery")).toBe(declared ? null : "true");
      const request = route.request().postDataJSON();
      expect(request.deliveryStatus).toBe("PartiallyDelivered");
      expect(request.returns).toEqual([expect.objectContaining({ originalLineNumber: 1, quantity: 1 })]);
      expect(request.payments).toContainEqual(expect.objectContaining(keepsOriginal ? {
        applicationType: "KeepCurrent", paymentMethod: null, amount: 0,
      } : {
        applicationType: issuedOnCredit ? "CreditAdvance" : "InvoicePayment",
        paymentMethod: keepsRecorded ? recorded.paymentMethod : "Cash",
        paymentMethodId: keepsRecorded ? recorded.paymentMethodId : form.paymentMethodId, amount: 80000,
      }));
      if (keepsOriginal) expect(request.payments.filter((payment: { amount: number }) => payment.amount > 0)).toHaveLength(0);
      if (keepsRecorded) expect(request.payments.filter((payment: { amount: number }) => payment.amount > 0)).toEqual([
        expect.objectContaining({ amount: 80000, reference: recorded.reference, paymentMethodVersion: recorded.paymentMethodVersion }),
      ]);
      captureWasSaved = true;
      body = { ...summary, expenses: [], settlement: declared ? { ...settlement, grossCash: 80000, expectedCash: 80000, remainingCreditTotal: 0 } : null,
        documents: [{ ...document, returnTotal: 20000, returns: [returned], deliveryStatus: "PartiallyDelivered", payments: [...document.payments.filter(payment=>payment.applicationType!=="CreditAdvance"), {
          ...request.payments[0], paymentId: "payment-1", formName: keepsOriginal || keepsRecorded ? originalForm : form.name,
        }] }] };
    }
    await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
  });
  await page.goto("/dashboard/dispatches");
  await page.getByRole("cell", { name: summary.dispatchNumber, exact: true }).click();
  const workspace = page.getByRole("dialog", { name: summary.dispatchNumber, exact: true });
  await expect(workspace.getByText(originalForm, { exact: true })).toBeVisible();
  const documentRow = workspace.getByRole("row").filter({ hasText: row.documentNumber });
  await expect(documentRow.getByText(/\$\s*100\.000/)).toBeVisible();
  const dialog = page.getByRole("dialog", { name: declared ? "Cambiar medio de pago" : "Confirmar entrega", exact: true });
  if (declared) {
    await expect(documentRow.getByText(/Devolución.*20\.000/)).toBeVisible();
    await expect(documentRow.getByText(/Neto.*80\.000/)).toBeVisible();
    await workspace.getByRole("button", { name: "Registrar medio de pago de CVI-100", exact: true }).click();
    await expect(dialog.getByText(/devolución/i)).toHaveCount(0);
    await dialog.getByRole("button",{name:"Mantener forma de pago actual",exact:true}).click();
    await expect(dialog).toHaveCount(0);
    expect(captureWasSaved).toBe(false);
    await workspace.getByRole("button", { name: "Registrar medio de pago de CVI-100", exact: true }).click();
  } else {
    await workspace.getByRole("button", { name: `${keepsOriginal?"Registrar medio de pago":"Editar entrega"} de CVI-100`, exact: true }).click();
    await expect(dialog.getByRole("checkbox",{name:/Recaudar saldo de crédito/})).toHaveCount(0);
    await dialog.getByRole("button",{name:"Agregar devolución"}).click();
    const returns = page.getByRole("dialog",{name:"Agregar productos devueltos"});
    await returns.getByRole("spinbutton",{name:"Cantidad devuelta de Aceite de coco"}).fill("1");
    await returns.getByRole("button",{name:"Aplicar devolución"}).click();
  }
  if (declared) await expect(dialog.getByText(/Importe.*80\.000/)).toBeVisible();
  for (const width of [1366, 820, 390]) {
    await page.setViewportSize({ width, height: 844 });
    expect(await dialog.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
    await dialog.screenshot({ path: info.outputPath(`completar-recaudo-${width}.png`) });
  }
  const methods = ["Efectivo", "Transferencia", "Tarjeta débito", "Tarjeta crédito"];
  if (declared) {
    await dialog.getByRole("combobox", { name: "Tipo de pago" }).click();
    for (const label of methods) await expect(page.getByRole("option", { name: label, exact: true })).toBeVisible();
    await page.getByRole("option", { name: "Efectivo", exact: true }).click();
  } else if (!keepsOriginal && !keepsRecorded) {
    for (const label of methods) await expect(dialog.getByRole("button", { name: label, exact: true })).toBeVisible();
    await dialog.getByRole("button", { name: "Efectivo", exact: true }).click();
    await expect(dialog.getByText("A recibir",{exact:true}).locator("..")).toContainText(/80\.000/);
  }
  await dialog.getByRole("button", { name: declared ? "Guardar medio de pago" : "Confirmar entrega", exact: true }).click();
  await expect(dialog).toHaveCount(0);
  expect(captureWasSaved).toBe(true);
  await expect(workspace.getByText(keepsOriginal || keepsRecorded ? originalForm : form.name, { exact: true })).toBeVisible();
  await expect(documentRow.getByText(/Devolución.*20\.000/)).toBeVisible();
  await expect(documentRow.getByText(/Neto.*80\.000/)).toBeVisible();
});
}

for (const viewport of [{width:1366,height:768},{width:820,height:1180},{width:390,height:844}]) {
test(`despacho ${viewport.width}: carga transportadores y documentos por sede y fechas, con varias bodegas y sin consultas ocultas`, async ({ page, baseURL }, testInfo) => {
  await page.setViewportSize(viewport);
  test.setTimeout(120_000);
  await page.clock.setFixedTime(new Date("2026-11-17T01:30:00Z"));
  const tenantId = "11111111-1111-1111-1111-111111111111", businessId = "22222222-2222-2222-2222-222222222222";
  const user = { userId: "33333333-3333-3333-3333-333333333333", tenantId, tenantKey: "AURALY", username: "dispatch-test",
    firstName: "Prueba", lastName: "Despachos", roles: [], permissions: ["dispatches.read", "dispatches.read-all", "dispatches.create", "dispatches.attach-documents", "dispatches.prepare", "dispatches.verify", "dispatches.release", "sales.reprint", "dispatches.view-prices"] };
  await page.context().addCookies([{ name: "auth_token", value: "e2e", url: baseURL!, httpOnly: true }]);
  await page.addInitScript(({ tenantId, businessId, user }) => {
    localStorage.setItem("selected_tenant_id", tenantId); localStorage.setItem("selected_business_id", businessId);
    localStorage.setItem("auth-state", JSON.stringify({ state: { isAuthenticated: true, user }, version: 0 }));
  }, { tenantId, businessId, user });
  const candidateQueries: URLSearchParams[] = [], driverQueries: URLSearchParams[] = [];
  let optionsReads = 0, listReads = 0, createBody: Record<string, unknown> | null = null;
  const documents = Array.from({length:10},(_,index) => ({ documentId: `source-${index}`, documentType: index === 1 ? "SalesInvoice" : "SalesReceipt",
    documentNumber: index === 1 ? "FV-200" : `CV-${100+index}`, issuedAt: "2026-11-16T15:00:00Z", warehouseId: `warehouse-${index}`,
    warehouseName: `Bodega ${index + 1}`, customerName: "Cliente del despacho", sellerName: "Vendedor", lineCount: 1, documentTotal: 1000 }));
  let detailReads=0,dispatchStatus="Draft";
  const printLoads: string[][] = [], printRenders: string[][] = [], printAudits: string[][] = [];
  const verificationWrites:Array<{dispatchLineId:string;quantityDelta:number}>=[];
  const lines=[20.5,30,0.3].map((amount,index)=>({dispatchLineId:`line-${index}`,dispatchSourceDocumentId:`source-${index%2}`,
    sourceLineNumber:index===2?2:1,productId:`product-${index}`,productCode:`PRD-${index+1}`,description:`Producto ${index+1}`,
    assignedQuantity:amount,verifiedQuantity:index===2?0.1:0,shortageQuantity:0,status:index===2?"PartiallyVerified":"Pending",rowVersion:"AAAAAAAAAAA="}));
  const summary=()=>({dispatchId:"dispatch-created",dispatchNumber:"DSP-TEST",status:dispatchStatus,rowVersion:"AAAAAAAAAAA=",
    documentCount:2,lineCount:3,expectedQuantity:50.8,verifiedQuantity:lines.reduce((sum,line)=>sum+line.verifiedQuantity,0),shortageQuantity:0,
    pendingLineCount:lines.filter(line=>line.verifiedQuantity<line.assignedQuantity).length});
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
    else if (path.endsWith("/dispatches/options")) { optionsReads++; body = { items: [{routeId:"route-1",name:"Ruta Centro",code:"CENTRO",sellerName:"Vendedor"}],page:1,pageSize:10,totalCount:1,totalPages:1 }; }
    else if (path.endsWith("/parties/role-options")) {
      driverQueries.push(url.searchParams);
      body = { items: [{ roleId: "carrier-party", partyId:"party-1",role:"Carrier",displayName: "Transportador habilitado" }], page: 1, pageSize: 10, totalCount: 1, totalPages: 1 };
    } else if (path.endsWith("/dispatches/candidates")) {
      candidateQueries.push(url.searchParams);
      expect(url.searchParams.get("warehouseId")).toBeNull();
      expect(url.searchParams.get("dateRangeVersion")).toBe("2");
      expect(url.searchParams.get("pageSize")).toBe("10");
      body = { items: url.searchParams.get("page") === "2" ? [] : documents, page: Number(url.searchParams.get("page")), pageSize: 10, totalCount: 12, totalPages: 2 };
    } else if (path.endsWith("/dispatches") && route.request().method() === "POST") {
      createBody = route.request().postDataJSON();
      body = summary();
    } else if (path.endsWith("/dispatches")) {
      listReads++; body = { items: [], page: 1, pageSize: 25, totalCount: 0, totalPages: 0 };
    } else if (path.endsWith("/dispatches/dispatch-created")) {
      detailReads++;
      expect(url.searchParams.get("documentPageSize")).toBe("10");expect(url.searchParams.get("linePageSize")).toBe("10");
      body = { dispatchId: "dispatch-created", businessId, dispatchNumber: "DSP-TEST", scheduledDate: "2026-11-16", driverName: "Transportador habilitado", vehiclePlate:"ABC123", notes:"Entrega en jornada de la tarde",
        status: dispatchStatus, documents: documents.slice(0,2).map(row=>({...row,dispatchSourceDocumentId:row.documentId,sourceDocumentId:row.documentId})),
        lines, shortages: [], rowVersion: "AAAAAAAAAAA=",summary:summary(),pagination:{documentPage:1,documentPageSize:10,linePage:1,linePageSize:10} };
    } else if(path.endsWith("/dispatch-created/prepare")) {dispatchStatus="Prepared";body=summary();}
    else if(path.endsWith("/dispatch-created/start-verification")) {dispatchStatus="InVerification";body=summary();}
    else if(path.endsWith("/dispatch-created/verification-events")) {
      const command=route.request().postDataJSON();verificationWrites.push(command);
      const line=lines.find(row=>row.dispatchLineId===command.dispatchLineId)!;
      line.verifiedQuantity=Number((line.verifiedQuantity+command.quantityDelta).toFixed(6));line.status=line.verifiedQuantity===line.assignedQuantity?"Verified":"PartiallyVerified";
      body={...summary(),updatedLine:line};
    }
    await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
  });
  await page.goto("/dashboard/dispatches");
  await expect(page.getByRole("button", { name: "Crear despacho", exact: true })).toBeEnabled();
  expect(optionsReads).toBe(0); expect(candidateQueries).toHaveLength(0); expect(driverQueries).toHaveLength(0);
  await page.getByRole("button", { name: "Crear despacho", exact: true }).click();
  const dialog = page.getByRole("dialog", { name: "Nuevo despacho de mercancía" });
  await expect(dialog.getByText("CV-100",{exact:true})).toBeVisible();
  await expect(dialog.getByText("Cliente del despacho",{exact:true}).first()).toBeVisible();
  await expect(dialog.getByRole("button",{name:/Filtros/})).toHaveAttribute("aria-expanded","false");
  await expect(dialog.getByLabel("Documentos desde")).toHaveCount(0);
  await expect(dialog.getByRole("combobox",{name:"Ruta de los clientes"})).toBeVisible();
  expect(optionsReads).toBe(0);
  expect(candidateQueries[0].get("from")).toBe("2026-11-16"); expect(candidateQueries[0].get("to")).toBe("2026-11-16");
  await expect(dialog.getByText("Bodega", { exact: true })).toHaveCount(0);
  await dialog.getByRole("combobox", { name: "Transportador del despacho" }).click();
  await page.getByRole("option", { name: "Transportador habilitado", exact: true }).click();
  expect(driverQueries).toHaveLength(1); expect(driverQueries[0].get("role")).toBe("Carrier");
  await dialog.getByRole("checkbox").nth(0).check(); await dialog.getByRole("checkbox").nth(1).check();
  await expect(dialog.getByText("2 seleccionados", { exact: false })).toBeVisible();
  expect(candidateQueries).toHaveLength(1);
  await page.screenshot({path:testInfo.outputPath("despacho-filtros-contraidos.png"),fullPage:true});
  await dialog.getByRole("button",{name:/Filtros/}).click();
  await expect(dialog.getByRole("button",{name:/Filtros/})).toHaveAttribute("aria-expanded","true");
  await dialog.getByRole("combobox",{name:"Ruta de los clientes"}).click();
  await page.getByRole("option",{name:/Ruta Centro/}).click();
  await expect.poll(()=>candidateQueries.at(-1)?.get("routeId")).toBe("route-1");
  await expect(dialog.getByText("2 seleccionados",{exact:false})).toBeVisible();
  await page.screenshot({path:testInfo.outputPath("despacho-filtros-expandidos.png"),fullPage:true});
  const beforeCollapse=candidateQueries.length;
  await dialog.getByRole("button",{name:/Filtros/}).click();
  await expect(dialog.getByLabel("Documentos desde")).toHaveCount(0);
  await expect(dialog.getByPlaceholder("Buscar factura o cliente")).toBeVisible();
  await dialog.getByRole("button",{name:/Filtros/}).click();
  await expect(dialog.getByRole("combobox",{name:"Ruta de los clientes"})).toContainText("Ruta Centro");
  expect(candidateQueries).toHaveLength(beforeCollapse);
  expect(optionsReads).toBe(1);
  await dialog.getByLabel("Documentos desde").click();
  await page.getByRole("button", { name: "15 de noviembre de 2026", exact: true }).click();
  await expect.poll(() => candidateQueries.at(-1)?.get("from")).toBe("2026-11-15");
  await expect(dialog.getByText("0 seleccionados", { exact: false })).toBeVisible();
  await dialog.getByRole("checkbox").nth(0).check(); await dialog.getByRole("checkbox").nth(1).check();

  expect(await dialog.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
  await dialog.getByRole("button", { name: "Crear despacho", exact: true }).click();
  await expect.poll(() => createBody).not.toBeNull();
  expect(createBody).toEqual(expect.objectContaining({ businessId, driverCarrierId: "carrier-party", sourceDocumentIds: ["source-0", "source-1"] }));
  expect(createBody).not.toHaveProperty("warehouseId");
  expect(createBody).not.toHaveProperty("routeId");
  expect(listReads).toBe(1); expect(optionsReads).toBe(1); expect(driverQueries).toHaveLength(1);
  expect(candidateQueries).toHaveLength(3);
  const workspace=page.getByRole("dialog",{name:"DSP-TEST",exact:true});
  await expect(workspace.getByRole("tab", {name: "Documentos"})).toHaveAttribute("aria-selected", "true");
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
  await expect(workspace.getByRole("button",{name:"Cancelar despacho",exact:true})).toBeVisible();
  await workspace.getByRole("button",{name:"Preparar despacho",exact:true}).click();
  await expect(workspace.getByRole("button",{name:"Cancelar despacho",exact:true})).toBeVisible();
  await workspace.getByRole("button",{name:"Verificar mercancía",exact:true}).click();
  const firstQuantity=workspace.getByRole("spinbutton",{name:"Cantidad de PRD-1",exact:true});
  await expect(firstQuantity).toBeEnabled();await expect(firstQuantity).toHaveValue("20.5");
  await expect(workspace.getByRole("button",{name:"Cancelar despacho",exact:true})).toHaveCount(0);
  expect(detailReads).toBe(1);
  const readsBeforeVerification=detailReads;
  await workspace.getByRole("button",{name:"Verificar 20,5",exact:true}).click();
  await expect(firstQuantity).toHaveValue("0");
  const partial=workspace.getByRole("spinbutton",{name:"Cantidad de PRD-2",exact:true});
  await partial.fill("12.5");
  await workspace.getByRole("button",{name:"Verificar 12,5",exact:true}).click();
  await expect(partial).toHaveValue("17.5");
  const fractional=workspace.getByRole("spinbutton",{name:"Cantidad de PRD-3",exact:true});
  await expect(fractional).toHaveValue("0.2");
  await workspace.getByRole("button",{name:"Verificar 0,2",exact:true}).click();
  await expect(fractional).toHaveValue("0");
  expect(verificationWrites.map(value=>value.quantityDelta)).toEqual([20.5,12.5,0.2]);
  expect(detailReads).toBe(readsBeforeVerification);
  await expect(workspace.getByRole("button",{name:"Cerrar verificación y liberar",exact:true})).toBeDisabled();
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

});

}
