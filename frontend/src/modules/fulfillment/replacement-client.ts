import { z } from 'zod';
import { createUnitTokoClient } from '../../api/client';
import { AccessFailure, accessMessage } from '../administration/workflow';
import { priceId } from '../catalog/catalog-price-workflow';

const id = z.string().regex(/^[1-9][0-9]{0,18}$(?![\s\S])/).refine(value => BigInt(value) <= BigInt('9223372036854775807'));
const hash = z.string().regex(/^[0-9a-f]{64}$(?![\s\S])/), timestamp = z.string().datetime({ offset: true }), count = z.number().int().min(1).max(1000000);
const state = z.enum(['approved', 'confirmed']);
export const replacementView = z.object({ caseId: id, returnId: id, state: z.enum(['awaiting', 'approved', 'confirmed']), skuId: id, baseUnitsPerPackage: z.number().int().min(1),
  maxPackages: z.number().int().min(0), packages: count.nullable(), canApprove: z.boolean(), needsOtherApprover: z.boolean(), resolutionHash: hash.nullable(),
  approvedAt: timestamp.nullable(), confirmedAt: timestamp.nullable() }).strict();
export const replacementItem = z.object({ id, caseId: id, state, skuId: id, productName: z.string().min(1).max(256), packageLabel: z.string().min(1).max(100), baseUnitCode: z.string().min(1).max(50),
  packages: count, baseUnitsPerPackage: z.number().int().min(1), approvedAt: timestamp, confirmedAt: timestamp.nullable(), recordHash: hash }).strict();
const result = z.object({ returnId: id, caseId: id, orderId: id, suborderId: id, skuId: id, packages: count, state, stockReserved: z.boolean(), at: timestamp,
  operation: z.string().regex(/^ordering\.replacement\.(?:approve|confirm)$(?![\s\S])/) }).strict();
