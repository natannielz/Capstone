// Synthetic local accounts; actual production Next, HTTPS, .NET and Mongo authority.
// J12 step 5: join, move and leave change a person's access, and the access review lists the access that is in effect.
import assert from 'node:assert/strict';
import http from 'node:http';
import https from 'node:https';
import net from 'node:net';
import {createRequire} from 'node:module';
import {mkdirSync, writeFileSync} from 'node:fs';
import {resolve} from 'node:path';
import next from 'next';

const chunks = []; for await (const chunk of process.stdin) chunks.push(chunk);
const config = JSON.parse(Buffer.concat(chunks).toString('utf8'));
assert.equal(process.env.NEXT_PUBLIC_UNIT_TOKO_RELEASE, 'full');
const api = new URL(config.apiAddress), origin = new URL(config.origin);
assert.equal(api.hostname, '127.0.0.1'); assert.equal(origin.href, 'https://portal.unit-toko.co.id/');
for (const name of ['adminId', 'approverId', 'moverId', 'joinerId']) assert.match(config[name], /^[1-9][0-9]{0,18}$/);
const {chromium} = createRequire(config.playwright)('playwright');
const directory = resolve(config.directory); mkdirSync(directory, {recursive: true});
const evidence = config.evidence ? resolve(config.evidence) : null; if (evidence) mkdirSync(evidence, {recursive: true});
const evidenceJ11 = config.evidenceJ11 ? resolve(config.evidenceJ11) : null; if (evidenceJ11) mkdirSync(evidenceJ11, {recursive: true});
const app = next({dev: false, dir: process.cwd(), quiet: true});
const sockets = new Set(), pages = [], errors = [];
let frontend, edge, tunnel, browser;
function track(server) { server.on('connection', socket => { sockets.add(socket); socket.on('close', () => sockets.delete(socket)); }); return server; }
async function listen(server) { await new Promise((yes, no) => { server.once('error', no); server.listen(0, '127.0.0.1', yes); }); return server.address().port; }
function forward(req, res, port, isApi) {
  const headers = {...req.headers, host: '127.0.0.1:' + port};
  for (const name of Object.keys(headers)) if (name.startsWith('x-forwarded-') || name.startsWith('x-original-') || ['forwarded', 'connection'].includes(name)) delete headers[name];
  if (isApi) { headers['x-forwarded-for'] = req.socket.remoteAddress; headers['x-forwarded-host'] = origin.host; headers['x-forwarded-proto'] = 'https'; }
  const upstream = http.request({hostname: '127.0.0.1', port, path: req.url, method: req.method, headers}, response => {
    res.writeHead(response.statusCode ?? 502, response.headers); response.pipe(res);
  });
  upstream.on('error', () => { if (!res.headersSent) res.writeHead(502); res.end(); });
  req.on('aborted', () => upstream.destroy()); req.pipe(upstream);
}
async function user(who, mobile = false) {
  const context = await browser.newContext({viewport: mobile ? {width: 390, height: 844} : {width: 1280, height: 960}, locale: 'id-ID', timezoneId: 'Asia/Jakarta'});
  await context.addCookies([{name: '__Host-ut_session', value: config.tokens[who], domain: origin.hostname, path: '/', secure: true, httpOnly: true, sameSite: 'Lax'}]);
  const page = await context.newPage(); page.setDefaultTimeout(30000); page.on('pageerror', error => errors.push(error.message));
  pages.push({who: who + (mobile ? '-mobile' : ''), page}); return {context, page};
}
async function get(page, path, actorId) {
  return page.evaluate(async ({path, actorId}) => {
    const response = await fetch(path, {credentials: 'same-origin', cache: 'no-store', headers: {'X-Expected-Actor-Id': actorId}});
    return {status: response.status, data: await response.json().catch(() => null)};
  }, {path, actorId});
}
async function shot(page, name) { if (evidence) await page.screenshot({path: resolve(evidence, name), fullPage: true}); }
async function shotJ11(page, name) { if (evidenceJ11) await page.screenshot({path: resolve(evidenceJ11, name), fullPage: true}); }
async function access(page) {
  await page.goto(new URL('/administration/access', origin).href);
  await page.getByRole('heading', {name: 'Kelola akses', exact: true}).waitFor();
}
async function pick(page, term, name) {
  await page.getByLabel('Nama atau email', {exact: true}).fill(term);
  await page.getByRole('button', {name: 'Cari orang', exact: true}).click();
  await page.getByRole('button', {name: 'Pilih ' + name, exact: true}).click();
  await page.getByText(name, {exact: true}).first().waitFor();
}
const effective = page => page.getByRole('table', {name: 'Akses yang berlaku sekarang'});
async function effectiveUnits(page) { return (await effective(page).locator('tbody tr th').allTextContents()).map(text => text.trim()); }
// The subject loads after the pick, so wait for the review to show the expected rows (or the empty state) before comparing.
async function expectUnits(page, expected) {
  if (!expected.length) { await page.getByText('Orang ini tidak memiliki akses yang berlaku saat ini.', {exact: true}).waitFor(); return; }
  const deadline = Date.now() + 15000; let actual = [];
  while (Date.now() < deadline) { actual = await effectiveUnits(page); if (JSON.stringify(actual) === JSON.stringify(expected)) return; await page.waitForTimeout(250); }
  assert.deepEqual(actual, expected);
}
async function decide(page, title) {
  await access(page);
  await page.getByRole('button', {name: new RegExp('^' + title)}).click();
  const review = page.getByRole('button', {name: 'Tinjau dan setujui', exact: true});
  if (!await review.isVisible().catch(() => false)) await review.waitFor({timeout: 15000}).catch(async error => {
    // Diagnostic only: show what the server says this approver may do before failing.
    const who = config[pages.find(entry => entry.page === page)?.who + 'Id'];
    console.error(JSON.stringify({current: await get(page, '/api/v1/access/current', who), proposals: await get(page, '/api/v1/access/proposals?offset=0&limit=20', who)}).slice(0, 4000));
    throw error;
  });
  await review.click();
  await page.getByLabel('Alasan keputusan', {exact: true}).fill('Disetujui petugas kedua setelah pemeriksaan sintetis');
  await page.getByRole('button', {name: 'Simpan keputusan', exact: true}).click();
  await page.getByText('Perubahan akses telah disimpan.', {exact: true}).waitFor();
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

  // The moving person's session is open before the move: it must lose the old branch the moment the move is approved.
  const mover = await user('mover'); await mover.page.goto(new URL('/identity/account', origin).href);
  const before = await get(mover.page, '/api/v1/access/current', config.moverId); assert.equal(before.status, 200);

  const admin = await user('admin'), approver = await user('approver');
  // J11 step 3: people are found by name inside the actor's scope, with masked email; units are chosen by name.
  await access(admin.page);
  await admin.page.getByLabel('Nama atau email', {exact: true}).fill('Rina');
  await admin.page.getByRole('button', {name: 'Cari orang', exact: true}).click();
  await admin.page.getByText('m***@example.invalid', {exact: true}).waitFor();
  await shotJ11(admin.page, 'step3-people-access-search-desktop.png');
  const narrow = await user('admin', true); await access(narrow.page);
  await narrow.page.getByLabel('Nama atau email', {exact: true}).fill('Rina');
  await narrow.page.getByRole('button', {name: 'Cari orang', exact: true}).click();
  await narrow.page.getByText('m***@example.invalid', {exact: true}).waitFor();
  await shotJ11(narrow.page, 'step3-people-access-search-390.png'); await narrow.context.close();
  // Temporary delegation: the recipient is looked up by exact work email; "not found" and "not allowed" read the same.
  await admin.page.goto(new URL('/administration/delegations', origin).href);
  await admin.page.getByRole('heading', {name: 'Delegasi sementara', exact: true}).waitFor();
  await admin.page.getByRole('combobox', {name: 'Akses sumber', exact: true}).selectOption(config.delegationSourceId);
  await admin.page.getByLabel('Email kerja penerima', {exact: true}).fill('nobody@example.invalid');
  await admin.page.getByRole('button', {name: 'Periksa penerima', exact: true}).click();
  await admin.page.getByText('Penerima tidak dapat dipilih.', {exact: false}).waitFor();
  await admin.page.getByLabel('Email kerja penerima', {exact: true}).fill('mover@example.invalid');
  await admin.page.getByRole('button', {name: 'Periksa penerima', exact: true}).click();
  await admin.page.getByText('m***@example.invalid', {exact: false}).waitFor();
  await admin.page.getByRole('combobox', {name: 'Keanggotaan penerima', exact: true}).selectOption({label: 'PT Pembeli Contoh · Cabang Utara'});
  await shotJ11(admin.page, 'step3-people-delegation-recipient-desktop.png');
  // Join: a person with no unit yet becomes a member of Cabang Selatan after an independent approval.
  await access(admin.page); await pick(admin.page, 'Budi', 'Budi Bergabung');
  await expectUnits(admin.page, []);
  await admin.page.getByRole('button', {name: 'Ajukan keanggotaan', exact: true}).click();
  await admin.page.getByRole('combobox', {name: 'Cakupan keanggotaan', exact: true}).selectOption('buyingBranch');
  await admin.page.getByRole('combobox', {name: 'Organisasi pembeli', exact: true}).selectOption({label: 'PT Pembeli Contoh'});
  await admin.page.getByRole('combobox', {name: 'Cabang', exact: true}).selectOption({label: 'Cabang Selatan'});
  await shot(admin.page, 'step5-join-propose-desktop.png'); await shotJ11(admin.page, 'step3-people-unit-by-name-desktop.png');
  await admin.page.getByLabel('Alasan pengajuan', {exact: true}).fill('Bergabung dengan Cabang Selatan');
  await admin.page.getByRole('button', {name: 'Ajukan untuk persetujuan', exact: true}).click();
  await admin.page.getByText('Pengajuan keanggotaan disimpan. Pemilik cakupan harus menyetujuinya.', {exact: true}).waitFor();
  await decide(approver.page, 'Keanggotaan untuk Budi Bergabung');
  await access(admin.page); await pick(admin.page, 'Budi', 'Budi Bergabung');
  await expectUnits(admin.page, ['PT Pembeli Contoh · Cabang Selatan']);
  await shot(admin.page, 'step5-join-effective-desktop.png');

  // Move: Rina moves from Cabang Utara to Cabang Selatan with her role, in one approved change.
  await access(admin.page); await pick(admin.page, 'Rina', 'Rina Pindah');
  await expectUnits(admin.page, ['PT Pembeli Contoh · Cabang Utara', 'PT Pembeli Contoh · Cabang Utara']);
  await shot(admin.page, 'step5-effective-before-move-desktop.png');
  await admin.page.getByRole('button', {name: 'Pindahkan', exact: true}).click();
  const move = admin.page.getByRole('form', {name: 'Pindahkan keanggotaan'});
  await move.getByRole('combobox', {name: 'Organisasi pembeli', exact: true}).selectOption({label: 'PT Pembeli Contoh'});
  await move.getByRole('combobox', {name: 'Cabang', exact: true}).selectOption({label: 'Cabang Selatan'});
  await move.getByLabel('Alasan pemindahan', {exact: true}).fill('Rotasi ke Cabang Selatan');
  await shot(admin.page, 'step5-move-propose-desktop.png');
  await move.getByRole('button', {name: 'Ajukan pemindahan', exact: true}).click();
  await admin.page.getByText('Pengajuan pemindahan disimpan. Petugas lain harus menyetujuinya.', {exact: true}).waitFor();
  // The proposer cannot approve their own move.
  await access(admin.page); await admin.page.getByRole('button', {name: /^Pemindahan keanggotaan untuk Rina Pindah/}).click();
  assert.equal(await admin.page.getByRole('button', {name: 'Tinjau dan setujui', exact: true}).count(), 0);
  await approver.page.goto('about:blank');
  await access(approver.page); await approver.page.getByRole('button', {name: /^Pemindahan keanggotaan untuk Rina Pindah/}).click();
  await approver.page.getByText('Dari PT Pembeli Contoh · Cabang Utara ke PT Pembeli Contoh · Cabang Selatan', {exact: false}).waitFor();
  await shot(approver.page, 'step5-move-review-desktop.png');
  await decide(approver.page, 'Pemindahan keanggotaan untuk Rina Pindah');

  const after = await get(mover.page, '/api/v1/access/current', config.moverId);
  assert.ok(after.status === 401 || after.status === 403, 'old session kept access: ' + after.status);
  await access(admin.page); await pick(admin.page, 'Rina', 'Rina Pindah');
  await expectUnits(admin.page, ['PT Pembeli Contoh · Cabang Selatan', 'PT Pembeli Contoh · Cabang Selatan']);
  await shot(admin.page, 'step5-effective-after-move-desktop.png');
  const mobile = await user('admin', true); await access(mobile.page); await pick(mobile.page, 'Rina', 'Rina Pindah');
  await effective(mobile.page).waitFor(); await shot(mobile.page, 'step5-effective-after-move-390.png');

  // Leave: suspending the membership ends the access at once; the review then lists nothing in effect.
  await admin.page.getByRole('button', {name: 'Tangguhkan', exact: true}).click();
  await admin.page.getByLabel('Alasan keputusan', {exact: true}).fill('Keluar dari unit');
  await admin.page.getByRole('button', {name: 'Simpan keputusan', exact: true}).click();
  await admin.page.getByText('Perubahan akses telah disimpan.', {exact: true}).waitFor();
  await admin.page.getByText('Orang ini tidak memiliki akses yang berlaku saat ini.', {exact: true}).waitFor();
  await shot(admin.page, 'step5-leave-desktop.png');
  await mobile.page.reload(); await access(mobile.page); await pick(mobile.page, 'Rina', 'Rina Pindah');
  await mobile.page.getByText('Orang ini tidak memiliki akses yang berlaku saat ini.', {exact: true}).waitFor();
  await shot(mobile.page, 'step5-leave-390.png');

  // History names the people and units instead of their references.
  await admin.page.goto(new URL('/administration/history', origin).href);
  await admin.page.getByRole('heading', {name: 'Riwayat perubahan akses', exact: true}).waitFor();
  await pick(admin.page, 'Rina', 'Rina Pindah');
  await admin.page.getByRole('button', {name: 'Tampilkan riwayat', exact: true}).click();
  await admin.page.getByRole('heading', {name: 'Keanggotaan dipindahkan', exact: true}).waitFor();
  await shot(admin.page, 'step5-history-desktop.png'); await shotJ11(admin.page, 'step3-people-history-names-desktop.png');
  // The unit list narrows the history to one unit by its name; the unit is never typed.
  await admin.page.getByRole('button', {name: 'Tampilkan semua orang dan unit', exact: true}).click();
  const unitFilter = admin.page.getByLabel('Unit (opsional)');
  const unitNames = await unitFilter.locator('option').allTextContents();
  for (const name of ['Cabang Utara', 'Cabang Selatan']) assert.ok(unitNames.includes(name), name);
  await unitFilter.selectOption({label: 'Cabang Selatan'});
  await admin.page.getByText('Hanya riwayat', {exact: false}).waitFor();
  await admin.page.getByRole('button', {name: 'Tampilkan riwayat', exact: true}).click();
  await admin.page.getByRole('heading', {name: 'Hasil pemeriksaan', exact: true}).waitFor();
  await shotJ11(admin.page, 'step3-history-unit-filter.png');
  await admin.page.setViewportSize({width: 390, height: 844}); await shotJ11(admin.page, 'step3-history-unit-filter-390.png');
  await admin.page.setViewportSize({width: 1280, height: 960});
  assert.deepEqual(errors, []);
  const proof = {syntheticLocal: true, join: true, move: true, leave: true, oldSessionDenied: after.status, selfApprovalHidden: true};
  writeFileSync(resolve(directory, 'proof.json'), JSON.stringify(proof, null, 2));
  console.log('REAL_ACCESS_PEOPLE_BROWSER_PASS ' + JSON.stringify(proof));
} catch (error) {
  for (const {who, page} of pages) await page.screenshot({path: resolve(directory, 'failure-' + who + '.png'), fullPage: true}).catch(() => {});
  console.error(error); process.exitCode = 1;
} finally {
  let timer;
  try {
    await Promise.race([(async () => {
      if (browser) await browser.close(); for (const socket of sockets) socket.destroy();
      for (const server of [tunnel, edge, frontend]) if (server) await new Promise(yes => server.close(yes)); await app.close();
    })(), new Promise((_, no) => { timer = setTimeout(() => no(new Error('Access people fixture cleanup exceeded 10 seconds')), 10000); })]);
  } catch (error) { console.error(error); process.exitCode = 1; }
  finally { clearTimeout(timer); }
}
