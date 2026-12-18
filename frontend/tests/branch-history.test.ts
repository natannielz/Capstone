import { test } from 'node:test';
import assert from 'node:assert/strict';
import { branchHistoryLabel, parseBranchHistoryPage, parseBranchHistoryTargets } from '../src/modules/ordering/branch-history-client';
import { identityDestinations, isStaffActor } from '../src/modules/identity/identity-workflow';

const context = { organizationId: '10', branchId: '11', divisionId: null };
const target = { context, branchName: 'Cabang Lama', divisionName: null, status: 'suspended' };
const order = (id: number) => ({ id: String(id), orderedAt: '2026-09-28T00:00:00+00:00', currency: 'IDR', total: '25500.50', lines: [{ itemName: 'Pensil', packages: 2, packageLabel: 'Dus' }] });
const invalid = { code: 'branch_history_response_invalid' };

test('targets keep only the named branch or division and its status', () => {
  assert.deepEqual(parseBranchHistoryTargets({ items: [target] }), [target]);
  assert.equal(branchHistoryLabel(parseBranchHistoryTargets({ items: [{ ...target, context: { ...context, divisionId: '13' }, divisionName: 'Gudang' }] })[0]!), 'Cabang Lama · Gudang');
  for (const items of [[], [{ ...target, status: 'revoked' }], [{ ...target, parentName: 'Organisasi' }], [{ ...target, context: { ...context, branchId: '0' } }]])
    assert.throws(() => parseBranchHistoryTargets({ items }), invalid);
});

test('an order page is complete, newest first and carries nothing beyond the readable snapshot', () => {
  const full = Array.from({ length: 25 }, (_, index) => order(100 - index));
  assert.deepEqual(parseBranchHistoryPage({ total: '27', items: full }, 0), { total: 27, items: full });
  assert.equal(parseBranchHistoryPage({ total: '27', items: [order(2), order(1)] }, 25).items.length, 2);
  assert.deepEqual(parseBranchHistoryPage({ total: '0', items: [] }, 0), { total: 0, items: [] });
  for (const [value, offset] of [[{ total: '2', items: [order(1)] }, 0], [{ total: '2', items: [order(1), order(2)] }, 0], [{ total: '-1', items: [] }, 0], [{ total: '1', items: [order(1)] }, 25],
    [{ total: '1', items: [{ ...order(1), createdBy: '6000' }] }, 0], [{ total: '1', items: [{ ...order(1), total: 25500.5 }] }, 0], [{ total: '1', items: [{ ...order(1), lines: [] }] }, 0]] as const)
    assert.throws(() => parseBranchHistoryPage(value, offset), invalid);
});

test('the page is offered by history.read alone and does not make its reader staff', () => {
  assert.ok(identityDestinations(['history.read']).some(item => item.href === '/ordering/history'));
  assert.equal(isStaffActor(['history.read']), false);
  assert.ok(!identityDestinations(['order.read', 'order.submit']).some(item => item.href === '/ordering/history'));
});
