"use client";

import { Suspense, useEffect, useMemo, useState } from "react";
import { useRouter, useSearchParams } from "next/navigation";

import { OrdersWorkspace } from "@/components/orders/orders-workspace";
import { PageError } from "@/components/ui/page-error";
import { PageLoading } from "@/components/ui/page-loading";
import {
  loadCommerceOrder,
  loadCommerceOrders,
  cancelCommerceOrder,
  retryCommerceOrderEmission,
  acceptCommerceRestaurantOrder,
  updateCommerceRestaurantQuantities,
  releaseOccupiedCommerceOrder,
  type CommerceOrderDetail,
} from "@/services/orders/commerce-orders-client";
import {
  loadSalesWorkspaceOptions,
  OnlinePosClient,
  rememberedSalesWorkspaceKey,
  salesWorkspaceKey,
  selectSalesWorkspace,
  type SalesWorkspaceOption,
} from "@/services/pos/online-pos-client";
import { useAuthStore } from "@/stores/auth-store";
import { useTenantContextStore } from "@/stores/tenant-context-store";
import { useBusinessContextStore } from "@/stores/business-context-store";
import { routesApi, type SalesRouteListItem } from "@/services/api/routes";
import { tenantsApi } from "@/services/api/tenants";
import { PosPrinterDialog } from "@/app/(pos)/pos/pos-printer-dialog";
import { buildOrderRecoveryUrl } from "@/app/(pos)/pos/pos-order-recovery-url";
import { PosEdgeClient, readEdgeTokenFromLaunch, readEdgeUserSession } from "@/services/pos/pos-edge-client";
import { sellerOrdersApi } from "@/services/api/seller-orders";
import { resolvePosExecutionMode } from "@/services/pos/pos-launch-session";
import { SellerOrderCaptureDialog } from "@/components/orders/seller-order-capture-dialog";

export default function OrdersPage() {
  return <Suspense fallback={<PageLoading />}><OrdersPageRoute /></Suspense>;
}

function OrdersPageRoute() {
  const params = useSearchParams();
  const orderId = params.get("orderId")?.toLowerCase();
  const tenantId = params.get("tenantId")?.toLowerCase();
  const businessId = params.get("businessId")?.toLowerCase();
  const tenants = useTenantContextStore(state => state.tenants);
  const activeTenant = useTenantContextStore(state => state.selectedTenantId);
  const businessesLoaded = useBusinessContextStore(state => state.isLoaded);
  const businesses = useBusinessContextStore(state => state.businesses);
  const activeBusiness = useBusinessContextStore(state => state.selectedBusinessId);
  const [focus, setFocus] = useState<{ orderId: string; businessId: string } | null>(null);
  const guid = /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/;
  const valid = !!orderId && !!tenantId && !!businessId &&
    [orderId, tenantId, businessId].every(id => guid.test(id));
  const tenantAllowed = valid && tenants.some(tenant => tenant.tenantId === tenantId);
  const businessAllowed = tenantAllowed && businesses.some(business =>
    business.tenantId === tenantId && business.businessId === businessId);

  useEffect(() => {
    if (!orderId || !tenantId || !businessId || !tenantAllowed) return;
    if (activeTenant !== tenantId) {
      useBusinessContextStore.getState().clearForTenantChange();
      useAuthStore.getState().setExecutionAccess([], []);
      useTenantContextStore.getState().selectTenant(tenantId);
      return;
    }
    if (!businessesLoaded || !businessAllowed) return;
    if (activeBusiness !== businessId) {
      useAuthStore.getState().setExecutionAccess([], []);
      useBusinessContextStore.getState().selectBusiness(businessId);
      return;
    }
    setFocus({ orderId, businessId });
    const currentUrl = new URL(window.location.href);
    for (const name of ["orderId", "tenantId", "businessId"]) currentUrl.searchParams.delete(name);
    window.history.replaceState(null, "", currentUrl);
  }, [activeBusiness, activeTenant, businessAllowed, businessId, businessesLoaded,
    orderId, tenantAllowed, tenantId]);

  if (orderId && (!tenantAllowed || (activeTenant === tenantId && businessesLoaded && !businessAllowed)))
    return <PageError message="El pedido no está disponible para las sedes de tu usuario." />;
  if (orderId) return <PageLoading />;
  return <OrdersPageContent initialOrderId={focus?.businessId === activeBusiness ? focus.orderId : undefined} />;
}

