import assert from 'node:assert/strict';
import {resolve} from 'node:path';

// J15: the operator health page through the real API shows every runtime dependency with its state, check time and one
// sentence on what to do; an account without technical.configure is refused by the page and by the API.
export async function verifyOperatorHealthBrowser({config, operator, user, origin, directory}) {
  const query = (page, actor) => page.evaluate(async actor => {
    const csrfResponse = await fetch('/api/v1/identity/csrf', {credentials: 'same-origin', cache: 'no-store', redirect: 'error', signal: AbortSignal.timeout(30000)});
    if (!csrfResponse.ok) throw new Error('Actual CSRF unavailable');
    const csrf = await csrfResponse.json();
    const response = await fetch('/api/v1/operations/health/query', {method: 'POST', credentials: 'same-origin', cache: 'no-store', redirect: 'error',
      signal: AbortSignal.timeout(30000), headers: {'Content-Type': 'application/json', 'X-CSRF-Token': csrf.requestToken, 'X-Expected-Actor-Id': actor},
      body: JSON.stringify({purpose: 'operator-health'})});
    return {status: response.status, body: await response.text()};
  }, actor);
  const page = operator.page; page.setDefaultTimeout(30000); await page.setViewportSize({width: 1440, height: 1000});
  await page.goto(origin.origin + '/operations/health');
  const table = page.getByRole('table', {name: 'Keadaan setiap layanan pendukung', exact: true});
  await table.waitFor();
  for (const [label, state] of Object.entries(config.expectedStates)) {
    const row = table.getByRole('row').filter({has: page.getByRole('rowheader', {name: label, exact: true})});
    assert.equal(await row.count(), 1, label);
    assert.match(await row.innerText(), new RegExp('\\b' + state + '\\b'), label + ' reads ' + state);
    assert.match(await row.innerText(), /\d{2}[.:]\d{2}[.:]\d{2}/, label + ' shows its check time');
  }
  assert.equal(await table.getByRole('row').count(), 1 + 8, 'a header row and eight dependencies');
  const text = await page.locator('body').innerText();
  assert.match(text, /Perlu tindakan sekarang/);
  for (const secret of config.forbidden) assert.ok(!text.includes(secret), 'the page never shows ' + secret);
  const allowed = await query(page, config.operatorId); assert.equal(allowed.status, 200);
  for (const secret of config.forbidden) assert.ok(!allowed.body.includes(secret), 'the API never returns ' + secret);
  for (const width of [1440, 390]) {
    await page.setViewportSize({width, height: 1000});
    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true, 'no sideways scroll at ' + width);
    await page.screenshot({path: resolve(directory, 'operator-health-' + width + '.png'), fullPage: true});
    if (config.evidenceDirectory) await page.screenshot({path: resolve(config.evidenceDirectory, width === 1440 ? '05-health-page.png' : '06-health-page-390.png'), fullPage: true});
  }

  const denied = await user(config.deniedToken); denied.page.setDefaultTimeout(30000); await denied.page.setViewportSize({width: 1440, height: 1000});
  await denied.page.goto(origin.origin + '/operations/health');
  await denied.page.getByRole('heading', {name: 'Halaman ini di luar tugas akun Anda', exact: true}).waitFor();
  assert.equal(await denied.page.getByRole('table', {name: 'Keadaan setiap layanan pendukung', exact: true}).count(), 0);
  const refused = await query(denied.page, config.deniedId); assert.equal(refused.status, 403);
  await denied.page.screenshot({path: resolve(directory, 'operator-health-denied-1440.png'), fullPage: true});
  console.log('REAL_OPERATOR_HEALTH_BROWSER_PASS ' + JSON.stringify({dependencies: Object.keys(config.expectedStates).length, deniedStatus: refused.status}));
}
