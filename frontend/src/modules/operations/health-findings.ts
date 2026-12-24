import type { StatusTone } from '@/lib/status/dictionary';
import type { DependencyHealth, OperatorHealth, QueueHealth } from './health-client';

export type HealthFinding = { tone: StatusTone; text: string };

// Background work normally finishes within seconds: ten minutes of waiting needs a look, an hour is an incident.
// The same reading applies to replica lag in seconds. Docs: docs/runbooks/operations-health.md.
const WAIT_WARNING_MINUTES = 10, WAIT_DANGER_MINUTES = 60, LAG_WARNING_SECONDS = 10, LAG_DANGER_SECONDS = 60;

export function waitLabel(minutes: number): string {
  if (minutes < 60) return `${minutes} menit`;
  return minutes < 48 * 60 ? `${Math.floor(minutes / 60)} jam` : `${Math.floor(minutes / 1440)} hari`;
}

export function waitedMinutes(since: string, observedAt: string): number {
  return Math.max(0, Math.floor((Date.parse(observedAt) - Date.parse(since)) / 60_000));
}

function queueFindings(name: string, queue: QueueHealth, observedAt: string): HealthFinding[] {
  const findings: HealthFinding[] = [];
  if (queue.dead > 0) findings.push({ tone: 'danger', text: `${queue.dead} pekerjaan ${name} gagal dan perlu ditangani petugas teknis.` });
  if (queue.retrying > 0) findings.push({ tone: 'warning', text: `${queue.retrying} pekerjaan ${name} sedang dicoba ulang.` });
  if (queue.oldestWaitingAt !== null) {
    const minutes = waitedMinutes(queue.oldestWaitingAt, observedAt);
    if (minutes >= WAIT_WARNING_MINUTES)
      findings.push({ tone: minutes >= WAIT_DANGER_MINUTES ? 'danger' : 'warning', text: `Pekerjaan ${name} tertua sudah menunggu ${waitLabel(minutes)}.` });
  }
  return findings;
}

type DependencyName = DependencyHealth['name'];
type DependencyState = DependencyHealth['state'];

export const dependencyLabel: Record<DependencyName, string> = {
  signInProvider: 'Penyedia masuk', identityKeys: 'Kunci sesi', provenanceSeals: 'Segel bukti', evidenceStorage: 'Penyimpanan foto dan dokumen',
  videoStorage: 'Penyimpanan video', virusScanner: 'Pemindai virus', ocrRuntime: 'Mesin OCR', worker: 'Proses worker',
};
export const dependencyStateLabel: Record<DependencyState, string> = { working: 'Berjalan', failing: 'Gagal', notConfigured: 'Belum diatur', unknown: 'Tidak diketahui' };
// Not configured is never healthy: it reads as a warning, like an unknown worker reads as a note, never as normal.
export const dependencyTone: Record<DependencyState, StatusTone> = { working: 'success', failing: 'danger', notConfigured: 'warning', unknown: 'neutral' };

