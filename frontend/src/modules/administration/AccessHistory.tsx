"use client";

import { SessionAccessState } from '@/components/workspace-kit/session-access-state';
import { useEffect, useState, type FormEvent } from "react";
import type { components } from "../../api/generated/schema";
import { describeScope } from "../organizations/access-scope";
import { PersonPicker, type ScopeChoice } from "./AccessPickers";
import { createAccessGateway } from "./access-client";
import { AdministrationNavigation } from "./AdministrationNavigation";
import { OperationRecovery, useOperationRecovery } from "./OperationRecovery";
import { AccessFailure, accessMessage, accessStatusLabel } from "./workflow";
import { canReadAccessHistory } from "../identity/identity-workflow";
import styles from "./access.module.css";
import { formatDateTime } from "@/lib/format";
import { Button } from '@/components/workspace-kit/button';
import { PageHeader } from '@/components/workspace-kit/page-header';
import { Section } from '@/components/workspace-kit/section';
import { StateView } from '@/components/workspace-kit/state-view';
import { Field } from '@/components/workspace-kit/field';
import { Facts } from '@/components/workspace-kit/facts';
import { Pagination } from '@/components/workspace-kit/pagination';

type Schemas = components["schemas"];
export function AccessHistory() {
  const [gateway] = useState(() => createAccessGateway());
  const [current, setCurrent] = useState<Schemas["CurrentAccessDto"] | null>(null);
  const [page, setPage] = useState<Schemas["AccessHistoryPageDto"] | null>(null);
  const [purpose, setPurpose] = useState("access-review");
  const [subject, setSubject] = useState<{ id: string; name: string } | null>(null);
  const [units, setUnits] = useState<readonly ScopeChoice[]>([]);
  const [offset, setOffset] = useState(0);
  const [busy, setBusy] = useState(true);
  const [error, setError] = useState<unknown>(null);
  const recovery = useOperationRecovery(current?.userId);
  useEffect(() => {
    let active = true;
    // The page decides before rendering the purpose form: without a history grant it is the standard denial (G-040).
    void gateway.current().then(actor => { if (!active) return; if (canReadAccessHistory(actor.allowedActions)) setCurrent(actor); else setError(new AccessFailure(403, 'scope_denied')); }, failure => { if (active) setError(failure); })
      .finally(() => { if (active) setBusy(false); });
    return () => { active = false; };
  }, [gateway]);

  // Unit names come from the same scoped read the membership screens use; readers without that grant simply get no unit list.
  useEffect(() => {
    if (!current?.allowedActions.includes("membership.propose")) return;
    let active = true;
    void gateway.scopeChoices(current.userId).then(choices => { if (active) setUnits(choices); }, () => undefined);
    return () => { active = false; };
  }, [current, gateway]);

  async function read(nextOffset: number, event?: FormEvent) {
    event?.preventDefault();
    if (!current) return;
    setBusy(true); setError(null); setPage(null);
    try { setPage(await gateway.history({ purpose, offset: nextOffset, limit: 25, subjectId: subject?.id ?? null }, current.userId)); setOffset(nextOffset); }
    catch (failure) { setError(failure); }
    finally { setBusy(false); }
  }

  return <main className={styles.page}>
    <PageHeader title="Riwayat perubahan akses" description="Periksa keputusan yang tersimpan sesuai cakupan tugas Anda. Tujuan pemeriksaan dicatat setiap kali riwayat dibuka." />
    <div className="ui-stack">
    {current && <AdministrationNavigation current="history" actions={current.allowedActions} />}
    {error !== null && current && <StateView kind="error" title={accessMessage(error)} />}
    {recovery.error !== null && <StateView kind="error" title={accessMessage(recovery.error)} />}
    {current && <OperationRecovery key={current.userId} entries={recovery.entries} journal={recovery.journal} disabled={busy} onResolved={recovery.refresh} />}
    {!current ? busy ? <StateView kind="loading" title="Memeriksa sesi" />
      : <SessionAccessState error={error} returnPath="/administration/history" onRetry={() => window.location.reload()} detail={error !== null ? accessMessage(error) : undefined} /> : <>
      <Section title="Tujuan pemeriksaan" description="Hasil menampilkan tindakan, pelaksana, alasan, dan versi data. Akun di luar cakupan tidak disertakan.">
        <form className="ui-form" onSubmit={event => void read(0, event)}><div className={styles.twoFields}>
          <Field id="history-purpose" label="Tujuan"><select value={purpose} disabled={busy} onChange={event => { setPurpose(event.target.value); setPage(null); }}>
            <option value="access-review">Tinjauan akses berkala</option>{current.allowedActions.includes("access.audit.read") && <>
              <option value="account-support">Bantuan akun</option><option value="security-investigation">Pemeriksaan keamanan</option></>}
          </select></Field>
        </div>
        <p>{subject ? <>Hanya riwayat <strong>{subject.name}</strong>. <Button variant="secondary" type="button" disabled={busy} onClick={() => { setSubject(null); setPage(null); }}>Tampilkan semua orang dan unit</Button></>
          : "Semua orang dan unit dalam cakupan Anda. Pilih unit atau orang untuk mempersempit hasil."}</p>
        {units.length > 0 && <Field id="history-unit" label="Unit" optional><select value={units.some(unit => unit.id === subject?.id) ? subject?.id : ""} disabled={busy}
          onChange={event => { const unit = units.find(item => item.id === event.target.value); setSubject(unit ? { id: unit.id, name: unit.name } : null); setPage(null); }}>
          <option value="">Semua unit</option>{units.map(unit => <option key={unit.id} value={unit.id}>{unit.name}</option>)}</select></Field>}
        <Button variant="primary" type="submit" disabled={busy} busy={busy}>Tampilkan riwayat</Button>
        </form>
        <PersonPicker id="history-person" actorId={current.userId} disabled={busy} onPick={person => { setSubject({ id: person.userId, name: person.displayName ?? "Akun tanpa nama" }); setPage(null); }} />
      </Section>
      {busy && <StateView kind="loading" title="Memuat riwayat yang diizinkan…" />}
      {page && <Section title="Hasil pemeriksaan" id="history-results-heading" description={<>{page.total} catatan dalam cakupan dan pilihan ini.</>}>
        {page.items.length === 0 ? <StateView kind="empty" title="Tidak ada catatan yang dapat ditampilkan." /> : <ol className={styles.historyList}>
          {page.items.map(item => <li key={item.id}><div className={styles.historyHeading}><h3>{historyOperation(item.operation)}</h3><time dateTime={item.createdAt}>{formatDateTime(item.createdAt)}</time></div>
            <p>{item.scopeName ?? (item.scope ? describeScope(item.scope) : "Cakupan riwayat lama tidak dapat dipastikan")}</p><Facts items={[
              { term: "Pelaksana", value: item.actorName ?? "Akun tanpa nama" }, { term: "Untuk", value: item.subjectName ?? "Akun tanpa nama" },
              { term: "Perubahan versi", value: <>{item.beforeVersion ?? "—"} → {item.afterVersion ?? "—"}</> }]} />
            <p className={styles.preserve}>{item.reason}</p>{item.status && <small>{accessStatusLabel(item.status)}</small>}
          </li>)}
        </ol>}
        <Pagination label="Halaman riwayat" start={offset + 1} end={offset + page.items.length} total={Number(page.total)} disabled={busy}
          hasPrevious={offset > 0} hasNext={page.items.length >= 25 && offset < 9975} onPrevious={() => void read(Math.max(0, offset - 25))} onNext={() => void read(offset + 25)} />
      </Section>}
    </>}
    </div>
  </main>;
}

function historyOperation(operation: string) {
  const translations: Record<string, string> = { "access.grant.proposed": "Izin akses diajukan", "access.grant.approved": "Izin akses disetujui",
    "access.grant.revoked": "Izin akses dicabut", "access.membership.proposed": "Keanggotaan diajukan", "access.membership.approved": "Keanggotaan disetujui",
    "access.membership.suspended": "Keanggotaan ditangguhkan", "access.membership.moved": "Keanggotaan dipindahkan", "access.membership.move.proposed": "Pemindahan keanggotaan diajukan", "access.identity.suspended": "Akun ditangguhkan", "access.scope.suspended": "Unit ditangguhkan",
    "access.proposal.rejected": "Pengajuan ditolak", "access.proposal.withdrawn": "Pengajuan ditarik", "access.operation.closed": "Permintaan ditutup setelah pemeriksaan",
    "organization.proposed": "Perubahan organisasi diajukan", "organization.approved": "Perubahan organisasi disetujui", "organization.rejected": "Perubahan organisasi ditolak", "organization.withdrawn": "Perubahan organisasi ditarik" };
  return translations[operation] ?? "Perubahan administrasi tercatat";
}
