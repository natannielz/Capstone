'use client';

import { useEffect, useState } from 'react';
import { createIdentityGateway } from '../identity/identity-client';
import { IdentityFailure } from '../identity/identity-workflow';
import { createAccessGateway } from '../administration/access-client';
import { AccessFailure } from '../administration/workflow';
import { paymentDecisionLabel, readPaymentAudit, type PaymentAuditEntry } from './payment-audit-client';
import common from '../administration/access.module.css';
import { dateTimeFormatter } from '@/lib/format';
import { SessionAccessState } from '@/components/workspace-kit/session-access-state';
import { Button } from '@/components/workspace-kit/button';
import { PageHeader } from '@/components/workspace-kit/page-header';
import { Section } from '@/components/workspace-kit/section';
import { StateView } from '@/components/workspace-kit/state-view';
import { DataTable } from '@/components/workspace-kit/data-table';

const path = '/billing/payment-audit';
export const paymentAuditActions = ['bank.statement.read', 'bank.receipt.read', 'receiving.account.read', 'payment.review.read'];
function message(error: unknown) {
  if (error instanceof AccessFailure && error.status === 403) return 'Akun ini tidak memiliki akses baca riwayat pembayaran. Data toko lain tidak ditampilkan.';
  return 'Riwayat belum dapat dimuat. Periksa koneksi, lalu muat kembali. Tidak ada data yang diubah.';
}
export function PaymentAuditWorkspace() {
  const [actorId, setActorId] = useState<string | null>(null), [error, setError] = useState<unknown>(null), [loading, setLoading] = useState(true), [attempt, setAttempt] = useState(0);
  useEffect(() => { let active = true; const controller = new AbortController(); void Promise.resolve().then(async () => {
    if (!active) return; setLoading(true); setError(null);
    try {
      const session = await createIdentityGateway().session(controller.signal);
      if (!session.authenticated || !session.account) throw new IdentityFailure(401, 'unauthenticated');
      const scope = await createAccessGateway().current(); if (!active) return;
      if (scope.userId !== session.account.userId) throw new AccessFailure(409, 'actor_changed');
      if (!paymentAuditActions.some(action => scope.allowedActions.includes(action))) throw new AccessFailure(403, 'scope_denied');
      setActorId(scope.userId);
    } catch (failure) { if (active) setError(failure); } finally { if (active) setLoading(false); }
  }); return () => { active = false; controller.abort(); }; }, [attempt]);
  return <main className={common.page}><PageHeader title="Riwayat keputusan pembayaran" description="Baca saja: siapa memutuskan apa atas mutasi bank, rekening penerimaan, dana masuk dan pembayaran di toko Anda." />
    {actorId && !loading ? <AuditDesk actorId={actorId} /> : <div className="ui-stack">
      {loading ? <StateView kind="loading" title="Memeriksa akun…" /> : <SessionAccessState error={error} returnPath={path} onRetry={() => setAttempt(value => value + 1)} />}</div>}
  </main>;
}
function AuditDesk({ actorId }: { actorId: string }) {
  const [items, setItems] = useState<PaymentAuditEntry[]>([]), [next, setNext] = useState<string | null>(null), [busy, setBusy] = useState(false), [error, setError] = useState<unknown>(null);
  async function load(beforeId: string | null) {
    if (busy) return; setBusy(true); setError(null);
    try { const page = await readPaymentAudit(actorId, beforeId); setItems(current => beforeId ? [...current, ...page.items] : page.items); setNext(page.nextBeforeId); }
    catch (failure) { setError(failure); } finally { setBusy(false); }
  }
  // First page once on open; later pages and reloads come from the buttons.
  useEffect(() => { void Promise.resolve().then(() => load(null)); }, []); // eslint-disable-line react-hooks/exhaustive-deps
  return <div className="ui-stack">{error !== null && <StateView kind="error" title={message(error)} />}
    <Section title="Keputusan terbaru" label="Riwayat keputusan pembayaran" description="Yang terbaru di atas. Hanya keputusan pada toko dan rekening yang boleh Anda baca."
      actions={<Button variant="secondary" disabled={busy} onClick={() => void load(null)}>Muat ulang</Button>}>
      <DataTable<PaymentAuditEntry> caption="Keputusan pembayaran" rows={items} getKey={row => row.auditId} empty={{ title: busy ? 'Memuat riwayat…' : 'Belum ada keputusan pembayaran dalam cakupan Anda.' }} columns={[
        { key: 'when', header: 'Waktu', rowHeader: true, render: row => dateTimeFormatter.format(new Date(row.recordedAt)) },
        { key: 'what', header: 'Keputusan', render: row => paymentDecisionLabel(row) },
        { key: 'who', header: 'Oleh', render: row => row.actorName ?? 'Akun ' + row.actorId },
        { key: 'reason', header: 'Alasan', render: row => row.reason ?? '—' },
      ]} />
      {next && <Button variant="secondary" disabled={busy} onClick={() => void load(next)}>Keputusan sebelumnya</Button>}
    </Section></div>;
}
