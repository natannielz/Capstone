import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { mkdir } from 'node:fs/promises';
import { resolve, join } from 'node:path';
import { fileURLToPath } from 'node:url';

// Fixture-only browser check (J11 step 3): staff pick a return receipt by its number and date and page back to older ones, never typing an id.
// Run against an isolated preview of the built frontend. UNIT_TOKO_PREVIEW_URL, UNIT_TOKO_PLAYWRIGHT_PACKAGE, UNIT_TOKO_BROWSER_CHANNEL and UNIT_TOKO_BROWSER_OUTPUT are portable overrides.
const base = process.env.UNIT_TOKO_PREVIEW_URL || 'http://127.0.0.1:3118';
assert.ok(['127.0.0.1', 'localhost', '[::1]'].includes(new URL(base).hostname), 'Use a loopback preview');
const require = createRequire(process.env.UNIT_TOKO_PLAYWRIGHT_PACKAGE ? resolve(process.env.UNIT_TOKO_PLAYWRIGHT_PACKAGE) : import.meta.url);
const { chromium } = require('playwright');
const output = process.env.UNIT_TOKO_BROWSER_OUTPUT || fileURLToPath(new URL('../../tmp/evidence/J11/', import.meta.url));
await mkdir(output, { recursive: true });
const browser = await chromium.launch({ headless: true, channel: process.env.UNIT_TOKO_BROWSER_CHANNEL || (process.platform === 'win32' ? 'msedge' : undefined) });
const actor = '9007199254740993', caseId = '500', invoiceId = '600', recordNo = id => 'RTR-' + String(id).padStart(6, '0');
const reported = [{ receiptId: '93', skuId: '94', reportedBaseUnits: '40' }];
const source = { invoiceId, binding: 'a'.repeat(64), number: '100/103/2026/1', buyerName: 'Cabang Tebet', sellerName: 'Omi', issuedAt: '2026-10-01T03:00:00Z',
  lines: [{ orderId: '91', shipmentId: '92', receiptId: '93', skuId: '94', skuCode: 'ATK01', productName: 'Kertas', packageLabel: 'Karton', baseUnitsPerPackage: 12, baseUnitCode: 'rim', acceptedBaseUnits: '60' }] };
const owner = { id: caseId, revision: '2', requestedAt: '2026-10-01T03:01:00Z', state: 'return_authorized', issue: 'damaged', reportedProblem: 'Barang rusak', source, lines: reported,
  decision: { caseId, invoiceId, revision: '2', binding: 'b'.repeat(64), state: 'return_authorized', decidedAt: '2026-10-01T03:02:00Z', publicExplanation: 'Pengembalian untuk pemeriksaan', lines: reported } };
// 27 receipts, the newest 25 come with the view and the two oldest only on request.
const receipt = revision => ({ id: String(300 + revision), revision: String(revision), receivedAt: new Date(Date.parse('2026-10-02T03:00:00Z') + revision * 3600000).toISOString().replace('.000Z', 'Z'),
  publicNote: 'Penerimaan retur ke-' + revision, lines: [{ receiptId: '93', skuId: '94', receivedBaseUnits: '1', observedCondition: 'opened' }] });
const returnsView = { caseId, invoiceId, revision: '27', binding: 'c'.repeat(64), limits: [{ receiptId: '93', skuId: '94', warehouseId: '112', authorizedBaseUnits: '40', receivedBaseUnits: '27' }],
  recent: Array.from({ length: 25 }, (_, index) => receipt(27 - index)), hasEarlier: true };
