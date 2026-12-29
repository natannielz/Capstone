// Actual rendered CaseWorkspace + .NET + Mongo. Synthetic local fixture only.
import assert from 'node:assert/strict';
import { writeFileSync } from 'node:fs';
import { resolve } from 'node:path';
const recordNo = (prefix, id) => prefix + '-' + String(id).padStart(6, '0');

export async function verifyCaseRejectionBrowser({ config, reviewer, user, origin, decisionWrites }) {
  const caseNo = recordNo('KLH', config.caseId), screenshotPaths = [];
  async function open(current) {
    await current.goto(origin.origin + '/fulfillment/cases');
    await current.getByRole('heading', { name: 'Keluhan barang', exact: true, level: 1 }).waitFor();
    await current.getByRole('button', { name: `Buka keluhan ${caseNo}`, exact: true }).click();
    const detail = current.getByRole('region', { name: 'Rincian keluhan', exact: true });
    await detail.getByRole('heading', { name: `Keluhan ${caseNo}`, exact: true }).waitFor();
    return detail;
  }
  async function screen(current, name) {
    assert.equal(await current.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
    const path = resolve(config.screenshotDirectory, name + '.png'); await current.screenshot({ path, fullPage: true }); screenshotPaths.push(path);
  }
  async function rejected(detail) {
    const decision = detail.getByRole('region', { name: 'Keputusan keluhan', exact: true });
    await decision.getByText(config.publicExplanation, { exact: true }).waitFor();
    assert.match(await detail.innerText(), /Pengajuan ditolak/);
    assert.equal(await decision.getByRole('listitem').count(), 0);
    assert.equal(await detail.getByRole('region', { name: 'Pemeriksaan keluhan', exact: true }).count(), 0);
    assert.equal(await detail.getByRole('region', { name: 'Penerimaan retur', exact: true }).count(), 0);
  }

  const staff = reviewer.page; await staff.setViewportSize({ width: 1280, height: 900 });
  const detail = await open(staff), panel = detail.getByRole('region', { name: 'Pemeriksaan keluhan', exact: true });
  await panel.getByRole('button', { name: 'Periksa kewenangan keputusan', exact: true }).click();
  await panel.getByLabel('Tindakan pemeriksaan').selectOption('reject');
  await panel.getByLabel('Penjelasan keputusan untuk pelanggan').fill(config.publicExplanation);
  await panel.getByLabel('Catatan pemeriksa internal').fill(config.privateReason);
  await panel.getByRole('button', { name: 'Tinjau keputusan keluhan', exact: true }).click();
  const confirm = panel.getByRole('region', { name: 'Konfirmasi keputusan keluhan', exact: true });
  await confirm.getByRole('heading', { name: 'Tolak pengajuan', exact: true }).waitFor();
  await confirm.getByText('Untuk pelanggan: ' + config.publicExplanation, { exact: true }).waitFor();
  await confirm.getByRole('checkbox').check();
  await confirm.getByRole('button', { name: 'Simpan keputusan keluhan', exact: true }).click();
  await rejected(detail);
  await screen(staff, 'rejected-case-store');
  assert.equal(decisionWrites.length, 1); assert.equal(decisionWrites[0].actor, config.reviewerId);

  // The buyer reads the same case from its own order timeline: state and public explanation only.
  const buyer = (await user(config.buyerToken)).page; await buyer.setViewportSize({ width: 1280, height: 900 });
  await buyer.goto(origin.origin + '/ordering/orders');
  await buyer.getByRole('button', { name: 'Lihat rincian pesanan PSN-' + String(config.orderId).padStart(6, '0'), exact: true }).click();
  const timeline = buyer.getByRole('region', { name: 'Riwayat pemenuhan dan penyelesaian', exact: true }); await timeline.waitFor();
  await timeline.getByText('Kasus ' + caseNo, { exact: true }).waitFor();
  await timeline.getByRole('button', { name: 'Periksa kasus ' + caseNo, exact: true }).click();
  await timeline.getByText(config.publicExplanation, { exact: true }).waitFor();
  await timeline.getByText(/^Kasus ditolak · Data dimuat/).waitFor();
  const privateText = new RegExp(config.privateReason.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'));
  assert.doesNotMatch(await buyer.locator('body').innerText(), privateText);
  await screen(buyer, 'rejected-case-buyer');
  await buyer.setViewportSize({ width: 390, height: 844 }); await timeline.getByText(config.publicExplanation, { exact: true }).waitFor();
  await screen(buyer, 'rejected-case-buyer-390');
  assert.equal(decisionWrites.length, 1);

  writeFileSync(config.proofPath, JSON.stringify({ localSyntheticOnly: true, actualBrowserApiMongo: true,
    decisionWriteCount: decisionWrites.length, decisionKey: decisionWrites[0].key, screenshotPaths }));
  console.log('REAL_CASE_REJECTION_BROWSER_PASS');
}
