// Actual rendered CaseWorkspace + order timeline + .NET + Mongo. Synthetic local fixture only.
// The store approver approves a replacement in the case review panel; the buyer then confirms it in the order timeline.
import assert from 'node:assert/strict';
import { mkdirSync, writeFileSync } from 'node:fs';
import { resolve } from 'node:path';
const recordNo = (prefix, id) => prefix + '-' + String(id).padStart(6, '0');

export async function verifyReplacementBrowser({ config, actor, user, origin }) {
  const { page } = actor, returnNo = recordNo('RTR', config.returnId), caseNo = recordNo('KLH', config.caseId), screenshots = [], writes = [];
  mkdirSync(config.evidenceDirectory, { recursive: true });
  const watch = current => current.on('response', async response => {
    const request = response.request(), path = new URL(response.url()).pathname;
    if (request.method() === 'POST' && /\/replacement$|\/replacements\/[1-9][0-9]*\/confirm$/.test(path)) {
      const headers = await request.allHeaders(); writes.push({ path, status: response.status(), key: headers['idempotency-key'], actor: headers['x-expected-actor-id'] });
    }
  });
  watch(page);
  async function screen(current, name) {
    assert.equal(await current.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true, name + ' must not scroll sideways');
    const file = resolve(config.evidenceDirectory, name + '.png'); await current.screenshot({ path: file, fullPage: true }); screenshots.push(file);
  }
  async function openPanel(current) {
    await current.goto(origin.origin + '/fulfillment/cases');
    await current.getByRole('heading', { name: 'Keluhan barang', exact: true, level: 1 }).waitFor();
    await current.getByRole('button', { name: `Buka keluhan ${caseNo}`, exact: true }).click();
    const detail = current.getByRole('region', { name: 'Rincian keluhan', exact: true });
    await detail.getByRole('heading', { name: `Keluhan ${caseNo}`, exact: true }).waitFor();
    const returns = detail.getByRole('region', { name: 'Penerimaan retur', exact: true });
    await returns.getByRole('button', { name: 'Perbarui riwayat retur', exact: true }).click();
    const inspected = returns.getByRole('region', { name: `Pemeriksaan retur ${returnNo}`, exact: true });
    await inspected.getByRole('button', { name: `Lihat hasil pemeriksaan ${returnNo}`, exact: true }).click();
    await inspected.getByRole('region', { name: 'Hasil pemeriksaan barang', exact: true }).waitFor();
    await inspected.getByRole('button', { name: `Lihat pengajuan penyelesaian ${config.returnId}`, exact: true }).click();
    const panel = inspected.getByRole('region', { name: `Penggantian barang ${returnNo}`, exact: true }); await panel.waitFor(); return panel;
  }

  // Store approver: the review panel is the confirmation. Product, quantity, reason and "no stock, no charge" are visible before the click.
  await page.setViewportSize({ width: 1280, height: 900 });
  const panel = await openPanel(page), form = panel.getByRole('form', { name: 'Tinjau dan setujui penggantian', exact: true }); await form.waitFor();
  const review = await form.innerText();
  for (const text of [config.productName, 'Alasan:', 'Penyelesaian barang yang diperiksa', 'Persetujuan ini belum memesan stok dan tidak ada tagihan. Pembeli harus mengonfirmasi lebih dulu.'])
    assert.ok(review.includes(text), 'review panel must show: ' + text);
  assert.equal(await form.getByLabel(/^Jumlah kemasan/).inputValue(), '1');
  const submit = form.getByRole('button', { name: 'Setujui penggantian', exact: true }); assert.equal(await submit.isDisabled(), true);
  await form.getByLabel('Catatan persetujuan (internal)').fill(config.approvalNote);
  await form.getByRole('checkbox').focus(); await page.keyboard.press('Space'); assert.equal(await form.getByRole('checkbox').isChecked(), true);
  assert.equal(await submit.isEnabled(), true); await submit.focus(); await screen(page, 'replacement-confirm');
  await page.keyboard.press('Enter');
  const approved = panel.getByRole('region', { name: 'Penggantian disetujui', exact: true }); await approved.waitFor();
  await approved.getByText('Menunggu konfirmasi pembeli. Stok belum dipesan dan tidak ada tagihan.', { exact: true }).waitFor();
  assert.equal(await panel.getByRole('form', { name: 'Tinjau dan setujui penggantian' }).count(), 0);
  await screen(page, 'replacement-approved');
  assert.equal(writes.length, 1); assert.equal(writes[0].status, 200); assert.equal(writes[0].actor, config.approverId);

  // Buyer: the facts stay visible, then one keyboard confirmation reserves stock.
  const buyerSession = await user(config.buyerToken), buyer = buyerSession.page; watch(buyer); await buyer.setViewportSize({ width: 1280, height: 900 });
  await buyer.goto(origin.origin + '/ordering/orders');
  await buyer.getByRole('button', { name: 'Lihat rincian pesanan ' + recordNo('PSN', config.orderId), exact: true }).click();
  const timeline = buyer.getByRole('region', { name: 'Riwayat pemenuhan dan penyelesaian', exact: true }); await timeline.waitFor();
  const section = timeline.getByRole('region', { name: 'Penggantian barang', exact: true });
  await section.getByText(`Penggantian barang untuk retur ${returnNo}`, { exact: true }).waitFor();
  const facts = await section.innerText();
  for (const text of [config.productName, 'Jumlah: 1 ', 'Tidak ada tagihan tambahan. Keluhan ini diselesaikan dengan barang, bukan pengembalian dana.',
    'Saat Anda mengonfirmasi, stok toko langsung dipesan untuk Anda dan barang disiapkan untuk dikirim.']) assert.ok(facts.includes(text), 'buyer panel must show: ' + text);
  assert.doesNotMatch(facts, new RegExp(config.approvalNote.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')));
  await section.scrollIntoViewIfNeeded(); await screen(buyer, 'replacement-buyer');
  await buyer.setViewportSize({ width: 390, height: 844 });
  for (const text of ['Tidak ada tagihan tambahan.', 'stok toko langsung dipesan']) await section.getByText(new RegExp(text)).waitFor();
  await section.scrollIntoViewIfNeeded(); await screen(buyer, 'replacement-buyer-390');
  const confirm = section.getByRole('button', { name: 'Konfirmasi dan pesan stok penggantian', exact: true }); await confirm.focus(); await buyer.keyboard.press('Enter');
  await section.getByText(/Anda mengonfirmasi .* Stok sudah dipesan; pengiriman mengikuti alur pengiriman biasa\./).waitFor();
  assert.equal(await confirm.count(), 0); assert.equal(writes.length, 2); assert.equal(writes[1].status, 200); assert.equal(writes[1].actor, config.buyerId);

  // Back in the store: the case shows the confirmed replacement and the link to the usual delivery flow.
  const confirmed = (await openPanel(page)).getByRole('region', { name: 'Penggantian dikonfirmasi', exact: true }); await confirmed.waitFor();
  await confirmed.getByText('Stok sudah dipesan untuk pembeli. Pengiriman diproses lewat alur pengiriman biasa; tidak ada tagihan baru.', { exact: true }).waitFor();
  assert.equal(await confirmed.getByRole('link', { name: 'Buka pengiriman', exact: true }).getAttribute('href'), '/fulfillment/shipments');
  await screen(page, 'replacement-delivery');
  writeFileSync(config.proofPath, JSON.stringify({ localSyntheticOnly: true, hostedProviderAcceptance: false, actualBrowserApiMongo: true, caseId: config.caseId, returnId: config.returnId,
    orderId: config.orderId, approvalKey: writes[0].key, confirmationKey: writes[1].key, writes, keyboard: true, mobile390: true, screenshotPaths: screenshots }, null, 2) + '\n', { encoding: 'utf8', flag: 'wx' });
  console.log('REAL_REPLACEMENT_BROWSER_PASS ' + JSON.stringify({ proofPath: config.proofPath, returnId: config.returnId, writes: writes.length, localSyntheticOnly: true, hostedProviderAcceptance: false }));
}