export type ReplacementView = z.infer<typeof replacementView>;
export type ReplacementItem = z.infer<typeof replacementItem>;
export type ReplacementResult = z.infer<typeof result>;
function invalid(): never { throw new AccessFailure(502, 'replacement_response_invalid'); }
function parse<T>(schema: z.ZodType<T>, value: unknown): T { const parsed = schema.safeParse(value); return parsed.success ? parsed.data : invalid(); }
export function parseReplacementView(value: unknown, caseId: string, returnId: string): ReplacementView {
  const view = parse(replacementView, value);
  // Only an awaiting row may carry the hash the approver signs; an approved row always has its package count and time.
  if (view.caseId !== caseId || view.returnId !== returnId || view.canApprove && (view.state !== 'awaiting' || view.resolutionHash === null || view.maxPackages < 1) ||
    !view.canApprove && view.resolutionHash !== null || (view.state === 'awaiting') !== (view.packages === null) || (view.state === 'awaiting') !== (view.approvedAt === null) ||
    (view.state === 'confirmed') !== (view.confirmedAt !== null)) return invalid();
  return view;
}
export function parseReplacementItems(value: unknown, orderId: string) {
  const page = parse(z.object({ orderId: id, items: z.array(replacementItem).max(25), hasMore: z.literal(false) }).strict(), value); if (page.orderId !== orderId) return invalid();
  let previous: bigint | null = null; for (const row of page.items) { const current = BigInt(row.id); if (previous !== null && current >= previous || (row.state === 'confirmed') !== (row.confirmedAt !== null)) return invalid(); previous = current; }
  return page;
}
export function parseReplacementResult(value: unknown, returnId: string, expected: 'approved' | 'confirmed') {
  const found = parse(result, value);
  if (found.returnId !== returnId || found.state !== expected || found.stockReserved !== (expected === 'confirmed') ||
    !found.operation.endsWith(expected === 'approved' ? '.approve' : '.confirm')) return invalid(); return found;
}
function data<T>(response: { data?: T; error?: unknown; response: Response }): T {
  if (!response.response.ok || response.data === undefined) { const error = response.error && typeof response.error === 'object' ? response.error as Record<string, unknown> : {};
    throw new AccessFailure(response.response.status, typeof error.code === 'string' ? error.code : 'request_failed'); } return response.data;
}
/** Plain Indonesian answer for each refusal, with the next step. The buyer's refusals say that nothing was changed. */
export function replacementMessage(failure: unknown): string {
  if (!(failure instanceof AccessFailure)) return accessMessage(failure);
  if (failure.code === 'step_up_required' || failure.code === 'commit_outcome_unknown' || failure.code === 'resolve_previous_attempt') return accessMessage(failure);
  if (failure.code === 'invalid_replacement') return 'Isi jumlah kemasan dalam batas yang tersedia, lalu isi catatan persetujuan.';
  if (failure.code === 'independent_actor_required' || failure.code === 'independent_person_required')
    return 'Penggantian ini harus disetujui orang lain, bukan pengaju, pembuat keluhan atau pembeli. Minta petugas toko lain yang berwenang.';
  if (/stock|shortage|insufficient|lot|source/i.test(failure.code)) return 'Stok barang pengganti sedang tidak cukup. Tidak ada yang berubah dan Anda belum ditagih. Coba konfirmasi lagi nanti, atau hubungi toko.';
  if (failure.status === 409 || failure.code === 'order_replacement_changed') return 'Data penggantian sudah berubah. Tidak ada yang tersimpan. Muat ulang halaman, periksa data terbaru, lalu coba lagi.';
  if (failure.code === 'order_replacement_unavailable') return 'Penggantian ini belum bisa diproses. Pastikan pengajuan penyelesaian masih berlaku dan pesanan belum dibatalkan, lalu hubungi toko.';
  if (failure.status === 403) return 'Akun ini tidak boleh melakukan tindakan ini. Hanya akun yang berwenang yang bisa menyetujui atau mengonfirmasi penggantian. Hubungi pemilik akun pembeli atau petugas toko.';
  return accessMessage(failure);
}
export function createReplacementGateway(client: ReturnType<typeof createUnitTokoClient> = createUnitTokoClient()) {
  const headers = (actorId: string) => ({ 'X-Expected-Actor-Id': priceId(actorId) });
  return {
    async read(actorId: string, caseId: string, returnId: string) {
      const response = await client.POST('/api/v1/fulfillment/cases/{id}/returns/{returnId}/replacement/query', { body: { purpose: 'after-sales-replacement' },
        params: { path: { id: priceId(caseId), returnId: priceId(returnId) }, header: headers(actorId) } });
      return parseReplacementView(data(response), caseId, returnId);
    },
    async approve(actorId: string, view: ReplacementView, packages: number, reason: string, key: string, current: () => boolean) {
      if (!view.canApprove || view.resolutionHash === null || !Number.isInteger(packages) || packages < 1 || packages > view.maxPackages || reason.trim().length < 1 || reason.length > 1000)
        throw new AccessFailure(400, 'invalid_replacement');
      if (!current()) throw new AccessFailure(409, 'order_replacement_changed');
      const saved = data(await client.POST('/api/v1/fulfillment/cases/{id}/returns/{returnId}/replacement', { body: { resolutionHash: view.resolutionHash, packages, reason },
        params: { path: { id: view.caseId, returnId: view.returnId }, header: { ...headers(actorId), 'Idempotency-Key': key } } }));
      const checked = parseReplacementResult(saved, view.returnId, 'approved'); if (checked.caseId !== view.caseId || checked.packages !== packages) return invalid(); return checked;
    },
    async confirm(actorId: string, item: ReplacementItem, reason: string, key: string) {
      const saved = data(await client.POST('/api/v1/ordering/replacements/{returnId}/confirm', { body: { recordHash: item.recordHash, reason },
        params: { path: { returnId: priceId(item.id) }, header: { ...headers(actorId), 'Idempotency-Key': key } } }));
      const checked = parseReplacementResult(saved, item.id, 'confirmed'); if (checked.packages !== item.packages || checked.caseId !== item.caseId) return invalid(); return checked;
    },
  };
}