const advice: Record<DependencyName, Partial<Record<DependencyState, string>>> = {
  signInProvider: { failing: 'Penyedia masuk tidak menjawab, jadi pengguna tidak bisa masuk; periksa koneksi keluar API dan status layanan penyedia.',
    notConfigured: 'Masuk akun belum diaktifkan pada API ini; isi pengaturan Identity:Auth0 sebelum membuka layanan.' },
  identityKeys: { failing: 'Kunci sesi tidak bisa dipakai, jadi sesi masuk akan gagal; periksa sertifikat dan folder kunci terlindungi API.',
    notConfigured: 'Kunci sesi belum diatur karena masuk akun belum aktif; isi pengaturan Identity:Keys bersama Identity:Auth0.' },
  provenanceSeals: { failing: 'Segel bukti diwajibkan tetapi kuncinya tidak ada; jalankan perintah provision-seal-keys sebelum menerima bukti baru.',
    notConfigured: 'Segel bukti belum disiapkan; jalankan perintah provision-seal-keys bila bukti harus bersegel.' },
  evidenceStorage: { failing: 'Penyimpanan foto dan dokumen tidak bisa dibuka, jadi unggahan ditolak; periksa folder, disk NTFS dan izin aksesnya.',
    notConfigured: 'Penyimpanan foto dan dokumen belum diatur, jadi unggahan bukti tidak tersedia.' },
  videoStorage: { failing: 'Penyimpanan video tidak bisa dibuka, jadi unggahan video ditolak; periksa folder, disk NTFS dan izin aksesnya.',
    notConfigured: 'Penyimpanan video belum diatur, jadi unggahan video tidak tersedia.' },
  virusScanner: { failing: 'Pemindai virus tidak menjawab atau definisinya kedaluwarsa, jadi bukti baru tertahan; periksa layanan clamd dan pembaruan definisinya.',
    notConfigured: 'Pemindai virus belum diatur pada API; salin bagian pemindai dari pengaturan worker agar halaman ini bisa memeriksanya.' },
  ocrRuntime: { failing: 'Berkas mesin OCR tidak lengkap, jadi pekerjaan OCR akan gagal; pasang ulang paket OCR sesuai daftar hash.',
    notConfigured: 'Mesin OCR belum diatur pada API; salin bagian OCR dari pengaturan worker agar halaman ini bisa memeriksanya.' },
  worker: { failing: 'Ada pekerjaan yang ditinggalkan worker lebih dari 5 menit; periksa layanan UnitToko.Worker dan nyalakan ulang bila berhenti.',
    unknown: 'Worker tidak mengirim sinyal hidup dan sekarang tidak memegang pekerjaan; pastikan layanan UnitToko.Worker berjalan di host.' },
};

/** One plain sentence on what to do about a dependency in its current state. */
export function dependencyAdvice(dependency: DependencyHealth): string {
  return advice[dependency.name][dependency.state] ?? (dependency.state === 'working' ? 'Tidak perlu tindakan.' : 'Periksa layanan ini di host.');
}

function dependencyFindings(dependencies: OperatorHealth['dependencies']): HealthFinding[] {
  if (dependencies === undefined) return [{ tone: 'neutral', text: 'Server ini belum melaporkan pemeriksaan layanan pendukung.' }];
  return dependencies.filter(item => item.state !== 'working').map(item => ({ tone: dependencyTone[item.state],
    text: `${dependencyLabel[item.name]}: ${dependencyStateLabel[item.state].toLowerCase()}.` }));
}

/** Plain findings, most serious first. A healthy report has none (an unavailable replica status is only noted). */
export function healthFindings(report: OperatorHealth): HealthFinding[] {
  const findings: HealthFinding[] = [];
  if (!report.databaseWritable) findings.push({ tone: 'danger', text: 'Basis data tidak menerima penulisan. Periksa node utama replika.' });
  if (report.schemaVersion < report.targetSchemaVersion)
    findings.push({ tone: 'danger', text: `Migrasi belum selesai: versi skema ${report.schemaVersion} dari ${report.targetSchemaVersion}.` });
  if (report.schemaVersion > report.targetSchemaVersion)
    findings.push({ tone: 'danger', text: `Basis data memakai versi skema ${report.schemaVersion}, lebih baru dari aplikasi (${report.targetSchemaVersion}).` });
  findings.push(...queueFindings('latar', report.outbox, report.observedAt), ...queueFindings('OCR', report.ocr, report.observedAt));
  if (report.overdueDraftPurges > 0)
    findings.push({ tone: 'warning', text: `${report.overdueDraftPurges} draf pesanan melewati masa pemulihan lebih dari sehari dan belum dibersihkan.` });
  const lag = report.replicationLagSeconds;
  if (lag === null) findings.push({ tone: 'neutral', text: 'Status replikasi tidak tersedia untuk akun basis data ini.' });
  else if (lag >= LAG_WARNING_SECONDS)
    findings.push({ tone: lag >= LAG_DANGER_SECONDS ? 'danger' : 'warning', text: `Replika tertinggal ${Math.round(lag)} detik dari node utama.` });
  findings.push(...dependencyFindings(report.dependencies));
  const rank = (tone: StatusTone) => tone === 'danger' ? 0 : tone === 'warning' ? 1 : 2;
  return findings.sort((a, b) => rank(a.tone) - rank(b.tone));
}

/** The page state: the worst finding, or success when nothing needs attention. */
export function overallTone(findings: readonly HealthFinding[]): StatusTone {
  if (findings.some(finding => finding.tone === 'danger')) return 'danger';
  return findings.some(finding => finding.tone === 'warning') ? 'warning' : 'success';
}
