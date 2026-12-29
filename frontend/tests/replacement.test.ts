import { test } from 'node:test';
import assert from 'node:assert/strict';
import { createUnitTokoClient } from '../src/api/client';
import { AccessFailure } from '../src/modules/administration/workflow';
import { createReplacementGateway, parseReplacementItems, parseReplacementResult, parseReplacementView, replacementMessage } from '../src/modules/fulfillment/replacement-client';

const actor = '9007199254740993', caseId = '9223372036854775807', returnId = '9007199254740996', orderId = '9007199254740997';
const awaiting = { caseId, returnId, state: 'awaiting', skuId: '94', baseUnitsPerPackage: 12, maxPackages: 3, packages: null, canApprove: true, needsOtherApprover: false,
  resolutionHash: 'a'.repeat(64), approvedAt: null, confirmedAt: null };
const approvedView = { ...awaiting, state: 'approved', packages: 2, canApprove: false, resolutionHash: null, approvedAt: '2026-10-01T03:05:00Z' };
const item = { id: returnId, caseId, state: 'approved', skuId: '94', productName: 'Kertas', packageLabel: 'Karton', baseUnitCode: 'rim', packages: 2, baseUnitsPerPackage: 12,
  approvedAt: '2026-10-01T03:05:00Z', confirmedAt: null, recordHash: 'b'.repeat(64) };
const saved = (state: 'approved' | 'confirmed') => ({ returnId, caseId, orderId, suborderId: '5', skuId: '94', packages: 2, state, stockReserved: state === 'confirmed', at: '2026-10-01T03:06:00Z',
  operation: 'ordering.replacement.' + (state === 'approved' ? 'approve' : 'confirm') });

test('the approval hash is shown only to a person who can approve an awaiting replacement', () => {
  assert.deepEqual(parseReplacementView(awaiting, caseId, returnId), awaiting);
  assert.deepEqual(parseReplacementView(approvedView, caseId, returnId), approvedView);
  assert.throws(() => parseReplacementView({ ...approvedView, resolutionHash: 'a'.repeat(64) }, caseId, returnId), { code: 'replacement_response_invalid' });
  assert.throws(() => parseReplacementView({ ...awaiting, resolutionHash: null }, caseId, returnId), { code: 'replacement_response_invalid' });
  assert.throws(() => parseReplacementView(awaiting, '1', returnId), { code: 'replacement_response_invalid' });
  assert.throws(() => parseReplacementView({ ...approvedView, state: 'confirmed' }, caseId, returnId), { code: 'replacement_response_invalid' });
});

test('approval sends the signed hash with one idempotency key and refuses a count outside the limit before any request', async () => {
  const requests: Request[] = [];
  const gateway = createReplacementGateway(createUnitTokoClient({ baseUrl: 'https://unit-toko.test', fetch: async request => {
    assert.ok(request instanceof Request); if (request.url.endsWith('/identity/csrf')) return Response.json({ requestToken: 'csrf' }); requests.push(request);
    assert.equal(request.headers.get('X-Expected-Actor-Id'), actor); assert.equal(request.headers.get('X-CSRF-Token'), 'csrf');
    if (request.url.endsWith('/replacement/query')) return Response.json(awaiting);
    return Response.json(saved('approved'));
  } }));
  const view = await gateway.read(actor, caseId, returnId); assert.deepEqual(await requests[0].clone().json(), { purpose: 'after-sales-replacement' });
  await assert.rejects(() => gateway.approve(actor, view, 4, 'Catatan', 'k1', () => true), { code: 'invalid_replacement' });
  await assert.rejects(() => gateway.approve(actor, view, 2, '  ', 'k1', () => true), { code: 'invalid_replacement' });
  await assert.rejects(() => gateway.approve(actor, view, 2, 'Catatan', 'k1', () => false), { status: 409 }); assert.equal(requests.length, 1);
  const result = await gateway.approve(actor, view, 2, 'Catatan', 'k1', () => true);
  assert.equal(result.stockReserved, false); assert.equal(requests[1].headers.get('Idempotency-Key'), 'k1');
  assert.deepEqual(await requests[1].clone().json(), { resolutionHash: 'a'.repeat(64), packages: 2, reason: 'Catatan' });
  await assert.rejects(() => gateway.approve(actor, { ...view, canApprove: false, resolutionHash: null }, 2, 'Catatan', 'k2', () => true), { code: 'invalid_replacement' });
});

test('confirmation binds to the record hash and must report reserved stock', async () => {
  const gateway = createReplacementGateway(createUnitTokoClient({ baseUrl: 'https://unit-toko.test', fetch: async request => {
    assert.ok(request instanceof Request); if (request.url.endsWith('/identity/csrf')) return Response.json({ requestToken: 'csrf' });
    assert.ok(request.url.endsWith('/api/v1/ordering/replacements/' + returnId + '/confirm')); assert.equal(request.headers.get('Idempotency-Key'), 'k3');
    assert.deepEqual(await request.clone().json(), { recordHash: 'b'.repeat(64), reason: 'Alasan' });
    return Response.json(saved('confirmed'));
  } }));
  const confirmed = await gateway.confirm(actor, parseReplacementItems({ orderId, items: [item], hasMore: false }, orderId).items[0], 'Alasan', 'k3');
  assert.equal(confirmed.stockReserved, true);
  assert.throws(() => parseReplacementResult({ ...saved('confirmed'), stockReserved: false }, returnId, 'confirmed'), { code: 'replacement_response_invalid' });
  assert.throws(() => parseReplacementResult(saved('approved'), returnId, 'confirmed'), { code: 'replacement_response_invalid' });
});

test('the timeline page keeps ids descending, matches the order and ties confirmation to its time', () => {
  assert.equal(parseReplacementItems({ orderId, items: [], hasMore: false }, orderId).items.length, 0);
  assert.throws(() => parseReplacementItems({ orderId: '1', items: [item], hasMore: false }, orderId), { code: 'replacement_response_invalid' });
  assert.throws(() => parseReplacementItems({ orderId, items: [item, item], hasMore: false }, orderId), { code: 'replacement_response_invalid' });
  assert.throws(() => parseReplacementItems({ orderId, items: [{ ...item, state: 'confirmed' }], hasMore: false }, orderId), { code: 'replacement_response_invalid' });
  assert.throws(() => parseReplacementItems({ orderId, items: [item], hasMore: true }, orderId), { code: 'replacement_response_invalid' });
});

test('each refusal gets its own plain message with a next step', () => {
  const message = (status: number, code: string) => replacementMessage(new AccessFailure(status, code));
  assert.match(message(403, 'independent_actor_required'), /orang lain/);
  assert.match(message(409, 'insufficient_stock'), /Stok.*tidak cukup.*belum ditagih/);
  assert.match(message(409, 'order_replacement_changed'), /sudah berubah.*Muat ulang/);
  assert.match(message(403, 'order_replacement_unavailable'), /belum bisa diproses/);
  assert.match(message(403, 'scope_denied'), /tidak boleh/);
  assert.match(message(403, 'step_up_required'), /Verifikasi dua langkah/);
  assert.equal(new Set([message(403, 'independent_actor_required'), message(409, 'insufficient_stock'), message(409, 'order_replacement_changed'), message(403, 'scope_denied')]).size, 4);
});
