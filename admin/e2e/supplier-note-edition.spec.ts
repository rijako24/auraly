import { expect, test } from "@playwright/test";
import { financialVoucherScenario, installFinancialVoucherContext } from "./support/financial-voucher";
import type { ConfirmPurchaseReturnRequest } from "../src/services/api/purchase-returns";

for (const width of [390, 820, 1440]) {
  test(`edita notas crédito del proveedor sin duplicar cantidades y conserva el proveedor (${width})`, async ({ page, baseURL }, info) => {
    await page.setViewportSize({ width, height: width === 820 ? 1024 : 870 });
    const context = financialVoucherScenario();
    context.user.permissions.push("purchasing.purchase-returns.read", "purchasing.purchase-returns.create",
      "purchasing.purchase-returns.confirm", "inventory.reasons.manage");
    await installFinancialVoucherContext(page, baseURL!, context);
    const first = { returnId: context.documentId, documentNumber: "DCP00-000001", supplierName: "Proveedor local",
      originalGoodsReceiptId: context.positionId, totalAmount: 23800, posted: true, isFiscal: false, returnedAt: "2026-08-02T12:00:00Z" };
    const second = { ...first, returnId: context.businessId, documentNumber: "DCP00-000002", originalGoodsReceiptId: null, totalAmount: 55000 };
    const requests: ConfirmPurchaseReturnRequest[] = [];
    await page.route("**/api/**", async route => {
      const { pathname } = new URL(route.request().url());
      const send = (json: unknown) => route.fulfill({ json });
      if (pathname.endsWith("/v1/reasons")) return send([{ inventoryReasonId: "1", code: "QualityIssue", name: "Calidad" }]);
      if (pathname.endsWith("/purchase-returns/receipts")) return send({ items: [], page: 1, pageSize: 25, totalCount: 0, totalPages: 0 });
      if (pathname.endsWith("/purchase-returns/notes")) return send({ items: [first, second, { ...second, returnId: context.tenantId,
        isFiscal: true, documentNumber: "DIAN-03" }], page: 1, pageSize: 25, totalCount: 3 });
      if (pathname.endsWith(`/notes/${first.returnId}`)) return send({ reasonCode: "QualityIssue", notes: "Original",
        lines: [{ originalLineNumber: 1, quantity: 4 }] });
      if (pathname.endsWith(`/notes/${second.returnId}`)) return send({ reasonCode: "QualityIssue", notes: "Descuento",
        lines: [], discount: { supplierId: context.tenantId, partySiteId: context.positionId,
          accountId: context.documentId, costCenterId: context.businessId, amount: 55000 } });
      if (pathname.endsWith(`/receipts/${context.positionId}`)) return send({ goodsReceiptId: context.positionId,
        documentNumber: "REC-123", warehouseName: "Principal", supplierName: "Proveedor local", grandTotal: 59500,
        receivedAt: "2026-08-01T12:00:00Z", lines: [{ originalLineNumber: 1, productId: context.positionId,
          description: "Producto A", receivedQuantity: 10, returnedQuantity: 6, availableQuantity: 4, unitCost: 5000, lineTotal: 59500 }] });
      if (pathname.endsWith("/purchase-returns/confirm")) {
        requests.push(route.request().postDataJSON());
        return send({ documentNumber: "DCP00-000003", status: "Accepted" });
      }
      if (pathname.endsWith("/account-options")) return send({items:[
        {accountId:context.documentId,code:"530505",name:"Descuentos",accountType:"Expense",isActive:true,allowsPosting:true}
      ],page:1,pageSize:1,totalCount:1,totalPages:1});
      if (pathname.endsWith("/site-options")) return send({items:[
        {partySiteId:context.positionId,roleId:context.tenantId,displayName:first.supplierName,siteName:"Principal",identification:"123"}
      ],page:1,pageSize:1,totalCount:1,totalPages:1});
      if (pathname.includes("/cost-center")) return send({items:[
        {costCenterId:context.businessId,code:"01",name:"Principal",isActive:true}
      ],page:1,pageSize:1,totalCount:1,totalPages:1});
      await route.fallback();
    });
    await page.goto("/dashboard/purchasing/purchase-returns");
    await page.getByRole("button", { name: "Notas crédito", exact: true }).click();
    const edit = page.getByRole("button", { name: "Editar nota" });
    await expect(edit).toHaveCount(2);
    await edit.first().click();
    const dialog = page.getByRole("dialog");
    const save = dialog.getByRole("button", { name: "Guardar corrección" });
    const quantity = dialog.getByLabel("Cantidad a devolver de Producto A");
    await expect(quantity).toHaveValue("4");
    const bounds = await quantity.boundingBox();
    expect(bounds).not.toBeNull();
    expect(bounds!.x + bounds!.width).toBeLessThanOrEqual(width);
    await quantity.fill("9");
    await save.click();
    await expect(page.getByText(/supera el saldo disponible/)).toBeVisible();
    expect(requests).toHaveLength(0);
    await quantity.fill("8");
    await page.screenshot({ path: info.outputPath("unidades.png") });
    await save.click();
    await expect(dialog).toHaveCount(0);
    expect(requests[0]).toMatchObject({ replacesReturnId: first.returnId, originalGoodsReceiptId: context.positionId,
      lines: [{ originalLineNumber: 1, quantity: 8 }] });
    await edit.last().click();
    await dialog.getByLabel("Valor del descuento", { exact: true }).fill("27000");
    await page.screenshot({ path: info.outputPath("descuento.png") });
    await save.click();
    await expect(dialog).toHaveCount(0);
    expect(requests[1]).toMatchObject({ replacesReturnId: second.returnId, originalGoodsReceiptId: null, lines: [],
      discount: { amount: 27000, supplierId: context.tenantId, accountId: context.documentId, costCenterId: context.businessId } });
  });
}
