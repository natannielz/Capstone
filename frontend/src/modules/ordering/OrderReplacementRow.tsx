'use client';

import Link from 'next/link';
import { useRef, useState } from 'react';
import { AccessFailure, MutationLedger, submitLogicalRequest } from '../administration/workflow';
import { createReplacementGateway, replacementMessage, type ReplacementItem } from '../fulfillment/replacement-client';
import common from '../administration/access.module.css';
import { formatDateTime } from '@/lib/format';
import { recordNumber } from '@/lib/document-numbers';

/** One approved replacement for the buyer. The goods, the quantity, "no charge" and "stock is reserved" stay visible before and after the choice. */
export function OrderReplacementRow({ actorId, item, canConfirm }: { actorId: string; item: ReplacementItem; canConfirm: boolean }) {
  const [gateway] = useState(createReplacementGateway), [ledger] = useState(() => new MutationLedger());
  const [confirmedAt, setConfirmedAt] = useState(item.confirmedAt), [busy, setBusy] = useState(false), [error, setError] = useState<unknown>(null), pending = useRef(false);
  async function confirm() {
    if (pending.current || confirmedAt !== null || !canConfirm) return; pending.current = true; setBusy(true); setError(null);
    try {
      const saved = await submitLogicalRequest(ledger, 'replacement.confirm', { id: item.id, hash: item.recordHash },
        key => gateway.confirm(actorId, item, 'Pembeli mengonfirmasi penggantian barang retur', key));
      setConfirmedAt(saved.at);
    } catch (failure) { setError(failure); } finally { pending.current = false; setBusy(false); }
  }
  return <>
    <strong>Penggantian barang untuk retur {recordNumber('return', item.id)}</strong>
    <ul>
      <li>Barang: {item.productName}</li>
      <li>Jumlah: {item.packages} {item.packageLabel} ({item.packages * item.baseUnitsPerPackage} {item.baseUnitCode})</li>
      <li>Tidak ada tagihan tambahan. Keluhan ini diselesaikan dengan barang, bukan pengembalian dana.</li>
      <li>Saat Anda mengonfirmasi, stok toko langsung dipesan untuk Anda dan barang disiapkan untuk dikirim.</li>
    </ul>
    <p>Disetujui toko {formatDateTime(item.approvedAt)}.{confirmedAt !== null && <> Anda mengonfirmasi {formatDateTime(confirmedAt)}. Stok sudah dipesan; pengiriman mengikuti alur pengiriman biasa.</>}</p>
    {confirmedAt === null && <>
      {error instanceof AccessFailure && error.code === 'step_up_required' && <p role="status">Verifikasi dua langkah terbaru diperlukan. <Link href="/identity/account?operation=order.submit&returnPath=%2Fordering%2Fhistory">Verifikasi dua langkah untuk konfirmasi</Link></p>}
      {error !== null && <p role="alert" className={common.alert}>{replacementMessage(error)}</p>}
      {busy && <p role="status">Memesan stok penggantian…</p>}
      {!canConfirm && <p role="status">Akun ini tidak dapat mengonfirmasi. Hanya pembeli pesanan ini yang dapat melakukannya.</p>}
      <button className={common.primary} disabled={!canConfirm || busy} onClick={() => void confirm()}>Konfirmasi dan pesan stok penggantian</button>
    </>}
  </>;
}
