// Opt-in fixture only. Never imported by the application or used as a deployment proxy.
// J13 steps 1 and 2: catalog clerk edits product, kemasan and base-unit content; codes and GTINs are validated per kemasan.
import assert from "node:assert/strict";
import http from "node:http";
import https from "node:https";
import net from "node:net";
import { mkdir } from "node:fs/promises";
import { join } from "node:path";
import { createRequire } from "node:module";
import next from "next";

const chunks = [];
for await (const chunk of process.stdin) chunks.push(chunk);
const config = JSON.parse(Buffer.concat(chunks).toString("utf8"));
assert.equal(process.versions.node.split(".")[0], "24");
const api = new URL(config.apiAddress), origin = new URL(config.origin), issuer = new URL(config.issuer);
assert.equal(api.protocol, "http:"); assert.equal(api.hostname, "127.0.0.1"); assert.ok(Number(api.port) > 0);
assert.equal(origin.href, "https://portal.unit-toko.co.id/"); assert.equal(issuer.href, "https://login.unit-toko.co.id/");
const loadBrowser = createRequire(config.playwrightPackage);
const browserPackage = loadBrowser(config.playwrightPackage);
assert.equal(browserPackage.name, "playwright"); assert.equal(browserPackage.version, "1.62.1");
const { chromium } = loadBrowser("playwright");
const browserChannel = process.env.UNITTOKO_BROWSER_CHANNEL ?? "chromium";
assert.ok(["chromium", "msedge"].includes(browserChannel));
const evidence = join(process.cwd(), "..", "tmp", "evidence", "J13");
const connections = new Set(), failures = [], checks = [], writes = [];
let browser, frontend, edge, tunnel;
const app = next({ dev: false, dir: process.cwd(), quiet: true });
function track(server) {
  server.on("connection", socket => { connections.add(socket); socket.on("close", () => connections.delete(socket)); });
  return server;
}
async function listen(server) {
  await new Promise((resolve, reject) => { server.once("error", reject); server.listen(0, "127.0.0.1", resolve); });
  return server.address().port;
}
function forward(req, res, port, isApi) {
  const headers = { ...req.headers, host: "127.0.0.1:" + port };
  for (const name of Object.keys(headers))
    if (name.startsWith("x-forwarded-") || name.startsWith("x-original-") || name === "forwarded" || name === "connection") delete headers[name];
  if (isApi) {
    // One exact trusted hop, based on the local listener, never on inbound forwarding headers.
    headers["x-forwarded-for"] = req.socket.remoteAddress;
    headers["x-forwarded-host"] = origin.host;
    headers["x-forwarded-proto"] = "https";
  }
  const upstream = http.request({ hostname: "127.0.0.1", port, path: req.url, method: req.method, headers }, response => {
    res.writeHead(response.statusCode ?? 502, response.headers); response.pipe(res);
  });
  upstream.on("error", () => { if (!res.headersSent) res.writeHead(502); res.end(); });
  req.on("aborted", () => upstream.destroy()); req.pipe(upstream);
}
async function check(name, action) { await action(); checks.push(name); console.log("PASS " + name); }
async function shot(page, name) { await mkdir(evidence, { recursive: true }); await page.screenshot({ path: join(evidence, name + ".png"), fullPage: true }); }

