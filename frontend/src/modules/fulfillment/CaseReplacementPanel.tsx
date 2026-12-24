'use client';

import Link from 'next/link';
import { useEffect, useRef, useState } from 'react';
import { AccessFailure, MutationLedger, submitLogicalRequest } from '../administration/workflow';
import type { AfterSalesCase } from './case-client';
import { createReplacementGateway, replacementMessage, type ReplacementView } from './replacement-client';
import styles from '../administration/access.module.css';
import { formatDateTime } from '@/lib/format';
import { recordNumber } from '@/lib/document-numbers';

// shortcut: a lost approval response is retried with the same key only while this panel stays mounted; after a reload the server's
// one-decision-per-return rule answers "data changed". Upgrade to the operation journal if approvers report lost answers.
export function CaseReplacementPanel({ actorId, owner, returnId, publicNote, fresh, locked, current, onSettled, onDenied, onBusyChange }: {
  actorId: string; owner: AfterSalesCase; returnId: string; publicNote: string; fresh: boolean; locked: boolean; current: () => boolean;
  onSettled: () => void; onDenied: (failure: unknown) => void; onBusyChange: (busy: boolean) => void;
}) {
  const [gateway] = useState(createReplacementGateway), [ledger] = useState(() => new MutationLedger());
  const [view, setView] = useState<ReplacementView | null>(null), [packages, setPackages] = useState(''), [reason, setReason] = useState(''), [consent, setConsent] = useState(false);
  const [busy, setBusy] = useState(false), [error, setError] = useState<unknown>(null), [reload, setReload] = useState(0);
  const alive = useRef(false), pending = useRef(false);
  useEffect(() => { alive.current = true; return () => { alive.current = false; onBusyChange(false); }; }, [onBusyChange]);
  useEffect(() => {
    let active = true;
    void (async () => {
      try { const value = await gateway.read(actorId, owner.id, returnId); if (active && current()) { setView(value); setPackages(String(value.maxPackages)); } }
      catch (failure) { if (active && current()) { setError(failure); onDenied(failure); } }
    })();
    return () => { active = false; };
  }, [gateway, actorId, owner.id, returnId, reload, current, onDenied]);
  const active = () => alive.current && current(), line = view ? owner.source.lines.find(item => item.skuId === view.skuId) : undefined;
  const canAct = !!view?.canApprove && fresh && !locked && !busy, count = Number(packages);
  async function approve() {
    if (!view || !canAct || pending.current || !active()) return; pending.current = true; setBusy(true); onBusyChange(true); setError(null);
    try {
      await submitLogicalRequest(ledger, 'replacement.approve', { returnId, hash: view.resolutionHash, count, reason: reason.trim() },
        key => gateway.approve(actorId, view, count, reason.trim(), key, active));
      if (alive.current) { setConsent(false); setReason(''); setReload(value => value + 1); }
    } catch (failure) {
      if (active()) { setError(failure); if (failure instanceof AccessFailure && failure.status === 409) setReload(value => value + 1);
        if (!(failure instanceof AccessFailure && failure.code === 'step_up_required')) onDenied(failure); }
    } finally { pending.current = false; onBusyChange(false); onSettled(); if (alive.current) setBusy(false); }
  }
  return <section aria-label={'Penggantian barang ' + recordNumber('return', returnId)}><h4>Penggantian barang</h4>
    {error !== null && <p role="alert">{replacementMessage(error)}</p>}
    {busy && <p role="status">Memproses persetujuan penggantian…</p>}
    {!view && error === null && <p role="status">Memuat status penggantian…</p>}
    {view && !line && <p role="alert">Barang penggantian tidak ditemukan pada keluhan ini. Muat ulang keluhan.</p>}
    {view && line && <>
      <p><strong>{line.productName}</strong> · {line.packageLabel} berisi {view.baseUnitsPerPackage} {line.baseUnitCode}</p>
      {view.state === 'awaiting' && <p>Alasan penggantian: {publicNote}</p>}
      {view.state === 'awaiting' && view.needsOtherApprover && <p role="status">Penggantian ini diajukan dari akun Anda atau terkait pesanan Anda. Orang lain yang berwenang harus menyetujuinya.</p>}
      {view.state === 'awaiting' && !view.needsOtherApprover && !view.canApprove && <p role="status">Menunggu persetujuan petugas toko yang berwenang menerima pesanan. Akun ini tidak dapat menyetujuinya.</p>}
      {view.canApprove && !fresh && <p role="status">Verifikasi dua langkah terbaru diperlukan. <Link href="/identity/account?operation=order.accept&returnPath=%2Ffulfillment%2Fcases">Verifikasi dua langkah untuk persetujuan</Link></p>}
      {view.canApprove && <form aria-label="Tinjau dan setujui penggantian" onSubmit={event => { event.preventDefault(); void approve(); }}>
        <p>Barang yang diganti: {line.productName}. Alasan: {publicNote}</p>
        <label>Jumlah kemasan ({line.packageLabel})<input type="number" inputMode="numeric" min={1} max={view.maxPackages} step={1} required disabled={locked || busy} value={packages} onChange={event => setPackages(event.target.value)} /></label>
        <p>{Number.isInteger(count) && count > 0 ? 'Setara ' + count * view.baseUnitsPerPackage + ' ' + line.baseUnitCode + '. ' : ''}Paling banyak {view.maxPackages} {line.packageLabel}, sesuai barang yang sudah diperiksa dan jumlah pesanan.</p>
        <label>Catatan persetujuan (internal)<textarea required maxLength={1000} disabled={locked || busy} value={reason} onChange={event => setReason(event.target.value)} /></label>
        <p>Persetujuan ini belum memesan stok dan tidak ada tagihan. Pembeli harus mengonfirmasi lebih dulu.</p>
        <label className={styles.checkbox}><input type="checkbox" checked={consent} disabled={locked || busy} onChange={event => setConsent(event.target.checked)} /><span>Saya sudah memeriksa barang, jumlah dan alasan, lalu menyetujui penggantian ini.</span></label>
        <button className={styles.primary} disabled={!canAct || !consent}>Setujui penggantian</button>
      </form>}
      {view.state === 'approved' && <section aria-label="Penggantian disetujui"><p>Disetujui {view.approvedAt && formatDateTime(view.approvedAt)} · {view.packages} {line.packageLabel} ({(view.packages ?? 0) * view.baseUnitsPerPackage} {line.baseUnitCode}).</p>
        <p>Menunggu konfirmasi pembeli. Stok belum dipesan dan tidak ada tagihan.</p></section>}
      {view.state === 'confirmed' && <section aria-label="Penggantian dikonfirmasi"><p>Dikonfirmasi pembeli {view.confirmedAt && formatDateTime(view.confirmedAt)} · {view.packages} {line.packageLabel} ({(view.packages ?? 0) * view.baseUnitsPerPackage} {line.baseUnitCode}).</p>
        <p>Stok sudah dipesan untuk pembeli. Pengiriman diproses lewat alur pengiriman biasa; tidak ada tagihan baru.</p>
        <Link href="/fulfillment/shipments">Buka pengiriman</Link></section>}
    </>}
  </section>;
}
