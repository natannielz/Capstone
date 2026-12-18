// J10 steps 2-4: a named synthetic auditor session on the real production Next, HTTPS, .NET and Mongo.
import assert from 'node:assert/strict';
import http from 'node:http';
import https from 'node:https';
import net from 'node:net';
import {createRequire} from 'node:module';
import {mkdirSync} from 'node:fs';
import {resolve} from 'node:path';
import next from 'next';

const chunks = []; for await (const chunk of process.stdin) chunks.push(chunk);
const config = JSON.parse(Buffer.concat(chunks).toString('utf8'));
assert.equal(process.env.NEXT_PUBLIC_UNIT_TOKO_RELEASE, 'full');
const api = new URL(config.apiAddress), origin = new URL(config.origin);
assert.equal(api.hostname, '127.0.0.1'); assert.equal(origin.href, 'https://portal.unit-toko.co.id/');
assert.ok(['payables', 'receivables'].includes(config.phase));
const {chromium} = createRequire(config.playwright)('playwright');
const directory = resolve(config.directory); mkdirSync(directory, {recursive: true});
const app = next({dev: false, dir: process.cwd(), quiet: true});
const sockets = new Set(), errors = [], writes = [], pages = [];
const reads = new Set(['/api/v1/reporting/receivables-aging/query', '/api/v1/reporting/payables-aging/query', '/api/v1/reporting/invoice-ready/query',
  '/api/v1/accounting/reports/books/query', '/api/v1/accounting/reports/query', '/api/v1/accounting/reports/export']);
