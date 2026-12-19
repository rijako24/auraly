import assert from "node:assert/strict";
import test from "node:test";

import {
  createApprovalRefresh,
  dashboardSynchronizationStream,
  shouldMaintainApprovalRealtimeConnection,
} from "./pos-approval-synchronization";

test("coalesces approvals received during a read into one follow-up read", async () => {
  let reads = 0;
  let releaseFirstRead!: () => void;
  const firstRead = new Promise<void>((resolve) => { releaseFirstRead = resolve; });
  const refresh = createApprovalRefresh(async () => {
    reads++;
    if (reads === 1) await firstRead;
  });
  const completion = refresh.notify();
  await Promise.all([refresh.notify(), refresh.notify(), refresh.notify()]);
  assert.equal(reads, 1);
  releaseFirstRead();
  await completion;
  assert.equal(reads, 2);
});

test("closing the approval dialog cancels its pending follow-up read", async () => {
  let reads = 0;
  let releaseRead!: () => void;
  const reading = new Promise<void>((resolve) => { releaseRead = resolve; });
  const refresh = createApprovalRefresh(async () => {
    reads++;
    await reading;
  });
  const completion = refresh.notify();
  await refresh.notify();
  refresh.dispose();
  releaseRead();
  await completion;
  assert.equal(reads, 1);
});

test("recognizes the PascalCase invalidation emitted by the API", () => {
  assert.equal(dashboardSynchronizationStream(JSON.stringify({
    type: "message",
    data: { Stream: "Approvals", NotificationId: "approval-1" },
  })), "Approvals");
});

test("recognizes string and camelCase payloads without treating protocol frames as approvals", () => {
  assert.equal(dashboardSynchronizationStream(JSON.stringify({
    type: "message",
    data: JSON.stringify({ stream: "Approvals" }),
  })), "Approvals");
  assert.equal(dashboardSynchronizationStream(JSON.stringify({ type: "system", event: "connected" })), null);
  assert.equal(dashboardSynchronizationStream("not-json"), null);
});

test("keeps realtime presence only while the approval app is visible", () => {
  assert.equal(shouldMaintainApprovalRealtimeConnection("visible"), true);
  assert.equal(shouldMaintainApprovalRealtimeConnection("hidden"), false);
});

test("solo entrega avisos de compras de la empresa y sede activas", () => {
  const scope = { tenantId: "empresa", businessId: "sede" };
  const message = (data: unknown) => JSON.stringify({ type: "message", data });
  const voucher = { stream: "ManualVouchers", ...scope };
  assert.equal(dashboardSynchronizationStream(message(voucher), scope), "ManualVouchers");
  assert.equal(dashboardSynchronizationStream(message(voucher), { ...scope, tenantId: "another" }), null);
  assert.equal(dashboardSynchronizationStream(message(voucher), { ...scope, businessId: "another" }), null);
  const receipt = { stream: "GoodsReceipts", ...scope };
  assert.equal(dashboardSynchronizationStream(message(JSON.stringify(receipt)), scope), "GoodsReceipts");
  assert.equal(dashboardSynchronizationStream(message(receipt)), null);
  assert.equal(dashboardSynchronizationStream(message({ ...receipt, tenantId: "otra" }), scope), null);
  assert.equal(dashboardSynchronizationStream(message({ ...receipt, businessId: "otra" }), scope), null);
  assert.equal(dashboardSynchronizationStream(message({ stream: "GoodsReceipts" }), scope), null);
});
