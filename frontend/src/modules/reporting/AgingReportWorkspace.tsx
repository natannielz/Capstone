'use client';

import {useEffect, useRef, useState, type FormEvent} from 'react';
import {createIdentityGateway} from '../identity/identity-client';
import {IdentityFailure} from '../identity/identity-workflow';
import {createAccessGateway} from '../administration/access-client';
import {AccessFailure} from '../administration/workflow';
import {agingBucketLabels, readAgingReport, type InvoiceReady, type PayablesAging, type ReceivablesAging} from './aging-report-client';
import common from '../administration/access.module.css';
import {formatDate, formatMoney, jakartaDateKey} from '@/lib/format';
import {SessionAccessState} from '@/components/workspace-kit/session-access-state';
import {Button} from '@/components/workspace-kit/button';
import {PageHeader} from '@/components/workspace-kit/page-header';
import {Section} from '@/components/workspace-kit/section';
import {StateView} from '@/components/workspace-kit/state-view';
import {Field} from '@/components/workspace-kit/field';
import {Facts} from '@/components/workspace-kit/facts';
import {DataTable} from '@/components/workspace-kit/data-table';

const path = '/reporting/aging';
const rupiah = (value: string) => formatMoney('IDR', value);
const day = (value: string) => formatDate(value + 'T00:00:00+07:00');
type Reports = {receivables?: ReceivablesAging; payables?: PayablesAging; ready?: InvoiceReady};
type Access = {actorId: string; receivables: boolean; payables: boolean; ready: boolean};

export function canReadAgingReports(actions: readonly string[]) {
  return {receivables: actions.includes('invoice.read'), payables: actions.includes('procurement.payable.read') && actions.includes('procurement.read'),
    ready: actions.includes('invoice.read') && actions.includes('invoice.release.read')};
}
function message(error: unknown): string {
  if (error instanceof AccessFailure) {
    if (error.status === 401 || error.code === 'actor_changed') return 'Sesi Anda perlu diperbarui. Masuk kembali untuk melanjutkan.';
    if (error.status === 403) return 'Akun ini tidak memiliki akses baca untuk laporan ini. Data organisasi lain tidak ditampilkan.';
    if (error.code === 'invalid_aging_report_period' || error.code === 'invalid_accounting_report_date') return 'Pilih tanggal awal yang tidak setelah tanggal akhir, paling lama satu tahun.';
    if (error.code === 'aging_report_too_large') return 'Periode ini melebihi batas 2.000 baris laporan. Pilih periode yang lebih pendek; data tidak dipotong diam-diam.';
  }
  return 'Laporan belum dapat dimuat. Periksa koneksi, lalu tampilkan kembali. Tidak ada data yang diubah.';
}

export function AgingReportWorkspace() {
  const [access, setAccess] = useState<Access | null>(null), [error, setError] = useState<unknown>(null), [loading, setLoading] = useState(true);
  const [attempt, setAttempt] = useState(0);
  useEffect(() => {
    let active = true; const controller = new AbortController();
    void Promise.resolve().then(async () => {
      if (!active) return; setLoading(true); setError(null);
      try {
        const session = await createIdentityGateway().session(controller.signal);
        if (!session.authenticated || !session.account) throw new IdentityFailure(401, 'unauthenticated');
        const scope = await createAccessGateway().current(); if (!active) return;
        if (scope.userId !== session.account.userId) throw new AccessFailure(409, 'actor_changed');
        const allowed = canReadAgingReports(scope.allowedActions);
        if (!allowed.receivables && !allowed.payables && !allowed.ready) throw new AccessFailure(403, 'scope_denied');
        setAccess({actorId: scope.userId, ...allowed});
      } catch (failure) {if (active) setError(failure);} finally {if (active) setLoading(false);}
    });
    return () => {active = false; controller.abort();};
  }, [attempt]);
  return <main className={common.page} id="aging-report-workspace">
    <PageHeader title="Umur piutang dan utang" description="Laporan baca saja dari saldo yang tersimpan. Pilih periode dokumen; umur dihitung pada tanggal bisnis hari ini (Asia/Jakarta)." />
    {access && !loading ? <AgingDesk access={access} /> : <div className="ui-stack">
      {loading ? <StateView kind="loading" title="Memeriksa sesi dan izin laporan…" /> : <SessionAccessState error={error} returnPath={path} onRetry={() => setAttempt(value => value + 1)} />}
    </div>}
  </main>;
}

