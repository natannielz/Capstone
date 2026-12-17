import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { mkdir } from 'node:fs/promises';
import { resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

// Fixture-only browser check (J11 step 3): a new unit's parent is picked by name from the active units of the right kind, never typed as a number.
// Run against an isolated preview of the built frontend. UNIT_TOKO_PREVIEW_URL, UNIT_TOKO_PLAYWRIGHT_PACKAGE, UNIT_TOKO_BROWSER_CHANNEL and UNIT_TOKO_BROWSER_OUTPUT are portable overrides.
const base = process.env.UNIT_TOKO_PREVIEW_URL || 'http://127.0.0.1:3118';
assert.ok(['127.0.0.1', 'localhost', '[::1]'].includes(new URL(base).hostname), 'Use a loopback preview');
const require = createRequire(process.env.UNIT_TOKO_PLAYWRIGHT_PACKAGE ? resolve(process.env.UNIT_TOKO_PLAYWRIGHT_PACKAGE) : import.meta.url);
const { chromium } = require('playwright');
const output = process.env.UNIT_TOKO_BROWSER_OUTPUT || fileURLToPath(new URL('../../tmp/evidence/J11/', import.meta.url));
await mkdir(output, { recursive: true });
const browser = await chromium.launch({ headless: true, channel: process.env.UNIT_TOKO_BROWSER_CHANNEL || (process.platform === 'win32' ? 'msedge' : undefined) });
const actor = '9007199254740993', now = Date.now(), iso = offset => new Date(now + offset).toISOString().replace(/\.\d+Z$/, 'Z');
const unit = (id, kind, code, name, status = 'active', parentId = null) => ({ id, kind, code, name, parentId, status, scopeVersion: '1', profileVersion: '1', allowedActions: [] });
const units = [unit('101', 'buyingOrganization', 'PT-MAJU', 'PT Maju Jaya'), unit('102', 'buyingOrganization', 'CV-SEJAHTERA', 'CV Sejahtera'),
  unit('103', 'buyingOrganization', 'PT-LAMA', 'PT Lama Tutup', 'suspended'), unit('104', 'fulfillmentOrganization', 'OMI', 'Omi Pusat'),
  unit('105', 'branch', 'TEBET', 'Cabang Tebet', 'active', '101')];
const parentCalls = [];
try {
  for (const [name, width, height] of [['desktop', 1365, 1000], ['mobile', 390, 844]]) {
    const context = await browser.newContext({ viewport: { width, height }, locale: 'id-ID', timezoneId: 'Asia/Jakarta', serviceWorkers: 'block' });
    await context.addCookies([{ name: '__Host-ut_session', value: 'synthetic-check', domain: new URL(base).hostname, path: '/', secure: true, httpOnly: true, sameSite: 'Lax' }]);
    const page = await context.newPage(); page.setDefaultTimeout(15000); const errors = []; page.on('pageerror', error => errors.push(error.message));
    await page.route('**/*', async route => {
      const request = route.request(), url = new URL(request.url()); if (url.origin !== new URL(base).origin) return route.abort(); if (!url.pathname.startsWith('/api/v1')) return route.continue();
      const answer = (body, status = 200) => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body), headers: { 'Cache-Control': 'no-store' } });
      const path = url.pathname;
      if (path === '/api/v1/identity/csrf') return answer({ requestToken: 'fixture-csrf' });
      if (path === '/api/v1/identity/session') return answer({ authenticated: true, account: { userId: actor, displayName: 'Petugas Organisasi', verifiedEmail: 'org@example.invalid' }, factorCompletedAt: iso(-60000), freshFactorUntil: iso(240000),
        idleExpiresAt: iso(1800000), absoluteExpiresAt: iso(7200000), serverTime: iso(0), stepUpOperations: [] });
      if (path === '/api/v1/access/current') return answer({ userId: actor, grantVersion: '1', status: 'active', memberships: [], grants: [], scopes: [], allowedActions: ['organization.propose', 'organization.approve'] });
      if (path === '/api/v1/organizations') { parentCalls.push(url.searchParams.get('offset')); return answer({ allowedActions: ['propose'], items: units, total: String(units.length) }); }
      if (path === '/api/v1/organizations/proposals') return answer({ allowedActions: [], items: [], total: '0' });
      return answer({ code: 'not_mocked', path }, 404);
    });
    await page.goto(base + '/administration/organizations');
    await page.getByRole('button', { name: 'Tambah unit', exact: true }).click();
    const parent = page.getByLabel('Organisasi pembeli induk', { exact: true }); await parent.waitFor();
    await page.waitForFunction(() => [...document.querySelectorAll('select')].some(select => select.options[1]?.text.startsWith('PT-MAJU')));
    const options = await parent.locator('option').allTextContents();
    assert.deepEqual(options, ['Pilih unit induk', 'PT-MAJU · PT Maju Jaya', 'CV-SEJAHTERA · CV Sejahtera'], 'only active units of the parent kind, by code and name');
    assert.equal(await page.getByLabel(/^Referensi/).count(), 0, 'no field asks for a reference number');
    await parent.selectOption({ label: 'PT-MAJU · PT Maju Jaya' }); assert.equal(await parent.inputValue(), '101');
    await page.getByRole('heading', { name: 'Tambah unit', exact: true }).scrollIntoViewIfNeeded();
    await page.screenshot({ path: resolve(output, name === 'desktop' ? 'step3-organization-parent.png' : 'step3-organization-parent-390.png'), fullPage: true });
    assert.deepEqual(errors, []); await context.close();
  }
  console.log('ORGANIZATION_PARENT_PICKER_PASS list reads ' + parentCalls.length);
} finally { await browser.close(); }
