import { z } from 'zod';
import { createUnitTokoClient } from '../../api/client';
import { AccessFailure } from '../administration/workflow';
import { requestContextSchema, requestIdSchema, requestText, requestTimeSchema, type BranchRequestContext } from './branch-request-state';

export const HISTORY_PAGE_SIZE = 25;
const invalid = (): never => { throw new AccessFailure(502, 'branch_history_response_invalid'); };
function parsed<T>(schema: z.ZodType<T>, value: unknown): T { const result = schema.safeParse(value); return result.success ? result.data : invalid(); }
const targetSchema = z.object({ context: requestContextSchema, branchName: requestText(256).nullable(), divisionName: requestText(256).nullable(), status: z.enum(['active', 'suspended']) }).strict();
const orderSchema = z.object({ id: requestIdSchema, orderedAt: requestTimeSchema, currency: z.string().regex(/^[A-Z]{3}$/u), total: z.string().regex(/^(0|[1-9][0-9]*)\.[0-9]{2}$/u),
  lines: z.array(z.object({ itemName: requestText(160), packages: z.number().int().min(1).max(1_000_000), packageLabel: requestText(160) }).strict()).min(1).max(100) }).strict();
const pageSchema = z.object({ total: z.string().regex(/^(0|[1-9][0-9]{0,14})$/u).transform(Number), items: z.array(orderSchema).max(HISTORY_PAGE_SIZE) }).strict();
export type BranchHistoryTarget = z.infer<typeof targetSchema>;
export type BranchHistoryOrder = z.infer<typeof orderSchema>;

export const parseBranchHistoryTargets = (value: unknown) => parsed(z.object({ items: z.array(targetSchema).min(1).max(256) }).strict(), value).items;
/** A page must hold exactly the rows its total promises, newest first; anything else is not shown as a complete history. */
export function parseBranchHistoryPage(value: unknown, offset: number) {
  const page = pageSchema.safeParse(value);
  if (!page.success) return invalid();
  const { total, items } = page.data;
  if (items.length !== Math.min(HISTORY_PAGE_SIZE, Math.max(0, total - offset)) ||
    items.some((item, index) => index > 0 && BigInt(item.id) >= BigInt(items[index - 1]!.id))) return invalid();
  return { total, items };
}
export const branchHistoryLabel = (target: BranchHistoryTarget) => [target.branchName ?? 'Cabang tanpa nama', target.divisionName ?? (target.context.divisionId ? 'Divisi tanpa nama' : null)].filter(Boolean).join(' · ');

function data<T>(result: { data?: T; error?: unknown; response: Response }): T {
  if (!result.response.ok || result.data === undefined) {
    const error = result.error && typeof result.error === 'object' ? result.error as Record<string, unknown> : {};
    throw new AccessFailure(result.response.status, typeof error.code === 'string' ? error.code : 'request_failed');
  }
  return result.data;
}
const header = (actorId: string) => ({ 'X-Expected-Actor-Id': requestIdSchema.parse(actorId) });
const purpose = 'historical-review';

export function createBranchHistoryGateway(client: ReturnType<typeof createUnitTokoClient> = createUnitTokoClient()) {
  return {
    async targets(actorId: string, signal?: AbortSignal) {
      return parseBranchHistoryTargets(data(await client.POST('/api/v1/ordering/history/targets/query', { body: { purpose }, params: { header: header(actorId) }, signal })));
    },
    async orders(actorId: string, context: BranchRequestContext, offset: number, signal?: AbortSignal) {
      return parseBranchHistoryPage(data(await client.POST('/api/v1/ordering/history/orders/query', { body: { purpose, context, offset }, params: { header: header(actorId) }, signal })), offset);
    },
  };
}
