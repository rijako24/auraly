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

test("restaurant order entry survives consuming the recovery URL and refreshing", () => {
  const start = new URL(buildOrderRecoveryUrl("order-1", "RestaurantBar"), "https://dev.auraly.test").href;
  assert.equal(isOrderRecoveryWorkspace(start), true);
  const consumed = consumeOrderRecoveryUrl(start, true);
  assert.deepEqual(consumed, { orderId: "order-1", nextUrl: "/pos/restaurant/pedidos?workspace=orders" });
  assert.equal(isOrderRecoveryWorkspace(new URL(consumed.nextUrl, start).href), true);
  assert.equal(isOrderRecoveryWorkspace("https://dev.auraly.test/pos"), false);
  assert.equal(isOrderRecoveryWorkspace("https://dev.auraly.test/pos?workspace=change"), false);
});

test("recovers sales and store orders in the normal POS for their selected site", () => {
  for (const mode of ["DirectSale", "Store"] as const) {
    assert.equal(buildOrderRecoveryUrl("order-1", mode), "/pos?recoverOrder=order-1");
  }
});