async function openFamily(page) {
  await page.goto(origin.origin + "/administration/catalog");
  const owner = page.getByLabel("Toko atau gudang pemilik katalog", { exact: true });
  await owner.locator("option").nth(1).waitFor({ state: "attached" });
  const options = await owner.locator("option").evaluateAll(rows => rows.filter(row => row.value).map(row => row.value));
  const shop = options.filter(value => JSON.parse(value).kind === "fulfillmentShop");
  assert.equal(shop.length, 1); await owner.selectOption(shop[0]);
  await page.getByRole("button").filter({ hasText: "Pensil authoring" }).click();
  await page.getByRole("heading", { name: "Varian kemasan" }).waitFor();
}
async function saveCommand(page, reason) {
  await page.getByLabel("Alasan perubahan", { exact: true }).fill(reason);
  await page.getByRole("button", { name: "Periksa sebelum menyimpan", exact: true }).click();
  await page.getByRole("heading", { name: "Periksa perubahan", exact: true }).waitFor();
  await page.getByRole("button", { name: "Konfirmasi dan simpan", exact: true }).click();
  await page.getByRole("status").filter({ hasText: "Perubahan tersimpan" }).waitFor();
}
async function fillVariant(page, v) {
  // A label that wraps a prefilled field also carries its value, so match the label text as a prefix.
  const set = (label, value) => page.getByLabel(new RegExp("^" + label)).fill(value);
  if (v.code) await set("Kode SKU", v.code);
  if (v.physical) await set("Identitas barang dasar", v.physical);
  await set("Nama kemasan", v.label);
  if (v.contents) { await page.getByRole("combobox", { name: "Jenis kemasan" }).selectOption("sealed"); await set("Isi unit dasar per kemasan", v.contents); await set("Kode unit dasar", "piece"); }
  await set("Minimum kemasan per pesanan", v.minimum); await set("Kelipatan jumlah kemasan", v.minimum);
}
const panel = page => page.getByRole("region", { name: "Kode barang dan GTIN", exact: true });
async function openCodes(page, code) {
  await openFamily(page); await page.getByRole("button", { name: "Kode dan GTIN " + code, exact: true }).click();
  await panel(page).getByRole("button", { name: "Muat kode terbaru", exact: true }).waitFor();
}
async function reviewGtin(page, raw) {
  await panel(page).getByRole("combobox", { name: /^Jenis kode/ }).selectOption("gtin");
  await panel(page).getByLabel(/^GTIN dari kemasan/).fill(raw);
  await panel(page).getByLabel(/^Referensi asal kode/).fill("Synthetic checked package label");
  await panel(page).getByLabel(/^Alasan pencatatan kode/).fill("Synthetic GTIN browser check");
  await panel(page).getByRole("button", { name: "Tinjau pencatatan kode", exact: true }).click();
}
const confirmation = page => panel(page).getByRole("region", { name: "Konfirmasi pencatatan kode", exact: true });

