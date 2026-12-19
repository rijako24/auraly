import { expect, test } from "@playwright/test";
import { financialVoucherScenario, installFinancialVoucherContext, mockVoucherList } from "./support/financial-voucher";

test("reintenta el mismo comprobante sin duplicarlo cuando se pierde la primera respuesta", async ({ page, baseURL }) => {
  const scenario = financialVoucherScenario();
  scenario.user.permissions.push("accounting.postings.retry");
  const { documentId } = scenario;
  let draft = scenario.draft;
  let reads = 0;
  const attempts: Array<{ path: string; body: { rowVersion: string } }> = [];
  await installFinancialVoucherContext(page, baseURL!, scenario);
  await page.route("**/api/**", async route => {
    const request = route.request(), path = new URL(request.url()).pathname;
    const endpoint = `/accounting/manual/drafts/${documentId}`;
    if (path.endsWith(endpoint) && request.method() === "GET") {
      reads++;
      await route.fulfill({ status: 200, json: draft });
    } else if (path.endsWith(endpoint + "/send") && request.method() === "POST") {
      attempts.push({ path, body: request.postDataJSON() as { rowVersion: string } });
      draft = { ...draft, sentAt: "2026-10-23T12:01:00+00:00", status: "Pending", canEdit: false, canSend: false,
        rowVersion: "AAAAAAAAAAI=", row: { ...draft.row, status: "Pending" } };
      if (attempts.length === 1) {
        await route.fulfill({ status: 503, contentType: "application/problem+json", json: { detail: "Se perdió la respuesta del mismo comprobante." } });
      } else await route.fulfill({ status: 200, json: draft });
    } else if (path.endsWith("/accounting/account-options")) {
      await route.fulfill({ status: 200, json: { items: [], page: 1, pageSize: 10, totalCount: 0, totalPages: 0 } });
    } else await route.fallback();
  });
  await page.goto(`/dashboard/financial-traceability?document=${documentId}`);
  const optionsRequest = page.waitForRequest(request => {
    const url = new URL(request.url());
    return url.pathname.endsWith("/accounting/account-options");
  });
  await page.getByRole("combobox", { name: "Seleccionar cuenta contable", exact: true }).last().click();
  const params = new URL((await optionsRequest).url()).searchParams;
  expect(params.has("voucherDate")).toBe(false);
  expect(params.get("page")).toBe("1");
  await page.keyboard.press("Escape");
  const send = page.getByRole("button", { name: "Guardar comprobante", exact: true });
  await send.click();
  await expect(page.getByRole("alert").filter({ hasText: "Se perdió la respuesta" })).toBeVisible();
  await expect(page.getByText("Comprobante contabilizado.")).toHaveCount(0);
  expect(attempts).toHaveLength(1);
  await mockVoucherList(page, () => draft);
  await send.click();
  await expect(page.getByRole("cell", { name: "Procesando", exact: true })).toBeVisible();
  await page.getByRole("button", { name: "Ver documento", exact: true }).click();
  const refresh = page.getByRole("button", { name: "Actualizar estado", exact: true });
  const retry = page.getByRole("button", { name: "Reintentar contabilización", exact: true });
  await expect(refresh).toBeVisible();
  await expect(retry).toHaveCount(0);
  await expect(page.getByText("Comprobante contabilizado.")).toHaveCount(0);
  await expect(page.getByLabel("Descripción", { exact: true })).toBeDisabled();
  expect(attempts).toHaveLength(2);
  expect(attempts[1]).toEqual(attempts[0]);
  expect(attempts[0].body).toEqual({ rowVersion: scenario.draft.rowVersion });
  expect(reads).toBe(1);

  draft = { ...draft, row: { ...draft.row, errorCode: "TechnicalProcessingFailure",
    errorMessage: "El motor informó un fallo técnico." } };
  await refresh.click();
  await expect(retry).toBeVisible();
  draft = { ...draft, status: "Posted", row: { ...draft.row, status: "Posted",
    errorCode: null, errorMessage: null, entryNumber: "ASI-0000000001" } };
  await refresh.click();
  await expect(page.getByText("Comprobante contabilizado.")).toBeVisible();
  await expect(retry).toHaveCount(0);
  expect(reads).toBe(3);
});
