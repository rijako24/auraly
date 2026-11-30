import type { CommerceOrderListItem } from "@/services/orders/commerce-orders-client";

export function captureRecoveryBlockedReason(lineCount: number): string | null {
  return lineCount > 0
    ? "La captura tiene productos. Termínala o vacíala antes de recuperar."
    : null;
}

type OrderAvailabilityInput = Pick<
  CommerceOrderListItem,
  "orderId" | "canInvoice" | "status" | "claim"
> & Partial<Pick<CommerceOrderListItem, "source">>;

export type OrderAvailability = {
  canUseInCurrentSession: boolean;
  canRecover: boolean;
  label: string;
  actionLabel: string;
  tone: "available" | "owned" | "claimed" | "invoiced" | "cancelled" | "neutral";
};

export function getOrderAvailability(
  order: OrderAvailabilityInput,
  activeOrderId?: string | null,
): OrderAvailability {
  if (activeOrderId === order.orderId) {
    return {
      canUseInCurrentSession: false,
      canRecover: false,
      label: "Ocupado",
      actionLabel: "Ocupado",
      tone: "owned",
    };
  }

  if (order.claim) {
    return order.claim.isOwnedByCurrentActor
      ? {
          canUseInCurrentSession: false,
          canRecover: false,
          label: "Ocupado",
          actionLabel: "Ocupado",
          tone: "owned",
        }
      : {
          canUseInCurrentSession: false,
          canRecover: false,
          label: "En proceso",
          actionLabel: "En proceso",
          tone: "claimed",
        };
  }

  if (order.status === "Available") {
    return {
      canUseInCurrentSession: order.canInvoice,
      canRecover: order.canInvoice,
      label: "Disponible",
      actionLabel: "Recuperar",
      tone: "available",
    };
  }
  if (order.status === "RestaurantPreparing") {
    return { canUseInCurrentSession: order.canInvoice, canRecover: order.canInvoice,
      label: "En preparación", actionLabel: "Recuperar", tone: "claimed" };
  }
  if (order.status === "RestaurantReadyForDelivery") {
    return { canUseInCurrentSession: order.canInvoice, canRecover: order.canInvoice,
      label: "Listo para entregar", actionLabel: "Recuperar", tone: "available" };
  }
  if (order.status === "Invoiced") {
    return { canUseInCurrentSession: false, canRecover: false, label: "Facturado", actionLabel: "Facturado", tone: "invoiced" };
  }
  if (order.status === "InReview") {
    return { canUseInCurrentSession: false, canRecover: order.source !== 3, label: "Requiere revisión", actionLabel: "Recuperar", tone: "claimed" };
  }
  if (order.status === "PendingRestaurantAcceptance") {
    return { canUseInCurrentSession: false, canRecover: false, label: "Por aceptar", actionLabel: "Por aceptar", tone: "neutral" };
  }
  if (order.status === "ProcessingEmission") {
    return { canUseInCurrentSession: false, canRecover: false, label: "Procesando emisión", actionLabel: "Procesando emisión", tone: "claimed" };
  }
  if (order.status === "EmissionFailed") {
    return { canUseInCurrentSession: false, canRecover: false, label: "Error de emisión", actionLabel: "Error de emisión", tone: "cancelled" };
  }
  if (order.status === "Cancelled") {
    return { canUseInCurrentSession: false, canRecover: false, label: "Cancelado", actionLabel: "Cancelado", tone: "cancelled" };
  }
  return {
    canUseInCurrentSession: false,
    canRecover: false,
    label: order.status,
    actionLabel: order.status,
    tone: "neutral",
  };
}
