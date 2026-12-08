import { sellerOrdersApi, type SellerOrderResult } from "@/services/api/seller-orders";
import { buildPosOrderUpdateLines } from "@/services/orders/pos-order-update-lines";
import type { PosDraft } from "@/services/pos/pos-edge-client";

export type PosOrderSaveContext = {
  businessId: string;
  warehouseId: string;
  workSessionId: string;
};

export async function savePosDraftAsOrder(
  context: PosOrderSaveContext,
  draft: PosDraft,
  idempotencyKey: string,
): Promise<SellerOrderResult> {
  if (draft.charges?.length)
    throw new Error("Los cargos se guardan al facturar. Quita los cargos antes de guardar el pedido para evitar perderlos.");
  if (!draft.lines.length)
    throw new Error("Agrega al menos un producto antes de guardar el pedido.");

  const lines = buildPosOrderUpdateLines(draft.lines);
  if (draft.sourceOrderId)
    return sellerOrdersApi.update(draft.sourceOrderId, {
        sellerId: draft.sellerId,
        customerId: draft.customerId,
        partySiteId: draft.customerPartySiteId ?? null,
        notes: draft.observation ?? null,
        idempotencyKey,
        lines,
        workSessionId: context.workSessionId,
        orderRecoveryClaimId: draft.orderRecoveryClaimId,
      });
  if (!draft.customerId)
    throw new Error("Selecciona un cliente antes de guardar el pedido.");
  if (!draft.customerPartySiteId)
    throw new Error("Selecciona la sede del cliente antes de guardar el pedido.");
  return sellerOrdersApi.create({
        sellerId: draft.sellerId,
        businessId: context.businessId,
        warehouseId: context.warehouseId,
        customerId: draft.customerId,
        partySiteId: draft.customerPartySiteId,
        routeId: null,
        routeStopId: null,
        capturedOffline: false,
        notes: draft.observation ?? null,
        idempotencyKey,
        lines,
      });
}