const now = Date.now(), iso = offset => new Date(now + offset).toISOString().replace(/\.\d+Z$/, 'Z');
const actions = ['case.read', 'case.manage', 'invoice.read', 'payment.review.read', 'disbursement.record', 'credit.approve', 'refund.approve'];
const checks = [];
try {
  for (const [name, width, height] of [['desktop', 1365, 1000], ['mobile', 390, 844]]) {
    const context = await browser.newContext({ viewport: { width, height }, locale: 'id-ID', timezoneId: 'Asia/Jakarta', serviceWorkers: 'block' });
    await context.addCookies([{ name: '__Host-ut_session', value: 'synthetic-check', domain: new URL(base).hostname, path: '/', secure: true, httpOnly: true, sameSite: 'Lax' }]);
    const page = await context.newPage(); page.setDefaultTimeout(15000); const errors = [], earlier = []; page.on('pageerror', error => errors.push(error.message));
    await page.route('**/*', async route => {
      const request = route.request(), url = new URL(request.url()); if (url.origin !== new URL(base).origin) return route.abort(); if (!url.pathname.startsWith('/api/v1')) return route.continue();
      const answer = (body, status = 200) => route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body), headers: { 'Cache-Control': 'no-store' } });
      const path = url.pathname;
      if (path === '/api/v1/identity/csrf') return answer({ requestToken: 'fixture-csrf' });
      if (path === '/api/v1/identity/session') return answer({ authenticated: true, account: { userId: actor, displayName: 'Petugas Finance', verifiedEmail: 'finance@example.invalid' }, factorCompletedAt: iso(-60000), freshFactorUntil: iso(240000),
        idleExpiresAt: iso(1800000), absoluteExpiresAt: iso(7200000), serverTime: iso(0), stepUpOperations: [] });
      if (path === '/api/v1/access/current') return answer({ userId: actor, grantVersion: '1', status: 'active', memberships: [], grants: [], scopes: [], allowedActions: actions });
      if (path === '/api/v1/fulfillment/cases/query') return answer({ items: [owner], hasMore: false });
      if (path === '/api/v1/fulfillment/cases/' + caseId + '/query') return answer(owner);
      if (/\/returns\/(?:preview\/)?query$/.test(path)) return answer(returnsView);
      if (path === '/api/v1/fulfillment/cases/' + caseId + '/returns/earlier/query') { earlier.push(request.postDataJSON()); return answer({ items: [receipt(2), receipt(1)], hasMore: false }); }
      return answer({ code: 'not_mocked', path }, 404);
    });
    await page.goto(base + '/fulfillment/cases');
    await page.getByRole('button', { name: 'Buka keluhan KLH-' + String(caseId).padStart(6, '0'), exact: true }).click();
    for (const [region, load, label] of [['Persetujuan finansial retur independen', 'Muat penerimaan retur untuk Finance', 'Penerimaan barang retur'], ['Pencatatan bukti refund', 'Muat retur untuk pencatatan refund', 'Penerimaan barang retur untuk refund']]) {
      const panel = page.getByRole('region', { name: region, exact: true }); await panel.waitFor(); earlier.length = 0;
      await panel.getByRole('button', { name: load, exact: true }).click();
      const select = panel.getByRole('combobox', { name: new RegExp('^' + label) }); await select.waitFor(); assert.equal(await select.locator('option').count(), 25);
      assert.ok((await select.locator('option').first().textContent()).startsWith('Retur ' + recordNo(327) + ' · '), 'newest receipt first, named by its number');
      assert.equal(await panel.getByRole('textbox').count(), 0, 'no id is typed to pick a receipt');
      await panel.getByRole('button', { name: 'Muat penerimaan retur yang lebih lama', exact: true }).click();
      await page.waitForFunction(([title, text]) => [...document.querySelectorAll('section[aria-label="' + title + '"] option')].length === 27, [region, '']);
      assert.deepEqual(earlier, [{ purpose: 'after-sales-return-earlier', beforeRevision: '3' }]); assert.equal(await panel.getByRole('button', { name: 'Muat penerimaan retur yang lebih lama' }).count(), 0, 'nothing older remains');
      await select.selectOption({ label: await select.locator('option', { hasText: recordNo(301) }).textContent() }); assert.equal(await select.inputValue(), '301');
      assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true, 'no horizontal overflow at ' + width);
      await panel.scrollIntoViewIfNeeded(); await panel.screenshot({ path: join(output, 'step3-return-receipt-picker-' + (region.startsWith('Persetujuan') ? 'approval' : 'payout') + (name === 'mobile' ? '-390' : '') + '.png') });
      checks.push(name + ': ' + region);
    }
    assert.deepEqual(errors, []); await context.close();
  }
  console.log('return receipt picker checks passed: ' + checks.join('; '));
} finally { await browser.close(); }