try {
  await app.prepare();
  const handle = app.getRequestHandler();
  frontend = track(http.createServer((req, res) => { void handle(req, res).catch(() => { res.statusCode = 500; res.end(); }); }));
  const frontendPort = await listen(frontend);
  edge = track(https.createServer({ pfx: Buffer.from(config.pfx, "base64"), passphrase: config.password }, (req, res) => {
    if (req.headers.host === issuer.host && req.method === "GET") {
      const url = new URL(req.url, issuer);
      if (url.pathname === "/authorize" && url.searchParams.has("state")) {
        // Synthetic provider front channel. The API still validates signed tokens, nonce, state, PKCE and its assurance proof.
        res.writeHead(302, { location: origin.origin + "/auth/callback?code=fixture-code&state=" + encodeURIComponent(url.searchParams.get("state")), "cache-control": "no-store" });
        res.end(); return;
      }
    }
    if (req.headers.host !== origin.host) { res.writeHead(403); res.end(); return; }
    const isApi = req.url === "/auth" || req.url.startsWith("/auth/") || req.url.startsWith("/api/v1/");
    forward(req, res, isApi ? Number(api.port) : frontendPort, isApi);
  }));
  const tlsPort = await listen(edge);
  tunnel = track(http.createServer((_req, res) => { res.writeHead(403); res.end(); }));
  tunnel.on("connect", (req, socket, head) => {
    if (![origin.host + ":443", issuer.host + ":443"].includes(req.url)) { socket.end("HTTP/1.1 403 Forbidden\r\n\r\n"); return; }
    const upstream = net.connect(tlsPort, "127.0.0.1", () => {
      socket.write("HTTP/1.1 200 Connection Established\r\n\r\n");
      if (head.length) upstream.write(head);
      socket.pipe(upstream); upstream.pipe(socket);
    });
    connections.add(upstream);
    upstream.on("close", () => connections.delete(upstream));
    upstream.on("error", () => socket.destroy()); socket.on("error", () => upstream.destroy()); socket.on("close", () => upstream.destroy());
  });
  const proxyPort = await listen(tunnel);
  browser = await chromium.launch({ ...(browserChannel === "msedge" ? { channel: "msedge" } : {}), headless: true, proxy: { server: "http://127.0.0.1:" + proxyPort } });
  const context = await browser.newContext({ ignoreHTTPSErrors: true, viewport: { width: 1280, height: 960 }, locale: "id-ID", timezoneId: "Asia/Jakarta" });
  const page = await context.newPage(); page.setDefaultTimeout(20000);
  page.on("pageerror", error => failures.push(error.message));
  page.on("response", response => { if (response.request().method() === "POST" && response.url().includes("/api/v1/catalog/administration")) writes.push({ url: new URL(response.url()).pathname, status: response.status() }); });

  await check("real sign-in callback delivers the protected browser session", async () => {
    await page.goto(origin.origin + "/administration/catalog");
    await page.waitForURL(/\/identity\/login/);
    await page.getByRole("button", { name: "Lanjutkan ke layanan akun", exact: true }).click();
    await page.waitForURL(origin.origin + "/administration/catalog");
    const identity = await page.evaluate(async () => (await fetch("/api/v1/identity/session", { credentials: "same-origin" })).json());
    assert.equal(identity.authenticated, true); assert.equal(identity.account.userId, config.actorId);
  });
  await check("step 1: clerk edits the product, adds and revises kemasan and replaces base-unit content", async () => {
    await openFamily(page); await page.getByRole("button", { name: "Ubah kelompok", exact: true }).click();
    await page.getByLabel(/^Deskripsi produk/).fill("Deskripsi diperbarui di browser");
    await saveCommand(page, "Synthetic product description edit");
    for (const v of [{ code: "AUTH-12", physical: "auth-physical-12", label: "Dus", contents: "12", minimum: "1" },
      { code: "AUTH-24", physical: "auth-physical-24", label: "Karton", contents: "24", minimum: "1" }]) {
      await openFamily(page); await page.getByRole("button", { name: "Tambah varian", exact: true }).click();
      await fillVariant(page, v); await saveCommand(page, "Synthetic kemasan creation");
    }
    await openFamily(page); await page.getByRole("button", { name: "Ubah deskripsi AUTH-12", exact: true }).click();
    await fillVariant(page, { label: "Dus besar", minimum: "2" }); await saveCommand(page, "Synthetic kemasan label and order rule edit");
    // Base-unit content is material: the product only changes it through a replacement SKU.
    await openFamily(page); await page.getByRole("button", { name: "Buat pengganti AUTH-24", exact: true }).click();
    await fillVariant(page, { code: "AUTH-20", physical: "auth-physical-20", label: "Karton", contents: "20", minimum: "1" });
    await saveCommand(page, "Synthetic base-unit content correction");
    await openFamily(page);
    for (const text of ["AUTH-12", "AUTH-24", "AUTH-20", "Dus besar"]) await page.getByText(text).first().waitFor();
    await shot(page, "step1-catalog-kemasan-edited");
  });
  await check("step 2: valid GTINs are accepted per kemasan; bad check digit and a code used at another kemasan are visibly rejected", async () => {
    await openCodes(page, "AUTH-12");
    await reviewGtin(page, "4006381333932"); // wrong check digit
    await panel(page).getByRole("status").filter({ hasText: "GTIN harus sama persis dengan sumber yang diperiksa" }).waitFor();
    assert.equal(await confirmation(page).count(), 0);
    await shot(page, "step2-gtin-rejected-check-digit");
    await reviewGtin(page, "4006381333931");
    await panel(page).getByText("Nilai pembanding: 04006381333931", { exact: true }).waitFor();
    await panel(page).getByRole("button", { name: "Simpan kode", exact: true }).click(); await panel(page).waitFor({ state: "hidden" });
    await openCodes(page, "AUTH-12");
    await panel(page).getByText("Nilai pembanding: 04006381333931", { exact: true }).waitFor();
    await shot(page, "step2-gtin-accepted");
    await openCodes(page, "AUTH-24");
    await reviewGtin(page, "96385074"); // EAN-8 for the other kemasan level
    await panel(page).getByText("Nilai pembanding: 00000096385074", { exact: true }).waitFor();
    await panel(page).getByRole("button", { name: "Simpan kode", exact: true }).click(); await panel(page).waitFor({ state: "hidden" });
    await openCodes(page, "AUTH-24");
    await reviewGtin(page, "4006381333931"); // already used by AUTH-12
    await panel(page).getByRole("button", { name: "Simpan kode", exact: true }).click();
    await panel(page).getByRole("status").filter({ hasText: "Kode tersebut sudah digunakan" }).waitFor();
    assert.equal(writes.at(-1).status, 409);
    await shot(page, "step2-gtin-rejected-duplicate");
  });
  assert.deepEqual(failures, []);
  console.log("REAL_CATALOG_AUTHORING_BROWSER_PASS " + JSON.stringify({ checks, writes }));
} catch (error) {
  for (const [index, page] of (browser?.contexts().flatMap(context => context.pages()) ?? []).entries()) {
    try { await mkdir(evidence, { recursive: true }); await page.screenshot({ path: join(evidence, "failure-" + index + ".png"), fullPage: true }); }
    catch (diagnosticError) { console.error("Failure diagnostics: " + diagnosticError); }
  }
  console.error(error.stack ?? String(error));
  process.exitCode = 1;
} finally {
  if (browser) await browser.close();
  for (const socket of connections) socket.destroy();
  for (const server of [tunnel, edge, frontend]) if (server) await new Promise(resolve => server.close(resolve));
  await app.close();
}
