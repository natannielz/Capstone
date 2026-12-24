import {z} from 'zod';
import {fetchCsrfToken} from '../../api/client';
import {AccessFailure} from '../administration/workflow';

/** Bucket ids in the order the server returns them; the server states the boundaries (no spec boundaries exist). */
export const agingBuckets = ['not_due', 'days_1_30', 'days_31_60', 'days_61_90', 'over_90', 'no_due_date'] as const;
export const agingBucketLabels: Record<(typeof agingBuckets)[number], string> = {
  not_due: 'Belum jatuh tempo', days_1_30: '1–30 hari', days_31_60: '31–60 hari', days_61_90: '61–90 hari', over_90: 'Lebih dari 90 hari',
  no_due_date: 'Tanpa jatuh tempo tersimpan',
};
const id = z.string().regex(/^[1-9][0-9]{0,18}$/u);
const money = z.string().regex(/^(?:0|[1-9][0-9]{0,14})\.[0-9]{2}$/u);
const date = z.string().regex(/^[0-9]{4}-[0-9]{2}-[0-9]{2}$/u);
const bucket = z.enum(agingBuckets);
const totals = z.array(z.object({bucket, count: z.number().int().min(0), outstanding: money}).strict()).length(agingBuckets.length);
const period = {businessDate: date, from: date, to: date};
const receivables = z.object({...period, outstanding: money, buckets: totals, rows: z.array(z.object({invoiceId: id, invoiceNumber: z.string().min(1),
  buyerName: z.string().min(1), issueDate: date, dueDate: date, total: money, allocatedPayment: money, approvedCredit: money, outstanding: money,
  paymentState: z.string().min(1), daysOverdue: z.number().int().min(0), bucket}).strict())}).strict();
const payables = z.object({...period, outstanding: money, buckets: totals, rows: z.array(z.object({payableId: id, supplierName: z.string().min(1),
  commercialReference: z.string(), invoiceDocumentReference: z.string(), recordedDate: date, dueDate: date.nullable(), amount: money, applied: money,
  outstanding: money, daysOverdue: z.number().int().min(0), bucket}).strict())}).strict();
const ready = z.object({...period, readyCount: z.number().int().min(0), rows: z.array(z.object({shipmentId: id, receiptId: id, receivedDate: date,
  buyerName: z.string().min(1), acceptedLines: z.number().int().min(1), invoiced: z.boolean(), daysSinceReceipt: z.number().int().min(0)}).strict())}).strict();

export type ReceivablesAging = z.infer<typeof receivables>;
export type PayablesAging = z.infer<typeof payables>;
export type InvoiceReady = z.infer<typeof ready>;
export type AgingKind = 'receivables' | 'payables' | 'ready';
const paths: Record<AgingKind, string> = {receivables: '/api/v1/reporting/receivables-aging/query',
  payables: '/api/v1/reporting/payables-aging/query', ready: '/api/v1/reporting/invoice-ready/query'};
const schemas = {receivables, payables, ready};

/** Read-only: one POST query per report; nothing is recorded or changed by the server. */
export async function readAgingReport<K extends AgingKind>(kind: K, actorId: string, from: string, to: string, signal?: AbortSignal):
  Promise<K extends 'receivables' ? ReceivablesAging : K extends 'payables' ? PayablesAging : InvoiceReady> {
  const token = await fetchCsrfToken('/api/v1/identity/csrf', globalThis.fetch, signal);
  const response = await fetch(paths[kind], {method: 'POST', credentials: 'same-origin', cache: 'no-store', redirect: 'error', signal,
    headers: {'X-Expected-Actor-Id': actorId, 'X-CSRF-Token': token, 'Content-Type': 'application/json'}, body: JSON.stringify({from, to})});
  const value: unknown = await response.json().catch(() => null);
  if (!response.ok) {
    const code = value !== null && typeof value === 'object' && typeof (value as {code?: unknown}).code === 'string' ? (value as {code: string}).code : 'request_failed';
    throw new AccessFailure(response.status, code);
  }
  return parseAgingReport(kind, value, from, to);
}

/** The reply must be exactly the requested period's report; the bucket totals must add up to the stated outstanding total. */
export function parseAgingReport<K extends AgingKind>(kind: K, value: unknown, from: string, to: string):
  K extends 'receivables' ? ReceivablesAging : K extends 'payables' ? PayablesAging : InvoiceReady {
  const checked = schemas[kind].safeParse(value);
  if (!checked.success || checked.data.from !== from || checked.data.to !== to) throw new AccessFailure(502, 'aging_report_response_invalid');
  if ('buckets' in checked.data) {
    const cents = (text: string) => BigInt(text.replace('.', ''));
    const sum = checked.data.buckets.reduce((total, bucket) => total + cents(bucket.outstanding), BigInt(0));
    if (sum !== cents(checked.data.outstanding) || checked.data.buckets.reduce((total, bucket) => total + bucket.count, 0) !== checked.data.rows.length)
      throw new AccessFailure(502, 'aging_report_response_invalid');
  }
  return checked.data as never;
}
