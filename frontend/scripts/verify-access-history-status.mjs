import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { mkdir } from 'node:fs/promises';
import { resolve, join } from 'node:path';
import { fileURLToPath } from 'node:url';

// Fixture-only browser check (J11 step 3): the access history shows a stored status through the Indonesian dictionary and names an unknown one honestly.
// Run against an isolated preview of the built frontend. UNIT_TOKO_PREVIEW_URL, UNIT_TOKO_PLAYWRIGHT_PACKAGE, UNIT_TOKO_BROWSER_CHANNEL and UNIT_TOKO_BROWSER_OUTPUT are portable overrides.
const base = process.env.UNIT_TOKO_PREVIEW_URL || 'http://127.0.0.1:3118';
assert.ok(['127.0.0.1', 'localhost', '[::1]'].includes(new URL(base).hostname), 'Use a loopback preview');
const require = createRequire(process.env.UNIT_TOKO_PLAYWRIGHT_PACKAGE ? resolve(process.env.UNIT_TOKO_PLAYWRIGHT_PACKAGE) : import.meta.url);
const { chromium } = require('playwright');
const output = process.env.UNIT_TOKO_BROWSER_OUTPUT || fileURLToPath(new URL('../../tmp/evidence/J11/', import.meta.url));
await mkdir(output, { recursive: true });
const browser = await chromium.launch({ headless: true, channel: process.env.UNIT_TOKO_BROWSER_CHANNEL || (process.platform === 'win32' ? 'msedge' : undefined) });
const actor = '9007199254740993', scope = { kind: 'buyingBranch', organizationId: '10', branchId: '11', divisionId: null, shopId: null, warehouseId: null, channelId: null };
const entry = (id, operation, status) => ({ id, operation, actorId: actor, subjectId: '9007199254740994', scope, createdAt: '2026-10-01T03:00:00Z', reason: 'Tinjauan cabang', resourceId: '700', beforeVersion: '1', afterVersion: '2', status });
try {
  for (const [name, width, height] of [['desktop', 1365, 900], ['mobile', 390, 844]]) {
    const context = await browser.newContext({ viewport: { width, height }, locale: 'id-ID', timezoneId: 'Asia/Jakarta', serviceWorkers: 'block' });
    await context.addCookies([{ name: '__Host-ut_session', value: 'synthetic-check', domain: new URL(base).hostname, path: '/', secure: true, httpOnly: true, sameSite: 'Lax' }]);
    const page = await context.newPage(); page.setDefaultTimeout(15000); const errors = []; page.on('pageerror', error => errors.push(error.message));
    await page.route('**/*', async route => {
      const url = new URL(route.request().url()); if (url.origin !== new URL(base).origin) return route.abort(); if (!url.pathname.startsWith('/api/v1')) return route.continue();
      const answer = body => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(body), headers: { 'Cache-Control': 'no-store' } });
      if (url.pathname === '/api/v1/identity/csrf') return answer({ requestToken: 'fixture-csrf' });
      if (url.pathname === '/api/v1/access/current') return answer({ userId: actor, grantVersion: '1', status: 'active', memberships: [], grants: [], scopes: [], allowedActions: ['access.approve', 'access.revoke'] });
      if (url.pathname === '/api/v1/access/history/query') return answer({ total: '3', items: [entry('3', 'access.grant.approved', 'approved'), entry('2', 'access.membership.suspended', 'suspended'), entry('1', 'access.grant.proposed', 'quarantined')] });
      return route.fulfill({ status: 404, contentType: 'application/json', body: '{"code":"not_mocked"}' });
    });
    await page.goto(base + '/administration/history'); await page.getByRole('button', { name: 'Tampilkan riwayat', exact: true }).click();
    const list = page.getByRole('list').filter({ hasText: 'Catatan 3' }); await list.waitFor();
    const text = await list.innerText();
    assert.ok(text.includes('Catatan 3 · Disetujui'), 'approved reads in Indonesian'); assert.ok(text.includes('Catatan 2 · Ditangguhkan'), 'suspended reads in Indonesian');
    assert.ok(text.includes('Catatan 1 · Status tidak dikenal (quarantined)'), 'an unknown code is named as unknown'); assert.ok(!/ · (approved|suspended)\b/.test(text), 'no stored code is shown as a label');
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true, 'no horizontal overflow at ' + width);
    assert.deepEqual(errors, []); await page.screenshot({ path: join(output, 'step3-access-history' + (name === 'mobile' ? '-390' : '') + '.png'), fullPage: true }); await context.close();
  }
  console.log('access history status check passed');
} finally { await browser.close(); }
