import assert from "node:assert/strict";
import test from "node:test";

import { buildOrderRecoveryUrl, consumeOrderRecoveryUrl, isOrderRecoveryWorkspace } from "./pos-order-recovery-url";

test("consumes a recovery request once and preserves unrelated navigation state", () => {
  assert.deepEqual(
    consumeOrderRecoveryUrl("https://dev.auraly.test/pos?recoverOrder=order-1&panel=orders#sale"),
    { orderId: "order-1", nextUrl: "/pos?panel=orders#sale" },
  );
});

test("returns no recovery when the URL does not request one", () => {
  assert.deepEqual(
    consumeOrderRecoveryUrl("https://dev.auraly.test/pos?panel=orders"),
    { orderId: null, nextUrl: "/pos?panel=orders" },
  );
});

test("sales and store orders open in their regular POS and consume the URL once", () => {
  const start = new URL(buildOrderRecoveryUrl("order-1"), "https://dev.auraly.test").href;
  assert.equal(isOrderRecoveryWorkspace(start), true);
  assert.deepEqual(consumeOrderRecoveryUrl(start), { orderId: "order-1", nextUrl: "/pos" });
  assert.equal(isOrderRecoveryWorkspace("https://dev.auraly.test/pos"), false);
  assert.equal(isOrderRecoveryWorkspace("https://dev.auraly.test/pos?workspace=change"), false);
});

test("the removed restaurant workspace flag does not start POS order recovery", () => {
  const url = "https://dev.auraly.test/pos?workspace=orders";
  assert.equal(isOrderRecoveryWorkspace(url), false);
});
