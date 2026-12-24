import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync, readdirSync } from "node:fs";
import { join } from "node:path";

// J11 steps 3-5 as one sweep over every module. A screen that does the same as a known gap fails here.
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

// Step 3: records are picked by number, name or code, never by typing an internal id.
test("staff do not type internal ids to pick a record", () => {
  assert.deepEqual(found(/<label[^>]*>[^<{]*\b(?:ID|Id|Nomor ID)\b[^<{]*</g), []);
});

// Step 3: people, units and internal records are picked from a list by name. Typing their stored reference is what this catches:
// a label that asks for the reference of an account, unit or internal record, or an input shaped like a stored 19-digit id.
// Outside references (bank, transfer, supplier document numbers, invitation codes) are typed on purpose and do not match.
test("staff do not type the reference of a person, unit or internal record", () => {
  const internal = "akun|subjek|organisasi|cabang|divisi|toko|kanal|gudang|keanggotaan|izin|penerima|sumber stok|sumber semula|alokasi|pengajuan|penghentian";
  assert.deepEqual(found(new RegExp(`(?:<label[^>]*>|<span[^>]*>|label=\\{?["'\`])(?:Referensi|Nomor) (?:(?:${internal})\\b|\\$\\{)[^<"'\`]*`, "g")), [
    // Typed fallback for accounts without access to the source and proposal lists (they type the number on the request); accounts with access only see the pickers.
    "inventory/StockSourceChooser.tsx: <span id={uid + 'f'}>Referensi alokasi{suffix}", "inventory/StockSourceChooser.tsx: <span id={uid + 'f'}>Referensi pengajuan",
    // The supplier's account in the outside source system, copied from that system: an outside reference, not a record of ours.
    "procurement/SupplierWorkspace.tsx: label=\"Referensi akun sumber",
  ].sort());
});

test("access screens pick people and units by name", () => {
  const access = modules.filter(({ path }) => /administration\/(?:AccessAdministration|AccessHistory|TemporaryDelegation)\.tsx$/.test(path));
  assert.equal(access.length, 3);
  for (const { path, text } of access) assert.doesNotMatch(text, /inputMode="numeric"|maxLength=\{19\}|validReference\(/, path);
});

// Step 5: a status shown to people goes through the shared status labels, never the stored code.
test("no screen prints a stored status code as text", () => {
  assert.deepEqual(found(/\$\{item\.status\}|>\{\w+\.(?:status|state)\}</g), []);
});