function Buckets({buckets, caption}: {buckets: ReceivablesAging['buckets']; caption: string}) {
  return <DataTable caption={caption} rows={buckets} getKey={row => row.bucket} density="compact" columns={[
    {key: 'bucket', header: 'Kelompok umur', rowHeader: true, render: row => agingBucketLabels[row.bucket]},
    {key: 'count', header: 'Jumlah dokumen', align: 'end', render: row => row.count},
    {key: 'outstanding', header: 'Sisa', align: 'end', render: row => rupiah(row.outstanding)}]} />;
}

function AgingDesk({access}: {access: Access}) {
  const today = jakartaDateKey(new Date());
  const [from, setFrom] = useState(today.slice(0, 4) + '-01-01'), [to, setTo] = useState(today);
  const [reports, setReports] = useState<Reports | null>(null), [busy, setBusy] = useState(false), [error, setError] = useState<unknown>(null);
  const heading = useRef<HTMLHeadingElement>(null), controller = useRef<AbortController | null>(null);
  useEffect(() => () => controller.current?.abort(), []);
  async function show(event: FormEvent) {
    event.preventDefault(); if (busy) return;
    controller.current?.abort(); const current = new AbortController(); controller.current = current;
    setBusy(true); setError(null); setReports(null);
    try {
      // One read at a time: each takes the actor's read fence, so parallel reads would only contend for it.
      const receivables = access.receivables ? await readAgingReport('receivables', access.actorId, from, to, current.signal) : undefined;
      const payables = access.payables ? await readAgingReport('payables', access.actorId, from, to, current.signal) : undefined;
      const ready = access.ready ? await readAgingReport('ready', access.actorId, from, to, current.signal) : undefined;
      if (current.signal.aborted) return;
      setReports({receivables, payables, ready}); window.requestAnimationFrame(() => heading.current?.focus());
    } catch (failure) {if (!current.signal.aborted) setError(failure);} finally {if (!current.signal.aborted) setBusy(false);}
  }
  const shown = reports?.receivables ?? reports?.payables ?? reports?.ready;
  return <div className="ui-stack">
    <Section title="Periode laporan" description="Piutang menurut tanggal terbit invoice, utang menurut tanggal pengakuan, siap ditagih menurut tanggal penerimaan barang.">
      <form className="ui-form" onSubmit={show} aria-label="Periode laporan">
        <Field id="aging-report-from" label="Tanggal awal" width="date"><input type="date" required value={from} max={to} onChange={event => setFrom(event.target.value)} /></Field>
        <Field id="aging-report-to" label="Tanggal akhir" width="date"><input type="date" required value={to} min={from} onChange={event => setTo(event.target.value)} /></Field>
        <div className="ui-actions"><Button type="submit" variant="primary" disabled={busy}>{busy ? 'Memuat laporan…' : 'Tampilkan laporan'}</Button></div>
      </form>
    </Section>
    {error !== null && <StateView kind="error" title={message(error)} />}
    {shown && <>
      <h2 ref={heading} tabIndex={-1} id="aging-report-result">Laporan periode {day(shown.from)} – {day(shown.to)}</h2>
      <p>Kelompok umur: belum jatuh tempo (termasuk jatuh tempo hari ini), 1–30, 31–60, 61–90, dan lebih dari 90 hari setelah jatuh tempo.
        Saldo dihitung dari catatan tersimpan per tanggal bisnis {day(shown.businessDate)}. Total adalah jumlah seluruh baris pada cakupan Anda, bukan satu halaman.</p>
    </>}
    {reports?.receivables && <Section title="Umur piutang" id="receivables-aging" description="Invoice terbuka; pembayaran dan kredit yang telah dialokasikan sudah dikurangkan.">
      <Facts items={[{term: 'Total sisa piutang', value: rupiah(reports.receivables.outstanding)}, {term: 'Invoice terbuka', value: reports.receivables.rows.length}]} />
      <Buckets buckets={reports.receivables.buckets} caption="Ringkasan umur piutang" />
      <DataTable caption="Invoice terbuka" rows={reports.receivables.rows} getKey={row => row.invoiceId}
        empty={{title: 'Tidak ada piutang terbuka pada periode ini'}} columns={[
          {key: 'number', header: 'Invoice', rowHeader: true, render: row => row.invoiceNumber},
          {key: 'buyer', header: 'Pembeli', render: row => row.buyerName},
          {key: 'due', header: 'Jatuh tempo', render: row => day(row.dueDate)},
          {key: 'total', header: 'Total', align: 'end', render: row => rupiah(row.total)},
          {key: 'paid', header: 'Dibayar', align: 'end', render: row => rupiah(row.allocatedPayment)},
          {key: 'credit', header: 'Kredit', align: 'end', render: row => rupiah(row.approvedCredit)},
          {key: 'outstanding', header: 'Sisa', align: 'end', render: row => rupiah(row.outstanding)},
          {key: 'bucket', header: 'Umur', render: row => agingBucketLabels[row.bucket] + (row.daysOverdue > 0 ? ` (${row.daysOverdue} hari)` : '')}]} />
    </Section>}
    {reports?.payables && <Section title="Umur utang pemasok" id="payables-aging" description="Utang pemasok yang diakui; uang muka terverifikasi yang diterapkan sudah dikurangkan. Jatuh tempo diambil dari syarat bayar pesanan pembelian.">
      <Facts items={[{term: 'Total sisa utang', value: rupiah(reports.payables.outstanding)}, {term: 'Utang terbuka', value: reports.payables.rows.length}]} />
      <Buckets buckets={reports.payables.buckets} caption="Ringkasan umur utang" />
      <DataTable caption="Utang terbuka" rows={reports.payables.rows} getKey={row => row.payableId}
        empty={{title: 'Tidak ada utang pemasok terbuka pada periode ini'}} columns={[
          {key: 'supplier', header: 'Pemasok', rowHeader: true, render: row => row.supplierName},
          {key: 'reference', header: 'Dokumen pemasok', render: row => row.invoiceDocumentReference || row.commercialReference},
          {key: 'due', header: 'Jatuh tempo', render: row => row.dueDate ? day(row.dueDate) : 'Tidak tersimpan'},
          {key: 'amount', header: 'Jumlah', align: 'end', render: row => rupiah(row.amount)},
          {key: 'applied', header: 'Uang muka diterapkan', align: 'end', render: row => rupiah(row.applied)},
          {key: 'outstanding', header: 'Sisa', align: 'end', render: row => rupiah(row.outstanding)},
          {key: 'bucket', header: 'Umur', render: row => agingBucketLabels[row.bucket] + (row.daysOverdue > 0 ? ` (${row.daysOverdue} hari)` : '')}]} />
    </Section>}
    {reports?.ready && <Section title="Penerimaan siap ditagih" id="invoice-ready" description="Penerimaan barang yang diterima pembeli pada periode ini dan status penagihannya.">
      <Facts items={[{term: 'Belum ditagih', value: reports.ready.readyCount}, {term: 'Penerimaan pada periode', value: reports.ready.rows.length}]} />
      <DataTable caption="Penerimaan diterima" rows={reports.ready.rows} getKey={row => row.receiptId}
        empty={{title: 'Tidak ada penerimaan pada periode ini'}} columns={[
          {key: 'received', header: 'Diterima', rowHeader: true, render: row => day(row.receivedDate)},
          {key: 'buyer', header: 'Pembeli', render: row => row.buyerName},
          {key: 'lines', header: 'Baris diterima', align: 'end', render: row => row.acceptedLines},
          {key: 'state', header: 'Status', render: row => row.invoiced ? 'Sudah ditagih' : 'Siap ditagih'},
          {key: 'age', header: 'Umur sejak diterima', align: 'end', render: row => `${row.daysSinceReceipt} hari`}]} />
    </Section>}
  </div>;
}