function OrdersPageContent({ initialOrderId }: { initialOrderId?: string }) {
  const router = useRouter();
  const user = useAuthStore((state) => state.user);
  const userId = user?.userId;
  const tenantName = useTenantContextStore((state) =>
    state.tenants.find((tenant) => tenant.tenantId === state.selectedTenantId)?.name ?? null);
  const businessId = useBusinessContextStore((state) => state.selectedBusinessId);
  const [workspaces, setWorkspaces] = useState<SalesWorkspaceOption[]>([]);
  const [workspaceError, setWorkspaceError] = useState<string | null>(null);
  const [routeOptions, setRouteOptions] = useState<SalesRouteListItem[]>([]);
  const [printerOpen, setPrinterOpen] = useState(false);
  const [editingOrder, setEditingOrder] = useState<CommerceOrderDetail | null>(null);
  const [ordersRevision, setOrdersRevision] = useState(0);
  const [printerClient, setPrinterClient] = useState<PosEdgeClient | null>();
  const [installedHealth, setInstalledHealth] = useState<Awaited<ReturnType<PosEdgeClient["health"]>> | null>(null);
  useEffect(() => {
    const token = readEdgeTokenFromLaunch();
    setPrinterClient(token ? new PosEdgeClient(token, readEdgeUserSession()) : null);
  }, []);
  const [preparedPrintBranding, setPreparedPrintBranding] = useState<boolean | null>(null);
  useEffect(() => {
    if (!businessId || !userId || printerClient === undefined) return;
    let active = true;
    setPreparedPrintBranding(printerClient ? null : false);
    const prepare = async () => {
      if (printerClient) {
        const health = await printerClient.health().catch(() => null);
        if (!active) return;
        setInstalledHealth(health);
        if (resolvePosExecutionMode(true, health) === "edge" &&
            health?.businessId === businessId) {
          setPreparedPrintBranding(true);
          return;
        }
        setPreparedPrintBranding(false);
      }
      tenantsApi.preparePrintBrandingForWorkspaceEntry();
    };
    // Let a replaced effect cancel before starting the shared brand request.
    void Promise.resolve().then(() => { if (active) return prepare(); });
    return () => { active = false; };
  }, [businessId, userId, printerClient]);
  useEffect(() => {
    let active = true;
    void loadSalesWorkspaceOptions()
      .then((values) => {
        if (active)
          setWorkspaces(values.filter((option) => option.businessId === businessId));
      })
      .catch((error) => {
        if (active)
          setWorkspaceError(
            error instanceof Error
              ? error.message
              : "No fue posible consultar las sedes y bodegas disponibles.",
          );
      });
    return () => {
      active = false;
    };
  }, [businessId]);

  useEffect(() => {
    let active = true;
    void routesApi.page({ page: 1, pageSize: 100, isActive: true })
      .then((value) => { if (active) setRouteOptions(value.items); })
      .catch(() => { if (active) setRouteOptions([]); });
    return () => { active = false; };
  }, [businessId]);

  const workspace = useMemo(() => {
    if (installedHealth && resolvePosExecutionMode(true, installedHealth) === "edge") {
      const enrolled = workspaces.find(option => option.businessId === installedHealth.businessId &&
        option.warehouseId === installedHealth.warehouseId);
      if (enrolled) return enrolled;
    }
    const remembered = rememberedSalesWorkspaceKey();
    return (
      workspaces.find(
        (option) =>
          salesWorkspaceKey(option.businessId, option.warehouseId) === remembered,
      ) ?? workspaces[0] ?? null
    );
  }, [installedHealth, workspaces]);
  const editingWorkspace = useMemo(
    () => editingOrder?.warehouseId
      ? workspaces.find((option) => option.warehouseId === editingOrder.warehouseId) ?? workspace
      : workspace,
    [editingOrder?.warehouseId, workspace, workspaces],
  );

  function enrolledOrderClient() {
    if (!printerClient) return null;
    if (!installedHealth)
      throw new Error("No fue posible consultar el turno de la aplicación instalada. Verifica que Auraly esté abierto.");
    if (resolvePosExecutionMode(true, installedHealth) !== "edge") return null;
    if (!installedHealth.workSessionId || installedHealth.userId !== user?.userId ||
        installedHealth.businessId !== workspace?.businessId || installedHealth.warehouseId !== workspace?.warehouseId)
      throw new Error("Abre el turno de la bodega en la caja enrolada con tu usuario para trabajar con estos pedidos.");
    return printerClient;
  }

  async function orderBillingClient(option: SalesWorkspaceOption, cashier: NonNullable<typeof user>) {
    return enrolledOrderClient() ?? new OnlinePosClient(
      await selectSalesWorkspace(option),
      cashier.userId,
      `${cashier.firstName} ${cashier.lastName}`.trim() || cashier.username,
      readEdgeTokenFromLaunch(),
      preparedPrintBranding === true,
      tenantName,
    );
  }

  if (!businessId)
    return <PageError message="Selecciona una sede para consultar sus pedidos." />;

  return (
    <div className="space-y-6">
      <header className="flex flex-col justify-between gap-3 sm:flex-row sm:items-end">
        <div>
          <h1 className="text-2xl font-semibold tracking-tight">Pedidos</h1>
          <p className="text-muted-foreground">
            Consulta los pedidos y llévalos a caja cuando estén disponibles.
          </p>
        </div>
      </header>
      {workspaceError && (
        <div className="rounded-xl border border-amber-200 bg-amber-50 px-4 py-3 text-sm text-amber-900">
          {workspaceError}
        </div>
      )}
      <OrdersWorkspace
        key={ordersRevision}
        showHeader={false}
        initialStatus="Available,PendingRestaurantAcceptance,InReview,RestaurantPreparing,RestaurantReadyForDelivery"
        initialOrderId={initialOrderId}
        routeOptions={routeOptions.map((route) => ({ routeId: route.routeId, name: route.name }))}
        loadPage={loadCommerceOrders}
        loadDetail={loadCommerceOrder}
        onAcceptRestaurantOrder={user?.permissions?.includes("orders.review") ? acceptCommerceRestaurantOrder : undefined}
        onUpdateRestaurantQuantities={user?.permissions?.includes("orders.update") ? updateCommerceRestaurantQuantities : undefined}
        onReleaseOccupiedOrder={user?.permissions?.includes("orders.recovery.release") ? releaseOccupiedCommerceOrder : undefined}
        onRetryEmission={async (orderId) => {
          await retryCommerceOrderEmission(orderId);
        }}
        onCancelOrder={user?.permissions?.includes("orders.cancel") ? async (order) => {
          await cancelCommerceOrder(order.orderId);
        } : undefined}
        onConfirmReview={user?.permissions?.includes("orders.review") ? async (order, lines) => {
          if (!order.customerId || !order.partySiteId)
            throw new Error("El pedido no conserva un cliente y una sede válidos.");
          await sellerOrdersApi.update(order.orderId, {
            customerId: order.customerId,
            partySiteId: order.partySiteId,
            notes: order.notes,
            idempotencyKey: crypto.randomUUID(),
            lines,
          });
        } : undefined}
        onEditOrder={user?.permissions?.includes("orders.update") ? setEditingOrder : undefined}
        onPrintSelected={
          workspace && user && preparedPrintBranding !== null
            ? async (orders) => (await orderBillingClient(workspace, user)).printOrders(orders.map((order) => order.orderId))
            : undefined
        }
        onRecover={
          workspace && workspace.pointOfSaleMode !== "RestaurantBar" && user?.permissions?.includes("orders.recover")
            ? async (order) => {
                if (!enrolledOrderClient()) {
                  const context = await selectSalesWorkspace(workspace);
                  if (context.pointOfSaleMode === "RestaurantBar") throw new Error("Edita este pedido desde Pedidos.");
                }
                router.push(buildOrderRecoveryUrl(order.orderId));
              }
            : undefined
        }
        onInvoiceSelected={
          workspace && user && preparedPrintBranding !== null
            ? async (orders, documentType, paymentMethodCode, printAfterInvoice, idempotencyKey, onProgress, charges, paymentForm, paymentDetails) => {
                const client = await orderBillingClient(workspace, user);
                const response = await client.invoiceOrders(
                  orders.map((order) => order.orderId),
                  paymentMethodCode,
                  documentType,
                  paymentDetails?.paymentReference,
                  paymentDetails?.bankAccountId,
                  paymentDetails?.paymentNotes,
                  printAfterInvoice,
                  idempotencyKey,
                  onProgress,
                  false,
                  charges,
                  paymentForm,
                  paymentDetails,
                );
                return {
                  completedCount: response.completedCount,
                  failedCount: response.failedCount,
                  printError: response.printError,
                  creditValidationIssues: response.creditValidationIssues,
                  results: response.results,
                };
              }
            : undefined
        }
        onLoadInvoiceCharges={
          workspace && user && preparedPrintBranding !== null
            ? async (page) => (await orderBillingClient(workspace, user)).invoiceCharges(page)
            : undefined
        }
        onConfigurePrinting={() => setPrinterOpen(true)}
      />
      {printerOpen && (
        <PosPrinterDialog client={printerClient ?? null} onClose={() => setPrinterOpen(false)} />
      )}
      {editingOrder?.customerId && editingOrder.partySiteId && (editingOrder.warehouseId || editingWorkspace?.warehouseId) && (
        <SellerOrderCaptureDialog
          businessId={editingOrder.businessId}
          warehouseId={editingOrder.warehouseId ?? editingWorkspace!.warehouseId}
          route={null}
          stop={{
            routeStopId: `order-${editingOrder.orderId}`,
            customerId: editingOrder.customerId,
            partySiteId: editingOrder.partySiteId,
            sequence: 0,
            customerName: editingOrder.customerName ?? "Cliente",
            identification: editingOrder.customerIdentification,
            siteName: "Pedido comercial",
            addressLine: editingOrder.deliveryAddress ?? "",
            neighborhood: null,
            cityName: "",
            phone: editingOrder.customerPhone,
            googleMapsUrl: null,
            latitude: null,
            longitude: null,
            plannedVisitTime: null,
            visitNote: null,
            rowVersion: "",
          }}
          editing={editingOrder}
          allowsNegativeStockSales={editingWorkspace?.warehouseAllowsNegativeStockSales ?? false}
          onClose={() => setEditingOrder(null)}
          onCreated={async () => { setEditingOrder(null); setOrdersRevision((value) => value + 1); }}
        />
      )}
      {!workspace && (
        <p className="rounded-xl border border-slate-200 bg-slate-50 p-4 text-sm text-slate-600">
          Configura una sede y una bodega para recuperar o facturar pedidos desde esta vista.
        </p>
      )}
    </div>
  );
}
