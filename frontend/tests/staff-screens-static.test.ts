import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync, readdirSync } from "node:fs";
import { join } from "node:path";

// J11 steps 3-5 as one sweep over every module. The lists below are known gaps (ratchets): a new screen that does the same fails,
// and fixing a listed one forces its line to be removed here.
const files = (dir: string): string[] => readdirSync(dir, { withFileTypes: true })
  .flatMap(entry => entry.isDirectory() ? files(join(dir, entry.name)) : /\.tsx$/.test(entry.name) ? [join(dir, entry.name).replaceAll("\\", "/")] : []);
const modules = files("src/modules").map(path => ({ path, text: readFileSync(path, "utf8") }));
const found = (pattern: RegExp) => modules.flatMap(({ path, text }) => [...text.matchAll(pattern)].map(match => `${path.replace("src/modules/", "")}: ${match[0]}`)).sort();

// Step 4: a decision is confirmed inside its own review panel on the page, never in a pop-up or browser confirm.
test("no screen confirms a decision in a modal dialog or window.confirm", () => {
  assert.deepEqual(found(/showModal|window\.confirm|role="(?:alert)?dialog"|<dialog/g), [
    "catalog/BuyerCatalog.tsx: <dialog", "catalog/BuyerCatalog.tsx: showModal", // product detail sheet, not a decision
    "ordering/OrderCommercialPolicyWorkspace.tsx: window.confirm", // leave-with-unsaved-changes guard, not a decision
  ]);
});

// Step 3: records are picked by number, name or code. Known gaps where staff still type an internal id (file: label).
test("staff do not type internal ids to pick a record, except the listed gaps", () => {
  assert.deepEqual(found(/<label[^>]*>[^<{]*\b(?:ID|Id|Nomor ID)\b[^<{]*</g), [
    "fulfillment/CaseWorkspace.tsx: <label>Nomor ID invoice<",
    "fulfillment/RefundPayoutPanel.tsx: <label>ID penerimaan retur yang lebih lama untuk refund<",
    "fulfillment/RefundSettlementPanel.tsx: <label>ID impor mutasi bank untuk debit refund<",
    "fulfillment/RefundSettlementPanel.tsx: <label>ID pencatatan refund<",
    "fulfillment/ReturnFinancialApprovalPanel.tsx: <label>ID penerimaan retur yang lebih lama<",
  ]);
});

// Step 5: a status shown to people goes through the shared status labels, never the stored code. Known gap (file: expression).
test("no screen prints a stored status code as text, except the listed gap", () => {
  assert.deepEqual(found(/\$\{item\.status\}|>\{\w+\.(?:status|state)\}</g), [
    "administration/AccessHistory.tsx: ${item.status}",
  ]);
});
