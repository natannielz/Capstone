import { test } from "node:test";
import assert from "node:assert/strict";
import { parseWorkSummary, visibleWorkItems, workAgeText, workCountText, workDueText } from "../src/modules/identity/work-summary-client";

const now = Date.parse("2026-10-20T10:00:00Z");
const item = { key: "billing.payment-reviews", area: "finance", label: "Bukti pembayaran menunggu pemeriksaan", href: "/billing/payment-reviews",
  count: 3, hasMore: false, oldestAt: "2026-10-20T08:00:00Z", dueOn: null, unavailable: false };

test("waiting age reads naturally in Bahasa Indonesia", () => {
  assert.equal(workAgeText("2026-10-20T09:59:30Z", now), "menunggu kurang dari 1 menit");
  assert.equal(workAgeText("2026-10-20T09:55:00Z", now), "menunggu sejak 5 menit");
  assert.equal(workAgeText("2026-10-20T08:00:00Z", now), "menunggu sejak 2 jam");
  assert.equal(workAgeText("2026-10-17T10:00:00Z", now), "menunggu sejak 3 hari");
  assert.equal(workAgeText(null, now), "");
});

test("counts show a plus only when more pages exist", () => {
  assert.equal(workCountText(3, false), "3");
  assert.equal(workCountText(25, true), "25+");
  assert.equal(workCountText(1000, false), "1.000");
});

test("the summary parser accepts the contract and refuses unexpected shapes or destinations", () => {
  const parsed = parseWorkSummary({ items: [item], observedAt: "2026-10-20T10:00:00Z" });
  assert.equal(parsed.items[0].label, item.label);
  assert.throws(() => parseWorkSummary({ items: [{ ...item, extra: true }], observedAt: "2026-10-20T10:00:00Z" }));
  assert.throws(() => parseWorkSummary({ items: [{ ...item, href: "https://elsewhere.example/" }], observedAt: "2026-10-20T10:00:00Z" }), "only app-relative paths");
  assert.throws(() => parseWorkSummary({ items: [{ ...item, count: -1 }], observedAt: "2026-10-20T10:00:00Z" }));
  assert.throws(() => parseWorkSummary({ items: [], observedAt: "kemarin" }));
});

// Only part of a queue was counted: the age is a lower bound and an empty first page is "to be checked", never "nothing waiting".
test("partial counts say so: at-least ages and a to-be-checked state", () => {
  assert.equal(workAgeText("2026-10-20T08:00:00Z", now, true), "menunggu setidaknya 2 jam");
  assert.equal(workAgeText("2026-10-20T09:59:30Z", now, true), "menunggu kurang dari 1 menit");
  assert.equal(workCountText(0, true), "Perlu diperiksa");
});

test("protocol-relative destinations are refused", () => {
  for (const href of ["//2130706433", "//localhost/x", "/\evil.example"])
    assert.throws(() => parseWorkSummary({ items: [{ ...item, href }], observedAt: "2026-10-20T10:00:00Z" }), href);
});

test("items whose workspace is not in the actor's navigation are dropped", () => {
  const hidden = { ...item, key: "fulfillment.dispatches", href: "/fulfillment/dispatches" };
  assert.deepEqual(visibleWorkItems([item, hidden], ["payment.review.read", "invoice.read"]).map(entry => entry.key), ["billing.payment-reviews"]);
  assert.deepEqual(visibleWorkItems([item, hidden], ["payment.review.read", "invoice.read", "shipment.dispatch", "shipment.assign"]).map(entry => entry.key),
    ["billing.payment-reviews", "fulfillment.dispatches"]);
});

// Lateness is written out, so it never depends on colour. 2026-10-20 10:00 UTC is 17:00 on 20 Oct in Jakarta.
test("a stored deadline reads as a date plus how late or how many days are left", () => {
  const observed = "2026-10-20T10:00:00Z";
  assert.equal(workDueText(null, observed), "");
  assert.equal(workDueText("2026-10-18", observed), "Tenggat 18 Okt 2026, terlambat 2 hari");
  assert.equal(workDueText("2026-10-20", observed), "Tenggat 20 Okt 2026, jatuh tempo hari ini");
  assert.equal(workDueText("2026-10-24", observed), "Tenggat 24 Okt 2026, sisa 4 hari");
  assert.equal(workDueText("2026-10-24", observed, true), "Tenggat 24 Okt 2026 atau lebih awal, sisa paling banyak 4 hari");
  assert.equal(workDueText("2026-10-19", "2026-10-20T20:00:00Z"), "Tenggat 19 Okt 2026, terlambat 2 hari", "after 17:00 UTC it is already the next day in Jakarta");
});
