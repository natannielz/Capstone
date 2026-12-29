'use client';
import { useState } from 'react';
import { formatDateTime } from '@/lib/format';
import { recordNumber } from '@/lib/document-numbers';
import styles from '../administration/access.module.css';
import type { ReturnReceipt, ReturnView } from './return-client';

/** Earlier pages of a case's return receipts, loaded on request and counted down by receipt number. */
export function useEarlierReturns() {
  const [state, setState] = useState<{ items: readonly ReturnReceipt[]; hasMore: boolean }>({ items: [], hasMore: false });
  return { ...state, reset: (view: ReturnView | null) => setState({ items: [], hasMore: view?.hasEarlier ?? false }),
    append: (page: { items: readonly ReturnReceipt[]; hasMore: boolean }) => setState(old => ({ items: [...old.items, ...page.items], hasMore: page.hasMore })),
    /** The receipt number the next page starts below: the oldest one shown so far. */
    oldest: (view: ReturnView) => (state.items.at(-1) ?? view.recent.at(-1))?.revision ?? null };
}
const receiptLabel = (row: ReturnReceipt) => `Retur ${recordNumber('return', row.id)} · ${formatDateTime(row.receivedAt)} · ${row.publicNote.length > 48 ? row.publicNote.slice(0, 48) + '…' : row.publicNote}`;
export function ReturnReceiptSelect({ label, view, earlier, hasEarlier, value, disabled, onChange, onLoadEarlier }: { label: string; view: ReturnView; earlier: readonly ReturnReceipt[]; hasEarlier: boolean;
  value: string; disabled: boolean; onChange: (id: string) => void; onLoadEarlier: () => void }) {
  const rows = [...view.recent, ...earlier];
  if (!rows.length) return <p>Belum ada penerimaan retur.</p>;
  return <><label>{label}<select required value={value} disabled={disabled} onChange={event => onChange(event.target.value)}>{rows.map(row => <option key={row.id} value={row.id}>{receiptLabel(row)}</option>)}</select></label>
    {hasEarlier && <button type="button" className={styles.secondary} disabled={disabled} onClick={onLoadEarlier}>Muat penerimaan retur yang lebih lama</button>}</>;
}
