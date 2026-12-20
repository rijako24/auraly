import { expect, test } from "@playwright/test";

for (const direction of ["receivables", "payables"] as const) for (const width of [1440, 390]) {
  const exerciseReallocation = direction === "receivables" && width === 390;
  const scenario = exerciseReallocation ? "corrige aplicaciones con el historial pendiente" : "muestra facturas y una sola anulación";
  test(`${direction} ${scenario}, ancho ${width}`, async ({ page, baseURL }) => {
    await page.setViewportSize({ width, height: 900 });
    const tenantId = "11111111-1111-1111-1111-111111111111";
    const businessId = "22222222-2222-2222-2222-222222222222";
    const paymentId = "33333333-3333-3333-3333-333333333333";
    const partyId = "44444444-4444-4444-4444-444444444444";
    const accountId = "55555555-5555-5555-5555-555555555555";
    const destinationId = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
    const permissions = ["accounting.read", "accounting.manual.create", "accounting.manual.send",
      "receivables.read", "receivables.payments.create", "payables.read", "payables.payments.create"];
    if (exerciseReallocation) permissions.push("accounting.manual.correct-journal");
    const user = { userId: "66666666-6666-6666-6666-666666666666", tenantId, tenantKey: "@auraly",
      username: "correction-e2e", firstName: "Prueba", lastName: "Cartera", roles: [], permissions };
    await page.context().addCookies([{ name: "auth_token", value: "correction-e2e", url: baseURL!, httpOnly: true, sameSite: "Lax" }]);
    await page.addInitScript(({ user, businessId }) => {
      localStorage.setItem("auraly:pwa-install-dismissed", "1");
      localStorage.setItem("selected_tenant_id", user.tenantId);
      localStorage.setItem("selected_business_id", businessId);
      localStorage.setItem("auth-state", JSON.stringify({ state: { isAuthenticated: true, user }, version: 0 }));
    }, { user, businessId });

    const captures: string[] = [];
    let sessionCalls = 0;
    let historyCalls = 0;
    let reallocationWrites = 0;
    let reallocated = false;
    let annulled = false;
    await page.route("**/api/**", async route => {
      const url = new URL(route.request().url());
      const path = url.pathname;
      let body: unknown = [];
      if (path === "/api/auth/me") body = user;
      else if (path.endsWith("/execution-context/tenants")) body = [{ tenantId, name: "Auraly" }];
      else if (path.endsWith("/execution-context/businesses")) body = [{ tenantId, businessId, name: "Sede", timeZone: "America/Bogota" }];
      else if (path.endsWith("/execution-context/access")) body = { tenantId, businessId, roles: [], permissions };
      else if (path.endsWith("/reference-options/payment-method")) body = [{ id: "77777777-7777-7777-7777-777777777777", code: "Cash", label: "Efectivo", sortOrder: 1 }];
      else if (path.endsWith("/reference-options/accounting-manual-concept")) body = [{ id: "concept", code: "MANUAL_VOUCHER", label: "Comprobante manual" }];
      else if (path.endsWith("/reference-options/accounting-voucher-type")) body = [{ id: "accounting", code: "Accounting", label: "Comprobante contable" }];
      else if (path.endsWith("/receivable-payments") || path.endsWith("/payable-payments")) {
        historyCalls++;
        body = {
        items: [{ paymentId, paidAt: "2026-10-28T12:00:00Z", documentNumber: "RCC-100",
          currencyCode: "COP", totalAmount: 10000, status: "Processed", netAppliedAmount: annulled ? 0 : 10000,
          appliedDocumentCount: 1, payments: [{ methodCode: "Cash" }],
          allocationCorrectionId: reallocated ? destinationId : null,
          applications: [{ receivableId: paymentId, payableId: paymentId, documentNumber: "FAC-1",
            internalDocumentNumber: "VTA-100", fiscalNumber: "FE1234", amount: 10000 }],
          customerName: "Cliente A", supplierName: "Proveedor A" }],
        page: 1, pageSize: 20, totalCount: 1, totalPages: 1,
      };
      }
      else if (path.endsWith("/allocation-correction")) {
        if (route.request().method() === "POST") {
          reallocationWrites++;
          expect(route.request().postDataJSON().allocations).toEqual([
            expect.objectContaining({ receivableId: destinationId, accountId, amount: 10000 }),
          ]);
          if (reallocationWrites === 1) {
            await route.fulfill({ status: 409, json: { detail: "La sesión original del recaudo está cerrada." } });
          } else {
            reallocated = true;
            await route.fulfill({ status: 202, json: { documentId: destinationId, status: "Accepted" } });
          }
          return;
        }
        body = { partyId, partyName: "Cliente A", documentNumber: "RCC-100", amount: 10000,
          paidAt: "2026-10-28T12:00:00Z", costCenterId: businessId, costCenterName: "Sede", originDocumentId: paymentId,
          applications: [{ receivableId: paymentId, documentNumber: "FAC-1", amount: 10000 }],
          preparation: {description:"Recibo de caja RCC-100", reference:"RCC-100", mainPartyId:partyId, mainPartyName:"Cliente A",
            lines:[
              {value:{lineId:accountId,accountId,partyId,costCenterId:businessId,description:"Efectivo",debit:10000,credit:0},
                accountCode:"110505",accountName:"Caja",partyName:"Cliente A",costCenterName:"Sede"},
              {value:{lineId:paymentId,accountId,partyId,costCenterId:businessId,description:"FAC-1",debit:0,credit:10000,
                  existingPosition:{subledgerKind:"Receivable",subledgerId:paymentId}},
                accountCode:"130505",accountName:"Cartera",partyName:"Cliente A",costCenterName:"Sede"},
            ],
          },
        };
      }
      else if (path.endsWith("/accounting/cost-centers")) body = {
        items: [{ costCenterId: businessId, code: "LOCAL", name: "Sede", isActive: true }], totalCount: 1, page: 1, pageSize: 1,
      };
      else if (path.endsWith("/accounting/open-positions")) body = {
        items: [{ subledgerId: destinationId, subledgerKind:"Receivable", partyId, partyName:"Cliente A", documentNumber: "FAC-2",
          occurredAt:"2026-10-28T12:00:00Z", currencyCode: "COP", availableAmount: 10000, outstandingAmount:10000,
          openingDebit:10000, accountId, accountCode:"13050502",accountName:"Cartera alternativa",accountIsActive:true }], totalCount: 1, page: 1, pageSize: 10,
      };
      else if (path.endsWith("/payment-correction-capture")) {
        captures.push(url.searchParams.toString());
        const payable = direction === "payables";
        body = { description: "Corrección de RCC-100", reference: "RCC-100", mainPartyId: partyId,
          mainPartyName: "Tercero A", mainPartyIdentification: "900123456", lines: [
            { value: { accountId, partyId, costCenterId: null, description: "Reabrir FAC-1",
              debit: payable ? 0 : 10000, credit: payable ? 10000 : 0,
              existingPosition: { subledgerKind: payable ? "Payable" : "Receivable", subledgerId: paymentId,
                reversesTransactionId: "88888888-8888-8888-8888-888888888888" } },
              accountCode: "130505", accountName: "Cartera", partyName: "Tercero A" },
            { value: { accountId, partyId, costCenterId: null, description: "Reversar efectivo",
              debit: payable ? 10000 : 0, credit: payable ? 0 : 10000 },
              accountCode: "110505", accountName: "Caja", partyName: "Tercero A" },
          ] };
      }
      else if (path.endsWith("/work-sessions/current")) { sessionCalls++; body = { workSessionId: "99999999-9999-9999-9999-999999999999" }; }
      else if (path.endsWith("/suppliers") || path.endsWith("/customers") ||
        path.endsWith("/payables") || path.endsWith("/receivables")) body = {
        items: [], page: 1, pageSize: 20, totalCount: 0, totalPages: 0,
        totalOutstanding: 0, totalOverdue: 0, totalInvoiceCount: 0, totalSupplierCredit: 0,
      };
      await route.fulfill({ status: 200, contentType: "application/json", body: JSON.stringify(body) });
    });

    await page.goto(`/dashboard/${direction}`);
    await page.getByRole("tab", { name: direction === "receivables" ? "Recaudos" : "Pagos" }).click();
    const row = page.getByRole("row", { name: /RCC-100/ });
    await row.locator("summary").click();
    await expect(row.getByText("VTA-100", { exact: true })).toBeVisible();
    await expect(row.getByText("DIAN FE1234", { exact: true })).toBeVisible();
    await expect(row.getByText("Referencia: FAC-1", { exact: true })).toBeVisible();
    expect(historyCalls).toBe(1);
    const action = direction === "receivables" ? "Anular recaudo" : "Anular pago";
    await expect(row.getByRole("button", { name: action })).toBeVisible();
    await expect(row.getByRole("button", { name: "Registrar devolución" })).toHaveCount(0);
    if (exerciseReallocation) {
      await row.getByRole("button", { name: "Editar recibo" }).click();
      await expect(page.getByRole("dialog", { name: "Editar recibo de caja" })).toHaveCount(0);
      await expect(page).toHaveURL(/cash-receipts\?receiptPayment=/);
      await expect(page.getByRole("heading", { name: "Recibo de caja", exact: true })).toBeVisible();
      await expect(page.getByText(/Aplicaciones originales: FAC-1/)).toBeVisible();
      await expect(page.getByRole("combobox",{name:"Seleccionar tercero principal"})).toBeDisabled();
      await expect(page.getByRole("combobox",{name:"Centro de costo de la partida 1"})).toBeDisabled();
      await expect(page.getByRole("button", { name: "Agregar forma de pago" })).toHaveCount(0);
      const save = page.getByRole("button", { name: "Guardar cambios" });
      await expect(save).toBeDisabled();
      await page.getByLabel("Motivo de la corrección").fill("Documento equivocado");
      const document = page.getByRole("row", { name: "Documento FAC-2" });
      await document.getByLabel("Abono a FAC-2").fill("10001");
      await expect(document.getByRole("button", { name: "Agregar a partidas" })).toBeDisabled();
      expect(reallocationWrites).toBe(0);
      await document.getByLabel("Abono a FAC-2").fill("10000");
      await document.getByRole("button", { name: "Agregar a partidas" }).click();
      const credit = page.getByRole("row",{name:"Partida 2"}).getByLabel("Crédito de la partida");
      await expect(credit).toBeEditable();
      await save.click();
      await expect(page.getByRole("alert").filter({hasText:"La sesión original del recaudo está cerrada."})).toBeVisible();
      await expect(page.getByLabel("Motivo de la corrección")).toHaveValue("Documento equivocado");
      expect(reallocationWrites).toBe(1);
      await save.click();
      await expect(page.getByRole("button", { name: "Ver corrección", exact: true })).toBeVisible();
      await expect(page.getByRole("button", { name: "Editar recibo" })).toHaveCount(0);
      expect(historyCalls).toBe(1);
      expect(reallocationWrites).toBe(2);
      expect(sessionCalls).toBe(0);
      return;
    }
    await expect(row.getByRole("button", { name: "Editar recibo" })).toHaveCount(0);
    await row.getByRole("button", { name: action }).click();
    await expect(page.getByRole("dialog").getByRole("heading", {
      name: action,
    })).toBeVisible();
    await expect(page.getByRole("dialog").locator('input[value="Reabrir FAC-1"]')).toBeVisible();
    expect(sessionCalls).toBe(0);
    expect(captures).toEqual([`subledgerKind=${direction === "payables" ? "Payable" : "Receivable"}&paymentId=${paymentId}`]);
    annulled = true;
    await page.reload();
    await page.getByRole("tab", { name: direction === "receivables" ? "Recaudos" : "Pagos" }).click();
    const annulledRow = page.getByRole("row", { name: /RCC-100/ });
    await expect(annulledRow).toContainText("Aplicación revertida");
    await expect(annulledRow.getByRole("button", { name: action })).toHaveCount(0);
    expect(sessionCalls).toBe(0);
  });
}
