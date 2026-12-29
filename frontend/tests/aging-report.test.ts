import test from 'node:test';
import assert from 'node:assert/strict';
import {AccessFailure} from '../src/modules/administration/workflow';
import {agingBuckets, agingBucketLabels, parseAgingReport} from '../src/modules/reporting/aging-report-client';
import {canReadAgingReports} from '../src/modules/reporting/AgingReportWorkspace';

const period = {businessDate: '2026-12-17', from: '2026-01-01', to: '2026-12-17'};
const buckets = (over: Record<string, [number, string]> = {}) => agingBuckets.map(bucket => ({bucket, count: over[bucket]?.[0] ?? 0, outstanding: over[bucket]?.[1] ?? '0.00'}));
const receivable = (outstanding: string, bucket: string, daysOverdue: number) => ({invoiceId: '9007199254740993', invoiceNumber: 'ORG/WEB/2026/1', buyerName: 'Cabang uji',
  issueDate: '2026-11-01', dueDate: '2026-11-15', total: '100.00', allocatedPayment: '40.00', approvedCredit: '10.00', outstanding, paymentState: 'partial', daysOverdue, bucket});
const invalid = (error: unknown) => error instanceof AccessFailure && error.code === 'aging_report_response_invalid';

test('aging reports parse only the requested period and totals that equal every row', () => {
  const report = {...period, outstanding: '50.00', buckets: buckets({days_31_60: [1, '50.00']}), rows: [receivable('50.00', 'days_31_60', 32)]};
  assert.equal(parseAgingReport('receivables', report, period.from, period.to).rows[0].bucket, 'days_31_60');
  assert.throws(() => parseAgingReport('receivables', report, '2026-02-01', period.to), invalid);
  assert.throws(() => parseAgingReport('receivables', {...report, outstanding: '49.99'}, period.from, period.to), invalid);
  assert.throws(() => parseAgingReport('receivables', {...report, buckets: buckets()}, period.from, period.to), invalid);
  assert.throws(() => parseAgingReport('receivables', {...report, rows: [{...receivable('50.00', 'days_31_60', 32), secret: 'x'}]}, period.from, period.to), invalid);
  assert.throws(() => parseAgingReport('receivables', {...report, outstanding: '50'}, period.from, period.to), invalid, 'money stays an exact decimal string');
});

test('a supplier payable without a stored due date is shown as such, never with an invented date', () => {
  const row = {payableId: '1', supplierName: 'Pemasok uji', commercialReference: 'PO-1', invoiceDocumentReference: 'INV-1', recordedDate: '2026-12-01',
    dueDate: null, amount: '11250.00', applied: '4000.00', outstanding: '7250.00', daysOverdue: 0, bucket: 'no_due_date'};
  const report = parseAgingReport('payables', {...period, outstanding: '7250.00', buckets: buckets({no_due_date: [1, '7250.00']}), rows: [row]}, period.from, period.to);
  assert.equal(report.rows[0].dueDate, null);
  assert.equal(agingBucketLabels[report.rows[0].bucket], 'Tanpa jatuh tempo tersimpan');
});

test('invoice-ready rows parse and each report opens only with its own read permissions', () => {
  const ready = parseAgingReport('ready', {...period, readyCount: 1, rows: [{shipmentId: '2', receiptId: '3', receivedDate: '2026-12-10', buyerName: 'Cabang uji',
    acceptedLines: 2, invoiced: false, daysSinceReceipt: 7}]}, period.from, period.to);
  assert.equal(ready.readyCount, 1);
  assert.deepEqual(canReadAgingReports(['invoice.read']), {receivables: true, payables: false, ready: false});
  assert.deepEqual(canReadAgingReports(['invoice.read', 'invoice.release.read', 'procurement.payable.read', 'procurement.read']), {receivables: true, payables: true, ready: true});
  assert.deepEqual(canReadAgingReports(['procurement.payable.read', 'report.read']), {receivables: false, payables: false, ready: false});
});
