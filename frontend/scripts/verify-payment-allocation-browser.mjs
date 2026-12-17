// Actual production Next + Kestrel + isolated Mongo. All accounts and approvals are synthetic.
import assert from 'node:assert/strict';
import { openDestination } from './open-destination.mjs';
import http from 'node:http';
import https from 'node:https';
import net from 'node:net';
import { createRequire } from 'node:module';
import { mkdirSync } from 'node:fs';
import { resolve } from 'node:path';
import next from 'next';

const chunks = []; for await (const chunk of process.stdin) chunks.push(chunk);
const config = JSON.parse(Buffer.concat(chunks).toString('utf8')), api = new URL(config.apiAddress), origin = new URL(config.origin);
const additionalInvoiceDisplayNumber = config.additionalInvoiceNumber?.split('/').map((part, index) => index === 3 ? part.padStart(6, '0') : part).join('/');
assert.equal(process.versions.node.split('.')[0], '24'); assert.equal(api.protocol, 'http:'); assert.equal(api.hostname, '127.0.0.1'); assert.ok(Number(api.port) > 0); assert.equal(origin.href, 'https://portal.unit-toko.co.id/');
const load = createRequire(config.playwrightPackage), metadata = load(config.playwrightPackage); assert.equal(metadata.name, 'playwright'); assert.equal(metadata.version, '1.62.1');
const { chromium } = load('playwright'), channel = process.env.UNITTOKO_BROWSER_CHANNEL ?? 'chromium'; assert.ok(['chromium', 'msedge'].includes(channel));
const app = next({ dev: false, dir: process.cwd(), quiet: true }), sockets = new Set(), writes = [], errors = [], pages = [], choiceReads = [];
const directory = resolve('../tmp/production/payment-allocation-browser-results'); mkdirSync(directory, { recursive: true });
let browser, frontend, edge, tunnel, dropNext = null, dropped = 0;
function track(server) { server.on('connection', socket => { sockets.add(socket); socket.on('close', () => sockets.delete(socket)); }); return server; }
async function listen(server) { await new Promise((resolve, reject) => { server.once('error', reject); server.listen(0, '127.0.0.1', resolve); }); return server.address().port; }
function forward(req, res, port, isApi) {
  const headers = { ...req.headers, host: '127.0.0.1:' + port };
  for (const name of Object.keys(headers)) if (name.startsWith('x-forwarded-') || name.startsWith('x-original-') || ['forwarded', 'connection'].includes(name)) delete headers[name];
  if (isApi) { headers['x-forwarded-for'] = req.socket.remoteAddress; headers['x-forwarded-host'] = origin.host; headers['x-forwarded-proto'] = 'https'; }
  const kind = req.method !== 'POST' ? null : req.url === '/api/v1/billing/payment-verifications/' + config.verificationId + '/allocations' ? 'allocate' : /^\/api\/v1\/billing\/payment-allocations\/[1-9][0-9]*\/corrections$/.test(req.url) ? 'correct' : null; if (kind) writes.push({ kind, key: req.headers['idempotency-key'], actor: req.headers['x-expected-actor-id'] });
  const drop = kind !== null && kind === dropNext; if (drop) dropNext = null;
  const upstream = http.request({ hostname: '127.0.0.1', port, path: req.url, method: req.method, headers }, response => {
    if (drop && response.statusCode === 200) { response.resume(); response.once('end', () => { dropped++; res.writeHead(200, { 'content-type': 'application/json', 'content-length': '64', 'cache-control': 'no-store' }); res.flushHeaders(); res.write('{'); setTimeout(() => res.destroy(), 25); }); return; }
    res.writeHead(response.statusCode ?? 502, response.headers); response.pipe(res);
  }); upstream.on('error', () => { if (!res.headersSent) res.writeHead(502); res.end(); }); req.on('aborted', () => upstream.destroy()); req.pipe(upstream);
}
async function user(token) {
  const context = await browser.newContext({ ignoreHTTPSErrors: true, viewport: { width: 360, height: 800 }, locale: 'id-ID', timezoneId: 'Asia/Jakarta' });
  await context.addCookies([{ name: '__Host-ut_session', value: token, domain: origin.hostname, path: '/', secure: true, httpOnly: true, sameSite: 'Lax' }]);
  const page = await context.newPage(); pages.push(page); page.setDefaultTimeout(15000); page.on('pageerror', error => errors.push(error.message));
  page.on('response', response => { if (response.status() === 200 && new URL(response.url()).pathname.endsWith('/allocations/invoices/query')) choiceReads.push(response.headers()['cache-control'] ?? ''); });
  page.on('response', async response => { if (response.url().includes('/api/v1/') && response.status() >= 400) { const value = await response.json().catch(() => ({})); console.log('FIXTURE API ' + JSON.stringify({ path: new URL(response.url()).pathname, status: response.status(), code: value?.code })); } }); return { context, page };
}
try {
  await app.prepare(); const handle = app.getRequestHandler();
  frontend = track(http.createServer((req, res) => { void handle(req, res).catch(() => { res.statusCode = 500; res.end(); }); })); const frontendPort = await listen(frontend);
  edge = track(https.createServer({ pfx: Buffer.from(config.pfx, 'base64'), passphrase: config.password }, (req, res) => {
    if (req.headers.host !== origin.host) { res.writeHead(403); res.end(); return; }
    const isApi = req.url.startsWith('/api/v1/') || req.url.startsWith('/auth/'); forward(req, res, isApi ? Number(api.port) : frontendPort, isApi);
  })); const tlsPort = await listen(edge);
  tunnel = track(http.createServer((_req, res) => { res.writeHead(403); res.end(); }));
  tunnel.on('connect', (req, socket, head) => {
    if (req.url !== origin.host + ':443') { socket.end('HTTP/1.1 403 Forbidden\r\n\r\n'); return; }
    const upstream = net.connect(tlsPort, '127.0.0.1', () => { socket.write('HTTP/1.1 200 Connection Established\r\n\r\n'); if (head.length) upstream.write(head); socket.pipe(upstream); upstream.pipe(socket); });
    sockets.add(upstream); upstream.on('close', () => sockets.delete(upstream)); upstream.on('error', () => socket.destroy()); socket.on('error', () => upstream.destroy()); socket.on('close', () => upstream.destroy());
  }); const proxyPort = await listen(tunnel);
  browser = await chromium.launch({ ...(channel === 'msedge' ? { channel: 'msedge' } : {}), headless: true, proxy: { server: 'http://127.0.0.1:' + proxyPort } });

  async function desk(token) {
    const actor = await user(token); await actor.page.goto(origin.origin + '/billing/payment-reviews');
    await actor.page.getByRole('heading', { name: 'Pemeriksaan pembayaran', exact: true }).waitFor(); return actor;
  }
  async function open(page) { await page.getByRole('button', { name: 'Periksa pengajuan ' + config.declarationId, exact: true }).click(); }
  const reviewer = await desk(config.reviewerToken), page = reviewer.page; await open(page);
  const duplicates = page.getByRole('region', { name: 'Indikasi pengajuan berulang', exact: true });
  await duplicates.getByRole('button', { name: 'Periksa ulang kecocokan pengajuan', exact: true }).click();
  await duplicates.getByText('Berkas gambar asli identik · Referensi yang dinyatakan pembeli sama', { exact: true }).waitFor();
  assert.equal(await duplicates.getByRole('heading', { name: 'Hasil perbandingan pengajuan' }).evaluate(element => document.activeElement === element), true);
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
  await page.screenshot({ path: resolve(directory, 'payment-duplicates-mobile.png'), fullPage: true });
  await page.setViewportSize({ width: 1440, height: 1000 });
  await page.screenshot({ path: resolve(directory, 'payment-duplicates-desktop.png'), fullPage: true });
  await page.setViewportSize({ width: 360, height: 800 });
  await duplicates.getByRole('button', { name: 'Buka pengajuan pembanding ' + config.duplicateId, exact: true }).click();
  await page.getByRole('heading', { name: 'Pengajuan ' + config.duplicateId, exact: true }).waitFor();
  await open(page); assert.equal(writes.length, 0);

  async function balances(page) {
    await page.getByRole('button', { name: 'Muat ulang hasil verifikasi', exact: true }).click();
    const panel = page.getByRole('region', { name: 'Alokasi pembayaran', exact: true });
    await panel.getByRole('button', { name: 'Muat saldo alokasi', exact: true }).click();
    await panel.getByRole('heading', { name: 'Saldo dana dan tagihan', exact: true }).waitFor();
    if (config.additionalInvoiceId && await panel.getByRole('button', { name: 'Cari invoice lain pembeli ini', exact: true }).count()) {
      await panel.getByRole('button', { name: 'Cari invoice lain pembeli ini', exact: true }).click();
      await panel.getByRole('button', { name: 'Tambahkan invoice ' + config.additionalInvoiceNumber, exact: true }).click();
      await panel.getByRole('checkbox', { name: 'Pilih invoice ' + additionalInvoiceDisplayNumber, exact: true }).waitFor();
    }
    return panel;
  }
  const panel = await balances(page);
  assert.equal(await panel.getByRole('heading', { name: 'Saldo dana dan tagihan', exact: true }).evaluate(element => document.activeElement === element), true);
  assert.equal(await panel.getByRole('checkbox').count(), config.additionalInvoiceId ? 2 : 1);
  const selected = config.additionalInvoiceId ? panel.getByRole('checkbox', { name: 'Pilih invoice ' + additionalInvoiceDisplayNumber, exact: true }) : panel.getByRole('checkbox');
  assert.equal(await selected.isChecked(), false);
  await selected.check(); const amountField = panel.getByLabel('Nominal alokasi (IDR)', { exact: true });
  assert.ok((await amountField.boundingBox()).width >= 150, 'Amount input must remain readable at mobile width');
  await amountField.fill('1000,00');
  await panel.getByLabel('Alasan alokasi', { exact: true }).fill('Synthetic invoice selection and partial amount');
  await panel.getByRole('button', { name: 'Periksa alokasi', exact: true }).click();
  const confirm = panel.getByRole('region', { name: 'Konfirmasi alokasi pembayaran', exact: true }); await confirm.waitFor();
  assert.equal(await confirm.getByRole('heading').evaluate(element => document.activeElement === element), true);
  assert.equal(await panel.getByLabel('Nominal alokasi (IDR)', { exact: true }).isDisabled(), true);
  await confirm.getByRole('button', { name: 'Kembali ke nominal', exact: true }).click(); assert.equal(writes.length, 0);
  await panel.getByRole('button', { name: 'Periksa alokasi', exact: true }).click(); await confirm.waitFor();
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
  await page.screenshot({ path: resolve(directory, 'payment-allocation-mobile.png'), fullPage: true });
  await reviewer.context.setOffline(true); await page.getByText(/Koneksi terputus/).waitFor();
  assert.equal(await confirm.getByRole('button', { name: 'Simpan alokasi pembayaran', exact: true }).isDisabled(), true); assert.equal(writes.length, 0);
  await reviewer.context.setOffline(false); await page.getByText(/Koneksi terputus/).waitFor({ state: 'hidden' });
  dropNext = 'allocate'; await confirm.getByRole('button', { name: 'Simpan alokasi pembayaran', exact: true }).click();
  await page.getByRole('button', { name: 'Periksa hasil', exact: true }).waitFor();
  const references = await page.evaluate(() => Object.keys(localStorage).filter(key => key.startsWith('unit-toko:pending:v1:')).map(key => JSON.parse(localStorage[key])));
  assert.equal(references.length, 1); assert.deepEqual(Object.keys(references[0]).sort(), ['actorId', 'createdAt', 'key', 'operation']);
  assert.equal(references[0].operation, 'billing.payment.allocate'); assert.doesNotMatch(JSON.stringify(references), /Synthetic|1000/);
  await page.reload(); await page.getByRole('button', { name: 'Periksa hasil', exact: true }).click();
  await page.waitForFunction(() => !Object.keys(localStorage).some(key => key.startsWith('unit-toko:pending:v1:')));
  await open(page); await balances(page);
  await panel.getByText(/Dibayar sebagian/).waitFor();
  assert.match(await panel.locator('dl').innerText(), /Sudah dialokasikan\s+Rp1\.000/);
  assert.match(await panel.locator('dl').innerText(), /Dana tersedia\s+Rp3\.000/);
  await page.setViewportSize({ width: 1440, height: 950 }); await page.screenshot({ path: resolve(directory, 'payment-allocation-desktop.png'), fullPage: true });
  const makerCorrections = page.getByRole('region', { name: 'Koreksi alokasi pembayaran', exact: true });
  assert.equal(await makerCorrections.getByRole('button', { name: 'Periksa koreksi alokasi', exact: true }).count(), 0);
  const checker = await desk(config.checkerToken); await open(checker.page); await balances(checker.page);
  const correctionPanel = checker.page.getByRole('region', { name: 'Koreksi alokasi pembayaran', exact: true });
  await correctionPanel.getByRole('button', { name: 'Muat alokasi asli', exact: true }).click();
  const choose = correctionPanel.getByRole('button', { name: /^Tinjau alokasi [1-9][0-9]*$/ }); await choose.waitFor();
  const originalAllocationId = (await choose.innerText()).match(/([1-9][0-9]*)$/)[1]; await choose.click();
  const correctionHeading = correctionPanel.getByRole('heading', { name: 'Saldo untuk koreksi alokasi ' + originalAllocationId, exact: true }); await correctionHeading.waitFor();
  assert.equal(await correctionHeading.evaluate(element => document.activeElement === element), true);
  await correctionPanel.getByRole('checkbox').check(); await correctionPanel.getByLabel('Nominal koreksi (IDR)', { exact: true }).fill('400,00');
  await correctionPanel.getByLabel('Alasan koreksi alokasi', { exact: true }).fill('Synthetic independent original allocation correction');
  await correctionPanel.getByRole('button', { name: 'Periksa koreksi alokasi', exact: true }).click();
  const correctionConfirm = correctionPanel.getByRole('region', { name: 'Konfirmasi koreksi alokasi', exact: true }); await correctionConfirm.waitFor();
  assert.equal(await correctionConfirm.getByRole('heading').evaluate(element => document.activeElement === element), true);
  assert.equal(await correctionPanel.getByLabel('Nominal koreksi (IDR)', { exact: true }).isDisabled(), true);
  await correctionConfirm.getByRole('button', { name: 'Kembali ke nominal koreksi', exact: true }).click(); assert.equal(writes.length, 1);
  await correctionPanel.getByRole('button', { name: 'Periksa koreksi alokasi', exact: true }).click(); await correctionConfirm.waitFor();
  assert.equal(await checker.page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
  await checker.page.screenshot({ path: resolve(directory, 'payment-allocation-correction-mobile.png'), fullPage: true });
  await checker.context.setOffline(true); await checker.page.getByText(/Koneksi terputus/).waitFor();
  assert.equal(await correctionConfirm.getByRole('button', { name: 'Simpan koreksi alokasi', exact: true }).isDisabled(), true); assert.equal(writes.length, 1);
  await checker.context.setOffline(false); await checker.page.getByText(/Koneksi terputus/).waitFor({ state: 'hidden' });
  dropNext = 'correct'; await correctionConfirm.getByRole('button', { name: 'Simpan koreksi alokasi', exact: true }).click();
  await checker.page.getByRole('button', { name: 'Periksa hasil', exact: true }).waitFor();
  const correctionReferences = await checker.page.evaluate(() => Object.keys(localStorage).filter(key => key.startsWith('unit-toko:pending:v1:')).map(key => JSON.parse(localStorage[key])));
  assert.equal(correctionReferences.length, 1); assert.deepEqual(Object.keys(correctionReferences[0]).sort(), ['actorId', 'createdAt', 'key', 'operation']);
  assert.equal(correctionReferences[0].operation, 'billing.payment.allocation.correct');
  assert.match(correctionReferences[0].key, new RegExp('^pc\\.' + config.verificationId + '\\.' + config.receiptId + '\\.' + originalAllocationId + '\\.'));
  assert.doesNotMatch(JSON.stringify(correctionReferences), /Synthetic|"amount"|"binding"|"reason"/);
  await checker.page.reload(); await checker.page.getByRole('button', { name: 'Periksa hasil', exact: true }).click();
  await checker.page.waitForFunction(() => !Object.keys(localStorage).some(key => key.startsWith('unit-toko:pending:v1:')));
  await open(checker.page); const currentPanel = await balances(checker.page);
  assert.match(await currentPanel.locator('dl').innerText(), /Sudah dialokasikan\s+Rp600/);
  assert.match(await currentPanel.locator('dl').innerText(), /Dana tersedia\s+Rp3\.400/);
  await correctionPanel.getByRole('button', { name: 'Muat alokasi asli', exact: true }).click();
  await correctionPanel.getByText(/Telah dikoreksi Rp400/).waitFor();
  await checker.page.setViewportSize({ width: 1440, height: 1000 }); await checker.page.screenshot({ path: resolve(directory, 'payment-allocation-correction-desktop.png'), fullPage: true });
  const reader = await desk(config.readerToken); await open(reader.page); const readPanel = await balances(reader.page);
  assert.equal(await readPanel.getByRole('checkbox').count(), 0); assert.equal(await readPanel.getByRole('button', { name: /Periksa alokasi|Simpan alokasi/ }).count(), 0);
  assert.equal(await readPanel.getByRole('button', { name: 'Cari invoice lain pembeli ini', exact: true }).count(), 0);
  const readCorrections = reader.page.getByRole('region', { name: 'Koreksi alokasi pembayaran', exact: true });
  await readCorrections.getByRole('button', { name: 'Muat alokasi asli', exact: true }).click();
  await readCorrections.getByRole('button', { name: /^Tinjau alokasi/ }).click();
  await readCorrections.getByRole('heading', { name: /^Saldo untuk koreksi alokasi/ }).waitFor();
  assert.equal(await readCorrections.getByRole('checkbox').count(), 0); assert.equal(await readCorrections.getByRole('button', { name: /Periksa koreksi|Simpan koreksi/ }).count(), 0);
  await readPanel.getByText(config.additionalInvoiceId ? 'Belum dibayar' : /Dibayar sebagian/, config.additionalInvoiceId ? { exact: false } : undefined).waitFor();
  if (config.additionalInvoiceId) await readCorrections.getByText('Invoice ' + additionalInvoiceDisplayNumber, { exact: true }).waitFor();
  const outsider = await desk(config.otherToken); await outsider.page.getByRole('button', { name: 'Muat pengajuan terbaru', exact: true }).waitFor();
  assert.equal(await outsider.page.getByRole('button', { name: 'Periksa pengajuan ' + config.declarationId, exact: true }).count(), 0);
  const denied = await outsider.page.evaluate(async ({ verificationId, invoiceId, actorId }) => {
    const csrf = await (await fetch('/api/v1/identity/csrf', { credentials: 'include' })).json();
    return (await fetch('/api/v1/billing/payment-verifications/' + verificationId + '/allocations/query', { method: 'POST', credentials: 'include',
      headers: { 'content-type': 'application/json', 'X-CSRF-Token': csrf.requestToken, 'X-Expected-Actor-Id': actorId }, body: JSON.stringify({ purpose: 'payment-allocation', invoiceIds: [invoiceId] }) })).status;
  }, { verificationId: config.verificationId, invoiceId: config.invoiceId, actorId: config.otherId }); assert.equal(denied, 403);
  const choiceDenied = await outsider.page.evaluate(async ({ verificationId, actorId }) => {
    const csrf = await (await fetch('/api/v1/identity/csrf', { credentials: 'include' })).json();
    return (await fetch('/api/v1/billing/payment-verifications/' + verificationId + '/allocations/invoices/query', { method: 'POST', credentials: 'include',
      headers: { 'content-type': 'application/json', 'X-CSRF-Token': csrf.requestToken, 'X-Expected-Actor-Id': actorId }, body: JSON.stringify({ purpose: 'payment-allocation' }) })).status;
  }, { verificationId: config.verificationId, actorId: config.otherId }); assert.equal(choiceDenied, 403);
  // J09 step 5: the reviewer rejects the repeated submission; the payment audit trail lists the rejection with its internal reason.
  await page.setViewportSize({ width: 1440, height: 1000 }); await page.goto(origin.origin + '/billing/payment-reviews');
  await page.getByRole('button', { name: 'Periksa pengajuan ' + config.duplicateId, exact: true }).click();
  const rejectPanel = page.getByRole('region', { name: 'Penanggung jawab pemeriksaan', exact: true }); await rejectPanel.getByText(/Menunggu penanggung jawab/).waitFor();
  await rejectPanel.getByLabel('Tindakan', { exact: true }).selectOption('reject');
  await rejectPanel.getByLabel('Alasan tindak lanjut', { exact: true }).fill('Pengajuan ganda dari bukti transfer yang sama');
  await rejectPanel.getByLabel('Penjelasan untuk pelanggan', { exact: true }).fill('Pengajuan ini sama dengan pengajuan sebelumnya.');
  await rejectPanel.getByRole('button', { name: 'Periksa tindak lanjut', exact: true }).click();
  await rejectPanel.getByRole('region', { name: 'Konfirmasi tindak lanjut pemeriksaan', exact: true }).getByRole('button', { name: 'Simpan tindak lanjut', exact: true }).click();
  await rejectPanel.getByText('Pengajuan ditolak', { exact: true }).waitFor();
  await openDestination(page, origin, 'Riwayat keputusan pembayaran');
  const trail = page.getByRole('table', { name: 'Keputusan pembayaran' }); await trail.getByText('Pengajuan pembayaran ditolak', { exact: true }).waitFor();
  await trail.getByText('Pengajuan ganda dari bukti transfer yang sama', { exact: true }).waitFor();
  assert.equal(await trail.getByText('Pengajuan ini sama dengan pengajuan sebelumnya.').count(), 0);
  await page.screenshot({ path: resolve(directory, 'step5-payment-rejection-in-trail.png'), fullPage: true });
  assert.equal(writes.length, 2); assert.deepEqual(writes.map(item => item.kind), ['allocate', 'correct']); assert.equal(dropped, 2); assert.deepEqual(errors, []);
  if (config.additionalInvoiceId) { assert.ok(choiceReads.length >= 3); assert.ok(choiceReads.every(value => /(?:^|[,\s])no-store(?:$|[,\s])/i.test(value))); }
  console.log('REAL_PAYMENT_ALLOCATION_BROWSER_PASS ' + JSON.stringify({ exactDuplicateHintsAndComparisonNavigation: true, explicitInvoiceAndAmountReview: true, lostResponseRecovered: true, currentInvoiceBalance: true,
    nonDeclarationInvoiceChoice: !!config.additionalInvoiceId, independentLinkedCorrection: true, correctionLostResponseRecovered: true, exactOriginalCorrectionKey: true, readerCannotAllocateOrCorrect: true, outsiderDenied: true, rejectionInAuditTrail: true, outsiderCannotListChoices: true, offlineUnsent: true, mobile: true, syntheticBankAndPayerPolicy: true, syntheticOcrEngine: true, productionAccepted: false }));

} catch (error) {
  for (const [index, page] of pages.entries()) if (!page.isClosed()) { console.error('FIXTURE PAGE ' + index + ': ' + (await page.locator('main').innerText().catch(() => 'unavailable')).slice(0, 5000)); await page.screenshot({ path: resolve(directory, 'failure-' + index + '.png'), fullPage: true }).catch(() => {}); }
  console.error(error.stack ?? String(error)); process.exitCode = 1;
} finally {
  let timer;
  try { await Promise.race([(async () => { if (browser) await browser.close(); for (const socket of sockets) socket.destroy(); for (const server of [tunnel, edge, frontend]) if (server) await new Promise(resolve => server.close(resolve)); await app.close(); })(), new Promise((_, reject) => { timer = setTimeout(() => reject(new Error('Fixture cleanup exceeded 10 seconds')), 10000); })]); }
  catch (failure) { console.error(failure); process.exitCode = 1; } finally { clearTimeout(timer); }
}
process.exit(process.exitCode ?? 0);