// Mutating verbs on any staff screen; the auditor's pages must offer none of them as an enabled control.
const writeVerbs = /^(Ajukan|Setujui|Tolak|Terbitkan|Simpan|Catat|Kirim|Hapus|Batalkan|Konfirmasi|Tinjau invoice|Tinjau rilis|Rekam|Alokasikan)/u;
let frontend, edge, tunnel, browser;
function track(server) { server.on('connection', socket => { sockets.add(socket); socket.on('close', () => sockets.delete(socket)); }); return server; }
async function listen(server) { await new Promise((yes, no) => { server.once('error', no); server.listen(0, '127.0.0.1', yes); }); return server.address().port; }
function forward(req, res, port, isApi) {
  const path = new URL(req.url, origin).pathname;
  const headers = {...req.headers, host: '127.0.0.1:' + port};
  for (const name of Object.keys(headers)) if (name.startsWith('x-forwarded-') || name.startsWith('x-original-') || ['forwarded', 'connection'].includes(name)) delete headers[name];
  if (isApi) { headers['x-forwarded-for'] = req.socket.remoteAddress; headers['x-forwarded-host'] = origin.host; headers['x-forwarded-proto'] = 'https'; }
  // Any non-GET API call other than the report reads/export and the identity plumbing would be a write attempt by the page.
  if (isApi && req.method !== 'GET' && !reads.has(path) && !path.startsWith('/api/v1/identity/') && !path.endsWith('/query')) writes.push(req.method + ' ' + path);
  const upstream = http.request({hostname: '127.0.0.1', port, path: req.url, method: req.method, headers}, response => {
    res.writeHead(response.statusCode ?? 502, response.headers); response.pipe(res);
  });
  upstream.on('error', () => { if (!res.headersSent) res.writeHead(502); res.end(); });
  req.on('aborted', () => upstream.destroy()); req.pipe(upstream);
}
async function user(mobile = false) {
  const context = await browser.newContext({viewport: mobile ? {width: 390, height: 844} : {width: 1280, height: 960}, locale: 'id-ID', timezoneId: 'Asia/Jakarta', acceptDownloads: true});
  await context.addCookies([{name: '__Host-ut_session', value: config.token, domain: origin.hostname, path: '/', secure: true, httpOnly: true, sameSite: 'Lax'}]);
  const page = await context.newPage(); page.setDefaultTimeout(30000); page.on('pageerror', error => errors.push(error.message));
  page.calls = new Set(); page.on('request', request => { if (request.url().includes('/api/v1/')) page.calls.add(request); });
  page.on('response', async response => { if (response.status() >= 400 && response.url().includes('/api/v1/'))
    console.log('API_REFUSED ' + new URL(response.url()).pathname + ' ' + response.status() + ' ' + (await response.text().catch(() => '')).slice(0, 300)); });
  for (const event of ['requestfinished', 'requestfailed']) page.on(event, request => page.calls.delete(request));
  pages.push(page); return page;
}
// A page has finished its reads when no API call has been in flight for 1.5 s and no loading line ("Memeriksa …", "Memuat …")
// is left; slow verified reads get three minutes.
async function settled(page) {
  await page.waitForFunction(() => !/(^|\n)\s*(Memeriksa|Memuat)\b/u.test(document.querySelector('main')?.innerText ?? ''), null, {timeout: 180000});
  const deadline = Date.now() + 180000;
  for (let quiet = Date.now(); Date.now() - quiet < 1500; await page.waitForTimeout(100)) {
    if (page.calls.size) quiet = Date.now();
    assert.ok(Date.now() < deadline, 'the page never finished its reads');
  }
  await page.waitForFunction(() => !/(^|\n)\s*(Memeriksa|Memuat)\b/u.test(document.querySelector('main')?.innerText ?? ''), null, {timeout: 180000});
}
async function readOnly(page, path) {
  // Calls the previous page left behind are aborted by the navigation without always reporting it.
  await page.goto(new URL(path, origin).href, {waitUntil: 'commit'}); page.calls.clear();
  await page.locator('main h1').first().waitFor();
  await settled(page);
  const offered = await page.locator('main button:not([disabled])').evaluateAll(buttons => buttons.map(button => button.textContent.trim()));
  assert.deepEqual(offered.filter(text => writeVerbs.test(text)), [], `${path} offers a write control to the auditor`);
  await page.screenshot({path: resolve(directory, 'page' + path.replaceAll('/', '-') + '.png'), fullPage: true});
  const problems = await page.locator('main #workspace-access-state, main [role="alert"]').allInnerTexts();
  assert.deepEqual(problems.filter(text => text.trim()), [], `${path} must open for the auditor`);
  console.log('AUDITOR_READ_ONLY ' + path + ' ' + JSON.stringify(offered));
}
async function aging(page) {
  await page.goto(new URL('/reporting/aging', origin).href);
  await page.getByRole('heading', {level: 1, name: 'Umur piutang dan utang', exact: true}).waitFor();
  await page.locator('#aging-report-from').fill(config.facts.from);
  await page.locator('#aging-report-to').fill(config.to);
  // The auditor holds every read the page needs, so all three reports are queried.
  const paths = ['/api/v1/reporting/receivables-aging/query', '/api/v1/reporting/payables-aging/query', '/api/v1/reporting/invoice-ready/query'];
  const pending = paths.map(path => page.waitForResponse(response => new URL(response.url()).pathname === path && response.request().method() === 'POST', {timeout: 180000}));
  await page.locator('#aging-report-to').press('Enter'); // keyboard submit
  const replies = await Promise.all(pending);
  for (const response of replies) if (response.status() !== 200) console.log('AGING_READ ' + new URL(response.url()).pathname + ' ' + response.status() + ' ' + await response.text().catch(() => ''));
  assert.ok(replies.every(response => response.status() === 200), 'every aging read answered 200');
  await page.locator('#aging-report-result').waitFor();
  assert.equal(await page.evaluate(() => document.activeElement?.id), 'aging-report-result', 'focus moves to the result for keyboard users');
}
try {
  await app.prepare(); const handle = app.getRequestHandler();
  frontend = track(http.createServer((req, res) => { void handle(req, res).catch(() => { res.statusCode = 500; res.end(); }); }));
  const frontendPort = await listen(frontend);
  edge = track(https.createServer({pfx: Buffer.from(config.pfx, 'base64'), passphrase: config.password}, (req, res) => {
    if (req.headers.host !== origin.host) { res.writeHead(403); res.end(); return; }
    const isApi = req.url.startsWith('/api/v1/') || req.url.startsWith('/auth/');
    forward(req, res, isApi ? Number(api.port) : frontendPort, isApi);
  })); const tlsPort = await listen(edge);
  tunnel = track(http.createServer((_req, res) => { res.writeHead(403); res.end(); }));
  tunnel.on('connect', (req, socket, head) => {
    if (req.url !== origin.host + ':443') { socket.end('HTTP/1.1 403 Forbidden\r\n\r\n'); return; }
    const upstream = net.connect(tlsPort, '127.0.0.1', () => { socket.write('HTTP/1.1 200 Connection Established\r\n\r\n'); if (head.length) upstream.write(head); socket.pipe(upstream); upstream.pipe(socket); });
    sockets.add(upstream); upstream.on('close', () => sockets.delete(upstream)); upstream.on('error', () => socket.destroy()); socket.on('error', () => upstream.destroy()); socket.on('close', () => upstream.destroy());
  }); const proxyPort = await listen(tunnel);
  const channel = process.env.UNITTOKO_BROWSER_CHANNEL ?? 'msedge';
  browser = await chromium.launch({...(channel === 'msedge' ? {channel} : {}), headless: true,
    args: ['--ignore-certificate-errors-spki-list=' + config.spki], proxy: {server: 'http://127.0.0.1:' + proxyPort}});
  const page = await user();
  await aging(page);
  const money = new Intl.NumberFormat('id-ID', {minimumFractionDigits: 2, maximumFractionDigits: 2}).format(Number(config.facts.outstanding));
  if (config.phase === 'payables') {
    const section = page.getByRole('region', {name: 'Umur utang pemasok', exact: true});
    await section.getByText('Tidak tersimpan', {exact: true}).first().waitFor();
    assert.ok((await section.innerText()).includes(money), 'payable outstanding after the verified advance is shown exactly');
    await page.screenshot({path: resolve(directory, 'step2-payable-aging.png'), fullPage: true});
  } else {
    const receivables = page.getByRole('region', {name: 'Umur piutang', exact: true});
    assert.ok((await receivables.innerText()).includes(money), 'the issued invoice is aged at its stored outstanding total');
    await page.getByRole('region', {name: 'Penerimaan siap ditagih', exact: true}).getByText('Sudah ditagih', {exact: true}).first().waitFor();
    await page.screenshot({path: resolve(directory, 'step2-receivable-aging.png'), fullPage: true});
    // Step 3: every list and report the auditor reaches opens read-only.
    await page.goto(new URL('/workspace', origin).href);
    const menu = page.getByRole('navigation', {name: 'Ruang kerja akun', exact: true}); await menu.waitFor();
    const paths = [...new Set(await menu.locator('a[href^="/"]').evaluateAll(links => links.map(link => link.getAttribute('href'))))];
    for (const path of ['/billing/invoices', '/billing/invoice-releases', '/accounting/books', '/reporting/accounts', '/reporting/aging', '/procurement/supplier-payables'])
      assert.ok(paths.includes(path), `${path} must be on the auditor's menu`);
    console.log('AUDITOR_MENU ' + paths.length + ' ' + paths.join(' '));
    const failures = [];
    for (const path of paths) try { await readOnly(page, path); } catch (error) { failures.push(path + ': ' + error.message.slice(0, 400)); console.log('AUDITOR_FAILURE ' + failures.at(-1).replaceAll('\n', ' ')); }
    assert.deepEqual(failures, [], 'every page on the auditor menu opens read-only');
    await page.goto(new URL('/billing/invoices', origin).href);
    await page.getByRole('heading', {level: 1, name: 'Tagihan', exact: true}).waitFor(); await settled(page);
    await page.getByRole('heading', {name: 'Invoice terbit', exact: true}).waitFor();
    await page.screenshot({path: resolve(directory, 'step3-auditor-read-only.png'), fullPage: true});
    // Step 4: export the accounting report; the server records it in the auditor's scope.
    await page.goto(new URL('/reporting/accounts', origin).href);
    await page.waitForFunction(() => { const select = document.querySelector('#accounting-report-book'); return select && !select.disabled && select.options.length > 1; });
    const book = await page.locator('#accounting-report-book option').evaluateAll(options => options.map(option => option.value).find(value => value));
    await page.locator('#accounting-report-book').selectOption(book);
    await page.locator('#accounting-report-end-date').fill(config.to);
    await page.getByRole('button', {name: 'Tampilkan laporan', exact: true}).click();
    await page.getByRole('button', {name: 'Unduh CSV lengkap', exact: true}).waitFor();
    const exported = page.waitForResponse(response => new URL(response.url()).pathname === '/api/v1/accounting/reports/export');
    const download = page.waitForEvent('download');
    await page.getByRole('button', {name: 'Unduh CSV lengkap', exact: true}).click();
    assert.equal((await exported).status(), 200); const received = await download; assert.equal(await received.failure(), null);
    assert.match(received.suggestedFilename(), /^unit-toko-neraca-jurnal-/u);
    await page.waitForTimeout(500);
    await page.screenshot({path: resolve(directory, 'step4-recorded-export.png'), fullPage: true});
    const foreign = await page.evaluate(async ({actorId}) => {
      const csrf = await fetch('/api/v1/identity/csrf', {credentials: 'same-origin', cache: 'no-store'}).then(response => response.json());
      const response = await fetch('/api/v1/accounting/reports/query', {method: 'POST', credentials: 'same-origin', cache: 'no-store',
        headers: {'Content-Type': 'application/json', 'X-CSRF-Token': csrf.requestToken, 'X-Expected-Actor-Id': actorId},
        body: JSON.stringify({purpose: 'accounting-reporting', key: {organizationId: '100', shopId: '999999', channelId: '103', currency: 'IDR'}, endDate: '2026-01-01'})});
      return response.status;
    }, {actorId: config.actorId});
    assert.notEqual(foreign, 200, 'a book outside the auditor scope is refused');
  }
  const mobile = await user(true); await aging(mobile);
  assert.equal(await mobile.evaluate(() => document.documentElement.scrollWidth > innerWidth + 1), false, 'no horizontal page scroll at 390 px');
  await mobile.screenshot({path: resolve(directory, config.phase + '-aging-mobile.png'), fullPage: true});
  assert.deepEqual(writes, [], 'the auditor screens sent no write request');
  assert.deepEqual(errors, []);
  console.log('REAL_AGING_AUDITOR_BROWSER_PASS ' + config.phase);
} catch (error) {
  for (const [index, page] of pages.entries()) {
    try {
      console.log('AGING_FAILURE_SCREEN ' + index + ' ' + (await page.locator('body').innerText()).slice(0, 3000));
      await page.screenshot({path: resolve(directory, config.phase + '-failed-' + index + '.png'), fullPage: true});
    } catch {}
  }
  process.exitCode = 1; throw error;
} finally {
  await browser?.close(); for (const socket of sockets) socket.destroy();
  for (const server of [tunnel, edge, frontend]) if (server) await new Promise(resolve => server.close(resolve));
  await app.close();
}
