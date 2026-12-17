import { z } from 'zod';
import { createUnitTokoClient } from '../../api/client';
import { AccessFailure } from '../administration/workflow';

const id = z.string().regex(/^[1-9][0-9]{0,18}$(?![\s\S])/);
/** Shop-staff wording for each payment decision the server lists; an unknown kind is refused rather than shown raw. */
export const paymentDecisionLabels: Record<string, string> = {
  'billing.bank-statement.stage': 'Impor mutasi bank disiapkan',
  'billing.bank-statement.approve': 'Impor mutasi bank disetujui orang kedua',
  'billing.bank-statement.reject': 'Impor mutasi bank ditolak orang kedua',
  'billing.receiving-account.propose': 'Perubahan rekening penerimaan diajukan',
  'billing.receiving-account.observe': 'Rekening penerimaan dicek di saluran bank',
  'billing.receiving-account.approve': 'Perubahan rekening penerimaan disetujui',
  'billing.receiving-account.reject': 'Perubahan rekening penerimaan ditolak',
  'billing.receiving-account.withdraw': 'Perubahan rekening penerimaan ditarik kembali',
  'billing.bank-receipt.confirm': 'Dana masuk dari mutasi bank dikonfirmasi',
  'billing.payment.verify': 'Pembayaran diverifikasi',
  'billing.payment.allocate': 'Pembayaran dialokasikan ke tagihan',
  'billing.payment.allocation.correct': 'Alokasi pembayaran dikoreksi',
  'billing.return.financial.approve': 'Pengembalian dana atau kredit disetujui',
  'billing.refund.payout.record': 'Pembayaran pengembalian dana dicatat',
  'billing.refund.payout.verify': 'Pengembalian dana dicocokkan dengan mutasi bank',
  'billing.payment.review.manage': 'Tindakan pemeriksaan pembayaran',
  'billing.payment.review.manual': 'Pemeriksaan manual bukti pembayaran dicatat',
  'billing.payment.review.correct': 'Data bukti pembayaran dikoreksi pemeriksa',
};
/** The review action names the server records for billing.payment.review.manage. */
export const paymentReviewActionLabels: Record<string, string> = {
  claim: 'Pemeriksaan pembayaran diambil alih', release: 'Pemeriksaan pembayaran dilepas',
  reject: 'Pengajuan pembayaran ditolak', request_replacement: 'Bukti pengganti diminta dari pembeli',
};
export function paymentDecisionLabel(entry: { kind: string; action: string | null }) {
  return entry.action ? paymentReviewActionLabels[entry.action] : paymentDecisionLabels[entry.kind];
}
const entry = z.object({ auditId: id, kind: z.string().refine(value => value in paymentDecisionLabels), actorId: id, actorName: z.string().min(1).max(160).nullable(),
  recordedAt: z.string().refine(value => Number.isFinite(Date.parse(value))), reason: z.string().min(1).max(1000).nullable(),
  action: z.enum(['claim', 'release', 'reject', 'request_replacement']).nullable() }).strict()
  .refine(value => (value.kind === 'billing.payment.review.manage') === (value.action !== null));
const page = z.object({ items: z.array(entry).max(25), nextBeforeId: id.nullable() }).strict();
export type PaymentAuditEntry = z.infer<typeof entry>;
export type PaymentAuditPage = z.infer<typeof page>;
export function parsePaymentAuditPage(value: unknown): PaymentAuditPage {
  const found = page.safeParse(value); if (!found.success) throw new AccessFailure(502, 'payment_audit_response_invalid'); return found.data;
}
/** Read-only: lists recorded decisions newest first; the server records only the read itself. */
export async function readPaymentAudit(actorId: string, beforeId: string | null, client = createUnitTokoClient()): Promise<PaymentAuditPage> {
  const result = await client.POST('/api/v1/billing/payment-audit/query', { body: { purpose: 'payment-audit-review', beforeId }, params: { header: { 'X-Expected-Actor-Id': actorId } }, cache: 'no-store' });
  if (result.error !== undefined || result.data === undefined) throw new AccessFailure(result.response.status, (result.error as { code?: string } | undefined)?.code ?? 'request_failed');
  return parsePaymentAuditPage(result.data);
}
